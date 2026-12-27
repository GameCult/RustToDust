#!/usr/bin/env python3
"""
Watertight CGA Shape-Grammar Building Decomposer for Sion, Switzerland
(pure `TLM_GEBAEUDE_FOOTPRINT` + `swissSURFACE3D` Class-6/1 LiDAR reconstruction).

Produces strictly closed 2-manifold zones (<= 64 zones/building -> uint64 bitmask)
with deterministic SupportMask DAGs, Sion micro-zone vernacular rules, per-zone render
triangles (with 0.22m window reveals, lintels, sills, shutters & interior walls) and
per-zone watertight box-hull collision triangles.
"""

from __future__ import annotations

import base64
from collections import Counter, defaultdict
from dataclasses import dataclass, field
import hashlib
import math
import struct
from typing import Iterable
import zlib

import numpy as np
import pygltflib
import shapely
from shapely.geometry import LinearRing, LineString, MultiPolygon, Polygon, box
from shapely.geometry.polygon import orient
from shapely.ops import polygonize, unary_union
from shapely.strtree import STRtree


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
MICRO_MODERN_COMMERCIAL = 7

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
PAL_SCORCHED_STONE = 19
PAL_GALVANIZED_STEEL = 20
PAL_EMISSIVE_LAMP = 21
PAL_STADIUM_TURF = 22
PAL_CABLE_STEEL = 23
PAL_BRIDGE_ASPHALT = 24
PAL_DRY_STONE_WALL = 25
PAL_SANDSTONE_CIVIC = 26
PAL_SWISS_ACCENT_YELLOW = 27
PAL_SOLAR_PANEL = 28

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
    PAL_ROOF_INDUSTRIAL: ("roof_industrial", (0.31, 0.33, 0.35, 1.0), 0.03, 0.86),
    PAL_INTERIOR_PLASTER: ("interior_plaster", (0.76, 0.73, 0.68, 1.0), 0.00, 0.90),
    PAL_SCORCHED_STONE: ("scorched_stone", (0.22, 0.19, 0.17, 1.0), 0.02, 0.95),
    PAL_GALVANIZED_STEEL: ("galvanized_steel", (0.58, 0.61, 0.65, 1.0), 0.72, 0.42),
    PAL_EMISSIVE_LAMP: ("emissive_lamp", (0.98, 0.94, 0.82, 1.0), 0.05, 0.15),
    PAL_STADIUM_TURF: ("stadium_turf", (0.17, 0.42, 0.14, 1.0), 0.00, 0.88),
    PAL_CABLE_STEEL: ("cable_stay_steel", (0.76, 0.78, 0.80, 1.0), 0.45, 0.48),
    PAL_BRIDGE_ASPHALT: ("bridge_asphalt", (0.21, 0.22, 0.24, 1.0), 0.02, 0.82),
    PAL_DRY_STONE_WALL: ("dry_stone_wall", (0.44, 0.40, 0.34, 1.0), 0.02, 0.94),
    PAL_SANDSTONE_CIVIC: ("sandstone_civic", (0.68, 0.59, 0.46, 1.0), 0.01, 0.84),
    PAL_SWISS_ACCENT_YELLOW: ("swiss_accent_yellow", (0.96, 0.76, 0.14, 1.0), 0.05, 0.55),
    PAL_SOLAR_PANEL: ("solar_panel", (0.015, 0.025, 0.055, 1.0), 0.12, 0.22),
}

ZONE_FLAG_GROUND_ANCHORED = 0x01
ZONE_FLAG_HAS_WINDOWS = 0x02
ZONE_FLAG_EXTERIOR = 0x04
ZONE_FLAG_OVERPASS_DECK = 0x08
ZONE_FLAG_ELEVATED_SPAN = 0x10
ZONE_FLAG_HAS_SUPERSTRUCTURE = 0x20

RCGB_VERSION = 2
CONSTRUCTIVE_FLAG_IS_EXTERIOR = 0x01
CONSTRUCTIVE_FLAG_IS_MULTI_EDGE = 0x02
CONSTRUCTIVE_FLAG_HAS_CUSTOM_WIN = 0x04
CONSTRUCTIVE_FLAG_ARCH_ARCADE = 0x08
CONSTRUCTIVE_FLAG_GROUND_ENTRY = 0x10
CORNER_VERTEX_UNMAPPED_INTACT = 0xFFFE
CORNER_VERTEX_OPEN = 0xFFFF
MAX_TOTAL_ASSETS_BYTES = 320 * 1024 * 1024
MAX_RCGA_BYTES = 160 * 1024 * 1024
MAX_SINGLE_TILE_RCGA_BYTES = 2 * 1024 * 1024
KIT_MIN_SPAN_U_M = 1.65
KIT_MIN_SPAN_H_M = 1.85


def compute_procedural_window_cols(
    bay_len: float,
    bay_h: float,
    micro_zone: int,
    arch_style: int,
    mat_class: int,
    wall_pal: int,
    has_geom_windows: bool,
    total_wall_h: float = -1.0,
) -> int:
    """
    Deterministic uncapped (1..255) procedural window column count matching
    ConstructiveBuildingGrammar.ComputeProceduralWindowCols byte-for-byte.
    """
    if has_geom_windows:
        return 0
    if micro_zone in (MICRO_FORTRESS, MICRO_RONQUOZ):
        return 0
    if arch_style in (ARCH_INDUSTRIAL, ARCH_FORTRESS):
        return 0
    if mat_class in (MAT_CLASS_STEEL, MAT_CLASS_FORTRESS_STONE):
        return 0
    if mat_class == MAT_CLASS_CONCRETE:
        eff_wall_h = bay_h if total_wall_h < 0.0 else total_wall_h
        min_wall_h = 3.5 if micro_zone == MICRO_MODERN_COMMERCIAL else 8.5
        if (
            micro_zone not in (MICRO_VISSIGEN, MICRO_MODERN_COMMERCIAL)
            or eff_wall_h < min_wall_h
            or bay_len < 4.0
            or bay_h < 1.8
            or wall_pal not in (PAL_CONCRETE_AGGREGATE, PAL_CONCRETE_SLAB)
        ):
            return 0
        return max(1, min(255, int(round(bay_len / 2.5))))
    if not (
        PAL_CREPIS_OCHRE <= wall_pal <= PAL_CREPIS_SAND
        or wall_pal == PAL_SANDSTONE_CIVIC
        or (wall_pal == PAL_DRY_STONE_WALL and micro_zone == MICRO_OLD_TOWN)
    ):
        return 0
    if micro_zone == MICRO_CLAVAU and bay_len < 2.0:
        return 0
    if bay_len < 1.6 or bay_h < 1.8:
        return 0
    return max(1, min(255, int(round(bay_len / 2.5))))

# Canonical swisstopo UUIDs for Cut 13e-1 hero landmarks
UUID_TOURBILLON_KEEP = "{97710136-F35E-4E6E-A11C-51DAF8C71EA5}"
UUID_TOURBILLON_DONJON = "{87FA8524-7717-46CD-84F5-A83D5FBB575A}"
UUID_TOURBILLON_RAMPARTS = {
    "{721859D4-7F7B-4BD4-9D1C-4F1D812CE469}",
    "{8726A433-AB61-434D-8246-83C66A7A297D}",
    "{937F14FC-6B3B-4096-84D7-112F5018187E}",
    "{C5CB2DB8-9C43-4EA7-980F-F468D43E1B58}",
}
UUID_VALERE = "{31B6313D-CF84-4D36-868E-FA292B71308A}"
UUID_CATHEDRALE = "{86C7382D-1415-4F37-B914-80F946671192}"
UUID_ST_THEODULE = "{7C53E56F-AEB4-47F5-9E23-EE6B542735DF}"
UUID_JESUIT = "{0CC9E1A5-B0D7-4F4F-8500-5FD17522F7C2}"
UUID_TOUR_DES_SORCIERS = "{019F32F5-2C35-4D09-9F59-AE81F18D3A27}"
UUID_HOTEL_DE_VILLE = "{431CEB6B-4765-42C0-8489-099AD2B63A87}"
UUID_GRAND_PONT_ARCADES = {
    "{87ECBF11-EA02-4871-9099-ED3CFB073944}",
    "{431CEB6B-4765-42C0-8489-099AD2B63A87}",
    "{DAB4C98F-3A8F-4145-B36D-1E5C89717CDC}",
    "{F1183402-0CB2-4696-9F43-DB1A2FD4C68C}",
    "{19C14512-B8F5-4936-9C98-808FCDE21A10}",
}
UUID_STADE_STANDS = {
    "{4DDFB37D-317C-4CD3-83E4-7538559CBB40}",
    "{281C1431-0591-4B90-878C-32492A64FE7F}",
    "{669D5552-0DBC-452B-8B1A-DA862D38C061}",
    "{6783DCEC-0F34-47A2-93F7-CEAD6FAA40AA}",
}
UUID_GARE_SBB = "{97D1F438-AEF5-402F-845F-52C8F39D6B95}"
HERO_LANDMARK_UUIDS = (
    {
        UUID_TOURBILLON_KEEP,
        UUID_TOURBILLON_DONJON,
        UUID_VALERE,
        UUID_CATHEDRALE,
        UUID_ST_THEODULE,
        UUID_JESUIT,
        UUID_TOUR_DES_SORCIERS,
        UUID_GARE_SBB,
    }
    | UUID_TOURBILLON_RAMPARTS
    | UUID_GRAND_PONT_ARCADES
    | UUID_STADE_STANDS
)

# Canonical fallback names so buildings_cga.bin is the single source of truth
# for SionTileMeshStaging.IsBuildingKitEligible (!string.IsNullOrWhiteSpace(bm.Name)).
HERO_LANDMARK_NAMES: dict[str, str] = {
    UUID_TOURBILLON_KEEP: "Château de Tourbillon",
    UUID_TOURBILLON_DONJON: "Donjon de Tourbillon",
    **{u: "Rempart de Tourbillon" for u in UUID_TOURBILLON_RAMPARTS},
    UUID_VALERE: "Basilique de Valère",
    UUID_CATHEDRALE: "Cathédrale Notre-Dame de Sion",
    UUID_ST_THEODULE: "Église Saint-Théodule",
    UUID_JESUIT: "Église des Jésuites",
    UUID_TOUR_DES_SORCIERS: "Tour des Sorciers",
    **{u: "Arcades du Grand-Pont" for u in UUID_GRAND_PONT_ARCADES},
    UUID_HOTEL_DE_VILLE: "Hôtel de Ville de Sion",
    **{u: "Stade de Tourbillon Stand" for u in UUID_STADE_STANDS},
    UUID_GARE_SBB: "Gare CFF de Sion",
}

MAJORIE_KEEP_UUIDS = {
    "{97DF40A2-7476-4D51-B34B-D48AA276F4AE}",
    "{6F8B5B08-11ED-4864-8E8F-920047FF4FC0}#S0",
    "{6F8B5B08-11ED-4864-8E8F-920047FF4FC0}#S1",
    "{116E877C-FCB7-47B9-A1C6-7258775B5301}",
}
UUID_MAJORIE_MAIN_KEEP = "{6F8B5B08-11ED-4864-8E8F-920047FF4FC0}#S0"
UUID_VIDOMNAT_MUSEE = "{97DF40A2-7476-4D51-B34B-D48AA276F4AE}"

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
class ConstructiveSegmentRecord:
    zone_index: int
    seg_index: int
    out_ax: float
    out_az: float
    out_bx: float
    out_bz: float
    u_min_inner_delta: float
    u_max_inner_delta: float
    wall_thick_m: float
    y_bot: float
    y_top: float
    proc_win_cols: int
    structural_flags: int
    corner_min_id: int = CORNER_VERTEX_OPEN
    corner_max_id: int = CORNER_VERTEX_OPEN
    win_override: tuple[int, int, int, float, float, float, float] | None = None
    unmapped_min_hint: bool = False
    unmapped_max_hint: bool = False


@dataclass
class ConstructiveFloorSlabRecord:
    zone_index: int
    quad_count: int
    thickness_m: float
    quad_bay_masks: tuple[int, int, int, int]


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
    constructive_segments: list[ConstructiveSegmentRecord] = field(default_factory=list)
    constructive_slabs: list[ConstructiveFloorSlabRecord] = field(default_factory=list)
    packed_roof_rgb555: int = 0
    roof_pal: int = PAL_ROOF_INDUSTRIAL
    wall_pal: int = PAL_CREPIS_SAND
    roof_rgb_srgb: tuple[int, int, int] | None = None


# ---------------------------------------------------------------------------
# Geometry & Manifold Helpers
# ---------------------------------------------------------------------------
def _dedup_ring_2d(coords, min_edge: float = 0.04) -> list[tuple[float, float]]:
    pts = [(float(c[0]), float(c[1])) for c in coords]
    if len(pts) > 1 and pts[0] == pts[-1]:
        pts = pts[:-1]
    if len(pts) < 3:
        return []
    out: list[tuple[float, float]] = [pts[0]]
    min_sq = min_edge * min_edge
    for x, y in pts[1:]:
        px, py = out[-1]
        if (x - px) * (x - px) + (y - py) * (y - py) >= min_sq:
            out.append((x, y))
    while len(out) > 3:
        dx = out[-1][0] - out[0][0]
        dy = out[-1][1] - out[0][1]
        if dx * dx + dy * dy < min_sq:
            out.pop()
        else:
            break
    if len(out) < 3:
        return []
    out.append(out[0])
    return out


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
    # Collapse <4cm micro-edges so 2cm RCGA topology quantization never creates non-manifold degenerate edges,
    # but only keep the deduped ring if it stays valid and preserves >= 98% of polygon area (never dropping wings).
    orig_area = float(p.area)
    ext_coords = list(p.exterior.coords)
    ext_dedup = _dedup_ring_2d(ext_coords, min_edge=0.04)
    if len(ext_dedup) >= 4:
        cand_ext = Polygon(ext_dedup)
        if cand_ext.is_valid and float(cand_ext.area) >= orig_area * 0.98:
            ext_coords = ext_dedup
    # Strip tiny sliver holes and holes touching/pinching the exterior or each other
    ext_ring = LinearRing(ext_coords)
    good_holes = []
    kept_hole_polys: list[Polygon] = []
    for ring in p.interiors:
        h_coords = list(ring.coords)
        h_dedup = _dedup_ring_2d(h_coords, min_edge=0.04)
        if len(h_dedup) >= 4:
            cand_h = Polygon(h_dedup)
            if cand_h.is_valid:
                h_coords = h_dedup
        hp = Polygon(h_coords)
        if hp.is_valid and hp.area >= 0.50 and LinearRing(h_coords).distance(ext_ring) > 0.10:
            if all(hp.distance(kh) > 0.10 for kh in kept_hole_polys):
                good_holes.append(h_coords)
                kept_hole_polys.append(hp)
    p = Polygon(ext_coords, good_holes)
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
    if sum(t.area for t in kept_tris) < float(poly.area) * 0.96:
        raise ValueError("Incomplete interior Delaunay coverage")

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
    undir_edges: Counter[tuple[int, int]] = Counter()
    for a, b, c in tris:
        for u, v in ((a, b), (b, c), (c, a)):
            dir_edges[(u, v)] += 1
            undir_edges[(min(u, v), max(u, v))] += 1
    if any(cnt > 1 for cnt in dir_edges.values()) or any(cnt > 2 for cnt in undir_edges.values()):
        raise ValueError("Non-manifold interior Delaunay edge")
    boundary: list[tuple[int, int]] = [
        (u, v) for (u, v), cnt in dir_edges.items() if cnt == 1 and dir_edges.get((v, u), 0) == 0
    ]
    if not boundary:
        raise ValueError("Interior Delaunay triangulation has no boundary")
    return np.asarray(verts, dtype=np.float64), np.asarray(tris, dtype=np.int32), boundary


def _triangulate_2d_earcut(poly: Polygon) -> tuple[np.ndarray, np.ndarray, list[tuple[int, int]]]:
    """
    Strictly interior 2D ear-clipping triangulation fallback for simple or holed concave polygons.
    Never expands outside poly (no convex_hull or minimum_rotated_rectangle).
    """
    cleaned = _clean_polygon_2d(poly, min_area=0.02)
    if cleaned is None:
        raise ValueError("Empty polygon for earcut")
    cleaned = orient(cleaned, sign=1.0)

    def _dedup_ring(coords: list[tuple[float, float]]) -> list[tuple[float, float]]:
        pts: list[tuple[float, float]] = []
        for x, y in coords[:-1]:
            if not pts or math.hypot(x - pts[-1][0], y - pts[-1][1]) > 1e-4:
                pts.append((float(x), float(y)))
        if len(pts) >= 2 and math.hypot(pts[0][0] - pts[-1][0], pts[0][1] - pts[-1][1]) <= 1e-4:
            pts.pop()
        # Remove nearly colinear vertices
        changed = True
        while changed and len(pts) >= 4:
            changed = False
            n = len(pts)
            for i in range(n):
                ax, ay = pts[(i - 1) % n]
                bx, by = pts[i]
                cx, cy = pts[(i + 1) % n]
                l1 = math.hypot(bx - ax, by - ay)
                l2 = math.hypot(cx - bx, cy - by)
                cross = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax)
                if l1 < 1e-5 or l2 < 1e-5 or abs(cross) <= 1e-7 * l1 * l2:
                    pts.pop(i)
                    changed = True
                    break
        return pts

    ring = _dedup_ring(list(cleaned.exterior.coords))
    if len(ring) < 3:
        raise ValueError("Degenerate outer ring for earcut")

    # Bridge any interior holes to outer ring via mutually visible vertices
    for hole in cleaned.interiors:
        hring = _dedup_ring(list(hole.coords))
        if len(hring) < 3:
            continue
        # Ensure hole is CW so bridged combined ring remains CCW
        area_h = sum(hring[i][0] * hring[(i + 1) % len(hring)][1] - hring[(i + 1) % len(hring)][0] * hring[i][1] for i in range(len(hring)))
        if area_h > 0.0:
            hring.reverse()
        hi_max = max(range(len(hring)), key=lambda i: (hring[i][0], -hring[i][1]))
        hx, hy = hring[hi_max]
        best_oi = None
        best_dist = float("inf")
        n_r = len(ring)
        for oi in range(n_r):
            ox, oy = ring[oi]
            if ox < hx - 1e-6:
                continue
            d = math.hypot(ox - hx, oy - hy)
            if d >= best_dist or d < 1e-5:
                continue
            seg = LineString([(hx, hy), (ox, oy)])
            # Midpoint must lie inside polygon and segment must not cross outer boundary interior
            if cleaned.contains(seg.interpolate(0.5, normalized=True)):
                inter_ok = True
                for j in range(n_r):
                    p0, p1 = ring[j], ring[(j + 1) % n_r]
                    if j == oi or (j + 1) % n_r == oi:
                        continue
                    if seg.crosses(LineString([p0, p1])):
                        inter_ok = False
                        break
                if inter_ok:
                    best_dist = d
                    best_oi = oi
        if best_oi is None:
            raise ValueError("Cannot bridge hole in earcut")
        # Splice hole into outer ring at best_oi -> hring[hi_max..] -> hring[..hi_max] -> ring[best_oi]
        h_ordered = hring[hi_max:] + hring[:hi_max]
        ring = ring[: best_oi + 1] + h_ordered + [hring[hi_max], ring[best_oi]] + ring[best_oi + 1 :]

    def _point_in_tri(px: float, py: float, ax: float, ay: float, bx: float, by: float, cx: float, cy: float) -> bool:
        c1 = (bx - ax) * (py - ay) - (by - ay) * (px - ax)
        c2 = (cx - bx) * (py - by) - (cy - by) * (px - bx)
        c3 = (ax - cx) * (py - cy) - (ay - cy) * (px - cx)
        return c1 >= -1e-9 and c2 >= -1e-9 and c3 >= -1e-9

    vert_map: dict[tuple[int, int], int] = {}
    verts: list[tuple[float, float]] = []

    def get_vid(x: float, y: float) -> int:
        key = (int(round(x * 2000.0)), int(round(y * 2000.0)))
        vid = vert_map.get(key)
        if vid is None:
            vid = len(verts)
            vert_map[key] = vid
            verts.append((key[0] / 2000.0, key[1] / 2000.0))
        return vid

    work = list(range(len(ring)))
    tris: list[tuple[int, int, int]] = []
    guard = 0
    max_guard = len(work) * len(work) + 16
    while len(work) > 3 and guard < max_guard:
        guard += 1
        ear_found = False
        m = len(work)
        for i in range(m):
            i_prev = work[(i - 1) % m]
            i_cur = work[i]
            i_next = work[(i + 1) % m]
            ax, ay = ring[i_prev]
            bx, by = ring[i_cur]
            cx, cy = ring[i_next]
            area2 = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax)
            if area2 <= 1e-7:
                continue
            has_inside = False
            for j in range(m):
                idx_j = work[j]
                if idx_j in (i_prev, i_cur, i_next):
                    continue
                px, py = ring[idx_j]
                if _point_in_tri(px, py, ax, ay, bx, by, cx, cy):
                    has_inside = True
                    break
            if has_inside:
                continue
            ia, ib, ic = get_vid(ax, ay), get_vid(bx, by), get_vid(cx, cy)
            if ia != ib and ib != ic and ic != ia:
                tris.append((ia, ib, ic))
            work.pop(i)
            ear_found = True
            break
        if not ear_found:
            break

    if len(work) == 3:
        ax, ay = ring[work[0]]
        bx, by = ring[work[1]]
        cx, cy = ring[work[2]]
        area2 = (bx - ax) * (cy - ay) - (by - ay) * (cx - ax)
        if area2 > 1e-7:
            ia, ib, ic = get_vid(ax, ay), get_vid(bx, by), get_vid(cx, cy)
            if ia != ib and ib != ic and ic != ia:
                tris.append((ia, ib, ic))

    if not tris:
        raise ValueError("Empty earcut triangulation")

    dir_edges: Counter[tuple[int, int]] = Counter()
    undir_edges: Counter[tuple[int, int]] = Counter()
    for a, b, c in tris:
        for u, v in ((a, b), (b, c), (c, a)):
            dir_edges[(u, v)] += 1
            undir_edges[(min(u, v), max(u, v))] += 1
    if any(cnt > 1 for cnt in dir_edges.values()) or any(cnt > 2 for cnt in undir_edges.values()):
        raise ValueError("Non-manifold earcut edge")
    boundary: list[tuple[int, int]] = [
        (u, v) for (u, v), cnt in dir_edges.items() if cnt == 1 and dir_edges.get((v, u), 0) == 0
    ]
    if not boundary:
        raise ValueError("Earcut triangulation has no boundary")
    return np.asarray(verts, dtype=np.float64), np.asarray(tris, dtype=np.int32), boundary


def _triangulate_poly_2d_with_fallback(
    poly_2d: Polygon,
) -> tuple[np.ndarray, np.ndarray, list[tuple[int, int]]]:
    cleaned = _clean_polygon_2d(poly_2d, min_area=0.04)
    if cleaned is None:
        raise ValueError("Cannot extrude empty polygon")

    tri_result = None
    for candidate in (
        cleaned.simplify(0.02, preserve_topology=True),
        cleaned,
        cleaned.simplify(0.05, preserve_topology=True),
        cleaned.simplify(0.12, preserve_topology=True),
        cleaned.simplify(0.20, preserve_topology=True),
        cleaned.buffer(0.01, join_style="bevel").buffer(-0.01, join_style="bevel"),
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
        for ear_cand in (
            cleaned,
            cleaned.simplify(0.05, preserve_topology=True),
            cleaned.simplify(0.15, preserve_topology=True),
            cleaned.buffer(-0.01, join_style="bevel").buffer(0.01, join_style="bevel"),
        ):
            ec = _clean_polygon_2d(ear_cand, min_area=0.02)
            if ec is None:
                continue
            try:
                tri_result = _triangulate_2d_earcut(ec)
                break
            except ValueError:
                continue
    if tri_result is None:
        try:
            tri_result = _triangulate_2d_interior_delaunay(cleaned.buffer(0))
        except ValueError:
            raise ValueError("Failed strict interior polygon triangulation")
    return tri_result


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
    pts2, tris2, boundary = _triangulate_poly_2d_with_fallback(poly_2d)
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


def _extrude_roof_to_flat_base_prism(
    origin: np.ndarray,
    u_axis: np.ndarray,
    v_axis: np.ndarray,
    n_axis: np.ndarray,
    poly_2d: Polygon,
    y_base: float,
    mat_top: int,
    mat_bot: int,
    mat_gable: int,
    mat_eave: int,
    ao_top: int = 245,
    ao_bot: int = 165,
    ao_side: int = 215,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """
    Extrude a sloped roof polygon downward to a horizontal base at y_base, closing
    vertical gable tympanum walls solidly with zero open under-ridge daylight gaps.
    """
    pts2, tris2, boundary = _triangulate_poly_2d_with_fallback(poly_2d)
    p_top = origin[None, :] + pts2[:, 0:1] * u_axis[None, :] + pts2[:, 1:2] * v_axis[None, :]
    y_b = min(float(y_base), float(p_top[:, 1].min()) - 0.24)
    p_bot = p_top.copy()
    p_bot[:, 1] = y_b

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

    out_tris[0:n_cap] = p_top[tris2]
    out_mats[0:n_cap] = mat_top
    out_ao[0:n_cap] = ao_top
    out_uvs[0:n_cap] = uv2[tris2]

    tris2_rev = tris2[:, [0, 2, 1]]
    out_tris[n_cap : 2 * n_cap] = p_bot[tris2_rev]
    out_mats[n_cap : 2 * n_cap] = mat_bot
    out_ao[n_cap : 2 * n_cap] = ao_bot
    out_uvs[n_cap : 2 * n_cap] = uv2[tris2_rev]

    idx = 2 * n_cap
    u_acc = 0.0
    for a, b in boundary:
        elen = float(math.hypot(p_top[b, 0] - p_top[a, 0], p_top[b, 2] - p_top[a, 2]))
        da = float(p_top[a, 1] - y_b)
        db = float(p_top[b, 1] - y_b)
        side_mat = mat_gable if (0.5 * (da + db)) > 0.42 else mat_eave

        out_tris[idx, 0] = p_bot[a]
        out_tris[idx, 1] = p_bot[b]
        out_tris[idx, 2] = p_top[b]
        out_mats[idx] = side_mat
        out_ao[idx] = ao_side
        out_uvs[idx] = np.array([[u_acc, 0.0], [u_acc + elen, 0.0], [u_acc + elen, db]], dtype=np.float32)

        out_tris[idx + 1, 0] = p_bot[a]
        out_tris[idx + 1, 1] = p_top[b]
        out_tris[idx + 1, 2] = p_top[a]
        out_mats[idx + 1] = side_mat
        out_ao[idx + 1] = ao_side
        out_uvs[idx + 1] = np.array([[u_acc, 0.0], [u_acc + elen, db], [u_acc, da]], dtype=np.float32)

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


def _pt_tri_closest_3d(p: np.ndarray, a: np.ndarray, b: np.ndarray, c: np.ndarray) -> np.ndarray:
    """Closest point on triangle (a, b, c) to point p in 3D (Ericson)."""
    ab = b - a
    ac = c - a
    ap = p - a
    d1 = float(np.dot(ab, ap))
    d2 = float(np.dot(ac, ap))
    if d1 <= 0.0 and d2 <= 0.0:
        return a
    bp = p - b
    d3 = float(np.dot(ab, bp))
    d4 = float(np.dot(ac, bp))
    if d3 >= 0.0 and d4 <= d3:
        return b
    vc = d1 * d4 - d3 * d2
    if vc <= 0.0 and d1 >= 0.0 and d3 <= 0.0:
        return a + (d1 / (d1 - d3)) * ab
    cp = p - c
    d5 = float(np.dot(ab, cp))
    d6 = float(np.dot(ac, cp))
    if d6 >= 0.0 and d5 <= d6:
        return c
    vb = d5 * d2 - d1 * d6
    if vb <= 0.0 and d2 >= 0.0 and d6 <= 0.0:
        return a + (d2 / (d2 - d6)) * ac
    va = d3 * d6 - d5 * d4
    if va <= 0.0 and (d4 - d3) >= 0.0 and (d5 - d6) >= 0.0:
        return b + ((d4 - d3) / ((d4 - d3) + (d5 - d6))) * (c - b)
    denom = 1.0 / (va + vb + vc)
    return a + ab * (vb * denom) + ac * (vc * denom)


def _pt_tri_dist_3d(p: np.ndarray, a: np.ndarray, b: np.ndarray, c: np.ndarray) -> float:
    """Exact 3D Euclidean distance from point p to triangle (a, b, c) (Ericson)."""
    return float(np.linalg.norm(p - _pt_tri_closest_3d(p, a, b, c)))


def _zone_min_dist_3d(za: CgaZoneMesh, zb: CgaZoneMesh, early_tol: float | None = None) -> float:
    """Symmetric 3D vertex-to-triangle minimum Euclidean distance between two zones."""
    if early_tol is not None:
        if np.any(za.bounds_max < zb.bounds_min - early_tol) or np.any(zb.bounds_max < za.bounds_min - early_tol):
            return early_tol + 1.0
    # Match Cut37q2SionGeometryTests::ZonesTouchWithin3D byte-for-byte: use render_tris only
    # (kit-covered WallBays have empty render_tris, so roofs must actually touch visible slabs/cores/plinths
    # or other connected roofs within early_tol rather than passing against hidden col_tris).
    ta = za.render_tris
    tb = zb.render_tris
    if len(ta) == 0 or len(tb) == 0:
        return 1e9
    va = np.unique(ta.reshape(-1, 3), axis=0)
    vb = np.unique(tb.reshape(-1, 3), axis=0)
    ta_min = ta.min(axis=1)
    ta_max = ta.max(axis=1)
    tb_min = tb.min(axis=1)
    tb_max = tb.max(axis=1)
    best = 1e9
    tol_check = early_tol if early_tol is not None else 1e9

    for p in va:
        if early_tol is not None and (np.any(p < zb.bounds_min - early_tol) or np.any(p > zb.bounds_max + early_tol)):
            continue
        d_box = np.maximum(0.0, np.maximum(tb_min - p[None, :], p[None, :] - tb_max))
        d2_box = np.sum(d_box * d_box, axis=1)
        order = np.argsort(d2_box)
        for ti in order:
            if d2_box[ti] > min(best, tol_check) ** 2 + 1e-9:
                break
            d = _pt_tri_dist_3d(p, tb[ti, 0], tb[ti, 1], tb[ti, 2])
            if d < best:
                best = d
                if early_tol is not None and best <= early_tol:
                    return best
    for p in vb:
        if early_tol is not None and (np.any(p < za.bounds_min - early_tol) or np.any(p > za.bounds_max + early_tol)):
            continue
        d_box = np.maximum(0.0, np.maximum(ta_min - p[None, :], p[None, :] - ta_max))
        d2_box = np.sum(d_box * d_box, axis=1)
        order = np.argsort(d2_box)
        for ti in order:
            if d2_box[ti] > min(best, tol_check) ** 2 + 1e-9:
                break
            d = _pt_tri_dist_3d(p, ta[ti, 0], ta[ti, 1], ta[ti, 2])
            if d < best:
                best = d
                if early_tol is not None and best <= early_tol:
                    return best
    return best


def _zone_xz_y_within(zu: CgaZoneMesh, zv: CgaZoneMesh, xz_pad: float, y_tol: float) -> bool:
    """True if any vertex/triangle pair between non-roof support zu and roof zv is within xz_pad horizontally & y_tol vertically."""
    if zu.bounds_max[0] < zv.bounds_min[0] - xz_pad or zu.bounds_min[0] > zv.bounds_max[0] + xz_pad:
        return False
    if zu.bounds_max[2] < zv.bounds_min[2] - xz_pad or zu.bounds_min[2] > zv.bounds_max[2] + xz_pad:
        return False
    if zu.bounds_max[1] < zv.bounds_min[1] - y_tol or zu.bounds_min[1] > zv.bounds_max[1] + y_tol:
        return False
    ta = zu.col_tris if len(zu.col_tris) > 0 else zu.render_tris
    tb = zv.render_tris if len(zv.render_tris) > 0 else zv.col_tris
    if len(ta) == 0 or len(tb) == 0:
        return False
    va = np.unique(ta.reshape(-1, 3), axis=0)
    vb = np.unique(tb.reshape(-1, 3), axis=0)
    va_f = va[va[:, 1] >= zv.bounds_min[1] - y_tol]
    if len(va_f) == 0:
        va_f = va
    vb_f = vb[vb[:, 1] <= zu.bounds_max[1] + y_tol]
    if len(vb_f) == 0:
        vb_f = vb
    xz_pad2 = xz_pad * xz_pad
    tb_min = tb.min(axis=1)
    tb_max = tb.max(axis=1)
    for p in va_f:
        if p[0] < zv.bounds_min[0] - xz_pad or p[0] > zv.bounds_max[0] + xz_pad:
            continue
        if p[2] < zv.bounds_min[2] - xz_pad or p[2] > zv.bounds_max[2] + xz_pad:
            continue
        cand = np.flatnonzero(
            (tb_max[:, 0] >= p[0] - xz_pad) & (tb_min[:, 0] <= p[0] + xz_pad)
            & (tb_max[:, 2] >= p[2] - xz_pad) & (tb_min[:, 2] <= p[2] + xz_pad)
            & (tb_max[:, 1] >= p[1] - y_tol) & (tb_min[:, 1] <= p[1] + y_tol)
        )
        for ti in cand:
            q = _pt_tri_closest_3d(p, tb[ti, 0], tb[ti, 1], tb[ti, 2])
            if abs(float(p[1] - q[1])) <= y_tol and ((p[0] - q[0]) ** 2 + (p[2] - q[2]) ** 2) <= xz_pad2:
                return True
    ta_min = ta.min(axis=1)
    ta_max = ta.max(axis=1)
    for p in vb_f:
        if p[0] < zu.bounds_min[0] - xz_pad or p[0] > zu.bounds_max[0] + xz_pad:
            continue
        if p[2] < zu.bounds_min[2] - xz_pad or p[2] > zu.bounds_max[2] + xz_pad:
            continue
        cand = np.flatnonzero(
            (ta_max[:, 0] >= p[0] - xz_pad) & (ta_min[:, 0] <= p[0] + xz_pad)
            & (ta_max[:, 2] >= p[2] - xz_pad) & (ta_min[:, 2] <= p[2] + xz_pad)
            & (ta_max[:, 1] >= p[1] - y_tol) & (ta_min[:, 1] <= p[1] + y_tol)
        )
        for ti in cand:
            q = _pt_tri_closest_3d(p, ta[ti, 0], ta[ti, 1], ta[ti, 2])
            if abs(float(p[1] - q[1])) <= y_tol and ((p[0] - q[0]) ** 2 + (p[2] - q[2]) ** 2) <= xz_pad2:
                return True
    return False


def _split_tris_connected_components(tris: np.ndarray) -> list[np.ndarray]:
    """Split a (N, 3, 3) triangle soup into vertex-welded (5 mm) connected component index arrays."""
    n_t = len(tris)
    if n_t == 0:
        return []
    q = np.round(tris.reshape(-1, 3) * 200.0).astype(np.int64)
    _, inv = np.unique(np.ascontiguousarray(q).view(np.dtype((np.void, 24))).ravel(), return_inverse=True)
    ti = inv.reshape(n_t, 3)
    parent = list(range(int(inv.max()) + 1))

    def _find(x: int) -> int:
        while parent[x] != x:
            parent[x] = parent[parent[x]]
            x = parent[x]
        return x

    for a, b, c in ti:
        ra, rb, rc = _find(int(a)), _find(int(b)), _find(int(c))
        if ra != rb:
            parent[rb] = ra
            rb = ra
        if ra != rc:
            parent[rc] = ra

    groups: dict[int, list[int]] = defaultdict(list)
    for idx_t in range(n_t):
        groups[_find(int(ti[idx_t, 0]))].append(idx_t)
    return [np.asarray(idxs, dtype=np.int64) for idxs in groups.values()]


def _tris_xz_y_contact(
    sup_tris: np.ndarray,
    sup_bmin: np.ndarray,
    sup_bmax: np.ndarray,
    comp_tris: np.ndarray,
    comp_bmin: np.ndarray,
    comp_bmax: np.ndarray,
    xz_pad: float,
    y_tol: float,
    upward_only_sup: bool = False,
) -> bool:
    """True if any vertex/triangle pair between sup_tris and comp_tris meets within xz_pad horizontally and y_tol vertically."""
    if (
        sup_bmax[0] < comp_bmin[0] - xz_pad or sup_bmin[0] > comp_bmax[0] + xz_pad
        or sup_bmax[2] < comp_bmin[2] - xz_pad or sup_bmin[2] > comp_bmax[2] + xz_pad
        or sup_bmax[1] < comp_bmin[1] - y_tol or sup_bmin[1] > comp_bmax[1] + y_tol
    ):
        return False
    ta = sup_tris
    if upward_only_sup and len(ta) > 0:
        cr = np.cross(ta[:, 1] - ta[:, 0], ta[:, 2] - ta[:, 0])
        nl = np.linalg.norm(cr, axis=1)
        ta_max_y = ta[:, :, 1].max(axis=1)
        ta_min_y = ta[:, :, 1].min(axis=1)
        up_mask = (
            (nl > 1e-6)
            & ((cr[:, 1] / np.maximum(1e-9, nl)) > 0.15)
            & (ta_max_y >= comp_bmin[1] - y_tol)
            & (ta_max_y <= comp_bmax[1] + 0.35)
            & (ta_min_y >= comp_bmin[1] - y_tol - 0.55)
        )
        ta = ta[up_mask]
    if len(ta) == 0 or len(comp_tris) == 0:
        return False

    tb = comp_tris
    xz_pad2 = xz_pad * xz_pad
    ta_min = ta.min(axis=1)
    ta_max = ta.max(axis=1)
    vb = np.unique(tb.reshape(-1, 3), axis=0)
    vb_f = vb[vb[:, 1] <= comp_bmin[1] + (0.35 if upward_only_sup else max(0.35, float(comp_bmax[1] - comp_bmin[1])))]
    if len(vb_f) == 0:
        vb_f = vb
    for p in vb_f:
        if p[0] < sup_bmin[0] - xz_pad or p[0] > sup_bmax[0] + xz_pad:
            continue
        if p[2] < sup_bmin[2] - xz_pad or p[2] > sup_bmax[2] + xz_pad:
            continue
        cand = np.flatnonzero(
            (ta_max[:, 0] >= p[0] - xz_pad) & (ta_min[:, 0] <= p[0] + xz_pad)
            & (ta_max[:, 2] >= p[2] - xz_pad) & (ta_min[:, 2] <= p[2] + xz_pad)
            & (ta_max[:, 1] >= p[1] - y_tol) & (ta_min[:, 1] <= p[1] + 0.35)
        )
        for ti in cand:
            q = _pt_tri_closest_3d(p, ta[ti, 0], ta[ti, 1], ta[ti, 2])
            dy = float(p[1] - q[1])
            if -0.35 <= dy <= y_tol and ((p[0] - q[0]) ** 2 + (p[2] - q[2]) ** 2) <= xz_pad2:
                return True

    tb_min = tb.min(axis=1)
    tb_max = tb.max(axis=1)
    va = np.unique(ta.reshape(-1, 3), axis=0)
    va_f = va[(va[:, 1] >= comp_bmin[1] - y_tol) & (va[:, 1] <= comp_bmax[1] + 0.35)]
    for p in va_f:
        if p[0] < comp_bmin[0] - xz_pad or p[0] > comp_bmax[0] + xz_pad:
            continue
        if p[2] < comp_bmin[2] - xz_pad or p[2] > comp_bmax[2] + xz_pad:
            continue
        cand = np.flatnonzero(
            (tb_max[:, 0] >= p[0] - xz_pad) & (tb_min[:, 0] <= p[0] + xz_pad)
            & (tb_max[:, 2] >= p[2] - xz_pad) & (tb_min[:, 2] <= p[2] + xz_pad)
            & (tb_max[:, 1] >= p[1] - 0.35) & (tb_min[:, 1] <= p[1] + y_tol)
        )
        for ti in cand:
            q = _pt_tri_closest_3d(p, tb[ti, 0], tb[ti, 1], tb[ti, 2])
            dy = float(q[1] - p[1])
            if -0.35 <= dy <= y_tol and ((p[0] - q[0]) ** 2 + (p[2] - q[2]) ** 2) <= xz_pad2:
                return True
    return False


def _find_unsupported_roof_comp_tri_groups(
    non_roof_groups: list[tuple[np.ndarray, np.ndarray, np.ndarray]],
    roof_zone_tris: list[tuple[int, np.ndarray]],
    y_tol: float = 0.60,
    xz_pad: float = 0.55,
    flat_y_tol: float = 0.35,
) -> list[tuple[int, np.ndarray]]:
    """Evaluate roof support PER CONNECTED SUB-COMPONENT (never per packed multi-wing RoofSegment zone).

    Returns list of `(zone_index, tri_idx_arr)` for every disconnected roof sub-component unreachable
    from non-roof support geometry via vertical/3D eave-buffered BFS. Flat slabs (`dy <= 0.45 m`)
    must rest on an upward-facing supporting deck/wall-top/pier-top within `flat_y_tol` (default 0.35 m),
    not merely brush past a vertical wall shaft.
    """
    comps: list[dict] = []
    for rz_idx, tris in roof_zone_tris:
        if len(tris) == 0:
            continue
        for idx_arr in _split_tris_connected_components(tris):
            ct = tris[idx_arr]
            pts = ct.reshape(-1, 3)
            bmin = pts.min(axis=0)
            bmax = pts.max(axis=0)
            dy = float(bmax[1] - bmin[1])
            comps.append({
                "zone_index": rz_idx,
                "idx_arr": idx_arr,
                "tris": ct,
                "bmin": bmin,
                "bmax": bmax,
                "is_flat": dy <= 0.45,
                "supported": False,
            })
    if not comps or not non_roof_groups:
        return []

    for c in comps:
        c_ytol = min(y_tol, flat_y_tol) if c["is_flat"] else y_tol
        for st, sbmin, sbmax in non_roof_groups:
            if _tris_xz_y_contact(
                st, sbmin, sbmax, c["tris"], c["bmin"], c["bmax"],
                xz_pad=xz_pad, y_tol=c_ytol, upward_only_sup=c["is_flat"],
            ):
                c["supported"] = True
                break

    for _ in range(8):
        sup_list = [c for c in comps if c["supported"]]
        if not sup_list or len(sup_list) == len(comps):
            break
        progressed = False
        for c in comps:
            if c["supported"]:
                continue
            c_ytol = min(y_tol, flat_y_tol) if c["is_flat"] else y_tol
            for oc in sup_list:
                if _tris_xz_y_contact(
                    oc["tris"], oc["bmin"], oc["bmax"], c["tris"], c["bmin"], c["bmax"],
                    xz_pad=min(xz_pad, 0.50), y_tol=c_ytol, upward_only_sup=c["is_flat"],
                ):
                    c["supported"] = True
                    progressed = True
                    break
        if not progressed:
            break

    return [(c["zone_index"], c["idx_arr"]) for c in comps if not c["supported"]]


def _find_unsupported_roof_zones(
    zones: list[CgaZoneMesh],
    y_tol: float = 0.60,
    xz_pad: float = 0.55,
) -> list[int]:
    """Return indices of ZONE_ROOF_SEGMENT zones containing ANY disconnected sub-component
    unreachable via per-component 3D/eave-buffered support BFS from non-roof zones.
    """
    roof_zone_tris: list[tuple[int, np.ndarray]] = []
    non_roof_groups: list[tuple[np.ndarray, np.ndarray, np.ndarray]] = []
    for z in zones:
        if z.zone_kind == ZONE_ROOF_SEGMENT:
            if (z.flags & (ZONE_FLAG_OVERPASS_DECK | ZONE_FLAG_ELEVATED_SPAN)) != 0:
                continue
            rt = z.render_tris if len(z.render_tris) > 0 else z.col_tris
            if len(rt) > 0:
                roof_zone_tris.append((z.zone_index, rt))
        elif z.zone_kind in (ZONE_FLOOR_SLAB, ZONE_WALL_BAY, ZONE_PLINTH, ZONE_INTERIOR_CORE):
            st = z.col_tris if len(z.col_tris) > 0 else z.render_tris
            if len(st) > 0:
                non_roof_groups.append((st, z.bounds_min, z.bounds_max))
    if not roof_zone_tris or not non_roof_groups:
        return []
    bad_comps = _find_unsupported_roof_comp_tri_groups(
        non_roof_groups, roof_zone_tris, y_tol=y_tol, xz_pad=xz_pad, flat_y_tol=0.35,
    )
    return sorted({rz_idx for rz_idx, _ in bad_comps})


def _check_upward_tris_cave_in(
    up_tris: np.ndarray,
    slab_layers: list[tuple[int, float, Polygon | MultiPolygon]],
    tol_m: float,
    vert_inset_m: float = 0.08,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Per-point exact anti-cave-in check for upward roof triangles against descending-Y FloorSlabs.

    Evaluates:
      1. Triangle centroid against exact `sp_poly` (highest FloorSlab directly under centroid).
      2. Each triangle vertex against inset `sp_poly.buffer(-vert_inset_m)` (highest FloorSlab
         strictly under that vertex), so legitimate mansard/hip slopes meeting a top FloorSlab
         perimeter at eave/ridge height and sloping outward over a lower FloorSlab are NEVER
         falsely flagged as plunging into the upper FloorSlab.

    Returns `(plunge_mask, req_slab_y, has_slab_under, cent_slab_y, viol_slab_idx)`.
    """
    n = len(up_tris)
    if n == 0 or not slab_layers:
        empty_b = np.zeros(n, dtype=bool)
        empty_f = np.full(n, -1e9, dtype=np.float64)
        empty_i = np.full(n, -1, dtype=np.int32)
        return empty_b, empty_f, empty_b, empty_f, empty_i

    cents = up_tris.mean(axis=1)
    cent_sy = np.full(n, -1e9, dtype=np.float64)
    cent_sidx = np.full(n, -1, dtype=np.int32)
    for si_pos, (_szi, sy_val, sp_poly) in enumerate(slab_layers):
        unass = cent_sidx < 0
        if not np.any(unass):
            break
        hits = np.zeros(n, dtype=bool)
        hits[unass] = shapely.contains_xy(sp_poly, cents[unass, 0], cents[unass, 2])
        if np.any(hits):
            cent_sy[hits] = sy_val
            cent_sidx[hits] = si_pos

    has_under = cent_sidx >= 0
    plunge_m = has_under & (cents[:, 1] < cent_sy - tol_m)
    req_sy = np.where(plunge_m, cent_sy, -1e9)
    viol_sidx = np.where(plunge_m, cent_sidx, -1)

    inset_layers: list[tuple[int, float, Polygon | MultiPolygon]] = []
    for si_pos, (_szi, sy_val, sp_poly) in enumerate(slab_layers):
        sp_in = sp_poly.buffer(-vert_inset_m, join_style="bevel") if vert_inset_m > 0.0 else sp_poly
        if sp_in is None or sp_in.is_empty:
            sp_in = sp_poly
        inset_layers.append((si_pos, sy_val, sp_in))

    for vi in range(3):
        vx = up_tris[:, vi, 0]
        vy = up_tris[:, vi, 1]
        vz = up_tris[:, vi, 2]
        v_sy = np.full(n, -1e9, dtype=np.float64)
        v_sidx = np.full(n, -1, dtype=np.int32)
        for si_pos, sy_val, sp_in in inset_layers:
            unass = v_sidx < 0
            if not np.any(unass):
                break
            hits = np.zeros(n, dtype=bool)
            hits[unass] = shapely.contains_xy(sp_in, vx[unass], vz[unass])
            if np.any(hits):
                v_sy[hits] = sy_val
                v_sidx[hits] = si_pos
        v_hit = v_sidx >= 0
        v_plunge = v_hit & (vy < v_sy - tol_m)
        if np.any(v_plunge):
            better = v_plunge & (v_sy > req_sy)
            req_sy = np.where(better, v_sy, req_sy)
            viol_sidx = np.where(better, v_sidx, viol_sidx)
            plunge_m |= v_plunge

    return plunge_m, req_sy, has_under, cent_sy, viol_sidx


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
    is_flat_roof: bool,
    ground_rel_y: float,
    roof_rel_y: float,
    uuid: str = "",
) -> tuple[int, int]:
    """Return (micro_zone, arch_style) per Sion local flavor rules."""
    nl = name.lower()
    u_up = uuid.upper()
    ce = float(pts_enz[:, 0].mean())
    cn = float(pts_enz[:, 1].mean())
    min_z = float(pts_enz[:, 2].min())

    # Hilltop historic fortifications (Valère / Tourbillon >= 48m in hill fortress polygon, >= 70m named/sacral,
    # or any Mauer gross monument wall >= 20m)
    in_valere_tourbillon_hill = (2594180.0 <= ce <= 2594650.0 and 1120180.0 <= cn <= 1120660.0)
    in_valere_west_ridge = (2594160.0 <= ce <= 2594650.0 and 1120180.0 <= cn <= 1120660.0)
    if (
        (ground_rel_y >= 70.0 and (
            objektart in ("Sakrales Gebaeude", "Kapelle", "Sakraler Turm", "Mauer gross")
            or any(k in nl for k in ("valère", "valere", "tourbillon", "basilique", "château", "chateau", "tous-les-saints"))
            or in_valere_west_ridge
        ))
        or (ground_rel_y >= 48.0 and in_valere_tourbillon_hill)
        or ("sorciers" in nl)
        or (u_up == UUID_TOUR_DES_SORCIERS)
        or (objektart == "Mauer gross" and ground_rel_y >= 20.0)
    ):
        return MICRO_FORTRESS, ARCH_FORTRESS

    # Valley monumental, sacred, educational, medical, stadium & civic structures
    if (
        objektart in ("Sakrales Gebaeude", "Kapelle", "Sakraler Turm")
        or u_up in ({UUID_CATHEDRALE, UUID_ST_THEODULE, UUID_JESUIT, UUID_GARE_SBB, UUID_HOTEL_DE_VILLE} | UUID_STADE_STANDS)
        or any(k in nl for k in (
            "spital", "hôpital", "hopital", "hôtel de ville", "hotel de ville", "palais",
            "gouvernement", "théâtre", "theatre", "école", "ecole", "collège", "college",
            "gare", "tribunal", "musée", "musee", "cathédral", "stade", "piscine", "patinoire",
        ))
        or (objektart == "Offenes Gebaeude" and cn >= 1119900.0 and ground_rel_y < 55.0)
    ):
        return MICRO_CIVIC, ARCH_RESIDENTIAL

    dx = float(pts_enz[:, 0].max() - pts_enz[:, 0].min())
    dn = float(pts_enz[:, 1].max() - pts_enz[:, 1].min())
    area_box = dx * dn
    is_flat_roof_75 = bool(area_box > 750.0 and min_z < 508.0 and is_flat_roof)

    in_nw_clavau = ce < 2593840.0 and cn > 1120420.0 and ground_rel_y > 28.0
    in_old_town_box = 2593700.0 <= ce <= 2594600.0 and 1120000.0 <= cn <= 1120650.0
    non_industrial_obj = objektart not in (
        "Offenes Gebaeude", "Flugdach", "Unterirdisches Gebaeude", "Im Bau", "Lagertank", "Treibhaus"
    )

    # Large flat-roof urban-core commercial complexes (Place du Scex b#402/b#555, Rue de Lausanne)
    # take precedence over generic Ronquoz flat-roof industrial rules.
    if (
        is_flat_roof_75
        and non_industrial_obj
        and 2593300.0 <= ce <= 2594450.0
        and cn >= 1119900.0
        and not in_nw_clavau
    ):
        return MICRO_MODERN_COMMERCIAL, ARCH_RESIDENTIAL

    # Historic Old Town (with NW hillside exclusion -> Clavau for Chemin du Calvaire)
    if in_old_town_box:
        if in_nw_clavau:
            return MICRO_CLAVAU, ARCH_RESIDENTIAL
        return MICRO_OLD_TOWN, ARCH_RESIDENTIAL

    # Av. de France / Place de la Gare urban commercial corridor (outside Old Town)
    if 2593350.0 <= ce <= 2594200.0 and 1119520.0 <= cn < 1120080.0:
        if non_industrial_obj:
            return MICRO_MODERN_COMMERCIAL, ARCH_RESIDENTIAL

    if objektart in ("Hochhaus", "Offenes Gebaeude", "Flugdach", "Unterirdisches Gebaeude", "Im Bau", "Lagertank", "Treibhaus"):
        return MICRO_RONQUOZ, ARCH_INDUSTRIAL

    if is_flat_roof_75:
        return MICRO_RONQUOZ, ARCH_INDUSTRIAL

    if cn < 1119900.0:
        return MICRO_RONQUOZ, ARCH_INDUSTRIAL

    if cn >= 1120650.0 and ground_rel_y > 14.0:
        return MICRO_CLAVAU, ARCH_RESIDENTIAL

    height = roof_rel_y - ground_rel_y
    if (ce >= 2594500.0 and cn < 1120350.0) or (height >= 12.5 and cn >= 1119900.0):
        return MICRO_VISSIGEN, ARCH_RESIDENTIAL

    return MICRO_SUBURBAN, ARCH_RESIDENTIAL


def _choose_building_palette(
    b_hash: int,
    micro_zone: int,
    objektart: str,
    uuid: str = "",
    area_approx: float = 200.0,
    ortho_roof_pal: int | None = None,
) -> dict[str, int]:
    """Select deterministic material palette IDs & structural material classes for a building."""
    u_up = uuid.upper()
    crepis_choices = [
        PAL_CREPIS_OCHRE,
        PAL_CREPIS_CREAM,
        PAL_CREPIS_VENETIAN_RED,
        PAL_CREPIS_SAGE,
        PAL_CREPIS_SAND,
    ]
    shutter_choices = [PAL_SHUTTER_GREEN, PAL_SHUTTER_RED, PAL_SHUTTER_BROWN]
    valid_ortho_roof = (
        int(ortho_roof_pal)
        if ortho_roof_pal in (PAL_ROOF_TERRACOTTA, PAL_ROOF_LAUZES, PAL_ROOF_INDUSTRIAL)
        else None
    )

    if u_up == UUID_TOURBILLON_KEEP or u_up == UUID_TOURBILLON_DONJON or u_up in UUID_TOURBILLON_RAMPARTS:
        return {
            "plinth": PAL_PLINTH_STONE,
            "wall": PAL_SCORCHED_STONE,
            "interior": PAL_SCORCHED_STONE,
            "slab": PAL_FORTRESS_STONE,
            "trim": PAL_FORTRESS_STONE,
            "roof": PAL_ROOF_LAUZES,
            "shutter": PAL_SHUTTER_BROWN,
            "wall_class": MAT_CLASS_FORTRESS_STONE,
            "roof_class": MAT_CLASS_FORTRESS_STONE,
            "plinth_class": MAT_CLASS_FORTRESS_STONE,
        }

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
        is_hdv = u_up == UUID_HOTEL_DE_VILLE
        is_palais_gouv = u_up == "{C5E5118D-B365-42C2-ACB9-5D2B3968D5BD}"
        is_majorie_keep = u_up in MAJORIE_KEEP_UUIDS
        if is_majorie_keep:
            # Chateau de la Majorie & Musee d'art du Valais (Vidomnat): weathered medieval Valais
            # moellons fieldstone keeps with pale dressed limestone trims/coping & dark ardoise slate roofs.
            return {
                "plinth": PAL_DRY_STONE_WALL,
                "wall": PAL_DRY_STONE_WALL,
                "interior": PAL_INTERIOR_PLASTER,
                "slab": PAL_DRY_STONE_WALL,
                "trim": PAL_STONE_TRIM,
                "roof": PAL_ROOF_LAUZES,
                "shutter": PAL_ROOF_LAUZES,
                "wall_class": MAT_CLASS_MASONRY,
                "roof_class": MAT_CLASS_MASONRY,
                "plinth_class": MAT_CLASS_FORTRESS_STONE,
            }
        default_roof = PAL_ROOF_LAUZES if (is_hdv or is_palais_gouv or (b_hash // 5) % 5 != 0) else PAL_ROOF_TERRACOTTA
        return {
            "plinth": PAL_PLINTH_STONE,
            "wall": PAL_CREPIS_VENETIAN_RED if is_palais_gouv else (PAL_SANDSTONE_CIVIC if is_hdv else crepis_choices[b_hash % len(crepis_choices)]),
            "interior": PAL_INTERIOR_PLASTER,
            "slab": PAL_CONCRETE_SLAB,
            "trim": PAL_CREPIS_OCHRE if is_palais_gouv else (PAL_SANDSTONE_CIVIC if is_hdv else PAL_STONE_TRIM),
            "roof": PAL_ROOF_LAUZES if is_palais_gouv else (valid_ortho_roof if valid_ortho_roof is not None else default_roof),
            "shutter": PAL_SHUTTER_RED if is_palais_gouv else shutter_choices[(b_hash // 7) % len(shutter_choices)],
            "wall_class": MAT_CLASS_MASONRY,
            "roof_class": MAT_CLASS_MASONRY,
            "plinth_class": MAT_CLASS_FORTRESS_STONE,
        }
    if micro_zone == MICRO_CLAVAU:
        # True Valais vineyard guerites are small <= 42 m^2 stone huts; larger hillside villas &
        # apartment houses span 6 distinct Swiss Valais archetypes (ochre-yellow, dusty-rose,
        # butter-sand + clay tile, crisp modern white/slate, rubble-stone chalet, pale sage)
        # to eliminate SimCity-cloned monochrome hillside boxes (Daria Rule 3).
        is_guerite = area_approx <= 42.0
        if is_guerite:
            return {
                "plinth": PAL_DRY_STONE_WALL,
                "wall": PAL_FORTRESS_STONE,
                "interior": PAL_INTERIOR_PLASTER,
                "slab": PAL_CONCRETE_SLAB,
                "trim": PAL_STONE_TRIM,
                "roof": PAL_ROOF_LAUZES,
                "shutter": PAL_SHUTTER_BROWN,
                "wall_class": MAT_CLASS_FORTRESS_STONE,
                "roof_class": MAT_CLASS_MASONRY,
                "plinth_class": MAT_CLASS_FORTRESS_STONE,
            }
        arch_id = (b_hash // 3) % 6
        if arch_id == 0:
            # Archetype 0: Warm Valais ochre-yellow stucco apartment/villa + terracotta or ortho roof
            w_pal, tr_pal, pl_pal, sh_pal = PAL_CREPIS_OCHRE, PAL_STONE_TRIM, PAL_PLINTH_STONE, PAL_SHUTTER_BROWN
            r_pal = valid_ortho_roof if valid_ortho_roof in (PAL_ROOF_TERRACOTTA, PAL_ROOF_LAUZES) else PAL_ROOF_TERRACOTTA
        elif arch_id == 1:
            # Archetype 1: Terracotta / dusty-rose Valais townhouse + cool blue-grey slate
            w_pal, tr_pal, pl_pal, sh_pal = PAL_CREPIS_VENETIAN_RED, PAL_STONE_TRIM, PAL_PLINTH_STONE, PAL_SHUTTER_GREEN
            r_pal = PAL_ROOF_TERRACOTTA if valid_ortho_roof == PAL_ROOF_TERRACOTTA else PAL_ROOF_LAUZES
        elif arch_id == 2:
            # Archetype 2: Warm butter-sand alpine villa + warm clay terracotta tile roof
            w_pal, tr_pal, pl_pal, sh_pal = PAL_CREPIS_SAND, PAL_SANDSTONE_CIVIC, PAL_DRY_STONE_WALL, PAL_SHUTTER_RED
            r_pal = PAL_ROOF_TERRACOTTA
        elif arch_id == 3:
            # Archetype 3: Crisp modern Swiss cream/white stucco block + dark slate
            w_pal, tr_pal, pl_pal, sh_pal = PAL_CREPIS_CREAM, PAL_CONCRETE_SLAB, PAL_CONCRETE_SLAB, PAL_SHUTTER_BROWN
            r_pal = PAL_ROOF_TERRACOTTA if valid_ortho_roof == PAL_ROOF_TERRACOTTA else PAL_ROOF_LAUZES
        elif arch_id == 4:
            # Archetype 4: Traditional Valais dry-stone / ochre winegrower chalet + lauzes slate
            w_pal = PAL_DRY_STONE_WALL if area_approx <= 165.0 else PAL_CREPIS_OCHRE
            tr_pal, pl_pal, sh_pal = PAL_STONE_TRIM, PAL_DRY_STONE_WALL, PAL_SHUTTER_BROWN
            r_pal = PAL_ROOF_LAUZES
        else:
            # Archetype 5: Pale sage Valais villa + mixed terracotta/slate roof
            w_pal, tr_pal, pl_pal, sh_pal = PAL_CREPIS_SAGE, PAL_STONE_TRIM, PAL_PLINTH_STONE, PAL_SHUTTER_GREEN
            r_pal = PAL_ROOF_TERRACOTTA if (valid_ortho_roof == PAL_ROOF_TERRACOTTA or (b_hash % 2 == 0)) else PAL_ROOF_LAUZES
        return {
            "plinth": pl_pal,
            "wall": w_pal,
            "interior": PAL_INTERIOR_PLASTER,
            "slab": PAL_CONCRETE_SLAB,
            "trim": tr_pal,
            "roof": r_pal,
            "shutter": sh_pal,
            "wall_class": MAT_CLASS_MASONRY,
            "roof_class": MAT_CLASS_MASONRY,
            "plinth_class": MAT_CLASS_FORTRESS_STONE,
        }
    if micro_zone == MICRO_VISSIGEN:
        # ~70% warm Valais apartment plasters + ~30% genuine concrete-panel blocks
        is_concrete_panel = (b_hash % 10) < 3
        if is_concrete_panel:
            wall_pal = PAL_CONCRETE_AGGREGATE
            wall_cls = MAT_CLASS_CONCRETE
            trim_pal = PAL_CONCRETE_SLAB
        else:
            vissigen_plasters = [
                PAL_CREPIS_CREAM,
                PAL_CREPIS_SAND,
                PAL_CREPIS_OCHRE,
                PAL_CREPIS_SAGE,
                PAL_CREPIS_VENETIAN_RED,
                PAL_CREPIS_CREAM,
                PAL_CREPIS_SAND,
            ]
            wall_pal = vissigen_plasters[(b_hash // 10) % len(vissigen_plasters)]
            wall_cls = MAT_CLASS_MASONRY
            trim_pal = PAL_STONE_TRIM
        return {
            "plinth": PAL_CONCRETE_SLAB,
            "wall": wall_pal,
            "interior": PAL_INTERIOR_PLASTER,
            "slab": PAL_CONCRETE_SLAB,
            "trim": trim_pal,
            "roof": valid_ortho_roof if valid_ortho_roof is not None else PAL_ROOF_INDUSTRIAL,
            "shutter": shutter_choices[(b_hash // 7) % len(shutter_choices)],
            "wall_class": wall_cls,
            "roof_class": MAT_CLASS_CONCRETE if is_concrete_panel else MAT_CLASS_MASONRY,
            "plinth_class": MAT_CLASS_CONCRETE,
        }
    if micro_zone == MICRO_RONQUOZ:
        is_glass = objektart in ("Treibhaus",)
        if is_glass:
            wall_pal = PAL_WINDOW_DARK_GLASS
            wall_cls = MAT_CLASS_TIMBER_OR_GLASS
        else:
            ronquoz_choices = [
                (PAL_CORRUGATED_STEEL, MAT_CLASS_STEEL),
                (PAL_GALVANIZED_STEEL, MAT_CLASS_STEEL),
                (PAL_CONCRETE_AGGREGATE, MAT_CLASS_CONCRETE),
                (PAL_CREPIS_SAND, MAT_CLASS_MASONRY),
                (PAL_CREPIS_OCHRE, MAT_CLASS_MASONRY),
            ]
            wall_pal, wall_cls = ronquoz_choices[b_hash % len(ronquoz_choices)]
        return {
            "plinth": PAL_CONCRETE_SLAB,
            "wall": wall_pal,
            "interior": PAL_CONCRETE_SLAB,
            "slab": PAL_CONCRETE_SLAB,
            "trim": PAL_CONCRETE_SLAB,
            "roof": valid_ortho_roof if valid_ortho_roof is not None else PAL_ROOF_INDUSTRIAL,
            "shutter": PAL_SHUTTER_BROWN,
            "wall_class": wall_cls,
            "roof_class": MAT_CLASS_STEEL if wall_cls == MAT_CLASS_STEEL else MAT_CLASS_CONCRETE,
            "plinth_class": MAT_CLASS_CONCRETE,
        }
    if micro_zone == MICRO_MODERN_COMMERCIAL:
        # Av. de France left foreground apartment block (refs/av_de_france.jpg):
        # warm pale dusty-salmon plaster + east gable mural wall instead of grim dark-grey concrete.
        if u_up == "{7102FCF4-FE81-4301-A2B4-F12ED74578AA}":
            return {
                "plinth": PAL_PLINTH_STONE,
                "wall": PAL_CREPIS_VENETIAN_RED,
                "interior": PAL_INTERIOR_PLASTER,
                "slab": PAL_CONCRETE_SLAB,
                "trim": PAL_STONE_TRIM,
                "roof": PAL_ROOF_LAUZES,
                "shutter": PAL_BRIDGE_ASPHALT,
                "wall_class": MAT_CLASS_MASONRY,
                "roof_class": MAT_CLASS_MASONRY,
                "plinth_class": MAT_CLASS_MASONRY,
            }
        # Av. de France / C&A glazed commercial corner complex: warm cream limestone piers + dark glazed retail
        if u_up in (
            "{87E1E412-96FA-4498-9B4D-5AFC15361E4C}",
            "{D890AD2D-D9C5-41CA-B0BE-31EB52FFBE83}",
            "{CF75BAA5-6104-474E-B0C0-03B80653F37E}",
        ):
            return {
                "plinth": PAL_CONCRETE_SLAB,
                "wall": PAL_CREPIS_CREAM,
                "interior": PAL_INTERIOR_PLASTER,
                "slab": PAL_CONCRETE_SLAB,
                "trim": PAL_STONE_TRIM,
                "roof": PAL_ROOF_INDUSTRIAL,
                "shutter": PAL_BRIDGE_ASPHALT,
                "wall_class": MAT_CLASS_MASONRY,
                "roof_class": MAT_CLASS_CONCRETE,
                "plinth_class": MAT_CLASS_CONCRETE,
            }
        # Gare / Av. de France / Place du Scex: weighted Swiss commercial mix (crepis/stone + concrete + glass)
        comm_choices = [
            (PAL_CREPIS_CREAM, MAT_CLASS_MASONRY),
            (PAL_CREPIS_SAND, MAT_CLASS_MASONRY),
            (PAL_CREPIS_OCHRE, MAT_CLASS_MASONRY),
            (PAL_SANDSTONE_CIVIC, MAT_CLASS_MASONRY),
            (PAL_STONE_TRIM, MAT_CLASS_MASONRY),
            (PAL_CREPIS_CREAM, MAT_CLASS_MASONRY),
            (PAL_CREPIS_SAND, MAT_CLASS_MASONRY),
            (PAL_CONCRETE_AGGREGATE, MAT_CLASS_CONCRETE),
            (PAL_CONCRETE_SLAB, MAT_CLASS_CONCRETE),
            (PAL_WINDOW_DARK_GLASS, MAT_CLASS_TIMBER_OR_GLASS),
        ]
        wall_pal, wall_cls = comm_choices[b_hash % len(comm_choices)]
        return {
            "plinth": PAL_PLINTH_STONE if wall_cls == MAT_CLASS_MASONRY else PAL_CONCRETE_SLAB,
            "wall": wall_pal,
            "interior": PAL_INTERIOR_PLASTER,
            "slab": PAL_CONCRETE_SLAB,
            "trim": PAL_STONE_TRIM if wall_cls == MAT_CLASS_MASONRY else PAL_CONCRETE_SLAB,
            "roof": valid_ortho_roof if valid_ortho_roof is not None else PAL_ROOF_INDUSTRIAL,
            "shutter": shutter_choices[(b_hash // 5) % len(shutter_choices)],
            "wall_class": wall_cls,
            "roof_class": MAT_CLASS_MASONRY if wall_cls == MAT_CLASS_MASONRY else MAT_CLASS_CONCRETE,
            "plinth_class": MAT_CLASS_FORTRESS_STONE if wall_cls == MAT_CLASS_MASONRY else MAT_CLASS_CONCRETE,
        }
    if micro_zone == MICRO_CIVIC:
        is_sandstone = u_up in {UUID_CATHEDRALE, UUID_GARE_SBB, UUID_HOTEL_DE_VILLE, UUID_ST_THEODULE}
        is_stade = u_up in UUID_STADE_STANDS
        default_roof = PAL_CORRUGATED_STEEL if is_stade else PAL_ROOF_LAUZES
        return {
            "plinth": PAL_CONCRETE_SLAB if is_stade else PAL_PLINTH_STONE,
            "wall": PAL_CONCRETE_AGGREGATE if is_stade else (PAL_SANDSTONE_CIVIC if is_sandstone else (PAL_CREPIS_CREAM if b_hash % 2 == 0 else PAL_CREPIS_SAND)),
            "interior": PAL_INTERIOR_PLASTER,
            "slab": PAL_CONCRETE_SLAB,
            "trim": PAL_SANDSTONE_CIVIC if is_sandstone else PAL_STONE_TRIM,
            "roof": default_roof if is_stade else (valid_ortho_roof if valid_ortho_roof is not None else default_roof),
            "shutter": PAL_SHUTTER_GREEN,
            "wall_class": MAT_CLASS_CONCRETE if is_stade else MAT_CLASS_MASONRY,
            "roof_class": MAT_CLASS_STEEL if is_stade else MAT_CLASS_MASONRY,
            "plinth_class": MAT_CLASS_CONCRETE if is_stade else MAT_CLASS_FORTRESS_STONE,
        }
    # Suburban: 6 distinct Swiss Valais residential archetypes (ochre-yellow, dusty-rose,
    # butter-sand + clay tile, modern cream/gravel, alpine stone-trimmed, pale sage/aggregate)
    arch_id = (b_hash // 3) % 6
    if arch_id == 0:
        w_pal, tr_pal, pl_pal, sh_pal = PAL_CREPIS_OCHRE, PAL_STONE_TRIM, PAL_PLINTH_STONE, PAL_SHUTTER_BROWN
        sub_roof = PAL_ROOF_TERRACOTTA if (valid_ortho_roof != PAL_ROOF_LAUZES or (b_hash % 3 == 0)) else PAL_ROOF_LAUZES
        w_cls = MAT_CLASS_MASONRY
    elif arch_id == 1:
        w_pal, tr_pal, pl_pal, sh_pal = PAL_CREPIS_VENETIAN_RED, PAL_STONE_TRIM, PAL_PLINTH_STONE, PAL_SHUTTER_GREEN
        sub_roof = PAL_ROOF_TERRACOTTA if valid_ortho_roof == PAL_ROOF_TERRACOTTA else PAL_ROOF_LAUZES
        w_cls = MAT_CLASS_MASONRY
    elif arch_id == 2:
        w_pal, tr_pal, pl_pal, sh_pal = PAL_CREPIS_SAND, PAL_SANDSTONE_CIVIC, PAL_CONCRETE_SLAB, PAL_SHUTTER_RED
        sub_roof = PAL_ROOF_TERRACOTTA
        w_cls = MAT_CLASS_MASONRY
    elif arch_id == 3:
        w_pal, tr_pal, pl_pal, sh_pal = PAL_CREPIS_CREAM, PAL_CONCRETE_SLAB, PAL_CONCRETE_SLAB, PAL_SHUTTER_BROWN
        sub_roof = PAL_ROOF_INDUSTRIAL if (area_approx > 360.0 and valid_ortho_roof == PAL_ROOF_INDUSTRIAL) else PAL_ROOF_LAUZES
        w_cls = MAT_CLASS_MASONRY
    elif arch_id == 4:
        w_pal = PAL_DRY_STONE_WALL if area_approx <= 140.0 else PAL_CREPIS_OCHRE
        tr_pal, pl_pal, sh_pal = PAL_STONE_TRIM, PAL_DRY_STONE_WALL, PAL_SHUTTER_BROWN
        sub_roof = PAL_ROOF_LAUZES
        w_cls = MAT_CLASS_MASONRY
    else:
        is_modern_agg = area_approx > 320.0 and (b_hash % 3 == 0)
        w_pal = PAL_CONCRETE_AGGREGATE if is_modern_agg else PAL_CREPIS_SAGE
        tr_pal = PAL_CONCRETE_SLAB if is_modern_agg else PAL_STONE_TRIM
        pl_pal, sh_pal = PAL_CONCRETE_SLAB, PAL_SHUTTER_GREEN
        sub_roof = PAL_ROOF_INDUSTRIAL if is_modern_agg else (PAL_ROOF_TERRACOTTA if (b_hash % 2 == 0) else PAL_ROOF_LAUZES)
        w_cls = MAT_CLASS_CONCRETE if is_modern_agg else MAT_CLASS_MASONRY
    return {
        "plinth": pl_pal,
        "wall": w_pal,
        "interior": PAL_INTERIOR_PLASTER,
        "slab": PAL_CONCRETE_SLAB,
        "trim": tr_pal,
        "roof": sub_roof,
        "shutter": sh_pal,
        "wall_class": w_cls,
        "roof_class": MAT_CLASS_CONCRETE if sub_roof == PAL_ROOF_INDUSTRIAL else MAT_CLASS_MASONRY,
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


def _bevel_acute_needles(
    poly: Polygon,
    min_angle_deg: float = 20.0,
    min_tip_width: float = 0.65,
) -> Polygon:
    """
    2-3 pass convex acute-corner beveler: eliminates zero-thickness razor spikes
    (< min_angle_deg) by pulling acute tips back along their adjacent edges until
    cross-width reaches min_tip_width (creating >= ~90 deg blunt end-caps).
    """
    cur = shapely.geometry.polygon.orient(poly, sign=1.0)
    for _ in range(3):
        raw = list(cur.exterior.coords[:-1])
        pts: list[tuple[float, float]] = []
        for p in raw:
            if not pts or math.hypot(p[0] - pts[-1][0], p[1] - pts[-1][1]) >= 0.03:
                pts.append((float(p[0]), float(p[1])))
        while len(pts) > 3 and math.hypot(pts[0][0] - pts[-1][0], pts[0][1] - pts[-1][1]) < 0.03:
            pts.pop()
        n = len(pts)
        if n < 3:
            return cur

        new_pts: list[tuple[float, float]] = []
        modified = False
        for i in range(n):
            px, py = pts[i - 1]
            vx, vy = pts[i]
            nx, ny = pts[(i + 1) % n]
            e_in_x, e_in_y = px - vx, py - vy
            e_out_x, e_out_y = nx - vx, ny - vy
            len_in = math.hypot(e_in_x, e_in_y)
            len_out = math.hypot(e_out_x, e_out_y)
            if len_in < 0.35 or len_out < 0.35:
                new_pts.append((vx, vy))
                continue
            cos_a = max(-1.0, min(1.0, (e_in_x * e_out_x + e_in_y * e_out_y) / (len_in * len_out)))
            ang = math.acos(cos_a)
            ang_deg = math.degrees(ang)
            # Convexity check on CCW ring: reject genuinely concave/reflex corners (cross < -1e-6),
            # except degenerate <5-deg hairpin spikes whose cross sign can flip under int16 quantization!
            cross = (vx - px) * (ny - vy) - (vy - py) * (nx - vx)
            if cross < -1e-6 and ang_deg >= 5.0:
                new_pts.append((vx, vy))
                continue
            if ang_deg < min_angle_deg:
                sin_half = max(1e-4, math.sin(ang * 0.5))
                d_want = min_tip_width / (2.0 * sin_half)
                min_edge = min(len_in, len_out)
                d_pull = min(d_want, 0.80 * min_edge)
                if d_pull >= 0.08:
                    pa = (vx + (e_in_x / len_in) * d_pull, vy + (e_in_y / len_in) * d_pull)
                    pb = (vx + (e_out_x / len_out) * d_pull, vy + (e_out_y / len_out) * d_pull)
                    new_pts.append(pa)
                    new_pts.append(pb)
                    modified = True
                    continue
            new_pts.append((vx, vy))

        if not modified or len(new_pts) < 3:
            break
        holes = [list(r.coords) for r in cur.interiors]
        cand = _clean_polygon_2d(Polygon(new_pts, holes), min_area=1.0)
        if cand is not None and cand.area >= 0.60 * cur.area:
            cur = cand
        else:
            # Safe morphological bevel fallback if direct vertex bevel self-intersected
            fb = cur.buffer(-0.22, join_style="bevel").buffer(0.22, join_style="bevel").intersection(cur)
            fb_c = _clean_polygon_2d(fb, min_area=1.0) if isinstance(fb, (Polygon, MultiPolygon)) else None
            if fb_c is not None and fb_c.area >= 0.65 * cur.area:
                cur = fb_c
            break
    # Catch razor spikes disguised by a <0.35m blunt micro-edge at the tip
    if _count_acute_wall_needles(cur) > 0 or _count_acute_wall_needles(cur.simplify(0.25, preserve_topology=True)) > 0:
        cur_s = _clean_polygon_2d(cur.simplify(0.25, preserve_topology=True), min_area=1.0) or cur
        fb = cur_s.buffer(-0.22, join_style="bevel").buffer(0.22, join_style="bevel").intersection(cur_s)
        fb_c = _clean_polygon_2d(fb, min_area=1.0) if isinstance(fb, (Polygon, MultiPolygon)) else None
        if fb_c is not None and fb_c.area >= 0.55 * cur.area and _count_acute_wall_needles(fb_c) == 0:
            cur = fb_c
    return cur


def _sanitize_footprint_polygon(
    fp: Polygon,
    is_mauer: bool,
    plinth_tol: float,
    preserve_spurs: bool = False,
) -> list[Polygon]:
    """
    De-spike and non-pinch simplify a footprint polygon:
      - Mauer gross walls: never erode, enforce >= 0.76m thickness, cap simplify <= 0.12m.
      - Hero landmarks / fortresses (`preserve_spurs=True`): skip morphological opening so real
        projecting curtain spurs & bastion wings survive, running only width-safe simplify +
        acute-tip beveling (`_bevel_acute_needles`).
      - General buildings: adaptive bevel morphological opening prunes dead-end razor spurs &
        necks WITHOUT severing major connected wings (>= 15 m^2) and without chamfering clean
        90-deg buildings; followed by width-safe simplify + acute-tip beveling.
    """
    if is_mauer:
        work = fp
        if work.buffer(-0.32, join_style="bevel").is_empty:
            thickened = work.buffer(0.38, join_style="bevel").buffer(-0.02, join_style="bevel")
            work = _clean_polygon_2d(thickened, min_area=1.0) or work
        safe_tol = min(0.12, plinth_tol)
        ps = work.simplify(safe_tol, preserve_topology=True)
        pc = _clean_polygon_2d(ps if isinstance(ps, Polygon) else work, min_area=1.0) or work
        pc = _bevel_acute_needles(pc, min_angle_deg=20.0, min_tip_width=0.65)
        return [pc]

    # Topological bridge-preserving dead-end spur prune (r = 0.38 -> prunes freestanding spurs <= 0.76m wide
    # and 1.5..15 m^2 while preserving 100% of 90-deg building corners and every connective bridge >= 2 wings).
    # Bypassed when preserve_spurs=True so real fortress curtain spurs survive intact.
    work = fp
    if not preserve_spurs:
        opened_raw = fp.buffer(-0.38, join_style="bevel").buffer(0.38, join_style="bevel")
        if not opened_raw.is_empty:
            opened = opened_raw.intersection(fp.buffer(0.02, join_style="bevel"))
            o_geoms = list(opened.geoms) if hasattr(opened, "geoms") else [opened]
            majors = [_clean_polygon_2d(g, min_area=1.0) for g in o_geoms if isinstance(g, Polygon)]
            majors = [g for g in majors if g is not None and g.area >= 15.0]
            if majors:
                maj_u = unary_union(majors)
                diff = fp.difference(maj_u)
                d_geoms = list(diff.geoms) if hasattr(diff, "geoms") else [diff]
                pruned_spurs: list[Polygon] = []
                for dg in d_geoms:
                    if not isinstance(dg, Polygon) or dg.is_empty or dg.area < 1.5 or dg.area >= 24.0:
                        continue
                    dg_buf = dg.buffer(0.08, join_style="bevel")
                    touched = sum(1 for mw in majors if dg_buf.intersects(mw))
                    if touched <= 1 and (dg.length / max(0.5, dg.area)) > 2.1:
                        pruned_spurs.append(dg)
                if pruned_spurs:
                    cut_raw = fp.difference(unary_union(pruned_spurs).buffer(0.01, join_style="bevel"))
                    r_geoms = list(cut_raw.geoms) if hasattr(cut_raw, "geoms") else [cut_raw]
                    r_clean = [_clean_polygon_2d(g, min_area=1.2) for g in r_geoms if isinstance(g, Polygon)]
                    r_clean = [g for g in r_clean if g is not None]
                    if r_clean:
                        main_r = max(r_clean, key=lambda p: p.area)
                        if main_r.area >= 0.80 * fp.area:
                            work = main_r

    eff_width = 2.0 * work.area / max(1.0, work.length)
    safe_tol = plinth_tol if eff_width >= 2.2 else min(plinth_tol, max(0.14, 0.30 * eff_width))
    ps = work.simplify(safe_tol, preserve_topology=True)
    pc = _clean_polygon_2d(ps if isinstance(ps, Polygon) else work, min_area=1.2) or work
    pc = _bevel_acute_needles(pc, min_angle_deg=20.0, min_tip_width=0.65)
    # Preserve original exterior ring start vertex so wall-bay chain indices stay stable across spur pruning
    fp_start = fp.exterior.coords[0]
    pc_pts = list(pc.exterior.coords[:-1])
    if len(pc_pts) >= 3:
        best_k = min(range(len(pc_pts)), key=lambda k: (pc_pts[k][0] - fp_start[0]) ** 2 + (pc_pts[k][1] - fp_start[1]) ** 2)
        if best_k != 0:
            rot_pts = pc_pts[best_k:] + pc_pts[:best_k]
            rot_poly = Polygon(rot_pts, [list(r.coords) for r in pc.interiors])
            if rot_poly.is_valid and not rot_poly.is_empty:
                pc = rot_poly
    return [pc]


def _extract_segments_from_2d_polys(
    polys: list[Polygon],
    plinth_fp: Polygon,
    y_bot: float,
    y_top: float,
    micro_zone: int,
    arch_style: int,
    mat_class: int,
    wall_pal: int,
    is_multi_edge: bool = True,
    total_wall_h: float = -1.0,
    source_chain: list[tuple[float, float]] | None = None,
) -> list[ConstructiveSegmentRecord]:
    """
    Extract exact float64 planar wall segments directly from extruded 2D wall polygons
    (zero RCGA quantization drift, preserving exact miter inner deltas & seam adjacency hints).
    """
    if y_top - y_bot < 0.4 or not polys:
        return []

    plinth_cx, plinth_cz = float(plinth_fp.centroid.x), float(plinth_fp.centroid.y)
    source_line = LineString(source_chain) if source_chain and len(source_chain) >= 2 else None
    groups: list[dict] = []
    all_edges: list[tuple[tuple[float, float], tuple[float, float], int]] = []

    for kp in polys:
        kp = shapely.geometry.polygon.orient(kp, 1.0)
        rings = [list(kp.exterior.coords)] + [list(r.coords) for r in kp.interiors]
        for ring in rings:
            for i in range(len(ring) - 1):
                p0 = (float(ring[i][0]), float(ring[i][1]))
                p1 = (float(ring[i + 1][0]), float(ring[i + 1][1]))
                dx = p1[0] - p0[0]
                dz = p1[1] - p0[1]
                elen = math.hypot(dx, dz)
                if elen < 0.04:
                    continue
                tx, tz = dx / elen, dz / elen
                nx, nz = tz, -tx
                tux, tuz = nz, -nx  # == (-tx, -tz)
                plane_d = nx * p0[0] + nz * p0[1]

                g_idx = -1
                for gi, g in enumerate(groups):
                    if (
                        g["nx"] * nx + g["nz"] * nz > 0.990
                        and abs(p0[0] * g["nx"] + p0[1] * g["nz"] - g["plane_d"]) < 0.10
                        and abs(p1[0] * g["nx"] + p1[1] * g["nz"] - g["plane_d"]) < 0.10
                    ):
                        g_idx = gi
                        break
                if g_idx < 0:
                    g_idx = len(groups)
                    groups.append({
                        "nx": nx,
                        "nz": nz,
                        "tux": tux,
                        "tuz": tuz,
                        "plane_d": plane_d,
                        "u_min": float("inf"),
                        "u_max": float("-inf"),
                        "verts": [],
                        "edges": [],
                        "sum_x": 0.0,
                        "sum_z": 0.0,
                        "count": 0,
                    })
                g = groups[g_idx]
                g["edges"].append((p0, p1, elen))
                for pt in (p0, p1):
                    g["verts"].append(pt)
                    g["sum_x"] += pt[0]
                    g["sum_z"] += pt[1]
                    g["count"] += 1
                    u = pt[0] * g["tux"] + pt[1] * g["tuz"]
                    if u < g["u_min"]:
                        g["u_min"] = u
                    if u > g["u_max"]:
                        g["u_max"] = u
                all_edges.append((p0, p1, g_idx))

    used_as_inner = [False] * len(groups)
    group_to_seg = [-1] * len(groups)
    raw_segs: list[tuple[dict, float, float, float]] = []

    for gi, ga in enumerate(groups):
        if used_as_inner[gi] or group_to_seg[gi] >= 0:
            continue
        span_u = ga["u_max"] - ga["u_min"]
        if span_u < 1.0 or not ga["edges"]:
            continue
        edges_sorted = sorted(ga["edges"], key=lambda e: e[2], reverse=True)
        e0_a, e0_b, _ = edges_sorted[0]
        mid_x = 0.5 * (e0_a[0] + e0_b[0])
        mid_z = 0.5 * (e0_a[1] + e0_b[1])
        if source_line is not None:
            min_src_d = min(
                float(source_line.distance(shapely.geometry.Point(0.5 * (ea[0] + eb[0]), 0.5 * (ea[1] + eb[1]))))
                for ea, eb, _ in edges_sorted[:3]
            )
            if min_src_d > 0.35:
                continue
            # Reject the opposite/inner face of a thin wall ribbon whose outward normal opposes source_chain's ring outward normal.
            best_dot = -2.0
            ccw_sign = 1.0 if (plinth_fp.exterior is not None and plinth_fp.exterior.is_ccw) else -1.0
            for ci in range(len(source_chain) - 1):
                ca, cb = source_chain[ci], source_chain[ci + 1]
                cdx, cdz = float(cb[0] - ca[0]), float(cb[1] - ca[1])
                clen = math.hypot(cdx, cdz)
                if clen < 1e-4:
                    continue
                if LineString([ca, cb]).distance(shapely.geometry.Point(mid_x, mid_z)) <= 0.45:
                    cnx, cnz = (cdz / clen) * ccw_sign, (-cdx / clen) * ccw_sign
                    d_n = ga["nx"] * cnx + ga["nz"] * cnz
                    if d_n > best_dot:
                        best_dot = d_n
            if best_dot > -1.5 and best_dot < 0.25:
                continue
        sample_pts: list[tuple[float, float]] = []
        for ea, eb, elen_e in edges_sorted[:3]:
            sample_pts.append((0.5 * (ea[0] + eb[0]), 0.5 * (ea[1] + eb[1])))
            if elen_e >= 0.8 and len(sample_pts) == 1:
                sample_pts.append((0.25 * ea[0] + 0.75 * eb[0], 0.25 * ea[1] + 0.75 * eb[1]))
                sample_pts.append((0.75 * ea[0] + 0.25 * eb[0], 0.75 * ea[1] + 0.25 * eb[1]))
        a_is_outer: bool | None = None
        for d in (0.02, 0.06, 0.12, 0.25, 0.45):
            outer_votes = 0
            inner_votes = 0
            both_inside = 0
            for sx, sz in sample_pts:
                out_free = not plinth_fp.contains(shapely.geometry.Point(sx + ga["nx"] * d, sz + ga["nz"] * d))
                in_free = not plinth_fp.contains(shapely.geometry.Point(sx - ga["nx"] * d, sz - ga["nz"] * d))
                if out_free and not in_free:
                    outer_votes += 1
                elif in_free and not out_free:
                    inner_votes += 1
                elif (not out_free) and (not in_free):
                    both_inside += 1
            if outer_votes > inner_votes and outer_votes > 0:
                a_is_outer = True
                break
            if inner_votes > outer_votes and inner_votes > 0:
                a_is_outer = False
                break
            if both_inside == len(sample_pts) and d >= 0.12:
                # Moving along +n and -n both remain strictly inside the current tier polygon -> inner ribbon face.
                a_is_outer = False
                break
        if a_is_outer is None:
            a_is_outer = (mid_x - plinth_cx) * ga["nx"] + (mid_z - plinth_cz) * ga["nz"] >= 0.0
        if not a_is_outer:
            continue

        best_inner = -1
        best_thick = float("inf")
        best_in_umin = ga["u_min"]
        best_in_umax = ga["u_max"]
        for gj, gb in enumerate(groups):
            if gj == gi or used_as_inner[gj] or group_to_seg[gj] >= 0:
                continue
            if ga["nx"] * gb["nx"] + ga["nz"] * gb["nz"] > -0.975:
                continue
            gb_mid_x = gb["sum_x"] / gb["count"]
            gb_mid_z = gb["sum_z"] / gb["count"]
            thick = ga["plane_d"] - (gb_mid_x * ga["nx"] + gb_mid_z * ga["nz"])
            if thick < 0.22 or thick > 3.50:
                continue
            bu_vals = [pt[0] * ga["tux"] + pt[1] * ga["tuz"] for pt in gb["verts"]]
            bu_min = min(bu_vals)
            bu_max = max(bu_vals)
            u_overlap = min(ga["u_max"], bu_max) - max(ga["u_min"], bu_min)
            if u_overlap < 0.5:
                continue
            if thick < best_thick:
                best_thick = thick
                best_inner = gj
                best_in_umin = bu_min
                best_in_umax = bu_max

        if best_inner < 0 or span_u < max(1.0, best_thick * 1.15) or len(raw_segs) >= 120:
            continue
        miter_pad = best_thick * 1.25
        clamped_in_umin = max(ga["u_min"] - miter_pad, min(ga["u_max"], best_in_umin))
        clamped_in_umax = min(ga["u_max"] + miter_pad, max(ga["u_min"], best_in_umax))
        if clamped_in_umax < clamped_in_umin:
            clamped_in_umin = ga["u_min"]
            clamped_in_umax = ga["u_max"]
        seg_idx = len(raw_segs)
        group_to_seg[gi] = seg_idx
        group_to_seg[best_inner] = seg_idx
        used_as_inner[best_inner] = True
        raw_segs.append((ga, best_thick, clamped_in_umin, clamped_in_umax))

    out_records: list[ConstructiveSegmentRecord] = []
    h = float(y_top - y_bot)
    s_flags = CONSTRUCTIVE_FLAG_IS_EXTERIOR | (CONSTRUCTIVE_FLAG_IS_MULTI_EDGE if is_multi_edge else 0)
    for si, (ga, thick, in_umin, in_umax) in enumerate(raw_segs):
        out_ax = ga["tux"] * ga["u_min"] + ga["nx"] * ga["plane_d"]
        out_az = ga["tuz"] * ga["u_min"] + ga["nz"] * ga["plane_d"]
        out_bx = ga["tux"] * ga["u_max"] + ga["nx"] * ga["plane_d"]
        out_bz = ga["tuz"] * ga["u_max"] + ga["nz"] * ga["plane_d"]
        min_in_x = ga["tux"] * in_umin + ga["nx"] * (ga["plane_d"] - thick)
        min_in_z = ga["tuz"] * in_umin + ga["nz"] * (ga["plane_d"] - thick)
        max_in_x = ga["tux"] * in_umax + ga["nx"] * (ga["plane_d"] - thick)
        max_in_z = ga["tuz"] * in_umax + ga["nz"] * (ga["plane_d"] - thick)

        # Detect whether an unmapped short stub edge inside the same polygon meets UMin/UMax seam
        unmapped_min = False
        unmapped_max = False
        for p0, p1, g_owner in all_edges:
            if group_to_seg[g_owner] != -1:
                continue
            for pt in (p0, p1):
                if (
                    math.hypot(pt[0] - out_ax, pt[1] - out_az) <= 0.16
                    or math.hypot(pt[0] - min_in_x, pt[1] - min_in_z) <= 0.16
                ):
                    unmapped_min = True
                if (
                    math.hypot(pt[0] - out_bx, pt[1] - out_bz) <= 0.16
                    or math.hypot(pt[0] - max_in_x, pt[1] - max_in_z) <= 0.16
                ):
                    unmapped_max = True

        span_u = float(ga["u_max"] - ga["u_min"])
        proc_cols = compute_procedural_window_cols(
            span_u, h, micro_zone, arch_style, mat_class, wall_pal, has_geom_windows=False,
            total_wall_h=total_wall_h,
        )
        out_records.append(ConstructiveSegmentRecord(
            zone_index=-1,
            seg_index=si,
            out_ax=float(out_ax),
            out_az=float(out_az),
            out_bx=float(out_bx),
            out_bz=float(out_bz),
            u_min_inner_delta=float(in_umin - ga["u_min"]),
            u_max_inner_delta=float(in_umax - ga["u_max"]),
            wall_thick_m=float(thick),
            y_bot=float(y_bot),
            y_top=float(y_top),
            proc_win_cols=proc_cols,
            structural_flags=s_flags,
            unmapped_min_hint=unmapped_min,
            unmapped_max_hint=unmapped_max,
        ))
    return out_records


def _assign_building_corner_vertex_ids(segments: list[ConstructiveSegmentRecord]) -> None:
    """
    Assign building-unique integer corner vertex IDs (0..65533) by clustering segment outer
    endpoints within 0.18m in XZ across single-edge, multi-edge, and vertically stacked tiers.
    Endpoints with no paired segment neighbor use CORNER_VERTEX_UNMAPPED_INTACT (0xFFFE) if an
    unmapped wall stub meets the seam, else CORNER_VERTEX_OPEN (0xFFFF).
    """
    if not segments:
        return
    clusters: list[list[float]] = []  # [sum_x, sum_z, count]
    seg_min_cluster: list[int] = []
    seg_max_cluster: list[int] = []
    cluster_members: list[list[int]] = []

    def add_pt(x: float, z: float, seg_i: int) -> int:
        best_c = -1
        best_d = 0.18
        for ci, c in enumerate(clusters):
            cx = c[0] / c[2]
            cz = c[1] / c[2]
            d = math.hypot(x - cx, z - cz)
            if d <= best_d:
                best_d = d
                best_c = ci
        if best_c < 0:
            best_c = len(clusters)
            clusters.append([x, z, 1.0])
            cluster_members.append([seg_i])
        else:
            clusters[best_c][0] += x
            clusters[best_c][1] += z
            clusters[best_c][2] += 1.0
            if seg_i not in cluster_members[best_c]:
                cluster_members[best_c].append(seg_i)
        return best_c

    for i, seg in enumerate(segments):
        seg_min_cluster.append(add_pt(seg.out_ax, seg.out_az, i))
        seg_max_cluster.append(add_pt(seg.out_bx, seg.out_bz, i))

    # A cluster becomes an active shared corner ID if >= 2 segments share it with overlapping Y
    for i, seg in enumerate(segments):
        cmin = seg_min_cluster[i]
        has_peer_min = any(
            j != i and min(seg.y_top, segments[j].y_top) - max(seg.y_bot, segments[j].y_bot) > 0.25
            for j in cluster_members[cmin]
        )
        if has_peer_min and cmin < CORNER_VERTEX_UNMAPPED_INTACT:
            seg.corner_min_id = cmin
        elif seg.unmapped_min_hint:
            seg.corner_min_id = CORNER_VERTEX_UNMAPPED_INTACT
        else:
            seg.corner_min_id = CORNER_VERTEX_OPEN

        cmax = seg_max_cluster[i]
        has_peer_max = any(
            j != i and min(seg.y_top, segments[j].y_top) - max(seg.y_bot, segments[j].y_bot) > 0.25
            for j in cluster_members[cmax]
        )
        if has_peer_max and cmax < CORNER_VERTEX_UNMAPPED_INTACT:
            seg.corner_max_id = cmax
        elif seg.unmapped_max_hint:
            seg.corner_max_id = CORNER_VERTEX_UNMAPPED_INTACT
        else:
            seg.corner_max_id = CORNER_VERTEX_OPEN


def _compute_slab_quad_bay_masks(
    slab_zone: CgaZoneMesh,
    tier_bay_indices: list[int],
    zones: list[CgaZoneMesh],
    pad: float = 0.55,
) -> tuple[int, int, int, int]:
    """
    Compute per-quadrant (NW, NE, SE, SW) supporting WallBay zone bitmasks for a FloorSlab
    relative to its XZ midpoint, ensuring every non-empty quadrant has a valid perimeter mask.
    """
    if not tier_bay_indices:
        return (0, 0, 0, 0)
    bmin = slab_zone.bounds_min
    bmax = slab_zone.bounds_max
    cx = 0.5 * (float(bmin[0]) + float(bmax[0]))
    cz = 0.5 * (float(bmin[2]) + float(bmax[2]))
    quad_boxes = [
        (float(bmin[0]) - pad, float(bmin[2]) - pad, cx + pad, cz + pad),  # 0: NW
        (cx - pad, float(bmin[2]) - pad, float(bmax[0]) + pad, cz + pad),  # 1: NE
        (cx - pad, cz - pad, float(bmax[0]) + pad, float(bmax[2]) + pad),  # 2: SE
        (float(bmin[0]) - pad, cz - pad, cx + pad, float(bmax[2]) + pad),  # 3: SW
    ]
    quad_centers = [
        (0.5 * (float(bmin[0]) + cx), 0.5 * (float(bmin[2]) + cz)),
        (0.5 * (cx + float(bmax[0])), 0.5 * (float(bmin[2]) + cz)),
        (0.5 * (cx + float(bmax[0])), 0.5 * (cz + float(bmax[2]))),
        (0.5 * (float(bmin[0]) + cx), 0.5 * (cz + float(bmax[2]))),
    ]
    masks = [0, 0, 0, 0]
    for q in range(4):
        qx0, qz0, qx1, qz1 = quad_boxes[q]
        for bz in tier_bay_indices:
            zb = zones[bz]
            if (
                float(zb.bounds_max[0]) >= qx0
                and float(zb.bounds_min[0]) <= qx1
                and float(zb.bounds_max[2]) >= qz0
                and float(zb.bounds_min[2]) <= qz1
            ):
                masks[q] |= (1 << bz)
        if masks[q] == 0:
            qcx, qcz = quad_centers[q]
            best_bz = min(
                tier_bay_indices,
                key=lambda bz: (
                    (0.5 * (float(zones[bz].bounds_min[0]) + float(zones[bz].bounds_max[0])) - qcx) ** 2
                    + (0.5 * (float(zones[bz].bounds_min[2]) + float(zones[bz].bounds_max[2])) - qcz) ** 2
                ),
            )
            masks[q] |= (1 << best_bz)
    return (masks[0], masks[1], masks[2], masks[3])


def _parts_pass_watertight_grids(tris: np.ndarray) -> bool:
    """Verify triangle soup stays closed, 2-manifold, and non-degenerate down to 1cm quantization."""
    if len(tris) == 0:
        return True
    pts = tris.reshape(-1, 3)
    for scale_m in (250.0, 100.0):
        q = np.round(pts * scale_m).astype(np.int64)
        _, _ui, _un = np.unique(
            np.ascontiguousarray(q).view(np.dtype((np.void, 24))).ravel(),
            return_index=True, return_inverse=True,
        )
        o, nm, d = check_mesh_watertight(q[_ui], _un)
        if o or nm or d:
            return False
    return True


def _build_multi_edge_wall_bay_geometry(
    chain_pts: list[tuple[float, float]],
    plinth_fp: Polygon,
    y_bot: float,
    y_top: float,
    wall_thick: float,
    pal: dict[str, int],
    out_kept_polys: list[Polygon] | None = None,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """
    Extrude a contiguous multi-edge perimeter chain into a closed, watertight 2-manifold WallBay
    volume spanning [y_bot, y_top] and lying inward from the outer perimeter inside plinth_fp.
    """
    ls = LineString(chain_pts)
    band = ls.buffer(wall_thick, cap_style="flat", join_style="bevel")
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
        cleaned = _clean_polygon_2d(rp.simplify(0.28, preserve_topology=True), min_area=0.02) or _clean_polygon_2d(rp, min_area=0.02)
        if cleaned is None:
            continue
        if cleaned.area < 0.15 or cleaned.buffer(-0.17, join_style="bevel").is_empty:
            continue
        if not kept or all(cleaned.distance(k) > 0.05 for k in kept):
            kept.append(cleaned)
    if not kept:
        fb = ls.buffer(wall_thick, cap_style="flat", join_style="bevel").intersection(plinth_fp)
        fb_c = _clean_polygon_2d(fb, min_area=0.25) if isinstance(fb, (Polygon, MultiPolygon)) else None
        kept = [fb_c or _clean_polygon_2d(band, min_area=0.01) or box(*ls.buffer(wall_thick * 0.5).bounds)]

    u_xz = np.array([1.0, 0.0, 0.0], dtype=np.float64)
    v_xz = np.array([0.0, 0.0, -1.0], dtype=np.float64)
    n_up = np.array([0.0, 1.0, 0.0], dtype=np.float64)
    origin = np.array([0.0, y_bot, 0.0], dtype=np.float64)
    h = y_top - y_bot

    parts = []
    final_kept: list[Polygon] = []
    for kp in kept:
        kp_cur = kp
        wp = None
        candidates = [
            kp_cur,
            kp_cur.buffer(-0.03, join_style="bevel").buffer(0.03, join_style="bevel"),
            kp_cur.buffer(-0.06, join_style="bevel").buffer(0.06, join_style="bevel"),
            kp_cur.simplify(0.20, preserve_topology=True).buffer(-0.04, join_style="bevel").buffer(0.04, join_style="bevel"),
            kp_cur.buffer(-0.08, join_style="bevel"),
        ]
        for cand_raw in candidates:
            cand = _clean_polygon_2d(cand_raw, min_area=0.05)
            if cand is None:
                continue
            ext = [(x, -z) for x, z in cand.exterior.coords]
            holes = [[(x, -z) for x, z in hole.coords] for hole in cand.interiors]
            wp_try = extrude_2d_poly_prism(
                origin, u_xz, v_xz, n_up, Polygon(ext, holes),
                0.0, h,
                mat_top=pal["wall"], mat_bot=pal["wall"], mat_side=pal["wall"],
                ao_top=225, ao_bot=185, ao_side=215,
            )
            if _parts_pass_watertight_grids(wp_try[0]):
                kp_cur = cand
                wp = wp_try
                break
        if wp is None:
            continue
        final_kept.append(kp_cur)
        parts.append(wp)
    if out_kept_polys is not None:
        out_kept_polys.extend(final_kept)
    if not parts:
        return _empty_mesh_parts()
    return _separate_and_concat_solid_parts(parts) if len(parts) > 1 else parts[0]


def _empty_mesh_parts() -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Return an empty 0-triangle mesh parts tuple (tris, mats, ao, uvs)."""
    return (
        np.zeros((0, 3, 3), dtype=np.float64),
        np.zeros((0,), dtype=np.uint8),
        np.zeros((0, 3), dtype=np.uint8),
        np.zeros((0, 3, 2), dtype=np.float32),
    )


EXCLUDED_NAMED_LANDMARK_TOKENS: tuple[str, ...] = (
    "valère",
    "tourbillon",
    "cathédrale",
    "cathedrale",
    "église",
    "eglise",
    "stade",
    "patinoire",
    "floodlight",
    "catenary",
    "gare",
    "perron",
    "mur en pierres",
    "mauer",
    "tour",
    "guérite",
)


def is_named_bespoke_non_residential_landmark(name: str) -> bool:
    """Mirror SionTileMeshStaging.IsNamedBespokeNonResidentialLandmark."""
    if not name or not name.strip():
        return False
    nl = name.lower()
    if nl.startswith("hero:"):
        return True
    if "pont" in nl and "grand-pont" not in nl:
        return True
    return any(tok in nl for tok in EXCLUDED_NAMED_LANDMARK_TOKENS)


def is_building_kit_eligible(
    micro_zone: int,
    arch_style: int = ARCH_RESIDENTIAL,
    name: str = "",
    bldg_width_x: float = 0.0,
) -> bool:
    """Mirror SionTileMeshStaging.IsBuildingKitEligible."""
    if micro_zone == MICRO_FORTRESS or arch_style == ARCH_FORTRESS:
        return False
    nl = name.lower() if name else ""
    if nl.startswith("mur en pierres"):
        return False
    if micro_zone == MICRO_FORTRESS and bldg_width_x > 40.0:
        return False
    if name and name.strip():
        if micro_zone not in (MICRO_OLD_TOWN, MICRO_CIVIC, MICRO_MODERN_COMMERCIAL):
            return False
        if is_named_bespoke_non_residential_landmark(name):
            return False
    return True


def is_kit_covered_wall_bay(
    micro_zone: int,
    uuid: str,
    span_u: float,
    span_h: float,
    is_exterior: bool = True,
    is_hero: bool = False,
    mat_class: int = MAT_CLASS_MASONRY,
    name: str = "",
    arch_style: int = ARCH_RESIDENTIAL,
) -> bool:
    """
    True when an exterior ZONE_WALL_BAY segment is covered at runtime by a 3D Brokkr kit
    (matching SionTileMeshStaging.IsBuildingKitEligible + BuildKitTile thresholds),
    so flat RCGA render triangles are omitted while keeping 100% of col_tris and metadata.
    """
    if not is_exterior or is_hero:
        return False
    if not is_building_kit_eligible(micro_zone, arch_style=arch_style, name=name):
        return False
    if mat_class == MAT_CLASS_FORTRESS_STONE:
        return False
    if uuid.upper() in HERO_LANDMARK_UUIDS:
        return False
    return span_u >= KIT_MIN_SPAN_U_M and span_h >= KIT_MIN_SPAN_H_M


def _pt_to_seg_dist_2d(px: float, pz: float, ax: float, az: float, bx: float, bz: float) -> float:
    dx, dz = bx - ax, bz - az
    d2 = dx * dx + dz * dz
    if d2 <= 1e-12:
        return math.hypot(px - ax, pz - az)
    t = max(0.0, min(1.0, ((px - ax) * dx + (pz - az) * dz) / d2))
    return math.hypot(px - (ax + t * dx), pz - (az + t * dz))


def _edge_represented_in_segs(
    sa: np.ndarray,
    sb: np.ndarray,
    segs: list[ConstructiveSegmentRecord],
) -> bool:
    """True when chain edge sa->sb was captured (or merged) into any extracted segment."""
    dx = float(sb[0] - sa[0])
    dz = float(sb[1] - sa[1])
    elen = math.hypot(dx, dz)
    if elen < 1e-6:
        return True
    tx, tz = dx / elen, dz / elen
    mx, mz = 0.5 * float(sa[0] + sb[0]), 0.5 * float(sa[1] + sb[1])
    for sm in segs:
        sdx = float(sm.out_bx - sm.out_ax)
        sdz = float(sm.out_bz - sm.out_az)
        slen = math.hypot(sdx, sdz)
        if slen < 1e-6:
            continue
        dot = abs((tx * sdx + tz * sdz) / slen)
        if dot > 0.85 and _pt_to_seg_dist_2d(mx, mz, sm.out_ax, sm.out_az, sm.out_bx, sm.out_bz) <= 0.35:
            return True
        if (
            _pt_to_seg_dist_2d(float(sa[0]), float(sa[1]), sm.out_ax, sm.out_az, sm.out_bx, sm.out_bz) <= 0.30
            and _pt_to_seg_dist_2d(float(sb[0]), float(sb[1]), sm.out_ax, sm.out_az, sm.out_bx, sm.out_bz) <= 0.30
        ):
            return True
    return False


def _build_narrow_sliver_render_parts(
    slivers: list[tuple[float, float, float, float, float, float, float]],
    pal: dict[str, int],
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Build watertight 2-manifold render prisms for non-kit narrow/short WallBay sliver edges."""
    by_y: dict[tuple[float, float], list[Polygon]] = {}
    for ax, az, bx, bz, yb, yt, wt in slivers:
        dx = float(bx - ax)
        dz = float(bz - az)
        span_u = math.hypot(dx, dz)
        span_h = float(yt - yb)
        w = max(0.08, float(wt))
        if span_u < 0.05 or span_h < 0.05:
            continue
        tux, tuz = dx / span_u, dz / span_u
        # Inward offset along -n_axis = (+tuz, -tux)
        ix, iz = tuz * w, -tux * w
        poly = _clean_polygon_2d(
            Polygon([(ax, az), (bx, bz), (bx + ix, bz + iz), (ax + ix, az + iz)]),
            min_area=0.005,
        )
        if poly is not None:
            by_y.setdefault((float(yb), float(yt)), []).append(poly)

    if not by_y:
        return _empty_mesh_parts()

    u_xz = np.array([1.0, 0.0, 0.0], dtype=np.float64)
    v_xz = np.array([0.0, 0.0, -1.0], dtype=np.float64)
    n_up = np.array([0.0, 1.0, 0.0], dtype=np.float64)
    parts: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = []
    for (yb, yt), polys in by_y.items():
        merged = unary_union(polys) if len(polys) > 1 else polys[0]
        if isinstance(merged, MultiPolygon):
            merged = merged.buffer(0.03, join_style="bevel").buffer(-0.03, join_style="bevel")
        raw_list = [merged] if isinstance(merged, Polygon) else [
            g for g in getattr(merged, "geoms", []) if isinstance(g, Polygon)
        ]
        kept: list[Polygon] = []
        for rp in sorted(raw_list, key=lambda p: p.area, reverse=True):
            cp = _clean_polygon_2d(rp, min_area=0.045)
            if cp is None:
                continue
            if all(cp.distance(k) > 0.04 for k in kept):
                kept.append(cp)
        origin = np.array([0.0, yb, 0.0], dtype=np.float64)
        span_h = yt - yb
        for kp in kept:
            ext = [(x, -z) for x, z in kp.exterior.coords]
            holes = [[(x, -z) for x, z in hole.coords] for hole in kp.interiors]
            uv_poly = Polygon(ext, holes)
            parts.append(extrude_2d_poly_prism(
                origin, u_xz, v_xz, n_up, uv_poly,
                0.0, span_h,
                mat_top=pal["wall"], mat_bot=pal["wall"], mat_side=pal["wall"],
                ao_top=225, ao_bot=185, ao_side=215,
            ))

    if not parts:
        return _empty_mesh_parts()
    return _concat_parts(parts) if len(parts) > 1 else parts[0]


def _build_multi_edge_render_parts(
    chain_pts: list[tuple[float, float]],
    segs: list[ConstructiveSegmentRecord],
    c_parts: tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray],
    y_bot: float,
    y_top: float,
    wall_thick: float,
    pal: dict[str, int],
    micro_zone: int,
    uuid: str,
    is_hero: bool,
    name: str = "",
    arch_style: int = ARCH_RESIDENTIAL,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """
    For a multi-edge WallBay, omit flat render triangles on kit-covered (>= 1.65m x >= 1.85m)
    segments while preserving watertight render geometry for every non-kit sliver edge
    (including < 1.0m edges skipped by _extract_segments_from_2d_polys).
    """
    if not segs:
        return c_parts
    mat_cls = pal.get("wall_class", MAT_CLASS_MASONRY)

    def _seg_is_kit_covered(sm: ConstructiveSegmentRecord) -> bool:
        out_u = math.hypot(sm.out_bx - sm.out_ax, sm.out_bz - sm.out_az)
        u_inner_geom = out_u + sm.u_max_inner_delta - sm.u_min_inner_delta
        u_inner_soul = out_u - sm.u_min_inner_delta - sm.u_max_inner_delta
        eff_u = min(out_u, u_inner_geom, u_inner_soul)
        return is_kit_covered_wall_bay(
            micro_zone, uuid,
            eff_u,
            sm.y_top - sm.y_bot,
            is_exterior=bool(sm.structural_flags & CONSTRUCTIVE_FLAG_IS_EXTERIOR),
            is_hero=is_hero,
            mat_class=mat_cls,
            name=name,
            arch_style=arch_style,
        )

    kit_segs = [sm for sm in segs if _seg_is_kit_covered(sm)]
    if not kit_segs:
        return c_parts

    kit_set = set(map(id, kit_segs))
    slivers: list[tuple[float, float, float, float, float, float, float]] = [
        (sm.out_ax, sm.out_az, sm.out_bx, sm.out_bz, sm.y_bot, sm.y_top, sm.wall_thick_m)
        for sm in segs
        if id(sm) not in kit_set
    ]
    h = float(y_top - y_bot)
    for idx in range(len(chain_pts) - 1):
        sa = np.array(chain_pts[idx], dtype=np.float64)
        sb = np.array(chain_pts[idx + 1], dtype=np.float64)
        elen = float(np.linalg.norm(sb - sa))
        if elen < 0.05 or h < 0.05:
            continue
        if _edge_represented_in_segs(sa, sb, kit_segs) or _edge_represented_in_segs(sa, sb, segs):
            continue
        slivers.append((float(sb[0]), float(sb[1]), float(sa[0]), float(sa[1]), float(y_bot), float(y_top), float(wall_thick)))

    return _build_narrow_sliver_render_parts(slivers, pal) if slivers else _empty_mesh_parts()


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
    out_win_meta: list[tuple[int, int, int, float, float, float, float]] | None = None,
    omit_render: bool = False,
) -> tuple[
    tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray],
    tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray],
    bool,
]:
    """
    Construct one watertight WallBayZone (render_parts, col_parts, has_windows).
    When omit_render=True (kit-covered exterior bay), returns empty render_parts while
    preserving 100% of watertight col_parts.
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

    if omit_render:
        return _empty_mesh_parts(), col_parts, False

    if not allow_details or bay_len < 2.2 or h < 2.25:
        return col_parts, col_parts, False

    # Compute window openings within [0..bay_len] x [0..h] for non-kit hero/fortress bays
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
    shutter_mask = 0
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
                shutter_mask |= (1 << wi_idx)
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

    if out_win_meta is not None and win_boxes:
        lintel_h = float(min(0.28, max(0.16, h - wv1)))
        out_win_meta.append((
            len(win_boxes),
            shutter_mask,
            0,
            float(win_w),
            float(wv1 - wv0),
            float(wv0),
            lintel_h,
        ))

    return _concat_parts(parts), col_parts, True


def _build_pyramidal_spire_parts(
    fp: Polygon,
    base_y: float,
    apex_y: float,
    roof_mat: int,
    trim_mat: int,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """
    Build a closed, outward-wound 2-manifold pyramidal/octagonal spire seated flush at base_y - 0.15
    and rising to apex_y over tower footprint fp.
    """
    y0 = float(base_y) - 0.15
    y1 = max(y0 + 1.2, float(apex_y))
    cx, cz = float(fp.centroid.x), float(fp.centroid.y)
    mrr = fp.minimum_rotated_rectangle
    mcoords = list(mrr.exterior.coords[:-1])
    if len(mcoords) == 4:
        d0 = math.hypot(mcoords[1][0] - mcoords[0][0], mcoords[1][1] - mcoords[0][1])
        d1 = math.hypot(mcoords[2][0] - mcoords[1][0], mcoords[2][1] - mcoords[1][1])
        aspect = max(d0, d1) / max(1e-3, min(d0, d1))
    else:
        aspect = 1.0

    if aspect <= 1.35:
        max_fp_r = max((math.hypot(px - cx, pz - cz) for px, pz in fp.exterior.coords), default=1.0)
        rad = max(1.0, max(0.50 * min(fp.bounds[2] - fp.bounds[0], fp.bounds[3] - fp.bounds[1]) + 0.18, max_fp_r + 0.14))
        n_sides = 8
        angs = [2.0 * math.pi * k / n_sides for k in range(n_sides)]
        ring_xz = [(cx + rad * math.cos(a), cz - rad * math.sin(a)) for a in angs]
    else:
        ring_xz = []
        for x, z in mcoords:
            dx, dz = x - cx, z - cz
            ring_xz.append((cx + dx * 1.04, cz + dz * 1.04))
        ring_xz.sort(key=lambda p: math.atan2(-(p[1] - cz), p[0] - cx))

    n = len(ring_xz)
    base_pts = np.array([[x, y0, z] for x, z in ring_xz], dtype=np.float64)
    apex = np.array([cx, y1, cz], dtype=np.float64)
    n_tris = n + (n - 2)
    tris = np.empty((n_tris, 3, 3), dtype=np.float64)
    mats = np.empty((n_tris,), dtype=np.uint8)
    ao = np.empty((n_tris, 3), dtype=np.uint8)
    uvs = np.empty((n_tris, 3, 2), dtype=np.float32)

    slope_h = max(1.0, y1 - y0)
    for k in range(n):
        nxt = (k + 1) % n
        tris[k, 0] = base_pts[k]
        tris[k, 1] = base_pts[nxt]
        tris[k, 2] = apex
        mats[k] = roof_mat
        ao[k] = [215, 215, 250]
        elen = float(np.linalg.norm(base_pts[nxt] - base_pts[k]))
        uvs[k] = [[0.0, 0.0], [elen, 0.0], [elen * 0.5, slope_h]]

    for k in range(n - 2):
        idx = n + k
        tris[idx, 0] = base_pts[0]
        tris[idx, 1] = base_pts[k + 2]
        tris[idx, 2] = base_pts[k + 1]
        mats[idx] = trim_mat
        ao[idx] = [165, 165, 165]
        uvs[idx] = [[0.0, 0.0], [1.0, 0.0], [1.0, 1.0]]

    return tris, mats, ao, uvs


def _separate_and_concat_solid_parts(
    parts_list: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]],
    pos_origin: np.ndarray | None = None,
    pos_scale: np.ndarray | None = None,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """
    Concatenate multiple closed 2-manifold solid prisms into a single zone mesh while
    guaranteeing zero shared quantized vertices (preventing non-manifold edges on packing).
    Uses a conservative 2.5 cm collision grid so vertices stay disjoint even under whole-building
    int16 RCGA quantization on large (>150 m) footprints.
    """
    if len(parts_list) == 1:
        return parts_list[0]
    if not parts_list:
        return _empty_mesh_parts()

    out_tris: list[np.ndarray] = []
    out_mats: list[np.ndarray] = []
    out_ao: list[np.ndarray] = []
    out_uvs: list[np.ndarray] = []

    grid_m = 0.025
    seen_grid: set[tuple[int, int, int]] = set()
    for t_arr, m_arr, ao_arr, uv_arr in parts_list:
        if len(t_arr) == 0:
            continue
        cur_t = t_arr
        for attempt in range(32):
            q = np.round(cur_t.reshape(-1, 3) / grid_m).astype(np.int64)
            uniq_q = {(int(r[0]), int(r[1]), int(r[2])) for r in q}
            # Always enforce 1-cell margin with vertical-only nudge first so separated parts
            # never expand horizontally beyond their footprint/plinth XZ boundary.
            hit = any(
                (qx + dx, qy + dy, qz + dz) in seen_grid
                for qx, qy, qz in uniq_q
                for dx in (-1, 0, 1)
                for dy in (-1, 0, 1)
                for dz in (-1, 0, 1)
            )
            if not hit:
                seen_grid.update(uniq_q)
                break
            k = attempt + 1
            if attempt < 16:
                nudge = np.array([0.0, -0.055 * k, 0.0], dtype=np.float64)
            else:
                k2 = k - 16
                nudge = np.array([
                    0.008 * (((k2 * 3) % 5) - 2),
                    -0.055 * k2,
                    0.008 * (((k2 * 5) % 5) - 2),
                ], dtype=np.float64)
            cur_t = t_arr + nudge[None, None, :]
        else:
            cur_t = t_arr + np.array([0.0, -0.067, 0.0], dtype=np.float64)[None, None, :]
        out_tris.append(cur_t)
        out_mats.append(m_arr)
        out_ao.append(ao_arr)
        out_uvs.append(uv_arr)
    return _concat_parts(list(zip(out_tris, out_mats, out_ao, out_uvs)))


def _make_plane_basis(n_axis: np.ndarray) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Return right-handed orthonormal (u_axis, v_axis, n_axis) with n_y > 0."""
    n = np.asarray(n_axis, dtype=np.float64)
    ln = float(np.linalg.norm(n))
    if ln < 1e-8:
        return (
            np.array([1.0, 0.0, 0.0], dtype=np.float64),
            np.array([0.0, 0.0, -1.0], dtype=np.float64),
            np.array([0.0, 1.0, 0.0], dtype=np.float64),
        )
    n = n / ln
    if n[1] < 0.0:
        n = -n
    up = np.array([0.0, 1.0, 0.0], dtype=np.float64)
    if abs(n[1]) < 0.9:
        u_axis = np.cross(up, n)
    else:
        u_axis = np.cross(np.array([0.0, 0.0, -1.0], dtype=np.float64), n)
    u_axis /= np.linalg.norm(u_axis)
    v_axis = np.cross(n, u_axis)
    return u_axis, v_axis, n


def _refit_plane_irls_lidar(
    pts_in: np.ndarray,
    seed_origin: np.ndarray,
    seed_n: np.ndarray,
    max_tilt_deg: float = 15.0,
) -> tuple[np.ndarray, np.ndarray, np.ndarray] | None:
    """
    Robust 2-pass trimmed IRLS plane fit to raw Class 6 LiDAR points inside a seed facet.
    Returns (fitted_origin, fitted_n, inlier_mask_within_pts_in) or None if insufficient support.
    """
    if len(pts_in) < 8:
        return None
    d0 = (pts_in - seed_origin[None, :]) @ seed_n
    m0 = np.abs(d0) <= 0.90
    n0 = int(np.count_nonzero(m0))
    if n0 >= 8 and n0 >= int(0.28 * len(pts_in)):
        med_d = float(np.median(d0[m0]))
        in_mask = np.abs(d0 - med_d) <= 0.45
    else:
        return None
    if int(np.count_nonzero(in_mask)) < 8:
        return None

    cur_n = seed_n.copy()
    cur_o = seed_origin + med_d * seed_n
    min_cos = math.cos(math.radians(max_tilt_deg))
    for thr in (0.35, 0.22):
        sub = pts_in[in_mask]
        if len(sub) < 8:
            break
        mu = sub.mean(axis=0)
        centered = sub - mu[None, :]
        # 3x3 covariance SVD -> smallest singular vector is plane normal
        cov = centered.T @ centered
        _, evecs = np.linalg.eigh(cov)
        cand_n = evecs[:, 0]
        if cand_n[1] < 0.0:
            cand_n = -cand_n
        if cand_n[1] < 0.25 or float(np.dot(cand_n, seed_n)) < min_cos:
            # Keep seed slope if sparse/collinear patch tried to tilt wildly; still shift elevation!
            cand_n = cur_n
            med_shift = float(np.median((sub - cur_o[None, :]) @ cur_n))
            cur_o = cur_o + med_shift * cur_n
        else:
            cur_n = cand_n / float(np.linalg.norm(cand_n))
            cur_o = mu
        d_new = (pts_in - cur_o[None, :]) @ cur_n
        next_mask = np.abs(d_new) <= thr
        if int(np.count_nonzero(next_mask)) >= 8:
            in_mask = next_mask
    # Final median bias snap so symmetric outliers don't pull plane offset
    d_fin = (pts_in[in_mask] - cur_o[None, :]) @ cur_n
    cur_o = cur_o + float(np.median(d_fin)) * cur_n
    final_mask = np.abs((pts_in - cur_o[None, :]) @ cur_n) <= 0.24
    return cur_o, cur_n, final_mask


def _roof_trim_mat(roof_mat: int) -> int:
    """Authentic dark Swiss roof fascia/soffit material (avoids chunky pale stone_trim beams)."""
    if roof_mat == PAL_ROOF_TERRACOTTA:
        return PAL_SHUTTER_BROWN
    if roof_mat == PAL_ROOF_LAUZES:
        return PAL_ROOF_LAUZES
    if roof_mat == PAL_ROOF_INDUSTRIAL:
        return PAL_ROOF_INDUSTRIAL
    return roof_mat


def _solve_lidar_roof_planes(
    lidar_pts: np.ndarray | None,
    fp_clip: Polygon | None,
    fp_eave_clip: Polygon | None,
    min_y_floor: float,
    clip_to_footprint: bool = False,
    max_planes: int = 32,
) -> list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, Polygon]]:
    """
    Pure Class-6/1 LiDAR planar roof solver (zero external 3D building seeds):
      1. 0.5m 2.5D cell grid + 3x3 WLS normals (n_y >= 0.25) & residuals.
      2. Smoothness-ordered 8-connected BFS region growing (dot >= cos(14 deg), |d| <= 0.18m, >= 4 cells)
         + 2-pass trimmed IRLS refit on raw LiDAR points (0.30m -> 0.18m, median bias snap)
         + horizontal snap (n_y >= 0.998 -> (0, 1, 0)) + plane merge (6 deg, 0.18m).
      3. Flat fast-path (1 horizontal plane -> clip to fp_clip with 0m overhang) OR
         spatially local Potts/MRF cell assignment (3 passes, beta = 0.08m) + 4-neighbor
         interior flood-fill respecting courtyard holes -> row-strip unary_union ->
         simplify(0.25) -> intersection(target_clip) -> corner Y clamp [c6_min_y - 0.40, c6_max_y + 0.40].
    """
    if lidar_pts is None or len(lidar_pts) < 8 or fp_clip is None or fp_clip.is_empty:
        return []
    fp_solidity = float(fp_clip.area) / max(1e-6, float(fp_clip.convex_hull.area))
    fp_w_eff = 2.0 * float(fp_clip.area) / max(1e-6, float(fp_clip.length))
    no_eave_expand = clip_to_footprint or (fp_solidity < 0.55) or (fp_w_eff < 2.2)
    target_clip = fp_clip if (no_eave_expand or fp_eave_clip is None or fp_eave_clip.is_empty) else fp_eave_clip
    query_clip = fp_clip if no_eave_expand else (fp_eave_clip if (fp_eave_clip is not None and not fp_eave_clip.is_empty) else fp_clip)

    pts = np.asarray(lidar_pts, dtype=np.float64)
    if pts.ndim != 2 or pts.shape[1] < 3:
        return []
    finite = np.all(np.isfinite(pts[:, :3]), axis=1) & (pts[:, 1] >= float(min_y_floor))
    pts = pts[finite, :3]
    if len(pts) < 8:
        return []

    bx0, bz0, bx1, bz1 = query_clip.bounds
    m_bb = (pts[:, 0] >= bx0) & (pts[:, 0] <= bx1) & (pts[:, 2] >= bz0) & (pts[:, 2] <= bz1)
    pts = pts[m_bb]
    if len(pts) < 8:
        return []
    m_in = shapely.contains_xy(query_clip, pts[:, 0], pts[:, 2])
    pts = pts[m_in]
    if len(pts) < 8:
        return []

    c6_min_y = float(pts[:, 1].min())
    c6_max_y = float(pts[:, 1].max())

    # Step 1: 0.5m 2.5D cell grid & 3x3 WLS normals
    cell_m = 0.5
    tx0, tz0, tx1, tz1 = target_clip.bounds
    span_max = max(tx1 - tx0, tz1 - tz0)
    if span_max > 280.0:
        cell_m = max(0.5, span_max / 560.0)

    gx = np.floor(pts[:, 0] / cell_m).astype(np.int32)
    gz = np.floor(pts[:, 2] / cell_m).astype(np.int32)
    gx0, gz0 = int(gx.min()), int(gz.min())
    lx = gx - gx0
    lz = gz - gz0
    keys = (lx.astype(np.int64) << 32) | (lz.astype(np.int64) & 0xFFFFFFFF)
    # Lexicographical sort by (key, y) sorts y within every 0.5m cell in one vectorized C pass
    order = np.lexsort((pts[:, 1], keys))
    ks = keys[order]
    ps = pts[order]
    chg = np.empty(len(ks), dtype=bool)
    chg[0] = True
    chg[1:] = ks[1:] != ks[:-1]
    starts = np.nonzero(chg)[0]
    ends = np.append(starts[1:], len(ks))
    counts = ends - starts

    u_keys = ks[starts]
    u_cx = (u_keys >> 32).astype(np.int32)
    u_cz = (u_keys & 0xFFFFFFFF).astype(np.int32)
    u_med_y = ps[starts + (counts >> 1), 1]
    u_p15_y = ps[starts + ((counts - 1) * 15 // 100), 1]
    u_p85_y = ps[starts + ((counts - 1) * 85 // 100), 1]
    u_mean_x = np.add.reduceat(ps[:, 0], starts) / counts
    u_mean_z = np.add.reduceat(ps[:, 2], starts) / counts

    spread_ok = (counts < 4) | ((u_p85_y - u_p15_y) <= 0.85)
    valid_mask = (counts >= 2) & spread_ok
    if int(np.count_nonzero(valid_mask)) < 4:
        valid_mask = (counts >= 1) & spread_ok

    v_idx = np.nonzero(valid_mask)[0]
    cell_coords = list(zip(u_cx[v_idx].tolist(), u_cz[v_idx].tolist()))
    cell_cnt = counts[v_idx].tolist()
    cell_slices = list(zip(starts[v_idx].tolist(), ends[v_idx].tolist()))
    all_occ_cx = u_cx
    all_occ_cz = u_cz
    all_occ_y = u_med_y

    n_cells = len(cell_coords)
    if n_cells < 4:
        # Sparse fallback: single horizontal plane at median Y clipped to fp_clip
        y_med = float(np.median(pts[:, 1]))
        n_h = np.array([0.0, 1.0, 0.0], dtype=np.float64)
        u_h, v_h, n_h = _make_plane_basis(n_h)
        o_h = np.array([float(fp_clip.centroid.x), y_med, float(fp_clip.centroid.y)], dtype=np.float64)
        fp_c = _clean_polygon_2d(fp_clip, min_area=0.40)
        if fp_c is None:
            return []
        ext_a = np.asarray(fp_c.exterior.coords, dtype=np.float64)
        rel_e = np.column_stack([ext_a[:, 0] - o_h[0], np.zeros(len(ext_a)), ext_a[:, 1] - o_h[2]])
        uv_e = [(float(r @ u_h), float(r @ v_h)) for r in rel_e]
        uv_h = [
            [(float(r @ u_h), float(r @ v_h)) for r in np.column_stack([np.asarray(ring.coords)[:, 0] - o_h[0], np.zeros(len(ring.coords)), np.asarray(ring.coords)[:, 1] - o_h[2]])]
            for ring in fp_c.interiors
        ]
        g_uv = _clean_polygon_2d(Polygon(uv_e, uv_h), min_area=0.40)
        return [(o_h, u_h, v_h, n_h, g_uv)] if g_uv is not None else []

    c_arr = np.column_stack([u_mean_x[v_idx], u_med_y[v_idx], u_mean_z[v_idx]])
    w_arr = np.sqrt(np.asarray(cell_cnt, dtype=np.float64))
    coord_to_idx = {coord: idx for idx, coord in enumerate(cell_coords)}

    # Vectorized 3x3 WLS normals & exact orthogonal RMS residuals on the 2D cell grid
    nx_c = max(c[0] for c in cell_coords) + 1
    nz_c = max(c[1] for c in cell_coords) + 1
    c_ix = np.array([c[0] for c in cell_coords], dtype=np.int32)
    c_iz = np.array([c[1] for c in cell_coords], dtype=np.int32)
    # Shift coordinates relative to grid center for float64 numerical precision
    x_ref = float(c_arr[:, 0].mean())
    y_ref = float(c_arr[:, 1].mean())
    z_ref = float(c_arr[:, 2].mean())
    rx_c = c_arr[:, 0] - x_ref
    ry_c = c_arr[:, 1] - y_ref
    rz_c = c_arr[:, 2] - z_ref

    g_cnt = np.zeros((nz_c, nx_c), dtype=np.int32)
    g_w = np.zeros((nz_c, nx_c), dtype=np.float64)
    g_wx = np.zeros((nz_c, nx_c), dtype=np.float64)
    g_wz = np.zeros((nz_c, nx_c), dtype=np.float64)
    g_wy = np.zeros((nz_c, nx_c), dtype=np.float64)
    g_wxx = np.zeros((nz_c, nx_c), dtype=np.float64)
    g_wzz = np.zeros((nz_c, nx_c), dtype=np.float64)
    g_wxz = np.zeros((nz_c, nx_c), dtype=np.float64)
    g_wxy = np.zeros((nz_c, nx_c), dtype=np.float64)
    g_wzy = np.zeros((nz_c, nx_c), dtype=np.float64)
    g_wyy = np.zeros((nz_c, nx_c), dtype=np.float64)

    g_cnt[c_iz, c_ix] = 1
    g_w[c_iz, c_ix] = w_arr
    g_wx[c_iz, c_ix] = w_arr * rx_c
    g_wz[c_iz, c_ix] = w_arr * rz_c
    g_wy[c_iz, c_ix] = w_arr * ry_c
    g_wxx[c_iz, c_ix] = w_arr * rx_c * rx_c
    g_wzz[c_iz, c_ix] = w_arr * rz_c * rz_c
    g_wxz[c_iz, c_ix] = w_arr * rx_c * rz_c
    g_wxy[c_iz, c_ix] = w_arr * rx_c * ry_c
    g_wzy[c_iz, c_ix] = w_arr * rz_c * ry_c
    g_wyy[c_iz, c_ix] = w_arr * ry_c * ry_c

    def _sum3x3(arr: np.ndarray) -> np.ndarray:
        p = np.pad(arr, ((1, 1), (1, 1)), mode="constant", constant_values=0)
        return (
            p[0:-2, 0:-2] + p[0:-2, 1:-1] + p[0:-2, 2:]
            + p[1:-1, 0:-2] + p[1:-1, 1:-1] + p[1:-1, 2:]
            + p[2:, 0:-2] + p[2:, 1:-1] + p[2:, 2:]
        )

    s_cnt = _sum3x3(g_cnt)[c_iz, c_ix]
    s_w = _sum3x3(g_w)[c_iz, c_ix]
    s_wx = _sum3x3(g_wx)[c_iz, c_ix]
    s_wz = _sum3x3(g_wz)[c_iz, c_ix]
    s_wy = _sum3x3(g_wy)[c_iz, c_ix]
    s_wxx = _sum3x3(g_wxx)[c_iz, c_ix]
    s_wzz = _sum3x3(g_wzz)[c_iz, c_ix]
    s_wxz = _sum3x3(g_wxz)[c_iz, c_ix]
    s_wxy = _sum3x3(g_wxy)[c_iz, c_ix]
    s_wzy = _sum3x3(g_wzy)[c_iz, c_ix]
    s_wyy = _sum3x3(g_wyy)[c_iz, c_ix]

    inv_w = np.where(s_w > 1e-12, 1.0 / np.maximum(s_w, 1e-12), 0.0)
    mx = s_wx * inv_w
    mz = s_wz * inv_w
    my = s_wy * inv_w
    c_xx = s_wxx - s_w * mx * mx
    c_zz = s_wzz - s_w * mz * mz
    c_xz = s_wxz - s_w * mx * mz
    c_xy = s_wxy - s_w * mx * my
    c_zy = s_wzy - s_w * mz * my
    c_yy = s_wyy - s_w * my * my
    det = c_xx * c_zz - c_xz * c_xz

    ok_det = (s_cnt >= 3) & (det > 1e-8)
    safe_det = np.where(ok_det, det, 1.0)
    a_coef = np.where(ok_det, (c_zz * c_xy - c_xz * c_zy) / safe_det, 0.0)
    b_coef = np.where(ok_det, (c_xx * c_zy - c_xz * c_xy) / safe_det, 0.0)
    inv_nlen = 1.0 / np.sqrt(a_coef * a_coef + 1.0 + b_coef * b_coef)
    ny_v = inv_nlen
    valid_n = ok_det & (ny_v >= 0.50)

    normals = np.zeros((n_cells, 3), dtype=np.float64)
    normals[valid_n, 0] = -a_coef[valid_n] * inv_nlen[valid_n]
    normals[valid_n, 1] = ny_v[valid_n]
    normals[valid_n, 2] = -b_coef[valid_n] * inv_nlen[valid_n]
    sse = np.maximum(0.0, c_yy - a_coef * c_xy - b_coef * c_zy)
    residuals = np.full(n_cells, 1e9, dtype=np.float64)
    residuals[valid_n] = np.sqrt(sse[valid_n] * inv_w[valid_n]) * ny_v[valid_n]

    # Step 2: Smoothness-ordered 8-connected BFS region growing + 2-pass trimmed IRLS refit
    def _refit_raw_irls(raw_p: np.ndarray, init_o: np.ndarray, init_n: np.ndarray) -> tuple[np.ndarray, np.ndarray]:
        cur_o = init_o.copy()
        cur_n = init_n.copy()
        for thr in (0.30, 0.18):
            d = (raw_p - cur_o[None, :]) @ cur_n
            m = np.abs(d) <= thr
            if int(np.count_nonzero(m)) < 6:
                break
            sub = raw_p[m]
            mu = sub.mean(axis=0)
            centered = sub - mu[None, :]
            cov = centered.T @ centered
            _, evecs = np.linalg.eigh(cov)
            cand_n = evecs[:, 0]
            if cand_n[1] < 0.0:
                cand_n = -cand_n
            if cand_n[1] >= 0.45:
                cur_n = cand_n / float(np.linalg.norm(cand_n))
                cur_o = mu
            else:
                med_sh = float(np.median((sub - cur_o[None, :]) @ cur_n))
                cur_o = cur_o + med_sh * cur_n
        d_fin = (raw_p - cur_o[None, :]) @ cur_n
        m_fin = np.abs(d_fin) <= 0.18
        if int(np.count_nonzero(m_fin)) < 6:
            m_fin = np.abs(d_fin) <= 0.30
        if int(np.count_nonzero(m_fin)) >= 3:
            cur_o = cur_o + float(np.median(d_fin[m_fin])) * cur_n
        if cur_n[1] >= 0.994:
            cur_n = np.array([0.0, 1.0, 0.0], dtype=np.float64)
            y_snap = float(np.median(raw_p[m_fin, 1])) if int(np.count_nonzero(m_fin)) >= 3 else float(cur_o[1])
            cur_o = np.array([float(cur_o[0]), y_snap, float(cur_o[2])], dtype=np.float64)
        return cur_o, cur_n

    cos_14 = math.cos(math.radians(14.0))
    cos_6 = math.cos(math.radians(6.0))
    seed_order = np.argsort(residuals)
    used = np.zeros(n_cells, dtype=bool)
    raw_planes: list[tuple[np.ndarray, np.ndarray, list[int]]] = []

    min_seed_cells = 4 if (float(fp_clip.area) < 30.0 or fp_w_eff < 2.5) else 8
    for seed_i in seed_order.tolist():
        if not valid_n[seed_i] or used[seed_i]:
            continue
        # Skip crease/transition cells already explained within 0.15m by smoother planes
        if raw_planes:
            sx_p = c_arr[seed_i]
            if any(abs(float(np.dot(sx_p - po, pn))) <= 0.15 for po, pn, _ in raw_planes):
                used[seed_i] = True
                continue
        seed_n = normals[seed_i]
        seed_o = c_arr[seed_i]
        comp = [seed_i]
        vis = {seed_i}
        qi = 0
        while qi < len(comp):
            ci = comp[qi]
            qi += 1
            ccx, ccz = cell_coords[ci]
            for dx in (-1, 0, 1):
                for dz in (-1, 0, 1):
                    if dx == 0 and dz == 0:
                        continue
                    ni = coord_to_idx.get((ccx + dx, ccz + dz))
                    if ni is None or used[ni] or ni in vis or not valid_n[ni]:
                        continue
                    if float(np.dot(normals[ni], seed_n)) >= cos_14 and abs(float(np.dot(c_arr[ni] - seed_o, seed_n))) <= 0.18:
                        vis.add(ni)
                        comp.append(ni)
        if len(comp) < min_seed_cells:
            continue
        # Reject redundant hip/ridge crease chamfer strips already covered by existing planes
        if raw_planes:
            comp_pts = c_arr[comp]
            unexplained = np.ones(len(comp), dtype=bool)
            for po, pn, _ in raw_planes:
                unexplained &= (np.abs((comp_pts - po[None, :]) @ pn) > 0.15)
            if int(np.count_nonzero(unexplained)) < min_seed_cells:
                for ci in comp:
                    used[ci] = True
                continue
        raw_chunks = [ps[cell_slices[ci][0] : cell_slices[ci][1]] for ci in comp]
        raw_p = raw_chunks[0] if len(raw_chunks) == 1 else np.vstack(raw_chunks)
        fit_o, fit_n = _refit_raw_irls(raw_p, seed_o, seed_n)
        for ci in comp:
            used[ci] = True
        raw_planes.append((fit_o, fit_n, comp))

    if not raw_planes:
        # Fallback: single horizontal plane at median Y
        y_med = float(np.median(pts[:, 1]))
        raw_planes.append((np.array([float(fp_clip.centroid.x), y_med, float(fp_clip.centroid.y)], dtype=np.float64), np.array([0.0, 1.0, 0.0], dtype=np.float64), list(range(n_cells))))

    # Merge planes within 6 deg and 0.18m, OR near-coplanar flat faces (n_y >= 0.990, dot >= cos(8 deg), |dy| < 0.55m)
    cos_8 = math.cos(math.radians(8.0))
    raw_planes.sort(key=lambda item: len(item[2]), reverse=True)
    merged_planes: list[tuple[np.ndarray, np.ndarray, list[int]]] = []
    for po, pn, pcomp in raw_planes:
        merged_into = False
        is_p_flat = float(pn[1]) >= 0.990
        for mi, (mo, mn, mcomp) in enumerate(merged_planes):
            is_m_flat = float(mn[1]) >= 0.990
            close_sloped = (
                float(np.dot(pn, mn)) >= cos_6
                and abs(float(np.dot(po - mo, mn))) <= 0.18
                and abs(float(np.dot(mo - po, pn))) <= 0.18
            )
            close_flat = is_p_flat and is_m_flat and float(np.dot(pn, mn)) >= cos_8 and abs(float(po[1] - mo[1])) < 0.55
            if close_sloped or close_flat:
                comb_comp = mcomp + pcomp
                raw_chunks = [ps[cell_slices[ci][0] : cell_slices[ci][1]] for ci in comb_comp]
                raw_p = raw_chunks[0] if len(raw_chunks) == 1 else np.vstack(raw_chunks)
                if close_flat:
                    new_n = np.array([0.0, 1.0, 0.0], dtype=np.float64)
                    new_o = np.array([float(mo[0]), float(np.median(raw_p[:, 1])), float(mo[2])], dtype=np.float64)
                else:
                    new_o, new_n = _refit_raw_irls(raw_p, mo, mn)
                merged_planes[mi] = (new_o, new_n, comb_comp)
                merged_into = True
                break
        if not merged_into:
            merged_planes.append((po, pn, pcomp))

    # Prune tiny noise/chimney planes before planar-arrangement solving
    min_plane_cells = (
        max(4, int(round(4.0 / (cell_m * cell_m))))
        if float(fp_clip.area) >= 35.0
        else min_seed_cells
    )
    merged_planes.sort(key=lambda item: len(item[2]), reverse=True)
    kept_planes = [pl for pl in merged_planes if len(pl[2]) >= min_plane_cells]
    if not kept_planes:
        kept_planes = merged_planes[:1]

    # When a roof cluster is predominantly flat (flat_frac >= 0.65), collapse near-coplanar flat
    # faces (< 0.55m apart) and drop tiny step-transition strips so we emit unified flat decks
    # instead of dozens of tiny stepped interior vertical wall strips.
    tot_kept_cells = sum(len(pl[2]) for pl in kept_planes)
    flat_kept = [pl for pl in kept_planes if float(pl[1][1]) >= 0.990]
    flat_frac = sum(len(pl[2]) for pl in flat_kept) / max(1, tot_kept_cells)
    if flat_frac >= 0.65 and flat_kept:
        # Cluster flat planes by height (< 0.55m gap) and alignment (>= cos_8) into unified horizontal decks
        flat_kept_sorted = sorted(flat_kept, key=lambda pl: float(pl[0][1]))
        flat_groups: list[list[tuple[np.ndarray, np.ndarray, list[int]]]] = [[flat_kept_sorted[0]]]
        for pl in flat_kept_sorted[1:]:
            if (
                abs(float(pl[0][1]) - float(flat_groups[-1][-1][0][1])) < 0.55
                and float(np.dot(pl[1], flat_groups[-1][0][1])) >= cos_8
            ):
                flat_groups[-1].append(pl)
            else:
                flat_groups.append([pl])
        unified_flat: list[tuple[np.ndarray, np.ndarray, list[int]]] = []
        for grp in flat_groups:
            comb_comp = [ci for _, _, pc in grp for ci in pc]
            raw_chunks = [ps[cell_slices[ci][0] : cell_slices[ci][1]] for ci in comb_comp]
            raw_p = raw_chunks[0] if len(raw_chunks) == 1 else np.vstack(raw_chunks)
            g_o = np.array([float(grp[0][0][0]), float(np.median(raw_p[:, 1])), float(grp[0][0][2])], dtype=np.float64)
            g_n = np.array([0.0, 1.0, 0.0], dtype=np.float64)
            unified_flat.append((g_o, g_n, comb_comp))
        # Keep only substantial genuinely sloped wings (>= 22% of cells), dropping tiny transition strips
        non_flat_keep = [
            pl for pl in kept_planes
            if float(pl[1][1]) < 0.990 and len(pl[2]) >= max(16, int(round(0.22 * tot_kept_cells)))
        ]
        kept_planes = unified_flat + non_flat_keep
        kept_planes.sort(key=lambda item: len(item[2]), reverse=True)

    merged_planes = kept_planes[:min(12, max_planes)]

    def _poly_xz_to_plane_uv(
        poly_xz: Polygon, p_o: np.ndarray, p_n: np.ndarray, y_lo: float, y_hi: float, fallback_y: float,
        allow_strip_clip: bool = True,
    ) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, Polygon] | None:
        cur_o = p_o.copy()
        cur_n = p_n.copy()
        ext_xz = np.asarray(poly_xz.exterior.coords, dtype=np.float64)
        ys_ext = cur_o[1] - (cur_n[0] * (ext_xz[:, 0] - cur_o[0]) + cur_n[2] * (ext_xz[:, 1] - cur_o[2])) / cur_n[1]
        if allow_strip_clip and (float(ys_ext.max()) > y_hi or float(ys_ext.min()) < y_lo) and cur_n[1] < 0.998:
            ak = -float(cur_n[0]) / float(cur_n[1])
            bk = -float(cur_n[2]) / float(cur_n[1])
            ck = float(cur_o[1]) - ak * float(cur_o[0]) - bk * float(cur_o[2])
            grad = math.hypot(ak, bk)
            if grad > 1e-6:
                ux, uz = ak / grad, bk / grad
                vx, vz = -uz, ux
                s_lo = (y_lo - ck) / grad
                s_hi = (y_hi - ck) / grad
                bx0_p, bz0_p, bx1_p, bz1_p = poly_xz.bounds
                span_r = max(500.0, math.hypot(bx1_p - bx0_p, bz1_p - bz0_p) + 500.0)
                cx_m = 0.5 * (bx0_p + bx1_p)
                cz_m = 0.5 * (bz0_p + bz1_p)
                v_ctr = cx_m * vx + cz_m * vz
                strip_pts = [
                    (s_lo * ux + (v_ctr - span_r) * vx, s_lo * uz + (v_ctr - span_r) * vz),
                    (s_hi * ux + (v_ctr - span_r) * vx, s_hi * uz + (v_ctr - span_r) * vz),
                    (s_hi * ux + (v_ctr + span_r) * vx, s_hi * uz + (v_ctr + span_r) * vz),
                    (s_lo * ux + (v_ctr + span_r) * vx, s_lo * uz + (v_ctr + span_r) * vz),
                ]
                clipped = poly_xz.intersection(Polygon(strip_pts))
                c_geoms = [g for g in (clipped.geoms if hasattr(clipped, "geoms") else [clipped]) if isinstance(g, Polygon)]
                c_clean = [_clean_polygon_2d(g, min_area=0.40) for g in c_geoms]
                c_clean = [g for g in c_clean if g is not None]
                if c_clean:
                    cand_poly = max(c_clean, key=lambda g: g.area)
                    # Never chop away > 35% of a roof facet into an open hole (e.g. bid=1915, bid=4103);
                    # if strip clipping would amputate too much, fall through to level/shift the full polygon.
                    if float(cand_poly.area) >= 0.65 * float(poly_xz.area):
                        poly_xz = cand_poly
                        ext_xz = np.asarray(poly_xz.exterior.coords, dtype=np.float64)
                        ys_ext = cur_o[1] - (cur_n[0] * (ext_xz[:, 0] - cur_o[0]) + cur_n[2] * (ext_xz[:, 1] - cur_o[2])) / cur_n[1]
        if float(ys_ext.max()) > y_hi or float(ys_ext.min()) < y_lo:
            if (float(ys_ext.max()) - float(ys_ext.min())) > (y_hi - y_lo):
                cur_n = np.array([0.0, 1.0, 0.0], dtype=np.float64)
                cur_o = np.array([float(poly_xz.centroid.x), max(y_lo, min(y_hi, fallback_y)), float(poly_xz.centroid.y)], dtype=np.float64)
            else:
                if float(ys_ext.max()) > y_hi:
                    cur_o[1] -= float(ys_ext.max()) - y_hi
                if float(ys_ext.min()) < y_lo:
                    cur_o[1] += y_lo - float(ys_ext.min())
        u_a, v_a, n_a = _make_plane_basis(cur_n)

        def _ring_to_uv(coords_xz) -> list[tuple[float, float]]:
            arr = np.asarray(coords_xz, dtype=np.float64)
            ys_c = cur_o[1] - (n_a[0] * (arr[:, 0] - cur_o[0]) + n_a[2] * (arr[:, 1] - cur_o[2])) / n_a[1]
            rel_c = np.column_stack([arr[:, 0] - cur_o[0], ys_c - cur_o[1], arr[:, 1] - cur_o[2]])
            return [(float(r @ u_a), float(r @ v_a)) for r in rel_c]

        uv_ext = _ring_to_uv(poly_xz.exterior.coords)
        uv_holes = [_ring_to_uv(r.coords) for r in poly_xz.interiors]
        g_uv = _clean_polygon_2d(Polygon(uv_ext, uv_holes), min_area=0.40)
        if g_uv is None:
            return None
        return (cur_o, u_a, v_a, n_a, g_uv)

    y_clamp_lo = c6_min_y - 0.40
    y_clamp_hi = c6_max_y + 0.40

    K = len(merged_planes)
    clip_poly_raw = fp_clip if (clip_to_footprint or (K == 1 and merged_planes[0][1][1] >= 0.998)) else target_clip
    clip_poly = _clean_polygon_2d(clip_poly_raw, min_area=0.40)
    if clip_poly is None:
        return []

    # Step 3a: Single-plane fast-path -> clip directly to clip_poly (never strip-clip a 1-plane roof into a hole)
    if K == 1:
        po, pn, _ = merged_planes[0]
        res_p = _poly_xz_to_plane_uv(clip_poly, po, pn, y_clamp_lo, y_clamp_hi, float(po[1]), allow_strip_clip=False)
        return [res_p] if res_p is not None else []

    # Step 3b: Analytic 2D Planar-Arrangement Roof Solver (zero grid-staircase ridges/hips)
    # Explicit plane height equations: y_k(x, z) = a_k * x + b_k * z + c_k
    plane_a = np.empty(K, dtype=np.float64)
    plane_b = np.empty(K, dtype=np.float64)
    plane_c = np.empty(K, dtype=np.float64)
    plane_y_bounds: list[tuple[float, float]] = []
    plane_xz_seeds: list[np.ndarray] = []
    for k, (po, pn, pcomp) in enumerate(merged_planes):
        ak = -float(pn[0]) / float(pn[1])
        bk = -float(pn[2]) / float(pn[1])
        ck = float(po[1]) - ak * float(po[0]) - bk * float(po[2])
        plane_a[k] = ak
        plane_b[k] = bk
        plane_c[k] = ck
        raw_k_chunks = [ps[cell_slices[ci][0] : cell_slices[ci][1]] for ci in pcomp]
        raw_k_pts = raw_k_chunks[0] if len(raw_k_chunks) == 1 else np.vstack(raw_k_chunks)
        k_lo = float(raw_k_pts[:, 1].min())
        k_hi = float(raw_k_pts[:, 1].max())
        top_bound = min(y_clamp_hi, k_hi + 0.65)
        plane_y_bounds.append((max(y_clamp_lo, k_lo - 0.65), top_bound))
        plane_xz_seeds.append(c_arr[pcomp][:, (0, 2)])

    bx0, bz0, bx1, bz1 = clip_poly.bounds
    px0, pz0, px1, pz1 = bx0 - 1.0, bz0 - 1.0, bx1 + 1.0, bz1 + 1.0

    def _clip_line_to_pad_bbox(nx_l: float, nz_l: float, d_l: float) -> LineString | None:
        nrm = math.hypot(nx_l, nz_l)
        if nrm < 1e-12:
            return None
        nx_u, nz_u, d_u = nx_l / nrm, nz_l / nrm, d_l / nrm
        pts_b: list[tuple[float, float]] = []
        if abs(nz_u) > 1e-9:
            for xv in (px0, px1):
                zv = -(nx_u * xv + d_u) / nz_u
                if pz0 - 1e-6 <= zv <= pz1 + 1e-6:
                    pts_b.append((xv, max(pz0, min(pz1, zv))))
        if abs(nx_u) > 1e-9:
            for zv in (pz0, pz1):
                xv = -(nz_u * zv + d_u) / nx_u
                if px0 - 1e-6 <= xv <= px1 + 1e-6:
                    pts_b.append((max(px0, min(px1, xv)), zv))
        uniq: list[tuple[float, float]] = []
        for pb in pts_b:
            if all(math.hypot(pb[0] - q[0], pb[1] - q[1]) > 1e-4 for q in uniq):
                uniq.append(pb)
        if len(uniq) >= 2:
            return LineString([uniq[0], uniq[-1]])
        return None

    MAX_ARRANGEMENT_LINES = 48

    # 1. Analytic plane-plane intersections (<= 32 lines, prioritized by min(len(comp_i), len(comp_j)))
    pair_list: list[tuple[int, int, int]] = []
    for i in range(K):
        ci_len = len(merged_planes[i][2])
        for j in range(i + 1, K):
            pair_list.append((min(ci_len, len(merged_planes[j][2])), i, j))
    pair_list.sort(key=lambda item: (-item[0], item[1], item[2]))

    inter_lines: list[LineString] = []
    parallel_or_missed_pairs: list[tuple[int, int]] = []
    for _, i, j in pair_list:
        da = float(plane_a[i] - plane_a[j])
        db = float(plane_b[i] - plane_b[j])
        dc = float(plane_c[i] - plane_c[j])
        if math.hypot(da, db) < 1e-3:
            parallel_or_missed_pairs.append((i, j))
            continue
        ls = _clip_line_to_pad_bbox(da, db, dc)
        if ls is None or not ls.intersects(clip_poly):
            parallel_or_missed_pairs.append((i, j))
            continue
        if len(inter_lines) < 32:
            inter_lines.append(ls)

    # 2. Reflex-vertex edge extensions (<= 10 lines)
    reflex_lines: list[LineString] = []
    reflex_canon: list[tuple[float, float, float]] = []
    fp_ccw = orient(fp_clip, sign=1.0)
    ext_ring = list(fp_ccw.exterior.coords)[:-1]
    n_ext = len(ext_ring)
    cos_5 = math.cos(math.radians(5.0))
    if n_ext >= 4:
        for vi in range(n_ext):
            p_prev = ext_ring[(vi - 1) % n_ext]
            p_cur = ext_ring[vi]
            p_next = ext_ring[(vi + 1) % n_ext]
            e1x, e1z = float(p_cur[0] - p_prev[0]), float(p_cur[1] - p_prev[1])
            e2x, e2z = float(p_next[0] - p_cur[0]), float(p_next[1] - p_cur[1])
            cross_v = e1x * e2z - e1z * e2x
            if cross_v < -1e-6:
                for (ax, az), (bx, bz) in ((p_prev, p_cur), (p_cur, p_next)):
                    dx, dz = float(bx - ax), float(bz - az)
                    elen = math.hypot(dx, dz)
                    if elen < 1.5:
                        continue
                    nx_u, nz_u = -dz / elen, dx / elen
                    d_u = -(nx_u * float(ax) + nz_u * float(az))
                    if nx_u < 0.0 or (abs(nx_u) < 1e-12 and nz_u < 0.0):
                        nx_u, nz_u, d_u = -nx_u, -nz_u, -d_u
                    if any(abs(nx_u * cn[0] + nz_u * cn[1]) >= cos_5 and abs(d_u - cn[2]) <= 0.20 for cn in reflex_canon):
                        continue
                    ls = _clip_line_to_pad_bbox(nx_u, nz_u, d_u)
                    if ls is not None and ls.intersects(clip_poly):
                        reflex_canon.append((nx_u, nz_u, d_u))
                        reflex_lines.append(ls)
                        if len(reflex_lines) >= 10:
                            break
            if len(reflex_lines) >= 10:
                break

    # 3. Parallel-plane vertical step separators (<= 12 lines total; capped with MAX_ARRANGEMENT_LINES=48)
    step_lines: list[LineString] = []
    if parallel_or_missed_pairs:
        seed_bboxes: list[tuple[float, float, float, float]] = []
        seed_centroids: list[np.ndarray] = []
        seed_xzs: list[np.ndarray] = []
        for k in range(K):
            comp_k = merged_planes[k][2]
            xz_k = c_arr[comp_k][:, (0, 2)]
            seed_xzs.append(xz_k)
            seed_bboxes.append((
                float(xz_k[:, 0].min()), float(xz_k[:, 1].min()),
                float(xz_k[:, 0].max()), float(xz_k[:, 1].max()),
            ))
            seed_centroids.append(np.array([float(xz_k[:, 0].mean()), float(xz_k[:, 1].mean())], dtype=np.float64))

        fp_edge_normals: list[np.ndarray] = []
        longest_edge_dir = np.array([1.0, 0.0], dtype=np.float64)
        longest_edge_len = 0.0
        for vi in range(n_ext):
            pa_e = ext_ring[vi]
            pb_e = ext_ring[(vi + 1) % n_ext]
            dx, dz = float(pb_e[0] - pa_e[0]), float(pb_e[1] - pa_e[1])
            elen = math.hypot(dx, dz)
            if elen >= 1.0:
                fp_edge_normals.append(np.array([-dz / elen, dx / elen], dtype=np.float64))
                if elen > longest_edge_len:
                    longest_edge_len = elen
                    longest_edge_dir = np.array([dx / elen, dz / elen], dtype=np.float64)
        obb_u = longest_edge_dir
        obb_v = np.array([-obb_u[1], obb_u[0]], dtype=np.float64)

        cos_18 = math.cos(math.radians(18.0))
        max_step_lines = max(6, MAX_ARRANGEMENT_LINES - len(inter_lines) - len(reflex_lines))
        for i, j in parallel_or_missed_pairs:
            if len(step_lines) >= max_step_lines:
                break
            bi = seed_bboxes[i]
            bj = seed_bboxes[j]
            if bi[2] + 3.0 < bj[0] or bj[2] + 3.0 < bi[0] or bi[3] + 3.0 < bj[1] or bj[3] + 3.0 < bi[1]:
                continue
            # Check if the smaller plane is nested/concentric inside the larger plane (e.g. penthouse on flat roof)
            small_k = i if len(merged_planes[i][2]) <= len(merged_planes[j][2]) else j
            bs = seed_bboxes[small_k]
            s_area = max(1e-6, (bs[2] - bs[0]) * (bs[3] - bs[1]))
            ix0 = max(bi[0], bj[0])
            iz0 = max(bi[1], bj[1])
            ix1 = min(bi[2], bj[2])
            iz1 = min(bi[3], bj[3])
            ov_area = max(0.0, ix1 - ix0) * max(0.0, iz1 - iz0)
            dv = seed_centroids[j] - seed_centroids[i]
            dlen = float(np.linalg.norm(dv))
            if dlen < 1.5 or ov_area >= 0.45 * s_area:
                # Emit the 4 footprint-aligned OBB boundary lines of the nested plane's seed cells
                xz_s = seed_xzs[small_k]
                u_proj = xz_s[:, 0] * obb_u[0] + xz_s[:, 1] * obb_u[1]
                v_proj = xz_s[:, 0] * obb_v[0] + xz_s[:, 1] * obb_v[1]
                pad_c = 0.5 * cell_m
                cand_defs = [
                    (float(obb_u[0]), float(obb_u[1]), -(float(u_proj.min()) - pad_c)),
                    (float(obb_u[0]), float(obb_u[1]), -(float(u_proj.max()) + pad_c)),
                    (float(obb_v[0]), float(obb_v[1]), -(float(v_proj.min()) - pad_c)),
                    (float(obb_v[0]), float(obb_v[1]), -(float(v_proj.max()) + pad_c)),
                ]
                for nx_l, nz_l, d_l in cand_defs:
                    if len(step_lines) >= max_step_lines:
                        break
                    ls = _clip_line_to_pad_bbox(nx_l, nz_l, d_l)
                    if ls is not None and ls.intersects(clip_poly):
                        step_lines.append(ls)
                continue
            d_vec = dv / dlen
            best_dp = cos_18
            best_n = d_vec
            for en in fp_edge_normals:
                dp = float(np.dot(d_vec, en))
                if abs(dp) >= best_dp:
                    best_dp = abs(dp)
                    best_n = en if dp >= 0.0 else -en
            d_vec = best_n
            # Optimal 1D split threshold along d_vec minimizing misclassified occupied cells
            # between plane i and plane j (handles unequal-width stepped roof tiers accurately).
            proj_a = seed_xzs[i][:, 0] * d_vec[0] + seed_xzs[i][:, 1] * d_vec[1]
            proj_b = seed_xzs[j][:, 0] * d_vec[0] + seed_xzs[j][:, 1] * d_vec[1]
            if float(proj_a.mean()) > float(proj_b.mean()):
                d_vec = -d_vec
                proj_a = -proj_a
                proj_b = -proj_b
            all_p = np.concatenate([proj_a, proj_b])
            all_lbl = np.concatenate([
                np.zeros(len(proj_a), dtype=np.int32),
                np.ones(len(proj_b), dtype=np.int32),
            ])
            p_ord = np.argsort(all_p)
            sp_vals = all_p[p_ord]
            sp_lbl = all_lbl[p_ord]
            err_left_1 = np.cumsum(sp_lbl == 1)
            tot_0 = int(np.count_nonzero(sp_lbl == 0))
            err_right_0 = tot_0 - np.cumsum(sp_lbl == 0)
            tot_err = err_left_1[:-1] + err_right_0[:-1]
            best_k = int(np.argmin(tot_err))
            t_split = 0.5 * float(sp_vals[best_k] + sp_vals[best_k + 1])
            d_l = -t_split
            ls = _clip_line_to_pad_bbox(float(d_vec[0]), float(d_vec[1]), d_l)
            if ls is not None and ls.intersects(clip_poly):
                step_lines.append(ls)

    all_cut_lines = (inter_lines + reflex_lines + step_lines)[:MAX_ARRANGEMENT_LINES]

    # Watertight 2D planar arrangement with progressive line pruning on combinatorial blowup (> 800 faces)
    faces: list[Polygon] = []
    cap_schedule: list[int] = [len(all_cut_lines)]
    for cap_c in (24, 16, 10, 6):
        if cap_c < len(all_cut_lines):
            cap_schedule.append(cap_c)
    for cap_n in cap_schedule:
        noded = unary_union([clip_poly.boundary] + all_cut_lines[:cap_n])
        cand_faces = [
            f for f in polygonize(noded)
            if isinstance(f, Polygon) and not f.is_empty and f.area >= 0.05 and clip_poly.contains(f.representative_point())
        ]
        if cand_faces and len(cand_faces) <= 800:
            faces = cand_faces
            break

    # Safety guard: if even minimal arrangement fails, emit a FLAT horizontal plane at median(y)
    # — NEVER extrapolate a single tilted plane across an entire footprint!
    if not faces:
        fp_c = _clean_polygon_2d(fp_clip, min_area=0.40)
        if fp_c is None:
            return []
        y_med_fb = float(np.median(u_med_y)) if len(u_med_y) > 0 else float(merged_planes[0][0][1])
        po_flat = np.array([float(fp_c.centroid.x), y_med_fb, float(fp_c.centroid.y)], dtype=np.float64)
        pn_flat = np.array([0.0, 1.0, 0.0], dtype=np.float64)
        res_p = _poly_xz_to_plane_uv(fp_c, po_flat, pn_flat, y_clamp_lo, y_clamp_hi, y_med_fb)
        return [res_p] if res_p is not None else []

    n_faces = len(faces)
    face_tree = STRtree(faces)

    # Face data cost using Step-1 occupied cell centers (u_mean_x, u_mean_z, u_med_y)
    occ_pts = shapely.points(u_mean_x, u_mean_z)
    pt_face_pairs = face_tree.query(occ_pts, predicate="intersects")
    occ_p_idx = pt_face_pairs[0]
    occ_f_idx = pt_face_pairs[1]

    face_data_cost = np.zeros((n_faces, K), dtype=np.float64)
    face_occ_cnt = np.zeros(n_faces, dtype=np.int32)
    face_occ_ys: list[list[float]] = [[] for _ in range(n_faces)]
    if len(occ_p_idx) > 0:
        px_hit = u_mean_x[occ_p_idx]
        pz_hit = u_mean_z[occ_p_idx]
        py_hit = u_med_y[occ_p_idx]
        np.add.at(face_occ_cnt, occ_f_idx, 1)
        for k in range(K):
            yk_hit = plane_a[k] * px_hit + plane_b[k] * pz_hit + plane_c[k]
            err_k = np.minimum(np.abs(py_hit - yk_hit), 2.0)
            np.add.at(face_data_cost[:, k], occ_f_idx, err_k)
        for pi_i, fi_i in zip(occ_p_idx.tolist(), occ_f_idx.tolist()):
            face_occ_ys[fi_i].append(float(u_med_y[pi_i]))

    # Prevent steep planes from extrapolating far beyond their LiDAR height envelope / seed footprint
    # AND penalize any corner vertex that plunges below plane_y_bounds[k][0] or local face LiDAR floor.
    for fi, f_poly in enumerate(faces):
        f_rp = f_poly.representative_point()
        fx, fz = float(f_rp.x), float(f_rp.y)
        f_ext = np.asarray(f_poly.exterior.coords, dtype=np.float64)
        is_unocc = face_occ_cnt[fi] == 0
        f_occ_med = float(np.median(face_occ_ys[fi])) if face_occ_ys[fi] else None
        for k in range(K):
            y_fk = float(plane_a[k] * fx + plane_b[k] * fz + plane_c[k])
            y_ext_k = plane_a[k] * f_ext[:, 0] + plane_b[k] * f_ext[:, 1] + plane_c[k]
            y_min_k = float(y_ext_k.min())
            y_max_k = float(y_ext_k.max())
            ky_lo, ky_hi = plane_y_bounds[k]
            if y_fk < ky_lo - 0.15:
                face_data_cost[fi, k] += 50.0 + 12.0 * (ky_lo - 0.15 - y_fk)
            elif y_fk > ky_hi + 0.15:
                face_data_cost[fi, k] += 50.0 + 12.0 * (y_fk - (ky_hi + 0.15))
            if y_min_k < ky_lo - 0.45:
                face_data_cost[fi, k] += 18.0 + 8.0 * (ky_lo - 0.45 - y_min_k)
            if y_max_k > ky_hi + 0.45:
                face_data_cost[fi, k] += 18.0 + 8.0 * (y_max_k - (ky_hi + 0.45))
            if f_occ_med is not None and y_min_k < f_occ_med - 1.50:
                face_data_cost[fi, k] += 25.0 + 10.0 * (f_occ_med - 1.50 - y_min_k)
            if is_unocc and merged_planes[k][1][1] < 0.98:
                s_xz = plane_xz_seeds[k]
                d_seed = float(np.min(np.hypot(s_xz[:, 0] - fx, s_xz[:, 1] - fz)))
                face_data_cost[fi, k] += 0.25 * d_seed

    # Face adjacency via STRtree with shared boundary length > 0.05m
    adj: list[list[tuple[int, float]]] = [[] for _ in range(n_faces)]
    adj_pairs = face_tree.query(faces, predicate="intersects")
    for ia, ib in zip(adj_pairs[0].tolist(), adj_pairs[1].tolist()):
        if ia < ib:
            slen = float(faces[ia].boundary.intersection(faces[ib].boundary).length)
            if slen > 0.05:
                adj[ia].append((ib, slen))
                adj[ib].append((ia, slen))

    # Init occupied faces to argmin data_cost; propagate unoccupied faces by max shared_len votes
    lbl = np.full(n_faces, -1, dtype=np.int32)
    occ_f_mask = face_occ_cnt > 0
    if np.any(occ_f_mask):
        lbl[occ_f_mask] = np.argmin(face_data_cost[occ_f_mask], axis=1).astype(np.int32)

    for _ in range(n_faces):
        changed = False
        for fi in range(n_faces):
            if lbl[fi] >= 0:
                continue
            votes = np.zeros(K, dtype=np.float64)
            has_v = False
            for fj, slen in adj[fi]:
                lj = int(lbl[fj])
                if lj >= 0:
                    votes[lj] += slen
                    has_v = True
            if has_v:
                lbl[fi] = int(np.argmax(votes))
                changed = True
        if not changed:
            break
    lbl[lbl < 0] = 0

    # 6 passes of deterministic ICM ordered by face area descending
    face_order = sorted(range(n_faces), key=lambda fi: (-float(faces[fi].area), fi))
    beta_edge = 0.20
    for _ in range(6):
        for fi in face_order:
            best_k = int(lbl[fi])
            best_e = float("inf")
            nbrs = adj[fi]
            dc_row = face_data_cost[fi]
            for k in range(K):
                pen = 0.0
                for fj, slen in nbrs:
                    if int(lbl[fj]) != k:
                        pen += slen
                e_k = float(dc_row[k]) + beta_edge * pen
                if e_k < best_e:
                    best_e = e_k
                    best_k = k
            lbl[fi] = best_k

    # Merge tiny/sliver faces and thin aspect-ratio spike components into adjacent faces
    # instead of extruding standalone triangular skyward fins.
    for _merge_pass in range(4):
        merged_sliver = False
        visited_f = [False] * n_faces
        for start_fi in range(n_faces):
            if visited_f[start_fi]:
                continue
            cur_k = int(lbl[start_fi])
            comp_f = [start_fi]
            visited_f[start_fi] = True
            qi_f = 0
            while qi_f < len(comp_f):
                u_fi = comp_f[qi_f]
                qi_f += 1
                for v_fi, _slen in adj[u_fi]:
                    if not visited_f[v_fi] and int(lbl[v_fi]) == cur_k:
                        visited_f[v_fi] = True
                        comp_f.append(v_fi)
            comp_poly = unary_union([faces[i] for i in comp_f])
            c_area = float(comp_poly.area)
            c_perim = float(comp_poly.length)
            w_eff = 2.0 * c_area / max(1e-6, c_perim)
            is_sliver_comp = (
                c_area < 0.55
                or (c_area < 3.5 and w_eff < 0.32)
                or (c_area < 5.0 and (c_perim * c_perim / max(1e-6, c_area)) > 55.0)
            )
            if not is_sliver_comp:
                continue
            nbr_votes: dict[int, float] = {}
            for u_fi in comp_f:
                for v_fi, slen in adj[u_fi]:
                    vk = int(lbl[v_fi])
                    if vk != cur_k:
                        nbr_votes[vk] = nbr_votes.get(vk, 0.0) + slen
            if nbr_votes:
                best_vk = max(nbr_votes.items(), key=lambda kv: kv[1])[0]
                for u_fi in comp_f:
                    lbl[u_fi] = best_vk
                merged_sliver = True
        if not merged_sliver:
            break

    # Exact facet union per plane (no 0.55m simplification distortion)
    min_facet_area = 0.50 if float(fp_clip.area) >= 6.0 else 0.35
    out_planes: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, Polygon]] = []
    for k, (po, pn, _) in enumerate(merged_planes):
        k_fis = [fi for fi in range(n_faces) if int(lbl[fi]) == k]
        if not k_fis:
            continue
        k_ys: list[float] = []
        for fi in k_fis:
            k_ys.extend(face_occ_ys[fi])
        fb_y = float(np.median(k_ys)) if k_ys else float(po[1])
        u_k = unary_union([faces[fi] for fi in k_fis]).simplify(0.05, preserve_topology=True)
        c_geoms = list(u_k.geoms) if hasattr(u_k, "geoms") else [u_k]
        for cg in c_geoms:
            if not isinstance(cg, Polygon) or cg.is_empty:
                continue
            cc = _clean_polygon_2d(cg, min_area=min_facet_area)
            if cc is None:
                continue
            c_w_eff = 2.0 * float(cc.area) / max(1e-6, float(cc.length))
            if len(merged_planes) > 1 and float(cc.area) < 1.25 and c_w_eff < 0.35:
                continue
            ky_lo, ky_hi = plane_y_bounds[k]
            res_p = _poly_xz_to_plane_uv(cc, po, pn, ky_lo, ky_hi, fb_y)
            if res_p is not None:
                out_planes.append(res_p)

    return out_planes


def _open_stepback_polygons(geom, min_area: float = 8.0) -> list[Polygon]:
    """Morphologically close <1.1m seams then open (-1.15m -> +1.15m) to prune <2.3m slits & <8m^2 pimples."""
    if geom is None or geom.is_empty:
        return []
    closed = geom.buffer(0.55, join_style="mitre", mitre_limit=2.0)
    if closed is None or closed.is_empty:
        return []
    opened = closed.buffer(-1.70, join_style="mitre", mitre_limit=2.0).buffer(1.15, join_style="mitre", mitre_limit=1.45)
    if opened is None or opened.is_empty:
        return []
    geoms = list(opened.geoms) if hasattr(opened, "geoms") else [opened]
    out_polys: list[Polygon] = []
    for g in geoms:
        if isinstance(g, Polygon):
            cg = _clean_polygon_2d(g, min_area=min_area)
            if cg is not None:
                cg = _bevel_acute_needles(cg, min_angle_deg=32.0, min_tip_width=1.55)
                simp = cg.simplify(0.08, preserve_topology=True)
                if isinstance(simp, Polygon):
                    cs = _clean_polygon_2d(simp, min_area=min_area)
                    if cs is not None:
                        cg = cs
                if cg.area >= min_area:
                    out_polys.append(cg)
    return out_polys


def _is_valid_upper_wall_polygon(poly: Polygon, min_area: float = 4.0, min_dim: float = 1.5) -> bool:
    """Return True iff poly is a closed 2D polygon with area >= min_area and minimum span >= min_dim."""
    if not isinstance(poly, Polygon) or poly.is_empty or not poly.is_valid:
        return False
    if float(poly.area) < min_area:
        return False
    perim = float(poly.length)
    if perim <= 1e-6 or (2.0 * float(poly.area) / perim) < 0.60:
        return False
    mrr = poly.minimum_rotated_rectangle
    if isinstance(mrr, Polygon) and not mrr.is_empty:
        coords = list(mrr.exterior.coords)
        if len(coords) >= 4:
            e0 = math.hypot(coords[1][0] - coords[0][0], coords[1][1] - coords[0][1])
            e1 = math.hypot(coords[2][0] - coords[1][0], coords[2][1] - coords[1][1])
            if min(e0, e1) < min_dim:
                return False
    return True


def _geom_vertices_xz(geom) -> np.ndarray:
    """Extract all exterior/interior 2D boundary coordinates from a Polygon/MultiPolygon/Collection."""
    pts: list[np.ndarray] = []
    geoms = list(geom.geoms) if hasattr(geom, "geoms") else [geom]
    for g in geoms:
        if isinstance(g, Polygon) and not g.is_empty:
            pts.append(np.asarray(g.exterior.coords, dtype=np.float64))
            for ring in g.interiors:
                pts.append(np.asarray(ring.coords, dtype=np.float64))
    return np.vstack(pts) if pts else np.empty((0, 2), dtype=np.float64)


def _build_valais_hipped_roof_prism(
    mrr_poly: Polygon,
    y_eave: float,
    y_ridge: float,
    mat_top: int,
    mat_trim: int,
    eave_overhang_m: float = 0.24,
) -> tuple[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray], np.ndarray] | None:
    """
    Closed, outward-wound 6-vertex, 8-triangle (V-E+F = 6-12+8 = 2) watertight 2-manifold
    4-slope Valais hipped roof prism built from a footprint's minimum rotated rectangle.
    """
    coords = list(mrr_poly.exterior.coords)[:-1]
    if len(coords) != 4:
        return None
    pts = np.array(coords, dtype=np.float64)
    # Orient so edge 0->1 is the long axis (L >= W)
    e01 = pts[1] - pts[0]
    e12 = pts[2] - pts[1]
    l01 = float(np.hypot(e01[0], e01[1]))
    l12 = float(np.hypot(e12[0], e12[1]))
    if l01 < 1.5 or l12 < 1.5 or (y_ridge - y_eave) < 0.75:
        return None
    if l12 > l01:
        pts = np.roll(pts, -1, axis=0)
        e01 = pts[1] - pts[0]
        e12 = pts[2] - pts[1]
        l01, l12 = l12, l01

    ctr = pts.mean(axis=0)
    u2 = e01 / l01
    v2 = np.array([-u2[1], u2[0]], dtype=np.float64)
    if float(np.dot(v2, e12)) < 0.0:
        v2 = -v2
    # Ensure right-handed XZ frame so cross(u3, v3) == +Y (u3.x * v3.z - u3.z * v3.x < 0)
    if (u2[0] * v2[1] - u2[1] * v2[0]) > 0.0:
        v2 = -v2

    hl = 0.5 * l01 + eave_overhang_m
    hw = 0.5 * l12 + eave_overhang_m
    ridge_hl = max(0.25, hl - min(hw, 0.44 * (2.0 * hl)))

    def p3(du: float, dv: float, y: float) -> np.ndarray:
        xz = ctr + du * u2 + dv * v2
        return np.array([xz[0], y, xz[1]], dtype=np.float64)

    b0 = p3(-hl, -hw, y_eave)
    b1 = p3(+hl, -hw, y_eave)
    b2 = p3(+hl, +hw, y_eave)
    b3 = p3(-hl, +hw, y_eave)
    r0 = p3(-ridge_hl, 0.0, y_ridge)
    r1 = p3(+ridge_hl, 0.0, y_ridge)

    # Outward-wound 8 triangles (cross(u3, v3) == +Y -> b0,b1,b2,b3 CCW from +Y):
    #   bottom (-Y): (b0, b2, b1), (b0, b3, b2)
    #   -v slope (+Y, -v): (b0, b1, r1), (b0, r1, r0)
    #   +u hip (+Y, +u): (b1, b2, r1)
    #   +v slope (+Y, +v): (b2, b3, r0), (b2, r0, r1)
    #   -u hip (+Y, -u): (b3, b0, r0)
    tris = np.array([
        [b0, b2, b1], [b0, b3, b2],
        [b0, b1, r1], [b0, r1, r0],
        [b1, b2, r1],
        [b2, b3, r0], [b2, r0, r1],
        [b3, b0, r0],
    ], dtype=np.float64)
    # Verify positive signed volume (outward normals)
    ref = np.array([ctr[0], 0.5 * (y_eave + y_ridge), ctr[1]], dtype=np.float64)
    sv = float(np.sum(np.einsum("ij,ij->i", tris[:, 0] - ref, np.cross(tris[:, 1] - ref, tris[:, 2] - ref))))
    if sv < 0.0:
        tris = tris[:, [0, 2, 1], :]

    mats = np.array([
        mat_trim, mat_trim,
        mat_top, mat_top,
        mat_top,
        mat_top, mat_top,
        mat_top,
    ], dtype=np.uint8)
    ao = np.array([
        [165, 165, 165], [165, 165, 165],
        [218, 218, 248], [218, 248, 248],
        [218, 218, 248],
        [218, 218, 248], [218, 248, 248],
        [218, 218, 248],
    ], dtype=np.uint8)
    l2 = float(2.0 * hl)
    w2 = float(2.0 * hw)
    s_len = float(math.hypot(hw, y_ridge - y_eave))
    uvs = np.array([
        [[0.0, 0.0], [l2, w2], [l2, 0.0]], [[0.0, 0.0], [0.0, w2], [l2, w2]],
        [[0.0, 0.0], [l2, 0.0], [hl + ridge_hl, s_len]], [[0.0, 0.0], [hl + ridge_hl, s_len], [hl - ridge_hl, s_len]],
        [[0.0, 0.0], [w2, 0.0], [hw, s_len]],
        [[0.0, 0.0], [l2, 0.0], [hl + ridge_hl, s_len]], [[0.0, 0.0], [hl + ridge_hl, s_len], [hl - ridge_hl, s_len]],
        [[0.0, 0.0], [w2, 0.0], [hw, s_len]],
    ], dtype=np.float32)
    c3 = np.array([ctr[0], y_eave + 0.45 * (y_ridge - y_eave), ctr[1]], dtype=np.float64)
    return (tris, mats, ao, uvs), c3


def _build_valais_poly_pitched_roof_prism(
    fp_poly: Polygon,
    y_eave: float,
    y_ridge: float,
    mat_top: int,
    mat_trim: int,
) -> tuple[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray], np.ndarray] | None:
    """
    Watertight 2-manifold Valais mansard/hipped pitched roof prism directly over an arbitrary
    simple or concave polygon (L-shaped, T-shaped, U-shaped, courtyard, or small polygons >= 4 m^2),
    strictly inside fp_poly so it introduces 0 overhang violations, 0 dropped wing ridges,
    0 folded reflex chords, and 0 open/non-manifold edges.
    """
    if (y_ridge - y_eave) < 0.66 or fp_poly is None or fp_poly.is_empty:
        return None
    outer = None
    for simp_tol in (0.14, 0.28, 0.45):
        cand_o = _clean_polygon_2d(fp_poly.simplify(simp_tol, preserve_topology=True), min_area=4.0)
        if cand_o is not None:
            outer = cand_o
            break
    if outer is None:
        outer = _clean_polygon_2d(Polygon(fp_poly.exterior.coords).simplify(0.25, preserve_topology=True), min_area=4.0)
    if outer is None:
        return None

    # Find max inscribed radius via binary search on negative buffer
    lo, hi = 0.0, 4.0
    for _ in range(10):
        mid = 0.5 * (lo + hi)
        b_try = outer.buffer(-mid, join_style="bevel")
        if b_try.is_empty or b_try.area < 0.05:
            hi = mid
        else:
            lo = mid
    d_max = lo
    if d_max < 0.12:
        return None

    try:
        o_pts, o_tris, o_bnd = _triangulate_2d_manifold(outer)
    except Exception:
        return None

    def _qkey(pt: np.ndarray) -> tuple[int, int]:
        return (int(round(float(pt[0]) * 2000.0)), int(round(float(pt[1]) * 2000.0)))

    outer_keys = {_qkey(p) for p in o_pts}
    outer_bnd_edges = set()
    for a, b in o_bnd:
        ka, kb = _qkey(o_pts[a]), _qkey(o_pts[b])
        outer_bnd_edges.add((min(ka, kb), max(ka, kb)))

    x0_b, z0_b = float(outer.bounds[0]), float(outer.bounds[1])

    for frac in (0.68, 0.52, 0.36, 0.22, 0.12):
        d_in = max(0.08, min(2.40, d_max * frac))
        for jstyle in ("mitre", "bevel"):
            cand = outer.buffer(-d_in, join_style=jstyle, mitre_limit=2.0)
            if cand.is_empty:
                continue
            raw_geoms = list(cand.geoms) if isinstance(cand, MultiPolygon) else [cand]
            insets: list[Polygon] = []
            for g in raw_geoms:
                if not isinstance(g, Polygon) or g.is_empty or g.area < 0.06:
                    continue
                gc = _clean_polygon_2d(g.simplify(0.06, preserve_topology=True), min_area=0.05)
                if gc is None:
                    gc = _clean_polygon_2d(g, min_area=0.05)
                if (
                    gc is not None
                    and len(gc.interiors) == 0
                    and outer.contains(gc)
                    and gc.exterior.distance(outer.exterior) >= 0.05
                ):
                    insets.append(gc)
            if not insets:
                continue

            try:
                inset_meshes = [_triangulate_2d_manifold(ins) for ins in insets]
                if len(outer.interiors) == 0:
                    ann_poly = Polygon(outer.exterior.coords, [ins.exterior.coords for ins in insets])
                    ann_meshes = [_triangulate_2d_manifold(ann_poly)]
                else:
                    ann_raw = outer.difference(unary_union(insets))
                    ann_geoms = [
                        g for g in (ann_raw.geoms if hasattr(ann_raw, "geoms") else [ann_raw])
                        if isinstance(g, Polygon) and g.area >= 0.02
                    ]
                    ann_meshes = []
                    for ag in ann_geoms:
                        # Keep exact boundary coordinates where possible; clean only if needed
                        try:
                            ann_meshes.append(_triangulate_2d_manifold(ag))
                        except Exception:
                            agc = _clean_polygon_2d(ag, min_area=0.02)
                            if agc is not None:
                                ann_meshes.append(_triangulate_2d_manifold(agc))
                    if not ann_meshes:
                        continue
            except Exception:
                continue

            inner_keys = {_qkey(p) for i_pts, _, _ in inset_meshes for p in i_pts}
            inner_bnd_edges = set()
            for i_pts, _, i_bnd in inset_meshes:
                for a, b in i_bnd:
                    ka, kb = _qkey(i_pts[a]), _qkey(i_pts[b])
                    inner_bnd_edges.add((min(ka, kb), max(ka, kb)))

            tris_list: list[list[np.ndarray]] = []
            mats_list: list[int] = []
            aos_list: list[list[int]] = []

            for ia, ib, ic in o_tris:
                pa = np.array([o_pts[ia, 0], y_eave, o_pts[ia, 1]], dtype=np.float64)
                pb = np.array([o_pts[ib, 0], y_eave, o_pts[ib, 1]], dtype=np.float64)
                pc = np.array([o_pts[ic, 0], y_eave, o_pts[ic, 1]], dtype=np.float64)
                tris_list.append([pa, pb, pc])
                mats_list.append(mat_trim)
                aos_list.append([165, 165, 165])

            for i_pts, i_tris, _ in inset_meshes:
                for ia, ib, ic in i_tris:
                    pa = np.array([i_pts[ia, 0], y_ridge, i_pts[ia, 1]], dtype=np.float64)
                    pb = np.array([i_pts[ic, 0], y_ridge, i_pts[ic, 1]], dtype=np.float64)
                    pc = np.array([i_pts[ib, 0], y_ridge, i_pts[ib, 1]], dtype=np.float64)
                    tris_list.append([pa, pb, pc])
                    mats_list.append(mat_top)
                    aos_list.append([248, 248, 248])

            for a_pts, a_tris, _ in ann_meshes:
                verts_3d: list[np.ndarray] = []
                verts_ao: list[int] = []
                vkeys = [_qkey(p) for p in a_pts]
                for idx_p, p in enumerate(a_pts):
                    k = vkeys[idx_p]
                    if k in inner_keys:
                        y_v, ao_v = y_ridge, 248
                    elif k in outer_keys:
                        y_v, ao_v = y_eave, 218
                    else:
                        d_v = float(outer.boundary.distance(shapely.geometry.Point(float(p[0]), float(p[1]))))
                        t_v = max(0.0, min(1.0, d_v / max(1e-4, d_in)))
                        y_v = y_eave + (y_ridge - y_eave) * t_v
                        ao_v = int(round(218 + 30 * t_v))
                    verts_3d.append(np.array([float(p[0]), y_v, float(p[1])], dtype=np.float64))
                    verts_ao.append(ao_v)

                cur_tris = [[int(ia), int(ic), int(ib)] for ia, ib, ic in a_tris]
                for _ in range(3):
                    edge_tris: dict[tuple[int, int], list[int]] = defaultdict(list)
                    for ti, (t0, t1, t2) in enumerate(cur_tris):
                        for u, v in ((t0, t1), (t1, t2), (t2, t0)):
                            edge_tris[(min(u, v), max(u, v))].append(ti)
                    split_map: dict[tuple[int, int], int] = {}
                    for (u, v), tlist in edge_tris.items():
                        if len(tlist) != 2 or u >= len(vkeys) or v >= len(vkeys):
                            continue
                        ku, kv = vkeys[u], vkeys[v]
                        ek = (min(ku, kv), max(ku, kv))
                        if (ku in outer_keys and kv in outer_keys and ek not in outer_bnd_edges) or (
                            ku in inner_keys and kv in inner_keys and ek not in inner_bnd_edges
                        ):
                            mx = 0.5 * (verts_3d[u][0] + verts_3d[v][0])
                            mz = 0.5 * (verts_3d[u][2] + verts_3d[v][2])
                            d_m = float(outer.boundary.distance(shapely.geometry.Point(mx, mz)))
                            t_m = max(0.0, min(1.0, d_m / max(1e-4, d_in)))
                            ym = y_eave + (y_ridge - y_eave) * t_m
                            if abs(ym - y_eave) < 0.04:
                                ym = y_eave + 0.06
                            if abs(ym - y_ridge) < 0.04:
                                ym = y_ridge - 0.06
                            mid_idx = len(verts_3d)
                            verts_3d.append(np.array([mx, ym, mz], dtype=np.float64))
                            verts_ao.append(int(round(218 + 30 * t_m)))
                            split_map[(u, v)] = mid_idx
                    if not split_map:
                        break
                    next_tris: list[list[int]] = []
                    for t0, t1, t2 in cur_tris:
                        m01 = split_map.get((min(t0, t1), max(t0, t1)))
                        m12 = split_map.get((min(t1, t2), max(t1, t2)))
                        m20 = split_map.get((min(t2, t0), max(t2, t0)))
                        cnt_m = (m01 is not None) + (m12 is not None) + (m20 is not None)
                        if cnt_m == 0:
                            next_tris.append([t0, t1, t2])
                        elif cnt_m == 1:
                            if m01 is not None:
                                next_tris.extend([[t0, m01, t2], [m01, t1, t2]])
                            elif m12 is not None:
                                next_tris.extend([[t1, m12, t0], [m12, t2, t0]])
                            else:
                                next_tris.extend([[t2, m20, t1], [m20, t0, t1]])
                        elif cnt_m == 2:
                            if m01 is None:
                                next_tris.extend([[t2, m20, m12], [m20, t0, t1], [t1, m12, m20]])
                            elif m12 is None:
                                next_tris.extend([[t0, m01, m20], [m01, t1, t2], [t2, m20, m01]])
                            else:
                                next_tris.extend([[t1, m12, m01], [m12, t2, t0], [t0, m01, m12]])
                        else:
                            next_tris.extend([[t0, m01, m20], [m01, t1, m12], [m20, m12, t2], [m01, m12, m20]])
                    cur_tris = next_tris

                for t0, t1, t2 in cur_tris:
                    tris_list.append([verts_3d[t0], verts_3d[t1], verts_3d[t2]])
                    mats_list.append(mat_top)
                    aos_list.append([verts_ao[t0], verts_ao[t1], verts_ao[t2]])

            tris = np.asarray(tris_list, dtype=np.float64)
            if len(tris) < 6:
                continue
            dir_e: Counter[tuple[tuple[int, int, int], tuple[int, int, int]]] = Counter()
            bad_wt = False
            for t in tris:
                ks = [
                    (int(round(t[k, 0] * 2000.0)), int(round(t[k, 1] * 2000.0)), int(round(t[k, 2] * 2000.0)))
                    for k in range(3)
                ]
                if ks[0] == ks[1] or ks[1] == ks[2] or ks[2] == ks[0]:
                    bad_wt = True
                    break
                dir_e[(ks[0], ks[1])] += 1
                dir_e[(ks[1], ks[2])] += 1
                dir_e[(ks[2], ks[0])] += 1
            if bad_wt or any(cnt != 1 or dir_e.get((v, u), 0) != 1 for (u, v), cnt in dir_e.items()):
                continue

            rp = outer.representative_point()
            ref = np.array([rp.x, y_eave + 0.45 * (y_ridge - y_eave), rp.y], dtype=np.float64)
            sv = float(np.sum(np.einsum("ij,ij->i", tris[:, 0] - ref, np.cross(tris[:, 1] - ref, tris[:, 2] - ref))))
            if sv < 0.0:
                tris = tris[:, [0, 2, 1], :]
                ao = np.asarray(aos_list, dtype=np.uint8)[:, [0, 2, 1]]
            else:
                ao = np.asarray(aos_list, dtype=np.uint8)

            mats = np.asarray(mats_list, dtype=np.uint8)
            uvs = np.stack([tris[:, :, 0] - x0_b, tris[:, :, 2] - z0_b], axis=-1).astype(np.float32)
            return (tris, mats, ao, uvs), ref
    return None


def _build_roof_zones(
    footprints: list[Polygon],
    eave_y: float,
    bldg_center_xz: np.ndarray,
    pal: dict[str, int],
    max_roof_zones: int,
    micro_zone: int,
    objektart: str,
    allow_eave_lift: bool = False,
    lidar_c6_pts: np.ndarray | None = None,
    clip_to_footprint: bool = False,
    auto_gable_min_eave_y: float | None = None,
    out_auto_eave_y: list[float] | None = None,
    out_plane_info: list[tuple[Polygon, float, float]] | None = None,
    out_stepback_volumes: list[tuple[Polygon, float, float]] | None = None,
    plinth_top_y: float | None = None,
) -> list[tuple[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray], tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray], np.ndarray]]:
    """
    Build closed 2-manifold roof zones (0.12m crisp Swiss fascia) directly from raw
    swissSURFACE3D Class-6/1 LiDAR via `_solve_lidar_roof_planes`.
      - Preserves real pitched-roof eaves (0.65m overhang) on pitched roofs and 0m overhang on flat roofs.
      - Emits footprint-clipped solid pal['wall'] gable/attic wedges beneath sloped roofs
        when auto_gable_min_eave_y is supplied, so walls stop cleanly below the roof soffit
        with zero diagonal slabs slicing windows and zero open ridge gaps.
      - Packs all fitted planes cleanly into <= max_roof_zones destructible RoofSegment zones.
      - Returns list of (render_parts, col_parts, centroid_xyz).
    """
    if objektart == "Mauer gross" or max_roof_zones <= 0:
        return []

    roof_mat = pal["roof"]
    roof_trim = _roof_trim_mat(roof_mat)
    roof_thick = 0.12
    out: list[tuple[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray], tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray], np.ndarray]] = []
    fp_raw = unary_union(footprints) if footprints else None
    fp_clip = None
    fp_eave_clip = None
    if fp_raw is not None and not fp_raw.is_empty:
        fp_inset = fp_raw.buffer(-0.02)
        fp_clip = fp_inset if (fp_inset is not None and not fp_inset.is_empty and fp_inset.area >= fp_raw.area * 0.75) else fp_raw
        fp_eave_clip = fp_clip.buffer(0.32, join_style="bevel")
    fp_total_area = float(sum(p.area for p in footprints)) if footprints else 0.0
    use_lidar = (
        lidar_c6_pts is not None
        and len(lidar_c6_pts) >= 8
        and fp_total_area > 1.0
    )

    min_y_floor = (float(plinth_top_y) + 1.0) if plinth_top_y is not None else (
        float(auto_gable_min_eave_y) - 0.5 if auto_gable_min_eave_y is not None else float(eave_y) - 3.0
    )
    planes: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, Polygon]] = (
        _solve_lidar_roof_planes(
            lidar_c6_pts,
            fp_clip,
            fp_eave_clip,
            min_y_floor=min_y_floor,
            clip_to_footprint=clip_to_footprint,
            max_planes=48 if micro_zone in (MICRO_FORTRESS, MICRO_OLD_TOWN, MICRO_CIVIC) else 32,
        )
        if use_lidar
        else []
    )

    if planes:
        # Sort by area descending, and build closed watertight prisms for ALL fitted planes
        planes.sort(key=lambda item: item[4].area, reverse=True)
        # Keep generous plane count on complex multi-wing Old Town/Civic roofs so slopes never drop
        # and expose bare concrete FloorSlabs beneath.
        max_total_planes = 96 if (micro_zone in (MICRO_FORTRESS, MICRO_OLD_TOWN, MICRO_CIVIC)) else 48
        if len(planes) > max_total_planes:
            planes = planes[:max_total_planes]

        # Single-authority eave height: pick the HIGHEST roof cluster covering >= 20% of total roof
        # area (and >= 6.0 m^2) so lower annexes/porches never pull the main building walls down and
        # leave upper roofs floating in mid-air.
        eave_target_y = float(eave_y)
        if auto_gable_min_eave_y is not None and not allow_eave_lift:
            p_stats: list[tuple[float, float]] = []
            for _o, _u, _v, _n, _p in planes:
                if _p.area < 4.0:
                    continue
                _pp = np.array(_p.exterior.coords)
                _ys = _o[1] + _pp[:, 0] * _u[1] + _pp[:, 1] * _v[1]
                _sof = float(_ys.min()) - roof_thick
                if _sof >= auto_gable_min_eave_y - 0.15:
                    p_stats.append((_sof, float(_p.area)))
            if p_stats:
                total_p_area = sum(a for _, a in p_stats)
                p_stats.sort(key=lambda x: x[0])
                clusters: list[list[tuple[float, float]]] = [[p_stats[0]]]
                for _sof, _ar in p_stats[1:]:
                    if _sof - clusters[-1][-1][0] <= 1.25:
                        clusters[-1].append((_sof, _ar))
                    else:
                        clusters.append([(_sof, _ar)])
                sub_clusters = [cl for cl in clusters if sum(a for _, a in cl) >= max(6.0, 0.20 * total_p_area)]
                best_cl = sub_clusters[-1] if sub_clusters else max(clusters, key=lambda cl: (sum(a for _, a in cl), cl[0][0]))
                cand_eave = max(float(auto_gable_min_eave_y), float(best_cl[0][0]))
                eave_target_y = cand_eave
            if out_auto_eave_y is not None:
                out_auto_eave_y.append(eave_target_y)

        # Precompute plane XZ polygons + heights so upper cupolas/dormers can seat onto the roof
        # directly beneath them instead of floating with empty sky underneath.
        pre_plane_bounds: list[tuple[Polygon | None, float, float]] = []
        for _o, _u, _v, _n, _p in planes:
            _e2 = np.array(_p.exterior.coords)
            _xz = _o[None, :] + _e2[:, 0:1] * _u[None, :] + _e2[:, 1:2] * _v[None, :]
            _ys = _xz[:, 1]
            _pxz = Polygon(_xz[:, [0, 2]])
            if not _pxz.is_valid:
                _pxz = _pxz.buffer(0)
            pre_plane_bounds.append((_pxz if (not _pxz.is_empty and _pxz.area > 0.1) else None, float(_ys.min()) - roof_thick, float(_ys.max())))

        wedge_fp_clip = None
        if auto_gable_min_eave_y is not None and fp_clip is not None and not fp_clip.is_empty:
            _wfi = _clean_polygon_2d(fp_clip.buffer(-0.08, join_style="bevel"), min_area=0.20)
            wedge_fp_clip = _wfi

        # Pass 1: determine seated wedge_y_base (>= 92% lower-roof coverage) and surviving stepback clusters
        plane_plans: list[dict] = []
        local_sb_items: list[tuple[Polygon, float, float]] = []
        for p_idx_cur, (origin, u_axis, v_axis, n_axis, poly) in enumerate(planes):
            pts_p = np.array(poly.exterior.coords)
            ys_p = origin[1] + pts_p[:, 0] * u_axis[1] + pts_p[:, 1] * v_axis[1]
            y_p_min = float(ys_p.min())
            y_p_max = float(ys_p.max())
            is_hero_gable = allow_eave_lift and (y_p_max - y_p_min > 0.35)
            pxz_cur = pre_plane_bounds[p_idx_cur][0]
            plane_soffit_min = y_p_min - roof_thick
            is_above_eave = (plane_soffit_min > eave_target_y + 0.35)
            wedge_y_base = eave_target_y - 0.04
            seated_on_lower_roof = False

            if (
                not is_hero_gable
                and fp_clip is not None
                and auto_gable_min_eave_y is not None
                and pxz_cur is not None
                and ((y_p_max - y_p_min) > 0.25 or is_above_eave)
                and abs(n_axis[1]) > 0.18
            ):
                if is_above_eave:
                    under_polys: list = []
                    under_min_ys: list[float] = []
                    for o_idx, (o_pxz, o_sof, o_top) in enumerate(pre_plane_bounds):
                        if o_idx == p_idx_cur or o_pxz is None or o_sof >= plane_soffit_min - 0.15 or o_top < plane_soffit_min - 1.50:
                            continue
                        inter_u = pxz_cur.intersection(o_pxz)
                        if inter_u.area <= 0.2:
                            continue
                        o_orig, _, _, o_n, _ = planes[o_idx]
                        if abs(o_n[1]) <= 0.18:
                            continue
                        v_xz = _geom_vertices_xz(inter_u)
                        if len(v_xz) == 0:
                            continue
                        y_u = o_orig[1] - (o_n[0] * (v_xz[:, 0] - o_orig[0]) + o_n[2] * (v_xz[:, 1] - o_orig[2])) / o_n[1]
                        y_u = np.clip(y_u, o_sof + roof_thick, o_top)
                        u_min_y = float(y_u.min())
                        if plane_soffit_min - u_min_y <= 1.50:
                            under_polys.append(inter_u)
                            under_min_ys.append(u_min_y)
                    cov_under = float(unary_union(under_polys).area) if under_polys else 0.0
                    if under_polys and cov_under >= 0.92 * float(pxz_cur.area):
                        best_under_y = min(under_min_ys)
                        wedge_y_base = max(eave_target_y - 0.04, min(plane_soffit_min - 0.04, best_under_y - 0.12))
                        seated_on_lower_roof = True
                    else:
                        wedge_y_base = eave_target_y - 0.04
                elif plane_soffit_min >= eave_target_y - 0.35:
                    wedge_y_base = min(eave_target_y, plane_soffit_min) - 0.04
                    seated_on_lower_roof = True
                else:
                    wedge_floor = (float(plinth_top_y) - 0.04) if plinth_top_y is not None else (auto_gable_min_eave_y - 0.04)
                    wedge_y_base = max(wedge_floor, plane_soffit_min - 0.04)
                    seated_on_lower_roof = True

                if is_above_eave and not seated_on_lower_roof and out_stepback_volumes is not None:
                    inter_sb = pxz_cur.intersection(fp_clip)
                    sb_geoms = [g for g in (inter_sb.geoms if hasattr(inter_sb, "geoms") else [inter_sb]) if isinstance(g, Polygon)]
                    for sbg in sb_geoms:
                        sbc = _clean_polygon_2d(sbg, min_area=0.40)
                        if sbc is None or sbc.area < 6.0:
                            continue
                        sb_h = y_p_min - wedge_y_base
                        if sb_h >= 2.2:
                            out_stepback_volumes.append((sbc, float(wedge_y_base), float(y_p_min)))
                            local_sb_items.append((sbc, float(wedge_y_base), float(y_p_min)))

            plane_plans.append({
                "origin": origin, "u_axis": u_axis, "v_axis": v_axis, "n_axis": n_axis, "poly": poly,
                "y_p_min": y_p_min, "y_p_max": y_p_max, "is_hero_gable": is_hero_gable,
                "is_above_eave": is_above_eave, "wedge_y_base": wedge_y_base,
                "seated_on_lower_roof": seated_on_lower_roof, "pxz_pre": pxz_cur,
            })

        surviving_sb_clusters: list[tuple[Polygon | MultiPolygon, float, float]] = []
        if local_sb_items:
            sb_cl_raw: list[tuple[list[Polygon], float, float]] = []
            for sbc, sb_yb, sb_yt in local_sb_items:
                placed = False
                for cl in sb_cl_raw:
                    if abs(sb_yb - cl[1]) <= 0.60 and abs(sb_yt - cl[2]) <= 0.60:
                        cl[0].append(sbc)
                        placed = True
                        break
                if not placed:
                    sb_cl_raw.append(([sbc], sb_yb, sb_yt))
            for cl_polys, sb_yb, sb_yt in sb_cl_raw:
                opened = _open_stepback_polygons(unary_union(cl_polys), min_area=8.0)
                if opened:
                    surviving_sb_clusters.append((unary_union(opened), sb_yb, sb_yt))

        # Pass 2: build roof slabs + strictly-seated wedges (zero floating collars/pimples)
        plane_entries: list[tuple[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray], tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray], np.ndarray]] = []
        selected_xz_polys: list[Polygon] = []
        for plan in plane_plans:
            origin = plan["origin"]
            u_axis = plan["u_axis"]
            v_axis = plan["v_axis"]
            n_axis = plan["n_axis"]
            poly = plan["poly"]
            y_p_min = plan["y_p_min"]
            y_p_max = plan["y_p_max"]
            is_hero_gable = plan["is_hero_gable"]
            is_above_eave = plan["is_above_eave"]
            wedge_y_base = plan["wedge_y_base"]
            seated_on_lower_roof = plan["seated_on_lower_roof"]
            pxz_pre = plan["pxz_pre"]

            matching_sb_union = None
            is_tall_stepback = (
                not is_hero_gable
                and fp_clip is not None
                and auto_gable_min_eave_y is not None
                and is_above_eave
                and not seated_on_lower_roof
                and (y_p_min - wedge_y_base) >= 2.2
            )
            if is_tall_stepback and out_stepback_volumes is not None:
                for sb_u, sb_yb, sb_yt in surviving_sb_clusters:
                    if abs(wedge_y_base - sb_yb) <= 0.60 and abs(y_p_min - sb_yt) <= 0.60:
                        if pxz_pre is not None and pxz_pre.intersects(sb_u.buffer(0.65, join_style="bevel")):
                            matching_sb_union = sb_u
                            break
                if matching_sb_union is None:
                    # Unsupported < 8 m^2 or < 1.8 m thin stepback pimple: drop instead of floating in mid-air
                    continue
                if pxz_pre is not None and pxz_pre.intersection(matching_sb_union.buffer(0.65, join_style="bevel")).area < 0.40:
                    continue

            # Skip isolated steep sliver fins instead of extruding standalone triangular spikes
            if (
                len(planes) > 1
                and (y_p_max - y_p_min) > 2.2
                and pxz_pre is not None
                and (
                    pxz_pre.area < 1.5
                    or (pxz_pre.area < 4.0 and (2.0 * float(pxz_pre.area) / max(1e-6, float(pxz_pre.length))) < 0.42)
                )
            ):
                continue

            if fp_clip is not None and pxz_pre is not None:
                strict_roof_clip = fp_clip if clip_to_footprint else fp_clip.buffer(0.45, join_style="bevel")
                if pxz_pre.difference(strict_roof_clip).area > 0.01 and abs(float(n_axis[1])) > 1e-6:
                    clipped_xz = _clean_polygon_2d(pxz_pre.intersection(strict_roof_clip), min_area=0.40)
                    if clipped_xz is None:
                        continue
                    def _xz_ring_to_uv(ring_coords) -> list[tuple[float, float]]:
                        arr = np.asarray(ring_coords, dtype=np.float64)
                        ys_c = origin[1] - (n_axis[0] * (arr[:, 0] - origin[0]) + n_axis[2] * (arr[:, 1] - origin[2])) / n_axis[1]
                        rel_c = np.column_stack([arr[:, 0] - origin[0], ys_c - origin[1], arr[:, 1] - origin[2]])
                        return [(float(r @ u_axis), float(r @ v_axis)) for r in rel_c]
                    uv_clipped = _clean_polygon_2d(
                        Polygon(_xz_ring_to_uv(clipped_xz.exterior.coords), [_xz_ring_to_uv(r.coords) for r in clipped_xz.interiors]),
                        min_area=0.40,
                    )
                    if uv_clipped is None:
                        continue
                    poly = uv_clipped
                    pts_p_new = np.array(poly.exterior.coords)
                    ys_p_new = origin[1] + pts_p_new[:, 0] * u_axis[1] + pts_p_new[:, 1] * v_axis[1]
                    y_p_min = float(ys_p_new.min())
                    y_p_max = float(ys_p_new.max())
                    c_weff = 2.0 * float(clipped_xz.area) / max(1e-6, float(clipped_xz.length))
                    if len(planes) > 1 and (y_p_max - y_p_min) > 2.0 and (
                        clipped_xz.area < 2.2 or (clipped_xz.area < 8.5 and c_weff < 0.72)
                    ):
                        continue

            if len(planes) > 1 and (y_p_max - y_p_min) > 2.0 and pxz_pre is not None:
                pre_weff = 2.0 * float(pxz_pre.area) / max(1e-6, float(pxz_pre.length))
                if pxz_pre.area < 2.2 or (pxz_pre.area < 8.5 and pre_weff < 0.72):
                    continue

            if is_hero_gable:
                y_gable_base = eave_y - 0.12
                parts = _extrude_roof_to_flat_base_prism(
                    origin, u_axis, v_axis, n_axis, poly, y_gable_base,
                    mat_top=roof_mat, mat_bot=roof_trim, mat_gable=pal["wall"], mat_eave=roof_trim,
                )
            else:
                parts = extrude_2d_poly_prism(
                    origin, u_axis, v_axis, n_axis, poly,
                    -roof_thick, 0.0,
                    mat_top=roof_mat, mat_bot=roof_trim, mat_side=roof_trim,
                    ao_top=245, ao_bot=165, ao_side=200,
                )
                # Guard against rare figure-8 pinch vertices in seed polygons collapsing under int16 quant
                # (including large >150m footprints like bid=2824). Only erodes if an actual non-manifold/open edge occurs.
                if len(parts[0]) > 0:
                    fp_b = fp_clip.bounds if fp_clip is not None else (-50.0, -50.0, 50.0, 50.0)
                    fp_span = max(float(fp_b[2] - fp_b[0]), float(fp_b[3] - fp_b[1]), 1.0)
                    q_scale_chk = min(250.0, 28000.0 / fp_span)
                    for er_dist in (-0.025, -0.05, -0.08):
                        q_chk = np.round(parts[0].reshape(-1, 3) * q_scale_chk).astype(np.int64)
                        _, _u_idx, _u_inv = np.unique(
                            np.ascontiguousarray(q_chk).view(np.dtype((np.void, 24))).ravel(),
                            return_index=True, return_inverse=True,
                        )
                        po_c, pnm_c, pd_c = check_mesh_watertight(q_chk[_u_idx], _u_inv)
                        if not (po_c or pnm_c or pd_c):
                            break
                        p_er = _clean_polygon_2d(poly.buffer(er_dist, join_style="bevel"), min_area=0.35)
                        if p_er is not None:
                            poly = p_er
                            parts = extrude_2d_poly_prism(
                                origin, u_axis, v_axis, n_axis, poly,
                                -roof_thick, 0.0,
                                mat_top=roof_mat, mat_bot=roof_trim, mat_side=roof_trim,
                                ao_top=245, ao_bot=165, ao_side=200,
                            )
            rp = poly.representative_point()
            c3 = origin + rp.x * u_axis + rp.y * v_axis
            ext2 = np.array(poly.exterior.coords)
            xz_e = origin[None, :] + ext2[:, 0:1] * u_axis[None, :] + ext2[:, 1:2] * v_axis[None, :]
            pxz = Polygon(xz_e[:, [0, 2]])
            if not pxz.is_valid:
                pxz = pxz.buffer(0)
            if not pxz.is_empty and pxz.area > 0.1:
                selected_xz_polys.append(pxz)
                plane_soffit_min = y_p_min - roof_thick
                if out_plane_info is not None:
                    out_plane_info.append((pxz, plane_soffit_min, y_p_max))

                if (
                    not is_hero_gable
                    and fp_clip is not None
                    and auto_gable_min_eave_y is not None
                    and ((y_p_max - y_p_min) > 0.25 or (is_above_eave and not (n_axis[1] >= 0.985 and (y_p_min - wedge_y_base) < 0.65)))
                    and abs(n_axis[1]) > 0.18
                    and wedge_fp_clip is not None
                ):
                    inter_w = pxz.intersection(wedge_fp_clip)
                    w_geoms = [g for g in (inter_w.geoms if hasattr(inter_w, "geoms") else [inter_w]) if isinstance(g, Polygon)]
                    wedge_parts_list: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = []
                    origin_w = origin - np.array([0.0, 0.06, 0.0], dtype=np.float64)
                    for wg in w_geoms:
                        wc = _clean_polygon_2d(wg, min_area=0.40)
                        if wc is None:
                            continue
                        if is_tall_stepback:
                            # Bug B fix: never emit a floating collar at y_p_min - 0.12 unless seated
                            # directly on an actually-emitted 5b-iii stepback WallBay AND genuinely pitched!
                            if matching_sb_union is None or (y_p_max - y_p_min) <= 0.35:
                                continue
                            wc_sb = _clean_polygon_2d(wc.intersection(matching_sb_union), min_area=0.40)
                            if wc_sb is None:
                                continue
                            wc = wc_sb
                        w_xz = np.asarray(wc.exterior.coords, dtype=np.float64)
                        w_ys = origin_w[1] - (n_axis[0] * (w_xz[:, 0] - origin_w[0]) + n_axis[2] * (w_xz[:, 1] - origin_w[2])) / n_axis[1]
                        if is_tall_stepback:
                            if float(w_ys.max()) - float(w_ys.min()) <= 0.35:
                                continue
                            wedge_y_base_use = min(float(w_ys.min()), y_p_min) - 0.12
                            if float(w_ys.min()) - wedge_y_base_use > 0.35:
                                continue
                        else:
                            wedge_floor_u = (float(plinth_top_y) - 0.04) if plinth_top_y is not None else (wedge_y_base - 0.12)
                            if float(w_ys.min()) <= wedge_y_base + 0.08:
                                wedge_y_base_use = max(wedge_floor_u, float(w_ys.min()) - 0.12)
                            elif len(planes) > 1 and wc.area < 10.0 and float(w_ys.max()) - wedge_y_base > 3.5 and float(w_ys.min()) > wedge_y_base + 1.2:
                                wedge_y_base_use = max(wedge_y_base, float(w_ys.min()) - 0.85)
                            else:
                                wedge_y_base_use = wedge_y_base
                        if float(w_ys.max()) - wedge_y_base_use < 0.24:
                            continue
                        wc_weff = 2.0 * float(wc.area) / max(1e-6, float(wc.length))
                        if wc.area < 2.5 and wc_weff < 0.35 and (float(w_ys.max()) - wedge_y_base_use) > 2.0:
                            continue
                        w_rel = np.column_stack([w_xz[:, 0] - origin_w[0], w_ys - origin_w[1], w_xz[:, 1] - origin_w[2]])
                        w_uv = _clean_polygon_2d(Polygon([(float(r @ u_axis), float(r @ v_axis)) for r in w_rel]), min_area=0.15)
                        if w_uv is None:
                            continue
                        def _is_wedge_watertight(cand_wp) -> bool:
                            if len(cand_wp[0]) == 0:
                                return False
                            qw = np.round(cand_wp[0].reshape(-1, 3) * 250.0).astype(np.int64)
                            _, _wi, _wn = np.unique(
                                np.ascontiguousarray(qw).view(np.dtype((np.void, 24))).ravel(),
                                return_index=True, return_inverse=True,
                            )
                            wo, wnm, wd = check_mesh_watertight(qw[_wi], _wn)
                            if wo or wnm or wd:
                                return False
                            wf32 = np.ascontiguousarray(cand_wp[0].reshape(-1, 3), dtype="<f4")
                            _, _wfi, _wfn = np.unique(
                                wf32.view(np.dtype((np.void, 12))).ravel(),
                                return_index=True, return_inverse=True,
                            )
                            wfo, wfnm, wfd = check_mesh_watertight(
                                np.round(wf32[_wfi].astype(np.float64) * 10000.0).astype(np.int64), _wfn
                            )
                            return not (wfo or wfnm or wfd)

                        wp = _extrude_roof_to_flat_base_prism(
                            origin_w, u_axis, v_axis, n_axis, w_uv, wedge_y_base_use,
                            mat_top=roof_trim, mat_bot=roof_trim, mat_gable=pal["wall"], mat_eave=roof_trim,
                        )
                        if _is_wedge_watertight(wp):
                            wedge_parts_list.append(wp)
                        else:
                            # Never silently discard a failed sloped wedge (which leaves a 0.12m floating slab):
                            # fall back to a clean watertight simplified/clamped prism.
                            fb_added = False
                            for fb_uv in (
                                _clean_polygon_2d(w_uv.simplify(0.15, preserve_topology=True), min_area=0.35),
                                _clean_polygon_2d(w_uv.buffer(-0.02, join_style="bevel"), min_area=0.35),
                            ):
                                if fb_uv is None:
                                    continue
                                wp_fb = _extrude_roof_to_flat_base_prism(
                                    origin_w, u_axis, v_axis, n_axis, fb_uv, wedge_y_base_use,
                                    mat_top=roof_trim, mat_bot=roof_trim, mat_gable=pal["wall"], mat_eave=roof_trim,
                                )
                                if _is_wedge_watertight(wp_fb):
                                    wedge_parts_list.append(wp_fb)
                                    fb_added = True
                                    break
                            if not fb_added:
                                y_clamp_top = max(wedge_y_base_use + 0.24, float(np.percentile(w_ys, 25)))
                                h_u = np.array([1.0, 0.0, 0.0], dtype=np.float64)
                                h_v = np.array([0.0, 0.0, -1.0], dtype=np.float64)
                                h_n = np.array([0.0, 1.0, 0.0], dtype=np.float64)
                                h_poly = _clean_polygon_2d(wc.simplify(0.25, preserve_topology=True), min_area=0.35) or wc
                                h_pts = np.asarray(h_poly.exterior.coords, dtype=np.float64)
                                h_uv = _clean_polygon_2d(Polygon([(float(x), float(-z)) for x, z in h_pts]), min_area=0.35)
                                if h_uv is not None:
                                    wp_prism = extrude_2d_poly_prism(
                                        np.array([0.0, wedge_y_base_use, 0.0], dtype=np.float64),
                                        h_u, h_v, h_n, h_uv, 0.0, y_clamp_top - wedge_y_base_use,
                                        mat_top=roof_trim, mat_bot=roof_trim, mat_side=pal["wall"],
                                    )
                                    if _is_wedge_watertight(wp_prism):
                                        wedge_parts_list.append(wp_prism)
                    if wedge_parts_list:
                        parts = _separate_and_concat_solid_parts([parts] + wedge_parts_list)
            e_area = float(pxz.area) if (not pxz.is_empty) else float(poly.area)
            e_perim = float(pxz.length) if (not pxz.is_empty) else float(poly.length)
            e_weff = 2.0 * e_area / max(1e-6, e_perim)
            plane_entries.append((parts, parts, c3, e_area, e_weff))

        # Merge tiny/sliver plane entries into their nearest major plane before zone packing
        # so no standalone thin triangular fin becomes its own isolated RoofSegment zone.
        if len(plane_entries) > 1:
            major_idxs = [
                idx_m for idx_m, (_, _, _, ma, mw) in enumerate(plane_entries)
                if ma >= 10.0 and mw >= 1.25
            ]
            if not major_idxs:
                major_idxs = [max(range(len(plane_entries)), key=lambda idx_m: plane_entries[idx_m][3])]
            if len(major_idxs) < len(plane_entries):
                grouped_parts: dict[int, list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]]] = {
                    mi: [plane_entries[mi][0]] for mi in major_idxs
                }
                grouped_c3s: dict[int, list[np.ndarray]] = {
                    mi: [plane_entries[mi][2]] for mi in major_idxs
                }
                for idx_s, (ps_r, _, sc3, sa, sw) in enumerate(plane_entries):
                    if idx_s in grouped_parts:
                        continue
                    best_mi = min(
                        major_idxs,
                        key=lambda mi: float(np.hypot(sc3[0] - plane_entries[mi][2][0], sc3[2] - plane_entries[mi][2][2])),
                    )
                    grouped_parts[best_mi].append(ps_r)
                    grouped_c3s[best_mi].append(sc3)
                merged_entries: list[tuple[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray], tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray], np.ndarray]] = []
                for mi in major_idxs:
                    mp = _separate_and_concat_solid_parts(grouped_parts[mi]) if len(grouped_parts[mi]) > 1 else grouped_parts[mi][0]
                    mc = np.mean(np.vstack(grouped_c3s[mi]), axis=0)
                    merged_entries.append((mp, mp, mc))
                plane_entries_final = merged_entries
            else:
                plane_entries_final = [(pr, pc, c3) for pr, pc, c3, _, _ in plane_entries]
        else:
            plane_entries_final = [(pr, pc, c3) for pr, pc, c3, _, _ in plane_entries]

        # Pack all fitted planes into <= max_roof_zones destructible zones (zero dropped slopes!)
        if not plane_entries_final:
            pass
        elif len(plane_entries_final) <= max_roof_zones:
            out.extend(plane_entries_final)
        else:
            # Group spatially along principal XZ axis so each destructible roof zone stays coherent
            ctrs = np.vstack([e[2] for e in plane_entries_final])
            dx = float(ctrs[:, 0].max() - ctrs[:, 0].min())
            dz = float(ctrs[:, 2].max() - ctrs[:, 2].min())
            sort_axis = 0 if dx >= dz else 2
            ordered = sorted(plane_entries_final, key=lambda e: float(e[2][sort_axis]))
            buckets_out: list[list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]]] = [[] for _ in range(max_roof_zones)]
            bucket_c3s: list[list[np.ndarray]] = [[] for _ in range(max_roof_zones)]
            for idx_e, (p_r, _, c3) in enumerate(ordered):
                bi = min(max_roof_zones - 1, (idx_e * max_roof_zones) // len(ordered))
                buckets_out[bi].append(p_r)
                bucket_c3s[bi].append(c3)
            for bi in range(max_roof_zones):
                if not buckets_out[bi]:
                    continue
                merged_parts = _separate_and_concat_solid_parts(buckets_out[bi])
                mc3 = np.mean(np.vstack(bucket_c3s[bi]), axis=0)
                out.append((merged_parts, merged_parts, mc3))

        cov_area = float(unary_union(selected_xz_polys).area) if selected_xz_polys else 0.0
        need_hero_margin_cap = bool(allow_eave_lift and fp_clip is not None and fp_total_area > 1.0 and cov_area < 0.88 * fp_total_area)
        # NEVER overwrite real pitched roof geometry with a flat eave_y slab!
        need_base_cap = False
    else:
        need_hero_margin_cap = False
        need_base_cap = False
        selected_xz_polys = []

    if need_hero_margin_cap and fp_clip is not None:
        cov_u = unary_union(selected_xz_polys).buffer(0.04) if selected_xz_polys else None
        uncov_raw = fp_clip.difference(cov_u) if (cov_u is not None and not cov_u.is_empty) else fp_clip
        uncov_geoms = list(uncov_raw.geoms) if hasattr(uncov_raw, "geoms") else [uncov_raw]
        uncov_polys = []
        for ug in uncov_geoms:
            if isinstance(ug, Polygon):
                uc = _clean_polygon_2d(ug, min_area=3.0)
                if uc is not None:
                    uncov_polys.append(uc)
        uncov_polys.sort(key=lambda p: p.area, reverse=True)
        if uncov_polys:
            cap_slots = max(1, min(3, max_roof_zones))
            if len(out) + min(cap_slots, len(uncov_polys)) > max_roof_zones:
                out = out[: max(0, max_roof_zones - min(cap_slots, len(uncov_polys)))]
            origin_c = np.array([0.0, eave_y - 0.04, 0.0], dtype=np.float64)
            u_c = np.array([1.0, 0.0, 0.0], dtype=np.float64)
            v_c = np.array([0.0, 0.0, -1.0], dtype=np.float64)
            n_c = np.array([0.0, 1.0, 0.0], dtype=np.float64)
            for upoly in uncov_polys[: max(0, max_roof_zones - len(out))]:
                ext = [(x, -z) for x, z in upoly.exterior.coords]
                holes = [[(x, -z) for x, z in h.coords] for h in upoly.interiors]
                uv_poly = Polygon(ext, holes)
                parts = extrude_2d_poly_prism(
                    origin_c, u_c, v_c, n_c, uv_poly,
                    0.0, roof_thick,
                    mat_top=roof_mat, mat_bot=roof_trim, mat_side=roof_trim,
                    ao_top=240, ao_bot=175, ao_side=205,
                )
                rp = upoly.representative_point()
                c3 = np.array([rp.x, eave_y + roof_thick * 0.4, rp.y], dtype=np.float64)
                out.append((parts, parts, c3))

    if (not out or need_base_cap) and footprints:
        # Flat roof slab cap over footprints (use LiDAR Class 6 median height if available!)
        cap_top_y = eave_y + roof_thick
        if lidar_c6_pts is not None and len(lidar_c6_pts) >= 8:
            c6_med_y = float(np.median(lidar_c6_pts[:, 1]))
            cap_top_y = max(eave_y + 0.12, min(c6_med_y, eave_y + roof_thick + 0.15))
        origin = np.array([0.0, cap_top_y - roof_thick, 0.0], dtype=np.float64)
        u_axis = np.array([1.0, 0.0, 0.0], dtype=np.float64)
        v_axis = np.array([0.0, 0.0, -1.0], dtype=np.float64)
        n_axis = np.array([0.0, 1.0, 0.0], dtype=np.float64)
        cap_fps = footprints[:1] if need_base_cap else footprints[:max_roof_zones]
        for fp in cap_fps:
            fp_in = fp.buffer(-0.02)
            fp_use = _clean_polygon_2d(fp_in if (fp_in is not None and not fp_in.is_empty and fp_in.area >= fp.area * 0.75) else fp, min_area=0.5) or fp
            ext = [(x, -z) for x, z in fp_use.exterior.coords]
            holes = [[(x, -z) for x, z in h.coords] for h in fp_use.interiors]
            uv_poly = Polygon(ext, holes)
            parts = extrude_2d_poly_prism(
                origin, u_axis, v_axis, n_axis, uv_poly,
                0.0, roof_thick,
                mat_top=roof_mat, mat_bot=roof_trim, mat_side=roof_trim,
                ao_top=240, ao_bot=175, ao_side=205,
            )
            rp = fp.representative_point()
            c3 = np.array([rp.x, cap_top_y - roof_thick * 0.5, rp.y], dtype=np.float64)
            out.append((parts, parts, c3))

    # Upgrade flat-topped hillside/OldTown/Suburban buildings (<= 3600 m^2) to varied
    # Valais pitched roofs while staying strictly below raw_max_y + 0.55m (--verify-rcga).
    is_pitched_heritage_zone = micro_zone in (MICRO_CLAVAU, MICRO_OLD_TOWN)
    is_hillside_hip_candidate = (
        is_pitched_heritage_zone
        or micro_zone == MICRO_SUBURBAN
        or (micro_zone == MICRO_VISSIGEN and eave_y >= 24.0)
    )
    ok_obj = (
        objektart == "Gebaeude Einzelhaus"
        or (is_pitched_heritage_zone and objektart in ("Offenes Gebaeude", "Flugdach"))
    )
    eff_min_eave_guard = (
        float(auto_gable_min_eave_y)
        if auto_gable_min_eave_y is not None
        else (float(plinth_top_y) + 0.65 if (is_pitched_heritage_zone and plinth_top_y is not None) else None)
    )
    if (
        out
        and is_hillside_hip_candidate
        and ok_obj
        and eff_min_eave_guard is not None
        and fp_clip is not None
        and not fp_clip.is_empty
        and 10.0 <= fp_clip.area <= 3600.0
    ):
        ys_all = [r[0][0][:, :, 1] for r in out if len(r[0][0]) > 0]
        if ys_all:
            cur_min_y = min(float(a.min()) for a in ys_all)
            cur_max_y = max(float(a.max()) for a in ys_all)
            all_individually_flat = all(float(a.max() - a.min()) < 0.65 for a in ys_all)
            has_multi_tier_stepback = bool(out_stepback_volumes) and (cur_max_y - cur_min_y) >= 1.35
            if (cur_max_y - cur_min_y) < 0.68 or (is_pitched_heritage_zone and all_individually_flat and not has_multi_tier_stepback):
                mrr = fp_clip.minimum_rotated_rectangle
                if isinstance(mrr, Polygon) and mrr.area > 1.0:
                    mrr_coords = list(mrr.exterior.coords)[:-1]
                    if len(mrr_coords) == 4:
                        e_a = math.hypot(mrr_coords[1][0] - mrr_coords[0][0], mrr_coords[1][1] - mrr_coords[0][1])
                        e_b = math.hypot(mrr_coords[2][0] - mrr_coords[1][0], mrr_coords[2][1] - mrr_coords[1][1])
                        short_w = min(e_a, e_b)
                        # Deterministic slope variation across Valais archetypes (shallow 0.30 .. steep 0.46)
                        slope_seed = abs(int(round(bldg_center_xz[0] * 17.0 + bldg_center_xz[1] * 31.0))) % 4
                        slope_k = (0.30, 0.36, 0.41, 0.46)[slope_seed]
                        y_ridge = cur_max_y + 0.45
                        desired_rise = min(2.65, max(0.95, slope_k * (0.5 * short_w)))
                        min_eave_floor = (
                            min(eff_min_eave_guard, float(plinth_top_y) + 0.55)
                            if plinth_top_y is not None
                            else eff_min_eave_guard
                        )
                        y_eave = max(min_eave_floor, y_ridge - desired_rise)
                        if (y_ridge - y_eave) >= 0.70:
                            hip_mat = PAL_ROOF_LAUZES if roof_mat == PAL_ROOF_INDUSTRIAL else roof_mat
                            hip_res = None
                            ov_m = 0.0 if clip_to_footprint else 0.22
                            if (
                                (fp_clip.area / mrr.area) >= 0.96
                                and fp_clip.area <= 420.0
                                and mrr.difference(fp_clip.buffer(0.20, join_style="bevel")).area <= 0.05
                            ):
                                hip_res = _build_valais_hipped_roof_prism(
                                    mrr, y_eave, y_ridge, hip_mat, _roof_trim_mat(hip_mat), eave_overhang_m=ov_m
                                )
                            if hip_res is None:
                                hip_res = _build_valais_poly_pitched_roof_prism(
                                    fp_clip, y_eave, y_ridge, hip_mat, _roof_trim_mat(hip_mat)
                                )
                            if hip_res is not None:
                                hip_parts, hip_c3 = hip_res
                                out = [(hip_parts, hip_parts, hip_c3)]
                                if out_auto_eave_y is not None:
                                    out_auto_eave_y[:] = [y_eave]
                                if out_plane_info is not None:
                                    out_plane_info.clear()
                                if out_stepback_volumes is not None:
                                    out_stepback_volumes.clear()

    return out


def _build_roof_skylight_ridge_prism(
    center_xz: np.ndarray,
    u_axis: np.ndarray,
    v_axis: np.ndarray,
    y_bot: float,
    y_top: float,
    half_len: float,
    half_wid: float,
    mat_glass: int,
    mat_frame: int,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """
    Closed 6-vertex, 8-triangle pitched gable skylight ridge monitor in right-handed
    (u_axis, v_axis, +Y) frame (cross(u_axis, v_axis) == +Y). Outward-wound 2-manifold.
    """
    c = np.array([float(center_xz[0]), 0.0, float(center_xz[1])], dtype=np.float64)
    n_up = np.array([0.0, 1.0, 0.0], dtype=np.float64)
    a0 = c - half_len * u_axis - half_wid * v_axis + y_bot * n_up
    b0 = c - half_len * u_axis + half_wid * v_axis + y_bot * n_up
    r0 = c - half_len * u_axis + y_top * n_up
    a1 = c + half_len * u_axis - half_wid * v_axis + y_bot * n_up
    b1 = c + half_len * u_axis + half_wid * v_axis + y_bot * n_up
    r1 = c + half_len * u_axis + y_top * n_up

    tris = np.array([
        [a0, b0, b1], [a0, b1, a1],  # -Y bottom
        [a0, a1, r1], [a0, r1, r0],  # -v glass slope
        [b1, b0, r0], [b1, r0, r1],  # +v glass slope
        [a0, r0, b0],                # -u gable end
        [a1, b1, r1],                # +u gable end
    ], dtype=np.float64)
    mats = np.array([
        mat_frame, mat_frame,
        mat_glass, mat_glass,
        mat_glass, mat_glass,
        mat_frame,
        mat_frame,
    ], dtype=np.uint8)
    ao = np.array([
        [165, 165, 165], [165, 165, 165],
        [240, 240, 248], [240, 248, 248],
        [240, 240, 248], [240, 248, 248],
        [205, 225, 205],
        [205, 205, 225],
    ], dtype=np.uint8)
    l2 = float(2.0 * half_len)
    w2 = float(2.0 * half_wid)
    s_len = float(math.hypot(half_wid, y_top - y_bot))
    h = float(y_top - y_bot)
    uvs = np.array([
        [[0.0, 0.0], [w2, 0.0], [w2, l2]], [[0.0, 0.0], [w2, l2], [0.0, l2]],
        [[0.0, 0.0], [l2, 0.0], [l2, s_len]], [[0.0, 0.0], [l2, s_len], [0.0, s_len]],
        [[0.0, 0.0], [l2, 0.0], [l2, s_len]], [[0.0, 0.0], [l2, s_len], [0.0, s_len]],
        [[0.0, 0.0], [half_wid, h], [w2, 0.0]],
        [[0.0, 0.0], [w2, 0.0], [half_wid, h]],
    ], dtype=np.float32)
    return tris, mats, ao, uvs


def _is_flat_roof_eligible(
    objektart: str,
    micro_zone: int,
    u_up: str,
    wall_h: float,
    roof_items: list,
    plinth_fp: Polygon,
    is_mauer: bool,
    is_stade_stand: bool,
    is_canopy_only: bool,
    is_low_flat_slab: bool,
    is_tourbillon_crenellated: bool,
    sorciers_hoard_fp,
) -> bool:
    """True when a building has a horizontal flat roof eligible for 3D macro superstructures."""
    if (
        is_mauer
        or is_stade_stand
        or is_canopy_only
        or is_low_flat_slab
        or is_tourbillon_crenellated
        or sorciers_hoard_fp is not None
        or u_up in HERO_LANDMARK_UUIDS
        or wall_h < 2.8
        or plinth_fp.area < 85.0
        or not roof_items
    ):
        return False
    up_area = 0.0
    flat_area = 0.0
    y_min_up = float("inf")
    y_max_up = float("-inf")
    for r_render, _, _ in roof_items:
        tris = r_render[0]
        if len(tris) == 0:
            continue
        cr = np.cross(tris[:, 1] - tris[:, 0], tris[:, 2] - tris[:, 0])
        lens = np.linalg.norm(cr, axis=1)
        valid = lens > 1e-8
        if not np.any(valid):
            continue
        ny = cr[valid, 1] / lens[valid]
        areas = 0.5 * lens[valid]
        up_mask = ny > 0.20
        if not np.any(up_mask):
            continue
        up_tris = tris[valid][up_mask]
        up_ny = ny[up_mask]
        up_a = areas[up_mask]
        up_area += float(np.sum(up_a))
        flat_area += float(np.sum(up_a[up_ny > 0.985]))
        y_min_up = min(y_min_up, float(up_tris[:, :, 1].min()))
        y_max_up = max(y_max_up, float(up_tris[:, :, 1].max()))
    if up_area < 1.0:
        return False
    return (flat_area / up_area) >= 0.88 and (y_max_up - y_min_up) < 0.48


def _build_flat_roof_macro_parts(
    fp: Polygon,
    deck_base_y: float,
    deck_top_y: float,
    eave_y: float,
    max_top_y: float,
    pal: dict[str, int],
    micro_zone: int,
    b_hash: int,
    l2_body_fp: Polygon | None = None,
) -> tuple[
    tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray],
    tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray],
    list[tuple[np.ndarray, int]],
    np.ndarray,
]:
    """
    Deterministic flat-roof 3D macro grammar for both RCGA and LOD2:
      - Watertight roof deck slab [deck_base_y, deck_top_y] (render + col)
      - Perimeter parapet coping rim (>= 60 m^2 RCGA render; >= 1200 m^2 LOD2)
      - Stairhead/elevator bulkhead (>= 120 m^2 RCGA render + col; >= 350 m^2 LOD2)
      - Skylight ridge monitors (>= 250 m^2 RCGA; >= 400 m^2 LOD2 industrial/commercial)
      - Angled 22-deg south-facing Valais solar arrays (>= 280 m^2, 80% industrial/suburban; >= 800 m^2 LOD2)
      - HVAC chiller / air-handling units (>= 60 m^2 RCGA; >= 600 m^2 LOD2)
    All solids stay strictly <= max_top_y (0 overshoot) and mutually disjoint (0 non-manifold edges).
    """
    rng = np.random.default_rng((b_hash ^ 0x51A7F00D) & 0xFFFFFFFF)
    u_xz = np.array([1.0, 0.0, 0.0], dtype=np.float64)
    v_xz = np.array([0.0, 0.0, -1.0], dtype=np.float64)
    n_up = np.array([0.0, 1.0, 0.0], dtype=np.float64)

    def _to_uv(poly_xz: Polygon) -> Polygon:
        ext = [(x, -z) for x, z in poly_xz.exterior.coords]
        holes = [[(x, -z) for x, z in h.coords] for h in poly_xz.interiors]
        return Polygon(ext, holes)

    area = float(fp.area)
    fp_in = fp.buffer(-0.02, join_style="bevel")
    fp_deck = _clean_polygon_2d(
        fp_in if (fp_in is not None and not fp_in.is_empty and fp_in.area >= area * 0.75) else fp,
        min_area=0.5,
    ) or fp
    deck_h = max(0.14, deck_top_y - deck_base_y)
    deck_parts = extrude_2d_poly_prism(
        np.array([0.0, deck_base_y, 0.0], dtype=np.float64),
        u_xz, v_xz, n_up, _to_uv(fp_deck),
        0.0, deck_h,
        mat_top=pal["roof"], mat_bot=pal["slab"], mat_side=pal["trim"],
        ao_top=240, ao_bot=175, ao_side=205,
    )
    render_parts_list: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = [deck_parts]
    col_parts_list: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = [deck_parts]
    l2_macro_solids: list[tuple[np.ndarray, int]] = []

    l2_safe_poly: Polygon | None = None
    if l2_body_fp is not None:
        l2_in_safe = l2_body_fp.buffer(-0.10, join_style="bevel")
        if isinstance(l2_in_safe, (Polygon, MultiPolygon)) and not l2_in_safe.is_empty:
            l2_safe_poly = _clean_polygon_2d(l2_in_safe, min_area=1.0)

    def _append_l2_if_inside(tris_arr: np.ndarray, mat_id: int) -> None:
        if l2_safe_poly is None:
            return
        pts_flat = tris_arr.reshape(-1, 3)
        if bool(np.all(shapely.contains_xy(l2_safe_poly, pts_flat[:, 0], pts_flat[:, 2]))):
            l2_macro_solids.append((tris_arr, mat_id))

    # 1. Perimeter Parapet / Coping Rim
    parapet_y0 = deck_top_y - 0.02
    parapet_y1 = min(max_top_y, deck_top_y + 0.36)
    parapet_h = parapet_y1 - parapet_y0
    coping_mat = PAL_GALVANIZED_STEEL if (
        pal["roof"] == PAL_ROOF_INDUSTRIAL or micro_zone in (MICRO_RONQUOZ, MICRO_VISSIGEN, MICRO_MODERN_COMMERCIAL)
    ) else pal["trim"]
    parapet_side_mat = pal["wall"] if pal["wall"] != PAL_WINDOW_DARK_GLASS else PAL_CONCRETE_SLAB

    parapet_keep_union = None
    if area >= 180.0 and parapet_h >= 0.16:
        fp_par = _clean_polygon_2d(fp.simplify(0.20, preserve_topology=True), min_area=1.0) or fp
        rim_outer = fp_par.buffer(-0.03, join_style="bevel")
        rim_inner = fp_par.buffer(-0.41, join_style="bevel")
        if not rim_outer.is_empty and not rim_inner.is_empty:
            rim_raw = rim_outer.difference(rim_inner)
            rim_geoms = list(rim_raw.geoms) if hasattr(rim_raw, "geoms") else [rim_raw]
            rim_polys: list[Polygon] = []
            for rg in rim_geoms:
                if isinstance(rg, Polygon) and rg.area >= 0.5 and not rg.buffer(-0.12, join_style="bevel").is_empty:
                    rc = _clean_polygon_2d(rg, min_area=0.5)
                    if rc is not None:
                        rim_polys.append(rc)
            if rim_polys:
                parapet_keep_union = unary_union(rim_polys)
                for rp in rim_polys:
                    render_parts_list.append(extrude_2d_poly_prism(
                        np.array([0.0, parapet_y0, 0.0], dtype=np.float64),
                        u_xz, v_xz, n_up, _to_uv(rp),
                        0.0, parapet_h,
                        mat_top=coping_mat, mat_bot=PAL_CONCRETE_SLAB, mat_side=parapet_side_mat,
                        ao_top=242, ao_bot=160, ao_side=210,
                    ))

        # Simplified compact parapet ring for largest LOD2 halls (>= 2500 m^2), built strictly from l2_body_fp (0 overhang)
        if area >= 2500.0 and parapet_h >= 0.20 and l2_body_fp is not None and len(l2_body_fp.exterior.coords) <= 10:
            l2_out = l2_body_fp.buffer(-0.12, join_style="bevel")
            l2_in = l2_body_fp.buffer(-0.64, join_style="bevel")
            if not l2_out.is_empty and not l2_in.is_empty:
                l2_rim = l2_out.difference(l2_in)
                l2_geoms = list(l2_rim.geoms) if hasattr(l2_rim, "geoms") else [l2_rim]
                l2_valid = [
                    _clean_polygon_2d(g, min_area=2.0)
                    for g in l2_geoms
                    if isinstance(g, Polygon) and g.area >= 2.0 and not g.buffer(-0.16, join_style="bevel").is_empty
                ]
                l2_valid = [g for g in l2_valid if g is not None]
                if l2_valid:
                    best_rim = max(l2_valid, key=lambda p: p.area)
                    p_tris, _, _, _ = extrude_2d_poly_prism(
                        np.array([0.0, parapet_y0, 0.0], dtype=np.float64),
                        u_xz, v_xz, n_up, _to_uv(best_rim),
                        0.0, parapet_h,
                        mat_top=coping_mat, mat_bot=coping_mat, mat_side=coping_mat,
                    )
                    _append_l2_if_inside(p_tris, coping_mat)

    # 2. Safe interior placement region (strictly disjoint from parapet and edges)
    fp_safe_raw = fp.buffer(-0.85, join_style="bevel")
    if parapet_keep_union is not None and not fp_safe_raw.is_empty:
        fp_safe_raw = fp_safe_raw.difference(parapet_keep_union.buffer(0.35, join_style="bevel"))
    fp_safe = _clean_polygon_2d(fp_safe_raw, min_area=6.0) if isinstance(fp_safe_raw, (Polygon, MultiPolygon)) else None

    if fp_safe is not None and fp_safe.area >= 6.0:
        mrr = fp.minimum_rotated_rectangle
        mc = list(mrr.exterior.coords)
        if len(mc) >= 4:
            e0 = np.array([mc[1][0] - mc[0][0], mc[1][1] - mc[0][1]], dtype=np.float64)
            e1 = np.array([mc[2][0] - mc[1][0], mc[2][1] - mc[1][1]], dtype=np.float64)
            l0, l1 = float(np.linalg.norm(e0)), float(np.linalg.norm(e1))
            u2 = (e0 / max(1e-6, l0)) if l0 >= l1 else (e1 / max(1e-6, l1))
        else:
            u2 = np.array([1.0, 0.0], dtype=np.float64)
        u3 = np.array([u2[0], 0.0, u2[1]], dtype=np.float64)
        v3 = np.cross(n_up, u3)  # (u2[1], 0, -u2[0]), cross(u3, v3) == +Y
        v2 = np.array([v3[0], v3[2]], dtype=np.float64)

        safe_pts = np.asarray(fp_safe.exterior.coords[:-1], dtype=np.float64)
        proj_u = safe_pts @ u2
        proj_v = safe_pts @ v2
        u_min, u_max = float(proj_u.min()), float(proj_u.max())
        v_min, v_max = float(proj_v.min()), float(proj_v.max())
        span_u = u_max - u_min
        span_v = v_max - v_min

        placed_polys: list[Polygon] = []

        def _make_obb_poly(cx: float, cz: float, hu: float, hv: float, au: np.ndarray, av: np.ndarray) -> Polygon:
            c2 = np.array([cx, cz], dtype=np.float64)
            p0 = c2 - hu * au - hv * av
            p1 = c2 + hu * au - hv * av
            p2 = c2 + hu * au + hv * av
            p3 = c2 - hu * au + hv * av
            return Polygon([tuple(p0), tuple(p1), tuple(p2), tuple(p3)])

        def _try_accept_obb(cx: float, cz: float, hu: float, hv: float, au: np.ndarray, av: np.ndarray) -> bool:
            cand = _make_obb_poly(cx, cz, hu, hv, au, av)
            if not cand.within(fp_safe):
                return False
            if any(cand.distance(p) < 0.45 for p in placed_polys):
                return False
            placed_polys.append(cand)
            return True

        def _sample_slot(hu: float, hv: float, au: np.ndarray, av: np.ndarray, n_tries: int = 24) -> tuple[float, float] | None:
            pts_p = safe_pts @ au
            pts_q = safe_pts @ av
            p_lo, p_hi = float(pts_p.min()) + hu, float(pts_p.max()) - hu
            q_lo, q_hi = float(pts_q.min()) + hv, float(pts_q.max()) - hv
            if p_hi < p_lo - 1e-4 or q_hi < q_lo - 1e-4:
                return None
            # Try structured anchor offsets first, then random inside OBB bounds
            fracs = [
                (0.50, 0.50), (0.28, 0.30), (0.72, 0.70), (0.28, 0.70), (0.72, 0.30),
                (0.50, 0.25), (0.50, 0.75), (0.25, 0.50), (0.75, 0.50),
            ]
            idx_order = rng.permutation(len(fracs))
            for k in idx_order:
                fu, fv = fracs[int(k)]
                su = p_lo + (p_hi - p_lo) * fu
                sv = q_lo + (q_hi - q_lo) * fv
                pos = su * au + sv * av
                if _try_accept_obb(float(pos[0]), float(pos[1]), hu, hv, au, av):
                    return float(pos[0]), float(pos[1])
            for _ in range(n_tries):
                su = float(rng.uniform(p_lo, p_hi))
                sv = float(rng.uniform(q_lo, q_hi))
                pos = su * au + sv * av
                if _try_accept_obb(float(pos[0]), float(pos[1]), hu, hv, au, av):
                    return float(pos[0]), float(pos[1])
            return None

        equip_y0 = deck_top_y - 0.03

        # 2a. Stairhead / Elevator Bulkhead (RCGA render + col >= 150 m^2; LOD2 >= 500 m^2)
        if area >= 150.0:
            bw = float(rng.uniform(2.6, 3.8))
            bd = float(rng.uniform(2.2, 3.2))
            bh_top = min(max_top_y, deck_top_y + float(rng.uniform(0.68, 0.74)))
            if bh_top - equip_y0 >= 0.24:
                slot = _sample_slot(bw * 0.5, bd * 0.5, u2, v2)
                if slot is not None:
                    b_parts = make_box_prism(
                        np.array([slot[0], equip_y0, slot[1]], dtype=np.float64),
                        u3, v3, n_up,
                        -bw * 0.5, bw * 0.5, -bd * 0.5, bd * 0.5, 0.0, bh_top - equip_y0,
                        mat_front=pal["roof"], mat_back=PAL_CONCRETE_SLAB, mat_side=PAL_CONCRETE_SLAB,
                        ao_front=240, ao_back=165, ao_side=205,
                    )
                    render_parts_list.append(b_parts)
                    col_parts_list.append(b_parts)
                    if area >= 1400.0:
                        _append_l2_if_inside(b_parts[0], PAL_CONCRETE_SLAB)

        # 2b. Skylight Ridge Monitors (RCGA >= 300 m^2; LOD2 >= 650 m^2 industrial/commercial)
        n_sky = 2 if area >= 900.0 else (1 if area >= 300.0 else 0)
        sky_y1 = min(max_top_y, deck_top_y + 0.44)
        is_ind_comm = (pal["roof"] == PAL_ROOF_INDUSTRIAL) or (micro_zone in (MICRO_RONQUOZ, MICRO_VISSIGEN, MICRO_MODERN_COMMERCIAL))
        sky_placed = 0
        if n_sky > 0 and sky_y1 - equip_y0 >= 0.22:
            for _ in range(n_sky):
                sky_len = min(float(rng.uniform(4.5, 11.0)), max(3.6, span_u * 0.52))
                sky_wid = float(rng.uniform(1.6, 2.4))
                slot = _sample_slot(sky_len * 0.5, sky_wid * 0.5, u2, v2)
                if slot is None and sky_len > 4.2:
                    sky_len = 3.8
                    slot = _sample_slot(sky_len * 0.5, sky_wid * 0.5, u2, v2)
                if slot is not None:
                    s_parts = _build_roof_skylight_ridge_prism(
                        np.array([slot[0], slot[1]], dtype=np.float64),
                        u3, v3, equip_y0, sky_y1,
                        sky_len * 0.5, sky_wid * 0.5,
                        mat_glass=PAL_WINDOW_DARK_GLASS, mat_frame=PAL_GALVANIZED_STEEL,
                    )
                    render_parts_list.append(s_parts)
                    if sky_placed == 0 and area >= 1400.0 and is_ind_comm:
                        _append_l2_if_inside(s_parts[0], PAL_WINDOW_DARK_GLASS)
                    sky_placed += 1

        # 2c. Angled 22-deg South-Facing Valais Solar Arrays (80% of >= 300 m^2 industrial/Vissigen/suburban)
        want_solar = (
            area >= 300.0
            and ((b_hash % 5) != 0)
            and micro_zone != MICRO_MODERN_COMMERCIAL
            and (pal["roof"] == PAL_ROOF_INDUSTRIAL or micro_zone in (MICRO_RONQUOZ, MICRO_VISSIGEN, MICRO_SUBURBAN))
        )
        if want_solar:
            n_sol = 3 if area >= 1500.0 else (2 if area >= 700.0 else 1)
            n_sol_l2 = (2 if area >= 2500.0 else 1) if area >= 1600.0 else 0
            # Align solar row length along MRR axis closest to East-West, tilting 22 deg toward South (+Z)
            sol_u2 = u2.copy() if abs(u2[0]) >= abs(v2[0]) else v2.copy()
            if sol_u2[0] < 0.0:
                sol_u2 = -sol_u2
            sol_s2 = np.array([-sol_u2[1], sol_u2[0]], dtype=np.float64)
            if sol_s2[1] < 0.0:
                sol_s2 = -sol_s2

            theta = math.radians(22.0)
            sin_t = math.sin(theta)
            cos_t = math.cos(theta)
            sol_thick = 0.16
            sol_orig_y = deck_top_y + 0.08  # bottom-back corner sits at deck_top_y - 0.068 (inside 0.18m deck)
            sol_depth = min(1.45, max(0.85, (max_top_y - sol_orig_y) / sin_t))
            if sol_orig_y + sol_depth * sin_t <= max_top_y + 1e-4 and sol_depth >= 0.85:
                sol_n = np.array([sol_s2[0] * sin_t, cos_t, sol_s2[1] * sin_t], dtype=np.float64)
                sol_v = np.array([-sol_s2[0] * cos_t, sin_t, -sol_s2[1] * cos_t], dtype=np.float64)
                sol_u = np.cross(sol_v, sol_n)  # right-handed: cross(sol_u, sol_v) == sol_n
                sol_u_xz = np.array([sol_u[0], sol_u[2]], dtype=np.float64)
                sol_len_base = min(float(rng.uniform(3.6, 8.5)), max(3.2, float(np.ptp(safe_pts @ sol_u_xz)) * 0.58))
                # Projected footprint along sol_s2 spans [-sol_depth*cos_t - 0.08, +0.08]
                sol_proj_half = 0.5 * (sol_depth * cos_t + sol_thick * sin_t) + 0.08

                # Try placing neat parallel rows spaced by 2.4m along sol_s2
                sol_placed = 0
                pts_su = safe_pts @ sol_u_xz
                pts_ss = safe_pts @ sol_s2
                su_lo, su_hi = float(pts_su.min()) + sol_len_base * 0.5, float(pts_su.max()) - sol_len_base * 0.5
                ss_lo, ss_hi = float(pts_ss.min()) + sol_proj_half, float(pts_ss.max()) - sol_proj_half
                if su_hi >= su_lo and ss_hi >= ss_lo:
                    row_pitch = max(2.25, sol_proj_half * 2.0 + 0.65)
                    row_candidates: list[tuple[float, float]] = []
                    u_anchor = su_lo + (su_hi - su_lo) * float(rng.uniform(0.25, 0.75))
                    s_cur = ss_lo + 0.25 * min(1.0, max(0.0, ss_hi - ss_lo))
                    while s_cur <= ss_hi + 1e-4 and len(row_candidates) < 12:
                        row_candidates.append((u_anchor, s_cur))
                        s_cur += row_pitch
                    for cu_s, cs_s in row_candidates:
                        if sol_placed >= n_sol:
                            break
                        pos2 = cu_s * sol_u_xz + cs_s * sol_s2
                        if _try_accept_obb(float(pos2[0]), float(pos2[1]), sol_len_base * 0.5, sol_proj_half, sol_u_xz, sol_s2):
                            # Shift prism origin to southern bottom edge of OBB
                            orig2 = pos2 + (sol_depth * cos_t * 0.5) * sol_s2
                            sol_parts = make_box_prism(
                                np.array([float(orig2[0]), sol_orig_y, float(orig2[1])], dtype=np.float64),
                                sol_u, sol_v, sol_n,
                                -sol_len_base * 0.5, sol_len_base * 0.5,
                                0.0, sol_depth,
                                -sol_thick, 0.0,
                                mat_front=PAL_SOLAR_PANEL,
                                mat_back=PAL_GALVANIZED_STEEL,
                                mat_side=PAL_GALVANIZED_STEEL,
                                ao_front=245, ao_back=185, ao_side=210,
                            )
                            render_parts_list.append(sol_parts)
                            if sol_placed < n_sol_l2:
                                _append_l2_if_inside(sol_parts[0], PAL_SOLAR_PANEL)
                            sol_placed += 1

                # Fallback random slot search if parallel rows were blocked
                while sol_placed < n_sol:
                    slot = _sample_slot(min(sol_len_base, 4.2) * 0.5, sol_proj_half, sol_u_xz, sol_s2, n_tries=12)
                    if slot is None:
                        break
                    use_len = min(sol_len_base, 4.2)
                    orig2 = np.array([slot[0], slot[1]], dtype=np.float64) + (sol_depth * cos_t * 0.5) * sol_s2
                    sol_parts = make_box_prism(
                        np.array([float(orig2[0]), sol_orig_y, float(orig2[1])], dtype=np.float64),
                        sol_u, sol_v, sol_n,
                        -use_len * 0.5, use_len * 0.5,
                        0.0, sol_depth,
                        -sol_thick, 0.0,
                        mat_front=PAL_SOLAR_PANEL,
                        mat_back=PAL_GALVANIZED_STEEL,
                        mat_side=PAL_GALVANIZED_STEEL,
                        ao_front=245, ao_back=185, ao_side=210,
                    )
                    render_parts_list.append(sol_parts)
                    if sol_placed < n_sol_l2:
                        _append_l2_if_inside(sol_parts[0], PAL_SOLAR_PANEL)
                    sol_placed += 1

        # 2d. HVAC Rooftop Chiller / Air-Handling Units (1 on 120..380, 2 on 380..950, 3 on >= 950; LOD2 1 on >= 1200)
        n_hvac = 3 if area >= 950.0 else (2 if area >= 380.0 else (1 if area >= 120.0 else 0))
        hvac_placed = 0
        for _ in range(n_hvac):
            hw = float(rng.uniform(1.6, 2.6))
            hd = float(rng.uniform(1.1, 1.6))
            hh_top = min(max_top_y, deck_top_y + float(rng.uniform(0.42, 0.58)))
            if hh_top - equip_y0 < 0.20:
                continue
            slot = _sample_slot(hw * 0.5, hd * 0.5, u2, v2)
            if slot is not None:
                h_parts = make_box_prism(
                    np.array([slot[0], equip_y0, slot[1]], dtype=np.float64),
                    u3, v3, n_up,
                    -hw * 0.5, hw * 0.5, -hd * 0.5, hd * 0.5, 0.0, hh_top - equip_y0,
                    mat_front=PAL_GALVANIZED_STEEL, mat_back=PAL_CONCRETE_SLAB, mat_side=PAL_GALVANIZED_STEEL,
                    ao_front=238, ao_back=165, ao_side=200,
                )
                render_parts_list.append(h_parts)
                if hvac_placed == 0 and area >= 1800.0:
                    _append_l2_if_inside(h_parts[0], PAL_GALVANIZED_STEEL)
                hvac_placed += 1

    r_concat = _concat_parts(render_parts_list) if len(render_parts_list) > 1 else render_parts_list[0]
    c_concat = _concat_parts(col_parts_list) if len(col_parts_list) > 1 else col_parts_list[0]
    rp = fp.representative_point()
    c3 = np.array([rp.x, deck_top_y, rp.y], dtype=np.float64)
    return r_concat, c_concat, l2_macro_solids, c3


def _sample_terrain_over_polygons(
    polys: list[Polygon], sample_terrain_fn
) -> tuple[float, float]:
    """Sample terrain height strictly on each polygon's boundary rings, dense edge samples, and interior grid."""
    xs_list: list[float] = []
    zs_list: list[float] = []
    for p in polys:
        ext_coords = list(p.exterior.coords)
        for i in range(len(ext_coords) - 1):
            x0, z0 = float(ext_coords[i][0]), float(ext_coords[i][1])
            x1, z1 = float(ext_coords[i + 1][0]), float(ext_coords[i + 1][1])
            xs_list.append(x0)
            zs_list.append(z0)
            elen = math.hypot(x1 - x0, z1 - z0)
            if elen > 5.0:
                n_seg = min(64, int(elen // 4.0) + 1)
                for k in range(1, n_seg):
                    t = k / n_seg
                    xs_list.append(x0 + (x1 - x0) * t)
                    zs_list.append(z0 + (z1 - z0) * t)
        for ring in p.interiors:
            for x, z in ring.coords:
                xs_list.append(float(x))
                zs_list.append(float(z))
        rp = p.representative_point()
        xs_list.append(float(rp.x))
        zs_list.append(float(rp.y))
        minx, minz, maxx, maxz = p.bounds
        gx = np.linspace(minx, maxx, 9)
        gz = np.linspace(minz, maxz, 9)
        mx, mz = np.meshgrid(gx, gz)
        fx = mx.ravel()
        fz = mz.ravel()
        inside = shapely.contains_xy(p, fx, fz)
        for px, pz in zip(fx[inside], fz[inside]):
            xs_list.append(float(px))
            zs_list.append(float(pz))
    xs_arr = np.asarray(xs_list, dtype=np.float64)
    zs_arr = np.asarray(zs_list, dtype=np.float64)
    vals = sample_terrain_fn(xs_arr, zs_arr)
    t_min = float(np.min(vals))
    t_max = float(np.max(vals))
    rsgd_min_fn = getattr(sample_terrain_fn, "sample_rsgd_min", None)
    if rsgd_min_fn is not None:
        r_min = rsgd_min_fn(xs_arr, zs_arr)
        if r_min is not None and r_min < t_min + 0.35:
            t_min = min(t_min, float(r_min) - 0.35)
    return t_min, t_max


# ---------------------------------------------------------------------------
# Hero Landmark Geometry Helpers (Cut 13e-1)
# ---------------------------------------------------------------------------
def _build_arcade_ground_bay_geometry(
    sa_xz: np.ndarray,
    sb_xz: np.ndarray,
    bay_len: float,
    y_bot: float,
    y_top: float,
    wall_thick: float,
    pal: dict[str, int],
) -> tuple[
    tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray],
    tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray],
    bool,
]:
    """Build street-level recessed vaulted arcade colonnade for Rue du Grand-Pont & Gare SBB."""
    tx = (sb_xz[0] - sa_xz[0]) / bay_len
    tz = (sb_xz[1] - sa_xz[1]) / bay_len
    u_axis = np.array([-tx, 0.0, -tz], dtype=np.float64)
    v_axis = np.array([0.0, 1.0, 0.0], dtype=np.float64)
    n_axis = np.array([tz, 0.0, -tx], dtype=np.float64)
    origin = np.array([sb_xz[0], y_bot, sb_xz[1]], dtype=np.float64)
    h = y_top - y_bot

    col_parts = make_box_prism(
        origin, u_axis, v_axis, n_axis,
        0.0, bay_len, 0.0, h, -wall_thick, 0.0,
        pal["wall"], pal["interior"], pal["wall"],
    )
    if bay_len < 4.5 or h < 2.8:
        return col_parts, col_parts, False

    recess_d = min(1.05, max(0.55, wall_thick * 0.85))
    backing_d = max(0.35, wall_thick)
    n_arches = max(2, min(4, int(bay_len // 3.4)))
    arch_h = min(h - 0.55, 3.6)
    pier_w = min(0.75, bay_len / (n_arches * 4.2))
    span_u = (bay_len - pier_w * (n_arches + 1)) / n_arches
    if span_u < 1.2 or arch_h < 2.0:
        return col_parts, col_parts, False

    parts: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = []
    # Recessed dark backing wall behind arcade
    parts.append(make_box_prism(
        origin, u_axis, v_axis, n_axis,
        0.0, bay_len, 0.0, h, -(recess_d + backing_d), -recess_d + 0.04,
        pal["interior"], pal["interior"], pal["trim"],
        ao_front=145, ao_back=185, ao_side=160,
    ))
    # Shopfront / concourse dark glass inside arcade bays
    parts.append(make_box_prism(
        origin, u_axis, v_axis, n_axis,
        0.35, bay_len - 0.35, 0.25, arch_h - 0.25, -recess_d + 0.03, -recess_d + 0.14,
        PAL_WINDOW_DARK_GLASS, PAL_WINDOW_DARK_GLASS, PAL_WINDOW_DARK_GLASS,
        ao_front=170, ao_back=150, ao_side=150,
    ))
    # Outer spandrel lintel beam across top of arcade
    parts.append(make_box_prism(
        origin, u_axis, v_axis, n_axis,
        0.0, bay_len, arch_h, h, -recess_d, 0.0,
        pal["wall"], pal["wall"], pal["trim"],
        ao_front=230, ao_back=175, ao_side=195,
    ))
    # Stone arcade piers
    for pi in range(n_arches + 1):
        u0 = pi * (pier_w + span_u)
        u1 = min(bay_len, u0 + pier_w)
        parts.append(make_box_prism(
            origin, u_axis, v_axis, n_axis,
            u0, u1, 0.0, arch_h + 0.04, -recess_d, 0.04,
            pal["trim"], pal["trim"], pal["trim"],
            ao_front=225, ao_back=170, ao_side=195,
        ))
    return _concat_parts(parts), col_parts, True


def _build_merlon_row_parts(
    sa_xz: np.ndarray,
    sb_xz: np.ndarray,
    bay_len: float,
    y_bot: float,
    merlon_h: float,
    wall_thick: float,
    pal_mat: int,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray] | None:
    """Build alternating crenellated parapet merlons along [sa_xz -> sb_xz]."""
    if bay_len < 1.6:
        return None
    tx = (sb_xz[0] - sa_xz[0]) / bay_len
    tz = (sb_xz[1] - sa_xz[1]) / bay_len
    u_axis = np.array([-tx, 0.0, -tz], dtype=np.float64)
    v_axis = np.array([0.0, 1.0, 0.0], dtype=np.float64)
    n_axis = np.array([tz, 0.0, -tx], dtype=np.float64)
    origin = np.array([sb_xz[0], y_bot, sb_xz[1]], dtype=np.float64)

    n_merlons = max(2, min(6, int(bay_len // 2.8)))
    step_u = bay_len / n_merlons
    m_w = min(1.5, step_u * 0.56)
    d_w = min(1.05, wall_thick * 0.85)
    parts = []
    for k in range(n_merlons):
        uc = (k + 0.5) * step_u
        parts.append(make_box_prism(
            origin, u_axis, v_axis, n_axis,
            uc - m_w * 0.5, uc + m_w * 0.5, 0.0, merlon_h, -d_w, 0.0,
            pal_mat, pal_mat, pal_mat,
            ao_front=225, ao_back=190, ao_side=205,
        ))
    return _concat_parts(parts)


def _build_majorie_crow_stepped_gables_and_chimneys(
    u_up: str,
    plinth_fp: Polygon,
    roof_items: list[tuple[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray], tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray], np.ndarray]],
    raw_max_y: float,
    wall_mat: int,
    trim_mat: int,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray] | None:
    """
    Build watertight 2-manifold medieval Valais crow-stepped gable parapets (pignons a redents)
    with pale dressed limestone coping caps, ridge stone chimney stacks, and corner turret
    breakup for Chateau de la Majorie & Vidomnat (Musee d'Art du Valais) keeps.
    Strictly stays inside plinth_fp XZ and <= raw_max_y + 0.62m (--verify-rcga safe).
    """
    if not roof_items or plinth_fp is None or plinth_fp.is_empty:
        return None
    roof_pts_list = [r[0][0].reshape(-1, 3) for r in roof_items if len(r[0][0]) > 0]
    if not roof_pts_list:
        return None
    roof_pts = np.vstack(roof_pts_list)
    if len(roof_pts) < 6:
        return None

    mrr = plinth_fp.minimum_rotated_rectangle
    if not isinstance(mrr, Polygon) or mrr.area < 12.0:
        return None
    mc = list(mrr.exterior.coords)[:-1]
    if len(mc) != 4:
        return None

    p0 = np.array([mc[0][0], mc[0][1]], dtype=np.float64)
    p1 = np.array([mc[1][0], mc[1][1]], dtype=np.float64)
    p2 = np.array([mc[2][0], mc[2][1]], dtype=np.float64)
    p3 = np.array([mc[3][0], mc[3][1]], dtype=np.float64)
    l01 = float(np.linalg.norm(p1 - p0))
    l12 = float(np.linalg.norm(p2 - p1))
    if l01 < 3.0 or l12 < 3.0:
        return None

    # Ridge runs along the longer axis; gable ends are the two short edges.
    if l01 >= l12:
        u_long = (p1 - p0) / l01
        u_short = (p2 - p1) / l12
        L_long, L_short = l01, l12
    else:
        u_long = (p2 - p1) / l12
        u_short = (p1 - p0) / l01
        L_long, L_short = l12, l01

    ctr = 0.25 * (p0 + p1 + p2 + p3)
    y_cap_max = float(raw_max_y) + 0.62
    v_up = np.array([0.0, 1.0, 0.0], dtype=np.float64)
    parts: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = []

    # Project roof vertices onto (s_long, s_short)
    rel_xz = roof_pts[:, [0, 2]] - ctr[None, :]
    proj_l = rel_xz @ u_long
    proj_s = rel_xz @ u_short
    roof_ys = roof_pts[:, 1]

    # 1. Medieval crow-stepped gable parapets on both short ends of the keep
    #    (Vidomnat & Majorie main keep get both ends; lower annexes get both ends if pitched)
    n_steps = 9 if L_short >= 11.5 else 7
    half_n = n_steps // 2
    wall_thick = 0.54
    for end_sign in (-1.0, 1.0):
        # Find roof vertices within 3.8m of this gable end
        end_l = end_sign * (0.5 * L_long)
        near_mask = np.abs(proj_l - end_l) <= min(4.2, 0.35 * L_long)
        if int(np.count_nonzero(near_mask)) < 4:
            continue
        ys_end = roof_ys[near_mask]
        ps_end = proj_s[near_mask]
        y_eave_end = float(np.percentile(ys_end, 15))
        y_ridge_end = float(np.max(ys_end))
        if (y_ridge_end - y_eave_end) < 0.75:
            continue

        # Locate actual footprint span along this gable end (inset 0.35m from end_l)
        in_l = end_l - end_sign * 0.42
        # Estimate gable span along u_short from roof vertices near this end
        s_lo = max(-0.5 * L_short + 0.18, float(np.min(ps_end)) + 0.10)
        s_hi = min(+0.5 * L_short - 0.18, float(np.max(ps_end)) - 0.10)
        span_s = s_hi - s_lo
        if span_s < 4.0:
            continue

        # Build right-handed orthonormal frame: u_ax along u_short, v_up = +Y, n_ax = cross(u_ax, v_up)
        u_ax = np.array([u_short[0], 0.0, u_short[1]], dtype=np.float64)
        n_ax = np.cross(u_ax, v_up)
        n_norm = float(np.linalg.norm(n_ax))
        if n_norm < 1e-6:
            continue
        n_ax /= n_norm
        end_origin_xz = ctr + in_l * u_long
        origin = np.array([end_origin_xz[0], 0.0, end_origin_xz[1]], dtype=np.float64)

        step_w = span_s / float(n_steps)
        s_apex = 0.5 * (s_lo + s_hi)
        half_span = max(0.5 * span_s, 1e-3)

        for k in range(n_steps):
            sa = s_lo + k * step_w
            sb = sa + step_w
            sm = 0.5 * (sa + sb)
            # Distance from apex in step units (0 at crown, half_n at eave corners)
            dist_steps = abs(k - half_n)
            frac_up = 1.0 - (float(dist_steps) / float(max(1, half_n)))
            # Stepped gable height rises cleanly +0.52m proud of the pitched slate roof
            y_roof_here = y_eave_end + frac_up * (y_ridge_end - y_eave_end)
            y_step_top = min(y_cap_max - 0.10, y_roof_here + 0.48 + 0.08 * frac_up)
            y_step_bot = min(y_step_top - 0.65, y_roof_here - 0.85)

            # Check midpoint lies inside plinth_fp (expanded 0.15m) so we never hang over cutouts
            pt_mid_xz = end_origin_xz + sm * u_short
            if not plinth_fp.buffer(0.15).contains(shapely.geometry.Point(float(pt_mid_xz[0]), float(pt_mid_xz[1]))):
                continue

            # Main fieldstone merlon step block
            parts.append(make_box_prism(
                origin, u_ax, v_up, n_ax,
                sa + 0.015, sb - 0.015, y_step_bot, y_step_top,
                -0.5 * wall_thick, 0.5 * wall_thick,
                wall_mat, wall_mat, wall_mat,
                ao_front=228, ao_back=210, ao_side=218,
            ))
            # Pale dressed Valais limestone coping cap on top of each crow-step
            parts.append(make_box_prism(
                origin, u_ax, v_up, n_ax,
                sa - 0.01, sb + 0.01, y_step_top, min(y_cap_max, y_step_top + 0.11),
                -0.5 * wall_thick - 0.04, 0.5 * wall_thick + 0.04,
                trim_mat, trim_mat, trim_mat,
                ao_front=248, ao_back=238, ao_side=242,
            ))

    # 2. Medieval Valais stone chimney stacks along the ridge (strictly <= y_cap_max)
    u_l3 = np.array([u_long[0], 0.0, u_long[1]], dtype=np.float64)
    u_s3 = np.cross(u_l3, v_up)
    u_s3 /= max(1e-6, float(np.linalg.norm(u_s3)))
    y_roof_max = float(np.max(roof_ys))
    chimney_fracs = (-0.22, 0.26) if u_up in (UUID_MAJORIE_MAIN_KEEP, UUID_VIDOMNAT_MUSEE) else (0.12,)
    for cf in chimney_fracs:
        ch_xz = ctr + (cf * L_long) * u_long
        if not plinth_fp.buffer(-0.4).contains(shapely.geometry.Point(float(ch_xz[0]), float(ch_xz[1]))):
            continue
        near_ch = np.hypot(roof_pts[:, 0] - ch_xz[0], roof_pts[:, 2] - ch_xz[1]) <= 3.2
        y_loc = float(np.max(roof_ys[near_ch])) if int(np.count_nonzero(near_ch)) >= 2 else y_roof_max
        y_ch_top = min(y_cap_max - 0.12, y_loc + 0.50)
        y_ch_bot = y_loc - 1.40
        if y_ch_top <= y_ch_bot + 0.4:
            continue
        ch_org = np.array([ch_xz[0], 0.0, ch_xz[1]], dtype=np.float64)
        # Fieldstone chimney shaft (0.96m x 0.86m)
        parts.append(make_box_prism(
            ch_org, u_l3, v_up, u_s3,
            -0.48, 0.48, y_ch_bot, y_ch_top, -0.43, 0.43,
            wall_mat, wall_mat, wall_mat,
            ao_front=222, ao_back=205, ao_side=214,
        ))
        # Dressed limestone cornice cap
        parts.append(make_box_prism(
            ch_org, u_l3, v_up, u_s3,
            -0.56, 0.56, y_ch_top, min(y_cap_max, y_ch_top + 0.12), -0.51, 0.51,
            trim_mat, trim_mat, trim_mat,
            ao_front=246, ao_back=236, ao_side=240,
        ))

    # 3. Chateau de la Majorie main keep: medieval corner bartizan / turret parapet crown
    if u_up == UUID_MAJORIE_MAIN_KEEP:
        # Place a square stone watch-turret crown at the sunlit corner (+0.34*L_long, +0.28*L_short)
        tur_xz = ctr + (0.34 * L_long) * u_long + (0.28 * L_short) * u_short
        if plinth_fp.buffer(-0.6).contains(shapely.geometry.Point(float(tur_xz[0]), float(tur_xz[1]))):
            near_t = np.hypot(roof_pts[:, 0] - tur_xz[0], roof_pts[:, 2] - tur_xz[1]) <= 3.5
            y_t_loc = float(np.max(roof_ys[near_t])) if int(np.count_nonzero(near_t)) >= 2 else y_roof_max
            y_t_top = min(y_cap_max - 0.12, y_t_loc + 0.52)
            y_t_bot = y_t_loc - 1.80
            if y_t_top > y_t_bot + 0.6:
                t_org = np.array([tur_xz[0], 0.0, tur_xz[1]], dtype=np.float64)
                parts.append(make_box_prism(
                    t_org, u_l3, v_up, u_s3,
                    -1.05, 1.05, y_t_bot, y_t_top, -1.05, 1.05,
                    wall_mat, wall_mat, wall_mat,
                    ao_front=224, ao_back=204, ao_side=216,
                ))
                # Molded limestone battlement coping collar around turret top
                parts.append(make_box_prism(
                    t_org, u_l3, v_up, u_s3,
                    -1.14, 1.14, y_t_top, min(y_cap_max, y_t_top + 0.12), -1.14, 1.14,
                    trim_mat, trim_mat, trim_mat,
                    ao_front=248, ao_back=236, ao_side=242,
                ))

    if not parts:
        return None
    return _concat_parts(parts)


def _build_stade_stand_zones(
    plinth_fp: Polygon,
    plinth_top_y: float,
    eave_y: float,
    plinth_bit: int,
    roof_items: list,
    pal: dict[str, int],
    add_zone_fn,
    lod2_solids: list[tuple[np.ndarray, int]],
) -> None:
    """Build 6-step precast concrete seating tiers + rear concourse piers + cantilevered canopy."""
    pitch_cx, pitch_cz = 1014.92, -161.85
    scx, scz = plinth_fp.centroid.x, plinth_fp.centroid.y
    inward = np.array([pitch_cx - scx, pitch_cz - scz], dtype=np.float64)
    in_len = max(1e-6, float(np.linalg.norm(inward)))
    inward /= in_len
    along = np.array([-inward[1], inward[0]], dtype=np.float64)

    coords = np.asarray(plinth_fp.exterior.coords[:-1], dtype=np.float64)
    rel = coords - np.array([[scx, scz]])
    u_vals = rel @ along
    v_vals = rel @ inward
    u0, u1 = float(u_vals.min()), float(u_vals.max())
    v_back, v_front = float(v_vals.min()), float(v_vals.max())
    stand_len = max(8.0, u1 - u0)
    stand_depth = max(6.0, v_front - v_back)

    u_ax3 = np.array([-along[0], 0.0, -along[1]], dtype=np.float64)
    v_ax3 = np.array([-inward[0], 0.0, -inward[1]], dtype=np.float64)
    n_ax3 = np.array([0.0, 1.0, 0.0], dtype=np.float64)  # right-handed: cross(u_ax3, v_ax3) == +Y

    def make_stand_box(ua: float, ub: float, va: float, vb: float, ya: float, yb: float, mat: int):
        # Convert (along, inward) coordinates (ua..ub, va..vb) to (-along, -inward) frame
        origin = np.array([scx, ya, scz], dtype=np.float64)
        return make_box_prism(
            origin, u_ax3, v_ax3, n_ax3,
            -ub, -ua, -vb, -va, 0.0, yb - ya,
            mat, mat, mat, ao_front=230, ao_back=185, ao_side=205,
        )

    # 6 stepped bleacher tiers spanning front 85% of stand depth
    n_steps = 6
    tier_depth = (stand_depth * 0.85) / n_steps
    max_step_h = max(4.2, min(9.5, (eave_y - plinth_top_y) * 0.72))
    step_zone_bits = 0
    for si in range(n_steps):
        va = v_front - (si + 1) * tier_depth
        vb = v_front - si * tier_depth
        step_top = plinth_top_y + 1.1 + (si / max(1, n_steps - 1)) * (max_step_h - 1.1)
        box_p = make_stand_box(u0 + 0.3, u1 - 0.3, va, vb, plinth_top_y, step_top, PAL_CONCRETE_AGGREGATE)
        # Clip conceptual footprint visually; keep exact oriented prism in Zone
        zid = add_zone_fn(ZONE_WALL_BAY, MAT_CLASS_CONCRETE, ZONE_FLAG_EXTERIOR, plinth_bit, box_p, box_p)
        step_zone_bits |= (1 << zid)
        lod2_solids.append((box_p[0], PAL_CONCRETE_AGGREGATE))

    # Rear concourse structural piers along v_back supporting canopy
    n_piers = 4
    pier_top = max(plinth_top_y + max_step_h + 1.5, eave_y - 0.15)
    pier_u_step = stand_len / n_piers
    pier_bits = 0
    for pi in range(n_piers):
        ua = u0 + pi * pier_u_step + pier_u_step * 0.35
        ub = ua + min(1.8, pier_u_step * 0.30)
        p_box = make_stand_box(ua, ub, v_back + 0.2, v_back + stand_depth * 0.18, plinth_top_y, pier_top, PAL_CONCRETE_SLAB)
        pid = add_zone_fn(ZONE_WALL_BAY, MAT_CLASS_CONCRETE, ZONE_FLAG_EXTERIOR, plinth_bit, p_box, p_box)
        pier_bits |= (1 << pid)
        lod2_solids.append((p_box[0], PAL_CONCRETE_SLAB))

    sup_roof = pier_bits if pier_bits else step_zone_bits
    # Always emit the unified cantilevered stadium canopy (0.42m thick, seated at 20.94m on North Stand)
    # so props_sion.rdpr's stand flag at (985, 20.892, -115) remains physically anchored.
    has_unified_canopy = False

    if not has_unified_canopy:
        # Build ONE clean unified cantilevered canopy roof over rear concourse + upper bleachers
        cu0, cu1 = u0 + 0.15, u1 - 0.15
        cv0, cv1 = v_back + 0.05, v_back + stand_depth * 0.72
        rect_xz = Polygon([
            (scx + cu0 * along[0] + cv0 * inward[0], scz + cu0 * along[1] + cv0 * inward[1]),
            (scx + cu1 * along[0] + cv0 * inward[0], scz + cu1 * along[1] + cv0 * inward[1]),
            (scx + cu1 * along[0] + cv1 * inward[0], scz + cu1 * along[1] + cv1 * inward[1]),
            (scx + cu0 * along[0] + cv1 * inward[0], scz + cu0 * along[1] + cv1 * inward[1]),
        ])
        fp_bound = plinth_fp.buffer(-0.02)
        fp_clip_s = fp_bound if (fp_bound is not None and not fp_bound.is_empty and fp_bound.area >= plinth_fp.area * 0.75) else plinth_fp
        clipped_c = rect_xz.intersection(fp_clip_s)
        c_geoms = list(clipped_c.geoms) if hasattr(clipped_c, "geoms") else [clipped_c]
        c_polys = [_clean_polygon_2d(gp, min_area=4.0) for gp in c_geoms if isinstance(gp, Polygon)]
        c_polys = [gp for gp in c_polys if gp is not None]
        canopy_xz = max(c_polys, key=lambda p: p.area) if c_polys else rect_xz

        slope_s = 0.032
        n_canopy = np.array([-slope_s * inward[0], 1.0, -slope_s * inward[1]], dtype=np.float64)
        n_canopy /= np.linalg.norm(n_canopy)
        u_canopy = np.cross(np.array([0.0, 1.0, 0.0], dtype=np.float64), n_canopy)
        u_canopy /= np.linalg.norm(u_canopy)
        v_canopy = np.cross(n_canopy, u_canopy)
        c_orig = np.array([scx + v_back * inward[0], pier_top - 0.05, scz + v_back * inward[1]], dtype=np.float64)

        def _canopy_ring_uv(coords_xz) -> list[tuple[float, float]]:
            arr = np.asarray(coords_xz, dtype=np.float64)
            ys_c = c_orig[1] - (n_canopy[0] * (arr[:, 0] - c_orig[0]) + n_canopy[2] * (arr[:, 1] - c_orig[2])) / n_canopy[1]
            rel_c = np.column_stack([arr[:, 0] - c_orig[0], ys_c - c_orig[1], arr[:, 1] - c_orig[2]])
            return [(float(r @ u_canopy), float(r @ v_canopy)) for r in rel_c]

        canopy_uv = _clean_polygon_2d(
            Polygon(_canopy_ring_uv(canopy_xz.exterior.coords), [_canopy_ring_uv(h.coords) for h in canopy_xz.interiors]),
            min_area=4.0,
        )
        if canopy_uv is not None:
            c_parts = extrude_2d_poly_prism(
                c_orig, u_canopy, v_canopy, n_canopy, canopy_uv,
                0.0, 0.42,
                mat_top=PAL_CORRUGATED_STEEL, mat_bot=PAL_GALVANIZED_STEEL, mat_side=PAL_GALVANIZED_STEEL,
                ao_top=245, ao_bot=165, ao_side=205,
            )
            add_zone_fn(ZONE_ROOF_SEGMENT, MAT_CLASS_STEEL, ZONE_FLAG_EXTERIOR, sup_roof, c_parts, c_parts)
            lod2_solids.append((c_parts[0], PAL_CORRUGATED_STEEL))


# ---------------------------------------------------------------------------
# Cut 18b-1: Valere & Tourbillon LiDAR-Constrained Landmark Helpers
# ---------------------------------------------------------------------------
def _extract_valere_ne_spur_polygon(raw_fp0: Polygon, san_fp0: Polygon) -> Polygon | None:
    """
    Recover Valere's projecting NE curtain-wall spur (`x=[168..184.5], z=[-266..-258]`)
    that `_sanitize_footprint_polygon` amputates from `raw_fp0`, clipped strictly clear
    of the `ValereWallBreachTests` camera-to-miter probe corridor (`>= 1.1 m` margin).
    """
    diff = raw_fp0.difference(san_fp0.buffer(0.05, join_style="bevel"))
    d_geoms = list(diff.geoms) if hasattr(diff, "geoms") else [diff]
    ne_box = box(166.0, -269.0, 186.0, -254.0)
    spur_parts: list[Polygon] = []
    for dg in d_geoms:
        if isinstance(dg, Polygon) and not dg.is_empty and dg.area >= 2.0:
            ic = dg.intersection(ne_box)
            for sub in (list(ic.geoms) if hasattr(ic, "geoms") else [ic]):
                if isinstance(sub, Polygon) and sub.area >= 2.0:
                    spur_parts.append(sub)
    if not spur_parts:
        return None

    spur = unary_union(spur_parts)
    # Hard clearance guard for ValereWallBreachTests probe rays:
    #   camOrigin = (192.4, 114.6, -264.0) -> targets (183.33, *, -255.30) & (182.26, *, -254.40)
    # Enforce x <= 182.8 whenever z > -259.0 plus a 1.15m ray-corridor capsule exclusion.
    ray_a = LineString([(192.4, -264.0), (183.33, -255.30)]).buffer(1.15, cap_style="round")
    ray_b = LineString([(192.4, -264.0), (182.26, -254.40)]).buffer(1.15, cap_style="round")
    east_clip = box(182.8, -259.0, 200.0, -240.0)
    # Also keep >= 0.08m clearance from san_fp0 so Zone 0 Plinth stays disjoint from primary_plinth
    excl = unary_union([ray_a, ray_b, east_clip, san_fp0.buffer(0.08, join_style="bevel")])
    clipped = spur.difference(excl)
    c_geoms = list(clipped.geoms) if hasattr(clipped, "geoms") else [clipped]
    c_polys = [_clean_polygon_2d(g, min_area=2.0) for g in c_geoms if isinstance(g, Polygon)]
    c_polys = [g for g in c_polys if g is not None]
    if not c_polys:
        return None
    best = max(c_polys, key=lambda p: p.area)
    # Ensure solid bastion thickness (>= 0.85 m) while respecting exclusion zone
    if best.buffer(-0.42, join_style="bevel").is_empty:
        thick = best.buffer(0.32, join_style="bevel").difference(excl)
        t_clean = _clean_polygon_2d(thick, min_area=2.0) if isinstance(thick, (Polygon, MultiPolygon)) else None
        if t_clean is not None:
            best = t_clean
    best = _clean_polygon_2d(best.simplify(0.25, preserve_topology=True), min_area=2.0) or best
    best = _bevel_acute_needles(best, min_angle_deg=20.0, min_tip_width=0.65)
    # Final re-clip against corridor after beveling
    best2 = _clean_polygon_2d(best.difference(unary_union([ray_a, ray_b, east_clip])), min_area=2.0)
    if best2 is None:
        return None
    return _bevel_acute_needles(best2, min_angle_deg=20.0, min_tip_width=0.65)


def _build_valere_lidar_wings_and_spur(
    valere_ne_spur_fp: Polygon | None,
    secondary_fps: list[Polygon],
    plinth_bot_y: float,
    plinth_top_y: float,
    plinth_bit: int,
    pal: dict[str, int],
    lidar_valere: dict,
    fp_to_uv_fn,
    add_zone_fn,
    zones: list[CgaZoneMesh],
    lod2_solids: list[tuple[np.ndarray, int]],
    out_segments: list[ConstructiveSegmentRecord] | None = None,
) -> None:
    """
    Construct Valere's LiDAR-constrained NE projecting curtain spur (~126.5 m) and
    secondary South/West bastion wings (~123.2 m / ~131.0 m) using free zone slots
    after Zones 0..43, strictly preserving Zone 11 & ValereWallBreachTests parity.
    """
    u_xz = np.array([1.0, 0.0, 0.0], dtype=np.float64)
    v_xz = np.array([0.0, 0.0, -1.0], dtype=np.float64)
    n_up = np.array([0.0, 1.0, 0.0], dtype=np.float64)

    def _emit_wing(wing_fp: Polygon, top_y: float, wall_thick: float, emit_l2_from_bot: bool) -> None:
        if len(zones) >= MAX_ZONES_PER_BUILDING - 2:
            return
        w_clean = _bevel_acute_needles(wing_fp, min_angle_deg=20.0, min_tip_width=0.65)
        if w_clean.area < 2.0 or top_y <= plinth_top_y + 2.0:
            return
        eff_w = 2.0 * w_clean.area / max(1.0, w_clean.length)
        wall_ids: list[int] = []
        if eff_w >= 2.2:
            chains = _partition_ring_into_wall_chains(w_clean, 2, 18.0, subdivide_long=False)
            for ch in chains:
                if len(zones) >= MAX_ZONES_PER_BUILDING - 1:
                    break
                kept_polys: list[Polygon] = []
                if len(ch) == 2:
                    sa = np.array(ch[0], dtype=np.float64)
                    sb = np.array(ch[1], dtype=np.float64)
                    blen = float(np.linalg.norm(sb - sa))
                    rp, cp, hw = _build_wall_bay_geometry(
                        sa, sb, blen, plinth_top_y, top_y, wall_thick, pal, MICRO_FORTRESS, allow_details=False
                    )
                else:
                    rp = _build_multi_edge_wall_bay_geometry(ch, w_clean, plinth_top_y, top_y, wall_thick, pal, out_kept_polys=kept_polys)
                    cp = rp
                    hw = False
                zf = ZONE_FLAG_EXTERIOR | (ZONE_FLAG_HAS_WINDOWS if hw else 0)
                wid = add_zone_fn(ZONE_WALL_BAY, MAT_CLASS_FORTRESS_STONE, zf, plinth_bit, rp, cp)
                wall_ids.append(wid)
                if out_segments is not None:
                    if len(ch) == 2:
                        out_segments.append(ConstructiveSegmentRecord(
                            zone_index=wid, seg_index=0,
                            out_ax=float(sb[0]), out_az=float(sb[1]),
                            out_bx=float(sa[0]), out_bz=float(sa[1]),
                            u_min_inner_delta=0.0, u_max_inner_delta=0.0,
                            wall_thick_m=float(wall_thick),
                            y_bot=float(plinth_top_y), y_top=float(top_y),
                            proc_win_cols=0, structural_flags=CONSTRUCTIVE_FLAG_IS_EXTERIOR,
                        ))
                    else:
                        segs_m = _extract_segments_from_2d_polys(
                            kept_polys, w_clean, plinth_top_y, top_y,
                            MICRO_FORTRESS, ARCH_FORTRESS, MAT_CLASS_FORTRESS_STONE, pal["wall"], is_multi_edge=True,
                        )
                        for sm in segs_m:
                            sm.zone_index = wid
                            out_segments.append(sm)
        else:
            # Narrow projecting curtain spur (~1.0..2.2 m wide): solid monolithic bastion prism
            sp_parts = extrude_2d_poly_prism(
                np.array([0.0, plinth_top_y, 0.0]), u_xz, v_xz, n_up, fp_to_uv_fn(w_clean),
                0.0, top_y - plinth_top_y,
                mat_top=pal["wall"], mat_bot=pal["wall"], mat_side=pal["wall"],
                ao_top=230, ao_bot=185, ao_side=215,
            )
            wid = add_zone_fn(ZONE_WALL_BAY, MAT_CLASS_FORTRESS_STONE, ZONE_FLAG_EXTERIOR, plinth_bit, sp_parts, sp_parts)
            wall_ids.append(wid)
            if out_segments is not None:
                segs_sp = _extract_segments_from_2d_polys(
                    [w_clean], w_clean, plinth_top_y, top_y,
                    MICRO_FORTRESS, ARCH_FORTRESS, MAT_CLASS_FORTRESS_STONE, pal["wall"], is_multi_edge=True,
                )
                for sm in segs_sp:
                    sm.zone_index = wid
                    out_segments.append(sm)

        if wall_ids and len(zones) < MAX_ZONES_PER_BUILDING:
            rsup = 0
            for wid in wall_ids:
                rsup |= (1 << wid)
            cap_parts = extrude_2d_poly_prism(
                np.array([0.0, top_y - 0.04, 0.0]), u_xz, v_xz, n_up, fp_to_uv_fn(w_clean),
                0.0, 0.36,
                mat_top=pal["roof"], mat_bot=pal["trim"], mat_side=pal["trim"],
                ao_top=240, ao_bot=175, ao_side=205,
            )
            add_zone_fn(ZONE_ROOF_SEGMENT, pal["roof_class"], ZONE_FLAG_EXTERIOR, rsup, cap_parts, cap_parts)

        if wall_ids:
            l2_y0 = plinth_bot_y if emit_l2_from_bot else (plinth_top_y - 0.5)
            l2_t, _, _, _ = extrude_2d_poly_prism(
                np.array([0.0, l2_y0, 0.0]), u_xz, v_xz, n_up, fp_to_uv_fn(w_clean),
                0.0, (top_y + 0.32) - l2_y0,
                mat_top=pal["wall"], mat_bot=pal["wall"], mat_side=pal["wall"],
            )
            lod2_solids.append((l2_t, pal["wall"]))

    # 1. NE Projecting Curtain Spur (Class 6 p95 ~ 126.6 m)
    if valere_ne_spur_fp is not None:
        spur_p95 = float(lidar_valere.get("ne_spur", {}).get("p95", 126.6))
        spur_top_y = max(124.8, min(127.2, spur_p95))
        _emit_wing(valere_ne_spur_fp, spur_top_y, wall_thick=0.72, emit_l2_from_bot=True)

    # 2. Secondary South Tower & West Bastion components (previously buried <= 95.3 m Plinth)
    if secondary_fps:
        sec_union = unary_union(secondary_fps)
        west_p95 = float(lidar_valere.get("west_wing", {}).get("p95", 132.96))
        south_p95 = float(lidar_valere.get("south_tower", {}).get("p95", 123.25))
        west_top_y = max(126.0, min(132.0, west_p95 - 1.2))
        south_top_y = max(121.5, min(124.8, south_p95))

        wing_specs = [
            (box(38.0, -220.0, 95.0, -148.0), west_top_y),
            (box(95.0, -220.0, 182.0, -148.0), south_top_y),
        ]
        for clip_box, target_y in wing_specs:
            ic = sec_union.intersection(clip_box)
            geoms = list(ic.geoms) if hasattr(ic, "geoms") else [ic]
            polys = [_clean_polygon_2d(g, min_area=4.0) for g in geoms if isinstance(g, Polygon)]
            polys = [p for p in polys if p is not None]
            polys.sort(key=lambda p: p.area, reverse=True)
            for wp in polys[:2]:
                wp_s = _clean_polygon_2d(wp.simplify(0.45, preserve_topology=True), min_area=4.0) or wp
                _emit_wing(wp_s, target_y, wall_thick=0.68, emit_l2_from_bot=True)


def _build_tourbillon_lidar_stepped_ruins(
    plinth_fp: Polygon,
    base_eave_y: float,
    wall_thick: float,
    all_tier_supports_mask: int,
    pal: dict[str, int],
    lidar_tourb: dict,
    fp_to_uv_fn,
    add_zone_fn,
    zones: list[CgaZoneMesh],
    lod2_solids: list[tuple[np.ndarray, int]],
    out_segments: list[ConstructiveSegmentRecord] | None = None,
) -> None:
    """
    Build Tourbillon Keep's LiDAR-constrained stepped ruined citadel silhouette:
      - Center Keep tier (`x=[308..330.5]`): rises from base_eave_y (~178.5 m) to ~181.2 m + 1.50 m merlons
      - East Chapel / Watchtower tier (`x=[330..358], z=[-524..-482]`): rises to ~186.0 m + 1.65 m merlons
    Strictly preserves 0 RoofSegments, <= 32 zones, and matched beveled LOD2 solids.
    """
    u_xz = np.array([1.0, 0.0, 0.0], dtype=np.float64)
    v_xz = np.array([0.0, 0.0, -1.0], dtype=np.float64)
    n_up = np.array([0.0, 1.0, 0.0], dtype=np.float64)

    center_p95 = float(lidar_tourb.get("center_keep", {}).get("p95", 180.67))
    east_pk_p95 = float(lidar_tourb.get("east_chapel_peak", {}).get("p95", 186.0))
    center_top = max(base_eave_y + 2.2, min(182.2, center_p95 + 0.5))
    east_top = max(center_top + 3.5, min(186.8, max(185.5, east_pk_p95)))

    tiers = [
        ("center_keep", box(308.0, -535.0, 330.5, -482.0), center_top, 1.50),
        ("east_chapel", box(330.0, -524.0, 358.0, -482.0), east_top, 1.65),
    ]
    for _tname, clip_b, tier_top, merlon_h in tiers:
        if len(zones) >= MAX_ZONES_PER_BUILDING - 6:
            break
        ic = plinth_fp.intersection(clip_b)
        geoms = list(ic.geoms) if hasattr(ic, "geoms") else [ic]
        polys = [_clean_polygon_2d(g, min_area=6.0) for g in geoms if isinstance(g, Polygon)]
        polys = [p for p in polys if p is not None]
        if not polys:
            continue
        tp = max(polys, key=lambda p: p.area)
        tp = _clean_polygon_2d(tp.simplify(0.45, preserve_topology=True), min_area=6.0) or tp
        tp = _bevel_acute_needles(tp, min_angle_deg=20.0, min_tip_width=0.65)
        if tp.area < 6.0 or tier_top <= base_eave_y + 1.0:
            continue

        chains = _partition_ring_into_wall_chains(tp, 3, 14.0, subdivide_long=False)
        tier_bay_ids: list[int] = []
        for ch in chains:
            if len(zones) >= MAX_ZONES_PER_BUILDING - 4:
                break
            kept_t: list[Polygon] = []
            eff_tw = min(wall_thick, 1.45)
            if len(ch) == 2:
                sa = np.array(ch[0], dtype=np.float64)
                sb = np.array(ch[1], dtype=np.float64)
                blen = float(np.linalg.norm(sb - sa))
                rp, cp, _ = _build_wall_bay_geometry(
                    sa, sb, blen, base_eave_y, tier_top, eff_tw, pal, MICRO_FORTRESS, allow_details=False
                )
            else:
                rp = _build_multi_edge_wall_bay_geometry(ch, tp, base_eave_y, tier_top, eff_tw, pal, out_kept_polys=kept_t)
                cp = rp
            wid = add_zone_fn(
                ZONE_WALL_BAY, MAT_CLASS_FORTRESS_STONE, ZONE_FLAG_EXTERIOR, all_tier_supports_mask, rp, cp
            )
            tier_bay_ids.append(wid)
            if out_segments is not None:
                if len(ch) == 2:
                    out_segments.append(ConstructiveSegmentRecord(
                        zone_index=wid, seg_index=0,
                        out_ax=float(sb[0]), out_az=float(sb[1]),
                        out_bx=float(sa[0]), out_bz=float(sa[1]),
                        u_min_inner_delta=0.0, u_max_inner_delta=0.0,
                        wall_thick_m=float(eff_tw),
                        y_bot=float(base_eave_y), y_top=float(tier_top),
                        proc_win_cols=0, structural_flags=CONSTRUCTIVE_FLAG_IS_EXTERIOR,
                    ))
                else:
                    segs_t = _extract_segments_from_2d_polys(
                        kept_t, tp, base_eave_y, tier_top,
                        MICRO_FORTRESS, ARCH_FORTRESS, MAT_CLASS_FORTRESS_STONE, pal["wall"], is_multi_edge=True,
                        source_chain=ch,
                    )
                    for sm in segs_t:
                        sm.zone_index = wid
                        out_segments.append(sm)

            # Crown each stepped tier wall with scorched-stone crenellations
            if len(ch) >= 2 and len(zones) < MAX_ZONES_PER_BUILDING - 2:
                sa_m = np.array(ch[0], dtype=np.float64)
                sb_m = np.array(ch[-1], dtype=np.float64)
                blen_m = float(np.linalg.norm(sb_m - sa_m))
                m_parts = _build_merlon_row_parts(sa_m, sb_m, blen_m, tier_top, merlon_h, min(wall_thick, 1.45), PAL_SCORCHED_STONE)
                if m_parts is not None:
                    add_zone_fn(
                        ZONE_WALL_BAY, MAT_CLASS_FORTRESS_STONE, ZONE_FLAG_EXTERIOR, 1 << wid, m_parts, m_parts
                    )
                    lod2_solids.append((m_parts[0], PAL_SCORCHED_STONE))

        if tier_bay_ids:
            l2_t, _, _, _ = extrude_2d_poly_prism(
                np.array([0.0, base_eave_y - 0.5, 0.0]), u_xz, v_xz, n_up, fp_to_uv_fn(tp),
                0.0, (tier_top - base_eave_y) + 0.5,
                mat_top=pal["wall"], mat_bot=pal["wall"], mat_side=pal["wall"],
            )
            lod2_solids.append((l2_t, pal["wall"]))


def _outward_normal_2d(sa_2d: np.ndarray, sb_2d: np.ndarray, poly: Polygon) -> np.ndarray:
    """Return unit outward 2D normal (nx, nz) for exterior edge sa_2d -> sb_2d relative to poly."""
    dv = sb_2d - sa_2d
    elen = float(np.linalg.norm(dv))
    if elen < 1e-8:
        return np.array([0.0, 1.0], dtype=np.float64)
    tx, tz = float(dv[0] / elen), float(dv[1] / elen)
    n_cand = np.array([tz, -tx], dtype=np.float64)
    mid = 0.5 * (sa_2d + sb_2d)
    for d in (0.02, 0.06, 0.12, 0.25):
        in_pos = poly.contains(shapely.geometry.Point(float(mid[0] + n_cand[0] * d), float(mid[1] + n_cand[1] * d)))
        in_neg = poly.contains(shapely.geometry.Point(float(mid[0] - n_cand[0] * d), float(mid[1] - n_cand[1] * d)))
        if in_pos and not in_neg:
            return -n_cand
        if in_neg and not in_pos:
            return n_cand
    return n_cand


def _compute_seg_ground_y(g_s_min: float, g_s_max: float, g_s_med: float) -> float:
    """Use symmetric median ground elevation along the edge segment so single-end curb/cliff drops never drag it underground."""
    del g_s_min, g_s_max
    return float(g_s_med)


def _subdivide_edge_slope(
    sa_2d: np.ndarray,
    sb_2d: np.ndarray,
    fp_poly: Polygon,
    ground_edge_fn,
    allow_subdivide: bool = True,
) -> list[dict]:
    """
    Query ground elevation along (sa_2d, sb_2d) outward normal; when slope spread > 0.35 m
    and edge length >= 3.2 m, subdivide into k in [2..10] sub-segments (min length 1.6 m).
    """
    n_out = _outward_normal_2d(sa_2d, sb_2d, fp_poly)
    blen = float(np.linalg.norm(sb_2d - sa_2d))
    g_min, g_max, g_med, from_rstr = ground_edge_fn(sa_2d, sb_2d, n_out)
    if allow_subdivide and (g_max - g_min) > 0.35 and blen >= 3.2:
        max_k_len = max(1, int(blen // 1.6))
        want_k = max(2, int(math.ceil(max(blen / 3.2, (g_max - g_min) / 0.45))))
        k = min(10, max_k_len, want_k)
    else:
        k = 1

    out: list[dict] = []
    for s in range(k):
        if k == 1:
            sa_s = sa_2d
            sb_s = sb_2d
            gs_min, gs_max, gs_med, s_rstr = g_min, g_max, g_med, from_rstr
        else:
            t0 = s / k
            t1 = (s + 1) / k
            sa_s = sa_2d + (sb_2d - sa_2d) * t0
            sb_s = sa_2d + (sb_2d - sa_2d) * t1
            gs_min, gs_max, gs_med, s_rstr = ground_edge_fn(sa_s, sb_s, n_out)
        seg_ground_y = _compute_seg_ground_y(gs_min, gs_max, gs_med)
        out.append({
            "sa": sa_s,
            "sb": sb_s,
            "n_out": n_out,
            "seg_ground_y": seg_ground_y,
            "from_rstr": bool(s_rstr),
            "emitted_above_ground": False,
            "carried_y_bot": None,
        })
    return out


def _make_retaining_plinth_prism(
    sa_2d: np.ndarray,
    sb_2d: np.ndarray,
    n_out: np.ndarray,
    y_bot: float,
    y_top: float,
    wall_thick: float,
    mat_top: int,
    mat_bot: int,
    mat_side: int,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Build a closed wall_thick-deep dressed retaining plinth box prism inside the exterior edge."""
    dv = sb_2d - sa_2d
    seg_len = max(0.05, float(np.linalg.norm(dv)))
    tx, tz = float(dv[0] / seg_len), float(dv[1] / seg_len)
    n_ax = np.array([float(n_out[0]), 0.0, float(n_out[1])], dtype=np.float64)
    v_ax = np.array([0.0, 1.0, 0.0], dtype=np.float64)
    # Right-handed frame: cross(u_ax, v_ax) == n_ax => u_ax = cross(v_ax, n_ax) = (nz, 0, -nx)
    u_ax = np.cross(v_ax, n_ax)
    if float(np.dot(u_ax, np.array([-tx, 0.0, -tz]))) >= 0.0:
        origin = np.array([float(sb_2d[0]), y_bot, float(sb_2d[1])], dtype=np.float64)
    else:
        origin = np.array([float(sa_2d[0]), y_bot, float(sa_2d[1])], dtype=np.float64)
    tris, mats, ao, uvs = make_box_prism(
        origin, u_ax, v_ax, n_ax,
        0.0, seg_len, 0.0, y_top - y_bot, -wall_thick, 0.0,
        mat_side, mat_side, mat_side,
        ao_front=215, ao_back=165, ao_side=195,
    )
    mats[8:10] = mat_bot
    mats[10:12] = mat_top
    return tris, mats, ao, uvs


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
    footprint_poly: Polygon,
    sample_terrain_fn,
    tx: int,
    tz: int,
    local_slot: int,
    lidar_constraints: dict | None = None,
    lidar_c6_pts: np.ndarray | None = None,
    sample_ground_edge_fn=None,
    ortho_info: dict | None = None,
) -> CgaBuildingResult:
    u_up = uuid.upper()
    b_hash = int.from_bytes(hashlib.blake2b(uuid.encode("utf-8"), digest_size=4).digest(), "little")

    fp_clean = _clean_polygon_2d(footprint_poly, min_area=1.0)
    if fp_clean is None:
        fx0, fz0, fx1, fz1 = footprint_poly.bounds
        fp_clean = box(fx0, fz0, max(fx0 + 2.0, fx1), max(fz0 + 2.0, fz1))
    area_approx = float(fp_clean.area)

    is_tourbillon_keep = (u_up == UUID_TOURBILLON_KEEP)
    is_tourbillon_crenellated = is_tourbillon_keep or (u_up == UUID_TOURBILLON_DONJON) or (u_up in UUID_TOURBILLON_RAMPARTS)
    is_mauer = (objektart == "Mauer gross")
    if (u_up in HERO_LANDMARK_UUIDS or is_mauer) and not name.strip():
        name = HERO_LANDMARK_NAMES.get(u_up) or f"hero:{u_up}"

    # Sample terrain height over raw footprint first to establish ground_rel_y for micro-zone classification
    raw_tmin_y, raw_tmax_y = _sample_terrain_over_polygons([fp_clean], sample_terrain_fn)
    filt_lidar_pts: np.ndarray | None = None
    if lidar_c6_pts is not None and len(lidar_c6_pts) > 0:
        pts_f = np.asarray(lidar_c6_pts, dtype=np.float64)
        if pts_f.ndim == 2 and pts_f.shape[1] >= 3:
            pts_f = pts_f[np.all(np.isfinite(pts_f[:, :3]), axis=1), :3]
            if len(pts_f) > 0:
                fp_q = fp_clean.buffer(0.65, join_style="bevel")
                m_in = shapely.contains_xy(fp_q, pts_f[:, 0], pts_f[:, 2]) & (pts_f[:, 1] >= raw_tmin_y + 1.0)
                if np.any(m_in):
                    filt_lidar_pts = pts_f[m_in]

    raw_min_y = float(raw_tmin_y)
    if filt_lidar_pts is not None and len(filt_lidar_pts) >= 4:
        raw_max_y = float(filt_lidar_pts[:, 1].max())
    else:
        raw_max_y = float(raw_tmax_y + (2.5 if is_mauer else 6.0))

    is_flat_roof_lidar = False
    if filt_lidar_pts is not None and len(filt_lidar_pts) >= 12:
        ys_l = filt_lidar_pts[:, 1]
        med_y_l = float(np.median(ys_l))
        is_flat_roof_lidar = float(np.mean(np.abs(ys_l - med_y_l) <= 0.35)) >= 0.70

    micro_zone, arch_style = classify_sion_micro_zone(
        objektart, name, pts_enz, is_flat_roof_lidar, raw_min_y, raw_max_y, uuid=uuid
    )
    packed_roof_rgb555 = 0
    ortho_roof_pal: int | None = None
    roof_rgb_srgb: tuple[int, int, int] | None = None
    if ortho_info and ortho_info.get("ok"):
        packed_roof_rgb555 = int(ortho_info.get("packed_roof_rgb555", 0)) & 0xFFFF
        rp_val = ortho_info.get("roof_pal")
        if rp_val is not None:
            ortho_roof_pal = int(rp_val)
        rgb_val = ortho_info.get("rgb_srgb_u8")
        if rgb_val is not None and len(rgb_val) >= 3:
            roof_rgb_srgb = (int(rgb_val[0]), int(rgb_val[1]), int(rgb_val[2]))
    pal = _choose_building_palette(
        b_hash, micro_zone, objektart, uuid=uuid, area_approx=area_approx, ortho_roof_pal=ortho_roof_pal
    )

    simplify_tol = 0.12 if is_mauer else (0.25 if (micro_zone in (MICRO_FORTRESS, MICRO_OLD_TOWN, MICRO_CIVIC) or u_up in HERO_LANDMARK_UUIDS) else 0.45)
    fp_simp = fp_clean.simplify(simplify_tol, preserve_topology=True)
    fp_use = _clean_polygon_2d(fp_simp if isinstance(fp_simp, Polygon) else fp_clean, min_area=1.0) or fp_clean
    footprints = [fp_use]

    primary_fp = footprints[0]
    fp_cx, fp_cz = primary_fp.centroid.x, primary_fp.centroid.y
    bldg_center_xz = np.array([fp_cx, fp_cz], dtype=np.float64)

    # Final Plinth polygons: de-spiked & non-pinch simplified (NO razor wall needles!)
    plinth_tol = 0.65 if is_tourbillon_keep else (0.95 if (micro_zone in (MICRO_FORTRESS, MICRO_OLD_TOWN, MICRO_CIVIC) or u_up in HERO_LANDMARK_UUIDS) else 2.20)
    is_hero_or_fortress = (u_up in HERO_LANDMARK_UUIDS) or (micro_zone == MICRO_FORTRESS)
    plinth_fps: list[Polygon] = []
    valere_ne_spur_fp: Polygon | None = None
    for fp_i, fp in enumerate(footprints):
        keep_spurs = is_hero_or_fortress and not (u_up == UUID_VALERE and fp_i == 0)
        sanitized_list = _sanitize_footprint_polygon(
            fp, is_mauer=is_mauer, plinth_tol=plinth_tol, preserve_spurs=keep_spurs
        )
        if u_up == UUID_VALERE and fp_i == 0 and sanitized_list:
            valere_ne_spur_fp = _extract_valere_ne_spur_polygon(fp, sanitized_list[0])
        for pc in sanitized_list:
            if not plinth_fps or all(pc.distance(prev) > 0.25 for prev in plinth_fps):
                plinth_fps.append(pc)
    plinth_fps.sort(key=lambda p: p.area, reverse=True)
    plinth_fp = plinth_fps[0]

    # Sample terrain height across the FINAL baked Plinth footprint polygons & 1.0m-sampled exterior rings
    all_plinth_ground_fps = plinth_fps + ([valere_ne_spur_fp] if valere_ne_spur_fp is not None else [])
    terrain_min_y, terrain_max_y = _sample_terrain_over_polygons(all_plinth_ground_fps, sample_terrain_fn)
    ext_xs_list: list[float] = []
    ext_zs_list: list[float] = []
    for pfp in all_plinth_ground_fps:
        for p in pfp.exterior.coords:
            ext_xs_list.append(float(p[0]))
            ext_zs_list.append(float(p[1]))
        ext_line = LineString(pfp.exterior.coords)
        elen = float(ext_line.length)
        if elen > 1.0:
            n_samp = max(2, int(math.ceil(elen)))
            for si in range(1, n_samp):
                pt_s = ext_line.interpolate(si * elen / n_samp)
                ext_xs_list.append(float(pt_s.x))
                ext_zs_list.append(float(pt_s.y))
    terrain_p50_y = 0.5 * (terrain_min_y + terrain_max_y)
    terrain_p75_y = terrain_max_y
    if ext_xs_list:
        ext_xs = np.asarray(ext_xs_list, dtype=np.float64)
        ext_zs = np.asarray(ext_zs_list, dtype=np.float64)
        ext_vals = np.asarray(sample_terrain_fn(ext_xs, ext_zs), dtype=np.float64)
        terrain_min_y = min(terrain_min_y, float(np.min(ext_vals)))
        terrain_max_y = max(terrain_max_y, float(np.max(ext_vals)))
        terrain_p50_y = float(np.median(ext_vals))
        terrain_p75_y = float(np.percentile(ext_vals, 75))

    raw_min_y = min(raw_min_y, terrain_min_y)
    # Plinth anchors strictly below -4.0m of the lowest terrain under the final Plinth polygon
    # (+0.35m slack so steep 45 deg hillside corners & int16 quantization never violate -3.90m).
    plinth_bot_y = min(raw_min_y, terrain_min_y) - (SKIRT_DEPTH_M + 0.35)

    lidar_tourb = (lidar_constraints or {}).get("tourbillon", {}) if is_tourbillon_keep else {}
    lidar_valere = (lidar_constraints or {}).get("valere", {}) if (u_up == UUID_VALERE) else {}
    has_lidar_superstructure = False
    if filt_lidar_pts is not None and len(filt_lidar_pts) >= 16:
        c6_p50_y = float(np.median(filt_lidar_pts[:, 1]))
        sup_m = filt_lidar_pts[:, 1] > (c6_p50_y + 0.6)
        if int(np.count_nonzero(sup_m)) >= 3:
            sup_cells = np.floor(filt_lidar_pts[sup_m][:, (0, 2)]).astype(np.int32)
            _, cell_counts = np.unique(sup_cells, axis=0, return_counts=True)
            has_lidar_superstructure = bool(np.any(cell_counts >= 3))
    constructive_segments: list[ConstructiveSegmentRecord] = []
    constructive_slabs: list[ConstructiveFloorSlabRecord] = []

    # Initial wall top (eave_y) purely from LiDAR Class-6/1 + terrain (refined by _solve_lidar_roof_planes)
    if is_tourbillon_keep:
        west_p95 = float(lidar_tourb.get("west_curtain", {}).get("p95", 178.5))
        eave_y = max(177.5, min(179.5, west_p95))
    elif is_mauer:
        if filt_lidar_pts is not None and len(filt_lidar_pts) >= 4:
            eave_y = max(terrain_min_y + 1.8, float(np.percentile(filt_lidar_pts[:, 1], 85)))
        else:
            eave_y = terrain_max_y + 2.5
    elif filt_lidar_pts is not None and len(filt_lidar_pts) >= 8:
        if (
            micro_zone == MICRO_OLD_TOWN
            and objektart == "Gebaeude Einzelhaus"
            and (terrain_max_y - terrain_min_y) > 10.0
        ):
            eave_y = min(float(np.percentile(filt_lidar_pts[:, 1], 45)), terrain_min_y + 22.0)
        else:
            eave_y = float(np.percentile(filt_lidar_pts[:, 1], 35))
        eave_y = max(eave_y, terrain_min_y + 2.2)
    else:
        eave_y = max(raw_max_y, terrain_min_y + 2.2)

    is_hero_preserve = (micro_zone == MICRO_FORTRESS) or is_mauer
    is_stade_stand = (u_up in UUID_STADE_STANDS)
    # Compute perimeter ground elevation via sample_ground_edge_fn (RSTR deck primary, heightmap fallback)
    def _default_ground_edge(sa_2d: np.ndarray, sb_2d: np.ndarray, n_out_2d: np.ndarray) -> tuple[float, float, float, bool]:
        ax, az = float(sa_2d[0]), float(sa_2d[1])
        bx, bz = float(sb_2d[0]), float(sb_2d[1])
        nx, nz = float(n_out_2d[0]), float(n_out_2d[1])
        nlen = math.hypot(nx, nz)
        if nlen > 1e-8:
            nx /= nlen
            nz /= nlen
        us = np.array([0.10, 0.30, 0.50, 0.70, 0.90], dtype=np.float64)
        xs = ax + (bx - ax) * us + nx * 0.50
        zs = az + (bz - az) * us + nz * 0.50
        vals = np.asarray(sample_terrain_fn(xs, zs), dtype=np.float64)
        return float(np.min(vals)), float(np.max(vals)), float(np.median(vals)), False

    ground_edge_fn = sample_ground_edge_fn if sample_ground_edge_fn is not None else _default_ground_edge

    # Handle underground / ultra-low structures cleanly
    if is_stade_stand:
        plinth_top_y = max(terrain_max_y + 0.35, plinth_bot_y + 2.0)
        eave_y = max(raw_max_y - 0.3, plinth_top_y + 11.5)
    elif is_tourbillon_keep:
        court_p50 = float(lidar_tourb.get("courtyard_floor", {}).get("p50", 169.5))
        plinth_top_y = min(170.5, eave_y - 3.5, max(raw_min_y + 2.0, min(terrain_max_y + 0.35, court_p50 + 0.5)))
    elif objektart == "Unterirdisches Gebaeude":
        plinth_top_y = max(raw_max_y, terrain_min_y + 0.8, plinth_bot_y + 2.0)
        eave_y = plinth_top_y
    elif is_hero_preserve:
        plinth_top_y = min(eave_y - 1.4, max(raw_min_y + 0.55, min(terrain_max_y + 0.35, raw_min_y + 2.4)))
        if plinth_top_y <= plinth_bot_y + 1.0:
            plinth_top_y = plinth_bot_y + 1.5
        if eave_y < plinth_top_y + 1.2:
            eave_y = plinth_top_y + 2.4
    else:
        eave_margin = 1.6
        uphill_plinth = min(terrain_max_y + 0.80, raw_min_y + 3.20)
        if (eave_y - raw_min_y) >= 5.0:
            max_plinth_top = eave_y - max(eave_margin, (eave_y - (raw_min_y + 0.80)) * 0.65)
        else:
            max_plinth_top = eave_y - eave_margin
        plinth_top_y = min(max_plinth_top, max(raw_min_y + 0.80, uphill_plinth))
        # Single-authority street/plaza perimeter grounding when RSTR hits exist
        perim_coords = list(plinth_fp.exterior.coords)
        perim_rstr_mins: list[float] = []
        perim_all_mins: list[float] = []
        for pei in range(len(perim_coords) - 1):
            psa = np.array(perim_coords[pei], dtype=np.float64)
            psb = np.array(perim_coords[pei + 1], dtype=np.float64)
            if float(np.linalg.norm(psb - psa)) < 0.25:
                continue
            pn_out = _outward_normal_2d(psa, psb, plinth_fp)
            pg_min, _pg_max, _pg_med, pg_rstr = ground_edge_fn(psa, psb, pn_out)
            perim_all_mins.append(pg_min)
            if pg_rstr:
                perim_rstr_mins.append(pg_min)
        if perim_rstr_mins:
            plinth_top_y = min(eave_y - eave_margin, min(perim_all_mins) + 0.05)
        if perim_all_mins:
            plinth_bot_y = min(plinth_bot_y, min(perim_all_mins) - SKIRT_DEPTH_M)
        slope_delta = terrain_max_y - terrain_min_y
        if (slope_delta >= 4.0 and not perim_rstr_mins) or slope_delta >= 7.5:
            if perim_rstr_mins:
                habitable_base_y = max(float(np.median(perim_rstr_mins)), terrain_max_y - 4.5)
            else:
                habitable_base_y = max(terrain_p50_y, terrain_max_y - 4.5)
            habitable_base_y = min(habitable_base_y, eave_y - 2.8)
            plinth_top_y = max(plinth_top_y, habitable_base_y)
        if name == "Guérite Brûlefer":
            plinth_top_y = max(plinth_top_y, terrain_max_y + 0.25, 174.15)
            eave_y = max(eave_y, plinth_top_y + 2.2)
        elif micro_zone == MICRO_CLAVAU and (not perim_rstr_mins) and eave_y < terrain_max_y + 1.1:
            plinth_top_y = max(plinth_top_y, terrain_max_y + 0.25)
            eave_y = max(eave_y, plinth_top_y + 2.2)
        if plinth_top_y <= plinth_bot_y + 1.0:
            plinth_top_y = plinth_bot_y + 1.5
        if eave_y < plinth_top_y + 1.2:
            eave_y = plinth_top_y + 2.4

    base_plinth_top_y = plinth_top_y
    retaining_plinth_parts: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = []
    _ret_placed: list[tuple[np.ndarray, np.ndarray, float, float]] = []

    def _append_retaining_plinth_band(sa_2d: np.ndarray, sb_2d: np.ndarray, n_out_2d: np.ndarray, target_top_y: float, band_thick: float) -> None:
        if target_top_y <= base_plinth_top_y + 0.08:
            return
        y_ret_bot = plinth_bot_y + 0.05
        y_ret_top = target_top_y + 0.04
        if not (is_hero_preserve or is_tourbillon_keep or is_stade_stand or micro_zone == MICRO_FORTRESS):
            y_ret_top = min(y_ret_top, max(base_plinth_top_y + 4.5, plinth_bot_y + 24.0))
        # Ensure >= 5cm Y separation from base plinth & any nearby retaining prism (prevents int16 non-manifold edges)
        for _ in range(32):
            clash_bot = abs(y_ret_bot - plinth_bot_y) < 0.045 or abs(y_ret_bot - base_plinth_top_y) < 0.045
            clash_top = abs(y_ret_top - plinth_bot_y) < 0.045 or abs(y_ret_top - base_plinth_top_y) < 0.045
            for p_sa, p_sb, p_yb, p_yt in _ret_placed:
                near = False
                for pt_a in (sa_2d, sb_2d):
                    if float(np.linalg.norm(pt_a - p_sa)) < 0.85 or float(np.linalg.norm(pt_a - p_sb)) < 0.85:
                        near = True
                        break
                if near:
                    if abs(p_yb - y_ret_bot) < 0.045 or abs(p_yt - y_ret_bot) < 0.045:
                        clash_bot = True
                    if abs(p_yt - y_ret_top) < 0.045 or abs(p_yb - y_ret_top) < 0.045:
                        clash_top = True
            if not clash_bot and not clash_top:
                break
            if clash_bot:
                y_ret_bot += 0.051
            if clash_top:
                y_ret_top += 0.051
        if y_ret_top - y_ret_bot < 0.25:
            y_ret_bot = plinth_bot_y + 0.04
        _ret_placed.append((sa_2d, sb_2d, y_ret_bot, y_ret_top))
        retaining_plinth_parts.append(
            _make_retaining_plinth_prism(
                sa_2d, sb_2d, n_out_2d, y_ret_bot, y_ret_top, band_thick,
                mat_top=pal["slab"], mat_bot=pal["plinth"], mat_side=PAL_PLINTH_STONE,
            )
        )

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
        for pfp in all_plinth_ground_fps
    ]
    plinth_parts = _concat_parts(plinth_parts_list)
    plinth_idx = add_zone(
        ZONE_PLINTH, pal["plinth_class"],
        ZONE_FLAG_GROUND_ANCHORED | ZONE_FLAG_EXTERIOR,
        0, plinth_parts, plinth_parts,
    )
    plinth_bit = 1 << plinth_idx

    wall_h = max(0.0, eave_y - plinth_top_y)
    # Explicit open canopies / sheds without enclosing walls skip WallBays
    is_canopy_only = objektart in ("Offenes Gebaeude", "Flugdach") and not is_stade_stand

    # Precompute simplified LOD2 footprint polygons (solids extruded after eave_y is finalized)
    lod2_solids: list[tuple[np.ndarray, int]] = []
    zone_lod2_idx: dict[int, int] = {}
    primary_l2_fp: Polygon | None = None
    l2_wing_fps: list[Polygon] = []
    if not is_stade_stand:
        l2_simp = 0.35 if is_mauer else (2.2 if (micro_zone in (MICRO_FORTRESS, MICRO_CIVIC, MICRO_OLD_TOWN) or u_up in HERO_LANDMARK_UUIDS) else 4.5)
        l2_wings = plinth_fps[:1] if (u_up == UUID_VALERE) else (plinth_fps if micro_zone in (MICRO_FORTRESS, MICRO_CIVIC) else plinth_fps[:1])
        for w_idx_l2, pfp in enumerate(l2_wings):
            eff_w_l2 = 2.0 * pfp.area / max(1.0, pfp.length)
            l2_tol = l2_simp if (not is_mauer and eff_w_l2 >= 2.2) else min(l2_simp, max(0.20, 0.35 * eff_w_l2))
            l2_fp = pfp.simplify(l2_tol, preserve_topology=True)
            l2_fp = _clean_polygon_2d(l2_fp if isinstance(l2_fp, Polygon) else pfp, min_area=1.0) or pfp
            l2_fp = _bevel_acute_needles(l2_fp, min_angle_deg=22.0, min_tip_width=0.75)
            if _count_acute_wall_needles(l2_fp) > 0:
                l2_fp_fb = _bevel_acute_needles(pfp, min_angle_deg=22.0, min_tip_width=0.75)
                l2_fp = l2_fp_fb if _count_acute_wall_needles(l2_fp_fb) == 0 else pfp
            l2_wing_fps.append(l2_fp)
            if w_idx_l2 == 0:
                primary_l2_fp = l2_fp

    def _extrude_lod2_body_solids(final_eave_y: float) -> None:
        if is_stade_stand or not l2_wing_fps:
            return
        plinth_h_l2 = max(0.0, plinth_top_y - plinth_bot_y)
        terrain_drop_l2 = max(0.0, terrain_max_y - terrain_min_y)
        final_wall_h = max(0.0, final_eave_y - plinth_top_y)
        split_lod2_plinth = (
            not is_hero_preserve
            and final_wall_h >= 1.2
            and plinth_h_l2 >= 1.2
            and pal["wall"] not in (
                PAL_CONCRETE_SLAB,
                PAL_FORTRESS_STONE,
                PAL_SCORCHED_STONE,
                PAL_DRY_STONE_WALL,
                PAL_PLINTH_STONE,
            )
            and (plinth_h_l2 > 6.8 or (plinth_top_y - terrain_min_y) > 2.2 or terrain_drop_l2 > 5.0)
        )
        for l2_fp in l2_wing_fps:
            if split_lod2_plinth:
                l2_plinth_h = max(1.0, plinth_top_y - plinth_bot_y)
                l2_p_t, _, _, _ = extrude_2d_poly_prism(
                    np.array([0.0, plinth_bot_y, 0.0]), u_xz, v_xz, n_up, fp_to_uv(l2_fp),
                    0.0, l2_plinth_h,
                    mat_top=PAL_CONCRETE_SLAB, mat_bot=PAL_CONCRETE_SLAB, mat_side=PAL_CONCRETE_SLAB,
                )
                lod2_solids.append((l2_p_t, PAL_CONCRETE_SLAB))

                l2_wall_h = max(1.0, final_eave_y - plinth_top_y - 0.02)
                l2_w_t, _, _, _ = extrude_2d_poly_prism(
                    np.array([0.0, plinth_top_y, 0.0]), u_xz, v_xz, n_up, fp_to_uv(l2_fp),
                    0.0, l2_wall_h,
                    mat_top=pal["wall"], mat_bot=pal["wall"], mat_side=pal["wall"],
                )
                lod2_solids.append((l2_w_t, pal["wall"]))
            else:
                lod2_body_h = max(1.0, final_eave_y - plinth_bot_y - 0.02)
                l2_t, _, _, _ = extrude_2d_poly_prism(
                    np.array([0.0, plinth_bot_y, 0.0]), u_xz, v_xz, n_up, fp_to_uv(l2_fp),
                    0.0, lod2_body_h,
                    mat_top=pal["wall"], mat_bot=pal["wall"], mat_side=pal["wall"],
                )
                lod2_solids.append((l2_t, pal["wall"]))

    # Early exit for low/underground single-zone structures
    is_low_flat_slab = (objektart == "Unterirdisches Gebaeude") or (
        raw_max_y - raw_min_y < 1.3 and not is_canopy_only
    )
    if wall_h < 0.9 and not is_stade_stand and is_low_flat_slab:
        _extrude_lod2_body_solids(eave_y)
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
            packed_roof_rgb555=packed_roof_rgb555,
            roof_pal=int(pal["roof"]),
            wall_pal=int(pal["wall"]),
            roof_rgb_srgb=roof_rgb_srgb,
        )

    # 2. Precompute Roof Zones so we know exact zone budget (keep spires & multi-wing roofs intact!)
    sorciers_hoard_fp: Polygon | None = None
    if u_up == UUID_TOUR_DES_SORCIERS:
        hb = plinth_fp.buffer(0.42, join_style="bevel")
        sorciers_hoard_fp = _clean_polygon_2d(hb if isinstance(hb, Polygon) else plinth_fp, min_area=4.0) or plinth_fp

    if is_mauer or is_tourbillon_keep or objektart == "Unterirdisches Gebaeude":
        max_roofs = 0
    elif is_stade_stand:
        max_roofs = 1
    elif micro_zone in (MICRO_FORTRESS, MICRO_CIVIC):
        max_roofs = 8
    elif micro_zone == MICRO_OLD_TOWN and plinth_fp.area >= 380.0:
        max_roofs = 6
    else:
        max_roofs = 4

    # For 0-WallBay open canopies, skip LiDAR plane refitting so outlier tree/mast
    # points never push a canopy slab > 5.0m above its plinth (SionCityCatalogTests invariant).
    effective_c6_pts = None if is_canopy_only else filt_lidar_pts

    roof_plane_info: list[tuple[Polygon, float, float]] = []
    stepback_volumes: list[tuple[Polygon, float, float]] = []
    auto_eave_out: list[float] = []
    auto_gable_min_eave_y: float | None = None
    if is_stade_stand:
        roof_items = _build_roof_zones(
            [plinth_fp], eave_y, bldg_center_xz, pal, max_roofs, micro_zone, objektart,
            lidar_c6_pts=effective_c6_pts,
            clip_to_footprint=True,
            plinth_top_y=plinth_top_y,
        )
    elif sorciers_hoard_fp is not None:
        roof_items = _build_roof_zones(
            [sorciers_hoard_fp], eave_y, bldg_center_xz, pal, max_roofs, micro_zone, objektart,
            allow_eave_lift=True,
            lidar_c6_pts=effective_c6_pts,
            clip_to_footprint=True,
            plinth_top_y=plinth_top_y,
        )
    else:
        if (not is_hero_preserve or (micro_zone == MICRO_FORTRESS and u_up != UUID_VALERE)) and not is_canopy_only and not is_mauer and not is_tourbillon_keep:
            auto_gable_min_eave_y = plinth_top_y + (1.2 if micro_zone == MICRO_FORTRESS else 1.5)
        roof_items = _build_roof_zones(
            [plinth_fp], eave_y, bldg_center_xz, pal, max_roofs, micro_zone, objektart,
            lidar_c6_pts=effective_c6_pts,
            clip_to_footprint=False,
            auto_gable_min_eave_y=auto_gable_min_eave_y,
            out_auto_eave_y=auto_eave_out if auto_gable_min_eave_y is not None else None,
            out_plane_info=roof_plane_info if auto_gable_min_eave_y is not None else None,
            out_stepback_volumes=stepback_volumes if auto_gable_min_eave_y is not None else None,
            plinth_top_y=plinth_top_y,
        )

    # Only use flat-roof macro structure when raw Class 6 LiDAR confirms a flat horizontal deck (p90 - p10 <= 0.45m).
    lidar_flat_median_y: float | None = None
    lidar_confirms_flat = True
    if not is_stade_stand and not is_canopy_only and effective_c6_pts is not None and len(effective_c6_pts) >= 12:
        fp_inner = _clean_polygon_2d(plinth_fp.buffer(-0.6), min_area=1.0) or plinth_fp
        in_flat = shapely.contains_xy(fp_inner, effective_c6_pts[:, 0], effective_c6_pts[:, 2])
        flat_pts = effective_c6_pts[in_flat]
        if len(flat_pts) >= 12:
            flat_floor_y = min(eave_y, auto_eave_out[0]) - 1.5 if auto_eave_out else (eave_y - 1.5)
            f_hi = flat_pts[flat_pts[:, 1] >= max(plinth_top_y + 1.0, flat_floor_y)]
            if len(f_hi) >= 12:
                spread = float(np.percentile(f_hi[:, 1], 90) - np.percentile(f_hi[:, 1], 10))
                if spread > 0.45:
                    lidar_confirms_flat = False
                else:
                    lidar_flat_median_y = float(np.median(f_hi[:, 1]))

    is_flat_roof_macro = lidar_confirms_flat and _is_flat_roof_eligible(
        objektart=objektart,
        micro_zone=micro_zone,
        u_up=u_up,
        wall_h=wall_h,
        roof_items=roof_items,
        plinth_fp=plinth_fp,
        is_mauer=is_mauer,
        is_stade_stand=is_stade_stand,
        is_canopy_only=is_canopy_only,
        is_low_flat_slab=is_low_flat_slab,
        is_tourbillon_crenellated=is_tourbillon_crenellated,
        sorciers_hoard_fp=sorciers_hoard_fp,
    )
    if is_flat_roof_macro and lidar_flat_median_y is not None:
        is_flat_roof_macro = False
        roof_plane_info.clear()
        stepback_volumes.clear()
        auto_eave_out.clear()
        roof_items = _build_roof_zones(
            [plinth_fp], lidar_flat_median_y - 0.12, bldg_center_xz, pal, max_roofs, micro_zone, objektart,
            lidar_c6_pts=effective_c6_pts,
            clip_to_footprint=True,
            auto_gable_min_eave_y=auto_gable_min_eave_y,
            out_auto_eave_y=auto_eave_out if auto_gable_min_eave_y is not None else None,
            plinth_top_y=plinth_top_y,
        )
        if lidar_flat_median_y - 0.12 >= plinth_top_y + 1.5:
            eave_y = float(lidar_flat_median_y - 0.12)
            wall_h = max(0.0, eave_y - plinth_top_y)
    # For 0-WallBay open canopies, clamp any fitted roof vertex > plinth_top_y + 4.85m
    if is_canopy_only and roof_items:
        canopy_y_cap = float(plinth_top_y + 4.85)
        clamped_items = []
        for r_ren, r_col, r_c3 in roof_items:
            if len(r_ren[0]) > 0 and float(r_ren[0][:, :, 1].max()) > canopy_y_cap:
                r_max = float(r_ren[0][:, :, 1].max())
                r_min = float(r_ren[0][:, :, 1].min())
                dy_cap = canopy_y_cap - r_max
                if r_min + dy_cap >= plinth_top_y + 0.05:
                    delta_c = np.array([0.0, dy_cap, 0.0], dtype=np.float64)
                    r_ren = (r_ren[0] + delta_c, r_ren[1], r_ren[2], r_ren[3])
                    r_col = r_ren
                    r_c3 = r_c3 + delta_c
            clamped_items.append((r_ren, r_col, r_c3))
        roof_items = clamped_items
    flat_roof_l2_solids: list[tuple[np.ndarray, int]] = []
    if not is_flat_roof_macro and auto_eave_out:
        # Commit single-authority eave height from the dominant LiDAR roof cluster soffit
        eave_y = max(plinth_top_y + 1.5, float(auto_eave_out[0]))
        wall_h = max(0.0, eave_y - plinth_top_y)
    raw_eave_y_for_l2 = eave_y
    if is_flat_roof_macro:
        raw_eave_y = eave_y
        recess = 0.22 if wall_h >= 3.0 else 0.14
        deck_base_y = raw_eave_y - recess
        deck_top_y = deck_base_y + 0.18
        max_top_y = min(raw_eave_y + 0.68, raw_max_y + 0.68) if raw_eave_y <= raw_max_y + 0.10 else raw_eave_y + 0.68
        if max_top_y >= deck_top_y + 0.36 and (deck_base_y - plinth_top_y) >= 1.6:
            fr_render, fr_col, flat_roof_l2_solids, fr_c3 = _build_flat_roof_macro_parts(
                plinth_fp, deck_base_y, deck_top_y, raw_eave_y, max_top_y, pal, micro_zone, b_hash,
                l2_body_fp=primary_l2_fp,
            )
            roof_items = [(fr_render, fr_col, fr_c3)]
            eave_y = deck_base_y
            wall_h = max(0.0, eave_y - plinth_top_y)
        else:
            is_flat_roof_macro = False
    _extrude_lod2_body_solids(raw_eave_y_for_l2 if is_flat_roof_macro else eave_y)
    n_roofs = len(roof_items)
    tier_coverage_layers: list[tuple[Polygon, float, float]] = []
    tier_roof_plate_layers: list[tuple[Polygon, float, float]] = []
    support_surface_layers: list[tuple[Polygon, float]] = [(plinth_fp, float(plinth_top_y))]
    stepback_support_decks: list[tuple[Polygon, float]] = []
    for rp_info, rsof_info, rtop_info in roof_plane_info:
        if (rtop_info - rsof_info) <= 0.45 and rp_info.area >= 4.0:
            stepback_support_decks.append((rp_info, float(rtop_info)))

    # 3. Stade de Tourbillon stepped stands OR generic Canopy / Open Shed
    sb_all_wall_idxs: set[int] = set()
    stepback_enclosure_layers: list[tuple[Polygon, float, float, list[int]]] = []
    if is_stade_stand:
        _build_stade_stand_zones(
            plinth_fp, plinth_top_y, eave_y, plinth_bit, roof_items, pal, add_zone, lod2_solids
        )
    elif is_canopy_only or wall_h < 1.2:
        # Support canopy roofs with central pier + perimeter corner/roof support columns
        minx, minz, maxx, maxz = plinth_fp.bounds
        cw = max(0.6, min(2.4, (maxx - minx) * 0.22))
        cd = max(0.6, min(2.4, (maxz - minz) * 0.22))
        max_roof_top_canopy = max(
            (float(rr_p[0][:, :, 1].max()) for rr_p, _, _ in roof_items if len(rr_p[0]) > 0),
            default=eave_y,
        )
        core_top = max(plinth_top_y + 0.8, min(eave_y, max_roof_top_canopy - 0.02))

        def _roof_y_at_xz(px: float, pz: float) -> float | None:
            hits: list[float] = []
            for rr_p, _, _ in roof_items:
                tris = rr_p[0]
                for tri in tris:
                    ax, az = float(tri[0, 0]), float(tri[0, 2])
                    bx, bz = float(tri[1, 0]), float(tri[1, 2])
                    cx_, cz_ = float(tri[2, 0]), float(tri[2, 2])
                    if px < min(ax, bx, cx_) - 0.12 or px > max(ax, bx, cx_) + 0.12:
                        continue
                    if pz < min(az, bz, cz_) - 0.12 or pz > max(az, bz, cz_) + 0.12:
                        continue
                    det = (bz - cz_) * (ax - cx_) + (cx_ - bx) * (az - cz_)
                    if abs(det) < 1e-8:
                        continue
                    l1 = ((bz - cz_) * (px - cx_) + (cx_ - bx) * (pz - cz_)) / det
                    l2 = ((cz_ - az) * (px - cx_) + (ax - cx_) * (pz - cz_)) / det
                    l3 = 1.0 - l1 - l2
                    if l1 >= -0.08 and l2 >= -0.08 and l3 >= -0.08:
                        y_val = l1 * float(tri[0, 1]) + l2 * float(tri[1, 1]) + l3 * float(tri[2, 1])
                        hits.append(y_val)
            return min(hits) if hits else None

        ctr_roof_y = _roof_y_at_xz(fp_cx, fp_cz)
        ctr_top = max(plinth_top_y + 0.8, ctr_roof_y - 0.02) if ctr_roof_y is not None else core_top
        core_parts_list = [
            make_box_prism(
                np.array([fp_cx, plinth_top_y, fp_cz]), u_xz, v_xz, n_up,
                -cw * 0.5, cw * 0.5, -cd * 0.5, cd * 0.5, 0.0, ctr_top - plinth_top_y,
                pal["slab"], pal["slab"], pal["trim"],
            )
        ]

        post_pts: list[tuple[float, float, float]] = []
        if is_canopy_only and roof_items:
            post_base_fp = primary_l2_fp if primary_l2_fp is not None else plinth_fp
            inset_fp = _clean_polygon_2d(post_base_fp.buffer(-0.42, join_style="bevel"), min_area=0.4) or post_base_fp
            ext_ring = list(inset_fp.exterior.coords)[:-1]
            cand_pts: list[tuple[float, float]] = []
            for vx_p, vz_p in ext_ring:
                if not cand_pts or all(math.hypot(vx_p - qx, vz_p - qz) >= 1.6 for qx, qz in cand_pts):
                    cand_pts.append((float(vx_p), float(vz_p)))
                if len(cand_pts) >= 6:
                    break
            for px_c, pz_c in cand_pts:
                ry_c = _roof_y_at_xz(px_c, pz_c)
                ptop = max(plinth_top_y + 0.8, ry_c - 0.02) if ry_c is not None else core_top
                post_pts.append((px_c, pz_c, ptop))

            for rr_p, _, rc3 in roof_items:
                rpts = rr_p[0].reshape(-1, 3)
                rx0, rz0 = float(rpts[:, 0].min()), float(rpts[:, 2].min())
                rx1, rz1 = float(rpts[:, 0].max()), float(rpts[:, 2].max())
                ry0 = float(rpts[:, 1].min())
                covered = (
                    (fp_cx + cw * 0.5 >= rx0 and rx1 >= fp_cx - cw * 0.5 and fp_cz + cd * 0.5 >= rz0 and rz1 >= fp_cz - cd * 0.5 and ctr_top >= ry0 - 0.35)
                    or any(
                        px_p + 0.22 >= rx0 and rx1 >= px_p - 0.22 and pz_p + 0.22 >= rz0 and rz1 >= pz_p - 0.22 and pt_top >= ry0 - 0.35
                        for px_p, pz_p, pt_top in post_pts
                    )
                )
                if not covered:
                    ax_p, az_p = float(rc3[0]), float(rc3[2])
                    ry_a = _roof_y_at_xz(ax_p, az_p)
                    ptop_a = max(plinth_top_y + 0.8, ry_a - 0.02) if ry_a is not None else max(plinth_top_y + 0.8, ry0 - 0.02)
                    post_pts.append((ax_p, az_p, ptop_a))

        for px_p, pz_p, pt_top in post_pts:
            if pt_top > plinth_top_y + 0.40:
                post_bot_y = min(plinth_top_y, pt_top - 1.30)
                p_box = make_box_prism(
                    np.array([px_p, post_bot_y, pz_p]), u_xz, v_xz, n_up,
                    -0.20, 0.20, -0.20, 0.20, 0.0, pt_top - post_bot_y,
                    pal["trim"], pal["trim"], pal["trim"],
                )
                core_parts_list.append(p_box)
                lod2_solids.append((p_box[0], pal["trim"]))

        core_parts = _concat_parts(core_parts_list)
        core_idx = add_zone(ZONE_INTERIOR_CORE, pal["plinth_class"], 0, plinth_bit, core_parts, core_parts)
        core_bit = 1 << core_idx
        for r_render, r_col, _ in roof_items:
            if len(zones) >= MAX_ZONES_PER_BUILDING:
                break
            r_idx = add_zone(ZONE_ROOF_SEGMENT, pal["roof_class"], ZONE_FLAG_EXTERIOR, core_bit, r_render, r_render)
            lod2_solids.append((r_render[0], pal["roof"]))
            zone_lod2_idx[r_idx] = len(lod2_solids) - 1
    else:
        # 4. Standard Multi-Story Decomposition (Core + WallBays + FloorSlabs + Roofs)
        if is_hero_preserve:
            story_h_target = 3.8 if micro_zone == MICRO_FORTRESS else 3.1
        elif micro_zone == MICRO_RONQUOZ:
            story_h_target = 4.0
        else:
            story_h_target = 3.1

        n_stories = max(1, int(round(wall_h / story_h_target)))
        hero_zone = micro_zone in (MICRO_OLD_TOWN, MICRO_FORTRESS, MICRO_CIVIC)
        raw_bays_len = max(3, len(plinth_fp.exterior.coords) - 1)

        # Reserve zone headroom for stepback volumes, crenellations, or clocktower lanterns
        extra_reserve = (
            8 if is_tourbillon_crenellated else (
                4 if u_up in (UUID_HOTEL_DE_VILLE, UUID_TOUR_DES_SORCIERS) else (
                    8 if stepback_volumes else 0
                )
            )
        )
        avail_for_stories = max(6, MAX_ZONES_PER_BUILDING - (2 + n_roofs + extra_reserve))
        if is_hero_preserve:
            max_tiers = 4 if wall_h >= 25.0 else (3 if (hero_zone and wall_h >= 12.5) else (2 if ((hero_zone and wall_h >= 6.8) or wall_h >= 10.5) else 1))
            n_tiers = min(n_stories, max_tiers, max(1, avail_for_stories // max(4, min(raw_bays_len + 1, 5))))
            n_tiers = max(1, n_tiers)
            max_bays_per_tier = max(3, min(5 if hero_zone else 4, (avail_for_stories // n_tiers) - 1))
        else:
            # Cut 20a Option A: 1 floor = 1 structural tier (simplify max_bays_per_tier first on tall buildings)
            n_tiers = max(1, min(n_stories, max(1, avail_for_stories // 4)))
            max_bays_per_tier = max(3, min(5 if hero_zone else 4, (avail_for_stories // n_tiers) - 1))

        perim = float(plinth_fp.exterior.length)
        base_bay_len = 15.0 if hero_zone else (22.0 if (is_mauer or micro_zone == MICRO_RONQUOZ or perim > 70.0) else 20.0)
        bay_chains = _partition_ring_into_wall_chains(plinth_fp, max_bays_per_tier, base_bay_len, subdivide_long=hero_zone)

        # 4a. InteriorCore zone (spans full height plinth_top_y .. eave_y - 0.15)
        minx, minz, maxx, maxz = plinth_fp.bounds
        cw = max(0.8, min(3.0, (maxx - minx) * 0.24))
        cd = max(0.8, min(3.0, (maxz - minz) * 0.24))
        core_h = max(0.8, wall_h - 0.15)
        core_cx, core_cz = fp_cx, fp_cz
        if is_tourbillon_keep:
            # Place keep core inside the solid eastern gatehouse section of the ring instead of open courtyard
            rp_k = plinth_fp.representative_point()
            core_cx, core_cz = rp_k.x, rp_k.y
            cw = min(cw, 2.0)
            cd = min(cd, 2.0)
        core_parts = make_box_prism(
            np.array([core_cx, plinth_top_y, core_cz]), u_xz, v_xz, n_up,
            -cw * 0.5, cw * 0.5, -cd * 0.5, cd * 0.5, 0.0, core_h,
            pal["slab"], pal["slab"], pal["interior"],
            ao_front=185, ao_back=185, ao_side=185,
        )
        core_idx = add_zone(ZONE_INTERIOR_CORE, pal["plinth_class"], 0, plinth_bit, core_parts, core_parts)
        core_bit = 1 << core_idx

        wall_thick = 2.1 if is_tourbillon_keep else (0.85 if is_mauer else (0.68 if micro_zone == MICRO_FORTRESS else 0.45))
        slab_inset = min(wall_thick * 0.45, 0.20) if is_hero_preserve else max(wall_thick, 0.25)
        slab_polys_uv: list[Polygon] = []
        slab_polys_xz: list[Polygon] = []
        if not is_mauer and not is_tourbillon_keep:
            for pfp in (plinth_fp,):
                cavity = pfp.buffer(-slab_inset, join_style="bevel")
                if not isinstance(cavity, (Polygon, MultiPolygon)) or cavity.is_empty:
                    if is_hero_preserve:
                        cavity = pfp.buffer(-0.05, join_style="bevel")
                    else:
                        cavity = None
                if cavity is None or not isinstance(cavity, (Polygon, MultiPolygon)) or cavity.is_empty:
                    continue
                geoms = list(cavity.geoms) if hasattr(cavity, "geoms") else [cavity]
                valid_geoms = [_clean_polygon_2d(g, min_area=0.6) for g in geoms if isinstance(g, Polygon)]
                valid_geoms = [g for g in valid_geoms if g is not None]
                if not valid_geoms and is_hero_preserve:
                    valid_geoms = [pfp]
                kept_geoms: list[Polygon] = []
                for vg in valid_geoms:
                    if not vg.interiors:
                        simp_tol = 0.35 if hero_zone else 0.50
                        vg_s = _clean_polygon_2d(
                            vg.simplify(simp_tol, preserve_topology=True).intersection(cavity), min_area=0.6
                        )
                        if vg_s is not None:
                            vg = vg_s
                    if not kept_geoms or all(vg.distance(k) > 0.15 for k in kept_geoms):
                        kept_geoms.append(vg)
                for vg in kept_geoms:
                    slab_polys_xz.append(vg)
                    slab_polys_uv.append(fp_to_uv(vg))
        slab_thick = 0.28

        def _is_internal_roof_cheek_edge(sa_2d: np.ndarray, sb_2d: np.ndarray, fp_outer: Polygon, tol: float = 0.55) -> bool:
            mid_pt = shapely.geometry.Point(0.5 * float(sa_2d[0] + sb_2d[0]), 0.5 * float(sa_2d[1] + sb_2d[1]))
            if float(fp_outer.exterior.distance(mid_pt)) <= tol:
                return False
            for hole in fp_outer.interiors:
                if float(hole.distance(mid_pt)) <= tol:
                    return False
            return True

        def _edge_roof_soffit_y(
            sa_2d: np.ndarray,
            sb_2d: np.ndarray,
            y_top_cur: float,
            min_roof_y: float | None = None,
            ref_fp: Polygon | None = None,
        ) -> float | None:
            if not roof_plane_info:
                return None
            dv = sb_2d - sa_2d
            elen = float(np.linalg.norm(dv))
            if elen < 0.20:
                return None
            t_vec = dv / elen
            # Pick inward normal using reference polygon containment so ring winding never flips us outside
            check_fp = ref_fp if ref_fp is not None else plinth_fp
            n_cand = np.array([-t_vec[1], t_vec[0]], dtype=np.float64)
            mid = 0.5 * (sa_2d + sb_2d)
            if not check_fp.contains(shapely.geometry.Point(float(mid[0] + n_cand[0] * 0.25), float(mid[1] + n_cand[1] * 0.25))):
                n_cand = -n_cand
            in_d = min(0.65, max(0.35, wall_thick))
            p0 = sa_2d + t_vec * min(0.15, elen * 0.15)
            p1 = sb_2d - t_vec * min(0.15, elen * 0.15)
            strip = Polygon([
                (float(p0[0]), float(p0[1])),
                (float(p1[0]), float(p1[1])),
                (float(p1[0] + n_cand[0] * in_d), float(p1[1] + n_cand[1] * in_d)),
                (float(p0[0] + n_cand[0] * in_d), float(p0[1] + n_cand[1] * in_d)),
            ])
            if not strip.is_valid or strip.area < 1e-4:
                return None
            min_sof: float | None = None
            strip_area = float(strip.area)
            mid_in = shapely.geometry.Point(float(mid[0] + n_cand[0] * min(0.45, in_d * 0.7)), float(mid[1] + n_cand[1] * min(0.45, in_d * 0.7)))
            y_floor_chk = (min_roof_y + 0.50) if min_roof_y is not None else (plinth_top_y + 0.6)
            # Do not cap a wall strip by a lower-wing roof if a distinct upper-story roof sits above y_top_cur here
            has_hi_strip = any(
                rp.area >= 3.5 and rsof >= y_top_cur - 0.25 and rtop >= y_top_cur + 0.35
                and (rp.contains(mid_in) or float(rp.intersection(strip).area) >= 0.45 * strip_area)
                for rp, rsof, rtop in roof_plane_info
            )
            if has_hi_strip:
                return None
            for r_poly, r_sof, r_top in roof_plane_info:
                if r_poly.area < 3.5 or r_top < y_floor_chk or (r_top - r_sof) > 8.0:
                    continue
                if r_sof >= y_top_cur - 0.01:
                    continue
                if r_poly.contains(mid_in) or float(r_poly.intersection(strip).area) >= 0.45 * strip_area:
                    if min_sof is None or r_sof < min_sof:
                        min_sof = r_sof
            return min_sof

        tier_h = wall_h / n_tiers
        prev_bay_indices: list[int] = []
        prev_bay_mids: list[np.ndarray] = []
        prev_bay_by_bi: dict[int, int] = {}
        all_tier_supports_mask = plinth_bit | core_bit
        prev_slab_idx: int | None = None
        is_arcade_hero = (u_up == UUID_GARE_SBB)
        use_slope_grounding = (not is_hero_preserve) and (not is_stade_stand) and (not is_mauer) and (not is_tourbillon_keep)
        band0_roof_zone_idxs: list[int] = []
        stories_capped_early = False
        max_emitted_wall_y = float(plinth_top_y)

        bay_subsegs_by_bi: list[list[dict]] = []
        if use_slope_grounding:
            for b_i, chain_pts in enumerate(bay_chains):
                subs: list[dict] = []
                for ei in range(len(chain_pts) - 1):
                    sa_e = np.array(chain_pts[ei], dtype=np.float64)
                    sb_e = np.array(chain_pts[ei + 1], dtype=np.float64)
                    is_arc_edge = is_arcade_hero and len(chain_pts) == 2 and float(np.linalg.norm(sb_e - sa_e)) >= 5.0 and b_i in (0, 1, 2)
                    edge_subs = _subdivide_edge_slope(
                        sa_e, sb_e, plinth_fp, ground_edge_fn, allow_subdivide=not is_arc_edge
                    )
                    for ss in edge_subs:
                        if ss["seg_ground_y"] > base_plinth_top_y + 0.08 and not is_arc_edge:
                            _append_retaining_plinth_band(ss["sa"], ss["sb"], ss["n_out"], ss["seg_ground_y"], wall_thick)
                        subs.append(ss)
                bay_subsegs_by_bi.append(subs)

        def _assemble_stepped_zone(
            surv_subs: list[dict],
            fp_poly: Polygon,
            w_thick: float,
            tot_wall_h: float,
            is_multi_orig: bool,
            allow_win_fn,
            is_roof_cheek: bool = False,
        ) -> tuple[
            tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray],
            tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray],
            bool,
            list[ConstructiveSegmentRecord],
        ]:
            # Group contiguous sub-segments with matching (seg_y_bot, eff_top, is_ground_entry)
            runs: list[list[dict]] = []
            for ss in surv_subs:
                if (
                    runs
                    and abs(runs[-1][-1]["seg_y_bot"] - ss["seg_y_bot"]) <= 0.04
                    and abs(runs[-1][-1]["eff_top"] - ss["eff_top"]) <= 0.04
                    and runs[-1][-1]["is_ground_entry"] == ss["is_ground_entry"]
                    and float(np.linalg.norm(runs[-1][-1]["sb"] - ss["sa"])) < 0.05
                ):
                    runs[-1].append(ss)
                else:
                    runs.append([ss])

            r_list: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = []
            c_list: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = []
            any_hw = False
            zone_segs: list[ConstructiveSegmentRecord] = []
            placed_runs: list[tuple[float, float, float, float, float, float]] = []

            for r_idx, run in enumerate(runs):
                run_yb = float(run[0]["seg_y_bot"])
                run_yt = float(run[0]["eff_top"])
                run_ge = bool(run[0]["is_ground_entry"])
                # Guarantee >= 5cm Y separation from any overlapping/adjacent run in the same zone (prevents int16 non-manifold edges)
                run_yb_mesh = run_yb
                run_yt_mesh = run_yt
                r_pts_2d = [run[0]["sa"]] + [ss["sb"] for ss in run]
                rx0 = min(float(p[0]) for p in r_pts_2d)
                rz0 = min(float(p[1]) for p in r_pts_2d)
                rx1 = max(float(p[0]) for p in r_pts_2d)
                rz1 = max(float(p[1]) for p in r_pts_2d)
                for _ in range(64):
                    clash_b = False
                    clash_t = False
                    for px0, pz0, px1, pz1, p_yb, p_yt in placed_runs:
                        near = not (rx1 + 0.85 < px0 or px1 + 0.85 < rx0 or rz1 + 0.85 < pz0 or pz1 + 0.85 < rz0)
                        if near:
                            if abs(p_yb - run_yb_mesh) < 0.045 or abs(p_yt - run_yb_mesh) < 0.045:
                                clash_b = True
                            if abs(p_yt - run_yt_mesh) < 0.045 or abs(p_yb - run_yt_mesh) < 0.045:
                                clash_t = True
                    if not clash_b and not clash_t:
                        break
                    if clash_b:
                        run_yb_mesh += 0.048
                    if clash_t:
                        run_yt_mesh += 0.048
                if run_yt_mesh - run_yb_mesh < 0.35:
                    run_yt_mesh = run_yb_mesh + 0.40
                placed_runs.append((rx0, rz0, rx1, rz1, run_yb_mesh, run_yt_mesh))

                if len(run) == 1 and (not is_multi_orig or float(np.linalg.norm(run[0]["sb"] - run[0]["sa"])) >= 0.25):
                    ss0 = run[0]
                    sa_s, sb_s = ss0["sa"], ss0["sb"]
                    slen = float(np.linalg.norm(sb_s - sa_s))
                    if is_roof_cheek:
                        omit_r = False
                        want_w = False
                    else:
                        omit_r = is_kit_covered_wall_bay(
                            micro_zone, u_up, slen, run_yt - run_yb,
                            is_exterior=True, is_hero=is_mauer, mat_class=pal["wall_class"],
                            name=name, arch_style=arch_style,
                        )
                        want_w = allow_win_fn(slen, omit_r)
                    w_meta: list[tuple[int, int, int, float, float, float, float]] = []
                    rp_s, cp_s, hw_s = _build_wall_bay_geometry(
                        sa_s, sb_s, slen, run_yb_mesh, run_yt_mesh, w_thick, pal, micro_zone,
                        allow_details=want_w, out_win_meta=w_meta, omit_render=omit_r,
                    )
                    if len(rp_s[0]) > 0:
                        r_list.append(rp_s)
                    if len(cp_s[0]) > 0:
                        c_list.append(cp_s)
                    any_hw = any_hw or hw_s
                    if slen >= 0.45 and (run_yt - run_yb) >= 0.4:
                        if is_roof_cheek:
                            w_ovr = None
                            p_cols = 0
                            s_fl = 0
                        else:
                            w_ovr = w_meta[0] if w_meta else None
                            p_cols = compute_procedural_window_cols(
                                slen, run_yt - run_yb, micro_zone, arch_style, pal["wall_class"], pal["wall"], hw_s,
                                total_wall_h=tot_wall_h,
                            )
                            s_fl = CONSTRUCTIVE_FLAG_IS_EXTERIOR
                            if w_ovr is not None:
                                s_fl |= CONSTRUCTIVE_FLAG_HAS_CUSTOM_WIN
                            if run_ge:
                                s_fl |= CONSTRUCTIVE_FLAG_GROUND_ENTRY
                        zone_segs.append(ConstructiveSegmentRecord(
                            zone_index=-1, seg_index=0,
                            out_ax=float(sb_s[0]), out_az=float(sb_s[1]),
                            out_bx=float(sa_s[0]), out_bz=float(sa_s[1]),
                            u_min_inner_delta=0.0, u_max_inner_delta=0.0,
                            wall_thick_m=float(w_thick),
                            y_bot=run_yb, y_top=run_yt,
                            proc_win_cols=p_cols, structural_flags=s_fl, win_override=w_ovr,
                        ))
                else:
                    run_pts = [(float(run[0]["sa"][0]), float(run[0]["sa"][1]))] + [
                        (float(ss["sb"][0]), float(ss["sb"][1])) for ss in run
                    ]
                    kept_r: list[Polygon] = []
                    cp_r = _build_multi_edge_wall_bay_geometry(
                        run_pts, fp_poly, run_yb_mesh, run_yt_mesh, w_thick, pal, out_kept_polys=kept_r
                    )
                    segs_r = _extract_segments_from_2d_polys(
                        kept_r, fp_poly, run_yb_mesh, run_yt_mesh,
                        micro_zone, arch_style, pal["wall_class"], pal["wall"], is_multi_edge=True,
                        total_wall_h=tot_wall_h, source_chain=run_pts,
                    )
                    if is_roof_cheek:
                        rp_r = cp_r
                        for sm in segs_r:
                            sm.y_bot = run_yb
                            sm.y_top = run_yt
                            sm.proc_win_cols = 0
                            sm.structural_flags = 0
                            sm.win_override = None
                    else:
                        rp_r = _build_multi_edge_render_parts(
                            run_pts, segs_r, cp_r, run_yb_mesh, run_yt_mesh, w_thick,
                            pal, micro_zone, u_up, is_mauer, name=name, arch_style=arch_style,
                        )
                        for sm in segs_r:
                            sm.y_bot = run_yb
                            sm.y_top = run_yt
                            if run_ge:
                                sm.structural_flags |= CONSTRUCTIVE_FLAG_GROUND_ENTRY
                    if len(rp_r[0]) > 0:
                        r_list.append(rp_r)
                    if len(cp_r[0]) > 0:
                        c_list.append(cp_r)
                    zone_segs.extend(segs_r)

            for idx_s, sm in enumerate(zone_segs):
                sm.seg_index = idx_s
            r_merged = _separate_and_concat_solid_parts(r_list) if len(r_list) > 1 else (r_list[0] if r_list else _empty_mesh_parts())
            c_merged = _separate_and_concat_solid_parts(c_list) if len(c_list) > 1 else (c_list[0] if c_list else _empty_mesh_parts())
            return r_merged, c_merged, any_hw, zone_segs

        for t_idx in range(n_tiers):
            y0 = plinth_top_y + t_idx * tier_h
            y1 = plinth_top_y + (t_idx + 1) * tier_h
            if is_hero_preserve:
                bay_y_top = y1 - (slab_thick if (not is_mauer and not is_tourbillon_keep) else 0.0)
                if bay_y_top <= y0 + 0.6:
                    bay_y_top = y1
            else:
                bay_y_top = y1

            cur_bay_indices: list[int] = []
            cur_bay_mids: list[np.ndarray] = []
            cur_bay_by_bi: dict[int, int] = {}
            tier_fps_cur: list[Polygon] = [plinth_fp]
            lr_u_tier = None
            tier_slab_polys_uv = slab_polys_uv
            tier_slab_polys_xz = list(slab_polys_xz)
            tier_is_roof_clipped = False
            slab_clip_lr = None
            if roof_plane_info and t_idx >= 1 and not is_mauer and not is_tourbillon_keep:
                hi_roof_polys = [
                    rp for rp, rsof, rtop in roof_plane_info
                    if rp.area >= 3.5 and rsof >= bay_y_top - 0.25 and rtop >= bay_y_top + 0.35
                ]
                hi_roof_u = unary_union(hi_roof_polys) if hi_roof_polys else None
                # Only carve away tier t_idx walls under roofs whose soffit sits at/near y0
                # (leaving < 0.55 m of wall height above y0). Mid-tier roofs (y0 + 0.55 <= rsof < bay_y_top - 0.15)
                # must KEEP their supporting walls below (capped at rsof via _edge_roof_soffit_y) so flat terrace
                # roofs never cantilever over missing walls!
                low_roof_polys = [
                    rp for rp, rsof, rtop in roof_plane_info
                    if rp.area >= 3.5 and rtop >= plinth_top_y + 0.6 and (rtop - rsof) <= 8.0 and rsof < y0 + 0.55
                ]
                if low_roof_polys:
                    lr_u_tier = shapely.make_valid(unary_union([shapely.make_valid(p) for p in low_roof_polys])).buffer(0)
                    if hi_roof_u is not None:
                        hi_roof_u_v = shapely.make_valid(hi_roof_u).buffer(0)
                        lr_u_tier = shapely.make_valid(lr_u_tier.difference(hi_roof_u_v)).buffer(0)
                    plinth_v = shapely.make_valid(plinth_fp).buffer(0) if not plinth_fp.is_valid else plinth_fp
                    if not lr_u_tier.is_empty and float(plinth_v.intersection(lr_u_tier).area) >= 0.50:
                        diff_t = plinth_v.difference(lr_u_tier)
                        d_geoms_t = [g for g in (diff_t.geoms if hasattr(diff_t, "geoms") else [diff_t]) if isinstance(g, Polygon)]
                        cleaned_tfps: list[Polygon] = []
                        for dg in d_geoms_t:
                            dg_s = dg.simplify(0.20, preserve_topology=True)
                            cdg = _clean_polygon_2d(dg_s if isinstance(dg_s, Polygon) else dg, min_area=4.0)
                            if cdg is not None and _is_valid_upper_wall_polygon(cdg, min_area=4.0, min_dim=1.5):
                                cleaned_tfps.append(cdg)
                        if cleaned_tfps:
                            cleaned_tfps.sort(key=lambda g: g.area, reverse=True)
                            tier_fps_cur = cleaned_tfps
                            tier_is_roof_clipped = True
                        else:
                            lr_u_tier = None
                    else:
                        lr_u_tier = None
                # Floor slab at top of tier t_idx (y1 = bay_y_top) still clips against any roof
                # whose soffit is below bay_y_top - 0.15 so upper slabs never poke through mid-tier roofs.
                slab_low_roof_polys = [
                    rp for rp, rsof, rtop in roof_plane_info
                    if rp.area >= 3.5 and rtop >= plinth_top_y + 0.6 and (rtop - rsof) <= 8.0 and rsof < bay_y_top - 0.15
                ]
                if slab_low_roof_polys:
                    slr = shapely.make_valid(unary_union([shapely.make_valid(p) for p in slab_low_roof_polys])).buffer(0)
                    if hi_roof_u is not None:
                        hi_roof_u_v = shapely.make_valid(hi_roof_u).buffer(0)
                        slr = shapely.make_valid(slr.difference(hi_roof_u_v)).buffer(0)
                    plinth_v = shapely.make_valid(plinth_fp).buffer(0) if not plinth_fp.is_valid else plinth_fp
                    if not slr.is_empty and float(plinth_v.intersection(slr).area) >= 0.50:
                        slab_clip_lr = slr

            emitted_clipped_tfp = False
            if tier_is_roof_clipped:
                # Upper tier clipped by lower wing roof: emit ONLY complete closed loops for valid polygons
                # using compact multi-edge chains respecting tier bay budget (never single-edge flaps or zone explosion).
                if (bay_y_top - y0) < 0.50:
                    continue
                rem_budget = max(0, MAX_ZONES_PER_BUILDING - n_roofs - extra_reserve - 1 - len(zones))
                rem_tiers_incl = max(1, n_tiers - t_idx)
                tier_budget = max(3, min(max_bays_per_tier * 2, rem_budget // rem_tiers_incl))
                fit_tfps: list[Polygon] = []
                for tfp in tier_fps_cur:
                    if len(fit_tfps) * 3 + 3 <= min(tier_budget, rem_budget):
                        fit_tfps.append(tfp)
                    elif not fit_tfps and rem_budget >= 3:
                        fit_tfps.append(tfp)
                if fit_tfps:
                    tier_fps_cur = fit_tfps
                n_tfp = max(1, len(tier_fps_cur))
                bays_per_tfp = max(3, min(max_bays_per_tier, tier_budget // n_tfp))
                if prev_slab_idx is not None:
                    tfp_sup = 1 << prev_slab_idx
                    for idx_p in prev_bay_indices:
                        tfp_sup |= (1 << idx_p)
                elif prev_bay_indices:
                    tfp_sup = 0
                    for idx_p in prev_bay_indices:
                        tfp_sup |= (1 << idx_p)
                else:
                    tfp_sup = plinth_bit | core_bit

                carried_prev_subs: list[tuple[LineString, np.ndarray, float, dict]] = []
                if use_slope_grounding:
                    for sub_list in bay_subsegs_by_bi:
                        for sub_prev in sub_list:
                            if sub_prev.get("carried_y_bot") is not None:
                                pa_p, pb_p = sub_prev["sa"], sub_prev["sb"]
                                dv_p = pb_p - pa_p
                                dl_p = float(np.linalg.norm(dv_p))
                                if dl_p >= 0.05:
                                    carried_prev_subs.append((
                                        LineString([(float(pa_p[0]), float(pa_p[1])), (float(pb_p[0]), float(pb_p[1]))]),
                                        dv_p / dl_p,
                                        float(sub_prev["carried_y_bot"]),
                                        sub_prev,
                                    ))

                for tfp in tier_fps_cur:
                    tfp_chain_poly = tfp
                    if len(tfp.exterior.coords) - 1 > bays_per_tfp:
                        tfp_s = _clean_polygon_2d(tfp.simplify(0.35, preserve_topology=True), min_area=4.0)
                        if tfp_s is not None and _is_valid_upper_wall_polygon(tfp_s, min_area=4.0, min_dim=1.5):
                            tfp_chain_poly = tfp_s
                    tfp_chains = _partition_ring_into_wall_chains(tfp_chain_poly, bays_per_tfp, base_bay_len, subdivide_long=False)
                    if len(tfp_chains) < 3:
                        continue
                    max_avail_tfp = MAX_ZONES_PER_BUILDING - n_roofs - extra_reserve - 1 - len(zones)
                    if len(tfp_chains) > max_avail_tfp:
                        stories_capped_early = True
                        continue
                    # Split mixed exterior/internal chains into homogeneous contiguous sub-chains within zone budget
                    split_tagged_tfp: list[tuple[list[tuple[float, float]], bool]] = []
                    for ch_pts in tfp_chains:
                        sub_runs: list[tuple[list[tuple[float, float]], bool]] = []
                        for ei in range(len(ch_pts) - 1):
                            pa_e = np.array(ch_pts[ei], dtype=np.float64)
                            pb_e = np.array(ch_pts[ei + 1], dtype=np.float64)
                            is_int_e = _is_internal_roof_cheek_edge(pa_e, pb_e, plinth_fp)
                            if sub_runs and sub_runs[-1][1] == is_int_e:
                                sub_runs[-1][0].append(ch_pts[ei + 1])
                            else:
                                sub_runs.append(([ch_pts[ei], ch_pts[ei + 1]], is_int_e))
                        split_tagged_tfp.extend(sub_runs)
                    if len(split_tagged_tfp) <= max_avail_tfp:
                        tagged_tfp_chains = split_tagged_tfp
                    else:
                        tagged_tfp_chains = []
                        for ch_pts in tfp_chains:
                            tot_l = 0.0
                            int_l = 0.0
                            for ei in range(len(ch_pts) - 1):
                                pa_e = np.array(ch_pts[ei], dtype=np.float64)
                                pb_e = np.array(ch_pts[ei + 1], dtype=np.float64)
                                el = float(np.linalg.norm(pb_e - pa_e))
                                tot_l += el
                                if _is_internal_roof_cheek_edge(pa_e, pb_e, plinth_fp):
                                    int_l += el
                            tagged_tfp_chains.append((ch_pts, int_l > 0.50 * max(1e-6, tot_l)))
                    staged_tfp_zones: list[tuple] = []
                    consumed_carried_refs: list[dict] = []
                    tfp_failed_open = False
                    for ch_pts, is_cheek_chain in tagged_tfp_chains:
                        if use_slope_grounding:
                            surv_tfp: list[dict] = []
                            for ei in range(len(ch_pts) - 1):
                                sa_e = np.array(ch_pts[ei], dtype=np.float64)
                                sb_e = np.array(ch_pts[ei + 1], dtype=np.float64)
                                for ss in _subdivide_edge_slope(sa_e, sb_e, tfp_chain_poly, ground_edge_fn, allow_subdivide=True):
                                    seg_gy = ss["seg_ground_y"]
                                    eff_top_t = float(bay_y_top)
                                    if roof_plane_info:
                                        seg_sof_t = _edge_roof_soffit_y(ss["sa"], ss["sb"], bay_y_top)
                                        if seg_sof_t is not None and seg_sof_t >= y0 + 0.50:
                                            eff_top_t = min(bay_y_top, seg_sof_t)
                                    if eff_top_t <= seg_gy + 0.35:
                                        continue
                                    seg_yb = max(y0, seg_gy)
                                    matched_carried = False
                                    if carried_prev_subs:
                                        sa_c, sb_c = ss["sa"], ss["sb"]
                                        dv_c = sb_c - sa_c
                                        dl_c = float(np.linalg.norm(dv_c))
                                        if dl_c >= 0.05:
                                            dir_c = dv_c / dl_c
                                            mid_pt_c = shapely.geometry.Point(
                                                0.5 * float(sa_c[0] + sb_c[0]),
                                                0.5 * float(sa_c[1] + sb_c[1]),
                                            )
                                            best_cyb: float | None = None
                                            hit_refs: list[dict] = []
                                            for c_line, c_dir, c_yb, c_ref in carried_prev_subs:
                                                if abs(float(np.dot(dir_c, c_dir))) >= 0.85 and float(c_line.distance(mid_pt_c)) <= 0.45:
                                                    if best_cyb is None or c_yb < best_cyb:
                                                        best_cyb = c_yb
                                                    hit_refs.append(c_ref)
                                            if best_cyb is not None:
                                                seg_yb = min(seg_yb, best_cyb)
                                                matched_carried = True
                                                consumed_carried_refs.extend(hit_refs)
                                    if (not matched_carried) and t_idx == 1 and seg_gy < y0:
                                        mid_e = 0.5 * (ss["sa"] + ss["sb"])
                                        if not prev_bay_mids or min(float(np.linalg.norm(mid_e - pm)) for pm in prev_bay_mids) > 1.2:
                                            if float(plinth_fp.exterior.distance(shapely.geometry.Point(float(mid_e[0]), float(mid_e[1])))) < 0.45:
                                                seg_yb = max(plinth_top_y, seg_gy)
                                    if (eff_top_t - seg_yb) < 0.45:
                                        continue
                                    surv_tfp.append({
                                        "sa": ss["sa"],
                                        "sb": ss["sb"],
                                        "n_out": ss["n_out"],
                                        "seg_y_bot": seg_yb,
                                        "eff_top": eff_top_t,
                                        "is_ground_entry": (seg_yb <= seg_gy + 0.35) or matched_carried,
                                    })
                            if not surv_tfp:
                                tfp_failed_open = True
                                break
                            rp_t, cp_t, hw_t, segs_t = _assemble_stepped_zone(
                                surv_tfp, tfp_chain_poly, wall_thick, wall_h, len(ch_pts) > 2,
                                allow_win_fn=lambda slen, omit_r: False,
                                is_roof_cheek=is_cheek_chain,
                            )
                            if len(cp_t[0]) == 0:
                                tfp_failed_open = True
                                break
                            bmid_t = np.mean([0.5 * (ss["sa"] + ss["sb"]) for ss in surv_tfp], axis=0)
                            staged_tfp_zones.append((rp_t, cp_t, hw_t, segs_t, bmid_t, None, is_cheek_chain))
                        else:
                            if len(ch_pts) == 2:
                                sa_t = np.array(ch_pts[0], dtype=np.float64)
                                sb_t = np.array(ch_pts[1], dtype=np.float64)
                                blen_t = float(np.linalg.norm(sb_t - sa_t))
                                if blen_t < 0.20:
                                    tfp_failed_open = True
                                    break
                                omit_t = False if is_cheek_chain else is_kit_covered_wall_bay(
                                    micro_zone, u_up, blen_t, bay_y_top - y0,
                                    is_exterior=True, is_hero=is_mauer, mat_class=pal["wall_class"],
                                    name=name, arch_style=arch_style,
                                )
                                rp_t, cp_t, hw_t = _build_wall_bay_geometry(
                                    sa_t, sb_t, blen_t, y0, bay_y_top, wall_thick, pal, micro_zone,
                                    allow_details=False, omit_render=omit_t,
                                )
                                bmid_t = 0.5 * (sa_t + sb_t)
                                single_rec = (sa_t, sb_t, blen_t)
                                staged_tfp_zones.append((rp_t, cp_t, hw_t, [], bmid_t, single_rec, is_cheek_chain))
                            else:
                                kept_t: list[Polygon] = []
                                cp_t = _build_multi_edge_wall_bay_geometry(
                                    ch_pts, tfp_chain_poly, y0, bay_y_top, wall_thick, pal, out_kept_polys=kept_t,
                                )
                                if len(cp_t[0]) == 0:
                                    tfp_failed_open = True
                                    break
                                segs_t = _extract_segments_from_2d_polys(
                                    kept_t, tfp_chain_poly, y0, bay_y_top,
                                    micro_zone, arch_style, pal["wall_class"], pal["wall"], is_multi_edge=True,
                                    total_wall_h=wall_h, source_chain=ch_pts,
                                )
                                if is_cheek_chain:
                                    rp_t = cp_t
                                    for sm in segs_t:
                                        sm.proc_win_cols = 0
                                        sm.structural_flags = 0
                                        sm.win_override = None
                                else:
                                    rp_t = _build_multi_edge_render_parts(
                                        ch_pts, segs_t, cp_t, y0, bay_y_top, wall_thick,
                                        pal, micro_zone, u_up, is_mauer, name=name, arch_style=arch_style,
                                    )
                                mp_t = LineString(ch_pts).interpolate(0.5, normalized=True)
                                bmid_t = np.array([mp_t.x, mp_t.y], dtype=np.float64)
                                staged_tfp_zones.append((rp_t, cp_t, False, segs_t, bmid_t, None, is_cheek_chain))
                    if tfp_failed_open or len(staged_tfp_zones) < 3:
                        continue
                    emitted_clipped_tfp = True
                    if consumed_carried_refs:
                        tfp_sup |= plinth_bit
                        for c_ref in consumed_carried_refs:
                            c_ref["carried_y_bot"] = None
                            c_ref["emitted_above_ground"] = True
                    for rp_t, cp_t, hw_t, segs_t, bmid_t, single_rec, is_cheek_chain in staged_tfp_zones:
                        zf_t = 0 if is_cheek_chain else (ZONE_FLAG_EXTERIOR | (ZONE_FLAG_HAS_WINDOWS if hw_t else 0))
                        bz_idx = add_zone(ZONE_WALL_BAY, pal["wall_class"], zf_t, tfp_sup, rp_t, cp_t)
                        cur_bay_indices.append(bz_idx)
                        cur_bay_mids.append(bmid_t)
                        if single_rec is not None:
                            sa_t, sb_t, blen_t = single_rec
                            if blen_t >= 0.45 and (bay_y_top - y0) >= 0.4:
                                if is_cheek_chain:
                                    p_cols_t = 0
                                    s_fl_t = 0
                                else:
                                    p_cols_t = compute_procedural_window_cols(
                                        blen_t, bay_y_top - y0, micro_zone, arch_style, pal["wall_class"], pal["wall"], hw_t,
                                        total_wall_h=wall_h,
                                    )
                                    s_fl_t = CONSTRUCTIVE_FLAG_IS_EXTERIOR
                                constructive_segments.append(ConstructiveSegmentRecord(
                                    zone_index=bz_idx, seg_index=0,
                                    out_ax=float(sb_t[0]), out_az=float(sb_t[1]),
                                    out_bx=float(sa_t[0]), out_bz=float(sa_t[1]),
                                    u_min_inner_delta=0.0, u_max_inner_delta=0.0,
                                    wall_thick_m=float(wall_thick),
                                    y_bot=float(y0), y_top=float(bay_y_top),
                                    proc_win_cols=p_cols_t, structural_flags=s_fl_t,
                                ))
                        else:
                            for sm in segs_t:
                                sm.zone_index = bz_idx
                                constructive_segments.append(sm)
                if not emitted_clipped_tfp:
                    # Fallback cleanly to unclipped lower-tier polygon instead of aborting upper stories & roofs.
                    tier_is_roof_clipped = False
                    lr_u_tier = None
                    tier_fps_cur = [plinth_fp]

            if not tier_is_roof_clipped:
                if t_idx >= 1 and len(zones) + len(bay_chains) > MAX_ZONES_PER_BUILDING - n_roofs - extra_reserve - 1:
                    stories_capped_early = True
                    break
                for b_i, chain_pts in enumerate(bay_chains):
                    if len(zones) >= MAX_ZONES_PER_BUILDING - n_roofs - extra_reserve - 1:
                        stories_capped_early = True
                        break
                    kept_multi: list[Polygon] = []
                    win_meta_out: list[tuple[int, int, int, float, float, float, float]] = []
                    is_arcade_bay = False
                    segs_m: list[ConstructiveSegmentRecord] = []
                    eff_bay_y_top = bay_y_top
                    was_single_edge = len(chain_pts) == 2

                    if use_slope_grounding and not (is_arcade_hero and t_idx == 0 and was_single_edge and float(np.linalg.norm(np.array(chain_pts[1]) - np.array(chain_pts[0]))) >= 5.0 and b_i in (0, 1, 2)):
                        surv_subs: list[dict] = []
                        for ss in bay_subsegs_by_bi[b_i]:
                            sa_s, sb_s = ss["sa"], ss["sb"]
                            seg_gy = ss["seg_ground_y"]
                            eff_top_s = bay_y_top
                            if roof_plane_info:
                                seg_sof = _edge_roof_soffit_y(sa_s, sb_s, bay_y_top)
                                if seg_sof is not None and (t_idx == 0 or seg_sof >= y0 + 0.50):
                                    eff_top_s = max(y0 + 0.50, min(bay_y_top, seg_sof))
                            if eff_top_s <= seg_gy:
                                continue
                            if ss["carried_y_bot"] is not None:
                                seg_yb = float(ss["carried_y_bot"])
                                ss["carried_y_bot"] = None
                            else:
                                seg_yb = max(y0, seg_gy)
                            # Avoid thin (< 2.2m) straddling slivers below y1 when a next tier exists above:
                            # carry seg_yb up into tier t_idx + 1 so GroundShop starts flush at seg_gy with full story height,
                            # EXCEPT when tier t_idx + 1 is clipped away here by a low podium roof (otherwise wall vanishes!).
                            next_low_roof = False
                            if roof_plane_info and (t_idx + 1 < n_tiers):
                                next_y0_c = plinth_top_y + (t_idx + 1) * tier_h
                                next_bay_top_c = plinth_top_y + (t_idx + 2) * tier_h
                                mid_s_pt = shapely.geometry.Point(
                                    0.5 * float(sa_s[0] + sb_s[0]), 0.5 * float(sa_s[1] + sb_s[1])
                                )
                                has_hi_above = any(
                                    rp.area >= 3.5 and rsof >= next_bay_top_c - 0.25 and rtop >= next_bay_top_c + 0.35
                                    and rp.distance(mid_s_pt) <= 0.65
                                    for rp, rsof, rtop in roof_plane_info
                                )
                                if not has_hi_above:
                                    next_low_roof = any(
                                        rp.area >= 3.5 and rtop >= plinth_top_y + 0.6 and (rtop - rsof) <= 8.0
                                        and rsof < next_y0_c + 0.55 and rp.distance(mid_s_pt) <= 0.65
                                        for rp, rsof, rtop in roof_plane_info
                                    )
                            if (not ss["emitted_above_ground"]) and (t_idx + 1 < n_tiers) and ((eff_top_s - seg_yb) < 2.2) and (not next_low_roof):
                                next_sof = _edge_roof_soffit_y(sa_s, sb_s, y1 + tier_h) if roof_plane_info else None
                                if next_sof is None or (next_sof - y1) >= 0.50:
                                    ss["carried_y_bot"] = seg_yb
                                    continue
                            if t_idx == 0:
                                # Never silently drop sloped ground-tier wall sub-segments with eff_top_s <= seg_gy + 1.10m:
                                # anchor down to plinth_top_y whenever clear height >= 0.20m so sloped facades seal cleanly.
                                seg_yb = min(seg_yb, max(plinth_top_y, y0))
                                if (eff_top_s - seg_yb) < 0.20:
                                    continue
                            else:
                                min_clear_above_gy = 0.50 if next_low_roof else 0.35
                                if eff_top_s <= seg_gy + min_clear_above_gy:
                                    continue
                                if (eff_top_s - seg_yb) < 0.45:
                                    continue
                            is_ge = (not ss["emitted_above_ground"]) and (seg_yb <= seg_gy + 0.35)
                            ss["emitted_above_ground"] = True
                            surv_subs.append({
                                "sa": sa_s,
                                "sb": sb_s,
                                "n_out": ss["n_out"],
                                "seg_y_bot": seg_yb,
                                "eff_top": eff_top_s,
                                "is_ground_entry": is_ge,
                            })
                        if not surv_subs:
                            continue
                        r_parts, c_parts, has_win, segs_m = _assemble_stepped_zone(
                            surv_subs, plinth_fp, wall_thick, wall_h, not was_single_edge,
                            allow_win_fn=lambda slen, omit_r: (not omit_r) and (not is_mauer) and (
                                (hero_zone and slen >= 5.2 and t_idx == 0 and (b_i == 0 or (micro_zone in (MICRO_FORTRESS, MICRO_CIVIC) and b_i == 2 and slen >= 6.5)))
                                or (micro_zone in (MICRO_VISSIGEN, MICRO_CLAVAU, MICRO_SUBURBAN) and slen >= 18.0 and b_i == 0 and t_idx == 0)
                            ),
                        )
                        if len(c_parts[0]) == 0:
                            continue
                        if b_i in prev_bay_by_bi:
                            sup_mask = 1 << prev_bay_by_bi[b_i]
                            if any(ss["is_ground_entry"] for ss in surv_subs):
                                sup_mask |= plinth_bit
                        else:
                            sup_mask = plinth_bit
                        z_flags = ZONE_FLAG_EXTERIOR | (ZONE_FLAG_HAS_WINDOWS if has_win else 0)
                        bz_idx = add_zone(ZONE_WALL_BAY, pal["wall_class"], z_flags, sup_mask, r_parts, c_parts)
                        cur_bay_indices.append(bz_idx)
                        cur_bay_by_bi[b_i] = bz_idx
                        mid_pts = [0.5 * (ss["sa"] + ss["sb"]) for ss in surv_subs]
                        cur_bay_mids.append(np.mean(mid_pts, axis=0))
                        for sm in segs_m:
                            sm.zone_index = bz_idx
                            constructive_segments.append(sm)
                        continue

                    if was_single_edge:
                        sa = np.array(chain_pts[0], dtype=np.float64)
                        sb = np.array(chain_pts[1], dtype=np.float64)
                        blen = float(np.linalg.norm(sb - sa))
                        if roof_plane_info:
                            seg_sof = _edge_roof_soffit_y(sa, sb, bay_y_top)
                            if seg_sof is not None and (t_idx == 0 or seg_sof >= y0 + 0.50):
                                eff_bay_y_top = max(y0 + 0.50, min(bay_y_top, seg_sof))
                        if is_arcade_hero and t_idx == 0 and blen >= 5.0 and b_i in (0, 1, 2):
                            r_parts, c_parts, has_win = _build_arcade_ground_bay_geometry(
                                sa, sb, blen, y0, eff_bay_y_top, wall_thick, pal
                            )
                            is_arcade_bay = True
                        else:
                            omit_wb_render = is_kit_covered_wall_bay(
                                micro_zone, u_up, blen, eff_bay_y_top - y0,
                                is_exterior=True, is_hero=is_mauer, mat_class=pal["wall_class"],
                                name=name, arch_style=arch_style,
                            )
                            want_win = (not omit_wb_render) and (not is_mauer) and (
                                (hero_zone and blen >= 5.2 and t_idx == 0 and (b_i == 0 or (micro_zone in (MICRO_FORTRESS, MICRO_CIVIC) and b_i == 2 and blen >= 6.5)))
                                or (micro_zone in (MICRO_VISSIGEN, MICRO_CLAVAU, MICRO_SUBURBAN) and blen >= 18.0 and b_i == 0 and t_idx == 0)
                            )
                            r_parts, c_parts, has_win = _build_wall_bay_geometry(
                                sa, sb, blen, y0, eff_bay_y_top, wall_thick, pal, micro_zone,
                                allow_details=want_win, out_win_meta=win_meta_out, omit_render=omit_wb_render,
                            )
                        bay_mid = 0.5 * (sa + sb)
                    else:
                        if roof_plane_info:
                            edge_sofs = [
                                _edge_roof_soffit_y(np.array(chain_pts[ei], dtype=np.float64), np.array(chain_pts[ei + 1], dtype=np.float64), bay_y_top)
                                for ei in range(len(chain_pts) - 1)
                            ]
                            hit_sofs = [s for s in edge_sofs if s is not None and (t_idx == 0 or s >= y0 + 0.50)]
                            if hit_sofs:
                                eff_bay_y_top = max(y0 + 0.50, min(bay_y_top, min(hit_sofs)))
                        c_parts = _build_multi_edge_wall_bay_geometry(
                            chain_pts, plinth_fp, y0, eff_bay_y_top, wall_thick, pal, out_kept_polys=kept_multi
                        )
                        segs_m = _extract_segments_from_2d_polys(
                            kept_multi, plinth_fp, y0, eff_bay_y_top,
                            micro_zone, arch_style, pal["wall_class"], pal["wall"], is_multi_edge=True,
                            total_wall_h=wall_h, source_chain=chain_pts,
                        )
                        r_parts = _build_multi_edge_render_parts(
                            chain_pts, segs_m, c_parts, y0, eff_bay_y_top, wall_thick,
                            pal, micro_zone, u_up, is_mauer, name=name, arch_style=arch_style,
                        )
                        has_win = False
                        mp = LineString(chain_pts).interpolate(0.5, normalized=True)
                        bay_mid = np.array([mp.x, mp.y], dtype=np.float64)
                    if b_i in prev_bay_by_bi:
                        sup_mask = 1 << prev_bay_by_bi[b_i]
                    elif t_idx == 0 or not prev_bay_indices:
                        sup_mask = plinth_bit
                    else:
                        sup_idx = prev_bay_indices[min(b_i, len(prev_bay_indices) - 1)]
                        sup_mask = 1 << sup_idx

                    z_flags = ZONE_FLAG_EXTERIOR | (ZONE_FLAG_HAS_WINDOWS if has_win else 0)
                    bz_idx = add_zone(ZONE_WALL_BAY, pal["wall_class"], z_flags, sup_mask, r_parts, c_parts)
                    cur_bay_indices.append(bz_idx)
                    cur_bay_mids.append(bay_mid)
                    cur_bay_by_bi[b_i] = bz_idx

                    if was_single_edge:
                        if blen >= 0.45 and (eff_bay_y_top - y0) >= 0.4:
                            w_ovr = win_meta_out[0] if win_meta_out else None
                            p_cols = compute_procedural_window_cols(
                                blen, eff_bay_y_top - y0, micro_zone, arch_style, pal["wall_class"], pal["wall"], has_win,
                                total_wall_h=wall_h,
                            )
                            s_fl = CONSTRUCTIVE_FLAG_IS_EXTERIOR
                            if w_ovr is not None:
                                s_fl |= CONSTRUCTIVE_FLAG_HAS_CUSTOM_WIN
                            if is_arcade_bay:
                                s_fl |= CONSTRUCTIVE_FLAG_ARCH_ARCADE
                            constructive_segments.append(ConstructiveSegmentRecord(
                                zone_index=bz_idx,
                                seg_index=0,
                                out_ax=float(sb[0]),
                                out_az=float(sb[1]),
                                out_bx=float(sa[0]),
                                out_bz=float(sa[1]),
                                u_min_inner_delta=0.0,
                                u_max_inner_delta=0.0,
                                wall_thick_m=float(wall_thick),
                                y_bot=float(y0),
                                y_top=float(eff_bay_y_top),
                                proc_win_cols=p_cols,
                                structural_flags=s_fl,
                                win_override=w_ovr,
                            ))
                    else:
                        for sm in segs_m:
                            sm.zone_index = bz_idx
                            constructive_segments.append(sm)

            if slab_polys_xz and (slab_clip_lr is not None or tier_is_roof_clipped):
                clipped_uv: list[Polygon] = []
                clipped_xz: list[Polygon] = []
                tier_u = unary_union(tier_fps_cur).buffer(-min(slab_inset, 0.10), join_style="bevel") if tier_fps_cur else None
                for sxz in slab_polys_xz:
                    diff_s = sxz.difference(slab_clip_lr) if slab_clip_lr is not None else sxz
                    if tier_u is not None:
                        diff_s = diff_s.intersection(tier_u)
                    d_geoms = [g for g in (diff_s.geoms if hasattr(diff_s, "geoms") else [diff_s]) if isinstance(g, Polygon)]
                    for dg in d_geoms:
                        cdg = _clean_polygon_2d(dg, min_area=1.2)
                        if cdg is not None:
                            clipped_xz.append(cdg)
                            clipped_uv.append(fp_to_uv(cdg))
                tier_slab_polys_uv = clipped_uv
                tier_slab_polys_xz = clipped_xz

            if cur_bay_indices:
                plate_lo = min(float(zones[bi].bounds_max[1]) for bi in cur_bay_indices)
                plate_hi = max(float(zones[bi].bounds_max[1]) for bi in cur_bay_indices)
                max_emitted_wall_y = max(max_emitted_wall_y, plate_hi)
                for tfp in tier_fps_cur:
                    tier_coverage_layers.append((tfp, float(y0), float(bay_y_top)))
                    # Only register a whole-tier roof support deck when wall tops across the tier sit at
                    # a uniform elevation (<= 0.45 m spread). Multi-wing stepped tiers must prove support
                    # per local wing elevation instead of smearing [plate_lo, plate_hi] over lower wings.
                    if plate_hi - plate_lo <= 0.45:
                        tier_roof_plate_layers.append((tfp, plate_lo, plate_hi))
                    support_surface_layers.append((tfp, plate_lo))

            # Horizontal FloorSlab at top of tier t_idx (strictly inset inside plinth_fps, 0 overhang)
            tier_wall_mask = 0
            for idx_b in cur_bay_indices:
                tier_wall_mask |= (1 << idx_b)

            if (
                not is_mauer
                and not is_tourbillon_keep
                and cur_bay_indices
                and plate_hi >= y1 - 0.45
                and tier_slab_polys_uv
                and len(zones) < MAX_ZONES_PER_BUILDING - n_roofs - extra_reserve
            ):
                slab_y0 = max(y0 + 0.4, y1 - slab_thick)
                slab_part_list: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = []
                px0_b, pz0_b, px1_b, pz1_b = plinth_fp.bounds
                for suv in tier_slab_polys_uv:
                    sp = None
                    for cand_raw in (
                        suv,
                        suv.buffer(-0.04, join_style="bevel"),
                        suv.buffer(-0.08, join_style="bevel"),
                        suv.buffer(-0.06, join_style="bevel").buffer(0.03, join_style="bevel"),
                        suv.simplify(0.25, preserve_topology=True).intersection(suv),
                    ):
                        cand_s = _clean_polygon_2d(cand_raw, min_area=1.0)
                        if cand_s is None:
                            continue
                        sp_try = extrude_2d_poly_prism(
                            np.array([0.0, slab_y0, 0.0]), u_xz, v_xz, n_up, cand_s,
                            0.0, slab_thick,
                            mat_top=pal["slab"], mat_bot=pal["interior"], mat_side=pal["trim"],
                            ao_top=205, ao_bot=165, ao_side=195,
                        )
                        t_sp = sp_try[0]
                        if len(t_sp) == 0:
                            continue
                        # Reject fallbacks that expand outside plinth_fp or pave over interior courtyard holes
                        if (
                            float(t_sp[:, :, 0].min()) < px0_b - 0.04
                            or float(t_sp[:, :, 0].max()) > px1_b + 0.04
                            or float(t_sp[:, :, 2].min()) < pz0_b - 0.04
                            or float(t_sp[:, :, 2].max()) > pz1_b + 0.04
                        ):
                            continue
                        top_y_sp = float(t_sp[:, :, 1].max())
                        top_mask_sp = np.all(t_sp[:, :, 1] >= top_y_sp - 1e-3, axis=1)
                        if np.any(top_mask_sp):
                            tt = t_sp[top_mask_sp]
                            e1x = tt[:, 1, 0] - tt[:, 0, 0]
                            e1z = tt[:, 1, 2] - tt[:, 0, 2]
                            e2x = tt[:, 2, 0] - tt[:, 0, 0]
                            e2z = tt[:, 2, 2] - tt[:, 0, 2]
                            top_area_sp = float(0.5 * np.sum(np.abs(e1x * e2z - e1z * e2x)))
                            if top_area_sp > float(cand_s.area) * 1.02 + 0.5:
                                continue
                            if len(plinth_fp.interiors) > 0:
                                sp_tris_2d = [
                                    Polygon([(float(tr[0, 0]), float(tr[0, 2])), (float(tr[1, 0]), float(tr[1, 2])), (float(tr[2, 0]), float(tr[2, 2]))])
                                    for tr in tt
                                ]
                                sp_poly_2d = unary_union([tp for tp in sp_tris_2d if tp.is_valid and tp.area > 1e-4])
                                if not plinth_fp.buffer(0.15).contains(sp_poly_2d):
                                    continue
                        if _parts_pass_watertight_grids(t_sp):
                            sp = sp_try
                            break
                    if sp is not None:
                        slab_part_list.append(sp)
                if slab_part_list:
                    slab_parts = _separate_and_concat_solid_parts(slab_part_list) if len(slab_part_list) > 1 else slab_part_list[0]
                    slab_sup = tier_wall_mask if tier_wall_mask else (plinth_bit | core_bit)
                    slab_flags = ZONE_FLAG_HAS_SUPERSTRUCTURE if (has_lidar_superstructure and t_idx == n_tiers - 1) else 0
                    slab_idx = add_zone(ZONE_FLOOR_SLAB, MAT_CLASS_CONCRETE, slab_flags, slab_sup, slab_parts, slab_parts)
                    slab_top_y = float(zones[slab_idx].bounds_max[1])
                    for sxz_cur in tier_slab_polys_xz:
                        support_surface_layers.append((sxz_cur, slab_top_y))
                        stepback_support_decks.append((sxz_cur, slab_top_y))
                    q_masks = _compute_slab_quad_bay_masks(zones[slab_idx], cur_bay_indices, zones, pad=max(0.55, slab_inset + 0.12))
                    constructive_slabs.append(ConstructiveFloorSlabRecord(
                        zone_index=slab_idx,
                        quad_count=4,
                        thickness_m=float(slab_thick),
                        quad_bay_masks=q_masks,
                    ))
                    all_tier_supports_mask = tier_wall_mask | core_bit | (1 << slab_idx)
                    prev_slab_idx = slab_idx
                else:
                    all_tier_supports_mask = tier_wall_mask | core_bit
                    prev_slab_idx = None
            else:
                all_tier_supports_mask = tier_wall_mask | core_bit
                prev_slab_idx = None

            if cur_bay_indices:
                prev_bay_indices = cur_bay_indices
                prev_bay_mids = cur_bay_mids
                prev_bay_by_bi = cur_bay_by_bi

        # 4b. Tourbillon Keep/Donjon/Ramparts crenellated battlements (zero roofs)
        if is_tourbillon_crenellated and prev_bay_indices:
            for b_i, chain_pts in enumerate(bay_chains):
                if len(zones) >= MAX_ZONES_PER_BUILDING:
                    break
                if len(chain_pts) >= 2:
                    sa = np.array(chain_pts[0], dtype=np.float64)
                    sb = np.array(chain_pts[-1], dtype=np.float64)
                    # On Tourbillon Keep, reserve eastern sections (x >= 312) for taller stepped Center/East tiers
                    if is_tourbillon_keep and 0.5 * (sa[0] + sb[0]) >= 312.0:
                        continue
                    blen = float(np.linalg.norm(sb - sa))
                    merlon_h_base = 1.50 if is_tourbillon_keep else 1.65
                    m_parts = _build_merlon_row_parts(sa, sb, blen, eave_y, merlon_h_base, wall_thick, PAL_SCORCHED_STONE)
                    if m_parts is not None:
                        sup_b = prev_bay_indices[min(b_i, len(prev_bay_indices) - 1)]
                        add_zone(ZONE_WALL_BAY, MAT_CLASS_FORTRESS_STONE, ZONE_FLAG_EXTERIOR, 1 << sup_b, m_parts, m_parts)
                        lod2_solids.append((m_parts[0], PAL_SCORCHED_STONE))

        # 4b-ii. Cut 18b-1: Tourbillon Keep stepped LiDAR ruin silhouette (Center Keep + East Chapel/Watchtower)
        if is_tourbillon_keep and prev_bay_indices:
            _build_tourbillon_lidar_stepped_ruins(
                plinth_fp, eave_y, wall_thick, all_tier_supports_mask, pal, lidar_tourb,
                fp_to_uv, add_zone, zones, lod2_solids, out_segments=constructive_segments,
            )

        # 4c. Tour des Sorciers upper projecting stone/timber watch-hoarding
        if sorciers_hoard_fp is not None and prev_bay_indices and len(zones) < MAX_ZONES_PER_BUILDING - n_roofs:
            if sorciers_hoard_fp is not None:
                h_parts = extrude_2d_poly_prism(
                    np.array([0.0, max(plinth_top_y + 1.0, eave_y - 2.2), 0.0]), u_xz, v_xz, n_up, fp_to_uv(sorciers_hoard_fp),
                    0.0, 2.1,
                    mat_top=PAL_STONE_TRIM, mat_bot=PAL_STONE_TRIM, mat_side=PAL_STONE_TRIM,
                )
                sup_h = 0
                for idx_b in prev_bay_indices:
                    sup_h |= (1 << idx_b)
                add_zone(ZONE_WALL_BAY, MAT_CLASS_FORTRESS_STONE, ZONE_FLAG_EXTERIOR, sup_h, h_parts, h_parts)
                lod2_solids.append((h_parts[0], PAL_STONE_TRIM))

        # 4d. Cathedrale 6 stepped stone wall buttresses anchored into ACTUAL nave polygon edges
        if u_up == UUID_CATHEDRALE and len(zones) < MAX_ZONES_PER_BUILDING - n_roofs - 6:
            ext_coords = list(plinth_fp.exterior.coords)
            long_edges: list[tuple[float, tuple[float, float], tuple[float, float]]] = []
            for ei in range(len(ext_coords) - 1):
                p0_e, p1_e = ext_coords[ei], ext_coords[ei + 1]
                elen = math.hypot(p1_e[0] - p0_e[0], p1_e[1] - p0_e[1])
                if elen >= 9.0:
                    long_edges.append((elen, p0_e, p1_e))
            long_edges.sort(key=lambda it: it[0], reverse=True)
            placed_but = 0
            but_h = max(3.0, (eave_y - plinth_top_y) * 0.85)
            for elen, p0_e, p1_e in long_edges:
                if placed_but >= 6 or len(zones) >= MAX_ZONES_PER_BUILDING - n_roofs - 2:
                    break
                n_on_edge = 2 if (elen >= 18.0 and placed_but <= 4) else 1
                tx_e = (p1_e[0] - p0_e[0]) / elen
                tz_e = (p1_e[1] - p0_e[1]) / elen
                u_b = np.array([tx_e, 0.0, tz_e], dtype=np.float64)
                v_b = np.array([0.0, 1.0, 0.0], dtype=np.float64)
                n_b = np.cross(u_b, v_b)  # right-handed perpendicular to edge
                for k_e in range(n_on_edge):
                    if placed_but >= 6:
                        break
                    frac = (k_e + 1) / (n_on_edge + 1)
                    mx = p0_e[0] + (p1_e[0] - p0_e[0]) * frac
                    mz = p0_e[1] + (p1_e[1] - p0_e[1]) * frac
                    # Determine which side is OUTWARD from plinth_fp
                    probe_p = shapely.geometry.Point(mx + n_b[0] * 0.4, mz + n_b[2] * 0.4)
                    n_out = -n_b if plinth_fp.contains(probe_p) else n_b
                    # Overlap wall masonry by 0.25m inward and project 0.85m outward
                    cx_b = mx + n_out[0] * 0.30
                    cz_b = mz + n_out[2] * 0.30
                    u_loc = u_b
                    v_loc = v_b
                    n_loc = np.cross(u_loc, v_loc)
                    but_parts = make_box_prism(
                        np.array([cx_b, plinth_top_y, cz_b]), u_loc, v_loc, n_loc,
                        -0.55, 0.55, 0.0, but_h, -0.55, 0.55,
                        PAL_STONE_TRIM, PAL_STONE_TRIM, PAL_STONE_TRIM,
                    )
                    add_zone(ZONE_WALL_BAY, MAT_CLASS_FORTRESS_STONE, ZONE_FLAG_EXTERIOR, plinth_bit, but_parts, but_parts)
                    lod2_solids.append((but_parts[0], PAL_STONE_TRIM))
                    placed_but += 1

        # 5. Band 0 Roof Zones
        lod2_roof_cap = 3 if micro_zone in (MICRO_FORTRESS, MICRO_CIVIC) else 2
        for r_i, (r_render, r_col, r_c3) in enumerate(roof_items):
            if len(zones) >= MAX_ZONES_PER_BUILDING:
                break
            r_min_y = float(r_render[0][:, :, 1].min()) if len(r_render[0]) > 0 else float(r_c3[1])
            if stories_capped_early and r_min_y > max_emitted_wall_y + 0.25:
                continue
            if prev_bay_indices:
                r_xz = np.array([r_c3[0], r_c3[2]], dtype=np.float64)
                dists = [(float(np.linalg.norm(m - r_xz)), idx_b) for idx_b, m in zip(prev_bay_indices, prev_bay_mids)]
                dists.sort()
                r_sup = core_bit
                for _, idx_b in dists[:3]:
                    r_sup |= (1 << idx_b)
            elif all_tier_supports_mask:
                r_sup = all_tier_supports_mask
            else:
                r_sup = plinth_bit
            roof_flags = ZONE_FLAG_EXTERIOR | (ZONE_FLAG_HAS_SUPERSTRUCTURE if has_lidar_superstructure else 0)
            if is_flat_roof_macro:
                add_zone(ZONE_ROOF_SEGMENT, pal["roof_class"], roof_flags, r_sup, r_render, r_col)
                if r_i == 0:
                    if pal["wall"] not in (2, 3, 4, 5, 6, 7, 8, 9) and primary_l2_fp is not None:
                        l2_cap_fp = _clean_polygon_2d(primary_l2_fp.buffer(-0.02, join_style="bevel"), min_area=0.8) or primary_l2_fp
                        l2_cap_t, _, _, _ = extrude_2d_poly_prism(
                            np.array([0.0, raw_eave_y_for_l2 - 0.14, 0.0]), u_xz, v_xz, n_up, fp_to_uv(l2_cap_fp),
                            0.0, 0.14,
                            mat_top=pal["roof"], mat_bot=pal["roof"], mat_side=pal["roof"],
                        )
                        lod2_solids.append((l2_cap_t, pal["roof"]))
                    if flat_roof_l2_solids:
                        lod2_solids.extend(flat_roof_l2_solids)
            else:
                # Cut 43f: Derive LOD2 roof strictly from finalized LiDAR-verified base-LOD geometry
                # (zero split-brain flat cap override, zero 2-3 plane truncation).
                r_idx = add_zone(ZONE_ROOF_SEGMENT, pal["roof_class"], roof_flags, r_sup, r_render, r_render)
                band0_roof_zone_idxs.append(r_idx)
                if len(r_render[0]) > 0:
                    lod2_solids.append((r_render[0], pal["roof"]))
                    zone_lod2_idx[r_idx] = len(lod2_solids) - 1

        if (
            not roof_items
            and not is_mauer
            and not is_tourbillon_crenellated
            and pal["wall"] in (PAL_STONE_TRIM, PAL_WINDOW_DARK_GLASS, PAL_GALVANIZED_STEEL, PAL_SANDSTONE_CIVIC, PAL_SWISS_ACCENT_YELLOW)
            and primary_l2_fp is not None
        ):
            l2_cap_fp = _clean_polygon_2d(primary_l2_fp.buffer(-0.02, join_style="bevel"), min_area=0.8) or primary_l2_fp
            l2_cap_t, _, _, _ = extrude_2d_poly_prism(
                np.array([0.0, raw_eave_y_for_l2 - 0.14, 0.0]), u_xz, v_xz, n_up, fp_to_uv(l2_cap_fp),
                0.0, 0.14,
                mat_top=pal["roof"], mat_bot=pal["roof"], mat_side=pal["roof"],
            )
            lod2_solids.append((l2_cap_t, pal["roof"]))

        # 5b-i-b. Chateau de la Majorie & Vidomnat (Musee d'Art du Valais): medieval crow-stepped
        #         gables (pignons a redents), ridge stone chimney stacks & corner turret crown.
        if u_up in MAJORIE_KEEP_UUIDS and roof_items and len(zones) < MAX_ZONES_PER_BUILDING:
            maj_parts = _build_majorie_crow_stepped_gables_and_chimneys(
                u_up, plinth_fp, roof_items, raw_max_y, pal["wall"], pal["trim"],
            )
            if maj_parts is not None and len(maj_parts[0]) > 0:
                maj_sup = (1 << band0_roof_zone_idxs[0]) if band0_roof_zone_idxs else (all_tier_supports_mask or plinth_bit)
                maj_idx = add_zone(ZONE_ROOF_SEGMENT, MAT_CLASS_FORTRESS_STONE, ZONE_FLAG_EXTERIOR, maj_sup, maj_parts, maj_parts)
                lod2_solids.append((maj_parts[0], pal["wall"]))
                zone_lod2_idx[maj_idx] = len(lod2_solids) - 1

        # 5b-ii. Cut 18b-1: Valere LiDAR NE curtain spur & secondary South/West bastion wings
        if u_up == UUID_VALERE:
            _build_valere_lidar_wings_and_spur(
                valere_ne_spur_fp, plinth_fps[1:], plinth_bot_y, plinth_top_y, plinth_bit,
                pal, lidar_valere, fp_to_uv, add_zone, zones, lod2_solids, out_segments=constructive_segments,
            )

        # 5b-iii. Step-back upper volume WallBay chains (from _build_roof_zones out_stepback_volumes)
        if stepback_volumes and not is_mauer and not is_tourbillon_keep and len(zones) < MAX_ZONES_PER_BUILDING - 2:
            sb_clusters: list[tuple[list[Polygon], float, float]] = []
            for sbc, sb_yb, sb_yt in stepback_volumes:
                if sb_yt - sb_yb < 1.8:
                    continue
                placed_cl = False
                for cl in sb_clusters:
                    if abs(sb_yb - cl[1]) <= 0.60 and abs(sb_yt - cl[2]) <= 0.60:
                        cl[0].append(sbc)
                        placed_cl = True
                        break
                if not placed_cl:
                    sb_clusters.append(([sbc], float(sb_yb), float(sb_yt)))

            sb_sup_base = all_tier_supports_mask if all_tier_supports_mask else plinth_bit
            if u_up == "{C5E5118D-B365-42C2-ACB9-5D2B3968D5BD}":
                sb_clusters = []  # Palais du Gouvernement has a clean continuous Valais slate hip roof (no roof-cheek fin)
            surv_roof_polys_info = [
                (rp, rsof, rtop) for rp, rsof, rtop in roof_plane_info
                if rp.area >= 0.8
            ]
            for cl_polys, sb_yb, sb_yt in sb_clusters:
                if len(zones) >= MAX_ZONES_PER_BUILDING - 2:
                    break
                merged_sb = unary_union(cl_polys)
                covering = [
                    cov_p for cov_p, cy0, cy1 in tier_coverage_layers
                    if cy0 <= sb_yb + 0.45 and cy1 >= sb_yt - 0.45
                ]
                if covering:
                    merged_sb = merged_sb.difference(unary_union(covering).buffer(0.05, join_style="bevel"))
                # Cap stepback volumes strictly beneath surviving roofs (never poke topless wall towers into sky)
                if surv_roof_polys_info:
                    cap_roofs = [
                        rp for rp, rsof, rtop in surv_roof_polys_info
                        if rtop >= sb_yb + 1.2 and rsof <= sb_yt + 0.45
                    ]
                    if not cap_roofs:
                        continue
                    merged_sb = merged_sb.intersection(unary_union(cap_roofs).buffer(0.15, join_style="bevel"))
                elif not band0_roof_zone_idxs:
                    continue
                sb_geoms = _open_stepback_polygons(merged_sb, min_area=8.0)
                for sb_fp in sb_geoms:
                    sb_fp_s = _clean_polygon_2d(sb_fp.simplify(0.25, preserve_topology=True), min_area=8.0) or sb_fp
                    if not _is_valid_upper_wall_polygon(sb_fp_s, min_area=8.0, min_dim=1.5):
                        continue
                    # 5b-iii support gate: require >= 85% support from lower FloorSlab or flat roof deck within 0.30m vertically
                    matched_decks = [
                        (dp, dy) for dp, dy in stepback_support_decks
                        if abs(dy - sb_yb) <= 0.30
                    ]
                    if not matched_decks:
                        continue
                    deck_u = unary_union([dp for dp, _ in matched_decks]).buffer(0.15, join_style="bevel")
                    if float(sb_fp_s.intersection(deck_u).area) < 0.85 * float(sb_fp_s.area):
                        continue
                    if not sb_fp_s.difference(deck_u).buffer(-0.50, join_style="bevel").is_empty:
                        continue
                    sb_yb_use = float(np.median([dy for _, dy in matched_decks]))
                    if sb_yt - sb_yb_use < 1.5:
                        continue
                    # Require >= 80% roof coverage above sb_yb_use + 0.8m so stepback walls never stand roofless
                    if surv_roof_polys_info:
                        high_cap_polys = [
                            rp for rp, _rsof, rtop in surv_roof_polys_info
                            if rtop >= sb_yb_use + 0.80
                        ]
                        if not high_cap_polys:
                            continue
                        cap_u = unary_union(high_cap_polys).buffer(0.25, join_style="bevel")
                        if float(sb_fp_s.intersection(cap_u).area) < 0.80 * float(sb_fp_s.area):
                            continue
                    sb_chains = _partition_ring_into_wall_chains(sb_fp_s, 8, 28.0, subdivide_long=False)
                    if len(sb_chains) < 3 or len(zones) + len(sb_chains) > MAX_ZONES_PER_BUILDING - 1:
                        continue
                    sb_ext_coords = list(sb_fp_s.exterior.coords)
                    any_ext_edge = any(
                        not _is_internal_roof_cheek_edge(
                            np.array(sb_ext_coords[ei], dtype=np.float64),
                            np.array(sb_ext_coords[ei + 1], dtype=np.float64),
                            plinth_fp,
                        )
                        for ei in range(len(sb_ext_coords) - 1)
                        if math.hypot(sb_ext_coords[ei + 1][0] - sb_ext_coords[ei][0], sb_ext_coords[ei + 1][1] - sb_ext_coords[ei][1]) >= 0.25
                    )
                    is_roof_cheek_box = (float(sb_fp_s.area) < 28.0) or ((sb_yt - sb_yb_use) < 2.6) or (not any_ext_edge)
                    staged_sb_zones: list[tuple] = []
                    sb_failed_open = False
                    for ch in sb_chains:
                        kept_sb: list[Polygon] = []
                        segs_sb: list[ConstructiveSegmentRecord] = []
                        if is_roof_cheek_box:
                            chain_is_cheek = True
                        else:
                            ch_tot_l = 0.0
                            ch_int_l = 0.0
                            for ei in range(len(ch) - 1):
                                pa_c = np.array(ch[ei], dtype=np.float64)
                                pb_c = np.array(ch[ei + 1], dtype=np.float64)
                                el_c = float(np.linalg.norm(pb_c - pa_c))
                                ch_tot_l += el_c
                                if _is_internal_roof_cheek_edge(pa_c, pb_c, plinth_fp):
                                    ch_int_l += el_c
                            chain_is_cheek = ch_int_l > 0.50 * max(1e-6, ch_tot_l)
                        if len(ch) == 2:
                            sa_s = np.array(ch[0], dtype=np.float64)
                            sb_s = np.array(ch[1], dtype=np.float64)
                            blen_s = float(np.linalg.norm(sb_s - sa_s))
                            if blen_s < 0.20:
                                sb_failed_open = True
                                break
                            eff_sb_yt = sb_yt
                            if roof_plane_info:
                                seg_sof_sb = _edge_roof_soffit_y(sa_s, sb_s, sb_yt, min_roof_y=sb_yb_use, ref_fp=sb_fp_s)
                                if seg_sof_sb is not None:
                                    eff_sb_yt = min(sb_yt, seg_sof_sb)
                            if eff_sb_yt - sb_yb_use < 0.45:
                                sb_failed_open = True
                                break
                            omit_sb = False if chain_is_cheek else is_kit_covered_wall_bay(
                                micro_zone, u_up, blen_s, eff_sb_yt - sb_yb_use,
                                is_exterior=True, is_hero=is_mauer, mat_class=pal["wall_class"],
                                name=name, arch_style=arch_style,
                            )
                            rp_s, cp_s, hw_s = _build_wall_bay_geometry(
                                sa_s, sb_s, blen_s, sb_yb_use, eff_sb_yt, wall_thick, pal, micro_zone,
                                allow_details=False, omit_render=omit_sb,
                            )
                            staged_sb_zones.append((rp_s, cp_s, hw_s, [], (sa_s, sb_s, blen_s, eff_sb_yt), chain_is_cheek))
                        else:
                            eff_sb_yt = sb_yt
                            if roof_plane_info:
                                hit_sofs_sb = [
                                    _edge_roof_soffit_y(
                                        np.array(ch[ei], dtype=np.float64),
                                        np.array(ch[ei + 1], dtype=np.float64),
                                        sb_yt,
                                        min_roof_y=sb_yb_use,
                                        ref_fp=sb_fp_s,
                                    )
                                    for ei in range(len(ch) - 1)
                                ]
                                hit_sofs_sb = [s for s in hit_sofs_sb if s is not None]
                                if hit_sofs_sb:
                                    eff_sb_yt = min(sb_yt, min(hit_sofs_sb))
                            if eff_sb_yt - sb_yb_use < 0.45:
                                sb_failed_open = True
                                break
                            cp_s = _build_multi_edge_wall_bay_geometry(ch, sb_fp_s, sb_yb_use, eff_sb_yt, wall_thick, pal, out_kept_polys=kept_sb)
                            if len(cp_s[0]) == 0:
                                sb_failed_open = True
                                break
                            segs_sb = _extract_segments_from_2d_polys(
                                kept_sb, sb_fp_s, sb_yb_use, eff_sb_yt,
                                micro_zone, arch_style, pal["wall_class"], pal["wall"], is_multi_edge=True,
                                total_wall_h=eff_sb_yt - sb_yb_use, source_chain=ch,
                            )
                            if chain_is_cheek:
                                rp_s = cp_s
                                for sm in segs_sb:
                                    sm.proc_win_cols = 0
                                    sm.structural_flags = 0
                                    sm.win_override = None
                            else:
                                rp_s = _build_multi_edge_render_parts(
                                    ch, segs_sb, cp_s, sb_yb_use, eff_sb_yt, wall_thick,
                                    pal, micro_zone, u_up, is_mauer, name=name, arch_style=arch_style,
                                )
                            staged_sb_zones.append((rp_s, cp_s, False, segs_sb, None, chain_is_cheek))
                    if sb_failed_open or len(staged_sb_zones) < 3:
                        continue
                    sb_wall_ids: list[int] = []
                    for rp_s, cp_s, hw_s, segs_sb, single_sb, chain_is_cheek in staged_sb_zones:
                        zf_s = 0 if chain_is_cheek else ZONE_FLAG_EXTERIOR
                        wid_s = add_zone(ZONE_WALL_BAY, pal["wall_class"], zf_s, sb_sup_base, rp_s, cp_s)
                        sb_wall_ids.append(wid_s)
                        sb_all_wall_idxs.add(wid_s)
                        if single_sb is not None:
                            sa_s, sb_s, blen_s, eff_sb_yt = single_sb
                            if blen_s >= 0.45:
                                if chain_is_cheek:
                                    p_cols_s = 0
                                    s_fl_s = 0
                                else:
                                    p_cols_s = compute_procedural_window_cols(
                                        blen_s, eff_sb_yt - sb_yb_use, micro_zone, arch_style, pal["wall_class"], pal["wall"], hw_s,
                                        total_wall_h=eff_sb_yt - sb_yb_use,
                                    )
                                    s_fl_s = CONSTRUCTIVE_FLAG_IS_EXTERIOR
                                constructive_segments.append(ConstructiveSegmentRecord(
                                    zone_index=wid_s, seg_index=0,
                                    out_ax=float(sb_s[0]), out_az=float(sb_s[1]),
                                    out_bx=float(sa_s[0]), out_bz=float(sa_s[1]),
                                    u_min_inner_delta=0.0, u_max_inner_delta=0.0,
                                    wall_thick_m=float(wall_thick),
                                    y_bot=float(sb_yb_use), y_top=float(eff_sb_yt),
                                    proc_win_cols=p_cols_s, structural_flags=s_fl_s,
                                ))
                        else:
                            for sm in segs_sb:
                                sm.zone_index = wid_s
                                constructive_segments.append(sm)
                    if sb_wall_ids:
                        max_sb_top = max(float(zones[wid_s].bounds_max[1]) for wid_s in sb_wall_ids)
                        tier_coverage_layers.append((sb_fp_s, sb_yb_use, max_sb_top))
                        tier_roof_plate_layers.append((sb_fp_s, max_sb_top, max_sb_top))
                        support_surface_layers.append((sb_fp_s, max_sb_top))
                        stepback_enclosure_layers.append((sb_fp_s, float(sb_yb_use), float(max_sb_top), list(sb_wall_ids)))
                        l2_s = _clean_polygon_2d(sb_fp_s.simplify(0.45, preserve_topology=True), min_area=2.0) or sb_fp_s
                        l2_sb_fp = _bevel_acute_needles(l2_s, min_angle_deg=22.0, min_tip_width=0.75)
                        eff_l2_sb = 2.0 * l2_sb_fp.area / max(1.0, l2_sb_fp.length)
                        if eff_l2_sb >= 0.75 and _count_acute_wall_needles(l2_sb_fp) == 0 and (max_sb_top - sb_yb_use) >= 0.45:
                            l2_sb_t, _, _, _ = extrude_2d_poly_prism(
                                np.array([0.0, sb_yb_use, 0.0]), u_xz, v_xz, n_up, fp_to_uv(l2_sb_fp),
                                0.0, max_sb_top - sb_yb_use,
                                mat_top=pal["wall"], mat_bot=pal["wall"], mat_side=pal["wall"],
                            )
                            lod2_solids.append((l2_sb_t, pal["wall"]))
                        sb_mask = 0
                        for wid_s in sb_wall_ids:
                            sb_mask |= (1 << wid_s)
                        sb_b0, sb_b1, sb_b2, sb_b3 = sb_fp_s.bounds
                        for r_idx in band0_roof_zone_idxs:
                            rz = zones[r_idx]
                            if (
                                rz.bounds_max[0] >= sb_b0 - 0.5 and rz.bounds_min[0] <= sb_b2 + 0.5
                                and rz.bounds_max[2] >= sb_b1 - 0.5 and rz.bounds_min[2] <= sb_b3 + 0.5
                                and rz.bounds_min[1] >= sb_yb_use + 0.5
                            ):
                                rz.support_mask |= sb_mask

        # 5c. Hotel de Ville civic clocktower lantern (+7m)
        if u_up == UUID_HOTEL_DE_VILLE and len(zones) <= MAX_ZONES_PER_BUILDING - 2:
            l_base_y = max(eave_y, raw_max_y - 3.0)
            lantern_parts = make_box_prism(
                np.array([fp_cx, l_base_y, fp_cz]), u_xz, v_xz, n_up,
                -1.6, 1.6, -1.6, 1.6, 0.0, 4.6,
                PAL_SANDSTONE_CIVIC, PAL_SANDSTONE_CIVIC, PAL_SANDSTONE_CIVIC,
            )
            sup_l = all_tier_supports_mask if all_tier_supports_mask else plinth_bit
            lid = add_zone(ZONE_WALL_BAY, MAT_CLASS_MASONRY, ZONE_FLAG_EXTERIOR, sup_l, lantern_parts, lantern_parts)
            lod2_solids.append((lantern_parts[0], PAL_SANDSTONE_CIVIC))
            spire_parts = make_box_prism(
                np.array([fp_cx, l_base_y + 4.6, fp_cz]), u_xz, v_xz, n_up,
                -1.2, 1.2, -1.2, 1.2, 0.0, 2.4,
                PAL_ROOF_LAUZES, PAL_ROOF_LAUZES, PAL_ROOF_LAUZES,
            )
            r_idx = add_zone(ZONE_ROOF_SEGMENT, MAT_CLASS_MASONRY, ZONE_FLAG_EXTERIOR, 1 << lid, spire_parts, spire_parts)
            lod2_solids.append((spire_parts[0], PAL_ROOF_LAUZES))
            zone_lod2_idx[r_idx] = len(lod2_solids) - 1

    # Merge any uphill dressed-stone retaining plinth bands into ZONE_PLINTH (zi == 0)
    if retaining_plinth_parts:
        full_plinth = _concat_parts(plinth_parts_list + retaining_plinth_parts)
        p_zone = zones[plinth_idx]
        p_pts = full_plinth[0].reshape(-1, 3)
        p_zone.render_tris, p_zone.render_mats, p_zone.render_ao, p_zone.render_uvs = full_plinth
        p_zone.col_tris, p_zone.col_mats = full_plinth[0], full_plinth[1]
        p_zone.bounds_min = p_pts.min(axis=0)
        p_zone.bounds_max = p_pts.max(axis=0)

    def _prune_zones_by_index(drop_idxs: set[int], transfer_bit_to: int | None = None) -> None:
        nonlocal zone_lod2_idx
        if not drop_idxs:
            return
        for di in drop_idxs:
            l2_si = zone_lod2_idx.get(di)
            if l2_si is not None:
                lod2_solids[l2_si] = (np.zeros((0, 3, 3), dtype=np.float64), pal["roof"])
        drop_mask = 0
        for di in drop_idxs:
            drop_mask |= (1 << di)
        old_to_new: dict[int, int] = {}
        new_zones: list[CgaZoneMesh] = []
        for z in zones:
            if z.zone_index in drop_idxs:
                continue
            old_to_new[z.zone_index] = len(new_zones)
            new_zones.append(z)
        for z in new_zones:
            new_mask = 0
            old_m = z.support_mask
            if transfer_bit_to is not None and (old_m & drop_mask) != 0:
                old_m |= transfer_bit_to
            for o_i, n_i in old_to_new.items():
                if (old_m >> o_i) & 1:
                    new_mask |= (1 << n_i)
            z.support_mask = new_mask
            z.zone_index = old_to_new[z.zone_index]
        zones[:] = new_zones
        constructive_segments[:] = [cs for cs in constructive_segments if cs.zone_index in old_to_new]
        for cs in constructive_segments:
            cs.zone_index = old_to_new[cs.zone_index]
        constructive_slabs[:] = [csl for csl in constructive_slabs if csl.zone_index in old_to_new]
        for csl in constructive_slabs:
            csl.zone_index = old_to_new[csl.zone_index]
        zone_lod2_idx = {old_to_new[oi]: li for oi, li in zone_lod2_idx.items() if oi in old_to_new}
        if stepback_enclosure_layers:
            updated_sb_enc: list[tuple[Polygon, float, float, list[int]]] = []
            for sb_p, sb_y0, sb_y1, sb_wids in stepback_enclosure_layers:
                kept_wids = [old_to_new[wi] for wi in sb_wids if wi in old_to_new]
                if kept_wids:
                    updated_sb_enc.append((sb_p, sb_y0, sb_y1, kept_wids))
            stepback_enclosure_layers[:] = updated_sb_enc

    # Prune any disconnected floating RoofSegment components (e.g. stepback starved by MAX_ZONES_PER_BUILDING
    # or outlier residual LiDAR patches) whose underside lacks support within 0.50m below.
    if (
        not is_hero_preserve
        and micro_zone != MICRO_FORTRESS
        and not is_mauer
        and not is_stade_stand
        and not is_canopy_only
        and not is_tourbillon_crenellated
    ):
        static_layer_polys: list[tuple[Polygon | MultiPolygon, float, float]] = [
            (l_poly.buffer(0.55, join_style="bevel"), float(l_y0), float(l_y1))
            for l_poly, l_y0, l_y1 in tier_roof_plate_layers
        ]
        static_sup_zones: list[tuple[float, float, float, float, float, float, np.ndarray, int]] = []
        for sz in zones:
            if sz.zone_kind in (ZONE_PLINTH, ZONE_WALL_BAY, ZONE_FLOOR_SLAB, ZONE_INTERIOR_CORE):
                st = sz.col_tris if (sz.col_tris is not None and len(sz.col_tris) > 0) else sz.render_tris
                if len(st) > 0:
                    static_sup_zones.append((
                        float(sz.bounds_min[0]), float(sz.bounds_min[2]),
                        float(sz.bounds_max[0]), float(sz.bounds_max[2]),
                        float(sz.bounds_min[1]), float(sz.bounds_max[1]),
                        st,
                        int(sz.zone_kind),
                    ))

        def _mark_supported_by_upward_tris(
            comp: dict,
            cand_tris_list: list[np.ndarray],
            max_gap: float = 0.50,
            allow_sloped_ridge: bool = False,
        ) -> None:
            if not cand_tris_list:
                return
            ltris = np.concatenate(cand_tris_list, axis=0)
            cr = np.cross(ltris[:, 1] - ltris[:, 0], ltris[:, 2] - ltris[:, 0])
            nlen = np.linalg.norm(cr, axis=1)
            t_max_y = ltris[:, :, 1].max(axis=1)
            t_min_y = ltris[:, :, 1].min(axis=1)
            up_mask_loc = (
                ((cr[:, 1] / np.maximum(1e-9, nlen)) > 0.15)
                & (t_max_y >= float(comp["y0"]) - max_gap)
                & (t_max_y <= float(comp["y1"]) + 0.35)
            )
            if not allow_sloped_ridge:
                up_mask_loc &= (t_min_y >= float(comp["y0"]) - max_gap - 0.55)
            up = ltris[up_mask_loc]
            if len(up) == 0:
                return
            ax, az, ay = up[:, 0, 0], up[:, 0, 2], up[:, 0, 1]
            bx, bz, by = up[:, 1, 0], up[:, 1, 2], up[:, 1, 1]
            cx_t, cz_t, cy_t = up[:, 2, 0], up[:, 2, 2], up[:, 2, 1]
            v0x, v0z = cx_t - ax, cz_t - az
            v1x, v1z = bx - ax, bz - az
            denom = v0x * v1z - v0z * v1x
            vt = np.abs(denom) > 1e-8
            if not np.any(vt):
                return
            ax, az, ay, by, cy_t = ax[vt], az[vt], ay[vt], by[vt], cy_t[vt]
            v0x, v0z, v1x, v1z, inv_d = v0x[vt], v0z[vt], v1x[vt], v1z[vt], 1.0 / denom[vt]
            low_xz, low_y, sup_ok = comp["low_xz"], comp["low_y"], comp["sup_ok"]
            for pi in range(len(low_xz)):
                if sup_ok[pi]:
                    continue
                v2x, v2z = low_xz[pi, 0] - ax, low_xz[pi, 1] - az
                uu = (v2x * v1z - v2z * v1x) * inv_d
                vv = (v0x * v2z - v0z * v2x) * inv_d
                ins = (uu >= -0.08) & (vv >= -0.08) & (uu + vv <= 1.08)
                if np.any(ins):
                    y_loc = ay[ins] + uu[ins] * (cy_t[ins] - ay[ins]) + vv[ins] * (by[ins] - ay[ins])
                    y_hi_cap = float(comp["y1"]) + 0.35
                    if np.any((y_loc >= low_y[pi] - max_gap) & (y_loc <= y_hi_cap)):
                        sup_ok[pi] = True

        def _split_roof_zone_comps(rz: CgaZoneMesh) -> list[dict]:
            tris = rz.render_tris
            n_t = len(tris)
            if n_t == 0:
                return []
            q = np.round(tris.reshape(-1, 3) * 200.0).astype(np.int64)
            _, inv = np.unique(np.ascontiguousarray(q).view(np.dtype((np.void, 24))).ravel(), return_inverse=True)
            ti = inv.reshape(n_t, 3)
            parent = list(range(int(inv.max()) + 1))

            def _find(x: int) -> int:
                while parent[x] != x:
                    parent[x] = parent[parent[x]]
                    x = parent[x]
                return x

            for a, b, c in ti:
                ra, rb, rc = _find(int(a)), _find(int(b)), _find(int(c))
                if ra != rb:
                    parent[rb] = ra
                    rb = ra
                if ra != rc:
                    parent[rc] = ra
            groups: dict[int, list[int]] = defaultdict(list)
            for idx_t in range(n_t):
                groups[_find(int(ti[idx_t, 0]))].append(idx_t)

            comps_out: list[dict] = []
            for t_idxs in groups.values():
                idx_arr = np.asarray(t_idxs, dtype=np.int64)
                ctris = tris[idx_arr]
                cverts = ctris.reshape(-1, 3)
                cq = np.round(cverts * 200.0).astype(np.int64)
                _, uidx = np.unique(np.ascontiguousarray(cq).view(np.dtype((np.void, 24))).ravel(), return_index=True)
                uverts = cverts[uidx]
                cy0 = float(cverts[:, 1].min())
                cy1 = float(cverts[:, 1].max())
                low_v = uverts[uverts[:, 1] <= cy0 + 0.35]
                if len(low_v) == 0:
                    low_v = uverts
                comps_out.append({
                    "r_idx": rz.zone_index,
                    "idx_arr": idx_arr,
                    "tris": ctris,
                    "x0": float(cverts[:, 0].min()), "z0": float(cverts[:, 2].min()),
                    "x1": float(cverts[:, 0].max()), "z1": float(cverts[:, 2].max()),
                    "y0": cy0, "y1": cy1,
                    "low_xz": low_v[:, [0, 2]], "low_y": low_v[:, 1],
                    "sup_ok": np.zeros(len(low_v), dtype=bool),
                    "supported": False,
                })
            return comps_out

        elig_r_idxs = [
            z.zone_index for z in zones
            if z.zone_kind == ZONE_ROOF_SEGMENT
            and (z.flags & (ZONE_FLAG_OVERPASS_DECK | ZONE_FLAG_ELEVATED_SPAN)) == 0
            and len(z.render_tris) > 0
        ]
        all_rc: list[dict] = []
        for r_idx in elig_r_idxs:
            all_rc.extend(_split_roof_zone_comps(zones[r_idx]))

        def _comp_xz_union(ctris: np.ndarray, upward_only: bool = False) -> Polygon | MultiPolygon:
            if len(ctris) == 0:
                return Polygon()
            cr = np.cross(ctris[:, 1] - ctris[:, 0], ctris[:, 2] - ctris[:, 0])
            nl = np.linalg.norm(cr, axis=1)
            ny_chk = cr[:, 1] if upward_only else np.abs(cr[:, 1])
            mask = (nl > 1e-6) & (ny_chk / np.maximum(1e-9, nl) > 0.15)
            sel = ctris[mask]
            if len(sel) == 0:
                return Polygon()
            polys = shapely.polygons(sel[:, :, [0, 2]])
            v_mask = shapely.is_valid(polys)
            if not np.all(v_mask):
                polys = np.where(v_mask, polys, shapely.buffer(polys, 0.0))
            polys = polys[(~shapely.is_empty(polys)) & (shapely.area(polys) > 0.01)]
            return unary_union(polys) if len(polys) > 0 else Polygon()

        static_deck_polys: list[tuple[Polygon | MultiPolygon, float, float]] = [
            (l_poly, float(l_y0), float(l_y1))
            for l_poly, l_y0, l_y1 in tier_roof_plate_layers
        ]

        def _fill_enclosed_wall_loops(poly_u: Polygon | MultiPolygon) -> Polygon | MultiPolygon:
            if poly_u.is_empty:
                return poly_u
            geoms = list(poly_u.geoms) if isinstance(poly_u, MultiPolygon) else [poly_u]
            filled = [Polygon(g.exterior) if isinstance(g, Polygon) and not g.is_empty else g for g in geoms]
            return unary_union(filled) if filled else Polygon()

        def _matching_decks_for_comp(comp: dict, gap_h: float) -> tuple[list[Polygon | MultiPolygon], list[Polygon | MultiPolygon]]:
            cy0_c = comp["y0"]
            cy1_c = comp["y1"]
            cx0_c, cz0_c, cx1_c, cz1_c = comp["x0"], comp["z0"], comp["x1"], comp["z1"]
            decks = [
                sp for sp, sy0, sy1 in static_deck_polys
                if sy1 >= cy0_c - gap_h and sy0 <= cy1_c + 0.30
            ]
            wall_decks: list[Polygon | MultiPolygon] = []
            wall_sup_polys: list[Polygon | MultiPolygon] = []
            for sx0, sz0, sx1, sz1, sy0, sy1, st, z_kind in static_sup_zones:
                if z_kind not in (ZONE_PLINTH, ZONE_WALL_BAY, ZONE_FLOOR_SLAB, ZONE_INTERIOR_CORE):
                    continue
                if (
                    sy1 < cy0_c - gap_h
                    or sy0 > cy1_c + 0.30
                    or sx1 < cx0_c - 0.85
                    or sx0 > cx1_c + 0.85
                    or sz1 < cz0_c - 0.85
                    or sz0 > cz1_c + 0.85
                ):
                    continue
                # Partition upward faces by local elevation band so a tall hillside plinth or taller wing
                # wall passing past cy0_c cannot pretend its surface supports a mid-story hover-lid at cy0_c.
                st_min_y = st[:, :, 1].min(axis=1)
                st_max_y = st[:, :, 1].max(axis=1)
                st_band = st[
                    (st_max_y >= cy0_c - gap_h)
                    & (st_max_y <= cy1_c + 0.30)
                    & (st_min_y >= cy0_c - gap_h - 0.55)
                ]
                if len(st_band) == 0:
                    continue
                su = _comp_xz_union(st_band, upward_only=True)
                if not su.is_empty:
                    if z_kind == ZONE_WALL_BAY:
                        wall_decks.append(su)
                    else:
                        decks.append(su)
            if wall_decks:
                decks.extend(wall_decks)
                wall_sup_polys.extend(wall_decks)
                # Closed wall-bay loops (or wall wings abutting same-elevation slabs/cores) genuinely
                # carry roof spans across wall-only tiers that lack a separate FloorSlab zone.
                valid_decks = [d if d.is_valid else d.buffer(0) for d in decks if not d.is_empty]
                combined_u = shapely.union_all(valid_decks, grid_size=1e-4).buffer(0.45, join_style="bevel") if valid_decks else Polygon()
                enclosed = _fill_enclosed_wall_loops(combined_u)
                if not enclosed.is_empty:
                    decks.append(enclosed)
                    wall_sup_polys.append(enclosed)
            return decks, wall_sup_polys

        def _check_comp_area_supported(comp: dict, sup_polys_xz: list[Polygon | MultiPolygon]) -> bool:
            cpoly = comp.get("poly_xz")
            if cpoly is None:
                cpoly = _comp_xz_union(comp["tris"])
                comp["poly_xz"] = cpoly
            c_area = float(cpoly.area)
            if c_area <= 0.05:
                return True
            if not sup_polys_xz:
                return False
            valid_sup = [d if d.is_valid else d.buffer(0) for d in sup_polys_xz if not d.is_empty]
            if not valid_sup:
                return False
            sup_u = shapely.union_all(valid_sup, grid_size=1e-4).buffer(0.85, join_style="bevel")
            uncov = float(cpoly.difference(sup_u).area)
            return uncov <= max(1.5, 0.30 * c_area)

        for comp in all_rc:
            low_xz = comp["low_xz"]
            sup_ok = comp["sup_ok"]
            cy0 = comp["y0"]
            cy1 = comp["y1"]
            cx0, cz0, cx1, cz1 = comp["x0"], comp["z0"], comp["x1"], comp["z1"]
            is_flat_comp = (cy1 - cy0) <= 0.45
            flat_gap = 0.28 if is_flat_comp else 0.60
            has_static_under = any(
                sy1 >= cy0 - flat_gap
                and sx1 >= cx0 - 0.85 and sx0 <= cx1 + 0.85
                and sz1 >= cz0 - 0.85 and sz0 <= cz1 + 0.85
                for sx0, sz0, sx1, sz1, _sy0, sy1, _, _ in static_sup_zones
            )
            if not has_static_under:
                continue
            for s_poly, sy0, sy1 in static_layer_polys:
                if (sy1 - sy0) <= 0.45 and sy0 - flat_gap <= cy0 <= sy1 + flat_gap:
                    sup_ok |= shapely.contains_xy(s_poly, low_xz[:, 0], low_xz[:, 1])
            matching_decks, wall_sup_polys = _matching_decks_for_comp(comp, flat_gap)
            for wp in wall_sup_polys:
                if not np.all(sup_ok):
                    sup_ok |= shapely.contains_xy(wp.buffer(0.75, join_style="bevel"), low_xz[:, 0], low_xz[:, 1])
            if not np.all(sup_ok):
                cand_static = [
                    st for sx0, sz0, sx1, sz1, sy0, sy1, st, _ in static_sup_zones
                    if sy0 <= cy0 + 0.60 and sy1 >= cy0 - flat_gap
                    and sx1 >= cx0 - 0.55 and sx0 <= cx1 + 0.55
                    and sz1 >= cz0 - 0.55 and sz0 <= cz1 + 0.55
                ]
                _mark_supported_by_upward_tris(comp, cand_static, max_gap=flat_gap)
            sup_ratio = float(np.mean(sup_ok)) if len(sup_ok) > 0 else 0.0
            n_sup_pts = int(np.count_nonzero(sup_ok))
            if sup_ratio >= (0.70 if is_flat_comp else 0.40) and (n_sup_pts >= 2 or len(low_xz) <= 1):
                if _check_comp_area_supported(comp, matching_decks):
                    comp["supported"] = True

        for _ in range(8):
            sup_comps = [c for c in all_rc if c["supported"]]
            if not sup_comps or len(sup_comps) == len(all_rc):
                break
            progressed = False
            for comp in all_rc:
                if comp["supported"]:
                    continue
                cy0 = comp["y0"]
                cy1 = comp["y1"]
                cx0, cz0, cx1, cz1 = comp["x0"], comp["z0"], comp["x1"], comp["z1"]
                is_flat_comp = (cy1 - cy0) <= 0.45
                gap_bfs = 0.28 if is_flat_comp else 0.50
                cand_sup = [
                    oc for oc in sup_comps
                    if oc["y0"] <= cy0 + 0.25 and oc["y1"] >= cy0 - gap_bfs
                    and oc["x1"] >= cx0 - 0.50 and oc["x0"] <= cx1 + 0.50
                    and oc["z1"] >= cz0 - 0.50 and oc["z0"] <= cz1 + 0.50
                ]
                if not cand_sup:
                    continue
                if is_flat_comp:
                    # A flat slab hovering >0.28m above any floor/roof surface cannot claim sideways support
                    # from a neighboring gable ridge unless it ALREADY rests on static walls/decks or sits
                    # directly on top of sloped ridge triangles whose local interpolated height meets cy0.
                    cand_under = [
                        oc for oc in cand_sup
                        if oc["y0"] <= cy0 - 0.01 and oc["y1"] >= cy0 - 0.28
                    ]
                    if not cand_under:
                        continue
                    has_static_touch = bool(np.any(comp["sup_ok"]))
                    _mark_supported_by_upward_tris(
                        comp, [oc["tris"] for oc in cand_under], max_gap=0.28, allow_sloped_ridge=has_static_touch,
                    )
                else:
                    _mark_supported_by_upward_tris(comp, [oc["tris"] for oc in cand_sup], max_gap=gap_bfs)
                if float(np.mean(comp["sup_ok"])) >= (0.65 if is_flat_comp else 0.40):
                    matching_decks = _matching_decks_for_comp(comp, gap_bfs)[0] + [
                        oc.get("poly_xz") or _comp_xz_union(oc["tris"])
                        for oc in cand_sup
                    ]
                    if _check_comp_area_supported(comp, matching_decks):
                        comp["supported"] = True
                        progressed = True
            if not progressed:
                break

        by_ridx: dict[int, list[dict]] = defaultdict(list)
        for comp in all_rc:
            by_ridx[comp["r_idx"]].append(comp)
        empty_r_idxs: set[int] = set()
        for r_idx, clist in by_ridx.items():
            kept_c = [c for c in clist if c["supported"]]
            if len(kept_c) == len(clist):
                continue
            rz = zones[r_idx]
            l2_si = zone_lod2_idx.get(r_idx)
            if not kept_c:
                empty_r_idxs.add(r_idx)
                continue
            keep_idx = np.concatenate([c["idx_arr"] for c in kept_c])
            rz.render_tris = rz.render_tris[keep_idx]
            rz.render_mats = rz.render_mats[keep_idx]
            rz.render_ao = rz.render_ao[keep_idx]
            rz.render_uvs = rz.render_uvs[keep_idx]
            rz.col_tris = rz.render_tris
            rz.col_mats = rz.render_mats
            pts_k = rz.render_tris.reshape(-1, 3)
            rz.bounds_min = pts_k.min(axis=0)
            rz.bounds_max = pts_k.max(axis=0)
            if l2_si is not None:
                lod2_solids[l2_si] = (rz.render_tris, pal["roof"])

        # Prune any 5b-iii stepback wall whose covering roof was pruned above it
        orphan_sb: set[int] = set()
        if empty_r_idxs and sb_all_wall_idxs:
            rem_roof_zs = [
                z for z in zones
                if z.zone_kind == ZONE_ROOF_SEGMENT and z.zone_index not in empty_r_idxs and len(z.render_tris) > 0
            ]
            for sz in zones:
                if sz.zone_index not in sb_all_wall_idxs:
                    continue
                has_cap = any(
                    rz.bounds_max[0] >= sz.bounds_min[0] - 0.5 and rz.bounds_min[0] <= sz.bounds_max[0] + 0.5
                    and rz.bounds_max[2] >= sz.bounds_min[2] - 0.5 and rz.bounds_min[2] <= sz.bounds_max[2] + 0.5
                    and rz.bounds_max[1] >= sz.bounds_max[1] - 0.25
                    for rz in rem_roof_zs
                )
                if not has_cap:
                    orphan_sb.add(sz.zone_index)

        _prune_zones_by_index(empty_r_idxs | orphan_sb)

        # Final per-component 3D/upward-surface seating sweep matching the export & --verify-rcga gate
        # so multi-wing packed RoofSegment zones can never smuggle a disconnected hover-lid past pruning.
        if micro_zone != MICRO_FORTRESS:
            nr_groups_post = [
                (
                    z.col_tris if len(z.col_tris) > 0 else z.render_tris,
                    z.bounds_min,
                    z.bounds_max,
                )
                for z in zones
                if z.zone_kind in (ZONE_PLINTH, ZONE_WALL_BAY, ZONE_FLOOR_SLAB, ZONE_INTERIOR_CORE)
                and (len(z.col_tris) > 0 or len(z.render_tris) > 0)
            ]
            rz_tris_post = [
                (z.zone_index, z.render_tris)
                for z in zones
                if z.zone_kind == ZONE_ROOF_SEGMENT
                and (z.flags & (ZONE_FLAG_OVERPASS_DECK | ZONE_FLAG_ELEVATED_SPAN)) == 0
                and len(z.render_tris) > 0
            ]
            if nr_groups_post and rz_tris_post:
                bad_post = _find_unsupported_roof_comp_tri_groups(
                    nr_groups_post, rz_tris_post, y_tol=0.60, xz_pad=0.55, flat_y_tol=0.35,
                )
                if bad_post:
                    bad_by_z: dict[int, list[np.ndarray]] = defaultdict(list)
                    for bz_i, b_idxs in bad_post:
                        bad_by_z[bz_i].append(b_idxs)
                    drop_post_z: set[int] = set()
                    for bz_i, arrs in bad_by_z.items():
                        rz = zones[bz_i]
                        n_rt = len(rz.render_tris)
                        keep_m = np.ones(n_rt, dtype=bool)
                        for a in arrs:
                            keep_m[a] = False
                        if not np.any(keep_m):
                            drop_post_z.add(bz_i)
                            continue
                        rz.render_tris = rz.render_tris[keep_m]
                        rz.render_mats = rz.render_mats[keep_m]
                        rz.render_ao = rz.render_ao[keep_m]
                        rz.render_uvs = rz.render_uvs[keep_m]
                        rz.col_tris = rz.render_tris
                        rz.col_mats = rz.render_mats
                        pts_p = rz.render_tris.reshape(-1, 3)
                        rz.bounds_min = pts_p.min(axis=0)
                        rz.bounds_max = pts_p.max(axis=0)
                        l2_si = zone_lod2_idx.get(bz_i)
                        if l2_si is not None:
                            lod2_solids[l2_si] = (rz.render_tris, pal["roof"])
                    if drop_post_z:
                        _prune_zones_by_index(drop_post_z)

        # Merge any post-prune leftover sliver RoofSegment (area < 9 m^2 or w_eff < 1.25 m)
        # into its nearest major RoofSegment so no isolated thin fin survives zone trimming.
        if not is_hero_preserve and micro_zone != MICRO_FORTRESS:
            surv_r = [
                z for z in zones
                if z.zone_kind == ZONE_ROOF_SEGMENT
                and (z.flags & (ZONE_FLAG_OVERPASS_DECK | ZONE_FLAG_ELEVATED_SPAN)) == 0
                and len(z.render_tris) > 0
            ]
            if len(surv_r) >= 2:
                r_metrics: list[tuple[CgaZoneMesh, float, float, float]] = []
                for rz in surv_r:
                    r_u = _comp_xz_union(rz.render_tris, upward_only=False)
                    if r_u.is_empty:
                        r_area, r_weff = 0.0, 0.0
                    else:
                        r_area = float(r_u.area)
                        r_weff = 2.0 * r_area / max(1e-6, float(r_u.length))
                    r_dy = float(rz.bounds_max[1] - rz.bounds_min[1])
                    r_metrics.append((rz, r_area, r_weff, r_dy))
                majors = [m for m in r_metrics if m[1] >= 10.0 and m[2] >= 1.25]
                if not majors:
                    majors = [max(r_metrics, key=lambda m: m[1])]
                major_zidxs = {mj[0].zone_index for mj in majors}
                slivers = [m for m in r_metrics if m[0].zone_index not in major_zidxs and m[3] > 2.5 and (m[1] < 10.0 or m[2] < 1.25)]
                if slivers:
                    non_roof_mask = 0
                    for z_nr in zones:
                        if z_nr.zone_kind != ZONE_ROOF_SEGMENT:
                            non_roof_mask |= (1 << z_nr.zone_index)
                    merged_sliver_idxs: set[int] = set()
                    for rz_s, _, _, _ in slivers:
                        s_cx = 0.5 * float(rz_s.bounds_min[0] + rz_s.bounds_max[0])
                        s_cz = 0.5 * float(rz_s.bounds_min[2] + rz_s.bounds_max[2])
                        target_rz = min(
                            majors,
                            key=lambda m: math.hypot(
                                s_cx - 0.5 * float(m[0].bounds_min[0] + m[0].bounds_max[0]),
                                s_cz - 0.5 * float(m[0].bounds_min[2] + m[0].bounds_max[2]),
                            ),
                        )[0]
                        comb = _separate_and_concat_solid_parts([
                            (target_rz.render_tris, target_rz.render_mats, target_rz.render_ao, target_rz.render_uvs),
                            (rz_s.render_tris, rz_s.render_mats, rz_s.render_ao, rz_s.render_uvs),
                        ])
                        target_rz.render_tris, target_rz.render_mats, target_rz.render_ao, target_rz.render_uvs = comb
                        target_rz.col_tris = comb[0]
                        target_rz.col_mats = comb[1]
                        pts_c = comb[0].reshape(-1, 3)
                        target_rz.bounds_min = pts_c.min(axis=0)
                        target_rz.bounds_max = pts_c.max(axis=0)
                        target_rz.support_mask |= (rz_s.support_mask & non_roof_mask)
                        target_rz.support_mask &= ~(1 << target_rz.zone_index)
                        l2_t = zone_lod2_idx.get(target_rz.zone_index)
                        if l2_t is not None:
                            lod2_solids[l2_t] = (comb[0], pal["roof"])
                        l2_s = zone_lod2_idx.get(rz_s.zone_index)
                        if l2_s is not None:
                            lod2_solids[l2_s] = (np.empty((0, 3, 3), dtype=np.float64), pal["roof"])
                        merged_sliver_idxs.add(rz_s.zone_index)
                    if merged_sliver_idxs:
                        _prune_zones_by_index(merged_sliver_idxs)

    def _clamp_interior_cores() -> None:
        wall_zones = [z for z in zones if z.zone_kind == ZONE_WALL_BAY]
        roof_zones = [z for z in zones if z.zone_kind == ZONE_ROOF_SEGMENT and len(z.render_tris) > 0]
        slab_zones = [z for z in zones if z.zone_kind == ZONE_FLOOR_SLAB and len(z.render_tris) > 0]
        drop_cores: set[int] = set()
        for cz in zones:
            if cz.zone_kind != ZONE_INTERIOR_CORE or len(cz.render_tris) == 0:
                continue
            if not wall_zones:
                if not roof_zones:
                    drop_cores.add(cz.zone_index)
                continue
            cx0, cz0 = float(cz.bounds_min[0]), float(cz.bounds_min[2])
            cx1, cz1 = float(cz.bounds_max[0]), float(cz.bounds_max[2])
            cyb, cyt = float(cz.bounds_min[1]), float(cz.bounds_max[1])
            cap_y = cyt

            local_roof_mins: list[float] = []
            for rz in roof_zones:
                if float(rz.bounds_max[0]) < cx0 - 0.15 or float(rz.bounds_min[0]) > cx1 + 0.15:
                    continue
                if float(rz.bounds_max[2]) < cz0 - 0.15 or float(rz.bounds_min[2]) > cz1 + 0.15:
                    continue
                rt = rz.render_tris
                ov = (
                    (rt[:, :, 0].max(axis=1) >= cx0 - 0.15) & (rt[:, :, 0].min(axis=1) <= cx1 + 0.15)
                    & (rt[:, :, 2].max(axis=1) >= cz0 - 0.15) & (rt[:, :, 2].min(axis=1) <= cz1 + 0.15)
                )
                if np.any(ov):
                    r_ys = rt[ov][:, :, 1]
                    hi_ys = r_ys[r_ys > cyb + 0.15]
                    if len(hi_ys) > 0:
                        local_roof_mins.append(float(hi_ys.min()))

            if wall_zones:
                max_wall_top = max(float(w.bounds_max[1]) for w in wall_zones)
                cap_y = min(cap_y, max_wall_top - 0.15)
                if local_roof_mins:
                    cap_y = min(cap_y, min(local_roof_mins) - 0.35)
                ov_slabs = [
                    float(sz.bounds_max[1]) for sz in slab_zones
                    if float(sz.bounds_max[0]) >= cx0 - 0.15 and float(sz.bounds_min[0]) <= cx1 + 0.15
                    and float(sz.bounds_max[2]) >= cz0 - 0.15 and float(sz.bounds_min[2]) <= cz1 + 0.15
                    and float(sz.bounds_max[1]) > cyb + 0.35
                ]
                if ov_slabs:
                    max_slab_core = max(ov_slabs)
                    has_roof_above_slab = any(ry > max_slab_core + 0.35 for ry in local_roof_mins)
                    if not has_roof_above_slab and max_slab_core < max_wall_top - 0.35:
                        cap_y = min(cap_y, max_slab_core - 0.35)

            if cap_y < cyt - 0.02:
                if cap_y <= cyb + 0.35 and wall_zones:
                    drop_cores.add(cz.zone_index)
                else:
                    cap_use = max(cyb + 0.35, cap_y)
                    r_t = cz.render_tris.copy()
                    r_t[:, :, 1] = np.minimum(r_t[:, :, 1], cap_use)
                    cz.render_tris = r_t
                    if cz.col_tris is not None:
                        c_t = cz.col_tris.copy()
                        c_t[:, :, 1] = np.minimum(c_t[:, :, 1], cap_use)
                        cz.col_tris = c_t
                    pts_c = cz.render_tris.reshape(-1, 3)
                    cz.bounds_min = pts_c.min(axis=0)
                    cz.bounds_max = pts_c.max(axis=0)
        _prune_zones_by_index(drop_cores, transfer_bit_to=1)

    def _rewire_upper_wall_support_masks() -> None:
        # Ensure upper WallBays and RoofSegments point support_mask to immediately supporting
        # zones (<= 0.55m below bounds_min.y) rather than leaping across lower stories to plinth.
        def _reaches(src_idx: int, target_idx: int) -> bool:
            seen: set[int] = {src_idx}
            stack: list[int] = [src_idx]
            while stack:
                cur_i = stack.pop()
                if cur_i == target_idx:
                    return True
                sm_i = zones[cur_i].support_mask
                for cand_i in range(len(zones)):
                    if cand_i not in seen and ((sm_i >> cand_i) & 1):
                        seen.add(cand_i)
                        stack.append(cand_i)
            return False

        for z in zones:
            if z.zone_kind not in (ZONE_WALL_BAY, ZONE_ROOF_SEGMENT):
                continue
            yb = float(z.bounds_min[1])
            yt = float(z.bounds_max[1])
            if z.zone_kind == ZONE_WALL_BAY and yb <= plinth_top_y + 0.50:
                continue
            cur_sups = [sz for sz in zones if sz.zone_index != z.zone_index and ((z.support_mask >> sz.zone_index) & 1)]
            best_cur_top = max((float(sz.bounds_max[1]) for sz in cur_sups), default=-1e9)
            if yb - best_cur_top <= 0.50:
                continue
            non_roof_cands = [
                sz for sz in zones
                if sz.zone_index != z.zone_index
                and sz.zone_kind in (ZONE_PLINTH, ZONE_WALL_BAY, ZONE_FLOOR_SLAB, ZONE_INTERIOR_CORE)
                and float(sz.bounds_min[1]) < yb - 0.02
                and float(sz.bounds_max[1]) >= yb - 0.55
                and float(sz.bounds_max[1]) <= max(yb + 0.55, yt - 0.15)
                and sz.bounds_max[0] >= z.bounds_min[0] - 0.50 and sz.bounds_min[0] <= z.bounds_max[0] + 0.50
                and sz.bounds_max[2] >= z.bounds_min[2] - 0.50 and sz.bounds_min[2] <= z.bounds_max[2] + 0.50
                and not _reaches(sz.zone_index, z.zone_index)
            ]
            if non_roof_cands:
                # Prefer FloorSlab / WallBay closest to yb
                non_roof_cands.sort(key=lambda sz: abs(float(sz.bounds_max[1]) - yb))
                top_ref = float(non_roof_cands[0].bounds_max[1])
                chosen = [sz for sz in non_roof_cands if float(sz.bounds_max[1]) >= top_ref - 0.55]
                new_m = 0
                for sz in chosen:
                    if not _reaches(sz.zone_index, z.zone_index):
                        new_m |= (1 << sz.zone_index)
                if new_m != 0:
                    z.support_mask = new_m
                continue
            roof_cands = [
                sz for sz in zones
                if sz.zone_index != z.zone_index
                and sz.zone_kind == ZONE_ROOF_SEGMENT
                and float(sz.bounds_min[1]) < yb - 0.02
                and float(sz.bounds_max[1]) >= yb - 0.55
                and float(sz.bounds_max[1]) <= max(yb + 0.55, yt + 0.25)
                and sz.bounds_max[0] >= z.bounds_min[0] - 0.50 and sz.bounds_min[0] <= z.bounds_max[0] + 0.50
                and sz.bounds_max[2] >= z.bounds_min[2] - 0.50 and sz.bounds_min[2] <= z.bounds_max[2] + 0.50
                and not _reaches(sz.zone_index, z.zone_index)
            ]
            if roof_cands:
                new_m = 0
                for sz in roof_cands:
                    if not _reaches(sz.zone_index, z.zone_index):
                        new_m |= (1 << sz.zone_index)
                if new_m != 0:
                    z.support_mask = new_m

    _clamp_interior_cores()
    _rewire_upper_wall_support_masks()

    # Seat any remaining orphan floating roof components so exact 3D BFS finds 0 unsupported roofs
    def _shift_zone_xyz(rz: CgaZoneMesh, dx: float, dy: float, dz: float) -> None:
        delta = np.array([dx, dy, dz], dtype=np.float64)
        old_xz = rz.render_tris[:, :, [0, 2]].copy()
        rz.render_tris += delta
        if rz.col_tris is not None and rz.col_tris is not rz.render_tris:
            rz.col_tris += delta
        rz.bounds_min += delta
        rz.bounds_max += delta
        l2_si = zone_lod2_idx.get(rz.zone_index)
        if l2_si is not None:
            st, sm = lod2_solids[l2_si]
            lod2_solids[l2_si] = (st + delta, sm)
        else:
            for si, (st, sm) in enumerate(lod2_solids):
                if st.shape == rz.render_tris.shape and np.allclose(st[:, :, [0, 2]], old_xz, atol=0.05):
                    lod2_solids[si] = (st + delta, sm)

    # Ceiling matching bake_sion.py's cgaRawRoofYB64 (kept 0.30m inside verify_rcga_outputs' +0.75m guard).
    _auto_roof_y_cap = raw_max_y + 0.45
    if lidar_c6_pts is not None and len(lidar_c6_pts) >= 16:
        _auto_roof_y_cap = max(_auto_roof_y_cap, float(lidar_c6_pts[:, 1].max()) + 0.45)
    # Track original Y bounds so repeated passes cannot cumulatively march a LiDAR roof downward > 0.45m.
    _orig_z_bmin_y = {z.zone_index: float(z.bounds_min[1]) for z in zones}
    _orig_z_bmax_y = {z.zone_index: float(z.bounds_max[1]) for z in zones}

    for _pass_r in range(6):
        bad_rz_idxs = _find_unsupported_roof_zones(zones, y_tol=0.60, xz_pad=0.55)
        if not bad_rz_idxs:
            break
        bad_set = set(bad_rz_idxs)
        sup_idxs = [z.zone_index for z in zones if z.zone_index not in bad_set]
        comps: list[list[int]] = []
        vis_b: set[int] = set()
        for bi in bad_rz_idxs:
            if bi in vis_b:
                continue
            comp = [bi]
            vis_b.add(bi)
            qi = 0
            while qi < len(comp):
                cur = comp[qi]
                qi += 1
                for nxt in bad_rz_idxs:
                    if nxt not in vis_b and _zone_min_dist_3d(zones[cur], zones[nxt], early_tol=0.35) <= 0.35:
                        vis_b.add(nxt)
                        comp.append(nxt)
            comps.append(comp)

        changed_rz = False
        for comp in comps:
            comp_verts = np.unique(np.vstack([zones[ci].render_tris.reshape(-1, 3) for ci in comp]), axis=0)
            comp_tris = np.vstack([zones[ci].render_tris for ci in comp])
            comp_bmin = np.min([zones[ci].bounds_min for ci in comp], axis=0)
            comp_bmax = np.max([zones[ci].bounds_max for ci in comp], axis=0)
            orig_comp_bmax_y = max(_orig_z_bmax_y[ci] for ci in comp)
            max_dy_up = _auto_roof_y_cap - float(comp_bmax[1])
            min_dy_down_ov = (orig_comp_bmax_y - 0.45) - float(comp_bmax[1])
            # True if this roof component already vertically overlaps any supporting zone (e.g. a
            # pitched roof whose eaves dip below the wall-plate slab) — never slam it down > 0.45m.
            comp_y_ov = any(
                float(comp_bmin[1]) <= float(zones[si2].bounds_max[1]) + 0.05
                and float(comp_bmax[1]) >= float(zones[si2].bounds_min[1]) - 0.05
                for si2 in sup_idxs
                if zones[si2].zone_kind != ZONE_ROOF_SEGMENT
            )

            def _shifted_zones(dx_s: float, dy_s: float, dz_s: float) -> list[CgaZoneMesh]:
                dv = np.array([dx_s, dy_s, dz_s], dtype=np.float64)
                return [
                    CgaZoneMesh(
                        zone_index=zones[ci].zone_index, zone_kind=zones[ci].zone_kind,
                        material_class=zones[ci].material_class, flags=zones[ci].flags,
                        support_mask=zones[ci].support_mask, max_hp=zones[ci].max_hp, mass_kg=zones[ci].mass_kg,
                        bounds_min=zones[ci].bounds_min + dv,
                        bounds_max=zones[ci].bounds_max + dv,
                        render_tris=zones[ci].render_tris + dv,
                        render_mats=zones[ci].render_mats, render_ao=zones[ci].render_ao, render_uvs=zones[ci].render_uvs,
                        col_tris=zones[ci].col_tris, col_mats=zones[ci].col_mats,
                    )
                    for ci in comp
                ]

            best_shift: tuple[float, float, float, float] | None = None
            for si in sup_idxs:
                sz = zones[si]
                xz_ov = (
                    float(sz.bounds_max[0]) >= float(comp_bmin[0]) - 0.15
                    and float(comp_bmax[0]) >= float(sz.bounds_min[0]) - 0.15
                    and float(sz.bounds_max[2]) >= float(comp_bmin[2]) - 0.15
                    and float(comp_bmax[2]) >= float(sz.bounds_min[2]) - 0.15
                )
                sz_tris = sz.render_tris if len(sz.render_tris) > 0 else sz.col_tris
                sz_verts = np.unique(sz_tris.reshape(-1, 3), axis=0)
                nr_bonus = 0.0 if sz.zone_kind != ZONE_ROOF_SEGMENT else 0.5
                y_ov = comp_y_ov
                vert_ok = False
                if xz_ov:
                    sup_y_cand: list[float] = []
                    for p in comp_verts:
                        if float(sz.bounds_min[0]) - 0.15 <= p[0] <= float(sz.bounds_max[0]) + 0.15 and float(sz.bounds_min[2]) - 0.15 <= p[2] <= float(sz.bounds_max[2]) + 0.15:
                            d_xz = np.maximum(0.0, np.maximum(sz_tris[:, :, 0].min(axis=1) - p[0], p[0] - sz_tris[:, :, 0].max(axis=1))) + \
                                   np.maximum(0.0, np.maximum(sz_tris[:, :, 2].min(axis=1) - p[2], p[2] - sz_tris[:, :, 2].max(axis=1)))
                            near_t = sz_tris[d_xz <= 0.25]
                            if len(near_t) > 0:
                                sup_y_cand.append(float(near_t[:, :, 1].max()) - float(p[1]) - 0.14)
                                sup_y_cand.append(float(near_t[:, :, 1].min()) - float(p[1]) - 0.14)
                    for q in sz_verts:
                        if float(comp_bmin[0]) - 0.15 <= q[0] <= float(comp_bmax[0]) + 0.15 and float(comp_bmin[2]) - 0.15 <= q[2] <= float(comp_bmax[2]) + 0.15:
                            d_xz = np.maximum(0.0, np.maximum(comp_tris[:, :, 0].min(axis=1) - q[0], q[0] - comp_tris[:, :, 0].max(axis=1))) + \
                                   np.maximum(0.0, np.maximum(comp_tris[:, :, 2].min(axis=1) - q[2], q[2] - comp_tris[:, :, 2].max(axis=1)))
                            near_c = comp_tris[d_xz <= 0.25]
                            if len(near_c) > 0:
                                sup_y_cand.append(float(q[1]) - float(near_c[:, :, 1].min()) - 0.14)
                    if sup_y_cand:
                        # Never lift a LiDAR-fitted roof past _auto_roof_y_cap, and never slam a
                        # vertically-overlapping roof downward by > 0.45m just to kiss a wall-plate slab.
                        min_dy_allow = min_dy_down_ov if y_ov else -1e9
                        dy_filtered = [dy for dy in sup_y_cand if min_dy_allow <= dy <= max_dy_up + 1e-6]
                        downs = sorted([dy for dy in dy_filtered if dy < -0.02], reverse=True)
                        ups = sorted([dy for dy in dy_filtered if dy >= -0.02])
                        dy_trials = downs + ups
                        best_dy_ok: float | None = None
                        for dy_t in dy_trials[:8]:
                            tmp_z = _shifted_zones(0.0, dy_t, 0.0)
                            d_post = min(_zone_min_dist_3d(tz, sz, early_tol=0.28) for tz in tmp_z)
                            if d_post <= 0.28:
                                best_dy_ok = dy_t
                                break
                            # One refinement step if vertical gap remained
                            dy_ref = dy_t - min(2.0, d_post)
                            if dy_ref >= min_dy_allow:
                                tmp_z2 = _shifted_zones(0.0, dy_ref, 0.0)
                                if min(_zone_min_dist_3d(tz, sz, early_tol=0.28) for tz in tmp_z2) <= 0.28:
                                    best_dy_ok = dy_ref
                                    break
                        if best_dy_ok is not None:
                            vert_ok = True
                            score = abs(best_dy_ok) + nr_bonus
                            if best_shift is None or score < best_shift[0]:
                                best_shift = (score, 0.0, best_dy_ok, 0.0)

                if not vert_ok and not comp_y_ov:
                    # 3D nearest-point shift against vertices + triangle midpoints/centroids of sz
                    sz_samples = np.vstack([
                        sz_verts,
                        sz_tris.mean(axis=1),
                        0.5 * (sz_tris[:, 0] + sz_tris[:, 1]),
                        0.5 * (sz_tris[:, 1] + sz_tris[:, 2]),
                        0.5 * (sz_tris[:, 2] + sz_tris[:, 0]),
                    ])
                    d_min_3d = 1e9
                    best_vec = None
                    for p in comp_verts:
                        diffs = sz_samples - p[None, :]
                        d2s = np.sum(diffs * diffs, axis=1)
                        k = int(np.argmin(d2s))
                        d3 = math.sqrt(float(d2s[k]))
                        if d3 < d_min_3d:
                            d_min_3d = d3
                            best_vec = diffs[k]
                    if best_vec is not None and d_min_3d > 0.20:
                        shrink = max(0.0, d_min_3d - 0.14) / max(1e-6, d_min_3d)
                        vec = best_vec * shrink
                        if float(vec[1]) <= max_dy_up + 1e-6 and (not y_ov or float(vec[1]) >= min_dy_down_ov - 1e-6):
                            score = d_min_3d + nr_bonus + 10.0
                            if best_shift is None or score < best_shift[0]:
                                best_shift = (score, float(vec[0]), float(vec[1]), float(vec[2]))

            if best_shift is not None:
                _, dx, dy, dz = best_shift
                if abs(dx) + abs(dy) + abs(dz) > 0.02:
                    for ci in comp:
                        _shift_zone_xyz(zones[ci], dx, dy, dz)
                    changed_rz = True
        if not changed_rz:
            break

    # Prune any roof component still unreachable under vertex-to-triangle BFS (no standalone bearing posts).
    _rem_bad_rz = _find_unsupported_roof_zones(zones, y_tol=0.60, xz_pad=0.55)
    if _rem_bad_rz:
        _prune_zones_by_index(set(_rem_bad_rz))
    # Post-prune pitched-zone guarantee: if any Clavau/OldTown building (>= 10 m^2, non-hero)
    # still has a flat (<0.66m span) roof after all filtering, upgrade it in-place to a
    # watertight footprint-clipped Valais pitched roof strictly <= raw_max_y + 0.65m.
    if (
        micro_zone in (MICRO_CLAVAU, MICRO_OLD_TOWN)
        and not is_hero_preserve
        and not is_mauer
        and objektart in ("Gebaeude Einzelhaus", "Offenes Gebaeude", "Flugdach")
        and plinth_fp is not None
        and not plinth_fp.is_empty
        and 10.0 <= plinth_fp.area <= 4000.0
    ):
        rem_roofs = [z for z in zones if z.zone_kind == ZONE_ROOF_SEGMENT and len(z.render_tris) > 0]
        if rem_roofs:
            r_y0 = min(float(z.bounds_min[1]) for z in rem_roofs)
            r_y1 = max(float(z.bounds_max[1]) for z in rem_roofs)
            if (r_y1 - r_y0) < 0.66:
                y_ridge_p = min(raw_max_y + 0.65, max(r_y1 + 0.56, r_y0 + 0.85))
                y_eave_p = max(plinth_top_y + 0.25, min(r_y0 - 0.15, y_ridge_p - 0.85))
                if (y_ridge_p - y_eave_p) >= 0.68:
                    hip_mat = PAL_ROOF_LAUZES if pal["roof"] == PAL_ROOF_INDUSTRIAL else pal["roof"]
                    hip_trim = _roof_trim_mat(hip_mat)
                    hip_res = _build_valais_poly_pitched_roof_prism(
                        plinth_fp, y_eave_p, y_ridge_p, hip_mat, hip_trim
                    )
                    if hip_res is None:
                        # Guaranteed-watertight stepped Valais mansard fallback (2 closed prisms, 0 overhang)
                        fp_clean = _clean_polygon_2d(plinth_fp.simplify(0.20, preserve_topology=True), min_area=4.0) or plinth_fp
                        fp_in = None
                        for d_in in (1.4, 0.9, 0.55, 0.32):
                            cand_in = fp_clean.buffer(-d_in, join_style="bevel")
                            if not cand_in.is_empty:
                                if isinstance(cand_in, MultiPolygon):
                                    cand_in = max(cand_in.geoms, key=lambda g: g.area)
                                if isinstance(cand_in, Polygon) and cand_in.area >= 1.2:
                                    fp_in = _clean_polygon_2d(cand_in.simplify(0.20, preserve_topology=True), min_area=1.0)
                                    if fp_in is not None:
                                        break
                        if fp_in is not None:
                            mid_y = y_eave_p + 0.42 * (y_ridge_p - y_eave_p)
                            p_lo = extrude_2d_poly_prism(
                                np.array([0.0, y_eave_p, 0.0]), u_xz, v_xz, n_up, fp_to_uv(fp_clean),
                                0.0, mid_y - y_eave_p,
                                mat_top=hip_mat, mat_bot=hip_trim, mat_side=hip_trim,
                                ao_top=232, ao_bot=168, ao_side=205,
                            )
                            p_hi = extrude_2d_poly_prism(
                                np.array([0.0, mid_y - 0.04, 0.0]), u_xz, v_xz, n_up, fp_to_uv(fp_in),
                                0.0, y_ridge_p - (mid_y - 0.04),
                                mat_top=hip_mat, mat_bot=hip_trim, mat_side=hip_mat,
                                ao_top=246, ao_bot=185, ao_side=224,
                            )
                            hip_res = (_concat_parts([p_lo, p_hi]), np.array([bldg_center_xz[0], mid_y, bldg_center_xz[1]]))
                    if hip_res is not None:
                        (ht, hm_a, hao, huv), _ = hip_res
                        rz0 = rem_roofs[0]
                        rz0.render_tris = ht
                        rz0.render_mats = hm_a
                        rz0.render_ao = hao
                        rz0.render_uvs = huv
                        rz0.col_tris = ht
                        rz0.col_mats = hm_a
                        hpts = ht.reshape(-1, 3)
                        rz0.bounds_min = hpts.min(axis=0)
                        rz0.bounds_max = hpts.max(axis=0)
                        l2_si0 = zone_lod2_idx.get(rz0.zone_index)
                        if l2_si0 is not None:
                            lod2_solids[l2_si0] = (ht, hip_mat)

    # Final Single-Authority Whole-City Anti-Cave-In + Exposed FloorSlab Roof-Closure Pass:
    # Runs AFTER orphan roof pruning and OldTown/Clavau pitched upgrades so NO downstream pass
    # can re-open an uncovered FloorSlab or push a roof below its FloorSlab!
    if (
        not name
        and not is_hero_preserve
        and micro_zone != MICRO_FORTRESS
        and not is_mauer
        and not is_stade_stand
        and not is_canopy_only
        and not is_tourbillon_crenellated
    ):
        def _extract_slab_layers_final() -> list[tuple[int, float, Polygon | MultiPolygon]]:
            out_sl: list[tuple[int, float, Polygon | MultiPolygon]] = []
            for sz_p in zones:
                if sz_p.zone_kind == ZONE_FLOOR_SLAB and len(sz_p.col_tris) > 0:
                    st_p = sz_p.col_tris
                    cr_p = np.cross(st_p[:, 1] - st_p[:, 0], st_p[:, 2] - st_p[:, 0])
                    nl_p = np.linalg.norm(cr_p, axis=1)
                    up_p = st_p[(nl_p > 1e-6) & (cr_p[:, 1] / np.maximum(1e-9, nl_p) > 0.70)]
                    if len(up_p) > 0:
                        sp_l = [Polygon(t[:, [0, 2]]) for t in up_p]
                        sp_l = [p for p in sp_l if p.is_valid and p.area > 1e-4]
                        if sp_l:
                            out_sl.append((sz_p.zone_index, float(up_p[:, :, 1].max()), unary_union(sp_l)))
            out_sl.sort(key=lambda item: item[1], reverse=True)
            return out_sl

        def _split_zone_tris_comps(tris: np.ndarray) -> list[np.ndarray]:
            n_t = len(tris)
            if n_t == 0:
                return []
            q = np.round(tris.reshape(-1, 3) * 200.0).astype(np.int64)
            _, inv = np.unique(np.ascontiguousarray(q).view(np.dtype((np.void, 24))).ravel(), return_inverse=True)
            ti = inv.reshape(n_t, 3)
            par = list(range(int(inv.max()) + 1))

            def _find(x: int) -> int:
                while par[x] != x:
                    par[x] = par[par[x]]
                    x = par[x]
                return x

            for a, b_i, c in ti:
                ra, rb, rc = _find(int(a)), _find(int(b_i)), _find(int(c))
                if ra != rb:
                    par[rb] = ra
                    rb = ra
                if ra != rc:
                    par[rc] = ra
            grps: dict[int, list[int]] = defaultdict(list)
            for idx_t in range(n_t):
                grps[_find(int(ti[idx_t, 0]))].append(idx_t)
            return [np.asarray(v, dtype=np.int64) for v in grps.values()]

        slab_layers_post = _extract_slab_layers_final()
        if slab_layers_post:
            roof_trim_p = _roof_trim_mat(pal["roof"])
            roof_cap_max_y = float(raw_max_y) + 0.60 if (lidar_c6_pts is not None and len(lidar_c6_pts) >= 8) else 1e9
            u_flat_p = np.array([1.0, 0.0, 0.0], dtype=np.float64)
            v_flat_p = np.array([0.0, 0.0, -1.0], dtype=np.float64)
            n_flat_p = np.array([0.0, 1.0, 0.0], dtype=np.float64)
            core_bit_final = next(((1 << z.zone_index) for z in zones if z.zone_kind == ZONE_INTERIOR_CORE), 0)

            def _extrude_watertight_flat_caps_multi(
                geom_xz_in, y_bot_c: float, y_top_c: float
            ) -> list[tuple[Polygon, tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]]]:
                """Extrude watertight flat roof cap prism(s), preserving ALL MultiPolygon sub-wings."""
                thick_c = max(0.08, y_top_c - y_bot_c)
                in_geoms = list(geom_xz_in.geoms) if hasattr(geom_xz_in, "geoms") else [geom_xz_in]
                out_caps: list[tuple[Polygon, tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]]] = []
                for g_raw in in_geoms:
                    if not isinstance(g_raw, Polygon) or g_raw.is_empty or float(g_raw.area) < 0.35:
                        continue
                    built_for_g = False
                    for cand_geom in (
                        g_raw,
                        g_raw.buffer(-0.02, join_style="bevel"),
                        g_raw.simplify(0.08, preserve_topology=True),
                        g_raw.buffer(-0.06, join_style="bevel").buffer(0.03, join_style="bevel"),
                        g_raw.simplify(0.22, preserve_topology=True),
                        g_raw.buffer(-0.08, join_style="bevel"),
                    ):
                        if cand_geom is None or cand_geom.is_empty:
                            continue
                        sub_gs = list(cand_geom.geoms) if hasattr(cand_geom, "geoms") else [cand_geom]
                        sub_parts: list[tuple[Polygon, tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]]] = []
                        all_ok = True
                        for sg in sub_gs:
                            if not isinstance(sg, Polygon) or sg.is_empty or float(sg.area) < 0.35:
                                continue
                            cp_c = _clean_polygon_2d(sg, min_area=0.35)
                            if cp_c is None:
                                continue
                            uv_c = fp_to_uv(cp_c)
                            if uv_c is None or uv_c.is_empty:
                                all_ok = False
                                break
                            parts_c = extrude_2d_poly_prism(
                                np.array([0.0, y_bot_c, 0.0], dtype=np.float64),
                                u_flat_p, v_flat_p, n_flat_p, uv_c,
                                0.0, thick_c,
                                mat_top=pal["roof"], mat_bot=roof_trim_p, mat_side=roof_trim_p,
                                ao_top=240, ao_bot=170, ao_side=200,
                            )
                            if len(parts_c[0]) > 0 and _parts_pass_watertight_grids(parts_c[0]):
                                sub_parts.append((cp_c, parts_c))
                            else:
                                all_ok = False
                                break
                        if all_ok and sub_parts:
                            out_caps.extend(sub_parts)
                            built_for_g = True
                            break
                    if not built_for_g:
                        # Last-resort watertight bounding-rectangle fallback intersected with plinth_fp
                        mrr_c = _clean_polygon_2d(g_raw.convex_hull.intersection(g_raw.buffer(0.05)), min_area=0.35)
                        if mrr_c is not None:
                            uv_m = fp_to_uv(mrr_c)
                            parts_m = extrude_2d_poly_prism(
                                np.array([0.0, y_bot_c, 0.0], dtype=np.float64),
                                u_flat_p, v_flat_p, n_flat_p, uv_m,
                                0.0, thick_c,
                                mat_top=pal["roof"], mat_bot=roof_trim_p, mat_side=roof_trim_p,
                                ao_top=240, ao_bot=170, ao_side=200,
                            )
                            if len(parts_m[0]) > 0 and _parts_pass_watertight_grids(parts_m[0]):
                                out_caps.append((mrr_c, parts_m))
                return out_caps

            def _separate_parts_upward_safe(
                parts_in: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]],
                y_ceiling: float,
            ) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
                if len(parts_in) == 1:
                    return parts_in[0]
                if not parts_in:
                    return _empty_mesh_parts()
                grid_m_s = 0.025
                seen_s: set[tuple[int, int, int]] = set()
                out_l: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = []
                for t_a, m_a, ao_a, uv_a in parts_in:
                    if len(t_a) == 0:
                        continue
                    cur_t = t_a
                    part_max_y = float(t_a[:, :, 1].max())
                    for att in range(32):
                        q_s = np.round(cur_t.reshape(-1, 3) / grid_m_s).astype(np.int64)
                        uq_s = {(int(r[0]), int(r[1]), int(r[2])) for r in q_s}
                        hit_s = any(
                            (qx + dx, qy + dy, qz + dz) in seen_s
                            for qx, qy, qz in uq_s
                            for dx in (-1, 0, 1)
                            for dy in (-1, 0, 1)
                            for dz in (-1, 0, 1)
                        )
                        if not hit_s:
                            seen_s.update(uq_s)
                            break
                        k_s = att + 1
                        if att < 6 and (part_max_y + 0.030 * k_s) <= y_ceiling:
                            nudge_s = np.array([0.0, 0.030 * k_s, 0.0], dtype=np.float64)
                        else:
                            nudge_s = np.array([
                                0.008 * (((k_s * 3) % 5) - 2),
                                0.025 * min(4, k_s),
                                0.008 * (((k_s * 5) % 5) - 2),
                            ], dtype=np.float64)
                        cur_t = t_a + nudge_s[None, None, :]
                    out_l.append((cur_t, m_a, ao_a, uv_a))
                return _concat_parts(out_l)

            # Step A: Anti-Cave-In Floor Invariant (exact per-point local underlying FloorSlab check)
            drop_caved_zidxs: set[int] = set()
            for rz in zones:
                if (
                    rz.zone_kind != ZONE_ROOF_SEGMENT
                    or (rz.flags & (ZONE_FLAG_OVERPASS_DECK | ZONE_FLAG_ELEVATED_SPAN)) != 0
                    or len(rz.render_tris) == 0
                ):
                    continue
                comp_idx_lists = _split_zone_tris_comps(rz.render_tris)
                if not comp_idx_lists:
                    continue
                zone_modified = False
                rebuilt_parts: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]] = []
                for idx_arr in comp_idx_lists:
                    ctris = rz.render_tris[idx_arr]
                    cmats = rz.render_mats[idx_arr]
                    cao = rz.render_ao[idx_arr]
                    cuvs = rz.render_uvs[idx_arr]

                    cr_c = np.cross(ctris[:, 1] - ctris[:, 0], ctris[:, 2] - ctris[:, 0])
                    nl_c = np.linalg.norm(cr_c, axis=1)
                    up_m_c = (nl_c > 1e-6) & (cr_c[:, 1] / np.maximum(1e-9, nl_c) > 0.15)
                    up_t_c = ctris[up_m_c]
                    if len(up_t_c) == 0:
                        rebuilt_parts.append((ctris, cmats, cao, cuvs))
                        continue

                    plunge_m, req_sy_arr, has_slab_under, cent_sy_arr, viol_sidx_arr = _check_upward_tris_cave_in(
                        up_t_c, slab_layers_post, tol_m=0.10, vert_inset_m=0.08,
                    )
                    if not np.any(has_slab_under) and not np.any(plunge_m):
                        rebuilt_parts.append((ctris, cmats, cao, cuvs))
                        continue

                    c_min_y = float(ctris[:, :, 1].min())
                    c_max_y = float(ctris[:, :, 1].max())
                    is_flat_c = (c_max_y - c_min_y) <= 0.35

                    if not np.any(plunge_m):
                        if is_flat_c and np.any(has_slab_under):
                            max_under_sy = float(cent_sy_arr[has_slab_under].max())
                            if c_max_y < max_under_sy + 0.08 and (max_under_sy + 0.14) <= roof_cap_max_y:
                                dy_lift = (max_under_sy + 0.14) - c_max_y
                                ctris = ctris + np.array([0.0, dy_lift, 0.0], dtype=np.float64)[None, None, :]
                                zone_modified = True
                        rebuilt_parts.append((ctris, cmats, cao, cuvs))
                        continue

                    zone_modified = True
                    req_slab_y = float(req_sy_arr[plunge_m].max())
                    up_polys_c = [Polygon(t[:, [0, 2]]) for t in up_t_c]
                    up_polys_c = [p for p in up_polys_c if p.is_valid and p.area > 1e-4]
                    if not up_polys_c:
                        continue
                    comp_poly_xz = unary_union(up_polys_c)

                    # Case 1: Buried lower-wing roof component sitting under a higher FloorSlab
                    if c_max_y <= req_slab_y + 0.18:
                        higher_slabs_c = [sp_p for _szi, sy_v, sp_p in slab_layers_post if sy_v > c_max_y - 0.18]
                        if higher_slabs_c:
                            outside_raw = comp_poly_xz.difference(unary_union(higher_slabs_c).buffer(0.12, join_style="bevel"))
                            if not outside_raw.is_empty and float(outside_raw.area) >= 0.60:
                                oc_floor = c_min_y
                                for _szi2, sy2, sp2 in slab_layers_post:
                                    if outside_raw.intersects(sp2) and float(outside_raw.intersection(sp2).area) > 0.15:
                                        oc_floor = max(oc_floor, sy2 + 0.02)
                                yb_o = max(oc_floor, c_max_y - 0.14)
                                yt_o = min(roof_cap_max_y, max(yb_o + 0.12, c_max_y))
                                if yt_o - yb_o >= 0.08:
                                    for _p_o, m_o in _extrude_watertight_flat_caps_multi(outside_raw, yb_o, yt_o):
                                        rebuilt_parts.append(m_o)
                        continue

                    # Case 2: Sloped roof component above req_slab_y with a plunging corner/tail
                    non_plunge_t = up_t_c[~plunge_m]
                    fit_src = non_plunge_t if len(non_plunge_t) >= 1 else up_t_c
                    v_fit = fit_src.reshape(-1, 3)
                    A_mat = np.column_stack([v_fit[:, 0], v_fit[:, 2], np.ones(len(v_fit), dtype=np.float64)])
                    coef_p, _, _, _ = np.linalg.lstsq(A_mat, v_fit[:, 1], rcond=None)
                    ak_p, bk_p, ck_p = float(coef_p[0]), float(coef_p[1]), float(coef_p[2])
                    pred_y = A_mat @ coef_p
                    rms_p = float(np.sqrt(np.mean((v_fit[:, 1] - pred_y) ** 2))) if len(v_fit) > 0 else 1.0
                    grad_p = math.hypot(ak_p, bk_p)

                    if rms_p <= 0.12 and grad_p > 1e-4:
                        cut_y_p = req_slab_y + 0.18
                        ux_p, uz_p = ak_p / grad_p, bk_p / grad_p
                        vx_p, vz_p = -uz_p, ux_p
                        s_cut = (cut_y_p - ck_p) / grad_p
                        s_hi_p = (c_max_y + 2.0 - ck_p) / grad_p
                        bx0_c, bz0_c, bx1_c, bz1_c = comp_poly_xz.bounds
                        span_c = max(200.0, math.hypot(bx1_c - bx0_c, bz1_c - bz0_c) + 100.0)
                        cx_c, cz_c = 0.5 * (bx0_c + bx1_c), 0.5 * (bz0_c + bz1_c)
                        v_ctr_c = cx_c * vx_p + cz_c * vz_p
                        hp_poly = Polygon([
                            (s_cut * ux_p + (v_ctr_c - span_c) * vx_p, s_cut * uz_p + (v_ctr_c - span_c) * vz_p),
                            (s_hi_p * ux_p + (v_ctr_c - span_c) * vx_p, s_hi_p * uz_p + (v_ctr_c - span_c) * vz_p),
                            (s_hi_p * ux_p + (v_ctr_c + span_c) * vx_p, s_hi_p * uz_p + (v_ctr_c + span_c) * vz_p),
                            (s_cut * ux_p + (v_ctr_c + span_c) * vx_p, s_cut * uz_p + (v_ctr_c + span_c) * vz_p),
                        ])
                        # Clip ONLY the violating slab region below cut_y_p; preserve valid lower slopes over lower slabs
                        viol_sidxs = sorted({int(v) for v in viol_sidx_arr[plunge_m] if v >= 0})
                        viol_u = unary_union([slab_layers_post[si][2] for si in viol_sidxs]) if viol_sidxs else Polygon()
                        clipped_up = comp_poly_xz.intersection(hp_poly)
                        if not viol_u.is_empty:
                            out_viol = comp_poly_xz.difference(viol_u.buffer(0.06, join_style="bevel"))
                            if not out_viol.is_empty and float(out_viol.area) >= 0.80:
                                clipped_up = unary_union([clipped_up, out_viol])
                        higher_for_c2 = [sp_p for _szi, sy_v, sp_p in slab_layers_post if sy_v > cut_y_p + 0.10]
                        if higher_for_c2:
                            clipped_up = clipped_up.difference(unary_union(higher_for_c2).buffer(0.12, join_style="bevel"))
                        cu_geoms = list(clipped_up.geoms) if hasattr(clipped_up, "geoms") else [clipped_up]
                        n_vec_p = np.array([-ak_p, 1.0, -bk_p], dtype=np.float64)
                        u_p, v_p, n_p = _make_plane_basis(n_vec_p)
                        orig_p = np.array([cx_c, ak_p * cx_c + bk_p * cz_c + ck_p, cz_c], dtype=np.float64)
                        for cug in cu_geoms:
                            if not isinstance(cug, Polygon):
                                continue
                            cuc = _clean_polygon_2d(cug, min_area=0.80)
                            if cuc is None:
                                continue
                            ext_cu = np.asarray(cuc.exterior.coords, dtype=np.float64)
                            ys_cu = ak_p * ext_cu[:, 0] + bk_p * ext_cu[:, 1] + ck_p
                            if float(ys_cu.max()) > roof_cap_max_y:
                                continue
                            # Determine local floor slab under this surviving piece
                            loc_min_sy = -1e9
                            for _szi_l, sy_l, sp_l in slab_layers_post:
                                if cuc.intersects(sp_l) and float(cuc.intersection(sp_l).area) > 0.25:
                                    loc_min_sy = max(loc_min_sy, sy_l)
                                    break
                            base_y_cu = max(loc_min_sy, c_min_y) if loc_min_sy > -1e8 else req_slab_y
                            rel_cu = np.column_stack([ext_cu[:, 0] - orig_p[0], ys_cu - orig_p[1], ext_cu[:, 1] - orig_p[2]])
                            uv_cu = _clean_polygon_2d(Polygon([(float(r @ u_p), float(r @ v_p)) for r in rel_cu]), min_area=0.40)
                            if uv_cu is None:
                                continue
                            if float(ys_cu.min()) - 0.12 > base_y_cu + 0.30:
                                sp_cu = _extrude_roof_to_flat_base_prism(
                                    orig_p, u_p, v_p, n_p, uv_cu, base_y_cu + 0.02,
                                    mat_top=pal["roof"], mat_bot=roof_trim_p, mat_gable=pal["wall"], mat_eave=roof_trim_p,
                                )
                            else:
                                sp_cu = extrude_2d_poly_prism(
                                    orig_p, u_p, v_p, n_p, uv_cu,
                                    -0.12, 0.0,
                                    mat_top=pal["roof"], mat_bot=roof_trim_p, mat_side=roof_trim_p,
                                    ao_top=245, ao_bot=165, ao_side=200,
                                )
                            if len(sp_cu[0]) > 0 and _parts_pass_watertight_grids(sp_cu[0]):
                                # Re-verify rebuilt piece has zero per-point cave-ins
                                cr_chk = np.cross(sp_cu[0][:, 1] - sp_cu[0][:, 0], sp_cu[0][:, 2] - sp_cu[0][:, 0])
                                nl_chk = np.linalg.norm(cr_chk, axis=1)
                                up_chk = sp_cu[0][(nl_chk > 1e-6) & (cr_chk[:, 1] / np.maximum(1e-9, nl_chk) > 0.15)]
                                pm_chk, _, _, _, _ = _check_upward_tris_cave_in(up_chk, slab_layers_post, tol_m=0.10, vert_inset_m=0.08)
                                if not np.any(pm_chk):
                                    rebuilt_parts.append(sp_cu)

                if zone_modified:
                    if not rebuilt_parts:
                        drop_caved_zidxs.add(rz.zone_index)
                    else:
                        comb_rz = _separate_parts_upward_safe(rebuilt_parts, roof_cap_max_y)
                        rz.render_tris, rz.render_mats, rz.render_ao, rz.render_uvs = comb_rz
                        rz.col_tris = comb_rz[0]
                        rz.col_mats = comb_rz[1]
                        pts_rz = comb_rz[0].reshape(-1, 3)
                        rz.bounds_min = pts_rz.min(axis=0)
                        rz.bounds_max = pts_rz.max(axis=0)
                        l2_si = zone_lod2_idx.get(rz.zone_index)
                        if l2_si is not None:
                            lod2_solids[l2_si] = (comb_rz[0], pal["roof"])

            if drop_caved_zidxs:
                _prune_zones_by_index(drop_caved_zidxs)

            # Re-prune any roof component orphaned by Step A anti-cave-in clipping BEFORE Step B closure
            # so Step B immediately caps any newly exposed FloorSlab with 100%-seated geometry.
            def _prune_floating_roof_comps_final() -> bool:
                nr_g = [
                    (
                        z.col_tris if len(z.col_tris) > 0 else z.render_tris,
                        z.bounds_min,
                        z.bounds_max,
                    )
                    for z in zones
                    if z.zone_kind in (ZONE_PLINTH, ZONE_WALL_BAY, ZONE_FLOOR_SLAB, ZONE_INTERIOR_CORE)
                    and (len(z.col_tris) > 0 or len(z.render_tris) > 0)
                ]
                rz_t = [
                    (z.zone_index, z.render_tris)
                    for z in zones
                    if z.zone_kind == ZONE_ROOF_SEGMENT
                    and (z.flags & (ZONE_FLAG_OVERPASS_DECK | ZONE_FLAG_ELEVATED_SPAN)) == 0
                    and len(z.render_tris) > 0
                ]
                if not nr_g or not rz_t:
                    return False
                bad_fc = _find_unsupported_roof_comp_tri_groups(
                    nr_g, rz_t, y_tol=0.60, xz_pad=0.55, flat_y_tol=0.35,
                )
                if not bad_fc:
                    return False
                bad_by_z: dict[int, list[np.ndarray]] = defaultdict(list)
                for bz_i, b_idxs in bad_fc:
                    bad_by_z[bz_i].append(b_idxs)
                drop_z: set[int] = set()
                for bz_i, arrs in bad_by_z.items():
                    rz_b = zones[bz_i]
                    keep_m = np.ones(len(rz_b.render_tris), dtype=bool)
                    for a in arrs:
                        keep_m[a] = False
                    if not np.any(keep_m):
                        drop_z.add(bz_i)
                        continue
                    rz_b.render_tris = rz_b.render_tris[keep_m]
                    rz_b.render_mats = rz_b.render_mats[keep_m]
                    rz_b.render_ao = rz_b.render_ao[keep_m]
                    rz_b.render_uvs = rz_b.render_uvs[keep_m]
                    rz_b.col_tris = rz_b.render_tris
                    rz_b.col_mats = rz_b.render_mats
                    pts_p = rz_b.render_tris.reshape(-1, 3)
                    rz_b.bounds_min = pts_p.min(axis=0)
                    rz_b.bounds_max = pts_p.max(axis=0)
                    l2_si = zone_lod2_idx.get(bz_i)
                    if l2_si is not None:
                        lod2_solids[l2_si] = (rz_b.render_tris, pal["roof"])
                if drop_z:
                    _prune_zones_by_index(drop_z)
                return True

            _prune_floating_roof_comps_final()

            # Refresh FloorSlabs & core_bit after any compaction
            slab_layers_post = _extract_slab_layers_final()
            core_bit_final = next(((1 << z.zone_index) for z in zones if z.zone_kind == ZONE_INTERIOR_CORE), 0)

            # Step B: Whole-City Stepback-Enclosure & Exposed FloorSlab Roof-Closure Pass
            # (up to 2 passes if any cap edge needed pruning)
            for _closure_pass in range(2):
                surv_roof_up_polys: list[tuple[float, float, Polygon | MultiPolygon]] = []
                for rz in zones:
                    if (
                        rz.zone_kind != ZONE_ROOF_SEGMENT
                        or (rz.flags & (ZONE_FLAG_OVERPASS_DECK | ZONE_FLAG_ELEVATED_SPAN)) != 0
                        or len(rz.render_tris) == 0
                    ):
                        continue
                    rt_p = rz.render_tris
                    cr_r = np.cross(rt_p[:, 1] - rt_p[:, 0], rt_p[:, 2] - rt_p[:, 0])
                    nl_r = np.linalg.norm(cr_r, axis=1)
                    up_r = rt_p[(nl_r > 1e-6) & (cr_r[:, 1] / np.maximum(1e-9, nl_r) > 0.15)]
                    if len(up_r) > 0:
                        rp_l = [Polygon(t[:, [0, 2]]) for t in up_r]
                        rp_l = [p for p in rp_l if p.is_valid and p.area > 1e-4]
                        if rp_l:
                            surv_roof_up_polys.append((float(up_r[:, :, 1].min()), float(up_r[:, :, 1].max()), unary_union(rp_l)))

                plinth_cap_clip = _clean_polygon_2d(plinth_fp.buffer(-0.02, join_style="bevel"), min_area=0.5) or plinth_fp
                new_cap_parts_by_sup: list[tuple[int, list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]]]] = []

                # Step B.1: Never leave any surviving 5b-iii stepback wall enclosure topless!
                if stepback_enclosure_layers:
                    for sb_fp_e, _sb_y0_e, sb_top_e, sb_wids_e in stepback_enclosure_layers:
                        alive_wids = [wi for wi in sb_wids_e if wi < len(zones) and zones[wi].zone_kind == ZONE_WALL_BAY]
                        if len(alive_wids) < 3:
                            continue
                        cur_sb_top = max(float(zones[wi].bounds_max[1]) for wi in alive_wids)
                        if cur_sb_top + 0.14 > roof_cap_max_y:
                            continue
                        hi_r_polys = [rp for _rmin, rmax, rp in surv_roof_up_polys if rmax >= cur_sb_top - 0.55]
                        hi_cov_u = unary_union(hi_r_polys).buffer(0.12, join_style="bevel") if hi_r_polys else Polygon()
                        uncov_sb = sb_fp_e if hi_cov_u.is_empty else sb_fp_e.difference(hi_cov_u)
                        if not uncov_sb.is_empty and float(uncov_sb.area) >= 1.5:
                            sb_cap_geom = sb_fp_e.buffer(0.18, join_style="bevel").intersection(plinth_cap_clip)
                            if sb_cap_geom.is_empty:
                                sb_cap_geom = sb_fp_e
                            sb_caps = _extrude_watertight_flat_caps_multi(sb_cap_geom, cur_sb_top - 0.02, cur_sb_top + 0.14)
                            if not sb_caps:
                                sb_caps = _extrude_watertight_flat_caps_multi(sb_fp_e, cur_sb_top - 0.02, cur_sb_top + 0.14)
                            if sb_caps:
                                sb_sup_mask = 0
                                for wi in alive_wids:
                                    sb_sup_mask |= (1 << wi)
                                for p_b, _m in sb_caps:
                                    surv_roof_up_polys.append((cur_sb_top - 0.02, cur_sb_top + 0.14, p_b))
                                new_cap_parts_by_sup.append((sb_sup_mask | core_bit_final, [m for _p, m in sb_caps]))

                # Precompute upward wall-top triangles for walled-terrace height seating (e.g. bid=1915)
                wb_top_records: list[tuple[int, float, np.ndarray, np.ndarray]] = []
                for wz in zones:
                    if wz.zone_kind != ZONE_WALL_BAY or (wz.flags & (ZONE_FLAG_OVERPASS_DECK | ZONE_FLAG_ELEVATED_SPAN)) != 0:
                        continue
                    wt_src = wz.col_tris if len(wz.col_tris) > 0 else wz.render_tris
                    if len(wt_src) == 0:
                        continue
                    wcr = np.cross(wt_src[:, 1] - wt_src[:, 0], wt_src[:, 2] - wt_src[:, 0])
                    wnl = np.linalg.norm(wcr, axis=1)
                    wup = wt_src[(wnl > 1e-6) & (wcr[:, 1] / np.maximum(1e-9, wnl) > 0.70)]
                    if len(wup) > 0:
                        wb_top_records.append((
                            wz.zone_index,
                            float(wt_src[:, :, 1].min()),
                            wup.mean(axis=1),
                            wup[:, :, 1].max(axis=1),
                        ))

                higher_slabs_u = Polygon()
                higher_slabs_list: list[tuple[float, Polygon | MultiPolygon]] = []
                cheek_wall_additions: list[tuple[int, tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]]] = []

                for s_zi, s_top_y, s_poly in slab_layers_post:
                    exposed_s = s_poly if higher_slabs_u.is_empty else s_poly.difference(higher_slabs_u.buffer(0.06, join_style="bevel"))
                    if not exposed_s.is_empty and float(exposed_s.area) >= 1.2:
                        valid_r_polys = [rp for _rmin, rmax, rp in surv_roof_up_polys if rmax >= s_top_y - 0.30]
                        roof_cov_u = unary_union(valid_r_polys).buffer(0.06, join_style="bevel") if valid_r_polys else Polygon()
                        uncov_s = exposed_s if roof_cov_u.is_empty else exposed_s.difference(roof_cov_u)
                        if not uncov_s.is_empty and float(uncov_s.area) >= 1.2:
                            ug_list = [g for g in (uncov_s.geoms if hasattr(uncov_s, "geoms") else [uncov_s]) if isinstance(g, Polygon) and float(g.area) >= 0.40]
                            for ug in ug_list:
                                # Check if this uncovered terrace/wing is bounded by surviving WALL_BAYs rising
                                # cleanly above s_top_y (e.g. bid=1915's 43.78m terrace walls above 41.93m slab).
                                cap_y_bot = s_top_y + 0.02
                                cap_y_top = cap_y_bot + 0.14
                                extra_sup_mask = 0
                                if _closure_pass == 0 and wb_top_records and float(ug.area) >= 1.5:
                                    ug_ring = ug.buffer(0.55, join_style="bevel")
                                    if not higher_slabs_u.is_empty:
                                        ug_ring = ug_ring.difference(higher_slabs_u.buffer(0.05, join_style="bevel"))
                                    cand_wy: list[float] = []
                                    cand_wids: set[int] = set()
                                    if not ug_ring.is_empty:
                                        for w_zi, w_ymin, w_cents, w_ytops in wb_top_records:
                                            if w_ymin > s_top_y + 0.35:
                                                continue
                                            m_h = (w_ytops > s_top_y + 0.45) & (w_ytops <= min(roof_cap_max_y - 0.14, s_top_y + 3.40))
                                            if not np.any(m_h):
                                                continue
                                            wc_h = w_cents[m_h]
                                            wy_h = w_ytops[m_h]
                                            hit_w = shapely.contains_xy(ug_ring, wc_h[:, 0], wc_h[:, 2])
                                            if np.any(hit_w):
                                                cand_wy.extend(wy_h[hit_w].tolist())
                                                cand_wids.add(w_zi)
                                    if cand_wy:
                                        w_top_med = float(np.median(cand_wy))
                                        # Confirm against LiDAR if present so we seat at the real terrace eave height
                                        lidar_ok = True
                                        if lidar_c6_pts is not None and len(lidar_c6_pts) >= 8:
                                            m_lu = shapely.contains_xy(ug, lidar_c6_pts[:, 0], lidar_c6_pts[:, 2])
                                            if int(np.count_nonzero(m_lu)) >= 6:
                                                ly_u = lidar_c6_pts[m_lu, 1]
                                                if w_top_med > float(np.percentile(ly_u, 85)) + 0.55 or w_top_med < float(np.percentile(ly_u, 20)) - 1.25:
                                                    lidar_ok = False
                                        if lidar_ok and (w_top_med + 0.14) <= roof_cap_max_y:
                                            cap_y_bot = w_top_med - 0.02
                                            cap_y_top = w_top_med + 0.14
                                            for wi in cand_wids:
                                                extra_sup_mask |= (1 << wi)

                                if cap_y_top > roof_cap_max_y:
                                    cap_y_top = max(s_top_y + 0.08, roof_cap_max_y)
                                    cap_y_bot = min(cap_y_bot, cap_y_top - 0.08)
                                    cap_y_bot = max(cap_y_bot, s_top_y - 0.04)

                                if _closure_pass == 0:
                                    buf_m = 0.24 if extra_sup_mask != 0 else 0.18
                                    cap_raw = ug.buffer(buf_m, join_style="bevel").intersection(plinth_cap_clip)
                                    if not higher_slabs_u.is_empty:
                                        cap_raw = cap_raw.difference(higher_slabs_u.buffer(0.08 if extra_sup_mask != 0 else 0.12, join_style="bevel"))
                                    if cap_raw.is_empty or float(cap_raw.intersection(ug).area) < 0.85 * float(ug.area):
                                        cap_raw = ug if higher_slabs_u.is_empty else ug.difference(higher_slabs_u.buffer(0.06, join_style="bevel"))
                                else:
                                    cap_raw = ug if higher_slabs_u.is_empty else ug.difference(higher_slabs_u.buffer(0.08, join_style="bevel"))

                                built_caps = _extrude_watertight_flat_caps_multi(cap_raw, cap_y_bot, cap_y_top)
                                if not built_caps:
                                    built_caps = _extrude_watertight_flat_caps_multi(ug, cap_y_bot, cap_y_top)
                                if built_caps:
                                    slab_cap_meshes = [m for _p, m in built_caps]
                                    for p_built, _m in built_caps:
                                        surv_roof_up_polys.append((cap_y_bot, cap_y_top, p_built))
                                    new_cap_parts_by_sup.append(((1 << s_zi) | core_bit_final | extra_sup_mask, slab_cap_meshes))
                                    # Close open vertical riser slot between a seated walled terrace cap and
                                    # an immediately adjacent recessed higher FloorSlab (e.g. bid=1915 43.92->44.79)
                                    if _closure_pass == 0 and extra_sup_mask != 0 and higher_slabs_list:
                                        for hi_sy, hi_sp in higher_slabs_list:
                                            step_h = (hi_sy - 0.24) - (cap_y_top - 0.06)
                                            if 0.35 <= step_h <= 3.60:
                                                ribbon = hi_sp.intersection(ug.buffer(0.32, join_style="bevel"))
                                                if not ribbon.is_empty and float(ribbon.area) >= 0.40:
                                                    r_geoms = [g for g in (ribbon.geoms if hasattr(ribbon, "geoms") else [ribbon]) if isinstance(g, Polygon)]
                                                    for rg in r_geoms:
                                                        rc = _clean_polygon_2d(rg, min_area=0.35)
                                                        if rc is None:
                                                            continue
                                                        uv_r = fp_to_uv(rc)
                                                        if uv_r is None or uv_r.is_empty:
                                                            continue
                                                        cw_p = extrude_2d_poly_prism(
                                                            np.array([0.0, cap_y_top - 0.06, 0.0], dtype=np.float64),
                                                            u_flat_p, v_flat_p, n_flat_p, uv_r,
                                                            0.0, step_h,
                                                            mat_top=pal["wall"], mat_bot=pal["wall"], mat_side=pal["wall"],
                                                            ao_top=210, ao_bot=185, ao_side=215,
                                                        )
                                                        if len(cw_p[0]) > 0 and _parts_pass_watertight_grids(cw_p[0]):
                                                            cheek_wall_additions.append((s_zi, cw_p))
                    higher_slabs_u = s_poly if higher_slabs_u.is_empty else unary_union([higher_slabs_u, s_poly])
                    higher_slabs_list.append((s_top_y, s_poly))

                if cheek_wall_additions and len(zones) < MAX_ZONES_PER_BUILDING:
                    cw_sup_all = core_bit_final
                    for cw_szi, _ in cheek_wall_additions:
                        cw_sup_all |= (1 << cw_szi)
                    cw_comb = _separate_parts_upward_safe([m for _, m in cheek_wall_additions], roof_cap_max_y)
                    if len(cw_comb[0]) > 0 and _parts_pass_watertight_grids(cw_comb[0]):
                        add_zone(ZONE_WALL_BAY, pal["wall_class"], 0, cw_sup_all, cw_comb, cw_comb)

                if new_cap_parts_by_sup:
                    exist_r = [
                        z for z in zones
                        if z.zone_kind == ZONE_ROOF_SEGMENT
                        and (z.flags & (ZONE_FLAG_OVERPASS_DECK | ZONE_FLAG_ELEVATED_SPAN)) == 0
                        and len(z.render_tris) > 0
                    ]
                    has_narrow_tall_roof = any(
                        float(z.bounds_max[1] - z.bounds_min[1]) > 2.5
                        for z in exist_r
                    )
                    for cap_sup, slab_caps in new_cap_parts_by_sup:
                        cap_comb = _separate_parts_upward_safe(slab_caps, roof_cap_max_y)
                        if len(cap_comb[0]) == 0:
                            continue
                        if exist_r and (has_narrow_tall_roof or len(zones) >= MAX_ZONES_PER_BUILDING):
                            tgt_rz = exist_r[-1]
                            merged_c = _separate_parts_upward_safe([
                                (tgt_rz.render_tris, tgt_rz.render_mats, tgt_rz.render_ao, tgt_rz.render_uvs),
                                cap_comb,
                            ], roof_cap_max_y)
                            tgt_rz.render_tris, tgt_rz.render_mats, tgt_rz.render_ao, tgt_rz.render_uvs = merged_c
                            tgt_rz.col_tris = merged_c[0]
                            tgt_rz.col_mats = merged_c[1]
                            pts_m = merged_c[0].reshape(-1, 3)
                            tgt_rz.bounds_min = pts_m.min(axis=0)
                            tgt_rz.bounds_max = pts_m.max(axis=0)
                            tgt_rz.support_mask |= (cap_sup & ~(1 << tgt_rz.zone_index))
                            l2_m = zone_lod2_idx.get(tgt_rz.zone_index)
                            if l2_m is not None:
                                lod2_solids[l2_m] = (merged_c[0], pal["roof"])
                        elif len(zones) < MAX_ZONES_PER_BUILDING:
                            r_idx_c = add_zone(ZONE_ROOF_SEGMENT, pal["roof_class"], ZONE_FLAG_EXTERIOR, cap_sup, cap_comb, cap_comb)
                            lod2_solids.append((cap_comb[0], pal["roof"]))
                            zone_lod2_idx[r_idx_c] = len(lod2_solids) - 1
                            exist_r.append(zones[r_idx_c])

                if not _prune_floating_roof_comps_final():
                    break
                slab_layers_post = _extract_slab_layers_final()
                core_bit_final = next(((1 << z.zone_index) for z in zones if z.zone_kind == ZONE_INTERIOR_CORE), 0)

    _clamp_interior_cores()
    _rewire_upper_wall_support_masks()

    all_pts_bounds = np.vstack([z.render_tris.reshape(-1, 3) for z in zones] + [z.col_tris.reshape(-1, 3) for z in zones])
    bmin = all_pts_bounds.min(axis=0)
    bmax = all_pts_bounds.max(axis=0)
    g_mask = 0
    for z in zones:
        if z.flags & ZONE_FLAG_GROUND_ANCHORED:
            g_mask |= (1 << z.zone_index)

    lod2_tris_cat = np.concatenate([s[0] for s in lod2_solids], axis=0)
    lod2_mats_cat = np.concatenate([np.full(len(s[0]), s[1], dtype=np.uint8) for s in lod2_solids], axis=0)

    _assign_building_corner_vertex_ids(constructive_segments)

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
        constructive_segments=constructive_segments,
        constructive_slabs=constructive_slabs,
        packed_roof_rgb555=packed_roof_rgb555,
        roof_pal=int(pal["roof"]),
        wall_pal=int(pal["wall"]),
        roof_rgb_srgb=roof_rgb_srgb,
    )


# ---------------------------------------------------------------------------
# Cut 13e-1 Procedural Landmarks: Pont de Chandoline, Stade Extras, Perrons/Catenary, Clavau Walls
# ---------------------------------------------------------------------------
def _make_procedural_result(
    building_id: int,
    uuid: str,
    name: str,
    objektart: str,
    micro_zone: int,
    arch_style: int,
    tx: int,
    tz: int,
    local_slot: int,
    zones: list[CgaZoneMesh],
    lod2_solids: list[tuple[np.ndarray, int]],
) -> CgaBuildingResult:
    all_pts = np.vstack([z.render_tris.reshape(-1, 3) for z in zones] + [z.col_tris.reshape(-1, 3) for z in zones])
    bmin = all_pts.min(axis=0)
    bmax = all_pts.max(axis=0)
    g_mask = 0
    for z in zones:
        if z.flags & ZONE_FLAG_GROUND_ANCHORED:
            g_mask |= (1 << z.zone_index)
    lod2_tris_cat = np.concatenate([s[0] for s in lod2_solids], axis=0)
    lod2_mats_cat = np.concatenate([np.full(len(s[0]), s[1], dtype=np.uint8) for s in lod2_solids], axis=0)
    return CgaBuildingResult(
        building_id=building_id,
        egid=0,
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


def _add_zone_helper(
    zones: list[CgaZoneMesh],
    uuid: str,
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


def _make_hex_tube(
    p0: np.ndarray,
    p1: np.ndarray,
    radius: float,
    mat_id: int,
) -> tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Closed 2-manifold hexagonal tube from p0 to p1."""
    vec = p1 - p0
    length = float(np.linalg.norm(vec))
    assert length > 1e-3
    n_ax = vec / length
    ref = np.array([0.0, 1.0, 0.0], dtype=np.float64) if abs(n_ax[1]) < 0.9 else np.array([1.0, 0.0, 0.0], dtype=np.float64)
    u_ax = np.cross(ref, n_ax)
    u_ax /= np.linalg.norm(u_ax)
    v_ax = np.cross(n_ax, u_ax)
    ang = np.linspace(0.0, 2.0 * math.pi, 7)[:-1]
    hex_poly = Polygon([(radius * math.cos(a), radius * math.sin(a)) for a in ang])
    return extrude_2d_poly_prism(p0, u_ax, v_ax, n_ax, hex_poly, 0.0, length, mat_id, mat_id, mat_id, ao_top=225, ao_bot=200, ao_side=215)


def build_pont_de_chandoline(
    lanes_xyz: list[np.ndarray],
    sample_terrain_fn,
    start_bid: int,
    tile_slot_counter: Counter[tuple[int, int]],
) -> list[CgaBuildingResult]:
    """
    Synthesize walkable A9 cable-stayed Pont de Chandoline across Le Rhone,
    split cleanly at 192m tile boundaries (9,11), (9,12), (8,12).
    """
    if len(lanes_xyz) < 2:
        return []

    # Sort both lanes east-to-west (descending X)
    l0 = lanes_xyz[0] if lanes_xyz[0][0, 0] > lanes_xyz[0][-1, 0] else lanes_xyz[0][::-1]
    l1 = lanes_xyz[1] if lanes_xyz[1][0, 0] > lanes_xyz[1][-1, 0] else lanes_xyz[1][::-1]

    def resample_line(pts: np.ndarray, n_samples: int) -> np.ndarray:
        diffs = np.diff(pts[:, [0, 2]], axis=0)
        seglens = np.hypot(diffs[:, 0], diffs[:, 1])
        s = np.concatenate([[0.0], np.cumsum(seglens)])
        s_grid = np.linspace(0.0, s[-1], n_samples)
        return np.column_stack([
            np.interp(s_grid, s, pts[:, 0]),
            np.interp(s_grid, s, pts[:, 1]),
            np.interp(s_grid, s, pts[:, 2]),
        ])

    r0 = resample_line(l0, 65)
    r1 = resample_line(l1, 65)
    center = 0.5 * (r0 + r1)
    # Smooth Y slightly between abutments for seamless deck profile
    y_east = float(center[0, 1])
    y_west = float(center[-1, 1])
    s_norm = np.linspace(0.0, 1.0, len(center))
    center[:, 1] = (1.0 - s_norm) * max(10.05, y_east) + s_norm * max(12.00, y_west)

    # Split centerline into contiguous tile pieces along (9,11), (9,12), (8,12)
    def pt_tile(x: float, z: float) -> tuple[int, int]:
        tx = max(0, min(TILE_GRID - 1, int(math.floor((x + HALF_EXTENT_M) / TILE_SIZE_M))))
        tz = max(0, min(TILE_GRID - 1, int(math.floor((z + HALF_EXTENT_M) / TILE_SIZE_M))))
        return tx, tz

    def clip_boundary(pa: np.ndarray, pb: np.ndarray) -> tuple[float, tuple[int, int]] | None:
        # Check crossing z = 768.0 or x = 192.0
        ts = []
        if (pa[2] - 768.0) * (pb[2] - 768.0) < 0.0:
            t = (768.0 - pa[2]) / (pb[2] - pa[2])
            if 1e-4 < t < 1.0 - 1e-4:
                ts.append(t)
        if (pa[0] - 192.0) * (pb[0] - 192.0) < 0.0:
            t = (192.0 - pa[0]) / (pb[0] - pa[0])
            if 1e-4 < t < 1.0 - 1e-4:
                ts.append(t)
        return min(ts) if ts else None

    tile_pts: dict[tuple[int, int], list[np.ndarray]] = defaultdict(list)
    cur_pt = center[0]
    cur_t = pt_tile(float(cur_pt[0]), float(cur_pt[2]))
    tile_pts[cur_t].append(cur_pt)
    for idx in range(1, len(center)):
        nxt = center[idx]
        nxt_t = pt_tile(float(nxt[0]), float(nxt[2]))
        if nxt_t != cur_t:
            t_cross = clip_boundary(cur_pt, nxt)
            if t_cross is not None:
                mid = cur_pt + t_cross * (nxt - cur_pt)
                tile_pts[cur_t].append(mid)
                tile_pts[nxt_t].append(mid)
            else:
                tile_pts[nxt_t].append(cur_pt)
            cur_t = nxt_t
        tile_pts[cur_t].append(nxt)
        cur_pt = nxt

    u_xz = np.array([1.0, 0.0, 0.0], dtype=np.float64)
    v_xz = np.array([0.0, 0.0, -1.0], dtype=np.float64)
    n_up = np.array([0.0, 1.0, 0.0], dtype=np.float64)

    def fp_to_uv(fp_poly: Polygon) -> Polygon:
        return Polygon([(x, -z) for x, z in fp_poly.exterior.coords])

    def build_sloped_deck_span(
        pa: np.ndarray,
        pb: np.ndarray,
        na_perp: np.ndarray,
        nb_perp: np.ndarray,
        half_w: float,
        depth: float,
    ) -> tuple[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray], tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]]:
        # Build mitered quadrilateral prism at median Y, then shear Y linearly along span
        p00 = pa[:3]  # (x, y, z)
        p11 = pb[:3]
        quad_xz = [
            (pa[0] - na_perp[0] * half_w, pa[2] - na_perp[1] * half_w),
            (pb[0] - nb_perp[0] * half_w, pb[2] - nb_perp[1] * half_w),
            (pb[0] + nb_perp[0] * half_w, pb[2] + nb_perp[1] * half_w),
            (pa[0] + na_perp[0] * half_w, pa[2] + na_perp[1] * half_w),
        ]
        poly = _clean_polygon_2d(Polygon(quad_xz), min_area=0.5)
        assert poly is not None
        y_mid = 0.5 * (float(pa[1]) + float(pb[1]))
        c_parts = extrude_2d_poly_prism(
            np.array([0.0, y_mid - depth, 0.0]), u_xz, v_xz, n_up, fp_to_uv(poly),
            0.0, depth,
            mat_top=PAL_BRIDGE_ASPHALT, mat_bot=PAL_CONCRETE_AGGREGATE, mat_side=PAL_CONCRETE_AGGREGATE,
            ao_top=235, ao_bot=160, ao_side=205,
        )
        # Shear Y continuously along span axis so ends match pa[1] and pb[1]
        dx_s = float(pb[0] - pa[0])
        dz_s = float(pb[2] - pa[2])
        len2 = max(1e-6, dx_s * dx_s + dz_s * dz_s)
        len_s = math.sqrt(len2)
        t_unit = np.array([dx_s / len_s, dz_s / len_s], dtype=np.float64)
        n_mid = 0.5 * (na_perp + nb_perp)
        n_mid /= max(1e-6, float(np.linalg.norm(n_mid)))

        def shear_tris_and_uv(parts):
            tris, mats, ao, uvs = parts
            tris_out = tris.copy()
            uvs_out = uvs.copy()
            pts_flat = tris_out.reshape(-1, 3)
            rel_xz = pts_flat[:, [0, 2]] - np.array([[pa[0], pa[2]]])
            frac = np.clip((rel_xz @ t_unit) / len_s, 0.0, 1.0)
            dy = (1.0 - frac) * float(pa[1]) + frac * float(pb[1]) - y_mid
            pts_flat[:, 1] += dy
            tris_out = pts_flat.reshape(-1, 3, 3)
            # Assign roadway UVs on top asphalt triangles: u=along_m [0..25], v=across_m [0..21]
            top_mask = (mats == PAL_BRIDGE_ASPHALT)
            if np.any(top_mask):
                t_pts = tris_out[top_mask].reshape(-1, 3)
                r_xz = t_pts[:, [0, 2]] - np.array([[pa[0], pa[2]]])
                u_along = np.clip(r_xz @ t_unit, 0.0, 62.0)
                v_across = np.clip((r_xz @ n_mid) + half_w, 0.0, 62.0)
                uvs_out[top_mask] = np.column_stack([u_along, v_across]).astype(np.float32).reshape(-1, 3, 2)
            return tris_out, mats, ao, uvs_out

        c_sheared = shear_tris_and_uv(c_parts)

        # Render parts: sheared deck + outer 1.2m Jersey parapets + 0.6m median barrier
        span_len = math.hypot(dx_s, dz_s)
        u_sp = np.array([dx_s / span_len, 0.0, dz_s / span_len], dtype=np.float64)
        v_sp = np.array([0.0, 1.0, 0.0], dtype=np.float64)
        n_sp = np.cross(u_sp, v_sp)  # right-handed across vector
        orig_sp = np.array([pa[0], y_mid, pa[2]], dtype=np.float64)
        r_list = [c_sheared]
        for off_n0, off_n1, ph in ((-half_w + 0.06, -half_w + 1.15, 0.85), (half_w - 1.15, half_w - 0.06, 0.85), (-0.30, 0.30, 0.65)):
            pb_parts = make_box_prism(
                orig_sp, u_sp, v_sp, n_sp,
                0.04, max(0.2, span_len - 0.04), -0.08, ph, off_n0, off_n1,
                PAL_CONCRETE_SLAB, PAL_CONCRETE_SLAB, PAL_CONCRETE_SLAB,
            )
            pb_t = pb_parts[0].copy().reshape(-1, 3)
            rel_b = pb_t[:, [0, 2]] - np.array([[pa[0], pa[2]]])
            frac_b = np.clip((rel_b @ t_unit) / len_s, 0.0, 1.0)
            pb_t[:, 1] += (1.0 - frac_b) * float(pa[1]) + frac_b * float(pb[1]) - y_mid
            r_list.append((pb_t.reshape(-1, 3, 3), pb_parts[1], pb_parts[2], pb_parts[3]))
        return _concat_parts(r_list), c_sheared

    # Compute smooth per-vertex perpendicular normal across full centerline
    full_perps = []
    for i in range(len(center)):
        p_prev = center[max(0, i - 1)]
        p_next = center[min(len(center) - 1, i + 1)]
        dx = float(p_next[0] - p_prev[0])
        dz = float(p_next[2] - p_prev[2])
        ln = max(1e-6, math.hypot(dx, dz))
        full_perps.append(np.array([-dz / ln, dx / ln], dtype=np.float64))

    def interp_perp(pt: np.ndarray) -> np.ndarray:
        dists = np.hypot(center[:, 0] - pt[0], center[:, 2] - pt[2])
        i0 = int(np.argmin(dists))
        return full_perps[i0]

    # Bank pier anchors along full bridge
    east_pier_pt = center[int(round(0.30 * (len(center) - 1)))]
    west_pier_pt = center[int(round(0.72 * (len(center) - 1)))]

    results: list[CgaBuildingResult] = []
    cur_bid = start_bid
    deck_half_w = 10.5
    deck_depth = 1.6

    for (tx, tz) in [(9, 11), (9, 12), (8, 12)]:
        pts = tile_pts.get((tx, tz), [])
        if len(pts) < 2:
            continue
        pts_arr = np.asarray(pts, dtype=np.float64)
        # Subsample into ~18-24m deck spans while keeping exact endpoints
        n_spans = max(2, min(6, int(math.ceil(len(pts_arr) / 5.0))))
        pick_idx = np.unique(np.round(np.linspace(0, len(pts_arr) - 1, n_spans + 1)).astype(int))
        span_pts = pts_arr[pick_idx]
        span_perps = [interp_perp(p) for p in span_pts]

        zones: list[CgaZoneMesh] = []
        lod2_solids: list[tuple[np.ndarray, int]] = []
        uuid_m = f"{{CHANDOLINE-{tx}-{tz}}}"

        # Build Zone 0..K Plinths: separate tight plinth zone per abutment / pier footing (never span open air!)
        pier_anchors: list[tuple[np.ndarray, np.ndarray, float, int]] = []

        def add_pier_footing(pt: np.ndarray, perp: np.ndarray, is_abutment: bool) -> None:
            t_ax = np.array([perp[1], -perp[0]], dtype=np.float64)
            hw = 10.2 if is_abutment else 1.8
            hl = 4.5 if is_abutment else 2.2
            offsets = [0.0] if is_abutment else [-7.5, 7.5]
            for off_a in offsets:
                cx = float(pt[0] + perp[0] * off_a)
                cz = float(pt[2] + perp[1] * off_a)
                quad = [
                    (cx - t_ax[0] * hl - perp[0] * hw, cz - t_ax[1] * hl - perp[1] * hw),
                    (cx + t_ax[0] * hl - perp[0] * hw, cz + t_ax[1] * hl - perp[1] * hw),
                    (cx + t_ax[0] * hl + perp[0] * hw, cz + t_ax[1] * hl + perp[1] * hw),
                    (cx - t_ax[0] * hl + perp[0] * hw, cz - t_ax[1] * hl + perp[1] * hw),
                ]
                fp = _clean_polygon_2d(Polygon(quad), min_area=0.5)
                tmin, tmax = _sample_terrain_over_polygons([fp], sample_terrain_fn)
                p_bot = tmin - SKIRT_DEPTH_M
                p_top = max(p_bot + 2.0, min(float(pt[1]) - deck_depth + 0.05, tmax + 0.5))
                if is_abutment:
                    p_top = max(p_bot + 2.0, float(pt[1]) - deck_depth + 0.05)
                f_parts = extrude_2d_poly_prism(
                    np.array([0.0, p_bot, 0.0]), u_xz, v_xz, n_up, fp_to_uv(fp),
                    0.0, p_top - p_bot,
                    mat_top=PAL_CONCRETE_SLAB, mat_bot=PAL_PLINTH_STONE, mat_side=PAL_CONCRETE_SLAB,
                )
                f_id = _add_zone_helper(
                    zones, uuid_m, ZONE_PLINTH, MAT_CLASS_CONCRETE,
                    ZONE_FLAG_GROUND_ANCHORED | ZONE_FLAG_EXTERIOR, 0,
                    f_parts, f_parts,
                )
                lod2_solids.append((f_parts[0], PAL_CONCRETE_SLAB))
                pier_anchors.append((np.array([cx, p_top, cz]), perp, float(pt[1]) - deck_depth, f_id))

        if (tx, tz) == (9, 11):
            add_pier_footing(span_pts[0], span_perps[0], is_abutment=True)
        elif (tx, tz) == (9, 12):
            add_pier_footing(east_pier_pt, interp_perp(east_pier_pt), is_abutment=False)
        elif (tx, tz) == (8, 12):
            add_pier_footing(west_pier_pt, interp_perp(west_pier_pt), is_abutment=False)
            add_pier_footing(span_pts[-1], span_perps[-1], is_abutment=True)

        plinth_bit = 0
        for _, _, _, f_id in pier_anchors:
            plinth_bit |= (1 << f_id)

        # Pier columns rising to deck soffit
        pier_bits = 0
        for p_base, p_perp, soffit_y, f_id in pier_anchors:
            col_h = soffit_y - float(p_base[1])
            if col_h >= 0.6:
                u_p = np.array([p_perp[1], 0.0, -p_perp[0]], dtype=np.float64)
                v_p = np.array([0.0, 1.0, 0.0], dtype=np.float64)
                n_p = np.cross(u_p, v_p)
                col_parts = make_box_prism(
                    p_base, u_p, v_p, n_p,
                    -1.4, 1.4, 0.0, col_h, -1.2, 1.2,
                    PAL_CONCRETE_AGGREGATE, PAL_CONCRETE_AGGREGATE, PAL_CONCRETE_AGGREGATE,
                )
                pid = _add_zone_helper(zones, uuid_m, ZONE_WALL_BAY, MAT_CLASS_CONCRETE, ZONE_FLAG_EXTERIOR, 1 << f_id, col_parts, col_parts)
                pier_bits |= (1 << pid)
                lod2_solids.append((col_parts[0], PAL_CONCRETE_AGGREGATE))

        deck_sup = pier_bits if pier_bits else plinth_bit

        # Deck spans (OverpassDeck + ElevatedSpan when soffit clearance >= 3.2m)
        span_zone_ids: list[int] = []
        for si in range(len(span_pts) - 1):
            pa, pb = span_pts[si], span_pts[si + 1]
            if math.hypot(pb[0] - pa[0], pb[2] - pa[2]) < 1.0:
                continue
            r_span, c_span = build_sloped_deck_span(pa, pb, span_perps[si], span_perps[si + 1], deck_half_w, deck_depth)
            xs_s = np.linspace(float(pa[0]), float(pb[0]), 5)
            zs_s = np.linspace(float(pa[2]), float(pb[2]), 5)
            max_dem = float(np.max(sample_terrain_fn(xs_s, zs_s)))
            min_soffit = min(float(pa[1]), float(pb[1])) - deck_depth
            z_flags = ZONE_FLAG_EXTERIOR | ZONE_FLAG_OVERPASS_DECK
            if min_soffit - max_dem >= 3.2:
                z_flags |= ZONE_FLAG_ELEVATED_SPAN
            sid = _add_zone_helper(zones, uuid_m, ZONE_WALL_BAY, MAT_CLASS_CONCRETE, z_flags, deck_sup, r_span, c_span)
            span_zone_ids.append(sid)
            lod2_solids.append((c_span[0], PAL_BRIDGE_ASPHALT))

        # Twin 36m A-Frame Pylons & Fan Stay Cables on (9,12) and (8,12)
        pylon_pt = east_pier_pt if (tx, tz) == (9, 12) else (west_pier_pt if (tx, tz) == (8, 12) else None)
        if pylon_pt is not None:
            p_perp = interp_perp(pylon_pt)
            t_dir = np.array([p_perp[1], 0.0, -p_perp[0]], dtype=np.float64)
            u_p = t_dir
            v_p = np.array([0.0, 1.0, 0.0], dtype=np.float64)
            n_p = np.cross(u_p, v_p)
            deck_y = float(pylon_pt[1])
            pylon_top_y = deck_y + 36.0
            # Two inclined outer concrete legs converging inward to top head
            leg_parts = []
            for side in (-1.0, 1.0):
                p_bot = np.array([pylon_pt[0] + p_perp[0] * (side * 10.2), deck_y - 1.5, pylon_pt[2] + p_perp[1] * (side * 10.2)])
                p_top = np.array([pylon_pt[0] + p_perp[0] * (side * 2.4), pylon_top_y, pylon_pt[2] + p_perp[1] * (side * 2.4)])
                leg_parts.append(_make_hex_tube(p_bot, p_top, 0.95, PAL_CONCRETE_AGGREGATE))
            legs_cat = _concat_parts(leg_parts)
            pylon_sup = pier_bits if pier_bits else plinth_bit
            pylon_id = _add_zone_helper(
                zones, uuid_m, ZONE_WALL_BAY, MAT_CLASS_CONCRETE,
                ZONE_FLAG_EXTERIOR | ZONE_FLAG_ELEVATED_SPAN, pylon_sup, legs_cat, legs_cat,
            )
            lod2_solids.append((legs_cat[0], PAL_CONCRETE_AGGREGATE))

            # Upper cross-head + Swiss yellow beacon collar
            head_parts = make_box_prism(
                np.array([pylon_pt[0], pylon_top_y - 2.6, pylon_pt[2]]), u_p, v_p, n_p,
                -1.2, 1.2, 0.0, 3.0, -3.2, 3.2,
                PAL_SWISS_ACCENT_YELLOW, PAL_SWISS_ACCENT_YELLOW, PAL_CONCRETE_AGGREGATE,
            )
            head_id = _add_zone_helper(
                zones, uuid_m, ZONE_WALL_BAY, MAT_CLASS_CONCRETE,
                ZONE_FLAG_EXTERIOR | ZONE_FLAG_ELEVATED_SPAN, 1 << pylon_id, head_parts, head_parts,
            )
            lod2_solids.append((head_parts[0], PAL_SWISS_ACCENT_YELLOW))

            # 8 Fan stay cables along outer parapet planes (+-9.8m, zero overhead obstruction on carriageways!)
            cable_parts_e = []
            cable_parts_w = []
            for k in range(1, 5):
                dist_along = k * 14.5
                for side in (-1.0, 1.0):
                    p_top_c = np.array([pylon_pt[0] + p_perp[0] * (side * 2.4), pylon_top_y - 1.2 - k * 1.4, pylon_pt[2] + p_perp[1] * (side * 2.4)])
                    anchor_e = np.array([pylon_pt[0] + t_dir[0] * dist_along + p_perp[0] * (side * 9.8), deck_y + 0.6, pylon_pt[2] + t_dir[2] * dist_along + p_perp[1] * (side * 9.8)])
                    anchor_w = np.array([pylon_pt[0] - t_dir[0] * dist_along + p_perp[0] * (side * 9.8), deck_y + 0.6, pylon_pt[2] - t_dir[2] * dist_along + p_perp[1] * (side * 9.8)])
                    cable_parts_e.append(_make_hex_tube(p_top_c, anchor_e, 0.14, PAL_CABLE_STEEL))
                    cable_parts_w.append(_make_hex_tube(p_top_c, anchor_w, 0.14, PAL_CABLE_STEEL))
            for cp_list in (cable_parts_e, cable_parts_w):
                c_cat = _concat_parts(cp_list)
                _add_zone_helper(
                    zones, uuid_m, ZONE_WALL_BAY, MAT_CLASS_STEEL,
                    ZONE_FLAG_EXTERIOR | ZONE_FLAG_ELEVATED_SPAN, 1 << head_id, c_cat, c_cat,
                )
                lod2_solids.append((c_cat[0], PAL_CABLE_STEEL))

        slot = tile_slot_counter[(tx, tz)]
        tile_slot_counter[(tx, tz)] += 1
        results.append(_make_procedural_result(
            cur_bid, uuid_m, f"Pont de Chandoline ({tx},{tz})", "Bruecke",
            MICRO_CIVIC, ARCH_RESIDENTIAL, tx, tz, slot, zones, lod2_solids,
        ))
        cur_bid += 1

    return results


def build_stade_extras(
    pitch_poly_rtd: Polygon | None,
    sample_terrain_fn,
    start_bid: int,
    tile_slot_counter: Counter[tuple[int, int]],
) -> list[CgaBuildingResult]:
    """Build 4x 38m corner floodlight towers + walkable Stade de Tourbillon turf slab."""
    u_xz = np.array([1.0, 0.0, 0.0], dtype=np.float64)
    v_xz = np.array([0.0, 0.0, -1.0], dtype=np.float64)
    n_up = np.array([0.0, 1.0, 0.0], dtype=np.float64)
    results: list[CgaBuildingResult] = []
    cur_bid = start_bid

    pitch_cx, pitch_cz = 1014.92, -161.85
    # 4 outer stadium corners strictly clear (>= 8m) of all 4 stand footprints & canopies
    towers = [(1098.0, -161.8), (1014.9, -73.5), (931.5, -161.8), (1014.9, -245.5)]
    for ti, (fx, fz) in enumerate(towers):
        tx = max(0, min(TILE_GRID - 1, int(math.floor((fx + HALF_EXTENT_M) / TILE_SIZE_M))))
        tz = max(0, min(TILE_GRID - 1, int(math.floor((fz + HALF_EXTENT_M) / TILE_SIZE_M))))
        xs_pad = np.array([fx - 1.4, fx + 1.4, fx - 1.4, fx + 1.4, fx])
        zs_pad = np.array([fz - 1.4, fz - 1.4, fz + 1.4, fz + 1.4, fz])
        t_pad = sample_terrain_fn(xs_pad, zs_pad)
        ty_min = float(np.min(t_pad))
        ty = float(np.max(t_pad))
        zones: list[CgaZoneMesh] = []
        lod2_solids: list[tuple[np.ndarray, int]] = []
        uuid_t = f"{{STADE-FLOODLIGHT-{ti}}}"

        plinth = make_box_prism(
            np.array([fx, ty_min - SKIRT_DEPTH_M, fz]), u_xz, v_xz, n_up,
            -1.4, 1.4, -1.4, 1.4, 0.0, (ty + 1.2) - (ty_min - SKIRT_DEPTH_M),
            PAL_CONCRETE_SLAB, PAL_PLINTH_STONE, PAL_CONCRETE_SLAB,
        )
        p_id = _add_zone_helper(zones, uuid_t, ZONE_PLINTH, MAT_CLASS_CONCRETE, ZONE_FLAG_GROUND_ANCHORED | ZONE_FLAG_EXTERIOR, 0, plinth, plinth)
        lod2_solids.append((plinth[0], PAL_CONCRETE_SLAB))

        # Tapered 2-tier galvanized steel mast up to +38m
        mast1 = make_box_prism(
            np.array([fx, ty + 1.2, fz]), u_xz, v_xz, n_up,
            -0.65, 0.65, -0.65, 0.65, 0.0, 18.0,
            PAL_GALVANIZED_STEEL, PAL_GALVANIZED_STEEL, PAL_GALVANIZED_STEEL,
        )
        m1_id = _add_zone_helper(zones, uuid_t, ZONE_WALL_BAY, MAT_CLASS_STEEL, ZONE_FLAG_EXTERIOR, 1 << p_id, mast1, mast1)
        lod2_solids.append((mast1[0], PAL_GALVANIZED_STEEL))

        mast2 = make_box_prism(
            np.array([fx, ty + 19.2, fz]), u_xz, v_xz, n_up,
            -0.45, 0.45, -0.45, 0.45, 0.0, 17.0,
            PAL_GALVANIZED_STEEL, PAL_GALVANIZED_STEEL, PAL_GALVANIZED_STEEL,
        )
        m2_id = _add_zone_helper(zones, uuid_t, ZONE_WALL_BAY, MAT_CLASS_STEEL, ZONE_FLAG_EXTERIOR, 1 << m1_id, mast2, mast2)
        lod2_solids.append((mast2[0], PAL_GALVANIZED_STEEL))

        # Emissive floodlight head aimed toward pitch center
        to_p = np.array([pitch_cx - fx, 0.0, pitch_cz - fz], dtype=np.float64)
        to_p /= max(1e-6, float(np.linalg.norm(to_p)))
        u_h = np.array([-to_p[2], 0.0, to_p[0]], dtype=np.float64)
        v_h = np.array([0.0, 1.0, 0.0], dtype=np.float64)
        n_h = np.cross(u_h, v_h)
        head = make_box_prism(
            np.array([fx, ty + 36.2, fz]), u_h, v_h, n_h,
            -3.4, 3.4, 0.0, 2.2, -0.7, 0.7,
            PAL_EMISSIVE_LAMP, PAL_GALVANIZED_STEEL, PAL_GALVANIZED_STEEL,
        )
        _add_zone_helper(zones, uuid_t, ZONE_WALL_BAY, MAT_CLASS_STEEL, ZONE_FLAG_EXTERIOR, 1 << m2_id, head, head)
        lod2_solids.append((head[0], PAL_EMISSIVE_LAMP))

        slot = tile_slot_counter[(tx, tz)]
        tile_slot_counter[(tx, tz)] += 1
        results.append(_make_procedural_result(
            cur_bid, uuid_t, f"Stade Tourbillon Floodlight {ti+1}", "Mast",
            MICRO_CIVIC, ARCH_INDUSTRIAL, tx, tz, slot, zones, lod2_solids,
        ))
        cur_bid += 1

    if pitch_poly_rtd is not None:
        cp = _clean_polygon_2d(pitch_poly_rtd, min_area=100.0)
        if cp is not None:
            pcx, pcz = cp.centroid.x, cp.centroid.y
            tx = max(0, min(TILE_GRID - 1, int(math.floor((pcx + HALF_EXTENT_M) / TILE_SIZE_M))))
            tz = max(0, min(TILE_GRID - 1, int(math.floor((pcz + HALF_EXTENT_M) / TILE_SIZE_M))))
            tmin, tmax = _sample_terrain_over_polygons([cp], sample_terrain_fn)
            px0, pz0, px1, pz1 = cp.bounds
            dxs = np.arange(px0, px1 + 0.5, 1.0)
            dzs = np.arange(pz0, pz1 + 0.5, 1.0)
            mgx, mgz = np.meshgrid(dxs, dzs)
            mgy = sample_terrain_fn(mgx.ravel(), mgz.ravel())
            tmin = min(tmin, float(np.min(mgy)))
            tmax = max(tmax, float(np.max(mgy)))
            uv_cp = Polygon([(x, -z) for x, z in cp.exterior.coords])
            turf_parts = extrude_2d_poly_prism(
                np.array([0.0, tmin - SKIRT_DEPTH_M, 0.0]), u_xz, v_xz, n_up, uv_cp,
                0.0, (tmax + 0.22) - (tmin - SKIRT_DEPTH_M),
                mat_top=PAL_STADIUM_TURF, mat_bot=PAL_PLINTH_STONE, mat_side=PAL_CONCRETE_SLAB,
            )
            zones_t: list[CgaZoneMesh] = []
            _add_zone_helper(
                zones_t, "{STADE-PITCH-TURF}", ZONE_PLINTH, MAT_CLASS_MASONRY,
                ZONE_FLAG_GROUND_ANCHORED | ZONE_FLAG_EXTERIOR | ZONE_FLAG_OVERPASS_DECK | ZONE_FLAG_ELEVATED_SPAN,
                0, turf_parts, turf_parts,
            )
            slot = tile_slot_counter[(tx, tz)]
            tile_slot_counter[(tx, tz)] += 1
            results.append(_make_procedural_result(
                cur_bid, "{STADE-PITCH-TURF}", "Stade de Tourbillon Pitch", "Sportplatz",
                MICRO_CIVIC, ARCH_RESIDENTIAL, tx, tz, slot, zones_t, [(turf_parts[0], PAL_STADIUM_TURF)],
            ))
            cur_bid += 1

    return results


def build_gare_perrons_and_catenary(
    perron_polys: list[Polygon],
    rail_segs: list[np.ndarray],
    sample_terrain_fn,
    start_bid: int,
    tile_slot_counter: Counter[tuple[int, int]],
) -> list[CgaBuildingResult]:
    """Build Gare SBB platform canopies and 15 kV overhead catenary H-portal masts."""
    u_xz = np.array([1.0, 0.0, 0.0], dtype=np.float64)
    v_xz = np.array([0.0, 0.0, -1.0], dtype=np.float64)
    n_up = np.array([0.0, 1.0, 0.0], dtype=np.float64)
    results: list[CgaBuildingResult] = []
    cur_bid = start_bid

    # 1. Gare SBB central platform canopies (x in [-410, -170], grouped into 3 compact canopy modules)
    for pi, p_poly in enumerate(perron_polys):
        clipped = p_poly.intersection(box(-415.0, 465.0, -165.0, 565.0))
        geoms = list(clipped.geoms) if hasattr(clipped, "geoms") else [clipped]
        for gi, g in enumerate(geoms):
            cg = _clean_polygon_2d(g, min_area=40.0)
            if cg is None:
                continue
            bx0, bz0, bx1, bz1 = cg.bounds
            cx, cz = 0.5 * (bx0 + bx1), 0.5 * (bz0 + bz1)
            tx = max(0, min(TILE_GRID - 1, int(math.floor((cx + HALF_EXTENT_M) / TILE_SIZE_M))))
            tz = max(0, min(TILE_GRID - 1, int(math.floor((cz + HALF_EXTENT_M) / TILE_SIZE_M))))
            if tile_slot_counter[(tx, tz)] >= 254:
                continue
            tmin, tmax = _sample_terrain_over_polygons([cg], sample_terrain_fn)
            uv_cg = Polygon([(x, -z) for x, z in cg.exterior.coords])
            zones_p: list[CgaZoneMesh] = []
            lod2_p: list[tuple[np.ndarray, int]] = []
            uuid_p = f"{{GARE-PERRON-{pi}-{gi}}}"
            plinth_p = extrude_2d_poly_prism(
                np.array([0.0, tmin - SKIRT_DEPTH_M, 0.0]), u_xz, v_xz, n_up, uv_cg,
                0.0, (tmax + 0.55) - (tmin - SKIRT_DEPTH_M),
                mat_top=PAL_CONCRETE_AGGREGATE, mat_bot=PAL_PLINTH_STONE, mat_side=PAL_CONCRETE_SLAB,
            )
            p_id = _add_zone_helper(zones_p, uuid_p, ZONE_PLINTH, MAT_CLASS_CONCRETE, ZONE_FLAG_GROUND_ANCHORED | ZONE_FLAG_EXTERIOR, 0, plinth_p, plinth_p)
            lod2_p.append((plinth_p[0], PAL_CONCRETE_AGGREGATE))

            post_parts = []
            for px in np.linspace(bx0 + 6.0, bx1 - 6.0, max(2, min(5, int((bx1 - bx0) // 25.0)))):
                post_parts.append(make_box_prism(
                    np.array([float(px), tmax + 0.55, cz]), u_xz, v_xz, n_up,
                    -0.25, 0.25, -0.25, 0.25, 0.0, 3.8,
                    PAL_GALVANIZED_STEEL, PAL_GALVANIZED_STEEL, PAL_GALVANIZED_STEEL,
                ))
            posts_cat = _concat_parts(post_parts)
            c_id = _add_zone_helper(zones_p, uuid_p, ZONE_INTERIOR_CORE, MAT_CLASS_STEEL, ZONE_FLAG_EXTERIOR, 1 << p_id, posts_cat, posts_cat)

            canopy_p = extrude_2d_poly_prism(
                np.array([0.0, tmax + 4.35, 0.0]), u_xz, v_xz, n_up, uv_cg,
                0.0, 0.36,
                mat_top=PAL_ROOF_INDUSTRIAL, mat_bot=PAL_WINDOW_DARK_GLASS, mat_side=PAL_GALVANIZED_STEEL,
            )
            _add_zone_helper(zones_p, uuid_p, ZONE_ROOF_SEGMENT, MAT_CLASS_STEEL, ZONE_FLAG_EXTERIOR, 1 << c_id, canopy_p, canopy_p)
            lod2_p.append((canopy_p[0], PAL_ROOF_INDUSTRIAL))

            slot = tile_slot_counter[(tx, tz)]
            tile_slot_counter[(tx, tz)] += 1
            results.append(_make_procedural_result(
                cur_bid, uuid_p, f"Gare SBB Perron Canopy {pi+1}", "Perron",
                MICRO_CIVIC, ARCH_INDUSTRIAL, tx, tz, slot, zones_p, lod2_p,
            ))
            cur_bid += 1

    # 2. ~15 SBB 15 kV overhead catenary H-portal masts spaced evenly along rail corridor
    if rail_segs:
        # Pick longest continuous track centerline segments across arena X in [-1350, +1350]
        candidates: list[tuple[float, float, float, float, float]] = []
        for seg in rail_segs:
            if len(seg) < 2:
                continue
            for i in range(len(seg) - 1):
                dx = float(seg[i + 1, 0] - seg[i, 0])
                dz = float(seg[i + 1, 2] - seg[i, 2])
                ln = math.hypot(dx, dz)
                if ln >= 12.0:
                    mx = 0.5 * float(seg[i, 0] + seg[i + 1, 0])
                    mz = 0.5 * float(seg[i, 2] + seg[i + 1, 2])
                    if -1380.0 <= mx <= 1380.0 and -1380.0 <= mz <= 1380.0:
                        candidates.append((mx, mz, dx / ln, dz / ln, ln))
        candidates.sort(key=lambda c: c[0])
        placed_x: list[float] = []
        for mx, mz, ux, uz, _ in candidates:
            if len(placed_x) >= 15:
                break
            if any(abs(mx - px) < 165.0 for px in placed_x):
                continue
            tx = max(0, min(TILE_GRID - 1, int(math.floor((mx + HALF_EXTENT_M) / TILE_SIZE_M))))
            tz = max(0, min(TILE_GRID - 1, int(math.floor((mz + HALF_EXTENT_M) / TILE_SIZE_M))))
            if tile_slot_counter[(tx, tz)] >= 254:
                continue
            placed_x.append(mx)
            u_r = np.array([ux, 0.0, uz], dtype=np.float64)
            v_r = np.array([0.0, 1.0, 0.0], dtype=np.float64)
            n_r = np.cross(u_r, v_r)
            pad_xs = np.array([mx + n_r[0] * d for d in (-5.2, -4.4, 4.4, 5.2)] + [mx])
            pad_zs = np.array([mz + n_r[2] * d for d in (-5.2, -4.4, 4.4, 5.2)] + [mz])
            pad_ts = sample_terrain_fn(pad_xs, pad_zs)
            ty_min = float(np.min(pad_ts))
            ty = float(np.max(pad_ts))
            rsgd_min_fn_c = getattr(sample_terrain_fn, "sample_rsgd_min", None)
            if rsgd_min_fn_c is not None:
                r_min_c = rsgd_min_fn_c(pad_xs, pad_zs)
                if r_min_c is not None and r_min_c < ty_min:
                    ty_min = float(r_min_c)
            zones_c: list[CgaZoneMesh] = []
            lod2_c: list[tuple[np.ndarray, int]] = []
            uuid_c = f"{{SBB-CATENARY-{len(placed_x)}}}"

            # Two outer concrete bases (-4.2m .. +0.35m)
            base_h = (ty + 0.35) - (ty_min - SKIRT_DEPTH_M)
            base_l = make_box_prism(np.array([mx, ty_min - SKIRT_DEPTH_M, mz]), u_r, v_r, n_r, -0.45, 0.45, 0.0, base_h, -5.2, -4.4, PAL_CONCRETE_SLAB, PAL_PLINTH_STONE, PAL_CONCRETE_SLAB)
            base_r = make_box_prism(np.array([mx, ty_min - SKIRT_DEPTH_M, mz]), u_r, v_r, n_r, -0.45, 0.45, 0.0, base_h, 4.4, 5.2, PAL_CONCRETE_SLAB, PAL_PLINTH_STONE, PAL_CONCRETE_SLAB)
            bases = _concat_parts([base_l, base_r])
            bp_id = _add_zone_helper(zones_c, uuid_c, ZONE_PLINTH, MAT_CLASS_CONCRETE, ZONE_FLAG_GROUND_ANCHORED | ZONE_FLAG_EXTERIOR, 0, bases, bases)
            lod2_c.append((bases[0], PAL_CONCRETE_SLAB))

            mast_l = make_box_prism(np.array([mx, ty + 0.35, mz]), u_r, v_r, n_r, -0.22, 0.22, 0.0, 7.2, -5.0, -4.6, PAL_GALVANIZED_STEEL, PAL_GALVANIZED_STEEL, PAL_GALVANIZED_STEEL)
            mast_r = make_box_prism(np.array([mx, ty + 0.35, mz]), u_r, v_r, n_r, -0.22, 0.22, 0.0, 7.2, 4.6, 5.0, PAL_GALVANIZED_STEEL, PAL_GALVANIZED_STEEL, PAL_GALVANIZED_STEEL)
            masts = _concat_parts([mast_l, mast_r])
            m_id = _add_zone_helper(zones_c, uuid_c, ZONE_WALL_BAY, MAT_CLASS_STEEL, ZONE_FLAG_EXTERIOR, 1 << bp_id, masts, masts)
            lod2_c.append((masts[0], PAL_GALVANIZED_STEEL))

            beam = make_box_prism(np.array([mx, ty + 6.9, mz]), u_r, v_r, n_r, -0.18, 0.18, 0.0, 0.45, -5.0, 5.0, PAL_SWISS_ACCENT_YELLOW, PAL_GALVANIZED_STEEL, PAL_GALVANIZED_STEEL)
            _add_zone_helper(zones_c, uuid_c, ZONE_WALL_BAY, MAT_CLASS_STEEL, ZONE_FLAG_EXTERIOR | ZONE_FLAG_ELEVATED_SPAN, 1 << m_id, beam, beam)
            lod2_c.append((beam[0], PAL_GALVANIZED_STEEL))

            slot = tile_slot_counter[(tx, tz)]
            tile_slot_counter[(tx, tz)] += 1
            results.append(_make_procedural_result(
                cur_bid, uuid_c, f"SBB Catenary Portal {len(placed_x)}", "Mast",
                MICRO_CIVIC, ARCH_INDUSTRIAL, tx, tz, slot, zones_c, lod2_c,
            ))
            cur_bid += 1

    return results


def build_clavau_drystone_walls(
    reben_polys: list[Polygon],
    hm: np.ndarray,
    existing_footprints: list[Polygon],
    sample_terrain_fn,
    start_bid: int,
    tile_slot_counter: Counter[tuple[int, int]],
) -> list[CgaBuildingResult]:
    """
    Extract dense stepped elevation contour dry-stone retaining walls ('murs en pierres seches')
    inside Clavau/Montorge Reben vineyards on slopes [0.12, 1.85], capped <= 18 chains/tile
    and LocalSlot <= 254.
    """
    if not reben_polys:
        return []

    from shapely.strtree import STRtree
    reben_union = unary_union(reben_polys)
    bldg_tree = STRtree([fp.buffer(1.2) for fp in existing_footprints]) if existing_footprints else None

    # Sample DEM on a 2.5m grid across vineyard bounding region for crisp contour extraction
    rx0, rz0, rx1, rz1 = reben_union.bounds
    step_m = 2.5
    xs_g = np.arange(max(-1532.0, math.floor(rx0) - 4.0), min(1533.0, math.ceil(rx1) + 4.0), step_m)
    zs_g = np.arange(max(-1532.0, math.floor(rz0) - 4.0), min(1533.0, math.ceil(rz1) + 4.0), step_m)
    gx, gz = np.meshgrid(xs_g, zs_g)
    gy = sample_terrain_fn(gx.ravel(), gz.ravel()).reshape(gx.shape)
    grad_z, grad_x = np.gradient(gy, step_m, step_m)
    slope_grid = np.hypot(grad_x, grad_z)

    # Marching-squares iso-contour edge extraction at 2.5m elevation intervals
    levels = np.arange(14.0, float(np.max(gy)) - 2.0, 2.5)
    tile_chains: dict[tuple[int, int], list[tuple[float, list[tuple[float, float]]]]] = defaultdict(list)

    h_rows, h_cols = gy.shape
    for lvl in levels:
        above = gy >= lvl
        # Find cells where corner signs differ
        c00 = above[:-1, :-1]
        c10 = above[:-1, 1:]
        c11 = above[1:, 1:]
        c01 = above[1:, :-1]
        active = (c00 != c10) | (c10 != c11) | (c11 != c01) | (c01 != c00)
        # Focus on sloped vineyard terrace terrain [0.12, 1.85]
        sl_cell = slope_grid[:-1, :-1]
        active &= (sl_cell >= 0.12) & (sl_cell <= 1.85)
        rows, cols = np.nonzero(active)
        if len(rows) == 0:
            continue

        segs_by_cell: list[tuple[tuple[float, float], tuple[float, float], float]] = []
        for r, c in zip(rows, cols):
            v00, v10 = float(gy[r, c]), float(gy[r, c + 1])
            v11, v01 = float(gy[r + 1, c + 1]), float(gy[r + 1, c])
            x0, x1 = float(xs_g[c]), float(xs_g[c + 1])
            z0, z1 = float(zs_g[r]), float(zs_g[r + 1])
            pts_e: list[tuple[float, float]] = []
            for (va, vb, xa, za, xb, zb) in (
                (v00, v10, x0, z0, x1, z0),
                (v10, v11, x1, z0, x1, z1),
                (v11, v01, x1, z1, x0, z1),
                (v01, v00, x0, z1, x0, z0),
            ):
                if (va >= lvl) != (vb >= lvl) and abs(vb - va) > 1e-5:
                    t = (lvl - va) / (vb - va)
                    pts_e.append((xa + t * (xb - xa), za + t * (zb - za)))
            if len(pts_e) >= 2:
                pa, pb = pts_e[0], pts_e[1]
                if math.hypot(pb[0] - pa[0], pb[1] - pa[1]) >= 0.6:
                    segs_by_cell.append((pa, pb, float(sl_cell[r, c])))

        # Stitch adjacent contour segments into polylines
        endpoints: dict[tuple[int, int], list[int]] = defaultdict(list)
        def qkey(pt: tuple[float, float]) -> tuple[int, int]:
            return (int(round(pt[0] * 10.0)), int(round(pt[1] * 10.0)))
        for idx, (pa, pb, _) in enumerate(segs_by_cell):
            endpoints[qkey(pa)].append(idx)
            endpoints[qkey(pb)].append(idx)
        used = [False] * len(segs_by_cell)
        for idx in range(len(segs_by_cell)):
            if used[idx]:
                continue
            used[idx] = True
            pa, pb, sl_v = segs_by_cell[idx]
            chain = [pa, pb]
            # Extend both forward and backward so contours aren't split into short stubs
            while len(chain) < 16:
                k = qkey(chain[-1])
                nxt_i = next((j for j in endpoints[k] if not used[j]), None)
                if nxt_i is None:
                    break
                used[nxt_i] = True
                qa, qb, _ = segs_by_cell[nxt_i]
                chain.append(qb if qkey(qa) == k else qa)
            while len(chain) < 16:
                k = qkey(chain[0])
                prv_i = next((j for j in endpoints[k] if not used[j]), None)
                if prv_i is None:
                    break
                used[prv_i] = True
                qa, qb, _ = segs_by_cell[prv_i]
                chain.insert(0, qb if qkey(qa) == k else qa)
            if len(chain) < 2:
                continue
            ls = LineString(chain).simplify(1.0, preserve_topology=False)
            if ls.length < 6.0:
                continue
            pts_c = list(ls.coords)
            if len(pts_c) > 5:
                pts_c = pts_c[:5]
            ls_seg = LineString(pts_c)
            if ls_seg.length < 5.5:
                continue
            # Keep chains inside Clavau (x>=180, z<=-550) or Montorge (x<=-400) vineyard hillsides
            mid = ls_seg.interpolate(0.5, normalized=True)
            in_clavau = (mid.x >= 180.0 and mid.y <= -550.0)
            in_montorge = (mid.x <= -400.0)
            if not (in_clavau or in_montorge):
                continue
            if not reben_union.contains(mid):
                continue
            if bldg_tree is not None and len(bldg_tree.query(ls_seg.buffer(0.25))) > 0:
                continue
            tx = max(0, min(TILE_GRID - 1, int(math.floor((mid.x + HALF_EXTENT_M) / TILE_SIZE_M))))
            tz = max(0, min(TILE_GRID - 1, int(math.floor((mid.y + HALF_EXTENT_M) / TILE_SIZE_M))))
            tile_chains[(tx, tz)].append((sl_v * float(ls_seg.length), [(float(x), float(z)) for x, z in pts_c]))

    u_xz = np.array([1.0, 0.0, 0.0], dtype=np.float64)
    v_xz = np.array([0.0, 0.0, -1.0], dtype=np.float64)
    n_up = np.array([0.0, 1.0, 0.0], dtype=np.float64)

    results: list[CgaBuildingResult] = []
    cur_bid = start_bid
    kept_by_tile: dict[tuple[int, int], list[tuple[list[tuple[float, float]], Polygon, float, float]]] = {}

    def _try_emit_wall(tx: int, tz: int, ci: int, pts_c, wall_fp: Polygon, tmin: float, tmax: float) -> CgaBuildingResult | None:
        nonlocal cur_bid
        p_bot = tmin - SKIRT_DEPTH_M
        p_top = tmax + 0.35
        wall_top = p_top + 1.55
        uv_w = Polygon([(x, -z) for x, z in wall_fp.exterior.coords])
        zones_w: list[CgaZoneMesh] = []
        lod2_w: list[tuple[np.ndarray, int]] = []
        uuid_w = f"{{CLAVAU-WALL-{tx}-{tz}-{ci}}}"

        plinth_w = extrude_2d_poly_prism(
            np.array([0.0, p_bot, 0.0]), u_xz, v_xz, n_up, uv_w,
            0.0, p_top - p_bot,
            mat_top=PAL_DRY_STONE_WALL, mat_bot=PAL_PLINTH_STONE, mat_side=PAL_DRY_STONE_WALL,
        )
        p_id = _add_zone_helper(zones_w, uuid_w, ZONE_PLINTH, MAT_CLASS_FORTRESS_STONE, ZONE_FLAG_GROUND_ANCHORED | ZONE_FLAG_EXTERIOR, 0, plinth_w, plinth_w)
        p_bit = 1 << p_id

        for si in range(len(pts_c) - 1):
            sa = np.array(pts_c[si], dtype=np.float64)
            sb = np.array(pts_c[si + 1], dtype=np.float64)
            slen = float(np.linalg.norm(sb - sa))
            if slen < 1.2:
                continue
            ux = (sb[0] - sa[0]) / slen
            uz = (sb[1] - sa[1]) / slen
            u_s = np.array([ux, 0.0, uz], dtype=np.float64)
            v_s = np.array([0.0, 1.0, 0.0], dtype=np.float64)
            n_s = np.cross(u_s, v_s)
            seg_p = make_box_prism(
                np.array([sa[0], p_top, sa[1]]), u_s, v_s, n_s,
                0.0, slen, 0.0, wall_top - p_top, -0.28, 0.28,
                PAL_DRY_STONE_WALL, PAL_DRY_STONE_WALL, PAL_DRY_STONE_WALL,
            )
            _add_zone_helper(zones_w, uuid_w, ZONE_WALL_BAY, MAT_CLASS_FORTRESS_STONE, ZONE_FLAG_EXTERIOR, p_bit, seg_p, seg_p)
            lod2_w.append((seg_p[0], PAL_DRY_STONE_WALL))

        if len(zones_w) < 2:
            return None
        res_w = _make_procedural_result(
            cur_bid, uuid_w, "Mur en pierres sèches", "Mauer gross",
            MICRO_CLAVAU, ARCH_FORTRESS, tx, tz, 0, zones_w, lod2_w,
        )
        fc = 0.5 * (res_w.bounds_min + res_w.bounds_max)
        act_tx = max(0, min(TILE_GRID - 1, int(math.floor((float(fc[0]) + HALF_EXTENT_M) / TILE_SIZE_M))))
        act_tz = max(0, min(TILE_GRID - 1, int(math.floor((float(fc[2]) + HALF_EXTENT_M) / TILE_SIZE_M))))
        if tile_slot_counter[(act_tx, act_tz)] >= 256:
            return None
        slot = tile_slot_counter[(act_tx, act_tz)]
        tile_slot_counter[(act_tx, act_tz)] += 1
        res_w.tx = act_tx
        res_w.tz = act_tz
        res_w.local_slot = slot
        cur_bid += 1
        return res_w

    for (tx, tz), cands in sorted(tile_chains.items()):
        free_slots = 255 - tile_slot_counter[(tx, tz)]
        max_keep = min(18, max(0, free_slots))
        if max_keep <= 0:
            continue
        cands.sort(key=lambda item: item[0], reverse=True)
        kept_chains: list[tuple[list[tuple[float, float]], Polygon, float, float]] = []
        for _, pts_c in cands:
            if len(kept_chains) >= max_keep:
                break
            ls_c = LineString(pts_c)
            if any(ls_c.distance(LineString(prev[0])) < 4.8 for prev in kept_chains):
                continue
            wall_fp = _clean_polygon_2d(ls_c.buffer(0.28, cap_style="flat", join_style="mitre"), min_area=1.0)
            if wall_fp is None:
                continue
            w_xs = [float(x) for x, _ in wall_fp.exterior.coords]
            w_zs = [float(z) for _, z in wall_fp.exterior.coords]
            w_minx, w_minz, w_maxx, w_maxz = wall_fp.bounds
            w_gx = np.linspace(w_minx, w_maxx, 5)
            w_gz = np.linspace(w_minz, w_maxz, 5)
            w_mx, w_mz = np.meshgrid(w_gx, w_gz)
            w_xs.extend(float(v) for v in w_mx.ravel())
            w_zs.extend(float(v) for v in w_mz.ravel())
            w_vals = sample_terrain_fn(np.asarray(w_xs, dtype=np.float64), np.asarray(w_zs, dtype=np.float64))
            tmin, tmax = float(np.min(w_vals)), float(np.max(w_vals))
            if tmax - tmin > 3.8:
                continue
            res_w = _try_emit_wall(tx, tz, len(kept_chains), pts_c, wall_fp, tmin, tmax)
            if res_w is not None:
                kept_chains.append((pts_c, wall_fp, tmin, tmax))
                results.append(res_w)
        kept_by_tile[(tx, tz)] = kept_chains

    target_walls = max(0, 3173 - start_bid)
    if len(results) < target_walls:
        for (tx, tz), cands in sorted(tile_chains.items()):
            if len(results) >= target_walls:
                break
            kept_chains = kept_by_tile.setdefault((tx, tz), [])
            free_slots = 255 - tile_slot_counter[(tx, tz)]
            if free_slots <= 0:
                continue
            for _, pts_c in cands:
                if len(results) >= target_walls or tile_slot_counter[(tx, tz)] >= 255:
                    break
                ls_c = LineString(pts_c)
                if any(ls_c.distance(LineString(prev[0])) < 3.0 for prev in kept_chains):
                    continue
                wall_fp = _clean_polygon_2d(ls_c.buffer(0.28, cap_style="flat", join_style="mitre"), min_area=1.0)
                if wall_fp is None:
                    continue
                w_xs = [float(x) for x, _ in wall_fp.exterior.coords]
                w_zs = [float(z) for _, z in wall_fp.exterior.coords]
                w_minx, w_minz, w_maxx, w_maxz = wall_fp.bounds
                w_gx = np.linspace(w_minx, w_maxx, 5)
                w_gz = np.linspace(w_minz, w_maxz, 5)
                w_mx, w_mz = np.meshgrid(w_gx, w_gz)
                w_xs.extend(float(v) for v in w_mx.ravel())
                w_zs.extend(float(v) for v in w_mz.ravel())
                w_vals = sample_terrain_fn(np.asarray(w_xs, dtype=np.float64), np.asarray(w_zs, dtype=np.float64))
                tmin, tmax = float(np.min(w_vals)), float(np.max(w_vals))
                if tmax - tmin > 3.8:
                    continue
                res_w = _try_emit_wall(tx, tz, len(kept_chains), pts_c, wall_fp, tmin, tmax)
                if res_w is not None:
                    kept_chains.append((pts_c, wall_fp, tmin, tmax))
                    results.append(res_w)

    return results[:target_walls]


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
    if len(tris) == 0:
        return b"", b"", 0, 0
    qpos_all = np.clip(np.round((tris - pos_origin[None, None, :]) / pos_scale[None, None, :]), -32767, 32767).astype(np.int16)

    # Check if any triangle collapses or is collinear after int16 quantization (avoid int64 squaring overflow!)
    v0 = qpos_all[:, 0, :].astype(np.int64)
    v1 = qpos_all[:, 1, :].astype(np.int64)
    v2 = qpos_all[:, 2, :].astype(np.int64)
    cross_q = np.cross(v1 - v0, v2 - v0)
    valid = np.any(cross_q != 0, axis=1)
    if not np.all(valid):
        # Drop ONLY triangles whose vertices collapsed onto the same quantized coordinate (preserves closed 2-manifold);
        # never drop 3-distinct-vertex collinear triangles, which would open 3 boundary edges!
        same_v = np.all(v0 == v1, axis=1) | np.all(v1 == v2, axis=1) | np.all(v2 == v0, axis=1)
        if np.any(same_v) and np.any(~same_v):
            keep_mask = ~same_v
            tris = tris[keep_mask]
            qpos_all = qpos_all[keep_mask]
            mats = mats[keep_mask]
            ao = ao[keep_mask]
            uvs = uvs[keep_mask]
            v0 = qpos_all[:, 0, :].astype(np.int64)
            v1 = qpos_all[:, 1, :].astype(np.int64)
            v2 = qpos_all[:, 2, :].astype(np.int64)
            cross_q = np.cross(v1 - v0, v2 - v0)
            valid = np.any(cross_q != 0, axis=1)
        if not np.all(valid):
            used_qv = {(int(r[0]), int(r[1]), int(r[2])) for r in qpos_all.reshape(-1, 3)}
            nudge_cands = (
                (1, 0, 0), (-1, 0, 0), (0, 0, 1), (0, 0, -1),
                (1, 0, 1), (-1, 0, -1), (1, 0, -1), (-1, 0, 1),
                (0, 1, 0), (0, -1, 0),
                (2, 0, 0), (-2, 0, 0), (0, 0, 2), (0, 0, -2),
            )
            for ti in np.flatnonzero(~valid):
                q_t = qpos_all[ti].astype(np.int64)
                if np.any(np.cross(q_t[1] - q_t[0], q_t[2] - q_t[0]) != 0):
                    continue
                if np.array_equal(q_t[0], q_t[1]) or np.array_equal(q_t[1], q_t[2]) or np.array_equal(q_t[2], q_t[0]):
                    continue
                # Pick interior vertex along the collinear triple first so endpoints stay pinned
                order_k = [1, 0, 2]
                for k_cand in (0, 1, 2):
                    oa, ob = (k_cand + 1) % 3, (k_cand + 2) % 3
                    if int(np.dot(q_t[oa] - q_t[k_cand], q_t[ob] - q_t[k_cand])) <= 0:
                        order_k = [k_cand, oa, ob]
                        break
                nudged = False
                for k_pick in order_k:
                    q_old = qpos_all[ti, k_pick].copy()
                    occ_mask = np.all(qpos_all == q_old[None, None, :], axis=2)
                    inc_tris = np.any(occ_mask, axis=1)
                    for dx, dy, dz in nudge_cands:
                        nx_q, ny_q, nz_q = int(q_old[0]) + dx, int(q_old[1]) + dy, int(q_old[2]) + dz
                        if not (-32767 <= nx_q <= 32767 and -32767 <= ny_q <= 32767 and -32767 <= nz_q <= 32767):
                            continue
                        q_new_t = (nx_q, ny_q, nz_q)
                        if q_new_t in used_qv:
                            continue
                        q_sub = qpos_all[inc_tris].copy()
                        q_sub[occ_mask[inc_tris]] = np.array(q_new_t, dtype=np.int16)
                        sv0 = q_sub[:, 0, :].astype(np.int64)
                        sv1 = q_sub[:, 1, :].astype(np.int64)
                        sv2 = q_sub[:, 2, :].astype(np.int64)
                        if np.all(np.any(np.cross(sv1 - sv0, sv2 - sv0) != 0, axis=1)):
                            qpos_all[occ_mask] = np.array(q_new_t, dtype=np.int16)
                            used_qv.discard((int(q_old[0]), int(q_old[1]), int(q_old[2])))
                            used_qv.add(q_new_t)
                            nudged = True
                            break
                    if nudged:
                        break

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
    if len(indices) == 0 and len(qpos_verts) == 0:
        return 0, 0, 0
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
    if pal_id == PAL_SCORCHED_STONE:
        return PAL_SCORCHED_STONE
    if pal_id in (
        PAL_CREPIS_OCHRE,
        PAL_CREPIS_CREAM,
        PAL_CREPIS_VENETIAN_RED,
        PAL_CREPIS_SAGE,
        PAL_CREPIS_SAND,
        PAL_CONCRETE_AGGREGATE,
        PAL_CONCRETE_SLAB,
        PAL_CORRUGATED_STEEL,
        PAL_STONE_TRIM,
        PAL_WINDOW_DARK_GLASS,
        PAL_ROOF_TERRACOTTA,
        PAL_ROOF_LAUZES,
        PAL_ROOF_INDUSTRIAL,
        PAL_GALVANIZED_STEEL,
        PAL_EMISSIVE_LAMP,
        PAL_STADIUM_TURF,
        PAL_CABLE_STEEL,
        PAL_BRIDGE_ASPHALT,
        PAL_DRY_STONE_WALL,
        PAL_SANDSTONE_CIVIC,
        PAL_SWISS_ACCENT_YELLOW,
        PAL_SOLAR_PANEL,
    ):
        return pal_id
    return PAL_CREPIS_SAND


def export_buildings_cga_bin(
    buildings: list[CgaBuildingResult],
    rcga_tile_hashes: list[bytes],
    out_path,
) -> tuple[str, int]:
    """
    Export buildings_cga.bin (RCGB v2, zlib-9 compressed body after 64-byte header):
      Header (64 B):
        magic="RCGB", uint32 ver=2, uint32 buildingCount, uint32 totalZoneCount,
        uint32 tileGrid=16, float32 tileSizeM=192.0, uint8[32] sha256, uint32 flags=1(zlib), uint32 uncompressedBodyBytes
      Body (zlib-9 compressed):
        buildingCount * 64B BuildingRecords
        totalZoneCount * 44B ZoneRecords
        uint32 nameTableBytes + UTF-8 bytes
        uint32 tileHashCount + tileHashCount * 32B SHA-256
        uint32 profileCount + profileCount * 34B ConstructiveWallProfile
        uint32 segRefCount + segRefCount * 16B ConstructiveZoneSegRef
        uint32 winOverrideCount + winOverrideCount * 24B ConstructiveWinOverride
        uint32 slabCount + slabCount * 40B ConstructiveFloorSlabMeta
    Returns (asset_fingerprint_hex, file_bytes).
    """
    # Build-time structural gate: zero unsupported air-gap roof components across all non-fortress buildings
    floating_roof_failures: list[tuple[int, str, list[int]]] = []
    for b in buildings:
        if b.micro_zone == MICRO_FORTRESS:
            continue
        bad_rz = _find_unsupported_roof_zones(b.zones, y_tol=0.60, xz_pad=0.55)
        if bad_rz:
            floating_roof_failures.append((b.building_id, b.name, bad_rz))
    if floating_roof_failures:
        sample = floating_roof_failures[:10]
        raise RuntimeError(
            f"RCGB v2 floating-roof build gate FAILED: {len(floating_roof_failures)} buildings "
            f"have unsupported ZONE_ROOF_SEGMENT zones (>0.35m gap): {sample}"
        )

    bldg_buf = bytearray()
    zone_buf = bytearray()
    str_buf = bytearray()
    profile_buf = bytearray()
    seg_ref_buf = bytearray()
    win_ovr_buf = bytearray()
    slab_buf = bytearray()
    first_zone = 0

    profile_map: dict[tuple, int] = {}
    profile_count = 0
    seg_ref_count = 0
    win_ovr_count = 0
    slab_count = 0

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
            int(getattr(b, "packed_roof_rgb555", 0)) & 0xFFFF,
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

        bldg_local_win_idx = 0
        for seg in b.constructive_segments:
            pkey = (
                round(seg.out_ax, 4),
                round(seg.out_az, 4),
                round(seg.out_bx, 4),
                round(seg.out_bz, 4),
                round(seg.u_min_inner_delta, 4),
                round(seg.u_max_inner_delta, 4),
                round(seg.wall_thick_m, 4),
                int(seg.corner_min_id) & 0xFFFF,
                int(seg.corner_max_id) & 0xFFFF,
                int(seg.proc_win_cols) & 0xFF,
                int(seg.structural_flags) & 0xFF,
            )
            p_idx = profile_map.get(pkey)
            if p_idx is None:
                p_idx = profile_count
                assert p_idx <= 0xFFFFFFFF, f"ConstructiveWallProfile count overflow ({p_idx} > 4294967295)"
                profile_map[pkey] = p_idx
                profile_count += 1
                profile_buf.extend(struct.pack(
                    "<7fHHBB",
                    float(seg.out_ax),
                    float(seg.out_az),
                    float(seg.out_bx),
                    float(seg.out_bz),
                    float(seg.u_min_inner_delta),
                    float(seg.u_max_inner_delta),
                    float(seg.wall_thick_m),
                    int(seg.corner_min_id) & 0xFFFF,
                    int(seg.corner_max_id) & 0xFFFF,
                    int(seg.proc_win_cols) & 0xFF,
                    int(seg.structural_flags) & 0xFF,
                ))

            win_local = 0xFF
            if seg.win_override is not None and bldg_local_win_idx < 0xFF:
                win_local = bldg_local_win_idx
                bldg_local_win_idx += 1
                w_cnt, sh_mask, w_flags, w_w, w_h, sill_y, lintel_h = seg.win_override
                win_ovr_buf.extend(struct.pack(
                    "<HBBBBH4f",
                    int(b.building_id) & 0xFFFF,
                    int(seg.zone_index) & 0xFF,
                    int(seg.seg_index) & 0xFF,
                    int(w_cnt) & 0xFF,
                    int(sh_mask) & 0xFF,
                    int(w_flags) & 0xFFFF,
                    float(w_w),
                    float(w_h),
                    float(sill_y),
                    float(lintel_h),
                ))
                win_ovr_count += 1

            seg_ref_buf.extend(struct.pack(
                "<HBBIBB2f",
                int(b.building_id) & 0xFFFF,
                int(seg.zone_index) & 0xFF,
                int(seg.seg_index) & 0xFF,
                int(p_idx) & 0xFFFFFFFF,
                int(win_local) & 0xFF,
                int(seg.structural_flags) & 0xFF,
                float(seg.y_bot),
                float(seg.y_top),
            ))
            seg_ref_count += 1

        for sl_rec in b.constructive_slabs:
            q0, q1, q2, q3 = sl_rec.quad_bay_masks
            slab_buf.extend(struct.pack(
                "<HBBf4Q",
                int(b.building_id) & 0xFFFF,
                int(sl_rec.zone_index) & 0xFF,
                int(sl_rec.quad_count) & 0xFF,
                float(sl_rec.thickness_m),
                int(q0) & 0xFFFFFFFFFFFFFFFF,
                int(q1) & 0xFFFFFFFFFFFFFFFF,
                int(q2) & 0xFFFFFFFFFFFFFFFF,
                int(q3) & 0xFFFFFFFFFFFFFFFF,
            ))
            slab_count += 1

    tile_hash_blob = bytearray(struct.pack("<I", len(rcga_tile_hashes)))
    for th in rcga_tile_hashes:
        tile_hash_blob.extend(th)
    body = (
        bytes(bldg_buf)
        + bytes(zone_buf)
        + struct.pack("<I", len(str_buf))
        + bytes(str_buf)
        + bytes(tile_hash_blob)
        + struct.pack("<I", profile_count)
        + bytes(profile_buf)
        + struct.pack("<I", seg_ref_count)
        + bytes(seg_ref_buf)
        + struct.pack("<I", win_ovr_count)
        + bytes(win_ovr_buf)
        + struct.pack("<I", slab_count)
        + bytes(slab_buf)
    )
    digest = hashlib.sha256(body).digest()

    comp_body = zlib.compress(body, level=9)
    hdr = struct.pack(
        "<4sIIIIf32sII",
        b"RCGB",
        RCGB_VERSION,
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
class _RsgdTileGroundSampler:
    """Per-tile lazy collision-TIN elevation sampler for `ground_sion.rsgd` (RSGD v1)."""

    def __init__(self, rsgd_path: Path) -> None:
        self._raw: bytes | None = None
        self._dir: dict[tuple[int, int], tuple[int, int, int, int, int, int, int]] = {}
        self._cache: dict[tuple[int, int], tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray] | None] = {}
        if not rsgd_path.exists():
            return
        raw = rsgd_path.read_bytes()
        if len(raw) < 40 or raw[:4] != b"RSGD":
            return
        _, ver, tgrid, *_ = struct.unpack_from("<4sIIIIIII8s", raw, 0)
        if ver != 1 or tgrid != TILE_GRID:
            return
        self._raw = raw
        off = 40
        for tz in range(TILE_GRID):
            for tx in range(TILE_GRID):
                entry = struct.unpack_from("<7I", raw, off)
                off += 28
                if entry[1] > 0 and entry[6] >= 3:
                    self._dir[(tx, tz)] = entry

    @property
    def available(self) -> bool:
        return self._raw is not None

    def _get_tile(self, tx: int, tz: int):
        key = (tx, tz)
        if key in self._cache:
            return self._cache[key]
        entry = self._dir.get(key)
        if entry is None or self._raw is None:
            self._cache[key] = None
            return None
        po, cl, ul, rv, ri, cv, ci = entry
        pay = zlib.decompress(self._raw[po : po + cl])
        if len(pay) != ul:
            self._cache[key] = None
            return None
        ox = -HALF_EXTENT_M + tx * TILE_SIZE_M
        oz = -HALF_EXTENT_M + tz * TILE_SIZE_M
        coff = rv * 26 + ri * 4
        cloc = np.frombuffer(pay, dtype="<f4", count=cv * 3, offset=coff).reshape(cv, 3)
        cidx = np.frombuffer(pay, dtype="<u4", count=ci, offset=coff + cv * 12).reshape(-1, 3)
        px = cloc[:, 0].astype(np.float64) + ox
        py = cloc[:, 1].astype(np.float64)
        pz = cloc[:, 2].astype(np.float64) + oz
        v0x, v0y, v0z = px[cidx[:, 0]], py[cidx[:, 0]], pz[cidx[:, 0]]
        v1x, v1y, v1z = px[cidx[:, 1]], py[cidx[:, 1]], pz[cidx[:, 1]]
        v2x, v2y, v2z = px[cidx[:, 2]], py[cidx[:, 2]], pz[cidx[:, 2]]
        e0x, e0z = v1x - v0x, v1z - v0z
        e1x, e1z = v2x - v0x, v2z - v0z
        den = e0x * e1z - e0z * e1x
        # Full 3D cross product to exclude vertical retaining/canal walls (require ny >= 0.35)
        e0y = v1y - v0y
        e1y = v2y - v0y
        cx_n = e0y * e1z - e0z * e1y
        cy_n = e0z * e1x - e0x * e1z
        cz_n = e0x * e1y - e0y * e1x
        nlen = np.sqrt(cx_n * cx_n + cy_n * cy_n + cz_n * cz_n)
        ok = (np.abs(den) > 1e-8) & (nlen > 1e-6) & (np.abs(cy_n) / np.maximum(1e-9, nlen) >= 0.35)
        if not np.any(ok):
            self._cache[key] = None
            return None
        data = (
            v0x[ok], v0y[ok], v0z[ok],
            e0y[ok], e1y[ok],
            e0x[ok], e0z[ok], e1x[ok], e1z[ok], 1.0 / den[ok],
        )
        self._cache[key] = data
        return data

    def sample_min_y(self, xs: np.ndarray, zs: np.ndarray) -> float | None:
        if self._raw is None or len(xs) == 0:
            return None
        txs = np.clip(np.floor((xs + HALF_EXTENT_M) / TILE_SIZE_M).astype(np.int32), 0, TILE_GRID - 1)
        tzs = np.clip(np.floor((zs + HALF_EXTENT_M) / TILE_SIZE_M).astype(np.int32), 0, TILE_GRID - 1)
        min_y: float | None = None
        for tx, tz in set(zip(txs.tolist(), tzs.tolist())):
            td = self._get_tile(tx, tz)
            if td is None:
                continue
            v0x, v0y, v0z, dy1, dy2, e0x, e0z, e1x, e1z, inv_d = td
            mask_t = (txs == tx) & (tzs == tz)
            qxs = xs[mask_t]
            qzs = zs[mask_t]
            qx0, qx1 = float(qxs.min()) - 0.1, float(qxs.max()) + 0.1
            qz0, qz1 = float(qzs.min()) - 0.1, float(qzs.max()) + 0.1
            v1x = v0x + e0x
            v2x = v0x + e1x
            v1z = v0z + e0z
            v2z = v0z + e1z
            cand = (
                (np.maximum(np.maximum(v0x, v1x), v2x) >= qx0)
                & (np.minimum(np.minimum(v0x, v1x), v2x) <= qx1)
                & (np.maximum(np.maximum(v0z, v1z), v2z) >= qz0)
                & (np.minimum(np.minimum(v0z, v1z), v2z) <= qz1)
            )
            if not np.any(cand):
                continue
            cv0x, cv0y, cv0z = v0x[cand], v0y[cand], v0z[cand]
            cdy1, cdy2 = dy1[cand], dy2[cand]
            ce0x, ce0z, ce1x, ce1z, cinvd = e0x[cand], e0z[cand], e1x[cand], e1z[cand], inv_d[cand]
            dx = qxs[:, None] - cv0x[None, :]
            dz = qzs[:, None] - cv0z[None, :]
            uu = (dx * ce1z[None, :] - dz * ce1x[None, :]) * cinvd[None, :]
            vv = (ce0x[None, :] * dz - ce0z[None, :] * dx) * cinvd[None, :]
            ins = (uu >= -1e-3) & (vv >= -1e-3) & (uu + vv <= 1.001)
            if np.any(ins):
                ys = np.where(ins, cv0y[None, :] + uu * cdy1[None, :] + vv * cdy2[None, :], -1e9)
                pt_top_y = ys.max(axis=1)
                hit_pts = pt_top_y > -1e8
                if np.any(hit_pts):
                    loc_min = float(np.min(pt_top_y[hit_pts]))
                    if min_y is None or loc_min < min_y:
                        min_y = loc_min
        return min_y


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


def _count_acute_wall_needles(poly: Polygon | MultiPolygon) -> int:
    """
    Count convex exterior vertices on ZONE_PLINTH top polygons where:
      - both adjacent edges > 1.5m,
      - interior corner angle < 16 deg, and
      - perpendicular distance from opposite edge at 2.0m back from tip < 0.40m.
    """
    geoms = list(poly.geoms) if hasattr(poly, "geoms") else [poly]
    needles = 0
    for g in geoms:
        if not isinstance(g, Polygon) or g.is_empty or g.area < 0.5:
            continue
        ccw = shapely.geometry.polygon.orient(g, sign=1.0)
        raw = list(ccw.exterior.coords[:-1])
        pts: list[tuple[float, float]] = []
        for p in raw:
            if not pts or math.hypot(p[0] - pts[-1][0], p[1] - pts[-1][1]) >= 0.05:
                pts.append((float(p[0]), float(p[1])))
        while len(pts) > 3 and math.hypot(pts[0][0] - pts[-1][0], pts[0][1] - pts[-1][1]) < 0.05:
            pts.pop()
        n = len(pts)
        if n < 3:
            continue
        for i in range(n):
            px, py = pts[i - 1]
            vx, vy = pts[i]
            nx, ny = pts[(i + 1) % n]
            e1x, e1y = px - vx, py - vy
            e2x, e2y = nx - vx, ny - vy
            l1 = math.hypot(e1x, e1y)
            l2 = math.hypot(e2x, e2y)
            if l1 <= 1.5 or l2 <= 1.5:
                continue
            cross = (vx - px) * (ny - vy) - (vy - py) * (nx - vx)
            if cross <= 1e-6:
                continue
            cos_a = max(-1.0, min(1.0, (e1x * e2x + e1y * e2y) / (l1 * l2)))
            ang = math.acos(cos_a)
            if math.degrees(ang) < 16.0:
                perp_dist = min(2.0, l1, l2) * math.sin(ang)
                if perp_dist < 0.40:
                    needles += 1
    return needles


def verify_rcga_outputs(sion_dir, raw_max_y_by_bid: dict[int, float] | None = None) -> dict[str, int | float | str]:
    """
    Mechanically verify ALL buildings in buildings_cga.bin + tiles/city_*.rcga:
      - SHA-256 integrity of buildings_cga.bin body
      - open_boundary_edges == 0, non_manifold_edges == 0, degenerate_tris == 0 (RCGA)
      - support_dag_cycles == 0 & 100% ground reachability
      - grounding: plinth.bmin.y <= min_terrain_under_plinth - 3.90m (0 floating plinths)
      - FloorSlab non-overhang: every FloorSlab XZ lies strictly inside Zone 0 Plinth footprint
      - tx, tz match final building bounds midpoint
      - single city_*.rcga tile <= 2 MiB
      - total city_*.rcga <= 160 MiB
      - total assets/maps/sion <= 320 MiB
      - 0 obsolete city_lod2_*.glb files
    """
    if raw_max_y_by_bid is None:
        meta_path = sion_dir / "metadata.json"
        if meta_path.exists():
            try:
                import json
                meta_obj = json.loads(meta_path.read_text(encoding="utf-8"))
                b64_roofs = meta_obj.get("cgaRawRoofYB64")
                if b64_roofs:
                    arr = np.frombuffer(zlib.decompress(base64.b64decode(b64_roofs)), dtype="<f4")
                    raw_max_y_by_bid = {i: float(arr[i]) for i in range(len(arr)) if np.isfinite(arr[i])}
            except Exception:
                raw_max_y_by_bid = None

    cga_bin = sion_dir / "buildings_cga.bin"
    if not cga_bin.exists():
        raise RuntimeError(f"Missing {cga_bin}")
    raw = cga_bin.read_bytes()
    if len(raw) < 64 or raw[:4] != b"RCGB":
        raise RuntimeError("Invalid RCGB header")
    magic, ver, bldg_cnt, total_zones, tile_grid, tile_size_m, digest, flags, uncomp_len = struct.unpack_from("<4sIIIIf32sII", raw, 0)
    if ver != RCGB_VERSION:
        raise RuntimeError(f"Unsupported RCGB version {ver} (expected {RCGB_VERSION})")
    body = zlib.decompress(raw[64:]) if (flags & 1) else raw[64:]
    if len(body) != uncomp_len:
        raise RuntimeError("RCGB uncompressed length mismatch")
    if hashlib.sha256(body).digest() != digest:
        raise RuntimeError("RCGB body SHA-256 digest mismatch")

    bldg_recs_end = bldg_cnt * 64
    zone_recs_end = bldg_recs_end + total_zones * 44
    str_len = struct.unpack_from("<I", body, zone_recs_end)[0]
    str_bytes = body[zone_recs_end + 4 : zone_recs_end + 4 + str_len]
    c_off = zone_recs_end + 4 + str_len
    tile_hash_cnt = struct.unpack_from("<I", body, c_off)[0]
    c_off += 4 + tile_hash_cnt * 32

    # Parse & validate RCGB v2 Constructive Grammar section
    profile_cnt = struct.unpack_from("<I", body, c_off)[0]
    c_off += 4
    constructive_invalid_profiles = 0
    for _ in range(profile_cnt):
        ax, az, bx, bz, umin_d, umax_d, w_thick, cmin_id, cmax_id, p_cols, s_fl = struct.unpack_from("<7fHHBB", body, c_off)
        c_off += 34
        if (
            not all(math.isfinite(v) for v in (ax, az, bx, bz, umin_d, umax_d, w_thick))
            or w_thick < 0.15
            or math.hypot(bx - ax, bz - az) < 0.4
        ):
            constructive_invalid_profiles += 1

    seg_ref_cnt = struct.unpack_from("<I", body, c_off)[0]
    c_off += 4
    constructive_invalid_segs = 0
    seg_ref_pairs: list[tuple[int, int]] = []
    for _ in range(seg_ref_cnt):
        s_bid, s_zi, s_si, s_pidx, s_widx, s_fl, s_yb, s_yt = struct.unpack_from("<HBBIBB2f", body, c_off)
        c_off += 18
        if (
            s_bid >= bldg_cnt
            or s_pidx >= profile_cnt
            or not (math.isfinite(s_yb) and math.isfinite(s_yt) and s_yt > s_yb)
        ):
            constructive_invalid_segs += 1
        else:
            seg_ref_pairs.append((int(s_bid), int(s_zi)))

    win_ovr_cnt = struct.unpack_from("<I", body, c_off)[0]
    c_off += 4
    constructive_invalid_wins = 0
    for _ in range(win_ovr_cnt):
        w_bid, w_zi, w_si, w_cnt, w_sh, w_fl, w_w, w_h, w_sill, w_lintel = struct.unpack_from("<HBBBBH4f", body, c_off)
        c_off += 24
        if w_bid >= bldg_cnt or w_cnt == 0 or w_w <= 0.1 or w_h <= 0.1:
            constructive_invalid_wins += 1

    slab_cnt = struct.unpack_from("<I", body, c_off)[0]
    c_off += 4
    constructive_invalid_slabs = 0
    slab_ref_pairs: list[tuple[int, int]] = []
    for _ in range(slab_cnt):
        sl_bid, sl_zi, sl_qc, sl_th, q0, q1, q2, q3 = struct.unpack_from("<HBBf4Q", body, c_off)
        c_off += 40
        if sl_bid >= bldg_cnt or sl_th < 0.05 or (q0 | q1 | q2 | q3) == 0:
            constructive_invalid_slabs += 1
        else:
            slab_ref_pairs.append((int(sl_bid), int(sl_zi)))
    if c_off != len(body):
        raise RuntimeError(f"RCGB v2 trailing byte mismatch: parsed={c_off} != len={len(body)}")

    # Parse buildings & zones
    buildings_meta = []
    bldg_names: list[str] = []
    for i in range(bldg_cnt):
        rec = struct.unpack_from("<HBBBBBBII3f3fffQIHH", body, i * 64)
        buildings_meta.append(rec)
        name_off, name_len = int(rec[18]), int(rec[19])
        if name_off != 0xFFFFFFFF and name_len > 0:
            bldg_names.append(str_bytes[name_off : name_off + name_len].decode("utf-8", "replace"))
        else:
            bldg_names.append("")

    for s_bid, s_zi in seg_ref_pairs:
        if s_zi >= buildings_meta[s_bid][6]:
            constructive_invalid_segs += 1
    for sl_bid, sl_zi in slab_ref_pairs:
        if sl_zi >= buildings_meta[sl_bid][6]:
            constructive_invalid_slabs += 1

    zones_meta = []
    for z_i in range(total_zones):
        zrec = struct.unpack_from("<QBBBBff3f3f", body, bldg_recs_end + z_i * 44)
        zones_meta.append(zrec)

    # Check DAG cycles, ground reachability, LocalSlot <= 255, and tx/tz alignment across all buildings
    dag_cycles = 0
    ground_unreachable = 0
    tile_drift_count = 0
    slot_overflows = 0
    tile_bldg_ids: dict[tuple[int, int], list[int]] = defaultdict(list)

    for rec in buildings_meta:
        bid, tx, tz, slot, micro, arch, z_cnt, first_z, egid = rec[:9]
        if slot > 255:
            slot_overflows += 1
        bmin_x, bmin_y, bmin_z, bmax_x, bmax_y, bmax_z = rec[9:15]
        cx = 0.5 * (bmin_x + bmax_x)
        cz = 0.5 * (bmin_z + bmax_z)
        exp_tx = max(0, min(TILE_GRID - 1, int(math.floor((cx + HALF_EXTENT_M) / TILE_SIZE_M))))
        exp_tz = max(0, min(TILE_GRID - 1, int(math.floor((cz + HALF_EXTENT_M) / TILE_SIZE_M))))
        if tx != exp_tx or tz != exp_tz:
            tile_drift_count += 1

        tile_bldg_ids[(tx, tz)].append(bid)
        if z_cnt < 0 or z_cnt > MAX_ZONES_PER_BUILDING:
            raise RuntimeError(f"Building {bid} invalid zoneCount={z_cnt}")
        if z_cnt == 0:
            continue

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

    rsgd_sampler_verify = _RsgdTileGroundSampler(sion_dir / "ground_sion.rsgd")
    hm = None if rsgd_sampler_verify.available else _load_heightmap_u16z_for_verify(sion_dir / "heightmap_05m.u16z")

    # Verify every RCGA tile mesh slice + Grounding + FloorSlab non-overhang + Roof Closure + Anti-Cave-In
    tiles_dir = sion_dir / "tiles"
    rcga_files = sorted(tiles_dir.glob("city_[0-9]*_[0-9]*.rcga"))
    stale_lod2_files = sorted(tiles_dir.glob("city_lod2_*_*.glb"))

    open_edges_total = 0
    non_manifold_total = 0
    degenerate_total = 0
    grounding_violations = 0
    floorslab_overhangs = 0
    floorslab_outside_wallbay = 0
    floorslab_containment_violations = 0
    open_perimeter_gaps = 0
    wallbay_pancakes = 0
    roof_overshoot_violations = 0
    roof_containment_violations = 0
    roof_containment_bids: list[int] = []
    roof_spike_fin_violations = 0
    roof_spike_fin_bids: list[int] = []
    floating_roof_components = 0
    floating_roof_bids: list[int] = []
    missing_roof_coverage_violations = 0
    missing_roof_coverage_bids: list[int] = []
    caved_in_roof_violations = 0
    caved_in_roof_bids: list[int] = []
    acute_wall_needles = 0
    acute_needle_bids: list[int] = []
    valere_corridor_violations = 0
    valere_probe_ray_2d = LineString([(192.4, -264.0), (183.33, -255.30)])
    min_wallbay_height = float("inf")
    verified_buildings = 0
    total_render_tris = 0
    total_col_tris = 0
    max_rcga_tile_bytes = 0
    oversized_rcga_tiles: list[tuple[str, int]] = []

    for rpath in rcga_files:
        rdata = rpath.read_bytes()
        tile_bytes = len(rdata)
        if tile_bytes > max_rcga_tile_bytes:
            max_rcga_tile_bytes = tile_bytes
        if tile_bytes > MAX_SINGLE_TILE_RCGA_BYTES:
            oversized_rcga_tiles.append((rpath.name, tile_bytes))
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
            plinth_max_y = 0.0
            plinth_top_polys: list[Polygon] = []
            plinth_union_poly: Polygon | MultiPolygon | None = None
            wall_top_polys: list[Polygon] = []
            wall_boxes_xz: list[tuple[float, float, float, float]] = []
            slab_boxes_xz: list[tuple[float, float, float, float]] = []
            roof_bmax_ys: list[float] = []
            roof_zone_stats: list[tuple[int, float, float, float, float, float, Polygon | MultiPolygon | None]] = []
            verify_non_roof_groups: list[tuple[np.ndarray, np.ndarray, np.ndarray]] = []
            verify_roof_zone_tris: list[tuple[int, np.ndarray]] = []
            verify_floor_slabs: list[tuple[int, float, Polygon | MultiPolygon]] = []
            verify_roof_up_polys: list[tuple[float, float, Polygon | MultiPolygon, np.ndarray]] = []
            has_any_wallbay = False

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
                z_flags = zones_meta[first_z + zi][3]
                is_elevated_or_deck = (z_flags & (ZONE_FLAG_OVERPASS_DECK | ZONE_FLAG_ELEVATED_SPAN)) != 0
                c_pos = origin[None, :] + cv_arr.astype(np.float64) * scale[None, :]
                if z_kind in (ZONE_PLINTH, ZONE_WALL_BAY, ZONE_FLOOR_SLAB, ZONE_INTERIOR_CORE) and ci_cnt >= 3:
                    ct_v = c_pos[ci_arr.reshape(-1, 3)]
                    verify_non_roof_groups.append((ct_v, c_pos.min(axis=0), c_pos.max(axis=0)))
                elif z_kind == ZONE_ROOF_SEGMENT and not is_elevated_or_deck and ri_cnt >= 3:
                    r_pos_v = origin[None, :] + rv_arr.astype(np.float64) * scale[None, :]
                    verify_roof_zone_tris.append((zi, r_pos_v[ri_arr.reshape(-1, 3)]))
                if zi == 0 and z_kind == ZONE_PLINTH:
                    plinth_verts_xz = c_pos[:, [0, 2]]
                    plinth_min_y = float(c_pos[:, 1].min())
                    plinth_max_y = float(c_pos[:, 1].max())
                    if len(plinth_verts_xz) > 0:
                        if rsgd_sampler_verify.available:
                            t_min_rsgd = rsgd_sampler_verify.sample_min_y(plinth_verts_xz[:, 0], plinth_verts_xz[:, 1])
                            if t_min_rsgd is not None and plinth_min_y > t_min_rsgd - 3.90:
                                grounding_violations += 1
                        elif hm is not None:
                            t_vals = _sample_hm_verify(hm, plinth_verts_xz[:, 0], plinth_verts_xz[:, 1])
                            if plinth_min_y > float(np.min(t_vals)) - 3.90:
                                grounding_violations += 1
                    tri_p = c_pos[ci_arr.reshape(-1, 3)]
                    cr = np.cross(tri_p[:, 1] - tri_p[:, 0], tri_p[:, 2] - tri_p[:, 0])
                    ny_u = cr[:, 1] / np.maximum(1e-9, np.linalg.norm(cr, axis=1))
                    up_tris = tri_p[ny_u > 0.7]
                    plinth_base_top_y = float(up_tris[:, :, 1].min()) if len(up_tris) > 0 else plinth_max_y
                    for t3 in up_tris:
                        tp = Polygon(t3[:, [0, 2]])
                        if tp.is_valid and tp.area > 1e-4:
                            plinth_top_polys.append(tp)
                            if float(t3[:, 1].min()) > plinth_base_top_y + 0.08:
                                wall_top_polys.append(tp)
                                b_tp = tp.bounds
                                wall_boxes_xz.append((float(b_tp[0]), float(b_tp[1]), float(b_tp[2]), float(b_tp[3])))
                    if plinth_top_polys:
                        plinth_union_poly = unary_union(plinth_top_polys)
                        n_needles = _count_acute_wall_needles(plinth_union_poly)
                        if n_needles > 0:
                            acute_wall_needles += n_needles
                            acute_needle_bids.append(int(bid))
                elif z_kind == ZONE_WALL_BAY:
                    has_any_wallbay = True
                    wb_min_y = float(c_pos[:, 1].min())
                    wb_h = float(c_pos[:, 1].max() - wb_min_y)
                    if wb_h < min_wallbay_height:
                        min_wallbay_height = wb_h
                    if wb_h < 0.35:
                        wallbay_pancakes += 1
                    # Cut 18b-1 guard: newly added Valere (BID=451, zi > 13) NE spur walls must clear
                    # ValereWallBreachTests probe ray (192.4, -264.0) -> (183.33, -255.30) by >= 0.50m
                    if bid == 451 and zi > 13 and float(c_pos[:, 0].max()) > 170.0 and float(c_pos[:, 2].min()) < -250.0:
                        tri_p_v = c_pos[ci_arr.reshape(-1, 3)]
                        for tv in tri_p_v:
                            if float(tv[:, 1].max()) >= 112.0 and float(tv[:, 1].min()) <= 122.0:
                                tpoly = Polygon([(float(tv[0, 0]), float(tv[0, 2])), (float(tv[1, 0]), float(tv[1, 2])), (float(tv[2, 0]), float(tv[2, 2]))])
                                if tpoly.is_valid and tpoly.area > 1e-4 and float(tpoly.distance(valere_probe_ray_2d)) < 0.50:
                                    valere_corridor_violations += 1
                                    break
                    if not is_elevated_or_deck:
                        wall_boxes_xz.append((
                            float(c_pos[:, 0].min()), float(c_pos[:, 2].min()),
                            float(c_pos[:, 0].max()), float(c_pos[:, 2].max()),
                        ))
                        if wb_min_y <= plinth_max_y + 0.50:
                            tri_p = c_pos[ci_arr.reshape(-1, 3)]
                            cr = np.cross(tri_p[:, 1] - tri_p[:, 0], tri_p[:, 2] - tri_p[:, 0])
                            ny_u = cr[:, 1] / np.maximum(1e-9, np.linalg.norm(cr, axis=1))
                            for t2 in tri_p[ny_u > 0.7][:, :, [0, 2]]:
                                tp = Polygon(t2)
                                if tp.is_valid and tp.area > 1e-4:
                                    wall_top_polys.append(tp)
                elif z_kind == ZONE_ROOF_SEGMENT:
                    r_pos = origin[None, :] + rv_arr.astype(np.float64) * scale[None, :]
                    roof_bmax_ys.append(max(float(c_pos[:, 1].max()), float(r_pos[:, 1].max())))
                    if ri_cnt >= 3:
                        tris_r = r_pos[ri_arr.reshape(-1, 3)]
                        cr_r = np.cross(tris_r[:, 1] - tris_r[:, 0], tris_r[:, 2] - tris_r[:, 0])
                        lens_r = np.linalg.norm(cr_r, axis=1)
                        ny_r = cr_r[:, 1] / np.maximum(1e-9, lens_r)
                        up_a_r = float(np.sum(0.5 * lens_r[ny_r > 0.25]))
                        vert_a_r = float(np.sum(0.5 * lens_r[np.abs(ny_r) < 0.20]))
                        tpolys_r = []
                        for tr in tris_r:
                            tp_r = Polygon(tr[:, [0, 2]])
                            if tp_r.is_valid and tp_r.area > 1e-4:
                                tpolys_r.append(tp_r)
                        ru_r = unary_union(tpolys_r) if tpolys_r else None
                        ry_min = float(r_pos[:, 1].min())
                        ry_max = float(r_pos[:, 1].max())
                        roof_zone_stats.append((zi, ry_min, ry_max, ry_max - ry_min, up_a_r, vert_a_r, ru_r))
                        if not is_elevated_or_deck:
                            up_r_tris = tris_r[(lens_r > 1e-6) & (ny_r > 0.15)]
                            if len(up_r_tris) > 0:
                                up_r_polys = [Polygon(tr[:, [0, 2]]) for tr in up_r_tris]
                                up_r_polys = [p for p in up_r_polys if p.is_valid and p.area > 1e-4]
                                if up_r_polys:
                                    verify_roof_up_polys.append((
                                        float(up_r_tris[:, :, 1].min()),
                                        float(up_r_tris[:, :, 1].max()),
                                        unary_union(up_r_polys),
                                        up_r_tris,
                                    ))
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
                        up_slab_tris = tri_p[ny_u > 0.7]
                        slab_tris_2d = [Polygon(t2) for t2 in up_slab_tris[:, :, [0, 2]]]
                        slab_tris_2d = [tp for tp in slab_tris_2d if tp.is_valid and tp.area > 1e-4]
                        if slab_tris_2d:
                            slab_poly = unary_union(slab_tris_2d)
                            verify_floor_slabs.append((zi, float(up_slab_tris[:, :, 1].max()), slab_poly))
                            if slab_poly.area > plinth_union_poly.area * 1.02 or not plinth_union_poly.buffer(0.20).contains(slab_poly):
                                floorslab_containment_violations += 1

            if wall_boxes_xz and slab_boxes_xz:
                wx0 = min(b[0] for b in wall_boxes_xz)
                wz0 = min(b[1] for b in wall_boxes_xz)
                wx1 = max(b[2] for b in wall_boxes_xz)
                wz1 = max(b[3] for b in wall_boxes_xz)
                if any(sx0 < wx0 - 1.0 or sx1 > wx1 + 1.0 or sz0 < wz0 - 1.0 or sz1 > wz1 + 1.0 for sx0, sz0, sx1, sz1 in slab_boxes_xz):
                    floorslab_outside_wallbay += 1

            b_name_cur = bldg_names[bid] if bid < len(bldg_names) else ""
            is_open_pier_struct = any(
                k in b_name_cur for k in ("Pont de Chandoline", "Stade", "SBB Catenary", "Mur en pierres")
            ) or (bid < len(buildings_meta) and buildings_meta[bid][4] == MICRO_CIVIC and not slab_boxes_xz and len(wall_boxes_xz) >= 6)
            if has_any_wallbay and plinth_top_polys and wall_top_polys and not is_open_pier_struct:
                pu = plinth_union_poly if plinth_union_poly is not None else unary_union(plinth_top_polys)
                primary_plinth = max(pu.geoms, key=lambda g: g.area) if hasattr(pu, "geoms") else pu
                wu = unary_union(wall_top_polys).buffer(0.30)
                if float(primary_plinth.exterior.difference(wu).length) > 0.50:
                    open_perimeter_gaps += 1

            if raw_max_y_by_bid is not None and bid in raw_max_y_by_bid and roof_bmax_ys:
                if max(roof_bmax_ys) > raw_max_y_by_bid[bid] + 0.75:
                    roof_overshoot_violations += 1

            # Whole-city 2D XZ roof containment check against plinth_union_poly.buffer(0.65)
            if plinth_union_poly is not None and roof_zone_stats:
                pu_065 = plinth_union_poly.buffer(0.65)
                all_roof_polys = [r[6] for r in roof_zone_stats if r[6] is not None]
                if all_roof_polys:
                    roof_diff = unary_union(all_roof_polys).difference(pu_065)
                    if not roof_diff.is_empty and float(roof_diff.area) > 0.05:
                        roof_containment_violations += 1
                        roof_containment_bids.append(int(bid))

            # Per-component floating-roof seating audit across all buildings (splits packed multi-wing RoofSegment zones)
            if verify_roof_zone_tris and verify_non_roof_groups:
                is_hero_monument = (
                    (bid < len(buildings_meta) and buildings_meta[bid][4] == MICRO_FORTRESS)
                    or any(k in b_name_cur for k in ("Valère", "Tourbillon", "Cathédrale", "Majorie", "Stade"))
                )
                if not is_hero_monument:
                    bad_fc = _find_unsupported_roof_comp_tri_groups(
                        verify_non_roof_groups, verify_roof_zone_tris,
                        y_tol=0.60, xz_pad=0.55, flat_y_tol=0.35,
                    )
                    if bad_fc:
                        floating_roof_components += len(bad_fc)
                        floating_roof_bids.append(int(bid))

            # Whole-city roof coverage & anti-cave-in gates (excluding named landmarks / fortresses / open piers)
            is_named_or_fortress = bool(b_name_cur) or (bid < len(buildings_meta) and buildings_meta[bid][4] == MICRO_FORTRESS) or is_open_pier_struct
            if verify_floor_slabs and not is_named_or_fortress:
                verify_floor_slabs.sort(key=lambda item: item[1], reverse=True)
                # Gate 1: missing_roof_coverage_violations (uncovered exposed FloorSlab area >= 4.0 m^2)
                cov_by_higher_s = Polygon()
                uncov_slab_total = 0.0
                for _szi, sy_top, sp_poly in verify_floor_slabs:
                    exp_s = sp_poly if cov_by_higher_s.is_empty else sp_poly.difference(cov_by_higher_s.buffer(0.15))
                    if not exp_s.is_empty:
                        valid_rp = [rp for _rmin, rmax, rp, _rt in verify_roof_up_polys if rmax >= sy_top - 0.35]
                        if valid_rp:
                            ru_s = unary_union(valid_rp).buffer(0.15)
                            uncov_slab_total += float(exp_s.difference(ru_s).area)
                        else:
                            uncov_slab_total += float(exp_s.area)
                    cov_by_higher_s = sp_poly if cov_by_higher_s.is_empty else unary_union([cov_by_higher_s, sp_poly])
                if uncov_slab_total >= 4.0:
                    missing_roof_coverage_violations += 1
                    missing_roof_coverage_bids.append(int(bid))

                # Gate 2: caved_in_roof_violations (exact per-point check: centroid or interior vertex > 0.35 m below FloorSlab directly underneath it)
                if verify_roof_up_polys:
                    bldg_caved = False
                    for _rmin, _rmax, _rp, up_rt in verify_roof_up_polys:
                        plunge_v, _, _, _, _ = _check_upward_tris_cave_in(up_rt, verify_floor_slabs, tol_m=0.35, vert_inset_m=0.08)
                        if np.any(plunge_v):
                            bldg_caved = True
                            break
                    if bldg_caved:
                        caved_in_roof_violations += 1
                        caved_in_roof_bids.append(int(bid))

            # Whole-city roof spike / vertical-fin check
            if roof_zone_stats and not b_name_cur and bid < len(buildings_meta) and buildings_meta[bid][4] != MICRO_FORTRESS:
                max_ys_r = [r[2] for r in roof_zone_stats]
                for idx_r, (_rzi, _ry0, _ry1, r_dy, r_up_a, r_vert_a, r_ru) in enumerate(roof_zone_stats):
                    if r_ru is None or r_ru.is_empty:
                        continue
                    r_area = float(r_ru.area)
                    r_perim = float(r_ru.length)
                    w_eff_r = 2.0 * r_area / max(1e-6, r_perim)
                    nbr_max_r = max([max_ys_r[j] for j in range(len(roof_zone_stats)) if j != idx_r], default=_ry1)
                    if (
                        (r_dy > 3.0 and r_area < 8.5 and r_vert_a > 3.0 * max(0.5, r_up_a))
                        or (r_dy > 3.5 and w_eff_r < 0.70 and r_area < 12.0)
                        or (len(roof_zone_stats) > 1 and _ry1 > nbr_max_r + 2.0 and w_eff_r < 1.25 and r_dy > 2.5)
                    ):
                        roof_spike_fin_violations += 1
                        roof_spike_fin_bids.append(int(bid))
                        break

    rcga_bytes = sum(p.stat().st_size for p in rcga_files)
    cga_bin_bytes = cga_bin.stat().st_size
    total_sion_bytes = sum(
        p.stat().st_size
        for p in sion_dir.rglob("*")
        if p.is_file() and not (p.suffix == ".clod" and p.name != "city_kit.clod")
    )

    stats = {
        "buildings": bldg_cnt,
        "verified_buildings": verified_buildings,
        "zones": total_zones,
        "rcga_tiles": len(rcga_files),
        "stale_lod2_tiles": len(stale_lod2_files),
        "render_tris": total_render_tris,
        "col_tris": total_col_tris,
        "open_boundary_edges": open_edges_total,
        "non_manifold_edges": non_manifold_total,
        "degenerate_tris": degenerate_total,
        "grounding_violations": grounding_violations,
        "floorslab_overhangs": floorslab_overhangs,
        "floorslab_outside_wallbay": floorslab_outside_wallbay,
        "floorslab_containment_violations": floorslab_containment_violations,
        "open_perimeter_gaps": open_perimeter_gaps,
        "wallbay_pancakes": wallbay_pancakes,
        "roof_overshoot_violations": roof_overshoot_violations,
        "roof_containment_violations": roof_containment_violations,
        "roof_spike_fin_violations": roof_spike_fin_violations,
        "floating_roof_components": floating_roof_components,
        "missing_roof_coverage_violations": missing_roof_coverage_violations,
        "caved_in_roof_violations": caved_in_roof_violations,
        "acute_wall_needles": acute_wall_needles,
        "valere_corridor_violations": valere_corridor_violations,
        "min_wallbay_height": round(min_wallbay_height, 4) if min_wallbay_height != float("inf") else 0.0,
        "tile_drift_count": tile_drift_count,
        "slot_overflows": slot_overflows,
        "support_dag_cycles": dag_cycles,
        "ground_unreachable": ground_unreachable,
        "rcga_bytes": rcga_bytes,
        "max_rcga_tile_bytes": max_rcga_tile_bytes,
        "cga_bin_bytes": cga_bin_bytes,
        "total_sion_bytes": total_sion_bytes,
        "constructive_profiles": profile_cnt,
        "constructive_seg_refs": seg_ref_cnt,
        "constructive_win_overrides": win_ovr_cnt,
        "constructive_slabs": slab_cnt,
        "fingerprint": digest.hex()[:16],
    }

    if verified_buildings != bldg_cnt:
        raise RuntimeError(f"Verified buildings mismatch: {verified_buildings} != {bldg_cnt}")
    if stale_lod2_files:
        raise RuntimeError(f"Obsolete city_lod2_*.glb files still present: {len(stale_lod2_files)}")
    if open_edges_total != 0 or non_manifold_total != 0 or degenerate_total != 0:
        raise RuntimeError(
            f"RCGA watertight audit FAILED: open={open_edges_total}, non_manifold={non_manifold_total}, deg={degenerate_total}"
        )
    if (
        grounding_violations != 0
        or floorslab_overhangs != 0
        or floorslab_outside_wallbay != 0
        or floorslab_containment_violations != 0
        or open_perimeter_gaps != 0
        or wallbay_pancakes != 0
        or roof_overshoot_violations != 0
        or roof_containment_violations != 0
        or roof_spike_fin_violations != 0
        or floating_roof_components != 0
        or missing_roof_coverage_violations != 0
        or caved_in_roof_violations != 0
        or acute_wall_needles != 0
        or valere_corridor_violations != 0
        or tile_drift_count != 0
        or slot_overflows != 0
    ):
        raise RuntimeError(
            f"Spatial audit FAILED: grounding={grounding_violations}, floorslab_overhang={floorslab_overhangs}, "
            f"floorslab_outside_wallbay={floorslab_outside_wallbay}, floorslab_containment={floorslab_containment_violations}, "
            f"open_perimeter_gaps={open_perimeter_gaps}, wallbay_pancakes={wallbay_pancakes}, "
            f"roof_overshoot={roof_overshoot_violations}, roof_containment={roof_containment_violations} (bids={roof_containment_bids[:12]}), "
            f"roof_spike_fins={roof_spike_fin_violations} (bids={roof_spike_fin_bids[:12]}), "
            f"floating_roof_components={floating_roof_components} (bids={floating_roof_bids[:12]}), "
            f"missing_roof_coverage={missing_roof_coverage_violations} (bids={missing_roof_coverage_bids[:12]}), "
            f"caved_in_roof={caved_in_roof_violations} (bids={caved_in_roof_bids[:12]}), "
            f"acute_wall_needles={acute_wall_needles} (bids={acute_needle_bids[:12]}), "
            f"valere_corridor={valere_corridor_violations}, tile_drift={tile_drift_count}, slot_overflows={slot_overflows}"
        )
    if dag_cycles != 0 or ground_unreachable != 0:
        raise RuntimeError(f"Support DAG audit FAILED: cycles={dag_cycles}, unreachable={ground_unreachable}")
    if (
        constructive_invalid_profiles != 0
        or constructive_invalid_segs != 0
        or constructive_invalid_wins != 0
        or constructive_invalid_slabs != 0
    ):
        raise RuntimeError(
            f"RCGB v2 constructive grammar audit FAILED: profiles={constructive_invalid_profiles}, "
            f"segs={constructive_invalid_segs}, wins={constructive_invalid_wins}, slabs={constructive_invalid_slabs}"
        )
    if oversized_rcga_tiles:
        sample = ", ".join(f"{name}={sz:,}B" for name, sz in oversized_rcga_tiles[:8])
        raise RuntimeError(
            f"{len(oversized_rcga_tiles)} RCGA tile(s) exceed {MAX_SINGLE_TILE_RCGA_BYTES // (1024 * 1024)} MiB "
            f"streaming ceiling ({MAX_SINGLE_TILE_RCGA_BYTES:,} bytes): {sample}"
        )
    if rcga_bytes > MAX_RCGA_BYTES:
        raise RuntimeError(
            f"Total city_*.rcga exceeds {MAX_RCGA_BYTES // (1024 * 1024)} MiB: "
            f"{rcga_bytes:,} bytes > {MAX_RCGA_BYTES:,}"
        )
    if total_sion_bytes > MAX_TOTAL_ASSETS_BYTES:
        raise RuntimeError(
            f"Total assets/maps/sion exceeds {MAX_TOTAL_ASSETS_BYTES // (1024 * 1024)} MiB: "
            f"{total_sion_bytes:,} bytes > {MAX_TOTAL_ASSETS_BYTES:,}"
        )

    # Guard against stale buildings_cga.bin shadowing declarative overrides/buildings/*.json
    repo_root = sion_dir.parent.parent.parent
    ov_dir = sion_dir / "overrides"
    if ov_dir.is_dir():
        import sion_overrides as _sov
        _sov.check_ground_overrides_disabled(repo_root)
        b_ov_files = sorted((ov_dir / "buildings").glob("*.json")) if (ov_dir / "buildings").is_dir() else []
        if b_ov_files:
            max_ov_m = max(p.stat().st_mtime for p in b_ov_files)
            if cga_bin.stat().st_mtime < max_ov_m:
                raise _sov.StaleOverrideCacheError(
                    f"STALE CACHE GUARD FAIL: {cga_bin} is older than overrides/buildings/*.json"
                )

    return stats
