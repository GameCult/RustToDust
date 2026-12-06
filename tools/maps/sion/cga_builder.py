#!/usr/bin/env python3
"""
Watertight CGA Shape-Grammar Building Decomposer for Sion, Switzerland (`swissBUILDINGS3D 3.0`).

Produces strictly closed 2-manifold zones (<= 64 zones/building -> uint64 bitmask)
with deterministic SupportMask DAGs, Sion micro-zone vernacular rules, per-zone render
triangles (with 0.22m window reveals, lintels, sills, shutters & interior walls) and
per-zone watertight box-hull collision triangles.
"""

from __future__ import annotations

import base64
from collections import Counter, defaultdict
from dataclasses import dataclass
import hashlib
import math
import struct
from typing import Iterable
import zlib

import numpy as np
import pygltflib
import shapely
from shapely.geometry import LinearRing, LineString, MultiPolygon, Polygon, box
from shapely.ops import unary_union


# ---------------------------------------------------------------------------
# Enumerations & Constants (must match C# SionCityCatalog.cs byte-for-byte)
# ---------------------------------------------------------------------------
ZONE_PLINTH = 0
ZONE_WALL_BAY = 1
ZONE_FLOOR_SLAB = 2
ZONE_INTERIOR_CORE = 3
ZONE_ROOF_SEGMENT = 4

MAT_CLASS_FORTRESS_STONE = 0
MAT_CLASS_CONCRETE = 1
MAT_CLASS_MASONRY = 2
MAT_CLASS_STEEL = 3
MAT_CLASS_TIMBER_OR_GLASS = 4

MICRO_OLD_TOWN = 0
MICRO_CLAVAU = 1
MICRO_VISSIGEN = 2
MICRO_RONQUOZ = 3
MICRO_SUBURBAN = 4
MICRO_FORTRESS = 5
MICRO_CIVIC = 6

ARCH_RESIDENTIAL = 0
ARCH_INDUSTRIAL = 1
ARCH_FORTRESS = 2

# MaterialPaletteId values (COLOR_0.g)
PAL_PLINTH_STONE = 0
PAL_FORTRESS_STONE = 1
PAL_CREPIS_OCHRE = 2
PAL_CREPIS_CREAM = 3
PAL_CREPIS_VENETIAN_RED = 4
PAL_CREPIS_SAGE = 5
PAL_CREPIS_SAND = 6
PAL_CONCRETE_AGGREGATE = 7
PAL_CONCRETE_SLAB = 8
PAL_CORRUGATED_STEEL = 9
PAL_STONE_TRIM = 10
PAL_WINDOW_DARK_GLASS = 11
PAL_SHUTTER_GREEN = 12
PAL_SHUTTER_RED = 13
PAL_SHUTTER_BROWN = 14
PAL_ROOF_TERRACOTTA = 15
PAL_ROOF_LAUZES = 16
PAL_ROOF_INDUSTRIAL = 17
PAL_INTERIOR_PLASTER = 18

PALETTE_PBR_SPECS: dict[int, tuple[str, tuple[float, float, float, float], float, float]] = {
    PAL_PLINTH_STONE: ("plinth_stone", (0.26, 0.24, 0.22, 1.0), 0.02, 0.92),
    PAL_FORTRESS_STONE: ("fortress_stone", (0.40, 0.36, 0.31, 1.0), 0.02, 0.90),
    PAL_CREPIS_OCHRE: ("crepis_ochre", (0.79, 0.65, 0.46, 1.0), 0.00, 0.87),
    PAL_CREPIS_CREAM: ("crepis_cream", (0.87, 0.82, 0.75, 1.0), 0.00, 0.85),
    PAL_CREPIS_VENETIAN_RED: ("crepis_venetian_red", (0.72, 0.43, 0.32, 1.0), 0.00, 0.86),
    PAL_CREPIS_SAGE: ("crepis_sage", (0.59, 0.64, 0.56, 1.0), 0.00, 0.86),
    PAL_CREPIS_SAND: ("crepis_sand", (0.83, 0.75, 0.60, 1.0), 0.00, 0.86),
    PAL_CONCRETE_AGGREGATE: ("concrete_aggregate", (0.64, 0.62, 0.59, 1.0), 0.04, 0.88),
    PAL_CONCRETE_SLAB: ("concrete_slab", (0.46, 0.46, 0.47, 1.0), 0.05, 0.87),
    PAL_CORRUGATED_STEEL: ("corrugated_steel", (0.47, 0.49, 0.52, 1.0), 0.35, 0.62),
    PAL_STONE_TRIM: ("stone_trim", (0.55, 0.51, 0.45, 1.0), 0.02, 0.86),
    PAL_WINDOW_DARK_GLASS: ("window_dark_glass", (0.05, 0.08, 0.12, 1.0), 0.30, 0.14),
    PAL_SHUTTER_GREEN: ("shutter_green", (0.11, 0.25, 0.14, 1.0), 0.02, 0.78),
    PAL_SHUTTER_RED: ("shutter_red", (0.54, 0.13, 0.11, 1.0), 0.02, 0.78),
    PAL_SHUTTER_BROWN: ("shutter_brown", (0.27, 0.18, 0.11, 1.0), 0.02, 0.82),
    PAL_ROOF_TERRACOTTA: ("roof_terracotta", (0.53, 0.20, 0.12, 1.0), 0.02, 0.75),
    PAL_ROOF_LAUZES: ("roof_lauzes", (0.24, 0.27, 0.30, 1.0), 0.04, 0.78),
    PAL_ROOF_INDUSTRIAL: ("roof_industrial", (0.31, 0.34, 0.37, 1.0), 0.15, 0.78),
    PAL_INTERIOR_PLASTER: ("interior_plaster", (0.76, 0.73, 0.68, 1.0), 0.00, 0.90),
}

ZONE_FLAG_GROUND_ANCHORED = 0x01
ZONE_FLAG_HAS_WINDOWS = 0x02
ZONE_FLAG_EXTERIOR = 0x04

MAX_ZONES_PER_BUILDING = 64
UV_QUANT_SCALE = 1024.0
TILE_GRID = 16
TILE_SIZE_M = 192.0
HALF_EXTENT_M = 1536.0
SKIRT_DEPTH_M = 4.0


@dataclass
class CgaZoneMesh:
    zone_index: int
    zone_kind: int
    material_class: int
    flags: int
    support_mask: int
    max_hp: float
    mass_kg: float
    bounds_min: np.ndarray  # (3,)
    bounds_max: np.ndarray  # (3,)
    # Triangle soup arrays with attributes
    render_tris: np.ndarray   # (Tr, 3, 3) float64
    render_mats: np.ndarray   # (Tr,) uint8
    render_ao: np.ndarray     # (Tr, 3) uint8
    render_uvs: np.ndarray    # (Tr, 3, 2) float32
    col_tris: np.ndarray      # (Tc, 3, 3) float64
    col_mats: np.ndarray      # (Tc,) uint8 (for LOD2/fallback)


@dataclass
class CgaBuildingResult:
    building_id: int
    egid: int
    uuid: str
    name: str
    objektart: str
    micro_zone: int
    arch_style: int
    tx: int
    tz: int
    local_slot: int
    bounds_min: np.ndarray
    bounds_max: np.ndarray
    ground_y: float
    roof_y: float
    ground_anchored_mask: int
    zones: list[CgaZoneMesh]
    lod2_tris: np.ndarray
    lod2_mats: np.ndarray
    lod2_solids: list[tuple[np.ndarray, int]]


# ---------------------------------------------------------------------------
# Geometry & Manifold Helpers
# ---------------------------------------------------------------------------
def _clean_polygon_2d(poly: Polygon, min_area: float = 0.05) -> Polygon | None:
    if poly.is_empty:
        return None
    p = poly
    if not p.is_valid:
        p = p.buffer(0)
    if p.is_empty:
        return None
    if isinstance(p, MultiPolygon):
        geoms = [g for g in p.geoms if isinstance(g, Polygon) and g.area >= min_area]
        if not geoms:
            return None
        p = max(geoms, key=lambda g: g.area)
    if not isinstance(p, Polygon) or p.area < min_area:
        return None
    # Strip tiny sliver holes and holes touching/pinching the exterior or each other
    ext_ring = LinearRing(p.exterior.coords)
    good_holes = []
    kept_hole_polys: list[Polygon] = []
    for ring in p.interiors:
        hp = Polygon(ring)
        if hp.area >= 0.50 and LinearRing(ring.coords).distance(ext_ring) > 0.10:
            if all(hp.distance(kh) > 0.10 for kh in kept_hole_polys):
                good_holes.append(list(ring.coords))
                kept_hole_polys.append(hp)
    p = Polygon(list(p.exterior.coords), good_holes)
    if not p.is_valid:
        p = p.buffer(0)
        if isinstance(p, MultiPolygon):
            geoms = [g for g in p.geoms if isinstance(g, Polygon) and g.area >= min_area]
            if not geoms:
                return None
            p = max(geoms, key=lambda g: g.area)
    if not isinstance(p, Polygon) or p.area < min_area:
        return None
    return shapely.geometry.polygon.orient(p, sign=1.0)


def _triangulate_2d_manifold(poly: Polygon) -> tuple[np.ndarray, np.ndarray, list[tuple[int, int]]]:
    """
    Triangulate a 2D polygon (with optional holes) into a verified 2D indexed manifold mesh:
      returns (pts2 (V, 2), tris (T, 3) CCW in (u,v), boundary_edges [(a, b), ...]).
    Raises ValueError if CDT produces a non-manifold edge or pinch vertex.
    """
    cdt = shapely.constrained_delaunay_triangles(poly)
    vert_map: dict[tuple[int, int], int] = {}
    verts: list[tuple[float, float]] = []
    tris: list[tuple[int, int, int]] = []

    def get_vid(x: float, y: float) -> int:
        key = (int(round(x * 2000.0)), int(round(y * 2000.0)))
        vid = vert_map.get(key)
        if vid is None:
            vid = len(verts)
            vert_map[key] = vid
            verts.append((key[0] / 2000.0, key[1] / 2000.0))
        return vid

    for tri_poly in cdt.geoms:
        coords = list(tri_poly.exterior.coords)
        if len(coords) < 4:
            continue
        ia = get_vid(coords[0][0], coords[0][1])
        ib = get_vid(coords[1][0], coords[1][1])
        ic = get_vid(coords[2][0], coords[2][1])
        if ia == ib or ib == ic or ic == ia:
            continue
        ax, ay = verts[ia]
        bx, by = verts[ib]
        cx, cy = verts[ic]
        area2 = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax)
        if abs(area2) < 1e-6:
            continue
        if area2 < 0.0:
            ib, ic = ic, ib
        tris.append((ia, ib, ic))

    if not tris:
        raise ValueError("Empty 2D triangulation")

    dir_edges: Counter[tuple[int, int]] = Counter()
    undir_edges: Counter[tuple[int, int]] = Counter()
    for a, b, c in tris:
        for u, v in ((a, b), (b, c), (c, a)):
            dir_edges[(u, v)] += 1
            undir_edges[(min(u, v), max(u, v))] += 1

    if any(cnt > 1 for cnt in dir_edges.values()) or any(cnt > 2 for cnt in undir_edges.values()):
        raise ValueError("Non-manifold 2D triangulation edge")

    boundary: list[tuple[int, int]] = []
    out_deg: Counter[int] = Counter()
    in_deg: Counter[int] = Counter()
    for (u, v), cnt in dir_edges.items():
        if cnt == 1 and dir_edges.get((v, u), 0) == 0:
            boundary.append((u, v))
            out_deg[u] += 1
            in_deg[v] += 1

    if not boundary:
        raise ValueError("Triangulation has no boundary")
    for v_id in set(out_deg.keys()) | set(in_deg.keys()):
        if out_deg[v_id] != 1 or in_deg[v_id] != 1:
            raise ValueError("Pinch / non-manifold boundary vertex")

    return np.asarray(verts, dtype=np.float64), np.asarray(tris, dtype=np.int32), boundary


def _triangulate_2d_interior_delaunay(poly: Polygon) -> tuple[np.ndarray, np.ndarray, list[tuple[int, int]]]:
    """
    Interior Delaunay fallback when strict CDT encounters near-pinch geometry.
    Filters shapely.ops.triangulate(poly) triangles strictly inside poly (never box(*bounds)).
    """
    raw_tris = shapely.ops.triangulate(poly)
    kept_tris = [
        t for t in raw_tris
        if isinstance(t, Polygon)
        and t.area > 1e-4
        and poly.contains(t.representative_point())
        and t.intersection(poly).area >= t.area * 0.99
    ]
    if not kept_tris:
        raise ValueError("Empty interior Delaunay fallback")

    vert_map: dict[tuple[int, int], int] = {}
    verts: list[tuple[float, float]] = []
    tris: list[tuple[int, int, int]] = []

    def get_vid(x: float, y: float) -> int:
        key = (int(round(x * 2000.0)), int(round(y * 2000.0)))
        vid = vert_map.get(key)
        if vid is None:
            vid = len(verts)
            vert_map[key] = vid
            verts.append((key[0] / 2000.0, key[1] / 2000.0))
        return vid

    for tri_poly in kept_tris:
        coords = list(tri_poly.exterior.coords)
        if len(coords) < 4:
            continue
        ia, ib, ic = get_vid(coords[0][0], coords[0][1]), get_vid(coords[1][0], coords[1][1]), get_vid(coords[2][0], coords[2][1])
        if ia == ib or ib == ic or ic == ia:
            continue
        ax, ay = verts[ia]; bx, by = verts[ib]; cx, cy = verts[ic]
        area2 = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax)
        if abs(area2) < 1e-6:
            continue
        if area2 < 0.0:
            ib, ic = ic, ib
        tris.append((ia, ib, ic))

    if not tris:
        raise ValueError("Empty interior Delaunay tris")

    dir_edges: Counter[tuple[int, int]] = Counter()
    for a, b, c in tris:
        for u, v in ((a, b), (b, c), (c, a)):
            dir_edges[(u, v)] += 1
    boundary: list[tuple[int, int]] = [
        (u, v) for (u, v), cnt in dir_edges.items() if cnt == 1 and dir_edges.get((v, u), 0) == 0
    ]
    if not boundary:
        raise ValueError("Interior Delaunay triangulation has no boundary")
    return np.asarray(verts, dtype=np.float64), np.asarray(tris, dtype=np.int32), boundary


def extrude_2d_poly_prism(
    origin: np.ndarray,
    u_axis: np.ndarray,
    v_axis: np.ndarray,
    n_axis: np.ndarray,
    poly_2d: Polygon,
    d0: float,
    d1: float,
    mat_top: int,
    mat_bot: int,
    mat_side: int,
    ao_top: int = 235,
    ao_bot: int = 180,
    ao_side: int = 210,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """
    Extrude a 2D polygon in local right-handed frame (u, v, n) over [d0, d1] (d1 > d0)
    into a strictly closed, outward-wound 2-manifold triangle soup.
    Returns (tris (T,3,3), mats (T,), ao (T,3), uvs (T,3,2)).
    """
    assert d1 > d0 + 1e-4
    cleaned = _clean_polygon_2d(poly_2d, min_area=0.04)
    if cleaned is None:
        raise ValueError("Cannot extrude empty polygon")

    tri_result = None
    for candidate in (
        cleaned.simplify(0.02, preserve_topology=True),
        cleaned,
        cleaned.simplify(0.05, preserve_topology=True),
        cleaned.simplify(0.12, preserve_topology=True),
        cleaned.buffer(0.02, join_style="bevel").buffer(-0.02, join_style="bevel"),
        cleaned.simplify(0.25, preserve_topology=True),
        Polygon(cleaned.exterior.coords),
        Polygon(cleaned.exterior.coords).simplify(0.25, preserve_topology=True),
    ):
        cand_clean = _clean_polygon_2d(candidate, min_area=0.02)
        if cand_clean is None:
            continue
        try:
            tri_result = _triangulate_2d_manifold(cand_clean)
            break
        except ValueError:
            continue
    if tri_result is None:
        tri_result = _triangulate_2d_interior_delaunay(cleaned.buffer(0))

    pts2, tris2, boundary = tri_result
    p0_3 = origin[None, :] + pts2[:, 0:1] * u_axis[None, :] + pts2[:, 1:2] * v_axis[None, :] + d0 * n_axis[None, :]
    p1_3 = origin[None, :] + pts2[:, 0:1] * u_axis[None, :] + pts2[:, 1:2] * v_axis[None, :] + d1 * n_axis[None, :]

    n_cap = len(tris2)
    n_side = len(boundary) * 2
    total = n_cap * 2 + n_side

    out_tris = np.empty((total, 3, 3), dtype=np.float64)
    out_mats = np.empty((total,), dtype=np.uint8)
    out_ao = np.empty((total, 3), dtype=np.uint8)
    out_uvs = np.empty((total, 3, 2), dtype=np.float32)

    u_min = float(pts2[:, 0].min())
    v_min = float(pts2[:, 1].min())
    uv2 = np.column_stack([pts2[:, 0] - u_min, pts2[:, 1] - v_min]).astype(np.float32)

    # Top cap (+n_axis)
    out_tris[0:n_cap] = p1_3[tris2]
    out_mats[0:n_cap] = mat_top
    out_ao[0:n_cap] = ao_top
    out_uvs[0:n_cap] = uv2[tris2]

    # Bottom cap (-n_axis, reversed winding)
    tris2_rev = tris2[:, [0, 2, 1]]
    out_tris[n_cap : 2 * n_cap] = p0_3[tris2_rev]
    out_mats[n_cap : 2 * n_cap] = mat_bot
    out_ao[n_cap : 2 * n_cap] = ao_bot
    out_uvs[n_cap : 2 * n_cap] = uv2[tris2_rev]

    # Side walls along boundary edges (a -> b)
    idx = 2 * n_cap
    depth = float(d1 - d0)
    u_acc = 0.0
    for a, b in boundary:
        elen = float(math.hypot(pts2[b, 0] - pts2[a, 0], pts2[b, 1] - pts2[a, 1]))
        # Outward side quad: (a0, b0, b1) and (a0, b1, a1)
        out_tris[idx, 0] = p0_3[a]
        out_tris[idx, 1] = p0_3[b]
        out_tris[idx, 2] = p1_3[b]
        out_mats[idx] = mat_side
        out_ao[idx] = ao_side
        out_uvs[idx] = np.array([[u_acc, 0.0], [u_acc + elen, 0.0], [u_acc + elen, depth]], dtype=np.float32)

        out_tris[idx + 1, 0] = p0_3[a]
        out_tris[idx + 1, 1] = p1_3[b]
        out_tris[idx + 1, 2] = p1_3[a]
        out_mats[idx + 1] = mat_side
        out_ao[idx + 1] = ao_side
        out_uvs[idx + 1] = np.array([[u_acc, 0.0], [u_acc + elen, depth], [u_acc, depth]], dtype=np.float32)

        idx += 2
        u_acc += elen

    return out_tris, out_mats, out_ao, out_uvs


def make_box_prism(
    origin: np.ndarray,
    u_axis: np.ndarray,
    v_axis: np.ndarray,
    n_axis: np.ndarray,
    u0: float,
    u1: float,
    v0: float,
    v1: float,
    d0: float,
    d1: float,
    mat_front: int,
    mat_back: int,
    mat_side: int,
    ao_front: int = 230,
    ao_back: int = 195,
    ao_side: int = 205,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Fast exact 12-triangle closed box prism in local right-handed (u, v, n) frame."""
    def pt(u: float, v: float, d: float) -> np.ndarray:
        return origin + u * u_axis + v * v_axis + d * n_axis

    p000, p100, p110, p010 = pt(u0, v0, d0), pt(u1, v0, d0), pt(u1, v1, d0), pt(u0, v1, d0)
    p001, p101, p111, p011 = pt(u0, v0, d1), pt(u1, v0, d1), pt(u1, v1, d1), pt(u0, v1, d1)
    du = max(0.01, u1 - u0)
    dv = max(0.01, v1 - v0)
    dd = max(0.01, d1 - d0)

    tris = np.array([
        [p001, p101, p111], [p001, p111, p011],  # +n front
        [p000, p110, p100], [p000, p010, p110],  # -n back
        [p000, p001, p011], [p000, p011, p010],  # -u left
        [p101, p100, p110], [p101, p110, p111],  # +u right
        [p000, p100, p101], [p000, p101, p001],  # -v bottom
        [p011, p111, p110], [p011, p110, p010],  # +v top
    ], dtype=np.float64)
    mats = np.array([
        mat_front, mat_front,
        mat_back, mat_back,
        mat_side, mat_side,
        mat_side, mat_side,
        mat_side, mat_side,
        mat_side, mat_side,
    ], dtype=np.uint8)
    ao = np.array([
        [ao_front]*3, [ao_front]*3,
        [ao_back]*3, [ao_back]*3,
        [ao_side]*3, [ao_side]*3,
        [ao_side]*3, [ao_side]*3,
        [max(120, ao_side - 25)]*3, [max(120, ao_side - 25)]*3,
        [min(255, ao_side + 20)]*3, [min(255, ao_side + 20)]*3,
    ], dtype=np.uint8)
    uvs = np.array([
        [[0, 0], [du, 0], [du, dv]], [[0, 0], [du, dv], [0, dv]],
        [[0, 0], [du, dv], [du, 0]], [[0, 0], [0, dv], [du, dv]],
        [[0, 0], [dd, 0], [dd, dv]], [[0, 0], [dd, dv], [0, dv]],
        [[0, 0], [dd, 0], [dd, dv]], [[0, 0], [dd, dv], [0, dv]],
        [[0, 0], [du, 0], [du, dd]], [[0, 0], [du, dd], [0, dd]],
        [[0, 0], [du, 0], [du, dd]], [[0, 0], [du, dd], [0, dd]],
    ], dtype=np.float32)
    return tris, mats, ao, uvs


def _concat_parts(parts: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]]) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    tris = np.concatenate([p[0] for p in parts], axis=0)
    mats = np.concatenate([p[1] for p in parts], axis=0)
    ao = np.concatenate([p[2] for p in parts], axis=0)
    uvs = np.concatenate([p[3] for p in parts], axis=0)
    return tris, mats, ao, uvs


# ---------------------------------------------------------------------------
# Micro-zone Classification & Vernacular Palette Selection
# ---------------------------------------------------------------------------
def classify_sion_micro_zone(
    objektart: str,
    name: str,
    pts_enz: np.ndarray,
    roof_faces_rtd: list[np.ndarray],
    ground_rel_y: float,
    roof_rel_y: float,
) -> tuple[int, int]:
    """Return (micro_zone, arch_style) per Sion local flavor rules."""
    nl = name.lower()
    ce = float(pts_enz[:, 0].mean())
    cn = float(pts_enz[:, 1].mean())
    min_z = float(pts_enz[:, 2].min())

    # Hilltop historic fortifications (Valère / Tourbillon >= 70m above valley floor, or city wall towers)
    if (ground_rel_y >= 70.0 and (
        objektart in ("Sakrales Gebaeude", "Kapelle", "Sakraler Turm", "Mauer gross")
        or any(k in nl for k in ("valère", "valere", "tourbillon", "basilique", "château", "chateau", "tous-les-saints"))
        or (2594180.0 <= ce <= 2594650.0 and 1120180.0 <= cn <= 1120660.0)
    )) or ("sorciers" in nl) or (objektart == "Mauer gross" and ground_rel_y >= 40.0):
        return MICRO_FORTRESS, ARCH_FORTRESS

    # Valley monumental, sacred, educational, medical, stadium & civic structures
    if (
        objektart in ("Sakrales Gebaeude", "Kapelle", "Sakraler Turm")
        or any(k in nl for k in (
            "spital", "hôpital", "hopital", "hôtel de ville", "hotel de ville", "palais",
            "gouvernement", "théâtre", "theatre", "école", "ecole", "collège", "college",
            "gare", "tribunal", "musée", "musee", "cathédral", "stade", "piscine", "patinoire",
        ))
        or (objektart == "Offenes Gebaeude" and cn >= 1119900.0 and ground_rel_y < 55.0)
    ):
        return MICRO_CIVIC, ARCH_RESIDENTIAL

    if objektart in ("Hochhaus", "Offenes Gebaeude", "Flugdach", "Unterirdisches Gebaeude", "Im Bau", "Lagertank", "Treibhaus"):
        return MICRO_RONQUOZ, ARCH_INDUSTRIAL

    dx = float(pts_enz[:, 0].max() - pts_enz[:, 0].min())
    dn = float(pts_enz[:, 1].max() - pts_enz[:, 1].min())
    area_box = dx * dn
    if area_box > 750.0 and min_z < 508.0 and roof_faces_rtd:
        flat_area = 0.0
        total_area = 0.0
        for rf in roof_faces_rtd:
            v0, v1, v2 = rf[0], rf[1], rf[-1]
            c = np.cross(v1 - v0, v2 - v0)
            a = 0.5 * float(np.linalg.norm(c))
            if a > 1e-6:
                ny = abs(float(c[1]) / (2.0 * a))
                total_area += a
                if ny > 0.985:
                    flat_area += a
        if total_area > 1.0 and (flat_area / total_area) > 0.75:
            return MICRO_RONQUOZ, ARCH_INDUSTRIAL

    if cn < 1119900.0:
        return MICRO_RONQUOZ, ARCH_INDUSTRIAL

    if 2593700.0 <= ce <= 2594600.0 and 1120000.0 <= cn <= 1120650.0:
        return MICRO_OLD_TOWN, ARCH_RESIDENTIAL

    if cn >= 1120650.0 and ground_rel_y > 14.0:
        return MICRO_CLAVAU, ARCH_RESIDENTIAL

    height = roof_rel_y - ground_rel_y
    if (ce >= 2594500.0 and cn < 1120350.0) or (height >= 12.5 and cn >= 1119900.0):
        return MICRO_VISSIGEN, ARCH_RESIDENTIAL

    return MICRO_SUBURBAN, ARCH_RESIDENTIAL


def _choose_building_palette(b_hash: int, micro_zone: int, objektart: str) -> dict[str, int]:
    """Select deterministic material palette IDs & structural material classes for a building."""
    crepis_choices = [
        PAL_CREPIS_OCHRE,
        PAL_CREPIS_CREAM,
        PAL_CREPIS_VENETIAN_RED,
        PAL_CREPIS_SAGE,
        PAL_CREPIS_SAND,
    ]
    shutter_choices = [PAL_SHUTTER_GREEN, PAL_SHUTTER_RED, PAL_SHUTTER_BROWN]

    if micro_zone == MICRO_FORTRESS:
        return {
            "plinth": PAL_PLINTH_STONE,
            "wall": PAL_FORTRESS_STONE,
            "interior": PAL_FORTRESS_STONE,
            "slab": PAL_CONCRETE_SLAB,
            "trim": PAL_STONE_TRIM,
            "roof": PAL_ROOF_LAUZES,
            "shutter": PAL_SHUTTER_BROWN,
            "wall_class": MAT_CLASS_FORTRESS_STONE,
            "roof_class": MAT_CLASS_FORTRESS_STONE,
            "plinth_class": MAT_CLASS_FORTRESS_STONE,
        }
    if micro_zone == MICRO_OLD_TOWN:
        return {
            "plinth": PAL_PLINTH_STONE,
            "wall": crepis_choices[b_hash % len(crepis_choices)],
            "interior": PAL_INTERIOR_PLASTER,
            "slab": PAL_CONCRETE_SLAB,
            "trim": PAL_STONE_TRIM,
            "roof": PAL_ROOF_LAUZES if (b_hash // 5) % 4 == 0 else PAL_ROOF_TERRACOTTA,
            "shutter": shutter_choices[(b_hash // 7) % len(shutter_choices)],
            "wall_class": MAT_CLASS_MASONRY,
            "roof_class": MAT_CLASS_MASONRY,
            "plinth_class": MAT_CLASS_FORTRESS_STONE,
        }
    if micro_zone == MICRO_CLAVAU:
        return {
            "plinth": PAL_PLINTH_STONE,
            "wall": crepis_choices[(b_hash + 1) % 3],  # ochre, cream, or venetian red / stone
            "interior": PAL_INTERIOR_PLASTER,
            "slab": PAL_CONCRETE_SLAB,
            "trim": PAL_STONE_TRIM,
            "roof": PAL_ROOF_TERRACOTTA,
            "shutter": shutter_choices[(b_hash // 3) % len(shutter_choices)],
            "wall_class": MAT_CLASS_MASONRY,
            "roof_class": MAT_CLASS_MASONRY,
            "plinth_class": MAT_CLASS_FORTRESS_STONE,
        }
    if micro_zone == MICRO_VISSIGEN:
        return {
            "plinth": PAL_CONCRETE_SLAB,
            "wall": PAL_CONCRETE_AGGREGATE,
            "interior": PAL_INTERIOR_PLASTER,
            "slab": PAL_CONCRETE_SLAB,
            "trim": PAL_CONCRETE_SLAB,
            "roof": PAL_ROOF_INDUSTRIAL,
            "shutter": PAL_SHUTTER_BROWN,
            "wall_class": MAT_CLASS_CONCRETE,
            "roof_class": MAT_CLASS_CONCRETE,
            "plinth_class": MAT_CLASS_CONCRETE,
        }
    if micro_zone == MICRO_RONQUOZ:
        is_glass = objektart in ("Treibhaus",)
        return {
            "plinth": PAL_CONCRETE_SLAB,
            "wall": PAL_CORRUGATED_STEEL if not is_glass else PAL_WINDOW_DARK_GLASS,
            "interior": PAL_CONCRETE_SLAB,
            "slab": PAL_CONCRETE_SLAB,
            "trim": PAL_CONCRETE_SLAB,
            "roof": PAL_ROOF_INDUSTRIAL,
            "shutter": PAL_SHUTTER_BROWN,
            "wall_class": MAT_CLASS_TIMBER_OR_GLASS if is_glass else MAT_CLASS_STEEL,
            "roof_class": MAT_CLASS_STEEL,
            "plinth_class": MAT_CLASS_CONCRETE,
        }
    if micro_zone == MICRO_CIVIC:
        return {
            "plinth": PAL_PLINTH_STONE,
            "wall": PAL_CREPIS_CREAM if b_hash % 2 == 0 else PAL_CREPIS_SAND,
            "interior": PAL_INTERIOR_PLASTER,
            "slab": PAL_CONCRETE_SLAB,
            "trim": PAL_STONE_TRIM,
            "roof": PAL_ROOF_LAUZES,
            "shutter": PAL_SHUTTER_GREEN,
            "wall_class": MAT_CLASS_MASONRY,
            "roof_class": MAT_CLASS_MASONRY,
            "plinth_class": MAT_CLASS_FORTRESS_STONE,
        }
    # Suburban
    return {
        "plinth": PAL_CONCRETE_SLAB,
        "wall": crepis_choices[(b_hash // 3) % len(crepis_choices)],
        "interior": PAL_INTERIOR_PLASTER,
        "slab": PAL_CONCRETE_SLAB,
        "trim": PAL_STONE_TRIM,
        "roof": PAL_ROOF_TERRACOTTA if (b_hash % 3) != 0 else PAL_ROOF_LAUZES,
        "shutter": shutter_choices[(b_hash // 5) % len(shutter_choices)],
        "wall_class": MAT_CLASS_MASONRY,
        "roof_class": MAT_CLASS_MASONRY,
        "plinth_class": MAT_CLASS_CONCRETE,
    }


def _material_hp_density(mat_class: int) -> tuple[float, float]:
    """Return (hp_per_m3_scale, density_kg_per_m3) for deterministic zone HP & mass."""
    return {
        MAT_CLASS_FORTRESS_STONE: (55.0, 2450.0),
        MAT_CLASS_CONCRETE: (42.0, 2350.0),
        MAT_CLASS_MASONRY: (26.0, 1850.0),
        MAT_CLASS_STEEL: (32.0, 950.0),
        MAT_CLASS_TIMBER_OR_GLASS: (14.0, 500.0),
    }[mat_class]


# ---------------------------------------------------------------------------
# Footprint & Wall Bay / Slab / Roof Builders
# ---------------------------------------------------------------------------
def _extract_footprint_polygons(
    fl_rtd: list[np.ndarray],
    w_rtd: list[np.ndarray],
    r_rtd: list[np.ndarray],
    s_rtd: list[np.ndarray],
    simplify_tol: float,
) -> list[Polygon]:
    polys: list[Polygon] = []
    for src in (fl_rtd, s_rtd, r_rtd):
        if not src:
            continue
        for face in src:
            if len(face) < 3:
                continue
            p = Polygon(face[:, [0, 2]])
            if not p.is_valid:
                p = p.buffer(0)
            if not p.is_empty and p.area > 0.25:
                polys.append(p)
        if polys:
            break

    if not polys and w_rtd:
        for face in w_rtd:
            if len(face) < 2:
                continue
            # Project wall bounding rectangle / polyline buffered in XZ
            pts_xz = face[:, [0, 2]]
            ls = shapely.LineString(pts_xz)
            bp = ls.buffer(0.35, cap_style="square")
            if not bp.is_empty and bp.area > 0.25:
                polys.append(bp)

    if not polys:
        return []

    merged = unary_union(polys)
    geoms = list(merged.geoms) if hasattr(merged, "geoms") else [merged]
    out: list[Polygon] = []
    for g in geoms:
        if not isinstance(g, Polygon) or g.is_empty or g.area < 1.0:
            continue
        gs = g.simplify(simplify_tol, preserve_topology=True)
        if isinstance(gs, MultiPolygon):
            gs = max(gs.geoms, key=lambda item: item.area)
        cleaned = _clean_polygon_2d(gs if isinstance(gs, Polygon) and gs.area >= 1.0 else g, min_area=1.0)
        if cleaned is not None:
            out.append(cleaned)
    out.sort(key=lambda p: p.area, reverse=True)
    return [p for p in out[:4] if p.area >= 3.0] or out[:1]


def _partition_ring_into_wall_chains(
    plinth_fp: Polygon,
    max_bays: int,
    base_bay_len: float,
    subdivide_long: bool = True,
) -> list[list[tuple[float, float]]]:
    """
    Partition 100% of plinth_fp's outer perimeter ring into <= max_bays contiguous edge chains
    (never dropping or truncating edges).
    Each returned chain is [p_0, p_1, ..., p_k] (k >= 1 edges) in CCW ring traversal order.
    """
    raw_pts = list(plinth_fp.exterior.coords[:-1])
    pts: list[tuple[float, float]] = []
    for p in raw_pts:
        if not pts or math.hypot(p[0] - pts[-1][0], p[1] - pts[-1][1]) >= 0.05:
            pts.append((float(p[0]), float(p[1])))
    while len(pts) > 3 and math.hypot(pts[0][0] - pts[-1][0], pts[0][1] - pts[-1][1]) < 0.05:
        pts.pop()
    if len(pts) < 3:
        minx, minz, maxx, maxz = plinth_fp.bounds
        pts = [(minx, minz), (maxx, minz), (maxx, maxz), (minx, maxz)]

    m = len(pts)
    elens = [math.hypot(pts[(k + 1) % m][0] - pts[k][0], pts[(k + 1) % m][1] - pts[k][1]) for k in range(m)]

    if m <= max_bays:
        # Subdivide unusually long single edges only within remaining bay slack
        slack = max(0, max_bays - m)
        chains: list[list[tuple[float, float]]] = []
        for k in range(m):
            ax, az = pts[k]
            bx, bz = pts[(k + 1) % m]
            elen = elens[k]
            n_sub = 1
            if subdivide_long and slack > 0 and elen > base_bay_len * 1.15:
                want_sub = min(slack + 1, max(1, int(math.ceil(elen / base_bay_len))))
                n_sub = want_sub
                slack -= (n_sub - 1)
            for s in range(n_sub):
                t0 = s / n_sub
                t1 = (s + 1) / n_sub
                p0 = (ax + (bx - ax) * t0, az + (bz - az) * t0)
                p1 = (ax + (bx - ax) * t1, az + (bz - az) * t1)
                chains.append([p0, p1])
        return chains

    # M > max_bays: partition all M consecutive edges evenly by arc length into max_bays chains
    cum = [0.0]
    for elen in elens:
        cum.append(cum[-1] + elen)
    total_perim = cum[-1]
    splits = [0]
    cur = 0
    for b in range(1, max_bays):
        target = total_perim * (b / max_bays)
        lo = cur + 1
        hi = m - (max_bays - b)
        best = min(range(lo, hi + 1), key=lambda idx: abs(cum[idx] - target))
        splits.append(best)
        cur = best
    splits.append(m)

    chains = []
    for b in range(max_bays):
        a, c = splits[b], splits[b + 1]
        chains.append([pts[idx % m] for idx in range(a, c + 1)])
    return chains


def _build_multi_edge_wall_bay_geometry(
    chain_pts: list[tuple[float, float]],
    plinth_fp: Polygon,
    y_bot: float,
    y_top: float,
    wall_thick: float,
    pal: dict[str, int],
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """
    Extrude a contiguous multi-edge perimeter chain into a closed, watertight 2-manifold WallBay
    volume spanning [y_bot, y_top] and lying inward from the outer perimeter inside plinth_fp.
    """
    ls = LineString(chain_pts)
    band = ls.buffer(wall_thick, cap_style="flat", join_style="mitre", mitre_limit=2.0)
    w2d = band.intersection(plinth_fp)
    if w2d.is_empty:
        w2d = band
    if isinstance(w2d, MultiPolygon):
        w2d = w2d.buffer(0.02, join_style="bevel").buffer(-0.02, join_style="bevel")

    if isinstance(w2d, Polygon):
        raw_polys = [w2d] if w2d.area >= 0.02 else []
    else:
        raw_polys = [g for g in getattr(w2d, "geoms", []) if isinstance(g, Polygon) and g.area >= 0.02]

    if not raw_polys:
        fallback = ls.buffer(wall_thick, cap_style="flat", join_style="bevel").intersection(plinth_fp)
        raw_polys = [fallback] if isinstance(fallback, Polygon) and not fallback.is_empty else [
            g for g in getattr(fallback, "geoms", []) if isinstance(g, Polygon) and g.area >= 0.02
        ]

    raw_polys.sort(key=lambda p: p.area, reverse=True)
    kept: list[Polygon] = []
    for rp in raw_polys:
        cleaned = _clean_polygon_2d(rp.simplify(0.15, preserve_topology=True), min_area=0.02) or _clean_polygon_2d(rp, min_area=0.02)
        if cleaned is None:
            continue
        if kept and (cleaned.area < 0.15 or cleaned.buffer(-0.17).is_empty):
            continue
        if not kept or all(cleaned.distance(k) > 0.05 for k in kept):
            kept.append(cleaned)
    if not kept:
        kept = [_clean_polygon_2d(band, min_area=0.01) or box(*ls.buffer(wall_thick * 0.5).bounds)]

    u_xz = np.array([1.0, 0.0, 0.0], dtype=np.float64)
    v_xz = np.array([0.0, 0.0, -1.0], dtype=np.float64)
    n_up = np.array([0.0, 1.0, 0.0], dtype=np.float64)
    origin = np.array([0.0, y_bot, 0.0], dtype=np.float64)
    h = y_top - y_bot

    parts = []
    for kp in kept:
        ext = [(x, -z) for x, z in kp.exterior.coords]
        holes = [[(x, -z) for x, z in hole.coords] for hole in kp.interiors]
        uv_poly = Polygon(ext, holes)
        parts.append(extrude_2d_poly_prism(
            origin, u_xz, v_xz, n_up, uv_poly,
            0.0, h,
            mat_top=pal["wall"], mat_bot=pal["wall"], mat_side=pal["wall"],
            ao_top=225, ao_bot=185, ao_side=215,
        ))
    return _concat_parts(parts) if len(parts) > 1 else parts[0]


def _build_wall_bay_geometry(
    sa_xz: np.ndarray,
    sb_xz: np.ndarray,
    bay_len: float,
    y_bot: float,
    y_top: float,
    wall_thick: float,
    pal: dict[str, int],
    micro_zone: int,
    allow_details: bool,
) -> tuple[
    tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray],
    tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray],
    bool,
]:
    """
    Construct one watertight WallBayZone (render_parts, col_parts, has_windows).
    Frame:
      tangent t = (sb - sa) / bay_len = (tx, 0, tz)
      u_axis = (-tx, 0, -tz)
      v_axis = (0, 1, 0)
      n_axis = cross(u_axis, v_axis) = (tz, 0, -tx)  [OUTWARD]
      origin = (sb_xz[0], y_bot, sb_xz[1]) so u spans [0, bay_len], v spans [0, h]
    """
    tx = (sb_xz[0] - sa_xz[0]) / bay_len
    tz = (sb_xz[1] - sa_xz[1]) / bay_len
    u_axis = np.array([-tx, 0.0, -tz], dtype=np.float64)
    v_axis = np.array([0.0, 1.0, 0.0], dtype=np.float64)
    n_axis = np.array([tz, 0.0, -tx], dtype=np.float64)  # outward
    origin = np.array([sb_xz[0], y_bot, sb_xz[1]], dtype=np.float64)
    h = y_top - y_bot

    col_parts = make_box_prism(
        origin, u_axis, v_axis, n_axis,
        0.0, bay_len, 0.0, h, -wall_thick, 0.0,
        pal["wall"], pal["interior"], pal["wall"],
    )

    if not allow_details or bay_len < 2.2 or h < 2.25:
        return col_parts, col_parts, False

    # Compute window openings within [0..bay_len] x [0..h]
    # Keep 1 crisp window on normal bays (2 on wide >=10m hero facades) to hold <= 16 MiB RCGA city budget
    if micro_zone == MICRO_FORTRESS:
        n_win = 1 if bay_len < 10.0 else 2
        win_w = min(0.75, (bay_len - 1.0) / n_win * 0.36)
        win_h = min(1.75, h * 0.56)
    elif micro_zone == MICRO_RONQUOZ:
        n_win = 1
        win_w = min(2.40, (bay_len - 1.2) * 0.50)
        win_h = min(1.25, h * 0.40)
    else:
        n_win = 1 if (bay_len < 10.0 or micro_zone not in (MICRO_OLD_TOWN, MICRO_FORTRESS)) else 2
        win_w = min(1.25, (bay_len - 0.9) / n_win * 0.42)
        win_h = min(1.42, h * 0.52)

    if win_w < 0.50 or win_h < 0.70:
        return col_parts, col_parts, False

    vc = h * 0.54
    wv0 = max(0.45, vc - win_h * 0.5)
    wv1 = min(h - 0.35, vc + win_h * 0.5)
    if wv1 - wv0 < 0.65:
        return col_parts, col_parts, False

    step_u = (bay_len - 0.8) / n_win
    holes: list[list[tuple[float, float]]] = []
    win_boxes: list[tuple[float, float, float, float]] = []
    for wi in range(n_win):
        uc = 0.4 + (wi + 0.5) * step_u
        wu0 = uc - win_w * 0.5
        wu1 = uc + win_w * 0.5
        if wu0 < 0.38 or wu1 > bay_len - 0.38:
            continue
        holes.append([(wu0, wv0), (wu0, wv1), (wu1, wv1), (wu1, wv0)])  # CW hole
        win_boxes.append((wu0, wu1, wv0, wv1))

    if not holes:
        return col_parts, col_parts, False

    # Inner solid wall backing: [-wall_thick .. -0.19] (thickness >= 0.23m)
    parts: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = []
    parts.append(make_box_prism(
        origin, u_axis, v_axis, n_axis,
        0.0, bay_len, 0.0, h, -wall_thick, -0.19,
        pal["wall"], pal["interior"], pal["wall"],
        ao_front=175, ao_back=195, ao_side=195,
    ))

    # Outer pierced facade frame: [-0.22 .. 0.00] (0.22m reveal depth, 3cm overlap with inner wall)
    outer_poly = Polygon([(0.0, 0.0), (bay_len, 0.0), (bay_len, h), (0.0, h)], holes)
    parts.append(extrude_2d_poly_prism(
        origin, u_axis, v_axis, n_axis, outer_poly,
        -0.22, 0.0,
        mat_top=pal["wall"], mat_bot=pal["wall"], mat_side=pal["trim"],
        ao_top=235, ao_bot=190, ao_side=155,
    ))

    # Window glass backing + selective stone sills / lintels / Old Town shutters
    for wi_idx, (wu0, wu1, wv0_i, wv1_i) in enumerate(win_boxes):
        parts.append(make_box_prism(
            origin, u_axis, v_axis, n_axis,
            wu0 - 0.02, wu1 + 0.02, wv0_i - 0.02, wv1_i + 0.02, -0.205, -0.16,
            PAL_WINDOW_DARK_GLASS, PAL_WINDOW_DARK_GLASS, PAL_WINDOW_DARK_GLASS,
            ao_front=190, ao_back=160, ao_side=150,
        ))

        if micro_zone in (MICRO_OLD_TOWN, MICRO_FORTRESS, MICRO_CIVIC):
            parts.append(make_box_prism(
                origin, u_axis, v_axis, n_axis,
                wu0 - 0.06, wu1 + 0.06, max(0.05, wv0_i - 0.12), wv0_i - 0.015, -0.03, 0.09,
                pal["trim"], pal["trim"], pal["trim"],
                ao_front=235, ao_back=180, ao_side=200,
            ))

        if micro_zone == MICRO_OLD_TOWN and wi_idx == 0 and bay_len >= 4.2 and step_u >= 2.8:
            sh_w = min(0.36, win_w * 0.40)
            if wu0 - sh_w - 0.06 > 0.12 and wu1 + sh_w + 0.06 < bay_len - 0.12:
                parts.append(make_box_prism(
                    origin, u_axis, v_axis, n_axis,
                    wu0 - sh_w - 0.04, wu0 - 0.03, wv0_i + 0.03, wv1_i - 0.03, -0.02, 0.045,
                    pal["shutter"], pal["shutter"], pal["shutter"],
                    ao_front=220, ao_back=170, ao_side=185,
                ))
                parts.append(make_box_prism(
                    origin, u_axis, v_axis, n_axis,
                    wu1 + 0.03, wu1 + sh_w + 0.04, wv0_i + 0.03, wv1_i - 0.03, -0.02, 0.045,
                    pal["shutter"], pal["shutter"], pal["shutter"],
                    ao_front=220, ao_back=170, ao_side=185,
                ))

    return _concat_parts(parts), col_parts, True


def _build_roof_zones(
    r_oriented: list[np.ndarray],
    footprints: list[Polygon],
    eave_y: float,
    bldg_center_xz: np.ndarray,
    pal: dict[str, int],
    max_roof_zones: int,
    micro_zone: int,
    objektart: str,
) -> list[tuple[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray], tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray], np.ndarray]]:
    """
    Build closed 2-manifold extruded roof plate zones (>= 0.32m thick).
    Returns list of (render_parts, col_parts, centroid_xyz).
    """
    if objektart == "Mauer gross" or max_roof_zones <= 0:
        return []

    roof_mat = pal["roof"]
    roof_thick = 0.34
    out: list[tuple[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray], tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray], np.ndarray]] = []

    if r_oriented:
        # Merge coplanar roof faces into planar polygons in local (u, v, n) frame relative to building centroid
        bldg_ref = np.array([bldg_center_xz[0], eave_y, bldg_center_xz[1]], dtype=np.float64)
        groups: dict[tuple[int, int, int, int], list[tuple[np.ndarray, np.ndarray]]] = defaultdict(list)
        for f in r_oriented:
            if len(f) < 3:
                continue
            p0 = f
            p1 = np.roll(f, -1, axis=0)
            n = np.array([
                np.sum((p0[:, 1] - p1[:, 1]) * (p0[:, 2] + p1[:, 2])),
                np.sum((p0[:, 2] - p1[:, 2]) * (p0[:, 0] + p1[:, 0])),
                np.sum((p0[:, 0] - p1[:, 0]) * (p0[:, 1] + p1[:, 1])),
            ], dtype=np.float64)
            ln = float(np.linalg.norm(n))
            if ln < 1e-8:
                continue
            n /= ln
            if n[1] < 0.0:
                n = -n
            d = float(np.dot(n, f[0] - bldg_ref))
            key = (int(round(n[0] * 16.0)), int(round(n[1] * 16.0)), int(round(n[2] * 16.0)), int(round(d * 2.0)))
            groups[key].append((f, n))

        up = np.array([0.0, 1.0, 0.0], dtype=np.float64)
        planes: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, Polygon]] = []
        for raw_items in groups.values():
            # Split bucket into strictly coplanar clusters (abs(dot(n, v - origin)) <= 0.40 m)
            sub_clusters: list[list[tuple[np.ndarray, np.ndarray]]] = []
            for f, fn in raw_items:
                placed = False
                for cl in sub_clusters:
                    ref_pt = cl[0][0][0]
                    ref_n = cl[0][1]
                    if float(np.max(np.abs((f - ref_pt) @ ref_n))) <= 0.40:
                        cl.append((f, fn))
                        placed = True
                        break
                if not placed:
                    sub_clusters.append([(f, fn)])
            for items in sub_clusters:
                n_avg = np.mean([it[1] for it in items], axis=0)
                ln = float(np.linalg.norm(n_avg))
                if ln < 1e-8:
                    continue
                n_axis = n_avg / ln
                if n_axis[1] < 0.05:
                    continue  # skip tiny vertical fascia slivers in roof layer
                origin = items[0][0][0]
                if abs(n_axis[1]) < 0.9:
                    u_axis = np.cross(up, n_axis)
                else:
                    u_axis = np.cross(np.array([0.0, 0.0, -1.0]), n_axis)
                u_axis /= np.linalg.norm(u_axis)
                # Ensure right-handed: cross(u_axis, v_axis) == n_axis -> v_axis = cross(n_axis, u_axis)
                v_axis = np.cross(n_axis, u_axis)

                polys = []
                for f, _ in items:
                    rel = f - origin
                    pts2 = np.column_stack([rel @ u_axis, rel @ v_axis])
                    p = Polygon(pts2)
                    if not p.is_valid:
                        p = p.buffer(0)
                    if not p.is_empty and p.area > 0.08:
                        polys.append(p)
                if not polys:
                    continue
                merged = unary_union(polys)
                geoms = list(merged.geoms) if hasattr(merged, "geoms") else [merged]
                for g in geoms:
                    if isinstance(g, Polygon) and g.area > 0.8:
                        simp_r = 0.65 if micro_zone in (MICRO_FORTRESS, MICRO_OLD_TOWN, MICRO_CIVIC) else 1.65
                        gs = g.simplify(simp_r, preserve_topology=True)
                        if isinstance(gs, Polygon) and gs.area > 0.8:
                            g = gs
                        # Add gentle eave overhang on pitched slopes for hero roofs
                        if n_axis[1] < 0.97 and g.area > 35.0 and micro_zone in (MICRO_OLD_TOWN, MICRO_FORTRESS, MICRO_CIVIC):
                            gb = g.buffer(0.22, join_style="bevel")
                            if isinstance(gb, Polygon) and gb.area > g.area * 0.9:
                                g = gb
                        planes.append((origin, u_axis, v_axis, n_axis, g))

        # Select planes keeping highest-elevation peaks/spires FIRST so towers aren't truncated,
        # then largest-area slopes up to max_roof_zones.
        def plane_max_y(item) -> float:
            orig, u_ax, v_ax, _, poly = item
            pts2 = np.array(poly.exterior.coords)
            ys = orig[1] + pts2[:, 0] * u_ax[1] + pts2[:, 1] * v_ax[1]
            return float(ys.max())

        by_height = sorted(planes, key=plane_max_y, reverse=True)
        by_area = sorted(planes, key=lambda item: item[4].area, reverse=True)
        selected: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, Polygon]] = []
        seen_ids: set[int] = set()
        # Keep top 2 highest roof planes (spires/belltowers) when max_roof_zones >= 2
        for item in by_height[: (2 if max_roof_zones >= 2 else 1)]:
            selected.append(item)
            seen_ids.add(id(item))
        for item in by_area:
            if len(selected) >= max_roof_zones:
                break
            if id(item) not in seen_ids:
                selected.append(item)
                seen_ids.add(id(item))

        for origin, u_axis, v_axis, n_axis, poly in selected:
            parts = extrude_2d_poly_prism(
                origin, u_axis, v_axis, n_axis, poly,
                -roof_thick, 0.0,
                mat_top=roof_mat, mat_bot=pal["trim"], mat_side=pal["trim"],
                ao_top=245, ao_bot=165, ao_side=200,
            )
            l2_roof_tol = 2.4 if micro_zone in (MICRO_FORTRESS, MICRO_OLD_TOWN, MICRO_CIVIC) else 4.0
            l2_poly_s = poly.simplify(l2_roof_tol, preserve_topology=True)
            l2_poly = _clean_polygon_2d(l2_poly_s if isinstance(l2_poly_s, Polygon) else poly, min_area=0.8) or poly
            l2_roof_parts = extrude_2d_poly_prism(
                origin, u_axis, v_axis, n_axis, l2_poly,
                -roof_thick, 0.0,
                mat_top=roof_mat, mat_bot=roof_mat, mat_side=roof_mat,
            )
            rp = poly.representative_point()
            c3 = origin + rp.x * u_axis + rp.y * v_axis
            out.append((parts, (parts[0], parts[1], l2_roof_parts[0], parts[3]), c3))

    if not out and footprints:
        # Flat roof slab cap over footprints
        origin = np.array([0.0, eave_y, 0.0], dtype=np.float64)
        u_axis = np.array([1.0, 0.0, 0.0], dtype=np.float64)
        v_axis = np.array([0.0, 0.0, -1.0], dtype=np.float64)
        n_axis = np.array([0.0, 1.0, 0.0], dtype=np.float64)
        for fp in footprints[:max_roof_zones]:
            ext = [(x, -z) for x, z in fp.exterior.coords]
            holes = [[(x, -z) for x, z in h.coords] for h in fp.interiors]
            uv_poly = Polygon(ext, holes)
            parts = extrude_2d_poly_prism(
                origin, u_axis, v_axis, n_axis, uv_poly,
                0.0, roof_thick,
                mat_top=roof_mat, mat_bot=pal["slab"], mat_side=pal["trim"],
                ao_top=240, ao_bot=175, ao_side=205,
            )
            l2_roof_tol = 2.2 if micro_zone in (MICRO_FORTRESS, MICRO_OLD_TOWN, MICRO_CIVIC) else 4.0
            l2_fp_s = uv_poly.simplify(l2_roof_tol, preserve_topology=True)
            l2_uv = _clean_polygon_2d(l2_fp_s if isinstance(l2_fp_s, Polygon) else uv_poly, min_area=0.8) or uv_poly
            l2_roof_parts = extrude_2d_poly_prism(
                origin, u_axis, v_axis, n_axis, l2_uv,
                0.0, roof_thick,
                mat_top=roof_mat, mat_bot=roof_mat, mat_side=roof_mat,
            )
            rp = fp.representative_point()
            c3 = np.array([rp.x, eave_y + roof_thick * 0.5, rp.y], dtype=np.float64)
            out.append((parts, (parts[0], parts[1], l2_roof_parts[0], parts[3]), c3))

    return out


def _sample_terrain_over_polygons(
    polys: list[Polygon], sample_terrain_fn
) -> tuple[float, float]:
    """Sample terrain height across every polygon's exterior/interior vertices plus 5x5 interior grid."""
    xs_list: list[float] = []
    zs_list: list[float] = []
    for p in polys:
        for x, z in p.exterior.coords:
            xs_list.append(float(x))
            zs_list.append(float(z))
        for ring in p.interiors:
            for x, z in ring.coords:
                xs_list.append(float(x))
                zs_list.append(float(z))
        minx, minz, maxx, maxz = p.bounds
        gx = np.linspace(minx, maxx, 5)
        gz = np.linspace(minz, maxz, 5)
        mx, mz = np.meshgrid(gx, gz)
        for px, pz in zip(mx.ravel(), mz.ravel()):
            xs_list.append(float(px))
            zs_list.append(float(pz))
    vals = sample_terrain_fn(np.asarray(xs_list, dtype=np.float64), np.asarray(zs_list, dtype=np.float64))
    return float(np.min(vals)), float(np.max(vals))


# ---------------------------------------------------------------------------
# Main Building Decomposer -> CgaBuildingResult (<= 64 zones, DAG, watertight)
# ---------------------------------------------------------------------------
def build_cga_building(
    building_id: int,
    egid: int,
    uuid: str,
    name: str,
    objektart: str,
    pts_enz: np.ndarray,
    w_rtd: list[np.ndarray],
    r_rtd: list[np.ndarray],
    fl_rtd: list[np.ndarray],
    s_rtd: list[np.ndarray],
    sample_terrain_fn,
    tx: int,
    tz: int,
    local_slot: int,
) -> CgaBuildingResult:
    all_pts = np.vstack(w_rtd + r_rtd + fl_rtd + s_rtd)
    raw_min_y = float(all_pts[:, 1].min())
    raw_max_y = float(all_pts[:, 1].max())
    b_hash = int.from_bytes(hashlib.blake2b(uuid.encode("utf-8"), digest_size=4).digest(), "little")

    micro_zone, arch_style = classify_sion_micro_zone(objektart, name, pts_enz, r_rtd, raw_min_y, raw_max_y)
    pal = _choose_building_palette(b_hash, micro_zone, objektart)

    simplify_tol = 0.30 if micro_zone in (MICRO_FORTRESS, MICRO_OLD_TOWN, MICRO_CIVIC) else 0.75
    footprints = _extract_footprint_polygons(fl_rtd, w_rtd, r_rtd, s_rtd, simplify_tol=simplify_tol)
    if not footprints:
        xmin, zmin = float(all_pts[:, 0].min()), float(all_pts[:, 2].min())
        xmax, zmax = float(all_pts[:, 0].max()), float(all_pts[:, 2].max())
        footprints = [_clean_polygon_2d(box(xmin, zmin, max(xmin + 1.5, xmax), max(zmin + 1.5, zmax))) or box(xmin, zmin, xmin + 2.0, zmin + 2.0)]

    if len(footprints) > 1:
        fused = unary_union([fp.buffer(0.12, join_style="mitre") for fp in footprints]).buffer(-0.12, join_style="mitre")
        f_geoms = list(fused.geoms) if hasattr(fused, "geoms") else [fused]
        cleaned_f = []
        for g in f_geoms:
            if isinstance(g, Polygon):
                pc = _clean_polygon_2d(g, min_area=1.5)
                if pc is not None:
                    cleaned_f.append(pc)
        if cleaned_f:
            cleaned_f.sort(key=lambda p: p.area, reverse=True)
            footprints = cleaned_f

    primary_fp = footprints[0]
    fp_cx, fp_cz = primary_fp.centroid.x, primary_fp.centroid.y
    bldg_center_xz = np.array([fp_cx, fp_cz], dtype=np.float64)

    # Final Plinth polygons (NO minimum_rotated_rectangle expansion; secondary parts kept strictly separated)
    plinth_tol = 0.95 if micro_zone in (MICRO_FORTRESS, MICRO_OLD_TOWN, MICRO_CIVIC) else 2.20
    plinth_fps: list[Polygon] = []
    for fp in footprints:
        ps = fp.simplify(plinth_tol, preserve_topology=True)
        pc = _clean_polygon_2d(ps if isinstance(ps, Polygon) else fp, min_area=1.2) or fp
        if not plinth_fps or all(pc.distance(prev) > 0.25 for prev in plinth_fps):
            plinth_fps.append(pc)
    plinth_fps.sort(key=lambda p: p.area, reverse=True)
    plinth_fp = plinth_fps[0]

    # Sample terrain height across the FINAL baked Plinth footprint polygons
    terrain_min_y, terrain_max_y = _sample_terrain_over_polygons(plinth_fps, sample_terrain_fn)

    # Plinth anchors strictly -4.0m below the lowest terrain under the final Plinth polygon
    plinth_bot_y = min(raw_min_y, terrain_min_y) - SKIRT_DEPTH_M

    # Wall top (eave_y)
    if w_rtd:
        w_pts = np.vstack(w_rtd)
        eave_y = float(np.percentile(w_pts[:, 1], 95))
    elif r_rtd:
        r_pts = np.vstack(r_rtd)
        eave_y = float(r_pts[:, 1].min())
    else:
        eave_y = raw_max_y

    # Handle underground / ultra-low structures cleanly
    if objektart == "Unterirdisches Gebaeude" or (raw_max_y - raw_min_y < 1.3 and not w_rtd):
        plinth_top_y = max(raw_max_y, terrain_min_y + 0.8, plinth_bot_y + 2.0)
        eave_y = plinth_top_y
    else:
        plinth_top_y = min(eave_y - 1.4, max(raw_min_y + 0.55, min(terrain_max_y + 0.35, raw_min_y + 2.4)))
        if plinth_top_y <= plinth_bot_y + 1.0:
            plinth_top_y = plinth_bot_y + 1.5
        if eave_y < plinth_top_y + 1.2 and w_rtd:
            eave_y = plinth_top_y + 2.4

    zones: list[CgaZoneMesh] = []

    def add_zone(
        zone_kind: int,
        mat_class: int,
        flags: int,
        support_mask: int,
        render_parts: tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray],
        col_parts: tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray],
    ) -> int:
        z_idx = len(zones)
        assert z_idx < MAX_ZONES_PER_BUILDING, f"Zone count overflow on {uuid}"
        r_tris, r_mats, r_ao, r_uvs = render_parts
        c_tris, c_mats, _, _ = col_parts
        c_pts = c_tris.reshape(-1, 3)
        bmin = c_pts.min(axis=0)
        bmax = c_pts.max(axis=0)
        ext = np.maximum(bmax - bmin, 0.1)
        vol = float(ext[0] * ext[1] * ext[2])
        if zone_kind == ZONE_WALL_BAY:
            eff_vol = float(max(ext[0], ext[2]) * ext[1] * 0.45)
        elif zone_kind == ZONE_FLOOR_SLAB or zone_kind == ZONE_ROOF_SEGMENT:
            eff_vol = float(ext[0] * ext[2] * 0.30)
        else:
            eff_vol = vol * 0.45
        hp_scale, density = _material_hp_density(mat_class)
        max_hp = float(max(120.0, min(8500.0, eff_vol * hp_scale)))
        mass_kg = float(max(250.0, eff_vol * density))
        zones.append(CgaZoneMesh(
            zone_index=z_idx,
            zone_kind=zone_kind,
            material_class=mat_class,
            flags=flags,
            support_mask=support_mask,
            max_hp=max_hp,
            mass_kg=mass_kg,
            bounds_min=bmin,
            bounds_max=bmax,
            render_tris=r_tris,
            render_mats=r_mats,
            render_ao=r_ao,
            render_uvs=r_uvs,
            col_tris=c_tris,
            col_mats=c_mats,
        ))
        return z_idx

    # Helper to extrude XZ shapely Polygon over [y0, y1]
    u_xz = np.array([1.0, 0.0, 0.0], dtype=np.float64)
    v_xz = np.array([0.0, 0.0, -1.0], dtype=np.float64)
    n_up = np.array([0.0, 1.0, 0.0], dtype=np.float64)

    def fp_to_uv(fp_poly: Polygon) -> Polygon:
        ext = [(x, -z) for x, z in fp_poly.exterior.coords]
        holes = [[(x, -z) for x, z in h.coords] for h in fp_poly.interiors]
        return Polygon(ext, holes)

    # 1. Zone 0: Plinth / Foundation (IsGroundAnchored = true) across all footprint components
    plinth_parts_list = [
        extrude_2d_poly_prism(
            np.array([0.0, plinth_bot_y, 0.0]), u_xz, v_xz, n_up, fp_to_uv(pfp),
            0.0, plinth_top_y - plinth_bot_y,
            mat_top=pal["slab"], mat_bot=pal["plinth"], mat_side=pal["plinth"],
            ao_top=195, ao_bot=140, ao_side=165,
        )
        for pfp in plinth_fps
    ]
    plinth_parts = _concat_parts(plinth_parts_list)
    plinth_idx = add_zone(
        ZONE_PLINTH, pal["plinth_class"],
        ZONE_FLAG_GROUND_ANCHORED | ZONE_FLAG_EXTERIOR,
        0, plinth_parts, plinth_parts,
    )
    plinth_bit = 1 << plinth_idx

    wall_h = max(0.0, eave_y - plinth_top_y)
    # Only explicit open canopies / sheds without enclosing walls skip WallBays
    is_canopy_only = objektart in ("Offenes Gebaeude", "Flugdach")
    is_mauer = (objektart == "Mauer gross")

    # Build real-footprint + pitched-roof watertight LOD2 solids
    lod2_solids: list[tuple[np.ndarray, int]] = []
    lod2_body_h = max(1.0, eave_y - plinth_bot_y - 0.02)
    l2_simp = 2.2 if micro_zone in (MICRO_FORTRESS, MICRO_CIVIC, MICRO_OLD_TOWN) else 4.5
    l2_wings = plinth_fps if micro_zone in (MICRO_FORTRESS, MICRO_CIVIC) else plinth_fps[:1]
    for pfp in l2_wings:
        l2_fp = pfp.simplify(l2_simp, preserve_topology=True)
        l2_fp = _clean_polygon_2d(l2_fp if isinstance(l2_fp, Polygon) else pfp, min_area=1.0) or pfp
        l2_t, _, _, _ = extrude_2d_poly_prism(
            np.array([0.0, plinth_bot_y, 0.0]), u_xz, v_xz, n_up, fp_to_uv(l2_fp),
            0.0, lod2_body_h,
            mat_top=pal["wall"], mat_bot=pal["wall"], mat_side=pal["wall"],
        )
        lod2_solids.append((l2_t, pal["wall"]))

    # Early exit for low/underground single-zone structures
    if wall_h < 0.9 and not r_rtd:
        c_pts = np.vstack([z.col_tris.reshape(-1, 3) for z in zones])
        lod2_tris_cat = np.concatenate([s[0] for s in lod2_solids], axis=0)
        lod2_mats_cat = np.concatenate([np.full(len(s[0]), s[1], dtype=np.uint8) for s in lod2_solids], axis=0)
        return CgaBuildingResult(
            building_id=building_id, egid=egid, uuid=uuid, name=name, objektart=objektart,
            micro_zone=micro_zone, arch_style=arch_style, tx=tx, tz=tz, local_slot=local_slot,
            bounds_min=c_pts.min(axis=0), bounds_max=c_pts.max(axis=0),
            ground_y=float(c_pts[:, 1].min()), roof_y=float(c_pts[:, 1].max()),
            ground_anchored_mask=plinth_bit, zones=zones,
            lod2_tris=lod2_tris_cat, lod2_mats=lod2_mats_cat, lod2_solids=lod2_solids,
        )

    # 2. Precompute Roof Zones so we know exact zone budget (keep spires & multi-wing roofs intact!)
    if is_mauer:
        max_roofs = 0
    elif micro_zone in (MICRO_FORTRESS, MICRO_CIVIC):
        max_roofs = 5
    else:
        max_roofs = 2
    roof_items = _build_roof_zones(
        r_rtd, plinth_fps, eave_y, bldg_center_xz, pal, max_roofs, micro_zone, objektart
    )
    n_roofs = len(roof_items)

    # 3. Canopy / Open Shed / zero-wall underground structures without walls (columns/core + roof)
    if is_canopy_only or wall_h < 1.2:
        # Add 1 InteriorCore pier supporting the roof
        minx, minz, maxx, maxz = plinth_fp.bounds
        cw = max(0.6, min(2.4, (maxx - minx) * 0.22))
        cd = max(0.6, min(2.4, (maxz - minz) * 0.22))
        core_top = max(plinth_top_y + 0.8, eave_y)
        core_parts = make_box_prism(
            np.array([fp_cx, plinth_top_y, fp_cz]), u_xz, v_xz, n_up,
            -cw * 0.5, cw * 0.5, -cd * 0.5, cd * 0.5, 0.0, core_top - plinth_top_y,
            pal["slab"], pal["slab"], pal["trim"],
        )
        core_idx = add_zone(ZONE_INTERIOR_CORE, pal["plinth_class"], 0, plinth_bit, core_parts, core_parts)
        core_bit = 1 << core_idx
        for r_render, r_col, _ in roof_items:
            if len(zones) >= MAX_ZONES_PER_BUILDING:
                break
            r_idx = add_zone(ZONE_ROOF_SEGMENT, pal["roof_class"], ZONE_FLAG_EXTERIOR, core_bit, r_render, r_render)
            lod2_solids.append((r_col[2], pal["roof"]))
    else:
        # 4. Standard Multi-Story Decomposition (Core + WallBays + FloorSlabs + Roofs)
        story_h_target = {
            MICRO_OLD_TOWN: 3.1,
            MICRO_CLAVAU: 3.0,
            MICRO_VISSIGEN: 2.9,
            MICRO_RONQUOZ: 4.0,
            MICRO_SUBURBAN: 3.0,
            MICRO_FORTRESS: 3.8,
            MICRO_CIVIC: 3.2,
        }[micro_zone]

        n_stories = max(1, int(round(wall_h / story_h_target)))
        hero_zone = micro_zone in (MICRO_OLD_TOWN, MICRO_FORTRESS, MICRO_CIVIC)
        raw_bays_len = max(3, len(plinth_fp.exterior.coords) - 1)

        # Cap structural tiers cleanly so total city RCGA + LOD2 fits well <= 16 MiB (and total sion <= 85 MiB)
        avail_for_stories = MAX_ZONES_PER_BUILDING - (2 + n_roofs)
        max_tiers = 4 if wall_h >= 25.0 else (3 if (hero_zone and wall_h >= 12.5) else (2 if ((hero_zone and wall_h >= 6.8) or wall_h >= 10.5) else 1))
        n_tiers = min(n_stories, max_tiers, max(1, avail_for_stories // max(4, min(raw_bays_len + 1, 5))))
        n_tiers = max(1, n_tiers)

        max_bays_per_tier = max(3, min(5 if hero_zone else 4, (avail_for_stories // n_tiers) - 1))

        perim = float(plinth_fp.exterior.length)
        base_bay_len = 15.0 if hero_zone else (22.0 if (is_mauer or micro_zone == MICRO_RONQUOZ or perim > 70.0) else 20.0)
        bay_chains = _partition_ring_into_wall_chains(plinth_fp, max_bays_per_tier, base_bay_len, subdivide_long=hero_zone)

        # 4a. InteriorCore zone (spans full height plinth_top_y .. eave_y - 0.15)
        minx, minz, maxx, maxz = plinth_fp.bounds
        cw = max(0.8, min(3.0, (maxx - minx) * 0.24))
        cd = max(0.8, min(3.0, (maxz - minz) * 0.24))
        core_h = max(0.8, wall_h - 0.15)
        core_parts = make_box_prism(
            np.array([fp_cx, plinth_top_y, fp_cz]), u_xz, v_xz, n_up,
            -cw * 0.5, cw * 0.5, -cd * 0.5, cd * 0.5, 0.0, core_h,
            pal["slab"], pal["slab"], pal["interior"],
            ao_front=185, ao_back=185, ao_side=185,
        )
        core_idx = add_zone(ZONE_INTERIOR_CORE, pal["plinth_class"], 0, plinth_bit, core_parts, core_parts)
        core_bit = 1 << core_idx

        wall_thick = 0.85 if is_mauer else (0.68 if micro_zone == MICRO_FORTRESS else 0.45)
        slab_inset = min(wall_thick * 0.45, 0.20)
        slab_polys_uv: list[Polygon] = []
        for pfp in (plinth_fp,):
            sfp = pfp.simplify(2.0 if hero_zone else 3.5, preserve_topology=True)
            if not isinstance(sfp, Polygon) or sfp.is_empty or sfp.area < 0.8:
                sfp = pfp
            sfp = sfp.buffer(-slab_inset, join_style="mitre")
            if not isinstance(sfp, (Polygon, MultiPolygon)) or sfp.is_empty:
                sfp = pfp.buffer(-0.05, join_style="mitre")
            sfp = sfp.intersection(pfp)
            geoms = list(sfp.geoms) if hasattr(sfp, "geoms") else [sfp]
            valid_geoms = [_clean_polygon_2d(g, min_area=0.6) for g in geoms if isinstance(g, Polygon)]
            valid_geoms = [g for g in valid_geoms if g is not None]
            if not valid_geoms:
                valid_geoms = [pfp]
            # Keep secondary sub-polygons strictly non-touching
            kept_geoms: list[Polygon] = []
            for vg in valid_geoms:
                if not kept_geoms or all(vg.distance(k) > 0.15 for k in kept_geoms):
                    kept_geoms.append(vg)
            for vg in kept_geoms:
                slab_polys_uv.append(fp_to_uv(vg))
        slab_thick = 0.28

        tier_h = wall_h / n_tiers
        prev_bay_indices: list[int] = []
        prev_bay_mids: list[np.ndarray] = []
        all_tier_supports_mask = plinth_bit | core_bit

        hero_zone = micro_zone in (MICRO_OLD_TOWN, MICRO_FORTRESS, MICRO_CIVIC)

        for t_idx in range(n_tiers):
            y0 = plinth_top_y + t_idx * tier_h
            y1 = plinth_top_y + (t_idx + 1) * tier_h
            bay_y_top = y1 - (slab_thick if not is_mauer else 0.0)
            if bay_y_top <= y0 + 0.6:
                bay_y_top = y1

            cur_bay_indices: list[int] = []
            cur_bay_mids: list[np.ndarray] = []
            for b_i, chain_pts in enumerate(bay_chains):
                if len(zones) >= MAX_ZONES_PER_BUILDING - n_roofs - 1:
                    break
                if len(chain_pts) == 2:
                    sa = np.array(chain_pts[0], dtype=np.float64)
                    sb = np.array(chain_pts[1], dtype=np.float64)
                    blen = float(np.linalg.norm(sb - sa))
                    want_win = (not is_mauer) and (
                        (hero_zone and blen >= 5.2 and t_idx == 0 and (b_i == 0 or (micro_zone in (MICRO_FORTRESS, MICRO_CIVIC) and b_i == 2 and blen >= 6.5)))
                        or (micro_zone in (MICRO_VISSIGEN, MICRO_CLAVAU, MICRO_SUBURBAN) and blen >= 22.0 and b_i == 0 and t_idx == 0)
                    )
                    r_parts, c_parts, has_win = _build_wall_bay_geometry(
                        sa, sb, blen, y0, bay_y_top, wall_thick, pal, micro_zone,
                        allow_details=want_win,
                    )
                    bay_mid = 0.5 * (sa + sb)
                else:
                    r_parts = _build_multi_edge_wall_bay_geometry(
                        chain_pts, plinth_fp, y0, bay_y_top, wall_thick, pal
                    )
                    c_parts = r_parts
                    has_win = False
                    mp = LineString(chain_pts).interpolate(0.5, normalized=True)
                    bay_mid = np.array([mp.x, mp.y], dtype=np.float64)
                if t_idx == 0:
                    sup_mask = plinth_bit
                else:
                    sup_idx = prev_bay_indices[min(b_i, len(prev_bay_indices) - 1)]
                    sup_mask = 1 << sup_idx

                z_flags = ZONE_FLAG_EXTERIOR | (ZONE_FLAG_HAS_WINDOWS if has_win else 0)
                bz_idx = add_zone(ZONE_WALL_BAY, pal["wall_class"], z_flags, sup_mask, r_parts, c_parts)
                cur_bay_indices.append(bz_idx)
                cur_bay_mids.append(bay_mid)

            # Horizontal FloorSlab at top of tier t_idx (strictly inset inside plinth_fps, 0 overhang)
            tier_wall_mask = 0
            for idx_b in cur_bay_indices:
                tier_wall_mask |= (1 << idx_b)

            if not is_mauer and len(zones) < MAX_ZONES_PER_BUILDING - n_roofs:
                slab_y0 = max(y0 + 0.4, y1 - slab_thick)
                slab_parts = _concat_parts([
                    extrude_2d_poly_prism(
                        np.array([0.0, slab_y0, 0.0]), u_xz, v_xz, n_up, suv,
                        0.0, slab_thick,
                        mat_top=pal["slab"], mat_bot=pal["interior"], mat_side=pal["trim"],
                        ao_top=205, ao_bot=165, ao_side=195,
                    )
                    for suv in slab_polys_uv
                ])
                slab_sup = tier_wall_mask if tier_wall_mask else (plinth_bit | core_bit)
                slab_idx = add_zone(ZONE_FLOOR_SLAB, MAT_CLASS_CONCRETE, 0, slab_sup, slab_parts, slab_parts)
                all_tier_supports_mask = tier_wall_mask | core_bit | (1 << slab_idx)
            else:
                all_tier_supports_mask = tier_wall_mask | core_bit

            if cur_bay_indices:
                prev_bay_indices = cur_bay_indices
                prev_bay_mids = cur_bay_mids

        # 5. Roof Zones anchored to top-tier perimeter WallBays (never floating solely on 0.8m core)
        lod2_roof_cap = 3 if micro_zone in (MICRO_FORTRESS, MICRO_CIVIC) else 2
        for r_i, (r_render, r_col, r_c3) in enumerate(roof_items):
            if len(zones) >= MAX_ZONES_PER_BUILDING:
                break
            if prev_bay_indices:
                r_xz = np.array([r_c3[0], r_c3[2]], dtype=np.float64)
                dists = [(float(np.linalg.norm(m - r_xz)), idx_b) for idx_b, m in zip(prev_bay_indices, prev_bay_mids)]
                dists.sort()
                r_sup = 0
                for _, idx_b in dists[:3]:
                    r_sup |= (1 << idx_b)
            elif all_tier_supports_mask:
                r_sup = all_tier_supports_mask
            else:
                r_sup = plinth_bit
            add_zone(ZONE_ROOF_SEGMENT, pal["roof_class"], ZONE_FLAG_EXTERIOR, r_sup, r_render, r_render)
            # In LOD2, skip redundant flat top slab when building has flat roof unless Fortress/Civic (pitched/spires always kept)
            if r_i < lod2_roof_cap and (hero_zone or len(r_rtd) > 0):
                r_l2 = r_col[2]
                if micro_zone not in (MICRO_FORTRESS, MICRO_CIVIC) and (float(np.max(r_l2[:, :, 1])) - float(np.min(r_l2[:, :, 1])) < 0.55):
                    continue
                lod2_solids.append((r_l2, pal["roof"]))

    all_pts_bounds = np.vstack([z.render_tris.reshape(-1, 3) for z in zones] + [z.col_tris.reshape(-1, 3) for z in zones])
    bmin = all_pts_bounds.min(axis=0)
    bmax = all_pts_bounds.max(axis=0)
    g_mask = 0
    for z in zones:
        if z.flags & ZONE_FLAG_GROUND_ANCHORED:
            g_mask |= (1 << z.zone_index)

    lod2_tris_cat = np.concatenate([s[0] for s in lod2_solids], axis=0)
    lod2_mats_cat = np.concatenate([np.full(len(s[0]), s[1], dtype=np.uint8) for s in lod2_solids], axis=0)

    return CgaBuildingResult(
        building_id=building_id,
        egid=egid,
        uuid=uuid,
        name=name,
        objektart=objektart,
        micro_zone=micro_zone,
        arch_style=arch_style,
        tx=tx,
        tz=tz,
        local_slot=local_slot,
        bounds_min=bmin,
        bounds_max=bmax,
        ground_y=float(bmin[1]),
        roof_y=float(bmax[1]),
        ground_anchored_mask=g_mask,
        zones=zones,
        lod2_tris=lod2_tris_cat,
        lod2_mats=lod2_mats_cat,
        lod2_solids=lod2_solids,
    )


# ---------------------------------------------------------------------------
# Quantization, Octahedral Normals, Manifold Audit & RCGA v1 / RCGB v1 Packing
# ---------------------------------------------------------------------------
def encode_oct_normal(normals: np.ndarray) -> np.ndarray:
    """Encode unit normals (N, 3) -> int8[N, 2] octahedral normals."""
    nx = normals[:, 0]
    ny = normals[:, 1]
    nz = normals[:, 2]
    l1 = np.maximum(1e-8, np.abs(nx) + np.abs(ny) + np.abs(nz))
    ox = nx / l1
    oy = ny / l1
    neg = nz < 0.0
    if np.any(neg):
        ox_n = (1.0 - np.abs(oy[neg])) * np.where(ox[neg] >= 0.0, 1.0, -1.0)
        oy_n = (1.0 - np.abs(ox[neg])) * np.where(oy[neg] >= 0.0, 1.0, -1.0)
        ox[neg] = ox_n
        oy[neg] = oy_n
    qx = np.clip(np.round(ox * 127.0), -127, 127).astype(np.int8)
    qy = np.clip(np.round(oy * 127.0), -127, 127).astype(np.int8)
    return np.column_stack([qx, qy])


def decode_oct_normal(q: np.ndarray) -> np.ndarray:
    ox = np.clip(q[:, 0].astype(np.float32) / 127.0, -1.0, 1.0)
    oy = np.clip(q[:, 1].astype(np.float32) / 127.0, -1.0, 1.0)
    nz = 1.0 - np.abs(ox) - np.abs(oy)
    neg = nz < 0.0
    if np.any(neg):
        old_ox = ox[neg].copy()
        ox[neg] = (1.0 - np.abs(oy[neg])) * np.where(old_ox >= 0.0, 1.0, -1.0)
        oy[neg] = (1.0 - np.abs(old_ox)) * np.where(oy[neg] >= 0.0, 1.0, -1.0)
    v = np.column_stack([ox, oy, nz])
    ln = np.maximum(1e-8, np.linalg.norm(v, axis=1, keepdims=True))
    return v / ln


def _pack_zone_mesh_16b(
    tris: np.ndarray,
    mats: np.ndarray,
    ao: np.ndarray,
    uvs: np.ndarray,
    pos_origin: np.ndarray,
    pos_scale: np.ndarray,
    zone_index: int,
    bldg_slot: int,
    allow_fallback: bool = True,
    position_only: bool = False,
) -> tuple[bytes, bytes, int, int]:
    """
    Pack triangle soup -> 16 B/vert vertex buffer + uint16 index buffer:
      int16[3] qpos (6B), int8[2] oct_norm (2B), uint16[2] uv (4B), uint8[4] COLOR_0 (4B).
    Guarantees zero quantized degenerate triangles and exact vertex deduplication.
    """
    qpos_all = np.clip(np.round((tris - pos_origin[None, None, :]) / pos_scale[None, None, :]), -32767, 32767).astype(np.int16)

    # Check if any triangle collapses or is collinear after int16 quantization (avoid int64 squaring overflow!)
    v0 = qpos_all[:, 0, :].astype(np.int64)
    v1 = qpos_all[:, 1, :].astype(np.int64)
    v2 = qpos_all[:, 2, :].astype(np.int64)
    cross_q = np.cross(v1 - v0, v2 - v0)
    valid = np.any(cross_q != 0, axis=1)
    if not np.all(valid):
        # Drop triangles whose vertices collapsed to the same quantized coordinate (preserves closed 2-manifold)
        same_v = np.all(v0 == v1, axis=1) | np.all(v1 == v2, axis=1) | np.all(v2 == v0, axis=1)
        keep_mask = valid & (~same_v)
        if np.any(keep_mask) and np.all(valid | same_v):
            tris = tris[keep_mask]
            qpos_all = qpos_all[keep_mask]
            mats = mats[keep_mask]
            ao = ao[keep_mask]
            uvs = uvs[keep_mask]
        elif np.any(keep_mask):
            tris = tris[keep_mask]
            qpos_all = qpos_all[keep_mask]
            mats = mats[keep_mask]
            ao = ao[keep_mask]
            uvs = uvs[keep_mask]

    # Compute face normals from post-quantization positions so decoded normals match quantized geometry
    deq_tris = pos_origin[None, None, :] + qpos_all.astype(np.float64) * pos_scale[None, None, :]
    e1 = deq_tris[:, 1] - deq_tris[:, 0]
    e2 = deq_tris[:, 2] - deq_tris[:, 0]
    cross = np.cross(e1, e2)
    nlen = np.maximum(1e-9, np.linalg.norm(cross, axis=1, keepdims=True))
    face_norms = cross / nlen
    qnorm_face = encode_oct_normal(face_norms)  # (T, 2)

    T = len(tris)
    flat_qpos = qpos_all.reshape(-1, 3)  # (3T, 3) int16
    if position_only:
        flat_qnorm = np.zeros((T * 3, 2), dtype=np.int8)
        flat_uv = np.zeros((T * 3, 2), dtype=np.uint16)
        flat_col = np.empty((T * 3, 4), dtype=np.uint8)
        flat_col[:, 0] = zone_index & 0xFF
        flat_col[:, 1] = int(mats[0])
        flat_col[:, 2] = 220
        flat_col[:, 3] = bldg_slot & 0xFF
    else:
        flat_qnorm = np.repeat(qnorm_face, 3, axis=0)  # (3T, 2) int8
        flat_uv = np.clip(np.round(uvs.reshape(-1, 2) * UV_QUANT_SCALE), 0, 65535).astype(np.uint16)
        flat_col = np.empty((T * 3, 4), dtype=np.uint8)
        flat_col[:, 0] = zone_index & 0xFF
        flat_col[:, 1] = np.repeat(mats, 3)
        flat_col[:, 2] = ao.reshape(-1)
        flat_col[:, 3] = bldg_slot & 0xFF

    # Pack into 16B structured record array for instant deduplication
    vert_dtype = np.dtype([
        ("qx", "<i2"), ("qy", "<i2"), ("qz", "<i2"),
        ("nx", "i1"), ("ny", "i1"),
        ("u", "<u2"), ("v", "<u2"),
        ("c0", "u1"), ("c1", "u1"), ("c2", "u1"), ("c3", "u1"),
    ])
    recs = np.empty(T * 3, dtype=vert_dtype)
    recs["qx"] = flat_qpos[:, 0]
    recs["qy"] = flat_qpos[:, 1]
    recs["qz"] = flat_qpos[:, 2]
    recs["nx"] = flat_qnorm[:, 0]
    recs["ny"] = flat_qnorm[:, 1]
    recs["u"] = flat_uv[:, 0]
    recs["v"] = flat_uv[:, 1]
    recs["c0"] = flat_col[:, 0]
    recs["c1"] = flat_col[:, 1]
    recs["c2"] = flat_col[:, 2]
    recs["c3"] = flat_col[:, 3]

    raw_view = recs.view(np.dtype((np.void, 16)))
    _, uniq_idx, inv_idx = np.unique(raw_view, return_index=True, return_inverse=True)
    uniq_verts = recs[uniq_idx]
    assert len(uniq_verts) <= 65535, f"Zone vertex overflow: {len(uniq_verts)}"
    indices = inv_idx.astype("<u2")
    return uniq_verts.tobytes(), indices.tobytes(), int(len(uniq_verts)), int(len(indices))


def check_mesh_watertight(qpos_verts: np.ndarray, indices: np.ndarray) -> tuple[int, int, int]:
    """
    Weld vertices by exact quantized int16[3] position and verify closed 2-manifold topology.
    Returns (open_boundary_edges, non_manifold_edges, degenerate_tris).
    """
    tri_idx = indices.reshape(-1, 3)
    # Map each vertex index to unique quantized position id
    pos_keys = [tuple(int(v) for v in qpos_verts[i]) for i in range(len(qpos_verts))]
    pos_map: dict[tuple[int, int, int], int] = {}
    vid_to_pid = np.empty(len(qpos_verts), dtype=np.int32)
    for i, k in enumerate(pos_keys):
        pid = pos_map.get(k)
        if pid is None:
            pid = len(pos_map)
            pos_map[k] = pid
        vid_to_pid[i] = pid

    p_tris = vid_to_pid[tri_idx]
    degenerate = 0
    dir_edges: Counter[tuple[int, int]] = Counter()
    undir_edges: Counter[tuple[int, int]] = Counter()

    for a, b, c in p_tris:
        if a == b or b == c or c == a:
            degenerate += 1
            continue
        pa, pb, pc = qpos_verts[tri_idx[0]] if False else None, None, None  # checked via cross below
        for u, v in ((int(a), int(b)), (int(b), int(c)), (int(c), int(a))):
            dir_edges[(u, v)] += 1
            undir_edges[(min(u, v), max(u, v))] += 1

    # Vectorized collinearity check in quantized space (avoid int64 squaring overflow!)
    vp = qpos_verts[tri_idx].astype(np.int64)
    cr = np.cross(vp[:, 1] - vp[:, 0], vp[:, 2] - vp[:, 0])
    degenerate += int(np.sum(np.all(cr == 0, axis=1)))

    open_edges = 0
    non_manifold = 0
    for (u, v), cnt in dir_edges.items():
        opp = dir_edges.get((v, u), 0)
        if cnt > 1:
            non_manifold += 1
        elif opp == 0:
            open_edges += 1
    for (u, v), cnt in undir_edges.items():
        if cnt != 2:
            if cnt > 2:
                non_manifold += 1

    return open_edges, non_manifold, degenerate


def verify_support_dag(zones: list[CgaZoneMesh]) -> tuple[int, bool]:
    """Return (cycle_count, all_reach_ground)."""
    n = len(zones)
    if n == 0:
        return 0, False
    # Cycle detection via DFS color (0=unvisited, 1=visiting, 2=done)
    color = [0] * n
    cycles = 0

    def dfs(u: int) -> None:
        nonlocal cycles
        color[u] = 1
        mask = zones[u].support_mask
        for v in range(n):
            if (mask >> v) & 1:
                if color[v] == 1:
                    cycles += 1
                elif color[v] == 0:
                    dfs(v)
        color[u] = 2

    for i in range(n):
        if color[i] == 0:
            dfs(i)

    # Ground reachability via BFS/fixed point from IsGroundAnchored zones
    reachable = 0
    for i, z in enumerate(zones):
        if z.flags & ZONE_FLAG_GROUND_ANCHORED:
            reachable |= (1 << i)
    changed = True
    while changed:
        changed = False
        for i, z in enumerate(zones):
            if not ((reachable >> i) & 1):
                if (z.support_mask & reachable) != 0:
                    reachable |= (1 << i)
                    changed = True

    all_reach = (reachable == ((1 << n) - 1))
    return cycles, all_reach


def export_rcga_tile(tx: int, tz: int, buildings: list[CgaBuildingResult], out_path) -> tuple[int, int, int]:
    """
    Export compact ZLib-compressed RCGA v1 binary tile:
      Outer header (24 B): magic="RCGA", uint32 ver=1, int32 tx, int32 tz, uint32 buildingCount, uint32 uncompressedBytes
      ZLib payload:
        buildingHeaders: N * 36B
        zoneSliceHeaders: Z * 16B
        per-zone renderVerts (16B*V), renderIndices (2B*I), colVerts (16B*Vc), colIndices (2B*Ic)
    Returns (file_bytes, total_render_tris, total_col_tris).
    """
    bldg_hdrs = bytearray()
    zone_hdrs = bytearray()
    geo_blob = bytearray()
    zone_slice_idx = 0
    total_r_tris = 0
    total_c_tris = 0

    for b in buildings:
        ext = np.maximum(b.bounds_max - b.bounds_min, 0.1)
        pos_origin = 0.5 * (b.bounds_min + b.bounds_max)
        pos_scale = np.maximum(1e-4, (ext * 0.501) / 32767.0)

        bldg_hdrs.extend(struct.pack(
            "<HBB3f3fII",
            b.building_id,
            len(b.zones),
            b.local_slot & 0xFF,
            float(pos_origin[0]), float(pos_origin[1]), float(pos_origin[2]),
            float(pos_scale[0]), float(pos_scale[1]), float(pos_scale[2]),
            zone_slice_idx,
            0,
        ))

        for z in b.zones:
            rv_bytes, ri_bytes, rv_cnt, ri_cnt = _pack_zone_mesh_16b(
                z.render_tris, z.render_mats, z.render_ao, z.render_uvs,
                pos_origin, pos_scale, z.zone_index, b.local_slot,
            )
            c_ao = np.full((len(z.col_tris), 3), 220, dtype=np.uint8)
            c_uv = np.zeros((len(z.col_tris), 3, 2), dtype=np.float32)
            cv_bytes, ci_bytes, cv_cnt, ci_cnt = _pack_zone_mesh_16b(
                z.col_tris, z.col_mats, c_ao, c_uv,
                pos_origin, pos_scale, z.zone_index, b.local_slot,
                position_only=True,
            )
            zone_hdrs.extend(struct.pack("<4I", rv_cnt, ri_cnt, cv_cnt, ci_cnt))
            geo_blob.extend(rv_bytes)
            geo_blob.extend(ri_bytes)
            geo_blob.extend(cv_bytes)
            geo_blob.extend(ci_bytes)
            zone_slice_idx += 1
            total_r_tris += ri_cnt // 3
            total_c_tris += ci_cnt // 3

    payload = bytes(bldg_hdrs) + bytes(zone_hdrs) + bytes(geo_blob)
    comp = zlib.compress(payload, level=9)
    outer_hdr = struct.pack("<4sIiiII", b"RCGA", 1, tx, tz, len(buildings), len(payload))
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_bytes(outer_hdr + comp)
    return out_path.stat().st_size, total_r_tris, total_c_tris


def _lod2_coarse_palette(pal_id: int) -> int:
    if pal_id in (PAL_FORTRESS_STONE, PAL_PLINTH_STONE):
        return PAL_FORTRESS_STONE
    if pal_id in (PAL_CONCRETE_AGGREGATE, PAL_CONCRETE_SLAB, PAL_CORRUGATED_STEEL):
        return PAL_CONCRETE_AGGREGATE
    if pal_id == PAL_ROOF_TERRACOTTA:
        return PAL_ROOF_TERRACOTTA
    if pal_id == PAL_ROOF_LAUZES:
        return PAL_ROOF_LAUZES
    if pal_id == PAL_ROOF_INDUSTRIAL:
        return PAL_ROOF_INDUSTRIAL
    return PAL_CREPIS_SAND


def export_city_lod2_glb(tx: int, tz: int, buildings: list[CgaBuildingResult], out_path) -> tuple[int, int]:
    """
    Export real-footprint + pitched-roof watertight LOD2 GLB on 16x16 grid.
    Deduplicates vertices per closed solid component and records per-solid triangle counts
    in primitive.extras['solidTriCounts'] for exact per-solid manifold/volume verification.
    """
    mat_solids: dict[int, list[np.ndarray]] = defaultdict(list)
    for b in buildings:
        for solid_tris, mid in b.lod2_solids:
            if len(solid_tris) > 0:
                mat_solids[_lod2_coarse_palette(int(mid))].append(solid_tris)

    out_path.parent.mkdir(parents=True, exist_ok=True)
    blob = bytearray()
    buffer_views = []
    accessors = []
    materials = []
    primitives = []
    total_tris = 0

    for pal_id, solid_list in sorted(mat_solids.items()):
        part_verts: list[np.ndarray] = []
        part_norms: list[np.ndarray] = []
        part_indices: list[np.ndarray] = []
        solid_tri_counts: list[int] = []
        vert_offset = 0

        for solid in solid_list:
            tris = np.asarray(solid, dtype=np.float32)
            # Filter out any triangles whose 1mm float32 quantized corners collapse
            qp_tri = np.round(tris * 1000.0).astype(np.int64)
            cr_q = np.cross(qp_tri[:, 1] - qp_tri[:, 0], qp_tri[:, 2] - qp_tri[:, 0])
            if not np.all(np.any(cr_q != 0, axis=1)):
                # Fallback to clean closed box hull of this solid if sliver collapsed at 1mm
                bmin = tris.reshape(-1, 3).min(axis=0).astype(np.float64)
                bmax = np.maximum(bmin + 0.08, tris.reshape(-1, 3).max(axis=0).astype(np.float64))
                box_t, _, _, _ = make_box_prism(
                    bmin, np.array([1.0, 0.0, 0.0]), np.array([0.0, 0.0, -1.0]), np.array([0.0, 1.0, 0.0]),
                    0.0, float(bmax[0] - bmin[0]), -float(bmax[2] - bmin[2]), 0.0, 0.0, float(bmax[1] - bmin[1]),
                    pal_id, pal_id, pal_id,
                )
                tris = box_t.astype(np.float32)

            e1 = tris[:, 1] - tris[:, 0]
            e2 = tris[:, 2] - tris[:, 0]
            cross = np.cross(e1, e2)
            nlen = np.maximum(1e-9, np.linalg.norm(cross, axis=1))
            n_face = (cross / nlen[:, None]).astype(np.float32)
            total_tris += len(tris)
            solid_tri_counts.append(int(len(tris)))

            raw_verts = tris.reshape(-1, 3)
            raw_norms = np.repeat(n_face, 3, axis=0)
            q_pos = np.round(raw_verts * 1000.0).astype(np.int64)
            q_nrm = np.round(raw_norms * 120.0).astype(np.int64)
            keys = np.ascontiguousarray(np.hstack([q_pos, q_nrm])).view(np.dtype((np.void, 6 * 8))).ravel()
            _, uniq_idx, inv_idx = np.unique(keys, return_index=True, return_inverse=True)
            s_verts = np.ascontiguousarray(raw_verts[uniq_idx], dtype="<f4")
            s_norms = np.ascontiguousarray(raw_norms[uniq_idx], dtype="<f4")
            s_indices = (inv_idx + vert_offset).astype(np.uint32)
            vert_offset += len(s_verts)
            part_verts.append(s_verts)
            part_norms.append(s_norms)
            part_indices.append(s_indices)

        if not part_verts:
            continue

        verts = np.concatenate(part_verts, axis=0)
        norms = np.concatenate(part_norms, axis=0)
        all_idx = np.concatenate(part_indices, axis=0)
        if len(verts) < 65535:
            indices = all_idx.astype("<u2")
            idx_comp_type = pygltflib.UNSIGNED_SHORT
            idx_elem_bytes = 2
        else:
            indices = all_idx.astype("<u4")
            idx_comp_type = pygltflib.UNSIGNED_INT
            idx_elem_bytes = 4

        while len(blob) % 4 != 0:
            blob.append(0)
        pos_off = len(blob)
        blob.extend(verts.tobytes())
        pos_bv = len(buffer_views)
        buffer_views.append(pygltflib.BufferView(buffer=0, byteOffset=pos_off, byteLength=len(verts) * 12, target=pygltflib.ARRAY_BUFFER))
        pos_acc = len(accessors)
        accessors.append(pygltflib.Accessor(
            bufferView=pos_bv, componentType=pygltflib.FLOAT, count=len(verts),
            type=pygltflib.VEC3, min=verts.min(axis=0).tolist(), max=verts.max(axis=0).tolist(),
        ))

        nrm_off = len(blob)
        blob.extend(norms.tobytes())
        nrm_bv = len(buffer_views)
        buffer_views.append(pygltflib.BufferView(buffer=0, byteOffset=nrm_off, byteLength=len(norms) * 12, target=pygltflib.ARRAY_BUFFER))
        nrm_acc = len(accessors)
        accessors.append(pygltflib.Accessor(
            bufferView=nrm_bv, componentType=pygltflib.FLOAT, count=len(norms), type=pygltflib.VEC3,
        ))

        while len(blob) % 4 != 0:
            blob.append(0)
        idx_off = len(blob)
        blob.extend(indices.tobytes())
        idx_bv = len(buffer_views)
        buffer_views.append(pygltflib.BufferView(buffer=0, byteOffset=idx_off, byteLength=len(indices) * idx_elem_bytes, target=pygltflib.ELEMENT_ARRAY_BUFFER))
        idx_acc = len(accessors)
        accessors.append(pygltflib.Accessor(
            bufferView=idx_bv, componentType=idx_comp_type, count=len(indices), type=pygltflib.SCALAR,
        ))

        mat_name, col, met, rough = PALETTE_PBR_SPECS.get(pal_id, PALETTE_PBR_SPECS[PAL_CREPIS_SAND])
        m_id = len(materials)
        materials.append(pygltflib.Material(
            name=mat_name,
            pbrMetallicRoughness=pygltflib.PbrMetallicRoughness(
                baseColorFactor=list(col), metallicFactor=met, roughnessFactor=rough,
            ),
        ))
        primitives.append(pygltflib.Primitive(
            attributes=pygltflib.Attributes(POSITION=pos_acc, NORMAL=nrm_acc),
            indices=idx_acc, material=m_id,
            extras={"solidTriCountsB64": base64.b64encode(zlib.compress(np.asarray(solid_tri_counts, dtype="<u4").tobytes(), level=9)).decode("ascii")},
        ))

    gltf = pygltflib.GLTF2(
        asset=pygltflib.Asset(version="2.0", generator="RustToDust Sion CGA LOD2"),
        scene=0,
        scenes=[pygltflib.Scene(nodes=[0])],
        nodes=[pygltflib.Node(mesh=0, name=f"Sion_CityLOD2_{tx}_{tz}")],
        meshes=[pygltflib.Mesh(name=f"Sion_CityLOD2_{tx}_{tz}", primitives=primitives)],
        materials=materials,
        buffers=[pygltflib.Buffer(byteLength=len(blob))],
        bufferViews=buffer_views,
        accessors=accessors,
    )
    gltf.set_binary_blob(bytes(blob))
    gltf.save_binary(str(out_path))
    return total_tris, out_path.stat().st_size


def export_buildings_cga_bin(
    buildings: list[CgaBuildingResult],
    rcga_tile_hashes: list[bytes],
    out_path,
) -> tuple[str, int]:
    """
    Export buildings_cga.bin (RCGB v1, zlib-compressed body after 64-byte header):
      Header (64 B):
        magic="RCGB", uint32 ver=1, uint32 buildingCount, uint32 totalZoneCount,
        uint32 tileGrid=16, float32 tileSizeM=192.0, uint8[32] sha256, uint32 flags=1(zlib), uint32 uncompressedBodyBytes
      Body (zlib-compressed):
        buildingCount * 64B BuildingRecords
        totalZoneCount * 44B ZoneRecords
        uint32 nameTableBytes + UTF-8 bytes
    Returns (asset_fingerprint_hex, file_bytes).
    """
    bldg_buf = bytearray()
    zone_buf = bytearray()
    str_buf = bytearray()
    first_zone = 0

    for b in buildings:
        if b.name:
            name_bytes = b.name.encode("utf-8")
            name_off = len(str_buf)
            name_len = min(65535, len(name_bytes))
            str_buf.extend(name_bytes[:name_len])
        else:
            name_off = 0xFFFFFFFF
            name_len = 0

        bldg_buf.extend(struct.pack(
            "<HBBBBBBI I 3f 3f ff Q IHH",
            b.building_id,
            b.tx,
            b.tz,
            b.local_slot & 0xFF,
            b.micro_zone,
            b.arch_style,
            len(b.zones),
            first_zone,
            b.egid,
            float(b.bounds_min[0]), float(b.bounds_min[1]), float(b.bounds_min[2]),
            float(b.bounds_max[0]), float(b.bounds_max[1]), float(b.bounds_max[2]),
            float(b.ground_y),
            float(b.roof_y),
            int(b.ground_anchored_mask),
            name_off,
            name_len,
            0,
        ))
        first_zone += len(b.zones)

        for z in b.zones:
            zone_buf.extend(struct.pack(
                "<QBBBBff3f3f",
                int(z.support_mask),
                z.zone_kind,
                z.material_class,
                z.flags,
                z.zone_index,
                float(z.max_hp),
                float(z.mass_kg),
                float(z.bounds_min[0]), float(z.bounds_min[1]), float(z.bounds_min[2]),
                float(z.bounds_max[0]), float(z.bounds_max[1]), float(z.bounds_max[2]),
            ))

    tile_hash_blob = bytearray(struct.pack("<I", len(rcga_tile_hashes)))
    for th in rcga_tile_hashes:
        tile_hash_blob.extend(th)
    body = (
        bytes(bldg_buf)
        + bytes(zone_buf)
        + struct.pack("<I", len(str_buf))
        + bytes(str_buf)
        + bytes(tile_hash_blob)
    )
    digest = hashlib.sha256(body).digest()

    comp_body = zlib.compress(body, level=6)
    hdr = struct.pack(
        "<4sIIIIf32sII",
        b"RCGB",
        1,
        len(buildings),
        first_zone,
        TILE_GRID,
        TILE_SIZE_M,
        digest,
        1,
        len(body),
    )
    out_path.write_bytes(hdr + comp_body)
    return digest.hex(), out_path.stat().st_size


# ---------------------------------------------------------------------------
# Automated Mechanical Verifier (--verify-rcga)
# ---------------------------------------------------------------------------
def _load_heightmap_u16z_for_verify(hm_path) -> np.ndarray | None:
    if not hm_path.exists():
        return None
    raw = hm_path.read_bytes()
    magic, ver, grid_res, min_y, scale, _ = struct.unpack_from("<4sIIffI", raw, 0)
    if magic != b"RDHM" or ver != 2:
        return None
    payload = zlib.decompress(raw[24:])
    zz = np.frombuffer(payload, dtype="<u2").reshape(grid_res, grid_res)
    diff = ((zz.astype(np.int32) >> 1) ^ -(zz.astype(np.int32) & 1)).astype(np.int32)
    q = np.empty((grid_res, grid_res), dtype=np.uint16)
    for r in range(grid_res):
        pred = int(q[r - 1, 0]) if r > 0 else 0
        row_d = diff[r]
        for c in range(grid_res):
            pred = (pred + int(row_d[c])) & 0xFFFF
            q[r, c] = pred
    return min_y + q.astype(np.float32) * scale


def _sample_hm_verify(hm: np.ndarray, xs: np.ndarray, zs: np.ndarray) -> np.ndarray:
    grid_res = hm.shape[0]
    cell = (HALF_EXTENT_M * 2.0) / (grid_res - 1)
    fx = np.clip((xs + HALF_EXTENT_M) / cell, 0.0, grid_res - 1.00001)
    fz = np.clip((zs + HALF_EXTENT_M) / cell, 0.0, grid_res - 1.00001)
    ix = np.floor(fx).astype(np.int32)
    iz = np.floor(fz).astype(np.int32)
    tx = fx - ix
    tz = fz - iz
    return (
        (hm[iz, ix] * (1.0 - tx) + hm[iz, ix + 1] * tx) * (1.0 - tz)
        + (hm[iz + 1, ix] * (1.0 - tx) + hm[iz + 1, ix + 1] * tx) * tz
    )


def verify_rcga_outputs(sion_dir, raw_max_y_by_bid: dict[int, float] | None = None) -> dict[str, int | float | str]:
    """
    Mechanically verify ALL buildings in buildings_cga.bin + tiles/city_*.rcga + tiles/city_lod2_*.glb:
      - SHA-256 integrity of buildings_cga.bin body
      - open_boundary_edges == 0, non_manifold_edges == 0, degenerate_tris == 0 (RCGA & LOD2 GLB)
      - LOD2 GLB outward signed_volume > 0 per component
      - support_dag_cycles == 0 & 100% ground reachability
      - grounding: plinth.bmin.y <= min_terrain_under_plinth - 3.90m (0 floating plinths)
      - FloorSlab non-overhang: every FloorSlab XZ lies strictly inside Zone 0 Plinth footprint
      - tx, tz match final building bounds midpoint
      - combined city_*.rcga + city_lod2_*.glb <= 16 MiB
    """
    cga_bin = sion_dir / "buildings_cga.bin"
    if not cga_bin.exists():
        raise RuntimeError(f"Missing {cga_bin}")
    raw = cga_bin.read_bytes()
    if len(raw) < 64 or raw[:4] != b"RCGB":
        raise RuntimeError("Invalid RCGB header")
    magic, ver, bldg_cnt, total_zones, tile_grid, tile_size_m, digest, flags, uncomp_len = struct.unpack_from("<4sIIIIf32sII", raw, 0)
    if ver != 1:
        raise RuntimeError(f"Unsupported RCGB version {ver}")
    body = zlib.decompress(raw[64:]) if (flags & 1) else raw[64:]
    if len(body) != uncomp_len:
        raise RuntimeError("RCGB uncompressed length mismatch")
    if hashlib.sha256(body).digest() != digest:
        raise RuntimeError("RCGB body SHA-256 digest mismatch")

    bldg_recs_end = bldg_cnt * 64
    zone_recs_end = bldg_recs_end + total_zones * 44

    # Parse buildings & zones
    buildings_meta = []
    for i in range(bldg_cnt):
        rec = struct.unpack_from("<HBBBBBBII3f3fffQIHH", body, i * 64)
        buildings_meta.append(rec)

    zones_meta = []
    for z_i in range(total_zones):
        zrec = struct.unpack_from("<QBBBBff3f3f", body, bldg_recs_end + z_i * 44)
        zones_meta.append(zrec)

    # Check DAG cycles, ground reachability, and tx/tz alignment across all buildings
    dag_cycles = 0
    ground_unreachable = 0
    tile_drift_count = 0
    tile_bldg_ids: dict[tuple[int, int], list[int]] = defaultdict(list)

    for rec in buildings_meta:
        bid, tx, tz, slot, micro, arch, z_cnt, first_z, egid = rec[:9]
        bmin_x, bmin_y, bmin_z, bmax_x, bmax_y, bmax_z = rec[9:15]
        cx = 0.5 * (bmin_x + bmax_x)
        cz = 0.5 * (bmin_z + bmax_z)
        exp_tx = max(0, min(TILE_GRID - 1, int(math.floor((cx + HALF_EXTENT_M) / TILE_SIZE_M))))
        exp_tz = max(0, min(TILE_GRID - 1, int(math.floor((cz + HALF_EXTENT_M) / TILE_SIZE_M))))
        if tx != exp_tx or tz != exp_tz:
            tile_drift_count += 1

        tile_bldg_ids[(tx, tz)].append(bid)
        if z_cnt <= 0 or z_cnt > MAX_ZONES_PER_BUILDING:
            raise RuntimeError(f"Building {bid} invalid zoneCount={z_cnt}")

        n = z_cnt
        color = [0] * n
        def dfs(u: int) -> None:
            nonlocal dag_cycles
            color[u] = 1
            sm = zones_meta[first_z + u][0]
            for v in range(n):
                if (sm >> v) & 1:
                    if color[v] == 1:
                        dag_cycles += 1
                    elif color[v] == 0:
                        dfs(v)
            color[u] = 2

        for u in range(n):
            if color[u] == 0:
                dfs(u)

        reachable = 0
        for u in range(n):
            if zones_meta[first_z + u][3] & ZONE_FLAG_GROUND_ANCHORED:
                reachable |= (1 << u)
        changed = True
        while changed:
            changed = False
            for u in range(n):
                if not ((reachable >> u) & 1):
                    if (zones_meta[first_z + u][0] & reachable) != 0:
                        reachable |= (1 << u)
                        changed = True
        if reachable != ((1 << n) - 1):
            ground_unreachable += 1

    hm = _load_heightmap_u16z_for_verify(sion_dir / "heightmap_05m.u16z")

    # Verify every RCGA tile mesh slice + Grounding + FloorSlab non-overhang
    tiles_dir = sion_dir / "tiles"
    rcga_files = sorted(tiles_dir.glob("city_[0-9]*_[0-9]*.rcga"))
    lod2_files = sorted(tiles_dir.glob("city_lod2_*_*.glb"))

    open_edges_total = 0
    non_manifold_total = 0
    degenerate_total = 0
    lod2_open_total = 0
    lod2_non_manifold_total = 0
    lod2_deg_total = 0
    lod2_inverted_solids = 0
    grounding_violations = 0
    floorslab_overhangs = 0
    floorslab_outside_wallbay = 0
    floorslab_containment_violations = 0
    open_perimeter_gaps = 0
    wallbay_pancakes = 0
    roof_floating_violations = 0
    roof_overshoot_violations = 0
    min_wallbay_height = float("inf")
    verified_buildings = 0
    total_render_tris = 0
    total_col_tris = 0

    for rpath in rcga_files:
        rdata = rpath.read_bytes()
        rmagic, rver, rtx, rtz, rb_cnt, runcomp = struct.unpack_from("<4sIiiII", rdata, 0)
        if rmagic != b"RCGA" or rver != 1:
            raise RuntimeError(f"Bad RCGA header in {rpath.name}")
        rpayload = zlib.decompress(rdata[24:])
        if len(rpayload) != runcomp:
            raise RuntimeError(f"RCGA payload size mismatch in {rpath.name}")

        off = 0
        rb_hdrs = []
        total_slices = 0
        for _ in range(rb_cnt):
            hdr = struct.unpack_from("<HBB3f3fII", rpayload, off)
            off += 36
            rb_hdrs.append(hdr)
            total_slices += hdr[1]

        slice_hdrs = []
        for _ in range(total_slices):
            sh = struct.unpack_from("<4I", rpayload, off)
            off += 16
            slice_hdrs.append(sh)

        s_ptr = 0
        for hdr in rb_hdrs:
            bid, z_cnt = hdr[0], hdr[1]
            origin = np.array(hdr[3:6], dtype=np.float64)
            scale = np.array(hdr[6:9], dtype=np.float64)
            first_z = buildings_meta[bid][7]
            verified_buildings += 1
            plinth_verts_xz: np.ndarray | None = None
            plinth_min_y = 0.0
            first_wb_y: float | None = None
            plinth_top_polys: list[Polygon] = []
            plinth_union_poly: Polygon | MultiPolygon | None = None
            wall_top_polys: list[Polygon] = []
            wall_boxes_xz: list[tuple[float, float, float, float]] = []
            slab_boxes_xz: list[tuple[float, float, float, float]] = []
            max_wall_y: float | None = None
            roof_bmin_ys: list[float] = []
            roof_bmax_ys: list[float] = []

            for zi in range(z_cnt):
                rv_cnt, ri_cnt, cv_cnt, ci_cnt = slice_hdrs[s_ptr]
                s_ptr += 1

                rv_arr = np.frombuffer(rpayload, dtype="<i2", count=rv_cnt * 8, offset=off).reshape(rv_cnt, 8)[:, :3]
                off += rv_cnt * 16
                ri_arr = np.frombuffer(rpayload, dtype="<u2", count=ri_cnt, offset=off)
                off += ri_cnt * 2

                cv_arr = np.frombuffer(rpayload, dtype="<i2", count=cv_cnt * 8, offset=off).reshape(cv_cnt, 8)[:, :3]
                off += cv_cnt * 16
                ci_arr = np.frombuffer(rpayload, dtype="<u2", count=ci_cnt, offset=off)
                off += ci_cnt * 2

                ro, rnm, rd = check_mesh_watertight(rv_arr, ri_arr)
                co, cnm, cd = check_mesh_watertight(cv_arr, ci_arr)
                open_edges_total += ro + co
                non_manifold_total += rnm + cnm
                degenerate_total += rd + cd
                total_render_tris += ri_cnt // 3
                total_col_tris += ci_cnt // 3

                z_kind = zones_meta[first_z + zi][1]
                c_pos = origin[None, :] + cv_arr.astype(np.float64) * scale[None, :]
                if zi == 0 and z_kind == ZONE_PLINTH:
                    plinth_verts_xz = c_pos[:, [0, 2]]
                    plinth_min_y = float(c_pos[:, 1].min())
                    if hm is not None and len(plinth_verts_xz) > 0:
                        t_vals = _sample_hm_verify(hm, plinth_verts_xz[:, 0], plinth_verts_xz[:, 1])
                        if plinth_min_y > float(np.min(t_vals)) - 3.90:
                            grounding_violations += 1
                    tri_p = c_pos[ci_arr.reshape(-1, 3)]
                    cr = np.cross(tri_p[:, 1] - tri_p[:, 0], tri_p[:, 2] - tri_p[:, 0])
                    ny_u = cr[:, 1] / np.maximum(1e-9, np.linalg.norm(cr, axis=1))
                    for t2 in tri_p[ny_u > 0.7][:, :, [0, 2]]:
                        tp = Polygon(t2)
                        if tp.is_valid and tp.area > 1e-4:
                            plinth_top_polys.append(tp)
                    if plinth_top_polys:
                        plinth_union_poly = unary_union(plinth_top_polys)
                elif z_kind == ZONE_WALL_BAY:
                    wb_min_y = float(c_pos[:, 1].min())
                    wb_max_y = float(c_pos[:, 1].max())
                    wb_h = wb_max_y - wb_min_y
                    if max_wall_y is None or wb_max_y > max_wall_y:
                        max_wall_y = wb_max_y
                    if wb_h < min_wallbay_height:
                        min_wallbay_height = wb_h
                    if wb_h < 0.35:
                        wallbay_pancakes += 1
                    wall_boxes_xz.append((
                        float(c_pos[:, 0].min()), float(c_pos[:, 2].min()),
                        float(c_pos[:, 0].max()), float(c_pos[:, 2].max()),
                    ))
                    if first_wb_y is None:
                        first_wb_y = wb_min_y
                    if abs(wb_min_y - first_wb_y) < 0.50:
                        tri_p = c_pos[ci_arr.reshape(-1, 3)]
                        cr = np.cross(tri_p[:, 1] - tri_p[:, 0], tri_p[:, 2] - tri_p[:, 0])
                        ny_u = cr[:, 1] / np.maximum(1e-9, np.linalg.norm(cr, axis=1))
                        for t2 in tri_p[ny_u > 0.7][:, :, [0, 2]]:
                            tp = Polygon(t2)
                            if tp.is_valid and tp.area > 1e-4:
                                wall_top_polys.append(tp)
                elif z_kind == ZONE_ROOF_SEGMENT:
                    roof_bmin_ys.append(float(c_pos[:, 1].min()))
                    roof_bmax_ys.append(float(c_pos[:, 1].max()))
                elif z_kind == ZONE_FLOOR_SLAB and plinth_verts_xz is not None:
                    p_x0, p_z0 = float(plinth_verts_xz[:, 0].min()), float(plinth_verts_xz[:, 1].min())
                    p_x1, p_z1 = float(plinth_verts_xz[:, 0].max()), float(plinth_verts_xz[:, 1].max())
                    s_x0, s_z0 = float(c_pos[:, 0].min()), float(c_pos[:, 2].min())
                    s_x1, s_z1 = float(c_pos[:, 0].max()), float(c_pos[:, 2].max())
                    if s_x0 < p_x0 - 0.08 or s_x1 > p_x1 + 0.08 or s_z0 < p_z0 - 0.08 or s_z1 > p_z1 + 0.08:
                        floorslab_overhangs += 1
                    slab_boxes_xz.append((s_x0, s_z0, s_x1, s_z1))
                    if plinth_union_poly is not None:
                        tri_p = c_pos[ci_arr.reshape(-1, 3)]
                        cr = np.cross(tri_p[:, 1] - tri_p[:, 0], tri_p[:, 2] - tri_p[:, 0])
                        ny_u = cr[:, 1] / np.maximum(1e-9, np.linalg.norm(cr, axis=1))
                        slab_tris_2d = [Polygon(t2) for t2 in tri_p[ny_u > 0.7][:, :, [0, 2]]]
                        slab_tris_2d = [tp for tp in slab_tris_2d if tp.is_valid and tp.area > 1e-4]
                        if slab_tris_2d:
                            slab_poly = unary_union(slab_tris_2d)
                            if slab_poly.area > plinth_union_poly.area * 1.02 or not plinth_union_poly.buffer(0.20).contains(slab_poly):
                                floorslab_containment_violations += 1

            if wall_boxes_xz and slab_boxes_xz:
                wx0 = min(b[0] for b in wall_boxes_xz)
                wz0 = min(b[1] for b in wall_boxes_xz)
                wx1 = max(b[2] for b in wall_boxes_xz)
                wz1 = max(b[3] for b in wall_boxes_xz)
                if any(sx0 < wx0 - 1.0 or sx1 > wx1 + 1.0 or sz0 < wz0 - 1.0 or sz1 > wz1 + 1.0 for sx0, sz0, sx1, sz1 in slab_boxes_xz):
                    floorslab_outside_wallbay += 1

            if plinth_top_polys and wall_top_polys:
                pu = plinth_union_poly if plinth_union_poly is not None else unary_union(plinth_top_polys)
                primary_plinth = max(pu.geoms, key=lambda g: g.area) if hasattr(pu, "geoms") else pu
                wu = unary_union(wall_top_polys).buffer(0.30)
                if float(primary_plinth.exterior.difference(wu).length) > 0.50:
                    open_perimeter_gaps += 1

            if max_wall_y is not None and roof_bmin_ys:
                if any(rb_min > max_wall_y + 1.50 for rb_min in roof_bmin_ys):
                    roof_floating_violations += 1

            if raw_max_y_by_bid is not None and bid in raw_max_y_by_bid and roof_bmax_ys:
                if max(roof_bmax_ys) > raw_max_y_by_bid[bid] + 0.75:
                    roof_overshoot_violations += 1

    # Verify every city_lod2_*.glb primitive & connected solid component
    for lpath in lod2_files:
        gltf = pygltflib.GLTF2().load_binary(str(lpath))
        blob = gltf.binary_blob()
        for mesh in gltf.meshes:
            for prim in mesh.primitives:
                pos_acc = gltf.accessors[prim.attributes.POSITION]
                pos_bv = gltf.bufferViews[pos_acc.bufferView]
                pos = np.frombuffer(
                    blob, dtype="<f4", count=pos_acc.count * 3, offset=(pos_bv.byteOffset or 0) + (pos_acc.byteOffset or 0)
                ).reshape(pos_acc.count, 3)

                idx_acc = gltf.accessors[prim.indices]
                idx_bv = gltf.bufferViews[idx_acc.bufferView]
                idx_dtype = "<u2" if idx_acc.componentType == pygltflib.UNSIGNED_SHORT else "<u4"
                idx = np.frombuffer(
                    blob, dtype=idx_dtype, count=idx_acc.count, offset=(idx_bv.byteOffset or 0) + (idx_acc.byteOffset or 0)
                ).astype(np.int64)

                # Verify each individual solid component via extras["solidTriCountsB64"] / ["solidTriCounts"]
                tri_idx = idx.reshape(-1, 3)
                extras_dict = prim.extras or {}
                if "solidTriCountsB64" in extras_dict:
                    solid_counts = np.frombuffer(zlib.decompress(base64.b64decode(extras_dict["solidTriCountsB64"])), dtype="<u4").tolist()
                else:
                    solid_counts = extras_dict.get("solidTriCounts") or [len(tri_idx)]
                t_cursor = 0
                for s_tris in solid_counts:
                    sub_tri_idx = tri_idx[t_cursor : t_cursor + int(s_tris)]
                    t_cursor += int(s_tris)
                    used_v, local_inv = np.unique(sub_tri_idx.ravel(), return_inverse=True)
                    sub_pos = pos[used_v]
                    sub_qpos = np.round(sub_pos * 1000.0).astype(np.int64)
                    lo, lnm, ld = check_mesh_watertight(sub_qpos, local_inv.astype(np.int64))
                    lod2_open_total += lo
                    lod2_non_manifold_total += lnm
                    lod2_deg_total += ld
                    ct = sub_pos[local_inv.reshape(-1, 3)].astype(np.float64)
                    vol6 = float(np.sum(np.sum(ct[:, 0, :] * np.cross(ct[:, 1, :], ct[:, 2, :]), axis=1)))
                    if vol6 <= 1e-4:
                        lod2_inverted_solids += 1

    rcga_bytes = sum(p.stat().st_size for p in rcga_files)
    lod2_bytes = sum(p.stat().st_size for p in lod2_files)
    combined_bytes = rcga_bytes + lod2_bytes
    cga_bin_bytes = cga_bin.stat().st_size

    stats = {
        "buildings": bldg_cnt,
        "verified_buildings": verified_buildings,
        "zones": total_zones,
        "rcga_tiles": len(rcga_files),
        "lod2_tiles": len(lod2_files),
        "render_tris": total_render_tris,
        "col_tris": total_col_tris,
        "open_boundary_edges": open_edges_total,
        "non_manifold_edges": non_manifold_total,
        "degenerate_tris": degenerate_total,
        "lod2_open_edges": lod2_open_total,
        "lod2_non_manifold_edges": lod2_non_manifold_total,
        "lod2_degenerate_tris": lod2_deg_total,
        "lod2_inverted_solids": lod2_inverted_solids,
        "grounding_violations": grounding_violations,
        "floorslab_overhangs": floorslab_overhangs,
        "floorslab_outside_wallbay": floorslab_outside_wallbay,
        "floorslab_containment_violations": floorslab_containment_violations,
        "open_perimeter_gaps": open_perimeter_gaps,
        "wallbay_pancakes": wallbay_pancakes,
        "roof_floating_violations": roof_floating_violations,
        "roof_overshoot_violations": roof_overshoot_violations,
        "min_wallbay_height": round(min_wallbay_height, 4) if min_wallbay_height != float("inf") else 0.0,
        "tile_drift_count": tile_drift_count,
        "support_dag_cycles": dag_cycles,
        "ground_unreachable": ground_unreachable,
        "rcga_bytes": rcga_bytes,
        "lod2_bytes": lod2_bytes,
        "combined_bytes": combined_bytes,
        "cga_bin_bytes": cga_bin_bytes,
        "fingerprint": digest.hex()[:16],
    }

    if verified_buildings != bldg_cnt:
        raise RuntimeError(f"Verified buildings mismatch: {verified_buildings} != {bldg_cnt}")
    if open_edges_total != 0 or non_manifold_total != 0 or degenerate_total != 0:
        raise RuntimeError(
            f"RCGA watertight audit FAILED: open={open_edges_total}, non_manifold={non_manifold_total}, deg={degenerate_total}"
        )
    if lod2_open_total != 0 or lod2_non_manifold_total != 0 or lod2_deg_total != 0 or lod2_inverted_solids != 0:
        raise RuntimeError(
            f"LOD2 GLB watertight audit FAILED: open={lod2_open_total}, nm={lod2_non_manifold_total}, deg={lod2_deg_total}, inv={lod2_inverted_solids}"
        )
    if (
        grounding_violations != 0
        or floorslab_overhangs != 0
        or floorslab_outside_wallbay != 0
        or floorslab_containment_violations != 0
        or open_perimeter_gaps != 0
        or wallbay_pancakes != 0
        or roof_floating_violations != 0
        or roof_overshoot_violations != 0
        or tile_drift_count != 0
    ):
        raise RuntimeError(
            f"Spatial audit FAILED: grounding={grounding_violations}, floorslab_overhang={floorslab_overhangs}, "
            f"floorslab_outside_wallbay={floorslab_outside_wallbay}, floorslab_containment={floorslab_containment_violations}, "
            f"open_perimeter_gaps={open_perimeter_gaps}, wallbay_pancakes={wallbay_pancakes}, "
            f"roof_floating={roof_floating_violations}, roof_overshoot={roof_overshoot_violations}, tile_drift={tile_drift_count}"
        )
    if dag_cycles != 0 or ground_unreachable != 0:
        raise RuntimeError(f"Support DAG audit FAILED: cycles={dag_cycles}, unreachable={ground_unreachable}")
    if combined_bytes > 16 * 1024 * 1024:
        raise RuntimeError(f"Combined city_*.rcga + city_lod2_*.glb exceeds 16 MiB: {combined_bytes:,} bytes")

    return stats
