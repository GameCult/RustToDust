"""Unit & synthetic smoke tests for Sion Brokkr kit budgets and WallBay render-omission."""

from __future__ import annotations

import hashlib
import math
import sys
import tempfile
import unittest
from pathlib import Path

import numpy as np

SION_TOOLS_DIR = Path(__file__).resolve().parent
if str(SION_TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(SION_TOOLS_DIR))

import bake_sion  # noqa: E402
import cga_builder  # noqa: E402


def _sample_lidar_over_poly(poly, y_fn, step: float = 0.25) -> np.ndarray:
    """Generate dense synthetic Class-6 LiDAR points inside a 2D shapely Polygon."""
    import shapely
    x0, z0, x1, z1 = poly.bounds
    xs = np.arange(x0 + 0.05, x1, step, dtype=np.float64)
    zs = np.arange(z0 + 0.05, z1, step, dtype=np.float64)
    gxx, gzz = np.meshgrid(xs, zs)
    rx, rz = gxx.ravel(), gzz.ravel()
    m = shapely.contains_xy(poly, rx, rz)
    rx, rz = rx[m], rz[m]
    ry = y_fn(rx, rz)
    return np.column_stack([rx, ry, rz]).astype(np.float32)


def _make_synthetic_box_building_inputs(
    cx: float,
    cz: float,
    half_x: float,
    half_z: float,
    y0: float,
    y_eave: float,
    y_ridge: float,
    center_e: float = 2594150.0,
    center_n: float = 1120050.0,
):
    """Build pure TLM-footprint + synthetic Class-6 LiDAR inputs (footprint_poly, pts_enz, lidar_c6_pts)."""
    from shapely.geometry import Polygon
    x0, x1 = cx - half_x, cx + half_x
    z0, z1 = cz - half_z, cz + half_z
    corners_xz = [(x0, z0), (x1, z0), (x1, z1), (x0, z1)]
    fp = Polygon(corners_xz)
    if abs(y_ridge - y_eave) < 0.05:
        y_fn = lambda rx, rz: np.full(len(rx), y_eave, dtype=np.float64)
    else:
        y_fn = lambda rx, rz: y_eave + (y_ridge - y_eave) * np.clip(1.0 - np.abs(rz - cz) / max(0.1, half_z), 0.0, 1.0)
    lidar_c6_pts = _sample_lidar_over_poly(fp.buffer(0.4, join_style="bevel"), y_fn, step=0.25)
    ext = np.asarray(fp.exterior.coords, dtype=np.float64)
    pts_enz = np.column_stack([
        center_e + ext[:, 0],
        center_n - ext[:, 1],
        np.full(len(ext), 500.0 + y0, dtype=np.float64),
    ])
    return fp, pts_enz, lidar_c6_pts


class TestSionBakerBudgetsAndKitWallBays(unittest.TestCase):
    def test_budget_constants(self) -> None:
        self.assertEqual(cga_builder.MAX_RCGA_AND_LOD2_BYTES, 160 * 1024 * 1024)
        self.assertEqual(cga_builder.MAX_TOTAL_ASSETS_BYTES, 320 * 1024 * 1024)
        self.assertEqual(cga_builder.MAX_SINGLE_TILE_RCGA_BYTES, 2 * 1024 * 1024)
        self.assertEqual(bake_sion.MAX_RCGA_AND_LOD2_BYTES, 160 * 1024 * 1024)
        self.assertEqual(bake_sion.MAX_TOTAL_ASSETS_BYTES, 320 * 1024 * 1024)
        self.assertEqual(bake_sion.MAX_SINGLE_TILE_RCGA_BYTES, 2 * 1024 * 1024)

    def test_kit_coverage_predicate(self) -> None:
        std_uuid = "{11111111-1111-1111-1111-111111111111}"
        for mz in (
            cga_builder.MICRO_OLD_TOWN,
            cga_builder.MICRO_CLAVAU,
            cga_builder.MICRO_VISSIGEN,
            cga_builder.MICRO_RONQUOZ,
            cga_builder.MICRO_SUBURBAN,
            cga_builder.MICRO_CIVIC,
            cga_builder.MICRO_MODERN_COMMERCIAL,
        ):
            self.assertTrue(cga_builder.is_kit_covered_wall_bay(mz, std_uuid, 1.65, 1.85))
            self.assertTrue(cga_builder.is_kit_covered_wall_bay(mz, std_uuid, 5.0, 3.1))

        # Fortress, FortressStone mat_class, hero landmarks, explicit hero flag, interior bays, and narrow/short slivers keep render_parts
        self.assertFalse(cga_builder.is_kit_covered_wall_bay(cga_builder.MICRO_FORTRESS, std_uuid, 5.0, 3.1))
        self.assertFalse(cga_builder.is_kit_covered_wall_bay(cga_builder.MICRO_OLD_TOWN, std_uuid, 5.0, 3.1, mat_class=cga_builder.MAT_CLASS_FORTRESS_STONE))
        for hero_uuid in cga_builder.HERO_LANDMARK_UUIDS:
            self.assertFalse(cga_builder.is_kit_covered_wall_bay(cga_builder.MICRO_OLD_TOWN, hero_uuid.lower(), 5.0, 3.1))
        self.assertFalse(cga_builder.is_kit_covered_wall_bay(cga_builder.MICRO_OLD_TOWN, std_uuid, 5.0, 3.1, is_hero=True))
        self.assertFalse(cga_builder.is_kit_covered_wall_bay(cga_builder.MICRO_OLD_TOWN, std_uuid, 5.0, 3.1, is_exterior=False))
        self.assertFalse(cga_builder.is_kit_covered_wall_bay(cga_builder.MICRO_OLD_TOWN, std_uuid, 1.64, 3.1))
        self.assertFalse(cga_builder.is_kit_covered_wall_bay(cga_builder.MICRO_OLD_TOWN, std_uuid, 5.0, 1.84))

    def test_wall_bay_geometry_omit_render_preserves_collision(self) -> None:
        pal = {
            "wall": cga_builder.PAL_CREPIS_OCHRE,
            "interior": cga_builder.PAL_INTERIOR_PLASTER,
            "trim": cga_builder.PAL_STONE_TRIM,
            "shutter": cga_builder.PAL_SHUTTER_GREEN,
        }
        sa = np.array([0.0, 0.0], dtype=np.float64)
        sb = np.array([5.0, 0.0], dtype=np.float64)
        win_meta: list = []

        r_omit, c_omit, hw_omit = cga_builder._build_wall_bay_geometry(
            sa, sb, 5.0, 2.0, 5.1, 0.45, pal, cga_builder.MICRO_OLD_TOWN,
            allow_details=True, out_win_meta=win_meta, omit_render=True,
        )
        self.assertEqual(len(r_omit[0]), 0)
        self.assertEqual(len(c_omit[0]), 12)
        self.assertFalse(hw_omit)
        self.assertEqual(win_meta, [])

        r_keep, c_keep, _ = cga_builder._build_wall_bay_geometry(
            sa, sb, 5.0, 2.0, 5.1, 0.45, pal, cga_builder.MICRO_FORTRESS,
            allow_details=False, omit_render=False,
        )
        self.assertEqual(len(r_keep[0]), 12)
        self.assertEqual(len(c_keep[0]), 12)

    def test_mixed_multi_edge_slivers_include_sub_1m_edges(self) -> None:
        from shapely.geometry import Polygon

        pal = {
            "wall": cga_builder.PAL_CREPIS_OCHRE,
            "interior": cga_builder.PAL_INTERIOR_PLASTER,
            "trim": cga_builder.PAL_STONE_TRIM,
            "shutter": cga_builder.PAL_SHUTTER_GREEN,
            "wall_class": cga_builder.MAT_CLASS_MASONRY,
        }
        std_uuid = "{44444444-4444-4444-4444-444444444444}"
        # Polygon with an orthogonal 0.75m (< 1.0m) end face and a 1.25m (1.0..1.59m) step
        fp = Polygon([
            (0.0, 0.0), (10.0, 0.0), (10.0, 6.0), (6.0, 6.0),
            (6.0, 3.0), (5.25, 3.0), (5.25, 6.0), (1.25, 6.0), (1.25, 4.0), (0.0, 4.0),
        ])
        # Multi-edge chain covering a 6.0m kit wall + 3.0m kit wall + 0.75m (< 1.0m) sliver + 3.0m kit wall
        chain_sub1m = [(10.0, 0.0), (10.0, 6.0), (6.0, 6.0), (6.0, 3.0), (5.25, 3.0), (5.25, 6.0)]
        kept: list[Polygon] = []
        c_parts = cga_builder._build_multi_edge_wall_bay_geometry(
            chain_sub1m, fp, 0.0, 3.1, 0.45, pal, out_kept_polys=kept,
        )
        segs = cga_builder._extract_segments_from_2d_polys(
            kept, fp, 0.0, 3.1, cga_builder.MICRO_OLD_TOWN, cga_builder.ARCH_RESIDENTIAL,
            cga_builder.MAT_CLASS_MASONRY, pal["wall"], is_multi_edge=True, total_wall_h=3.1,
        )
        # Verify _extract_segments_from_2d_polys keeps kit segments (>= 1.6m) and skips < 1.0m
        self.assertTrue(any(math.hypot(s.out_bx - s.out_ax, s.out_bz - s.out_az) >= 1.6 for s in segs))
        self.assertFalse(any(math.hypot(s.out_bx - s.out_ax, s.out_bz - s.out_az) < 0.99 for s in segs))

        r_parts = cga_builder._build_multi_edge_render_parts(
            chain_sub1m, segs, c_parts, 0.0, 3.1, 0.45, pal,
            cga_builder.MICRO_OLD_TOWN, std_uuid, is_hero=False,
        )
        # Sub-1m (0.75m) edge MUST still emit watertight render tris while kit walls are omitted
        self.assertGreater(len(r_parts[0]), 0)
        self.assertLess(len(r_parts[0]), len(c_parts[0]))
        qpos = np.round(r_parts[0].reshape(-1, 3) * 1000.0).astype(np.int64)
        idx = np.arange(len(qpos), dtype=np.int64)
        self.assertEqual(cga_builder.check_mesh_watertight(qpos, idx), (0, 0, 0))

        # Pure >= 1.6m multi-edge chain emits 0 render tris
        chain_all_kit = [(0.0, 4.0), (0.0, 0.0), (10.0, 0.0)]
        kept_k: list[Polygon] = []
        c_kit = cga_builder._build_multi_edge_wall_bay_geometry(
            chain_all_kit, fp, 0.0, 3.1, 0.45, pal, out_kept_polys=kept_k,
        )
        segs_k = cga_builder._extract_segments_from_2d_polys(
            kept_k, fp, 0.0, 3.1, cga_builder.MICRO_OLD_TOWN, cga_builder.ARCH_RESIDENTIAL,
            cga_builder.MAT_CLASS_MASONRY, pal["wall"], is_multi_edge=True, total_wall_h=3.1,
        )
        r_kit = cga_builder._build_multi_edge_render_parts(
            chain_all_kit, segs_k, c_kit, 0.0, 3.1, 0.45, pal,
            cga_builder.MICRO_OLD_TOWN, std_uuid, is_hero=False,
        )
        self.assertEqual(len(r_kit[0]), 0)

    def test_synthetic_building_and_verify_rcga_roundtrip(self) -> None:
        flat_terrain = lambda xs, zs: np.zeros(len(xs), dtype=np.float64)

        # 1. Standard Old Town building (all WallBays >= 1.6m x >= 1.8m) -> 0 WallBay render tris, full col_tris
        fp, pts_enz, lidar_c6 = _make_synthetic_box_building_inputs(
            cx=20.0, cz=-20.0, half_x=5.0, half_z=4.0, y0=0.0, y_eave=8.2, y_ridge=10.5
        )
        tx = int(math.floor((20.0 + cga_builder.HALF_EXTENT_M) / cga_builder.TILE_SIZE_M))
        tz = int(math.floor((-20.0 + cga_builder.HALF_EXTENT_M) / cga_builder.TILE_SIZE_M))
        std_bldg = cga_builder.build_cga_building(
            building_id=0, egid=1001, uuid="{22222222-2222-2222-2222-222222222222}",
            name="Maison Test", objektart="Gebaeude Einzelhaus",
            pts_enz=pts_enz, footprint_poly=fp,
            sample_terrain_fn=flat_terrain, tx=tx, tz=tz, local_slot=0,
            lidar_c6_pts=lidar_c6,
        )
        self.assertNotEqual(std_bldg.micro_zone, cga_builder.MICRO_FORTRESS)
        self.assertGreater(len(std_bldg.constructive_segments), 0)

        wall_zones = [z for z in std_bldg.zones if z.zone_kind == cga_builder.ZONE_WALL_BAY]
        struct_zones = [
            z for z in std_bldg.zones
            if z.zone_kind in (
                cga_builder.ZONE_PLINTH,
                cga_builder.ZONE_FLOOR_SLAB,
                cga_builder.ZONE_INTERIOR_CORE,
                cga_builder.ZONE_ROOF_SEGMENT,
            )
        ]
        self.assertGreater(len(wall_zones), 0)
        self.assertGreaterEqual(len(struct_zones), 4)
        for wz in wall_zones:
            self.assertEqual(len(wz.render_tris), 0, "kit-covered WallBay should omit flat render tris")
            self.assertGreater(len(wz.col_tris), 0, "kit-covered WallBay must preserve col_tris")
        for sz in struct_zones:
            self.assertGreater(len(sz.render_tris), 0, f"structural zone {sz.zone_kind} must keep render_tris")
            self.assertGreater(len(sz.col_tris), 0)

        # 2. Hero landmark (Hotel de Ville) keeps WallBay render_tris
        hero_bldg = cga_builder.build_cga_building(
            building_id=1, egid=1002, uuid=cga_builder.UUID_HOTEL_DE_VILLE,
            name="Hôtel de Ville", objektart="Gebaeude Einzelhaus",
            pts_enz=pts_enz, footprint_poly=fp,
            sample_terrain_fn=flat_terrain, tx=tx, tz=tz, local_slot=1,
            lidar_c6_pts=lidar_c6,
        )
        hero_walls = [z for z in hero_bldg.zones if z.zone_kind == cga_builder.ZONE_WALL_BAY]
        self.assertGreater(len(hero_walls), 0)
        self.assertTrue(all(len(wz.render_tris) > 0 for wz in hero_walls))

        # 3. Export RCGA + LOD2 + RCGB v2 and run full verify_rcga_outputs + per-tile 2 MiB guard
        # First verify std_bldg alone has strictly fewer render_tris than col_tris (all WallBays omitted)
        std_r_tris = sum(len(z.render_tris) for z in std_bldg.zones)
        std_c_tris = sum(len(z.col_tris) for z in std_bldg.zones)
        self.assertGreater(std_r_tris, 0)
        self.assertGreater(std_c_tris, std_r_tris)

        # 4. Narrow-sliver building: crisp orthogonal 1.2m projecting pier (4.0m deep > plinth_tol,
        # 1.2m wide > 0.76m spur prune) so build_cga_building exercises _build_narrow_sliver_render_parts
        # and emits BOTH 0-tri kit-covered WallBays AND >0-tri narrow sliver WallBays.
        from shapely.geometry import Polygon
        l_pts = [
            (40.0, -24.0), (50.0, -24.0), (50.0, -16.0),
            (44.0, -16.0), (44.0, -20.0), (41.2, -20.0), (41.2, -16.0), (40.0, -16.0),
        ]
        fp_l = Polygon(l_pts)
        lidar_l = _sample_lidar_over_poly(fp_l, lambda rx, rz: np.full(len(rx), 6.2, dtype=np.float64), step=0.25)
        ext_l = np.asarray(fp_l.exterior.coords, dtype=np.float64)
        enz_l = np.column_stack([2594150.0 + ext_l[:, 0], 1120050.0 - ext_l[:, 1], np.full(len(ext_l), 500.0)])
        sliver_bldg = cga_builder.build_cga_building(
            building_id=2, egid=1003, uuid="{33333333-3333-3333-3333-333333333333}",
            name="Sliver Test", objektart="Gebaeude Einzelhaus",
            pts_enz=enz_l, footprint_poly=fp_l,
            sample_terrain_fn=flat_terrain, tx=tx, tz=tz, local_slot=2,
            lidar_c6_pts=lidar_l,
        )
        sliver_walls = [z for z in sliver_bldg.zones if z.zone_kind == cga_builder.ZONE_WALL_BAY]
        self.assertGreater(len(sliver_walls), 0)
        self.assertTrue(all(len(wz.col_tris) > 0 for wz in sliver_walls))
        self.assertTrue(any(len(wz.render_tris) == 0 for wz in sliver_walls), "expected kit-covered WallBays with 0 render tris")
        self.assertTrue(any(len(wz.render_tris) > 0 for wz in sliver_walls), "expected narrow 1.2m sliver WallBay to keep render tris")

        # 5. Export RCGA + LOD2 + RCGB v2 and run full verify_rcga_outputs + per-tile 2 MiB guard
        with tempfile.TemporaryDirectory() as tmp:
            sion_dir = Path(tmp)
            tiles_dir = sion_dir / "tiles"
            tiles_dir.mkdir(parents=True, exist_ok=True)
            rcga_path = tiles_dir / f"city_{tx}_{tz}.rcga"
            lod2_path = tiles_dir / f"city_lod2_{tx}_{tz}.glb"
            bldgs = [std_bldg, hero_bldg, sliver_bldg]
            r_bytes, r_tris, c_tris = cga_builder.export_rcga_tile(tx, tz, bldgs, rcga_path)
            self.assertGreater(r_tris, 0)
            self.assertGreater(c_tris, 0)
            cga_builder.export_city_lod2_glb(tx, tz, bldgs, lod2_path)
            rcga_hash = hashlib.sha256(rcga_path.read_bytes()).digest()
            cga_builder.export_buildings_cga_bin(bldgs, [rcga_hash], sion_dir / "buildings_cga.bin")

            audit = cga_builder.verify_rcga_outputs(sion_dir)
            self.assertEqual(audit["open_boundary_edges"], 0)
            self.assertEqual(audit["non_manifold_edges"], 0)
            self.assertEqual(audit["degenerate_tris"], 0)
            self.assertEqual(audit["support_dag_cycles"], 0)
            self.assertEqual(audit["ground_unreachable"], 0)
            self.assertEqual(audit["max_rcga_tile_bytes"], r_bytes)
            self.assertLessEqual(audit["max_rcga_tile_bytes"], cga_builder.MAX_SINGLE_TILE_RCGA_BYTES)

            # Negative test: verify per-tile streaming limit triggers RuntimeError when exceeded
            orig_cap = cga_builder.MAX_SINGLE_TILE_RCGA_BYTES
            try:
                cga_builder.MAX_SINGLE_TILE_RCGA_BYTES = max(1, r_bytes - 1)
                with self.assertRaises(RuntimeError) as ctx:
                    cga_builder.verify_rcga_outputs(sion_dir)
                self.assertIn("streaming ceiling", str(ctx.exception))
            finally:
                cga_builder.MAX_SINGLE_TILE_RCGA_BYTES = orig_cap

    def test_sloped_wall_segments_ground_entry_and_watertight_plinth(self) -> None:
        # 12m x 10m building on a 0m -> 4.5m slope along +X
        fp, pts_enz, lidar_c6 = _make_synthetic_box_building_inputs(
            cx=20.0, cz=-20.0, half_x=6.0, half_z=5.0, y0=0.0, y_eave=10.0, y_ridge=12.5
        )
        tx = int(math.floor((20.0 + cga_builder.HALF_EXTENT_M) / cga_builder.TILE_SIZE_M))
        tz = int(math.floor((-20.0 + cga_builder.HALF_EXTENT_M) / cga_builder.TILE_SIZE_M))

        def slope_y(x: float) -> float:
            # x in [14..26] -> [0.0 .. 4.5]
            t = max(0.0, min(1.0, (x - 14.0) / 12.0))
            return 4.5 * t

        def sample_slope_terrain(xs, zs):
            return np.array([slope_y(float(x)) for x in xs], dtype=np.float64)

        def sample_slope_edge(sa_2d, sb_2d, _n_out):
            ax, az = float(sa_2d[0]), float(sa_2d[1])
            bx, bz = float(sb_2d[0]), float(sb_2d[1])
            ys = [slope_y(ax + (bx - ax) * u) for u in (0.10, 0.30, 0.50, 0.70, 0.90)]
            return float(min(ys)), float(max(ys)), float(np.median(ys)), True

        bldg = cga_builder.build_cga_building(
            building_id=0, egid=2001, uuid="{55555555-5555-5555-5555-555555555555}",
            name="Sloped Test", objektart="Gebaeude Einzelhaus",
            pts_enz=pts_enz, footprint_poly=fp,
            sample_terrain_fn=sample_slope_terrain, tx=tx, tz=tz, local_slot=0,
            lidar_c6_pts=lidar_c6,
            sample_ground_edge_fn=sample_slope_edge,
        )

        # ZONE_PLINTH (zi == 0) must rise to cover the uphill retaining slope (~4.5m) and stay watertight
        plinth = bldg.zones[0]
        self.assertEqual(plinth.zone_kind, cga_builder.ZONE_PLINTH)
        self.assertGreaterEqual(float(plinth.bounds_max[1]), 4.4)
        q_plinth = np.round(plinth.col_tris.reshape(-1, 3) * 1000.0).astype(np.int64)
        self.assertEqual(
            cga_builder.check_mesh_watertight(q_plinth, np.arange(len(q_plinth), dtype=np.int64)),
            (0, 0, 0),
        )

        # Stepped sloped WallBay segments must produce multiple GroundEntry steps at distinct YBot levels
        ge_segs = [
            s for s in bldg.constructive_segments
            if (s.structural_flags & cga_builder.CONSTRUCTIVE_FLAG_GROUND_ENTRY) != 0
        ]
        self.assertGreater(len(ge_segs), 4, "Expected subdivided sloped edges to emit >4 GroundEntry segments")
        ge_ybots = sorted({round(s.y_bot, 2) for s in ge_segs})
        self.assertGreaterEqual(len(ge_ybots), 3, f"Expected >=3 distinct stepped GroundEntry YBot levels, got {ge_ybots}")
        self.assertLess(ge_ybots[0], 0.5)
        self.assertGreater(ge_ybots[-1], 3.5)

        # Uphill buried tier 0 segments (~y=[0..3.3]) must be suppressed above 4.5m ground
        for s in bldg.constructive_segments:
            mid_x = 0.5 * (s.out_ax + s.out_bx)
            if mid_x >= 25.5:
                self.assertGreaterEqual(s.y_bot, 3.8, f"Uphill edge seg at x={mid_x:.2f} should not start buried at y={s.y_bot:.2f}")

        # Full RCGA + LOD2 roundtrip must be 100% watertight
        with tempfile.TemporaryDirectory() as tmp:
            sion_dir = Path(tmp)
            tiles_dir = sion_dir / "tiles"
            tiles_dir.mkdir(parents=True, exist_ok=True)
            rcga_path = tiles_dir / f"city_{tx}_{tz}.rcga"
            lod2_path = tiles_dir / f"city_lod2_{tx}_{tz}.glb"
            cga_builder.export_rcga_tile(tx, tz, [bldg], rcga_path)
            cga_builder.export_city_lod2_glb(tx, tz, [bldg], lod2_path)
            rcga_hash = hashlib.sha256(rcga_path.read_bytes()).digest()
            cga_builder.export_buildings_cga_bin([bldg], [rcga_hash], sion_dir / "buildings_cga.bin")
            audit = cga_builder.verify_rcga_outputs(sion_dir)
            self.assertEqual(audit["open_boundary_edges"], 0)
            self.assertEqual(audit["non_manifold_edges"], 0)
            self.assertEqual(audit["degenerate_tris"], 0)
            self.assertEqual(audit["open_perimeter_gaps"], 0)

    def test_modern_commercial_and_stepback_wall_bays(self) -> None:
        from shapely.geometry import Polygon
        flat_terrain = lambda xs, zs: np.zeros(len(xs), dtype=np.float64)

        # 1. Place du Scex large flat-roof urban-core building -> MICRO_MODERN_COMMERCIAL (NOT MICRO_RONQUOZ)
        #    Plus a step-back upper penthouse (>= 2.2m above main eave, >= 6.0 m^2) that must emit
        #    ZONE_WALL_BAY chains + ConstructiveSegmentRecords rather than a blank ZONE_ROOF_SEGMENT shaft.
        cx, cz = 15.0, -70.0  # LV95 (2594165, 1120120) -> Place du Scex
        x0, x1, z0, z1 = cx - 16.0, cx + 16.0, cz - 15.0, cz + 15.0
        fp = Polygon([(x0, z0), (x1, z0), (x1, z1), (x0, z1)])
        sx0, sx1, sz0, sz1 = cx - 6.0, cx + 6.0, cz - 5.0, cz + 5.0

        def stepped_y(rx, rz):
            in_pent = (rx >= sx0) & (rx <= sx1) & (rz >= sz0) & (rz <= sz1)
            return np.where(in_pent, 15.8, 12.4)

        lidar_c6 = _sample_lidar_over_poly(fp, stepped_y, step=0.25)
        ext = np.asarray(fp.exterior.coords, dtype=np.float64)
        pts_enz = np.column_stack([2594150.0 + ext[:, 0], 1120050.0 - ext[:, 1], np.full(len(ext), 500.0)])
        tx = int(math.floor((cx + cga_builder.HALF_EXTENT_M) / cga_builder.TILE_SIZE_M))
        tz = int(math.floor((cz + cga_builder.HALF_EXTENT_M) / cga_builder.TILE_SIZE_M))

        bldg = cga_builder.build_cga_building(
            building_id=0, egid=3001, uuid="{66666666-6666-6666-6666-666666666666}",
            name="", objektart="Gebaeude Einzelhaus",
            pts_enz=pts_enz, footprint_poly=fp,
            sample_terrain_fn=flat_terrain, tx=tx, tz=tz, local_slot=0,
            lidar_c6_pts=lidar_c6,
        )
        self.assertEqual(bldg.micro_zone, cga_builder.MICRO_MODERN_COMMERCIAL)
        self.assertEqual(bldg.arch_style, cga_builder.ARCH_RESIDENTIAL)

        # Must have WallBay segments reaching >= 15.5m for the stepback penthouse, and NO RoofSegment
        # zone spanning >= 2.2m vertically down to 12.4m.
        self.assertTrue(
            any(s.y_top >= 15.5 and s.y_bot <= 12.6 for s in bldg.constructive_segments),
            "Expected stepback penthouse to emit real ZONE_WALL_BAY ConstructiveSegmentRecords.",
        )
        for z in bldg.zones:
            if z.zone_kind == cga_builder.ZONE_ROOF_SEGMENT and z.bounds_max[1] >= 15.5:
                self.assertLess(
                    float(z.bounds_max[1] - z.bounds_min[1]), 1.0,
                    f"Upper RoofSegment must clamp wedge base to roof soffit instead of extruding a shaft: {z.bounds_min[1]}..{z.bounds_max[1]}",
                )

        # 2. Av. de France commercial corridor -> MICRO_MODERN_COMMERCIAL
        mz_av_france, _ = cga_builder.classify_sion_micro_zone(
            "Gebaeude Einzelhaus", "",
            np.array([[2593450.0, 1119700.0, 500.0], [2593465.0, 1119715.0, 512.0]], dtype=np.float64),
            False, 0.0, 12.0, uuid="{77777777-7777-7777-7777-777777777777}",
        )
        self.assertEqual(mz_av_france, cga_builder.MICRO_MODERN_COMMERCIAL)

        # 3. NW hillside Chemin du Calvaire exclusion -> MICRO_CLAVAU
        mz_calvaire, _ = cga_builder.classify_sion_micro_zone(
            "Gebaeude Einzelhaus", "",
            np.array([[2593820.0, 1120540.0, 538.0], [2593832.0, 1120552.0, 548.0]], dtype=np.float64),
            False, 38.0, 48.0, uuid="{88888888-8888-8888-8888-888888888888}",
        )
        self.assertEqual(mz_calvaire, cga_builder.MICRO_CLAVAU)

    def test_named_bespoke_landmarks_and_fortress_classification(self) -> None:
        # Patinoire & Eglise in CIVIC must NOT omit RCGA render tris (synced with IsBuildingKitEligible)
        self.assertFalse(cga_builder.is_kit_covered_wall_bay(
            cga_builder.MICRO_CIVIC, "{99999999-9999-9999-9999-999999999999}",
            8.0, 3.0, name="Patinoire de l'ancien Stand", arch_style=cga_builder.ARCH_RESIDENTIAL,
        ))
        self.assertFalse(cga_builder.is_kit_covered_wall_bay(
            cga_builder.MICRO_CIVIC, "{99999999-9999-9999-9999-999999999998}",
            8.0, 3.0, name="Eglise de la Sainte Famille", arch_style=cga_builder.ARCH_RESIDENTIAL,
        ))
        # Lower Valere Mauer gross (gy=38.8m) and Valere hill fortification (gy=61.5m) -> FORTRESS
        mz_mauer, arch_mauer = cga_builder.classify_sion_micro_zone(
            "Mauer gross", "",
            np.array([[2594122.0, 1120185.0, 522.0], [2594132.0, 1120195.0, 533.0]], dtype=np.float64),
            False, 38.8, 50.5, uuid="{1C4A069D-5F68-4DE5-A0D1-5C66CED5AAE6}",
        )
        self.assertEqual((mz_mauer, arch_mauer), (cga_builder.MICRO_FORTRESS, cga_builder.ARCH_FORTRESS))
        mz_hill, arch_hill = cga_builder.classify_sion_micro_zone(
            "Gebaeude Einzelhaus", "",
            np.array([[2594206.0, 1120400.0, 545.0], [2594216.0, 1120410.0, 560.0]], dtype=np.float64),
            False, 61.5, 76.5, uuid="{BFEAE78F-ACDB-40DA-947E-F22AA909AFCF}",
        )
        self.assertEqual((mz_hill, arch_hill), (cga_builder.MICRO_FORTRESS, cga_builder.ARCH_FORTRESS))

    def test_protruding_core_clamped_and_no_bearing_posts(self) -> None:
        flat_terrain = lambda xs, zs: np.zeros(len(xs), dtype=np.float64)
        fp, pts_enz, lidar_c6 = _make_synthetic_box_building_inputs(
            cx=40.0, cz=40.0, half_x=8.0, half_z=8.0, y0=0.0, y_eave=7.5, y_ridge=7.5
        )
        bldg = cga_builder.build_cga_building(
            building_id=0, egid=4001, uuid="{AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA}",
            name="", objektart="Gebaeude Einzelhaus",
            pts_enz=pts_enz, footprint_poly=fp,
            sample_terrain_fn=flat_terrain, tx=8, tz=8, local_slot=0,
            lidar_c6_pts=lidar_c6,
        )
        max_wall = max((float(z.bounds_max[1]) for z in bldg.zones if z.zone_kind == cga_builder.ZONE_WALL_BAY), default=0.0)
        for z in bldg.zones:
            if z.zone_kind == cga_builder.ZONE_INTERIOR_CORE:
                self.assertLessEqual(float(z.bounds_max[1]), max_wall + 0.05)
                dx = float(z.bounds_max[0] - z.bounds_min[0])
                dz = float(z.bounds_max[2] - z.bounds_min[2])
                self.assertFalse(abs(dx - 0.36) < 0.04 and abs(dz - 0.36) < 0.04)

    def test_upper_wing_walls_preserved_under_high_roof_and_floating_flat_disc_pruned(self) -> None:
        from shapely.geometry import Polygon
        flat_terrain = lambda xs, zs: np.zeros(len(xs), dtype=np.float64)
        x0, x1, z0, z1 = -220.0, -196.0, 560.0, 578.0
        zm = 0.5 * (z0 + z1)
        fp = Polygon([(x0, z0), (x1, z0), (x1, z1), (x0, z1)])
        lidar_c6 = _sample_lidar_over_poly(
            fp.buffer(0.4, join_style="bevel"),
            lambda rx, rz: 12.0 + 2.0 * np.clip(1.0 - np.abs(rz - zm) / 9.0, 0.0, 1.0),
            step=0.25,
        )
        ext = np.asarray(fp.exterior.coords, dtype=np.float64)
        pts_enz = np.column_stack([2594150.0 + ext[:, 0], 1120050.0 - ext[:, 1], np.full(len(ext), 500.0)])
        bldg = cga_builder.build_cga_building(
            building_id=0, egid=4002, uuid="{BBBBBBBB-BBBB-BBBB-BBBB-BBBBBBBBBBBB}",
            name="", objektart="Gebaeude Einzelhaus",
            pts_enz=pts_enz, footprint_poly=fp,
            sample_terrain_fn=flat_terrain, tx=6, tz=10, local_slot=0,
            lidar_c6_pts=lidar_c6,
        )
        upper_walls = [z for z in bldg.zones if z.zone_kind == cga_builder.ZONE_WALL_BAY and float(z.bounds_max[1]) >= 11.5]
        self.assertTrue(upper_walls, "Expected upper wall bays at y >= 11.5m")
        self.assertGreaterEqual(max(float(z.bounds_max[0]) for z in upper_walls), x1 - 0.5)
        roofs = [z for z in bldg.zones if z.zone_kind == cga_builder.ZONE_ROOF_SEGMENT]
        self.assertTrue(roofs)
        for rz in roofs:
            is_mid_disc = (float(rz.bounds_min[1]) >= 7.0 and float(rz.bounds_max[1]) <= 8.0)
            self.assertFalse(is_mid_disc, f"Mid-air flat roof disc at y=[{rz.bounds_min[1]:.2f}..{rz.bounds_max[1]:.2f}] was not pruned")

    def test_collinear_quantized_pack_preserves_watertight(self) -> None:
        from shapely.geometry import Polygon

        # 1) 2D polygon with a sub-millimeter boundary deflection on an edge: extrusion + anisotropic int16 quant
        # must never emit open edges or quantized collinear triangles.
        poly = Polygon([
            (0.0, 0.0),
            (2.0, 0.0),
            (2.0, 1.0),
            (1.0, 1.0004),
            (0.0, 1.0),
        ])
        origin = np.array([0.0, 0.0, 0.0], dtype=np.float64)
        u_xz = np.array([1.0, 0.0, 0.0], dtype=np.float64)
        v_xz = np.array([0.0, 0.0, -1.0], dtype=np.float64)
        n_up = np.array([0.0, 1.0, 0.0], dtype=np.float64)
        tris, mats, ao, uvs = cga_builder.extrude_2d_poly_prism(
            origin, u_xz, v_xz, n_up, poly, 0.0, 3.0,
            mat_top=0, mat_bot=0, mat_side=0,
        )
        pos_origin = np.array([1.0, 1.5, -0.5], dtype=np.float64)
        pos_scale = np.array([0.0020, 0.0005, 0.0015], dtype=np.float64)
        vb, ib, vc, ic = cga_builder._pack_zone_mesh_16b(
            tris, mats, ao, uvs, pos_origin, pos_scale, zone_index=0, bldg_slot=0, position_only=True,
        )
        qpos = np.frombuffer(vb, dtype="<i2").reshape(vc, 8)[:, :3]
        idx = np.frombuffer(ib, dtype="<u2")
        o, nm, d = cga_builder.check_mesh_watertight(qpos, idx)
        self.assertEqual((o, nm, d), (0, 0, 0))

        # 2) Even if an already-extruded closed mesh happens to snap 3 distinct cap vertices onto an exact
        # quantized line (cross_q == 0), _pack_zone_mesh_16b nudges the middle vertex cleanly instead of dropping it.
        pts_bot = np.array([
            [0.0, 0.0, 0.0],
            [1.0, 0.0, 0.0002],
            [2.0, 0.0, 0.0],
            [1.0, 0.0, 1.0],
        ], dtype=np.float64)
        pts_top = pts_bot + np.array([0.0, 2.0, 0.0])
        p_all = np.vstack([pts_bot, pts_top])
        raw_idx = np.array([
            [0, 1, 2], [0, 2, 3],
            [4, 6, 5], [4, 7, 6],
            [0, 3, 7], [0, 7, 4],
            [3, 2, 6], [3, 6, 7],
            [2, 1, 5], [2, 5, 6],
            [1, 0, 4], [1, 4, 5],
        ], dtype=np.int32)
        t_raw = p_all[raw_idx]
        vb2, ib2, vc2, ic2 = cga_builder._pack_zone_mesh_16b(
            t_raw,
            np.zeros(len(t_raw), dtype=np.uint8),
            np.full((len(t_raw), 3), 220, dtype=np.uint8),
            np.zeros((len(t_raw), 3, 2), dtype=np.float32),
            np.array([1.0, 1.0, 0.5], dtype=np.float64),
            np.array([0.0020, 0.0010, 0.0020], dtype=np.float64),
            zone_index=0, bldg_slot=0, position_only=True,
        )
        o2, nm2, d2 = cga_builder.check_mesh_watertight(
            np.frombuffer(vb2, dtype="<i2").reshape(vc2, 8)[:, :3],
            np.frombuffer(ib2, dtype="<u2"),
        )
        self.assertEqual((o2, nm2, d2), (0, 0, 0))

    def test_multi_edge_unextracted_long_edge_still_renders(self) -> None:
        from shapely.geometry import Polygon

        # If a long exterior edge (>= 1.65m) was omitted from ConstructiveSegmentRecord extraction,
        # _build_multi_edge_render_parts must NOT blind-omit render triangles for it.
        chain_pts = [(0.0, 0.0), (5.0, 0.0), (5.0, 5.0)]
        fp = Polygon([(0.0, 0.0), (5.0, 0.0), (5.0, 5.0), (0.0, 5.0)])
        cp = cga_builder._build_multi_edge_wall_bay_geometry(chain_pts, fp, 0.0, 3.0, 0.45, cga_builder._choose_building_palette(0, cga_builder.MICRO_OLD_TOWN, "Gebaeude Einzelhaus"))
        kit_seg = cga_builder.ConstructiveSegmentRecord(
            zone_index=1, seg_index=0,
            out_ax=5.0, out_az=0.0, out_bx=0.0, out_bz=0.0,
            u_min_inner_delta=0.0, u_max_inner_delta=0.0,
            wall_thick_m=0.45, y_bot=0.0, y_top=3.0,
            proc_win_cols=1, structural_flags=cga_builder.CONSTRUCTIVE_FLAG_IS_EXTERIOR,
        )
        rp = cga_builder._build_multi_edge_render_parts(
            chain_pts, [kit_seg], cp, 0.0, 3.0, 0.45,
            cga_builder._choose_building_palette(0, cga_builder.MICRO_OLD_TOWN, "Gebaeude Einzelhaus"),
            cga_builder.MICRO_OLD_TOWN, "{CCCCCCCC-CCCC-CCCC-CCCC-CCCCCCCCCCCC}", False,
        )
        # Edge (5,0)->(5,5) is 5m long and NOT in [kit_seg], so render_tris must cover x ~ 5.0, z in [0..5]
        self.assertGreater(len(rp[0]), 0)
        self.assertGreater(float(rp[0][:, :, 2].max()), 4.5)

    def test_mid_tier_flat_terrace_roof_keeps_supporting_wall(self) -> None:
        from shapely.geometry import Polygon
        center_e, center_n = 2594150.0, 1120050.0
        x0, xm, x1 = -8.0, 0.0, 12.0
        z0, z1 = -6.0, 6.0
        y_terrace = 6.2
        y_eave = 10.5
        y_ridge = 13.0
        fp = Polygon([(x0, z0), (x1, z0), (x1, z1), (x0, z1)])

        def roof_y(rx, rz):
            main = y_eave + (y_ridge - y_eave) * np.clip(1.0 - np.abs(rz) / 6.0, 0.0, 1.0)
            return np.where(rx < xm, y_terrace, main)

        lidar_c6 = _sample_lidar_over_poly(fp.buffer(0.4, join_style="bevel"), roof_y, step=0.25)
        ext = np.asarray(fp.exterior.coords, dtype=np.float64)
        pts_enz = np.column_stack([center_e + ext[:, 0], center_n - ext[:, 1], np.full(len(ext), 500.0)])
        flat_terrain = lambda xs, zs: np.zeros(len(xs), dtype=np.float64)
        bldg = cga_builder.build_cga_building(
            building_id=4670,
            egid=4670,
            uuid="{DDDDDDDD-DDDD-DDDD-DDDD-DDDDDDDDDDDD}",
            name="",
            objektart="Gebaeude Einzelhaus",
            pts_enz=pts_enz,
            footprint_poly=fp,
            sample_terrain_fn=flat_terrain,
            tx=7,
            tz=6,
            local_slot=0,
            lidar_c6_pts=lidar_c6,
        )
        self.assertIsNotNone(bldg)
        left_wing_walls = [
            z for z in bldg.zones
            if z.zone_kind == cga_builder.ZONE_WALL_BAY
            and z.bounds_min[0] <= -7.2
            and z.bounds_max[1] >= y_terrace - 0.5
            and z.bounds_min[1] <= y_terrace - 1.5
        ]
        self.assertTrue(left_wing_walls, "Mid-tier flat terrace roof lost its supporting outer wall below y_terrace!")

    def test_roof_clipped_tier1_preserves_carried_y_bot(self) -> None:
        from shapely.geometry import Polygon
        x0, xm, x1 = -12.0, 0.0, 12.0
        z0, z1 = -6.0, 6.0
        sloped_terrain = lambda xs, zs: np.clip((np.asarray(xs, dtype=np.float64) - x0) / (x1 - x0) * 3.2, 0.0, 3.2)
        fp = Polygon([(x0, z0), (x1, z0), (x1, z1), (x0, z1)])

        def roof_y(rx, rz):
            main = 12.5 + 2.5 * np.clip(1.0 - np.abs(rz) / 6.0, 0.0, 1.0)
            return np.where(rx < xm, 4.3, main)

        lidar_c6 = _sample_lidar_over_poly(fp.buffer(0.4, join_style="bevel"), roof_y, step=0.25)
        ext = np.asarray(fp.exterior.coords, dtype=np.float64)
        pts_enz = np.column_stack([2594150.0 + ext[:, 0], 1120050.0 - ext[:, 1], np.full(len(ext), 500.0)])
        bldg = cga_builder.build_cga_building(
            building_id=19880,
            egid=19880,
            uuid="{EEEEEEEE-EEEE-EEEE-EEEE-EEEEEEEEEEEE}",
            name="",
            objektart="Gebaeude Einzelhaus",
            pts_enz=pts_enz,
            footprint_poly=fp,
            sample_terrain_fn=sloped_terrain,
            tx=5,
            tz=9,
            local_slot=0,
            lidar_c6_pts=lidar_c6,
        )
        self.assertIsNotNone(bldg)
        east_walls = [
            z for z in bldg.zones
            if z.zone_kind == cga_builder.ZONE_WALL_BAY and z.bounds_max[0] >= x1 - 0.5
        ]
        self.assertTrue(east_walls)
        min_east_wall_y = min(float(z.bounds_min[1]) for z in east_walls)
        self.assertLessEqual(min_east_wall_y, 3.45, f"Roof-clipped Tier 1 dropped carried_y_bot: min east wall y={min_east_wall_y:.2f} > 3.45")

    def test_modern_commercial_concrete_gets_procedural_windows(self) -> None:
        # Regression for Cut 67b Bug 4 (BID=39 at 4.21 m, BID=405, 251, 1385, 402):
        # ModernCommercial precast walls must emit procedural window cols even at 3.5..8.5 m total height.
        self.assertGreater(
            cga_builder.compute_procedural_window_cols(
                bay_len=10.0,
                bay_h=3.2,
                micro_zone=cga_builder.MICRO_MODERN_COMMERCIAL,
                arch_style=cga_builder.ARCH_RESIDENTIAL,
                mat_class=cga_builder.MAT_CLASS_CONCRETE,
                wall_pal=cga_builder.PAL_CONCRETE_SLAB,
                has_geom_windows=False,
                total_wall_h=4.21,
            ),
            0,
        )
        # Short concrete piers (< 3.5 m) remain solid.
        self.assertEqual(
            cga_builder.compute_procedural_window_cols(
                bay_len=10.0,
                bay_h=2.5,
                micro_zone=cga_builder.MICRO_MODERN_COMMERCIAL,
                arch_style=cga_builder.ARCH_RESIDENTIAL,
                mat_class=cga_builder.MAT_CLASS_CONCRETE,
                wall_pal=cga_builder.PAL_CONCRETE_SLAB,
                has_geom_windows=False,
                total_wall_h=2.5,
            ),
            0,
        )

    def test_concave_l_tier_extract_segments_orients_n_out_outward(self) -> None:
        # Regression for Cut 67b Bug 2 (BID=1213): concave tier polygons must NEVER invert N_Out
        # inward on recessed or diagonally facing courtyard/street edges.
        from shapely.geometry import Point, Polygon
        l_poly = Polygon([(0.0, 0.0), (20.0, 0.0), (20.0, 8.0), (8.0, 8.0), (8.0, 22.0), (0.0, 22.0)])
        pal = cga_builder._choose_building_palette(
            1213, cga_builder.MICRO_OLD_TOWN, "Gebaeude Einzelhaus", "{AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE}"
        )
        coords = list(l_poly.exterior.coords)
        kept_all: list[Polygon] = []
        _ = cga_builder._build_multi_edge_wall_bay_geometry(
            coords, l_poly, 0.0, 3.5, 0.45, pal, out_kept_polys=kept_all
        )
        segs = cga_builder._extract_segments_from_2d_polys(
            kept_all, l_poly, 0.0, 3.5, cga_builder.MICRO_OLD_TOWN, 0, pal["wall_class"], pal["wall"],
            is_multi_edge=True, total_wall_h=12.0,
        )
        self.assertGreaterEqual(len(segs), 5)
        for seg in segs:
            dx = seg.out_bx - seg.out_ax
            dz = seg.out_bz - seg.out_az
            elen = float(np.hypot(dx, dz))
            self.assertGreater(elen, 0.5)
            n_out_x = -dz / elen
            n_out_z = dx / elen
            mid_x = 0.5 * (seg.out_ax + seg.out_bx)
            mid_z = 0.5 * (seg.out_az + seg.out_bz)
            self.assertTrue(
                l_poly.contains(Point(mid_x - 0.15 * n_out_x, mid_z - 0.15 * n_out_z)),
                f"Expected inner point inside poly for seg=({seg.out_ax:.2f},{seg.out_az:.2f})->({seg.out_bx:.2f},{seg.out_bz:.2f}) n=({n_out_x:.2f},{n_out_z:.2f})",
            )
            self.assertFalse(
                l_poly.contains(Point(mid_x + 0.15 * n_out_x, mid_z + 0.15 * n_out_z)),
                f"Inverted N_Out detected pointing INTO concave poly! seg=({seg.out_ax:.2f},{seg.out_az:.2f})->({seg.out_bx:.2f},{seg.out_bz:.2f}) n=({n_out_x:.2f},{n_out_z:.2f})",
            )

    def test_64_zone_cap_skips_orphaned_band0_roof_on_hillside(self) -> None:
        from shapely.geometry import Polygon
        pts = [
            (0.0, 0.0), (5.0, 0.0), (5.0, 3.0), (10.0, 3.0), (10.0, 0.0), (15.0, 0.0),
            (15.0, 3.0), (20.0, 3.0), (20.0, 0.0), (25.0, 0.0), (25.0, 12.0),
            (20.0, 12.0), (20.0, 9.0), (15.0, 9.0), (15.0, 12.0), (10.0, 12.0),
            (10.0, 9.0), (5.0, 9.0), (5.0, 12.0), (0.0, 12.0),
        ]
        sloped = lambda xs, zs: np.clip((np.asarray(xs, dtype=np.float64)) * 0.6, 0.0, 15.0)
        fp = Polygon(pts)
        lidar_c6 = _sample_lidar_over_poly(
            fp.buffer(0.4, join_style="bevel"),
            lambda rx, rz: 28.0 + 3.0 * np.clip(1.0 - np.abs(rz - 6.0) / 6.0, 0.0, 1.0),
            step=0.25,
        )
        ext = np.asarray(fp.exterior.coords, dtype=np.float64)
        pts_enz = np.column_stack([2594150.0 + ext[:, 0], 1120050.0 - ext[:, 1], np.full(len(ext), 500.0)])
        bldg = cga_builder.build_cga_building(
            building_id=11780,
            egid=11780,
            uuid="{FFFFFFFF-EEEE-DDDD-CCCC-BBBBBBBBBBBB}",
            name="",
            objektart="Gebaeude Einzelhaus",
            pts_enz=pts_enz,
            footprint_poly=fp,
            sample_terrain_fn=sloped,
            tx=5,
            tz=9,
            local_slot=0,
            lidar_c6_pts=lidar_c6,
        )
        self.assertIsNotNone(bldg)
        max_wall_slab_y = max(
            float(z.bounds_max[1])
            for z in bldg.zones
            if z.zone_kind in (cga_builder.ZONE_WALL_BAY, cga_builder.ZONE_FLOOR_SLAB, cga_builder.ZONE_PLINTH)
        )
        for z in bldg.zones:
            if z.zone_kind == cga_builder.ZONE_ROOF_SEGMENT:
                self.assertLessEqual(
                    float(z.bounds_min[1]),
                    max_wall_slab_y + 0.55,
                    f"Floating RoofSegment minY={z.bounds_min[1]:.2f} > max wall/slab Y={max_wall_slab_y:.2f}",
                )

    def test_lidar_roof_solver_shapes_and_anti_ghost(self) -> None:
        """Pure Class-6 LiDAR solver covers flat, gabled, hipped, non-convex L, courtyard, stepped-tier, and ghost filtering."""
        from shapely.geometry import Point, Polygon
        flat_terrain = lambda xs, zs: np.zeros(len(xs), dtype=np.float64)

        # 1. Flat roof: single horizontal plane clipped strictly to plinth_fp (0m overhang)
        fp_flat = Polygon([(0.0, 0.0), (14.0, 0.0), (14.0, 10.0), (0.0, 10.0)])
        pts_flat = _sample_lidar_over_poly(fp_flat.buffer(0.65, join_style="bevel"), lambda rx, rz: np.full(len(rx), 9.0), step=0.25)
        planes_flat = cga_builder._solve_lidar_roof_planes(pts_flat, fp_flat, fp_flat.buffer(0.65, join_style="bevel"), min_y_floor=2.0)
        self.assertEqual(len(planes_flat), 1)
        self.assertGreaterEqual(float(planes_flat[0][3][1]), 0.998)
        self.assertAlmostEqual(float(planes_flat[0][4].area), float(fp_flat.area), delta=1.5)

        # 2. Gabled roof: 2 sloped planes meeting at ridge
        fp_g = Polygon([(0.0, 0.0), (16.0, 0.0), (16.0, 10.0), (0.0, 10.0)])
        pts_g = _sample_lidar_over_poly(
            fp_g.buffer(0.65, join_style="bevel"),
            lambda rx, rz: 8.0 + 3.0 * (1.0 - np.abs(rz - 5.0) / 5.0),
            step=0.25,
        )
        planes_g = cga_builder._solve_lidar_roof_planes(pts_g, fp_g, fp_g.buffer(0.65, join_style="bevel"), min_y_floor=2.0)
        self.assertEqual(len(planes_g), 2)
        self.assertTrue(all(float(p[3][1]) < 0.98 for p in planes_g))

        # 3. Hipped roof: 4 sloped planes
        fp_h = Polygon([(0.0, 0.0), (18.0, 0.0), (18.0, 12.0), (0.0, 12.0)])
        pts_h = _sample_lidar_over_poly(
            fp_h.buffer(0.65, join_style="bevel"),
            lambda rx, rz: 8.0 + 0.5 * np.minimum(np.minimum(rx, 18.0 - rx), np.minimum(rz, 12.0 - rz)),
            step=0.25,
        )
        planes_h = cga_builder._solve_lidar_roof_planes(pts_h, fp_h, fp_h.buffer(0.65, join_style="bevel"), min_y_floor=2.0)
        self.assertEqual(len(planes_h), 4)

        # 4. Non-convex L-shaped gabled building: stays inside L footprint (no convex-hull fill of notch)
        fp_l = Polygon([(0.0, 0.0), (20.0, 0.0), (20.0, 8.0), (8.0, 8.0), (8.0, 20.0), (0.0, 20.0)])
        def l_roof_y(rx, rz):
            wing_a = 8.0 + 2.5 * np.clip(1.0 - np.abs(rz - 4.0) / 4.0, 0.0, 1.0)
            wing_b = 8.0 + 2.5 * np.clip(1.0 - np.abs(rx - 4.0) / 4.0, 0.0, 1.0)
            return np.where(rz <= 8.0, np.maximum(wing_a, np.where(rx <= 8.0, wing_b, 0.0)), wing_b)
        pts_l = _sample_lidar_over_poly(fp_l.buffer(0.5, join_style="bevel"), l_roof_y, step=0.25)
        ext_l = np.asarray(fp_l.exterior.coords, dtype=np.float64)
        enz_l = np.column_stack([2594150.0 + ext_l[:, 0], 1120050.0 - ext_l[:, 1], np.full(len(ext_l), 500.0)])
        bldg_l = cga_builder.build_cga_building(
            building_id=9001, egid=0, uuid="{11111111-2222-3333-4444-555555555551}",
            name="", objektart="Gebaeude Einzelhaus",
            pts_enz=enz_l, footprint_poly=fp_l,
            sample_terrain_fn=flat_terrain, tx=8, tz=8, local_slot=0, lidar_c6_pts=pts_l,
        )
        self.assertTrue(any(z.zone_kind == cga_builder.ZONE_ROOF_SEGMENT for z in bldg_l.zones))
        # Notch point (14, 14) must NOT be covered by any RoofSegment triangle
        for z in bldg_l.zones:
            if z.zone_kind == cga_builder.ZONE_ROOF_SEGMENT:
                for tri in z.render_tris:
                    c_tri = tri.mean(axis=0)
                    self.assertFalse(c_tri[0] > 10.5 and c_tri[2] > 10.5, f"Non-convex L notch polluted at ({c_tri[0]:.1f},{c_tri[2]:.1f})")

        # 5. Courtyard building (interior hole preserved, zero roof triangles inside courtyard)
        ext_c = [(0.0, 0.0), (24.0, 0.0), (24.0, 24.0), (0.0, 24.0)]
        hole_c = [(7.0, 7.0), (7.0, 17.0), (17.0, 17.0), (17.0, 7.0)]
        fp_c = Polygon(ext_c, [hole_c])
        pts_c = _sample_lidar_over_poly(fp_c, lambda rx, rz: np.full(len(rx), 10.0), step=0.25)
        planes_c = cga_builder._solve_lidar_roof_planes(pts_c, fp_c, fp_c.buffer(0.65, join_style="bevel"), min_y_floor=2.0)
        self.assertEqual(len(planes_c), 1)
        o_c, u_c, v_c, _, g_uv_c = planes_c[0]
        # Courtyard center (12, 12) projected to (u, v) must lie OUTSIDE g_uv_c (inside interior hole)
        rel_mid = np.array([12.0 - o_c[0], 0.0, 12.0 - o_c[2]])
        self.assertFalse(g_uv_c.contains(Point(float(rel_mid @ u_c), float(rel_mid @ v_c))))

        # 6. Sparse/ghost cloud (< 8 points above floor) returns 0 planes
        ghost_pts = np.array([[1.0, 0.2, 1.0], [2.0, 0.3, 2.0], [3.0, 0.1, 3.0]], dtype=np.float32)
        self.assertEqual(
            cga_builder._solve_lidar_roof_planes(ghost_pts, fp_flat, fp_flat.buffer(0.65, join_style="bevel"), min_y_floor=2.0),
            [],
        )

    def test_baked_catalog_all_roof_segments_supported(self) -> None:
        """Every RoofSegment in baked buildings_cga.bin must have a supporting zone underneath."""
        import hashlib, struct, zlib
        cga_bin = Path(__file__).resolve().parents[3] / "assets" / "maps" / "sion" / "buildings_cga.bin"
        if not cga_bin.exists():
            self.skipTest(f"Baked catalog not present: {cga_bin}")
        raw = cga_bin.read_bytes()
        _, _, bldg_cnt, _, _, _, digest, flags, uncomp_len = struct.unpack_from("<4sIIIIf32sII", raw, 0)
        body = zlib.decompress(raw[64:]) if (flags & 1) else raw[64:]
        self.assertEqual(len(body), uncomp_len)
        self.assertEqual(hashlib.sha256(body).digest(), digest)
        bldg_recs_end = bldg_cnt * 64
        for bid in range(bldg_cnt):
            rec = struct.unpack_from("<HBBBBBBII3f3fffQIHH", body, bid * 64)
            z_cnt, first_z = rec[6], rec[7]
            if z_cnt <= 1:
                continue
            zones_b = [struct.unpack_from("<QBBBBff3f3f", body, bldg_recs_end + (first_z + zi) * 44) for zi in range(z_cnt)]
            for zi, zr in enumerate(zones_b):
                if zr[1] == cga_builder.ZONE_ROOF_SEGMENT:
                    bmin_x, bmin_y, bmin_z, bmax_x, bmax_y, bmax_z = zr[7:13]
                    has_sup = any(
                        ozi != zi and oz[11] >= bmin_y - 0.65 and oz[8] < bmax_y - 0.05
                        and oz[10] >= bmin_x - 0.65 and oz[7] <= bmax_x + 0.65
                        and oz[12] >= bmin_z - 0.65 and oz[9] <= bmax_z + 0.65
                        for ozi, oz in enumerate(zones_b)
                    )
                    self.assertTrue(has_sup, f"BID={bid} floating RoofSegment z={zi} y=[{bmin_y:.2f},{bmax_y:.2f}]")

    def test_tlm_whitelist_and_zero_overlap_partition(self) -> None:
        """Cut A: Objektart 16/17/unmapped rejected; overlapping footprints partitioned to <= 0.25 m^2."""
        from shapely.geometry import Polygon
        import bake_sion

        self.assertNotIn(16, bake_sion.TLM_BUILDING_OBJEKTART_WHITELIST)
        self.assertNotIn(17, bake_sion.TLM_BUILDING_OBJEKTART_WHITELIST)
        self.assertIn(0, bake_sion.TLM_BUILDING_OBJEKTART_WHITELIST)

        hero_uuid = next(iter(cga_builder.HERO_LANDMARK_UUIDS))
        p_hero = Polygon([(0.0, 0.0), (10.0, 0.0), (10.0, 10.0), (0.0, 10.0)])  # 100 m^2
        p_big = Polygon([(6.0, 0.0), (22.0, 0.0), (22.0, 12.0), (6.0, 12.0)])  # 192 m^2, overlaps hero by 40 m^2
        p_sliver = Polygon([(0.0, 0.0), (10.3, 0.0), (10.3, 10.0), (0.0, 10.0)])  # leaves 0.3m razor sliver -> dropped
        p_mauer = Polygon([(30.0, 0.0), (40.0, 0.0), (40.0, 2.0), (30.0, 2.0)])
        p_under = Polygon([(50.0, 0.0), (60.0, 0.0), (60.0, 10.0), (50.0, 10.0)])
        p_unmapped = Polygon([(70.0, 0.0), (80.0, 0.0), (80.0, 10.0), (70.0, 10.0)])

        raw_items = [
            {"uuid": hero_uuid, "obj_int": 0, "objektart": "Gebaeude Einzelhaus", "name": "Hero", "poly": p_hero},
            {"uuid": "{AAA-BIG}", "obj_int": 0, "objektart": "Gebaeude Einzelhaus", "name": "", "poly": p_big},
            {"uuid": "{AAA-SLIVER}", "obj_int": 0, "objektart": "Gebaeude Einzelhaus", "name": "", "poly": p_sliver},
            {"uuid": "{AAA-MAUER}", "obj_int": 17, "objektart": "Mauer gross", "name": "", "poly": p_mauer},
            {"uuid": "{AAA-UNDER}", "obj_int": 16, "objektart": "Unterirdisches Gebaeude", "name": "", "poly": p_under},
            {"uuid": "{AAA-UNMAP}", "obj_int": 99, "objektart": "Unknown", "name": "", "poly": p_unmapped},
        ]

        kept = bake_sion._partition_tlm_footprints_zero_overlap(raw_items)
        uuids = {it["uuid"] for it in kept}
        self.assertIn(hero_uuid, uuids)
        self.assertIn("{AAA-BIG}", uuids)
        self.assertNotIn("{AAA-SLIVER}", uuids)
        self.assertNotIn("{AAA-MAUER}", uuids)
        self.assertNotIn("{AAA-UNDER}", uuids)
        self.assertNotIn("{AAA-UNMAP}", uuids)
        # Hero keeps full 100 m^2; big neighbor is trimmed by hero to ~152 m^2 with ~0 overlap
        by_u = {it["uuid"]: it for it in kept}
        self.assertAlmostEqual(by_u[hero_uuid]["area"], 100.0, delta=0.5)
        self.assertLessEqual(float(by_u[hero_uuid]["poly"].intersection(by_u["{AAA-BIG}"]["poly"]).area), 0.25)

    def test_analytic_roof_arrangement_watertight_gable_and_courtyard(self) -> None:
        """Cut B: Analytic 2D planar arrangement produces watertight gable facets and preserves courtyard hole."""
        import shapely
        from shapely.geometry import Polygon
        from shapely.ops import unary_union as _uu

        def _sample_pts(poly: Polygon, y_fn, step: float = 0.25) -> np.ndarray:
            bx0, bz0, bx1, bz1 = poly.bounds
            xs = np.arange(bx0 + 0.1, bx1, step, dtype=np.float64)
            zs = np.arange(bz0 + 0.1, bz1, step, dtype=np.float64)
            gx, gz = np.meshgrid(xs, zs)
            fx, fz = gx.ravel(), gz.ravel()
            m = shapely.contains_xy(poly, fx, fz)
            fx, fz = fx[m], fz[m]
            return np.column_stack([fx, y_fn(fx, fz), fz]).astype(np.float32)

        def _uv_plane_to_xz_poly(o_p, u_p, v_p, g_uv: Polygon) -> Polygon:
            ext_xz = [(float((o_p + u * u_p + v * v_p)[0]), float((o_p + u * u_p + v * v_p)[2])) for u, v in g_uv.exterior.coords]
            holes_xz = [
                [(float((o_p + u * u_p + v * v_p)[0]), float((o_p + u * u_p + v * v_p)[2])) for u, v in h.coords]
                for h in g_uv.interiors
            ]
            return Polygon(ext_xz, holes_xz)

        # 1. Gable roof: 2 planes should partition clip polygon cleanly with crisp straight ridge (no staircase)
        fp_g = Polygon([(0.0, 0.0), (16.0, 0.0), (16.0, 10.0), (0.0, 10.0)])
        eave_g = fp_g.buffer(0.65, join_style="bevel")
        pts_g = _sample_pts(eave_g, lambda rx, rz: 8.0 + 3.0 * (1.0 - np.abs(rz - 5.0) / 5.0))
        planes_g = cga_builder._solve_lidar_roof_planes(pts_g, fp_g, eave_g, min_y_floor=2.0)
        self.assertEqual(len(planes_g), 2)
        xz_polys = [_uv_plane_to_xz_poly(o, u, v, g) for o, u, v, _, g in planes_g]
        # Each half of a rectangular gable should have minimal vertex count (<= 10, vs jagged 0.5m staircase)
        for xp in xz_polys:
            self.assertLessEqual(len(xp.exterior.coords), 12)
        u_g = _uu(xz_polys)
        # Watertight coverage of eave_g and zero overlap between facets
        self.assertGreater(float(u_g.intersection(eave_g).area) / float(eave_g.area), 0.98)
        self.assertLess(float(xz_polys[0].intersection(xz_polys[1]).area), 0.05)

        # 2. Gabled courtyard building: interior courtyard hole stays completely open
        ext_c = [(0.0, 0.0), (28.0, 0.0), (28.0, 24.0), (0.0, 24.0)]
        hole_c = [(9.0, 7.0), (9.0, 17.0), (19.0, 17.0), (19.0, 7.0)]
        fp_c = Polygon(ext_c, [hole_c])
        pts_c = _sample_pts(fp_c, lambda rx, rz: 9.0 + 2.5 * (1.0 - np.abs(rz - 12.0) / 12.0))
        planes_c = cga_builder._solve_lidar_roof_planes(pts_c, fp_c, fp_c, min_y_floor=2.0, clip_to_footprint=True)
        self.assertEqual(len(planes_c), 2)
        xz_c = [_uv_plane_to_xz_poly(o, u, v, g) for o, u, v, _, g in planes_c]
        hole_poly = Polygon(hole_c)
        for xp in xz_c:
            self.assertLess(float(xp.intersection(hole_poly).area), 0.1)

    def test_roof_cheek_suppresses_exterior_and_windows(self) -> None:
        """Cut C: Internal stepback/roof-cheek walls get zf=0, proc_win_cols=0, structural_flags=0."""
        from shapely.geometry import Point, Polygon
        fp = Polygon([(0.0, 0.0), (20.0, 0.0), (20.0, 16.0), (0.0, 16.0)])
        # Lower flat roof at y=7.0m over full footprint + centered 5m x 4m (20 m^2) roof-cheek penthouse at y=10.5m
        bx0, bz0, bx1, bz1 = fp.bounds
        xs = np.arange(bx0 + 0.15, bx1, 0.30, dtype=np.float64)
        zs = np.arange(bz0 + 0.15, bz1, 0.30, dtype=np.float64)
        gx, gz = np.meshgrid(xs, zs)
        fx, fz = gx.ravel(), gz.ravel()
        in_box = (fx >= 7.5) & (fx <= 12.5) & (fz >= 6.0) & (fz <= 10.0)
        fy = np.where(in_box, 10.5, 7.0)
        pts = np.column_stack([fx, fy, fz]).astype(np.float32)

        ext = np.asarray(fp.exterior.coords, dtype=np.float64)
        enz = np.column_stack([2594150.0 + ext[:, 0], 1120050.0 - ext[:, 1], np.full(len(ext), 500.0)])
        bldg = cga_builder.build_cga_building(
            building_id=9102, egid=0, uuid="{11111111-2222-3333-4444-555555555552}",
            name="", objektart="Gebaeude Einzelhaus",
            pts_enz=enz, footprint_poly=fp,
            sample_terrain_fn=lambda x, z: np.zeros(len(x), dtype=np.float64),
            tx=8, tz=8, local_slot=0, lidar_c6_pts=pts,
        )
        # Find WallBay zones strictly inside fp (distance from plinth exterior > 0.55m)
        internal_wall_zids: set[int] = set()
        for zi, z in enumerate(bldg.zones):
            if z.zone_kind != cga_builder.ZONE_WALL_BAY:
                continue
            cx = 0.5 * (z.bounds_min[0] + z.bounds_max[0])
            cz = 0.5 * (z.bounds_min[2] + z.bounds_max[2])
            if float(fp.exterior.distance(Point(cx, cz))) > 1.0:
                internal_wall_zids.add(zi)
                self.assertEqual(z.flags & cga_builder.ZONE_FLAG_EXTERIOR, 0, f"Internal roof-cheek zone {zi} has ZONE_FLAG_EXTERIOR")
                self.assertEqual(z.flags & cga_builder.ZONE_FLAG_HAS_WINDOWS, 0, f"Internal roof-cheek zone {zi} has ZONE_FLAG_HAS_WINDOWS")
        self.assertGreater(len(internal_wall_zids), 0, "Expected at least one internal stepback/roof-cheek WallBay zone")
        for seg in bldg.constructive_segments:
            if seg.zone_index in internal_wall_zids:
                self.assertEqual(seg.proc_win_cols, 0)
                self.assertEqual(seg.structural_flags, 0)

    def test_steep_slope_cliff_uses_unwindowed_plinth(self) -> None:
        """Cut D2: Single building on a 19m cliff drop puts habitable WallBays above unwindowed stone plinth."""
        from shapely.geometry import Polygon
        fp = Polygon([(0.0, 0.0), (14.0, 0.0), (14.0, 12.0), (0.0, 12.0)])
        # Terrain slopes linearly from 44.0m (x=0) to 63.0m (x=14) => dT=19.0m
        def cliff_terrain(xs, zs):
            arr_x = np.asarray(xs, dtype=np.float64)
            return 44.0 + (63.0 - 44.0) * np.clip(arr_x / 14.0, 0.0, 1.0)

        xs = np.arange(0.2, 13.9, 0.35, dtype=np.float64)
        zs = np.arange(0.2, 11.9, 0.35, dtype=np.float64)
        gx, gz = np.meshgrid(xs, zs)
        fx, fz = gx.ravel(), gz.ravel()
        # Single house roof around y=71..74m above uphill terrain (63m)
        fy = 71.0 + 3.0 * (1.0 - np.abs(fz - 6.0) / 6.0)
        pts = np.column_stack([fx, fy, fz]).astype(np.float32)

        ext = np.asarray(fp.exterior.coords, dtype=np.float64)
        enz = np.column_stack([2594150.0 + ext[:, 0], 1120050.0 - ext[:, 1], np.full(len(ext), 544.0)])
        bldg = cga_builder.build_cga_building(
            building_id=9103, egid=0, uuid="{11111111-2222-3333-4444-555555555553}",
            name="", objektart="Gebaeude Einzelhaus",
            pts_enz=enz, footprint_poly=fp,
            sample_terrain_fn=cliff_terrain,
            tx=8, tz=8, local_slot=0, lidar_c6_pts=pts,
        )
        plinth_z = next(z for z in bldg.zones if z.zone_kind == cga_builder.ZONE_PLINTH)
        wall_zs = [z for z in bldg.zones if z.zone_kind == cga_builder.ZONE_WALL_BAY]
        self.assertGreater(len(wall_zs), 0)
        # Plinth must rise to at least terrain_max - 4.5 = 58.5m (so downhill 14m cliff face is stone plinth, not windows)
        self.assertGreaterEqual(plinth_z.bounds_max[1], 58.0)
        min_wall_y = min(z.bounds_min[1] for z in wall_zs)
        self.assertGreaterEqual(min_wall_y, 58.0)

    def test_staggered_hillside_footprint_splits_by_roof_cluster(self) -> None:
        """Cut D1: Consolidated 24m x 12m sloped footprint with two roof clusters (y=54m, y=66m) splits cleanly."""
        from shapely.geometry import Polygon
        import bake_sion

        fp = Polygon([(0.0, 0.0), (24.0, 0.0), (24.0, 12.0), (0.0, 12.0)])
        xs = np.arange(0.25, 23.8, 0.35, dtype=np.float64)
        zs = np.arange(0.25, 11.8, 0.35, dtype=np.float64)
        gx, gz = np.meshgrid(xs, zs)
        fx, fz = gx.ravel(), gz.ravel()
        fy = np.where(fx < 12.0, 54.0, 66.0)
        pts = np.column_stack([fx, fy, fz]).astype(np.float32)

        rec = {
            "uuid": "{11111111-2222-3333-4444-555555555554}",
            "obj_int": 0,
            "objektart": "Gebaeude Einzelhaus",
            "name": "",
            "is_hero": 0,
            "poly": fp,
            "area": float(fp.area),
            "cx": 12.0,
            "cz": 6.0,
        }
        # Terrain slopes from 42m (x=0) to 54m (x=24) => dT=12m
        splits = bake_sion._split_staggered_hillside_footprint(rec, pts, terrain_min_y=42.0, terrain_max_y=54.0)
        self.assertEqual(len(splits), 2)
        p0, pts0 = splits[0][0]["poly"], splits[0][1]
        p1, pts1 = splits[1][0]["poly"], splits[1][1]
        self.assertEqual(splits[0][0]["uuid"], "{11111111-2222-3333-4444-555555555554}#S0")
        self.assertEqual(splits[1][0]["uuid"], "{11111111-2222-3333-4444-555555555554}#S1")
        self.assertAlmostEqual(float(p0.intersection(p1).area), 0.0, places=5)
        # Each sub-building has local HAG <= 16m
        for sub_rec, sub_pts in splits:
            cx_s = sub_rec["cx"]
            g_y = 42.0 + 12.0 * (cx_s / 24.0)
            roof_y = float(np.median(sub_pts[:, 1]))
            self.assertLessEqual(roof_y - g_y, 16.0)

    def test_unequal_width_stepped_flat_roof_and_dense_arrangement_no_wedge_ramp(self) -> None:
        """Cut B P0 fixes: unequal-width stepped flat roof splits at true step (not centroid midpoint),
        and dense multi-plane roof never extrapolates a single tilted wedge ramp across the footprint."""
        import shapely
        from shapely.geometry import Polygon

        # 1. Unequal-width stepped flat roof: 30m main roof [0..30] at y=14.0m + 6m terrace [30..36] at y=9.0m
        # Centroid midpoint would wrongly place cut at x=24m (6m error); optimal 1D split must land at x=30m +/- 0.6m.
        fp_u = Polygon([(0.0, 0.0), (36.0, 0.0), (36.0, 12.0), (0.0, 12.0)])
        xs = np.arange(0.25, 35.8, 0.30, dtype=np.float64)
        zs = np.arange(0.25, 11.8, 0.30, dtype=np.float64)
        gx, gz = np.meshgrid(xs, zs)
        fx, fz = gx.ravel(), gz.ravel()
        fy = np.where(fx < 30.0, 14.0, 9.0)
        pts_u = np.column_stack([fx, fy, fz]).astype(np.float32)

        planes_u = cga_builder._solve_lidar_roof_planes(pts_u, fp_u, fp_u, min_y_floor=2.0, clip_to_footprint=True)
        self.assertEqual(len(planes_u), 2)
        hi_p = max(planes_u, key=lambda p: float(p[0][1]))
        lo_p = min(planes_u, key=lambda p: float(p[0][1]))
        # High roof area should be ~30*12 = 360 m^2, low terrace ~6*12 = 72 m^2 (centroid midpoint would give 288 vs 144)
        self.assertGreater(float(hi_p[4].area), 340.0)
        self.assertLess(float(lo_p[4].area), 90.0)
        self.assertGreater(float(lo_p[4].area), 55.0)

        # 2. Dense 10-plane pitched roof: must NOT extrapolate a single tilted plane across the whole footprint
        fp_d = Polygon([(0.0, 0.0), (40.0, 0.0), (40.0, 20.0), (0.0, 20.0)])
        xs2 = np.arange(0.25, 39.8, 0.35, dtype=np.float64)
        zs2 = np.arange(0.25, 19.8, 0.35, dtype=np.float64)
        gx2, gz2 = np.meshgrid(xs2, zs2)
        fx2, fz2 = gx2.ravel(), gz2.ravel()
        # 5 sawtooth gables across X (10 distinct tilted planes, peak-to-eave = 2.0m)
        phase = np.mod(fx2, 8.0)
        fy2 = 10.0 + 2.0 * (1.0 - np.abs(phase - 4.0) / 4.0)
        pts_d = np.column_stack([fx2, fy2, fz2]).astype(np.float32)
        planes_d = cga_builder._solve_lidar_roof_planes(pts_d, fp_d, fp_d, min_y_floor=2.0, clip_to_footprint=True)
        self.assertGreaterEqual(len(planes_d), 1)
        for o_p, u_p, v_p, _, g_uv in planes_d:
            ys_v = [float((o_p + u * u_p + v * v_p)[1]) for u, v in g_uv.exterior.coords]
            self.assertLessEqual(max(ys_v) - min(ys_v), 3.0, f"Giant extrapolated wedge ramp detected: dy={max(ys_v)-min(ys_v):.2f}m")


if __name__ == "__main__":
    unittest.main()
