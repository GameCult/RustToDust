#!/usr/bin/env python3
"""
Focused unit tests for the Cut 43c (Cut 2) Class-2-LiDAR-fitted planar street
partitioner (`bake_sion_streets_planar.py`):
  - Single-authority H_c2 fitting, 3.5 cm asphalt crown, Stade pitch & islands
  - Exact 3-face Valais granite curb profile & normals
  - Zero crosswalk flags on Old Town streets
  - Paved OBJEKTART 15/16 Old Town alleys & stepped kun==900 stone stairs
  - Fork 1 = A octagonal Valais granite bollards across < 3.2 m alley mouths
  - Strict zero building-penetrating carriageway triangles
"""

from __future__ import annotations

from pathlib import Path
import sys
import unittest

import numpy as np
from shapely.geometry import LineString, Polygon

sys.path.insert(0, str(Path(__file__).resolve().parent))
import bake_sion_streets_planar as bsp  # noqa: E402


def _make_flat_field(base_y: float = 10.0) -> bsp.LidarGroundField:
    g = np.full((bsp.C2_GRID_RES, bsp.C2_GRID_RES), base_y, dtype=np.float32)
    return bsp.LidarGroundField(g, g.copy(), np.ones_like(g, dtype=bool))


def _make_edge(uid: int, pts: list[tuple[float, float]], obj: int, old_town: bool, road_surf: int, kreisel: int = 1) -> dict:
    hw, sw, _, has_cl, has_el = bsp.ROAD_SPECS[obj]
    base_feat = 0
    if has_cl and road_surf == bsp.SURF_ASPHALT:
        base_feat |= bsp.FEAT_DASHED_CENTERLINE
    if has_el and road_surf == bsp.SURF_ASPHALT:
        base_feat |= bsp.FEAT_CONTINUOUS_EDGE_LINE
    return {
        "uid": uid,
        "obj": obj,
        "kun": 100,
        "stufe": 0,
        "kreisel": kreisel,
        "name": "Rue du Grand-Pont" if old_town else "Avenue de France",
        "coords": np.asarray(pts, dtype=np.float64),
        "hw": hw,
        "sw": sw,
        "old_town": old_town,
        "road_surf": road_surf,
        "base_feat": base_feat,
    }


class TestSionPlanarStreetsCut43c(unittest.TestCase):
    def test_extruded_curb_profile_three_faces_rise_and_normals(self) -> None:
        tb = bsp.TileStreetBuilder(8, 8)
        g0 = np.array([0.0, 10.0, 0.0], dtype=np.float64)
        g1 = np.array([0.0, 10.0, 5.0], dtype=np.float64)
        n = np.array([1.0, 0.0], dtype=np.float64)

        cop0, cop1 = bsp._emit_granite_curb_profile(
            tb, g0, g1, n, n, bsp.CURB_RISE_M, bsp.CURB_RISE_M,
            0.0, 5.0, 40, add_collision=False,
        )
        self.assertEqual(len(tb.r_tris), 6)
        self.assertTrue(all(s == bsp.SURF_GRANITE_CURB for s in tb.r_surf))
        self.assertAlmostEqual(float(cop0[1] - g0[1]), 0.14, places=3)
        self.assertAlmostEqual(float(cop1[1] - g1[1]), 0.14, places=3)
        self.assertAlmostEqual(float(cop0[0] - g0[0]), 0.19, places=3)

        def _tri_n(tri):
            a, b, c = tri
            nv = np.cross(b - a, c - a)
            return nv / max(1e-9, float(np.linalg.norm(nv)))

        n_riser = _tri_n(tb.r_tris[0])
        n_chamfer = _tri_n(tb.r_tris[2])
        n_coping = _tri_n(tb.r_tris[4])
        self.assertLess(float(n_riser[0]), -0.85)
        self.assertGreater(float(n_riser[1]), 0.05)
        self.assertLess(float(n_chamfer[0]), -0.5)
        self.assertGreater(float(n_chamfer[1]), 0.5)
        self.assertGreater(float(n_coping[1]), 0.99)

    def test_old_town_zero_crosswalks_and_paved_alleys(self) -> None:
        self.assertFalse(bsp._should_emit_crosswalk(bsp.SURF_OLD_TOWN_PAVES, True, 9, 6.0))
        self.assertFalse(bsp._should_emit_crosswalk(bsp.SURF_ASPHALT, True, 8, 10.0))
        self.assertFalse(bsp._should_emit_crosswalk(bsp.SURF_ASPHALT, False, 9, 4.0))
        self.assertTrue(bsp._should_emit_crosswalk(bsp.SURF_ASPHALT, False, 8, 10.0))

        field = _make_flat_field(10.0)
        ot_edges = [
            _make_edge(0, [(-30.0, 0.0), (0.0, 0.0)], obj=9, old_town=True, road_surf=bsp.SURF_OLD_TOWN_PAVES),
            _make_edge(1, [(0.0, 0.0), (30.0, 0.0)], obj=9, old_town=True, road_surf=bsp.SURF_OLD_TOWN_PAVES),
        ]
        alleys = [{"line": LineString([(0.0, 0.0), (0.0, 18.0)]), "hw": 1.4, "obj": 16, "old_town": True}]
        res = bsp.build_planar_streets(
            field, ot_edges, alleys, [], [], [], [], [], [], None, emit_collision=False,
        )
        cw_flags = bsp.FEAT_CROSSWALK_A | bsp.FEAT_CROSSWALK_B
        ot_cw_tris = sum(1 for tb in res["tiles"].values() for f in tb.r_feat if (f & cw_flags) != 0)
        ot_pave_tris = sum(1 for tb in res["tiles"].values() for s in tb.r_surf if s == bsp.SURF_OLD_TOWN_PAVES)
        self.assertEqual(ot_cw_tris, 0)
        self.assertGreater(ot_pave_tris, 0)
        self.assertEqual(res["n_alleys_ot"], 1)

    def test_building_clipped_carriageway_and_fork1a_bollards_and_stairs(self) -> None:
        field = _make_flat_field(12.0)
        # Main street along Z=0, narrow 2.4 m Old Town alley heading north from (0, 0) to (0, 20)
        bldg_l = Polygon([(-12.0, 2.0), (-1.2, 2.0), (-1.2, 18.0), (-12.0, 18.0)])
        bldg_r = Polygon([(1.2, 2.0), (12.0, 2.0), (12.0, 18.0), (1.2, 18.0)])
        # Intruding building right next to main carriageway
        edges = [_make_edge(0, [(-20.0, 0.0), (20.0, 0.0)], obj=8, old_town=False, road_surf=bsp.SURF_ASPHALT)]
        alleys = [{"line": LineString([(0.0, 0.0), (0.0, 20.0)]), "hw": 1.4, "obj": 16, "old_town": True}]
        stairs = [LineString([(30.0, 0.0), (30.0, 10.0)])]
        res = bsp.build_planar_streets(
            field, edges, alleys, stairs, [], [bldg_l, bldg_r], [], [], [], None, emit_collision=True,
        )
        # 0 building penetration on carriageways
        self.assertEqual(float(res["poly_cw"].intersection(bldg_l).area), 0.0)
        self.assertEqual(float(res["poly_cw"].intersection(bldg_r).area), 0.0)
        # Fork 1 = A bollards placed inside 2.4 m (< 3.2 m) Old Town alley mouth
        self.assertGreaterEqual(res["n_bollards"], 1)
        # Stepped kun==900 stairs emitted
        self.assertEqual(res["n_stairs"], 1)
        # Real 3-face Valais granite curbs emitted along carriageway <-> sidewalk
        curb_tris = sum(1 for tb in res["tiles"].values() for s in tb.r_surf if s == bsp.SURF_GRANITE_CURB)
        self.assertGreater(curb_tris, 0)

    def test_rstr_v1_roundabout_constants(self) -> None:
        self.assertEqual(bsp.SURF_ROUNDABOUT_ISLAND, 8)
        self.assertEqual(bsp.FEAT_ROUNDABOUT_MARKING, 1 << 7)

    def test_rail_bridge_emits_girder_soffit_and_ballast_shoulders(self) -> None:
        # Regression for Cut 67b Bug 5: rail bridge across water must emit solid girder sides + downward soffit,
        # and ground-level rail segments must emit sloped ballast shoulder skirts.
        field = _make_flat_field(8.0)
        water_2048 = np.zeros((2048, 2048), dtype=bool)
        # Water channel covering X in [-20, 20], Z near 0
        ix0 = int((-20.0 + bsp.HALF_EXTENT_M) / bsp.ARENA_SIZE_M * 2047)
        ix1 = int((20.0 + bsp.HALF_EXTENT_M) / bsp.ARENA_SIZE_M * 2047)
        iz0 = int((-10.0 + bsp.HALF_EXTENT_M) / bsp.ARENA_SIZE_M * 2047)
        iz1 = int((10.0 + bsp.HALF_EXTENT_M) / bsp.ARENA_SIZE_M * 2047)
        water_2048[iz0:iz1, ix0:ix1] = True
        # Dip lidar field inside river channel so bridge deck elevates above channel
        gx0 = int((-15.0 + bsp.HALF_EXTENT_M) / bsp.C2_CELL_M)
        gx1 = int((15.0 + bsp.HALF_EXTENT_M) / bsp.C2_CELL_M)
        gz0 = int((-10.0 + bsp.HALF_EXTENT_M) / bsp.C2_CELL_M)
        gz1 = int((10.0 + bsp.HALF_EXTENT_M) / bsp.C2_CELL_M)
        field.smooth[gz0:gz1, gx0:gx1] = 2.0
        field.raw[gz0:gz1, gx0:gx1] = 2.0

        rail = np.array([[-60.0, 0.0], [60.0, 0.0]], dtype=np.float64)
        res = bsp.build_planar_streets(
            field, [], [], [], [], [], [], [], [rail], None, water_mask_2048=water_2048, emit_collision=True
        )
        girder_tris = 0
        soffit_tris = 0
        ballast_skirt_tris = 0
        for tb in res["tiles"].values():
            for tri, surf, feat in zip(tb.r_tris, tb.r_surf, tb.r_feat):
                if (feat & bsp.FEAT_OUTER_SKIRT) == 0:
                    continue
                cr = np.cross(tri[1] - tri[0], tri[2] - tri[0])
                nlen = float(np.linalg.norm(cr))
                if nlen <= 1e-6:
                    continue
                ny = float(cr[1]) / nlen
                if surf == bsp.SURF_GRANITE_CURB:
                    if ny < -0.5:
                        soffit_tris += 1
                    elif abs(ny) < 0.25:
                        girder_tris += 1
                elif surf == bsp.SURF_RAIL_BALLAST:
                    ballast_skirt_tris += 1

        self.assertGreater(girder_tris, 0, "Expected vertical bridge girder side triangles across water span")
        self.assertGreater(soffit_tris, 0, "Expected downward-facing bridge soffit triangles across water span")
        self.assertGreater(ballast_skirt_tris, 0, "Expected ground-level rail ballast shoulder skirt triangles")


if __name__ == "__main__":
    unittest.main()
