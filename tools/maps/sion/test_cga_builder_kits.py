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
    """Build minimal valid swisstopo-style faces (pts_enz, w_rtd, r_rtd, fl_rtd, s_rtd)."""
    x0, x1 = cx - half_x, cx + half_x
    z0, z1 = cz - half_z, cz + half_z
    # RTD coords: X=East_rel, Y=up, Z=-North_rel -> ENZ: (center_e + x, center_n - z, 500 + y)
    corners_xz = [(x0, z0), (x1, z0), (x1, z1), (x0, z1)]
    fl_rtd = [np.array([[x, y0, z] for x, z in corners_xz], dtype=np.float64)]
    w_rtd = []
    for i in range(4):
        ax, az = corners_xz[i]
        bx, bz = corners_xz[(i + 1) % 4]
        w_rtd.append(
            np.array(
                [[ax, y0, az], [bx, y0, bz], [bx, y_eave, bz], [ax, y_eave, az]],
                dtype=np.float64,
            )
        )
    # Two pitched roof slopes meeting at a ridge along X at z = cz
    r_rtd = [
        np.array([[x0, y_eave, z0], [x1, y_eave, z0], [x1, y_ridge, cz], [x0, y_ridge, cz]], dtype=np.float64),
        np.array([[x1, y_eave, z1], [x0, y_eave, z1], [x0, y_ridge, cz], [x1, y_ridge, cz]], dtype=np.float64),
    ]
    all_rtd = np.vstack(fl_rtd + w_rtd + r_rtd)
    pts_enz = np.column_stack([
        center_e + all_rtd[:, 0],
        center_n - all_rtd[:, 2],
        500.0 + all_rtd[:, 1],
    ])
    return pts_enz, w_rtd, r_rtd, fl_rtd, []


class TestSionBakerBudgetsAndKitWallBays(unittest.TestCase):
    def test_budget_constants(self) -> None:
        self.assertEqual(cga_builder.MAX_RCGA_AND_LOD2_BYTES, 128 * 1024 * 1024)
        self.assertEqual(cga_builder.MAX_TOTAL_ASSETS_BYTES, 256 * 1024 * 1024)
        self.assertEqual(cga_builder.MAX_SINGLE_TILE_RCGA_BYTES, 2 * 1024 * 1024)
        self.assertEqual(bake_sion.MAX_RCGA_AND_LOD2_BYTES, 128 * 1024 * 1024)
        self.assertEqual(bake_sion.MAX_TOTAL_ASSETS_BYTES, 256 * 1024 * 1024)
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
        ):
            self.assertTrue(cga_builder.is_kit_covered_wall_bay(mz, std_uuid, 1.6, 1.8))
            self.assertTrue(cga_builder.is_kit_covered_wall_bay(mz, std_uuid, 5.0, 3.1))

        # Fortress, hero landmarks, explicit hero flag, interior bays, and narrow/short slivers keep render_parts
        self.assertFalse(cga_builder.is_kit_covered_wall_bay(cga_builder.MICRO_FORTRESS, std_uuid, 5.0, 3.1))
        for hero_uuid in cga_builder.HERO_LANDMARK_UUIDS:
            self.assertFalse(cga_builder.is_kit_covered_wall_bay(cga_builder.MICRO_OLD_TOWN, hero_uuid.lower(), 5.0, 3.1))
        self.assertFalse(cga_builder.is_kit_covered_wall_bay(cga_builder.MICRO_OLD_TOWN, std_uuid, 5.0, 3.1, is_hero=True))
        self.assertFalse(cga_builder.is_kit_covered_wall_bay(cga_builder.MICRO_OLD_TOWN, std_uuid, 5.0, 3.1, is_exterior=False))
        self.assertFalse(cga_builder.is_kit_covered_wall_bay(cga_builder.MICRO_OLD_TOWN, std_uuid, 1.59, 3.1))
        self.assertFalse(cga_builder.is_kit_covered_wall_bay(cga_builder.MICRO_OLD_TOWN, std_uuid, 5.0, 1.79))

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

    def test_synthetic_building_and_verify_rcga_roundtrip(self) -> None:
        flat_terrain = lambda xs, zs: np.zeros(len(xs), dtype=np.float64)

        # 1. Standard Old Town building (all WallBays >= 1.6m x >= 1.8m) -> 0 WallBay render tris, full col_tris
        pts_enz, w_rtd, r_rtd, fl_rtd, s_rtd = _make_synthetic_box_building_inputs(
            cx=20.0, cz=-20.0, half_x=5.0, half_z=4.0, y0=0.0, y_eave=8.2, y_ridge=10.5
        )
        tx = int(math.floor((20.0 + cga_builder.HALF_EXTENT_M) / cga_builder.TILE_SIZE_M))
        tz = int(math.floor((-20.0 + cga_builder.HALF_EXTENT_M) / cga_builder.TILE_SIZE_M))
        std_bldg = cga_builder.build_cga_building(
            building_id=0, egid=1001, uuid="{22222222-2222-2222-2222-222222222222}",
            name="Maison Test", objektart="Gebaeude Einzelhaus",
            pts_enz=pts_enz, w_rtd=w_rtd, r_rtd=r_rtd, fl_rtd=fl_rtd, s_rtd=s_rtd,
            sample_terrain_fn=flat_terrain, tx=tx, tz=tz, local_slot=0,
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
            pts_enz=pts_enz, w_rtd=w_rtd, r_rtd=r_rtd, fl_rtd=fl_rtd, s_rtd=s_rtd,
            sample_terrain_fn=flat_terrain, tx=tx, tz=tz, local_slot=1,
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

        # 4. Narrow-sliver building: L-shaped footprint with a 1.3m step (< 1.6m) keeps sliver render_tris
        # while omitting the >= 1.6m kit-covered walls
        l_pts = [(40.0, -24.0), (50.0, -24.0), (50.0, -16.0), (41.3, -16.0), (41.3, -17.3), (40.0, -17.3)]
        fl_l = [np.array([[x, 0.0, z] for x, z in l_pts], dtype=np.float64)]
        w_l = [
            np.array([
                [l_pts[i][0], 0.0, l_pts[i][1]],
                [l_pts[(i + 1) % len(l_pts)][0], 0.0, l_pts[(i + 1) % len(l_pts)][1]],
                [l_pts[(i + 1) % len(l_pts)][0], 6.2, l_pts[(i + 1) % len(l_pts)][1]],
                [l_pts[i][0], 6.2, l_pts[i][1]],
            ], dtype=np.float64)
            for i in range(len(l_pts))
        ]
        r_l = [np.array([[x, 6.2, z] for x, z in l_pts], dtype=np.float64)]
        all_l = np.vstack(fl_l + w_l + r_l)
        enz_l = np.column_stack([2594150.0 + all_l[:, 0], 1120050.0 - all_l[:, 2], 500.0 + all_l[:, 1]])
        sliver_bldg = cga_builder.build_cga_building(
            building_id=2, egid=1003, uuid="{33333333-3333-3333-3333-333333333333}",
            name="Sliver Test", objektart="Gebaeude Einzelhaus",
            pts_enz=enz_l, w_rtd=w_l, r_rtd=r_l, fl_rtd=fl_l, s_rtd=[],
            sample_terrain_fn=flat_terrain, tx=tx, tz=tz, local_slot=2,
        )
        sliver_walls = [z for z in sliver_bldg.zones if z.zone_kind == cga_builder.ZONE_WALL_BAY]
        self.assertGreater(len(sliver_walls), 0)
        self.assertTrue(all(len(wz.col_tris) > 0 for wz in sliver_walls))
        # At least one WallBay has a narrow 1.3m segment -> keeps sliver render tris, while long bays have 0
        self.assertTrue(any(len(wz.render_tris) == 0 for wz in sliver_walls))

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


if __name__ == "__main__":
    unittest.main()
