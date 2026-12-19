#!/usr/bin/env python3
"""
Focused unit tests for Sion roadbed grade solver, 3-face Valais granite curbs,
Old Town crosswalk gating, and building-clipped carriageways (cut-41a).
"""

from __future__ import annotations

import math
from pathlib import Path
import sys
import unittest

import numpy as np
from shapely.geometry import Polygon
from shapely.strtree import STRtree

sys.path.insert(0, str(Path(__file__).resolve().parent))
import bake_sion  # noqa: E402
import bake_sion_streets_props as bsp  # noqa: E402


def _make_noisy_hm(base_y: float = 10.0, bump_amp: float = 0.35) -> np.ndarray:
    """Create a 6145x6145 heightmap with synthetic sinusoidal bumps near the origin."""
    hm = np.full((bake_sion.GRID_RES, bake_sion.GRID_RES), base_y, dtype=np.float32)
    # Perturb a 200x200m patch around (0, 0) (center index 3072)
    c = bake_sion.GRID_RES // 2
    r = 220
    xs = (np.arange(c - r, c + r) - c) * 0.5
    zs = (np.arange(c - r, c + r) - c) * 0.5
    gx, gz = np.meshgrid(xs, zs)
    hm[c - r : c + r, c - r : c + r] = (
        base_y
        + 0.02 * gx
        + bump_amp * np.sin(gx * 0.55) * np.cos(gz * 0.45)
    ).astype(np.float32)
    return hm


def _make_edge(uid: int, pts: list[tuple[float, float]], obj: int, old_town: bool, road_surf: int) -> dict:
    hw, sw, tb, has_cl, has_el = bsp.ROAD_SPECS[obj]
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
        "kreisel": 0,
        "name": "Rue du Grand-Pont" if old_town else "Avenue de France",
        "coords": np.asarray(pts, dtype=np.float64),
        "z0": 10.0,
        "z1": 10.0,
        "dz_max": 0.0,
        "hw": hw,
        "sw": sw,
        "tier_bias": tb,
        "old_town": old_town,
        "road_surf": road_surf,
        "base_feat": base_feat,
    }


class TestSionRoadsCut41a(unittest.TestCase):
    def test_roadbed_solver_zero_steps_across_junction_boundaries(self) -> None:
        hm = _make_noisy_hm(base_y=12.0, bump_amp=0.45)
        # 3-way T-junction at (0, 0)
        edges = [
            _make_edge(0, [(-40.0, 0.0), (0.0, 0.0)], obj=8, old_town=False, road_surf=bsp.SURF_ASPHALT),
            _make_edge(1, [(0.0, 0.0), (40.0, 0.0)], obj=8, old_town=False, road_surf=bsp.SURF_ASPHALT),
            _make_edge(2, [(0.0, 0.0), (0.0, 40.0)], obj=20, old_town=False, road_surf=bsp.SURF_ASPHALT),
        ]
        graph = bsp.build_road_graph(edges)
        tiles = {(tx, tz): bsp.TileStreetBuilder(tx, tz) for tz in range(bsp.TILE_GRID) for tx in range(bsp.TILE_GRID)}
        empty_tree = STRtree([])
        res = bsp._build_chains_and_emit_topology(
            tiles, hm, graph, bus_stops=[], bldg_boxes=[], bldg_tree=empty_tree,
            emit_collision=True, bldg_footprints=[],
        )

        # Verify every chain mouth welds to its MouthAnchor within <= 0.03 m
        mouth_checks = res["emitted_chain_mouths"]
        self.assertGreaterEqual(len(mouth_checks), 3, "Expected >= 3 welded junction mouths")
        for ma, gl_p, c_p, gr_p in mouth_checks:
            self.assertLessEqual(abs(float(gl_p[1]) - ma.y_gut), 0.03)
            self.assertLessEqual(abs(float(gr_p[1]) - ma.y_gut), 0.03)
            self.assertLessEqual(abs(float(c_p[1]) - ma.y_crn), 0.03)

        # Verify direct _solve_roadbed_elevations welds all chains meeting a junction cluster
        chains = res["chains"]
        node_y, chain_y = bsp._solve_roadbed_elevations(
            hm, chains, graph["node_pos"],
            node_to_cluster=graph["node_to_cluster"],
            node_to_rb={},
        )
        cluster_ys = []
        for ch in chains:
            cid = int(ch["cid"])
            if cid not in chain_y:
                continue
            if ch["start_nid"] in graph["node_to_cluster"]:
                cluster_ys.append(float(chain_y[cid][0]))
            if ch["end_nid"] in graph["node_to_cluster"]:
                cluster_ys.append(float(chain_y[cid][-1]))
        self.assertGreaterEqual(len(cluster_ys), 3)
        self.assertLessEqual(max(cluster_ys) - min(cluster_ys), 0.03)

    def test_extruded_curb_profile_three_faces_rise_and_normals(self) -> None:
        tb = bsp.TileStreetBuilder(8, 8)
        g0 = np.array([0.0, 10.0, 0.0], dtype=np.float64)
        g1 = np.array([0.0, 10.0, 5.0], dtype=np.float64)
        # Outward normal points toward +X (away from carriageway at -X)
        n0 = np.array([1.0, 0.0], dtype=np.float64)
        n1 = np.array([1.0, 0.0], dtype=np.float64)

        cop0, cop1 = bsp._emit_granite_curb_profile(
            tb, g0, g1, n0, n1,
            bsp.CURB_RISE_M, bsp.CURB_RISE_M,
            0.0, 5.0, 4.0, 40, is_right=True, add_collision=False,
        )

        # 3 faces (riser + chamfer + top coping) = 3 quads = 6 triangles
        self.assertEqual(len(tb.r_tris), 6)
        self.assertTrue(all(s == bsp.SURF_GRANITE_CURB for s in tb.r_surf))

        # Rise is ~0.14 m and total horizontal width is ~0.19 m (0.02 + 0.02 + 0.15)
        self.assertAlmostEqual(float(cop0[1] - g0[1]), 0.14, places=3)
        self.assertAlmostEqual(float(cop1[1] - g1[1]), 0.14, places=3)
        self.assertAlmostEqual(float(cop0[0] - g0[0]), 0.19, places=3)

        # Check triangle normals for each of the 3 faces (2 tris per face)
        def _tri_n(tri):
            a, b, c = tri
            n = np.cross(b - a, c - a)
            return n / max(1e-9, float(np.linalg.norm(n)))

        n_riser = _tri_n(tb.r_tris[0])
        n_chamfer = _tri_n(tb.r_tris[2])
        n_coping = _tri_n(tb.r_tris[4])

        # Riser faces inward toward carriageway (-X) with slight upward batter (+Y)
        self.assertLess(float(n_riser[0]), -0.85)
        self.assertGreater(float(n_riser[1]), 0.05)

        # Chamfer faces diagonally (-X, +Y) ~ 45 deg
        self.assertLess(float(n_chamfer[0]), -0.5)
        self.assertGreater(float(n_chamfer[1]), 0.5)

        # Top coping faces straight up (+Y)
        self.assertGreater(float(n_coping[1]), 0.99)

    def test_old_town_streets_emit_zero_crosswalk_flags(self) -> None:
        # Direct gate check
        self.assertFalse(bsp._should_emit_crosswalk(bsp.SURF_OLD_TOWN_PAVES, True, 9, 6.0))
        self.assertFalse(bsp._should_emit_crosswalk(bsp.SURF_ASPHALT, True, 8, 10.0))
        self.assertFalse(bsp._should_emit_crosswalk(bsp.SURF_ASPHALT, False, 9, 4.0))  # < 4.5m wide
        self.assertTrue(bsp._should_emit_crosswalk(bsp.SURF_ASPHALT, False, 8, 10.0))

        # End-to-end Old Town T-junction: zero FEAT_CROSSWALK_A / FEAT_CROSSWALK_B emitted
        hm = _make_noisy_hm(base_y=10.0, bump_amp=0.05)
        ot_edges = [
            _make_edge(0, [(-30.0, 0.0), (0.0, 0.0)], obj=9, old_town=True, road_surf=bsp.SURF_OLD_TOWN_PAVES),
            _make_edge(1, [(0.0, 0.0), (30.0, 0.0)], obj=9, old_town=True, road_surf=bsp.SURF_OLD_TOWN_PAVES),
            _make_edge(2, [(0.0, 0.0), (0.0, 30.0)], obj=9, old_town=True, road_surf=bsp.SURF_OLD_TOWN_PAVES),
        ]
        graph = bsp.build_road_graph(ot_edges)
        tiles = {(tx, tz): bsp.TileStreetBuilder(tx, tz) for tz in range(bsp.TILE_GRID) for tx in range(bsp.TILE_GRID)}
        bsp._build_chains_and_emit_topology(
            tiles, hm, graph, bus_stops=[], bldg_boxes=[], bldg_tree=STRtree([]),
            emit_collision=False, bldg_footprints=[],
        )
        cw_flags = bsp.FEAT_CROSSWALK_A | bsp.FEAT_CROSSWALK_B
        ot_cw_tris = sum(
            1
            for tb in tiles.values()
            for f in tb.r_feat
            if (f & cw_flags) != 0
        )
        self.assertEqual(ot_cw_tris, 0, "Old Town streets must emit 0 crosswalk triangles")

    def test_building_clipped_carriageway_never_intersects_building(self) -> None:
        # Straight road along X from (-20, 0) to (20, 0) with nominal hw = 5.0m (right edge at z = +5.0m)
        # Place a building footprint intruding to z = +2.6m (x in [-6, 6], z in [2.6, 12.0])
        bldg = Polygon([(-6.0, 2.6), (6.0, 2.6), (6.0, 12.0), (-6.0, 12.0)])
        bldg_fps = [bldg]
        bldg_tree = STRtree(bldg_fps)

        pts = np.array([[-20.0, 0.0], [-10.0, 0.0], [-5.0, 0.0], [0.0, 0.0], [5.0, 0.0], [10.0, 0.0], [20.0, 0.0]], dtype=np.float64)
        vert_nr = np.tile(np.array([0.0, 1.0], dtype=np.float64), (len(pts), 1))
        hw_l = np.full(len(pts), 5.0, dtype=np.float64)
        hw_r = np.full(len(pts), 5.0, dtype=np.float64)
        sw_l = np.full(len(pts), 1.65, dtype=np.float64)
        sw_r = np.full(len(pts), 1.65, dtype=np.float64)

        bsp._clip_station_widths_to_buildings(pts, vert_nr, hw_l, hw_r, sw_l, sw_r, bldg_fps, bldg_tree, clearance=0.05)

        # Stations x in {-5, 0, 5} must be clamped to <= 2.55m on the +Z side with sw_r == 0
        for idx in (2, 3, 4):
            self.assertLessEqual(float(hw_r[idx]), 2.55 + 1e-6)
            self.assertEqual(float(sw_r[idx]), 0.0)

        # Verify every resulting carriageway segment quad has zero intersection area with the building footprint
        for i in range(len(pts) - 1):
            p0, p1 = pts[i], pts[i + 1]
            nr0, nr1 = vert_nr[i], vert_nr[i + 1]
            quad = Polygon([
                (p0[0] - nr0[0] * hw_l[i], p0[1] - nr0[1] * hw_l[i]),
                (p1[0] - nr1[0] * hw_l[i + 1], p1[1] - nr1[1] * hw_l[i + 1]),
                (p1[0] + nr1[0] * hw_r[i + 1], p1[1] + nr1[1] * hw_r[i + 1]),
                (p0[0] + nr0[0] * hw_r[i], p0[1] + nr0[1] * hw_r[i]),
            ])
            # Only check segments fully alongside the building (stations 2..4)
            if i in (2, 3):
                self.assertFalse(quad.intersects(bldg), f"Carriageway quad {i} penetrated building footprint")

        # Curb width clearance: building at hw_cur + 0.13 m + clearance (0.05 m) = 5.18 m ->
        # max_reach = 5.13 m < hw_cur + CURB_TOTAL_W_M (5.19 m), so sw_r MUST clamp to 0.0 (no curb overhang into wall)
        tight_bldg = Polygon([(-6.0, 5.18), (6.0, 5.18), (6.0, 12.0), (-6.0, 12.0)])
        hw_l2 = np.full(len(pts), 5.0, dtype=np.float64)
        hw_r2 = np.full(len(pts), 5.0, dtype=np.float64)
        sw_l2 = np.full(len(pts), 1.65, dtype=np.float64)
        sw_r2 = np.full(len(pts), 1.65, dtype=np.float64)
        bsp._clip_station_widths_to_buildings(pts, vert_nr, hw_l2, hw_r2, sw_l2, sw_r2, [tight_bldg], STRtree([tight_bldg]), clearance=0.05)
        for idx in (2, 3, 4):
            self.assertAlmostEqual(float(hw_r2[idx]), 5.0, places=4)
            self.assertEqual(float(sw_r2[idx]), 0.0, "19 cm granite curb must not overhang into building wall")

    def test_rstr_v1_roundabout_constants(self) -> None:
        self.assertEqual(bsp.SURF_ROUNDABOUT_ISLAND, 8)
        self.assertEqual(bsp.FEAT_ROUNDABOUT_MARKING, 1 << 7)


if __name__ == "__main__":
    unittest.main()
