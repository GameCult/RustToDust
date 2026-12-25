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
        non_skirt = [t for t, f in zip(tb.r_tris, tb.r_feat) if (f & bsp.FEAT_OUTER_SKIRT) == 0]
        skirt = [t for t, f in zip(tb.r_tris, tb.r_feat) if (f & bsp.FEAT_OUTER_SKIRT) != 0]
        self.assertEqual(len(non_skirt), 6)
        self.assertEqual(len(skirt), 4)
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

    @staticmethod
    def _measure_horiz_overlap_m2(tiles: dict) -> tuple[float, int]:
        from shapely.strtree import STRtree

        overlap_a = 0.0
        pairs = 0
        # Measure strictly within each tile: adjacent tiles intentionally overlap by
        # TILE_SEAM_OVERLAP_M (10 mm each side) to prevent int16 quantization skybox slits.
        for tb in tiles.values():
            polys = []
            for tri, surf, feat in zip(tb.r_tris, tb.r_surf, tb.r_feat):
                if (feat & bsp.FEAT_OUTER_SKIRT) != 0 or surf == bsp.SURF_GRANITE_CURB:
                    continue
                cr = np.cross(tri[1] - tri[0], tri[2] - tri[0])
                nlen = float(np.linalg.norm(cr))
                if nlen <= 1e-6 or float(cr[1]) / nlen < 0.30:
                    continue
                p = Polygon([(tri[0][0], tri[0][2]), (tri[1][0], tri[1][2]), (tri[2][0], tri[2][2])])
                if p.is_valid and p.area > 1e-4:
                    polys.append(p)
            if len(polys) < 2:
                continue
            tree = STRtree(polys)
            for i, pi in enumerate(polys):
                for j in tree.query(pi):
                    j = int(j)
                    if j <= i:
                        continue
                    pj = polys[j]
                    if pi.intersects(pj):
                        a = float(pi.intersection(pj).area)
                        if a > 1e-4:
                            overlap_a += a
                            pairs += 1
        return overlap_a, pairs

    def test_stairs_subtracted_from_decks_zero_xz_overlap(self) -> None:
        field = _make_flat_field(10.0)
        ot_edges = [
            _make_edge(0, [(-20.0, 0.0), (20.0, 0.0)], obj=9, old_town=True, road_surf=bsp.SURF_OLD_TOWN_PAVES),
        ]
        plaza = [(Polygon([(-10.0, -10.0), (10.0, -10.0), (10.0, 10.0), (-10.0, 10.0)]), bsp.SURF_PLAZA_PAVES)]
        stairs = [LineString([(0.0, -8.0), (0.0, 8.0)])]
        res = bsp.build_planar_streets(
            field, ot_edges, [], stairs, plaza, [], [], [], [], None, emit_collision=False,
        )
        self.assertEqual(res["n_stairs"], 1)
        ov_a, ov_p = self._measure_horiz_overlap_m2(res["tiles"])
        self.assertLess(ov_a, 0.01, f"Expected 0 stair-vs-deck overlap, got {ov_a:.4f} m^2 ({ov_p} pairs)")

    def test_parallel_ground_rail_dissolved_and_crossing_disjoint(self) -> None:
        field = _make_flat_field(10.0)
        # 3 parallel tracks 3.6 m apart (< 2 * 2.35 m ballast width!) crossing an asphalt road + plaza
        rails = [
            np.array([[-40.0, -3.6], [40.0, -3.6]], dtype=np.float64),
            np.array([[-40.0, 0.0], [40.0, 0.0]], dtype=np.float64),
            np.array([[-40.0, 3.6], [40.0, 3.6]], dtype=np.float64),
        ]
        edges = [_make_edge(0, [(0.0, -30.0), (0.0, 30.0)], obj=8, old_town=False, road_surf=bsp.SURF_ASPHALT)]
        plaza = [(Polygon([(12.0, -10.0), (28.0, -10.0), (28.0, 10.0), (12.0, 10.0)]), bsp.SURF_PLAZA_PAVES)]
        res = bsp.build_planar_streets(
            field, edges, [], [], plaza, [], [], [], rails, None, emit_collision=True,
        )
        ov_a, ov_p = self._measure_horiz_overlap_m2(res["tiles"])
        self.assertLess(ov_a, 0.01, f"Expected 0 rail-vs-rail / rail-vs-deck overlap, got {ov_a:.4f} m^2 ({ov_p} pairs)")
        surfs = {s for tb in res["tiles"].values() for s in tb.r_surf}
        self.assertIn(bsp.SURF_RAIL_BALLAST, surfs)
        self.assertIn(bsp.SURF_STEEL_RAIL_TIMBER, surfs)
        self.assertIn(bsp.SURF_ASPHALT, surfs)
        self.assertIn(bsp.SURF_PLAZA_PAVES, surfs)

    def test_setback_cdt_voronoi_no_overlap_and_surface_inheritance(self) -> None:
        import tempfile
        import bake_sion_retaining_walls as bsrw

        # Synthetic domain strictly OUTSIDE legacy OLD_TOWN box (e.g. X in [200..260], Z in [200..260])
        hm = np.full((bsp.C2_GRID_RES, bsp.C2_GRID_RES), 10.0, dtype=np.float32)
        h_urban = hm.copy()
        deck_cov = np.zeros((bsp.C2_GRID_RES, bsp.C2_GRID_RES), dtype=bool)
        deck_y = np.full((bsp.C2_GRID_RES, bsp.C2_GRID_RES), np.nan, dtype=np.float32)
        deck_surf = np.full((bsp.C2_GRID_RES, bsp.C2_GRID_RES), 255, dtype=np.uint8)
        bldg_mask = np.zeros((bsp.C2_GRID_RES, bsp.C2_GRID_RES), dtype=bool)

        def _wx_to_ix(x: float) -> int:
            return int((x + bsp.HALF_EXTENT_M) / bsp.C2_CELL_M)

        # Diagonal Old Town cobble road on west [204..210], Plaza on east [226..234], Sidewalk on north [242..248]
        for x0, x1, surf in ((204.0, 210.0, bsp.SURF_OLD_TOWN_PAVES), (226.0, 234.0, bsp.SURF_PLAZA_PAVES), (242.0, 248.0, bsp.SURF_SIDEWALK_GRANITE)):
            ix0, ix1 = _wx_to_ix(x0), _wx_to_ix(x1)
            iz0, iz1 = _wx_to_ix(204.0), _wx_to_ix(236.0)
            deck_cov[iz0:iz1, ix0:ix1] = True
            deck_y[iz0:iz1, ix0:ix1] = 10.0
            deck_surf[iz0:iz1, ix0:ix1] = surf

        # Small building on the south edge to close morphological envelope
        bldg_mask[_wx_to_ix(230.0):_wx_to_ix(236.0), _wx_to_ix(212.0):_wx_to_ix(224.0)] = True
        paved_excl = (
            Polygon([(204.0, 204.0), (210.0, 204.0), (210.0, 236.0), (204.0, 236.0)])
            .union(Polygon([(226.0, 204.0), (234.0, 204.0), (234.0, 236.0), (226.0, 236.0)]))
            .union(Polygon([(242.0, 204.0), (248.0, 204.0), (248.0, 236.0), (242.0, 236.0)]))
        )
        with tempfile.TemporaryDirectory() as tmp:
            per_tile, apron_mask, _stats = bsrw._build_urban_setback_aprons(
                Path(tmp), hm, h_urban, deck_cov, deck_y, deck_surf, bldg_mask,
                paved_excl_poly=paved_excl,
            )
        self.assertGreater(len(per_tile), 0)
        self.assertTrue(np.any(apron_mask))
        # Verify emitted setback tris inherit OLD_TOWN_PAVES, PLAZA_PAVES, and SIDEWALK_GRANITE via Voronoi
        # and have 0 self-overlap
        from shapely.strtree import STRtree

        emitted_surfs = set()
        polys = []
        for b in per_tile.values():
            for tri, s, feat, hw in zip(b["r_tris"], b["r_surf"], b["r_c1"], b["r_hw"]):
                if hw != bsrw.SETBACK_APRON_HW_DM or (int(feat) & bsp.FEAT_OUTER_SKIRT) != 0:
                    continue
                emitted_surfs.add(int(s))
                p = Polygon([(tri[0][0], tri[0][2]), (tri[1][0], tri[1][2]), (tri[2][0], tri[2][2])])
                if p.is_valid and p.area > 1e-4:
                    polys.append(p)
        self.assertIn(bsp.SURF_OLD_TOWN_PAVES, emitted_surfs)
        self.assertIn(bsp.SURF_PLAZA_PAVES, emitted_surfs)
        self.assertIn(bsp.SURF_SIDEWALK_GRANITE, emitted_surfs)
        tree = STRtree(polys)
        ov_a = 0.0
        for i, pi in enumerate(polys):
            for j in tree.query(pi):
                j = int(j)
                if j > i and pi.intersects(polys[j]):
                    ov_a += float(pi.intersection(polys[j]).area)
        self.assertLess(ov_a, 0.01, f"Expected 0 self-overlap among setback CDT tris, got {ov_a:.4f} m^2")

    def test_water_crossing_road_bridge_continuous_deck_and_piers(self) -> None:
        # 60 m road bridge crossing a 44 m river channel where riverbed drops 7 m below banks
        g = np.full((bsp.C2_GRID_RES, bsp.C2_GRID_RES), 9.0, dtype=np.float32)
        ix_lo = int((-22.0 + bsp.HALF_EXTENT_M) / bsp.C2_CELL_M)
        ix_hi = int((22.0 + bsp.HALF_EXTENT_M) / bsp.C2_CELL_M)
        g[:, ix_lo:ix_hi] = 2.0  # riverbed at y=2.0 m, banks at y=9.0 m
        field = bsp.LidarGroundField(g, g.copy(), np.ones_like(g, dtype=bool))

        water_poly = Polygon([(-22.0, -40.0), (22.0, -40.0), (22.0, 40.0), (-22.0, 40.0)])
        br_edge = _make_edge(0, [(-30.0, 0.0), (30.0, 0.0)], obj=9, old_town=False, road_surf=bsp.SURF_ASPHALT)
        br_edge["kun"] = 200
        br_edge["stufe"] = 1
        br_edge["z3d"] = np.array([9.0, 9.0], dtype=np.float64)

        res = bsp.build_planar_streets(
            field, [br_edge], [], [], [], [], [water_poly], [], [], None, emit_collision=True,
        )
        self.assertEqual(res["n_road_bridges"], 1)
        self.assertFalse(res["poly_road_bridge"].is_empty)
        # Verify continuous asphalt deck triangles exist right over the river center (|x| < 10) at bank height (~9 m)
        mid_deck_ys = []
        struct_tris = 0
        for tb in res["tiles"].values():
            for tri, surf, hw in zip(tb.r_tris, tb.r_surf, tb.r_hw_dm):
                mx = float(tri[:, 0].mean())
                my = float(tri[:, 1].mean())
                if surf == bsp.SURF_ASPHALT and abs(mx) < 10.0:
                    mid_deck_ys.append(my)
                if hw == bsp.BRIDGE_STRUCT_HW_DM:
                    struct_tris += 1
        self.assertGreater(len(mid_deck_ys), 0, "Expected continuous asphalt bridge deck over river center")
        self.assertGreater(min(mid_deck_ys), 8.5, f"Bridge deck sagged into river: min_y={min(mid_deck_ys):.2f}")
        self.assertGreater(struct_tris, 40, "Expected bridge parapets, girders, soffit, abutments, and river piers")

    def test_fill_urban_terrain_pits_raises_enclosed_pit_only(self) -> None:
        # 512x512 grid (256 m x 256 m @ 0.5 m) with a 3.5 m deep enclosed urban pit + a river channel
        g = np.full((512, 512), 10.0, dtype=np.float32)
        g[180:210, 180:210] = 6.5  # 15m x 15m enclosed 3.5 m pit
        g[350:390, :] = 3.0        # river channel (should NOT be filled when masked as water)
        w2048 = np.zeros((512, 512), dtype=bool)
        w2048[350:390, :] = True
        urb = np.ones((512, 512), dtype=bool)

        filled, reps = bsp.fill_urban_terrain_pits(g, water_mask_2048=w2048, urban_ref_mask_05m=urb, cell_m=0.5)
        self.assertGreaterEqual(len(reps), 1)
        self.assertGreater(float(filled[195, 195]), 9.2, "Enclosed urban pit should be raised smoothly to rim")
        self.assertAlmostEqual(float(filled[370, 256]), 3.0, places=3, msg="Water channel must never be filled")

    def test_signature_inlays_and_tourbillon_cobbled_path(self) -> None:
        field = _make_flat_field(28.0)
        # Place de la Planta plaza + Rue du Grand-Pont edge + Tourbillon path
        planta_poly = Polygon([(-420.0, -130.0), (-350.0, -130.0), (-350.0, -60.0), (-420.0, -60.0)])
        gp_edge = _make_edge(0, [(-182.0, -310.0), (-176.0, -370.0)], obj=9, old_town=True, road_surf=bsp.SURF_OLD_TOWN_PAVES)
        bldg_l = Polygon([(-195.0, -365.0), (-186.0, -365.0), (-186.0, -315.0), (-195.0, -315.0)])
        bldg_r = Polygon([(-172.0, -365.0), (-162.0, -365.0), (-162.0, -315.0), (-172.0, -315.0)])

        res = bsp.build_planar_streets(
            field, [gp_edge], [], [], [(planta_poly, bsp.SURF_PLAZA_PAVES)],
            [bldg_l, bldg_r], [], [], [], None,
            emit_collision=True, emit_tourbillon_path=True,
        )
        self.assertGreater(res["n_inlays"], 100, "Expected Planta diagonal bands & Grand-Pont diamond inlays")
        self.assertGreater(res["n_tourbillon_tris"], 400, "Expected Tourbillon cobbled path, walls & handrail")
        ov_a, ov_p = self._measure_horiz_overlap_m2(res["tiles"])
        self.assertLess(ov_a, 0.01, f"Expected 0 inlay-vs-deck overlap, got {ov_a:.4f} m^2 ({ov_p} pairs)")
        surfs = {s for tb in res["tiles"].values() for s in tb.r_surf}
        self.assertIn(bsp.SURF_OLD_TOWN_PAVES, surfs)
        self.assertIn(bsp.SURF_GRANITE_CURB, surfs)
        self.assertIn(bsp.SURF_STEEL_RAIL_TIMBER, surfs)

        # Verify Tourbillon mountain footpath sculpts rising right limestone cliff & open left slope
        # and tags all footpath triangles with FEAT_OUTER_SKIRT so Cut 3 retaining walls never kink beside it.
        hm_test = np.full((bsp.C2_GRID_RES, bsp.C2_GRID_RES), 156.0, dtype=np.float32)
        field_t = bsp.LidarGroundField(hm_test.copy(), hm_test.copy(), np.ones_like(hm_test, dtype=bool))
        tiles_t = {(tx, tz): bsp.TileStreetBuilder(tx, tz) for tz in range(bsp.TILE_GRID) for tx in range(bsp.TILE_GRID)}
        n_tp, _ = bsp._emit_tourbillon_cobbled_path(tiles_t, field_t, hm_05m=hm_test, emit_collision=True)
        self.assertGreater(n_tp, 400)
        for tb in tiles_t.values():
            for feat in tb.r_feat:
                self.assertNotEqual(feat & bsp.FEAT_OUTER_SKIRT, 0, "Tourbillon footpath must carry FEAT_OUTER_SKIRT")
        # Check cross-section at s=6 m along Tourbillon descent: right (+5 m) rises > +2 m, left (-5 m) stays <= 0 m
        import math as _m
        yaw = _m.radians(257.544)
        fx, fz = _m.sin(yaw), -_m.cos(yaw)
        rx, rz = -fz, fx
        cx, cz = 241.351 + fx * 6.0, -512.0 + fz * 6.0
        def _sh(x: float, z: float) -> float:
            ix = int(round((x + bsp.HALF_EXTENT_M) / bsp.C2_CELL_M))
            iz = int(round((z + bsp.HALF_EXTENT_M) / bsp.C2_CELL_M))
            return float(hm_test[iz, ix])
        yc = _sh(cx, cz)
        yr = _sh(cx + rx * 5.0, cz + rz * 5.0)
        yl = _sh(cx - rx * 5.0, cz - rz * 5.0)
        self.assertGreater(yr - yc, 2.5, f"Expected rising right limestone cliff, got yr-yc={yr - yc:.2f} m")
        self.assertLess(yl - yc, 0.25, f"Expected open left slope, got yl-yc={yl - yc:.2f} m")


if __name__ == "__main__":
    unittest.main()
