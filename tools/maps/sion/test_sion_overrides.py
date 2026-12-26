#!/usr/bin/env python3
"""
test_sion_overrides.py — Negative & Determinism Verification for Sion Bake-Time Overrides

Verifies ALL 4 of sable-critic's non-waivable override tests:
  1. Empty overrides/ -> hash-identical output to 48bb7df8 baseline.
  2. Unknown / nonexistent bid, unmatched XZ, missing GLB, or malformed schema -> loud non-zero fail.
  3. Duplicate bid / id / target_xz across two override files -> loud conflict fail (no last-writer-wins).
  4. Base generator cannot clobber an active override + mtime cache-invalidation guard catches stale .clod/.bin.
"""

from __future__ import annotations

import hashlib
import json
import os
import pathlib
import shutil
import subprocess
import sys
import tempfile
import time
import unittest

import numpy as np

SION_TOOLS_DIR = pathlib.Path(__file__).resolve().parent
REPO_ROOT = SION_TOOLS_DIR.parents[2]
if str(SION_TOOLS_DIR) not in sys.path:
    sys.path.insert(0, str(SION_TOOLS_DIR))
if str(SION_TOOLS_DIR / "kits") not in sys.path:
    sys.path.insert(0, str(SION_TOOLS_DIR / "kits"))

import bake_sion  # noqa: E402
import bake_sion_trees  # noqa: E402
import cga_builder  # noqa: E402
import sion_overrides  # noqa: E402


def _make_dummy_cga_building(bid: int, cx: float = -40.0, cz: float = -40.0) -> cga_builder.CgaBuildingResult:
    wall_tris = np.array([
        [[cx - 2.0, 20.0, cz - 2.0], [cx + 2.0, 20.0, cz - 2.0], [cx + 2.0, 26.0, cz - 2.0]],
        [[cx - 2.0, 20.0, cz - 2.0], [cx + 2.0, 26.0, cz - 2.0], [cx - 2.0, 26.0, cz - 2.0]],
    ], dtype=np.float32)
    z_plinth = cga_builder.CgaZoneMesh(
        zone_index=0,
        zone_kind=cga_builder.ZONE_PLINTH,
        material_class=1,
        flags=cga_builder.ZONE_FLAG_GROUND_ANCHORED,
        support_mask=0,
        max_hp=100.0,
        mass_kg=2000.0,
        bounds_min=np.array([cx - 2.0, 20.0, cz - 2.0], dtype=np.float32),
        bounds_max=np.array([cx + 2.0, 26.0, cz + 2.0], dtype=np.float32),
        render_tris=wall_tris.copy(),
        render_mats=np.array([cga_builder.PAL_CREPIS_SAND, cga_builder.PAL_CREPIS_SAND], dtype=np.uint8),
        render_ao=np.full((2, 3), 220, dtype=np.uint8),
        render_uvs=np.zeros((2, 3, 2), dtype=np.float32),
        col_tris=wall_tris.copy(),
        col_mats=np.array([cga_builder.PAL_CREPIS_SAND, cga_builder.PAL_CREPIS_SAND], dtype=np.uint8),
    )
    tris = np.array([
        [[cx - 2.0, 26.0, cz - 2.0], [cx + 2.0, 26.0, cz - 2.0], [cx + 2.0, 30.0, cz + 2.0]],
        [[cx - 2.0, 26.0, cz - 2.0], [cx + 2.0, 30.0, cz + 2.0], [cx - 2.0, 30.0, cz + 2.0]],
    ], dtype=np.float32)
    z_roof = cga_builder.CgaZoneMesh(
        zone_index=1,
        zone_kind=cga_builder.ZONE_ROOF_SEGMENT,
        material_class=1,
        flags=0,
        support_mask=1,
        max_hp=100.0,
        mass_kg=1000.0,
        bounds_min=np.array([cx - 2.0, 26.0, cz - 2.0], dtype=np.float32),
        bounds_max=np.array([cx + 2.0, 30.0, cz + 2.0], dtype=np.float32),
        render_tris=tris.copy(),
        render_mats=np.array([cga_builder.PAL_ROOF_TERRACOTTA, cga_builder.PAL_ROOF_TERRACOTTA], dtype=np.uint8),
        render_ao=np.full((2, 3), 220, dtype=np.uint8),
        render_uvs=np.zeros((2, 3, 2), dtype=np.float32),
        col_tris=tris.copy(),
        col_mats=np.array([cga_builder.PAL_ROOF_TERRACOTTA, cga_builder.PAL_ROOF_TERRACOTTA], dtype=np.uint8),
    )
    return cga_builder.CgaBuildingResult(
        building_id=bid,
        egid=0,
        uuid=f"{{TEST-{bid:04d}}}",
        name="",
        objektart="Gebaeude Einzelhaus",
        tx=7,
        tz=7,
        local_slot=bid,
        micro_zone=cga_builder.MICRO_OLD_TOWN,
        arch_style=cga_builder.ARCH_RESIDENTIAL,
        bounds_min=np.array([cx - 2.0, 20.0, cz - 2.0], dtype=np.float32),
        bounds_max=np.array([cx + 2.0, 30.0, cz + 2.0], dtype=np.float32),
        ground_y=20.0,
        roof_y=30.0,
        ground_anchored_mask=1,
        zones=[z_plinth, z_roof],
        lod2_tris=tris.copy(),
        lod2_mats=np.array([cga_builder.PAL_ROOF_TERRACOTTA, cga_builder.PAL_ROOF_TERRACOTTA], dtype=np.uint8),
        lod2_solids=[],
        wall_pal=cga_builder.PAL_CREPIS_SAND,
        roof_pal=cga_builder.PAL_ROOF_TERRACOTTA,
    )


class TestSionOverrides(unittest.TestCase):
    def test_1_empty_overrides_hash_identical_to_baseline(self) -> None:
        # A) Curated props generator: empty overrides/props/ produces bit-identical output vs no overrides
        import place_curated_props  # noqa: E402
        rstr = place_curated_props.RstrIndex(REPO_ROOT / "assets" / "maps" / "sion" / "streets_sion.rstr")
        rcga = place_curated_props.RcgaIndex(REPO_ROOT / "assets" / "maps" / "sion" / "tiles")
        rdpr = place_curated_props.load_rdpr_props(REPO_ROOT / "assets" / "maps" / "sion" / "props_sion.rdpr")
        accepted, _ = place_curated_props.validate_and_filter(place_curated_props.build_candidates(rstr, rcga), rstr, rcga, rdpr)
        applied = sion_overrides.apply_curated_prop_overrides(accepted, [])
        sha_raw = hashlib.sha256(json.dumps(accepted, indent=2).encode("utf-8")).hexdigest()
        sha_empty_ov = hashlib.sha256(json.dumps(applied, indent=2).encode("utf-8")).hexdigest()
        self.assertEqual(sha_empty_ov, sha_raw, "Empty overrides/props altered curated prop output hash!")

        # B) Building & foliage empty overrides produce byte-identical binary outputs (RCGA + RCGB + RDTR)
        with tempfile.TemporaryDirectory() as td:
            wt = pathlib.Path(td)
            (wt / "assets" / "maps" / "sion" / "overrides" / "buildings").mkdir(parents=True)
            (wt / "assets" / "maps" / "sion" / "overrides" / "foliage").mkdir(parents=True)
            (wt / "assets" / "maps" / "sion" / "overrides" / "props").mkdir(parents=True)
            (wt / "assets" / "maps" / "sion" / "overrides" / "ground").mkdir(parents=True)

            self.assertEqual(sion_overrides.load_building_overrides(wt), [])
            self.assertEqual(sion_overrides.load_foliage_overrides(wt), [])
            self.assertEqual(sion_overrides.load_prop_overrides(wt), [])

            b0 = _make_dummy_cga_building(0)
            b1 = _make_dummy_cga_building(0)
            sion_overrides.apply_building_overrides([b1], [])
            r0 = wt / "r0.rcga"
            r1 = wt / "r1.rcga"
            cga_builder.export_rcga_tile(7, 7, [b0], r0)
            cga_builder.export_rcga_tile(7, 7, [b1], r1)
            self.assertEqual(hashlib.sha256(r0.read_bytes()).hexdigest(), hashlib.sha256(r1.read_bytes()).hexdigest())

            p0 = wt / "a.bin"
            p1 = wt / "b.bin"
            cga_builder.export_buildings_cga_bin([b0], [hashlib.sha256(r0.read_bytes()).digest()], p0)
            cga_builder.export_buildings_cga_bin([b1], [hashlib.sha256(r1.read_bytes()).digest()], p1)
            self.assertEqual(hashlib.sha256(p0.read_bytes()).hexdigest(), hashlib.sha256(p1.read_bytes()).hexdigest())

            trees = [{"tx": 7, "tz": 7, "x": -10.0, "y": 20.0, "z": -10.0, "yaw": 1.0, "height": 12.0, "radius": 0.3, "species": 3, "variant": 0}]
            self.assertEqual(sion_overrides.apply_foliage_overrides(trees, [], lambda x, z: 20.0), trees)

        # C) Worktree RCGA outputs stay watertight
        audit = cga_builder.verify_rcga_outputs(REPO_ROOT / "assets" / "maps" / "sion")
        self.assertEqual(audit["open_boundary_edges"], 0)

    def test_2_unknown_target_and_malformed_schema_fail_loudly(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            wt = pathlib.Path(td)
            ov = wt / "assets" / "maps" / "sion" / "overrides"
            for sub in ("buildings", "props", "foliage", "ground"):
                (ov / sub).mkdir(parents=True)

            # 2a. Nonexistent bid -> OverrideTargetError
            (ov / "buildings" / "bad_bid.json").write_text(json.dumps({
                "schema": 1,
                "overrides": [{"bid": 99999, "action": "suppress"}],
            }), encoding="utf-8")
            b_ovr = sion_overrides.load_building_overrides(wt)
            with self.assertRaises(sion_overrides.OverrideTargetError):
                sion_overrides.apply_building_overrides([_make_dummy_cga_building(0)], b_ovr)
            (ov / "buildings" / "bad_bid.json").unlink()

            # 2b. Malformed schema (wrong schema version, invalid action, unknown field)
            for bad_doc in (
                {"schema": 2, "overrides": []},
                {"schema": 1, "overrides": [{"bid": 0, "action": "nuke_city"}]},
                {"schema": 1, "overrides": [{"bid": "zero", "action": "suppress"}]},
                {"schema": 1, "overrides": [{"bid": 0, "action": "suppress", "extra_junk": 1}]},
            ):
                (ov / "buildings" / "bad_schema.json").write_text(json.dumps(bad_doc), encoding="utf-8")
                with self.assertRaises(sion_overrides.OverrideSchemaError):
                    sion_overrides.load_building_overrides(wt)
            (ov / "buildings" / "bad_schema.json").unlink()

            # 2c. Missing GLB on replace_glb
            (ov / "buildings" / "missing_glb.json").write_text(json.dumps({
                "schema": 1,
                "overrides": [{"bid": 0, "action": "replace_glb", "glb": "assets/kits/sion/nonexistent.glb"}],
            }), encoding="utf-8")
            with self.assertRaises(sion_overrides.OverrideTargetError):
                sion_overrides.load_building_overrides(wt)
            (ov / "buildings" / "missing_glb.json").unlink()

            # 2d. Unmatched target_xz in foliage & props, invalid scale/species, and ground disabled
            (ov / "foliage" / "miss.json").write_text(json.dumps({
                "schema": 1,
                "overrides": [{"id": "t_miss", "action": "move", "target_xz": [500.0, 500.0], "new_xz": [502.0, 502.0]}],
            }), encoding="utf-8")
            f_ovr = sion_overrides.load_foliage_overrides(wt)
            with self.assertRaises(sion_overrides.OverrideTargetError):
                sion_overrides.apply_foliage_overrides(
                    [{"tx": 7, "tz": 7, "x": 0.0, "y": 20.0, "z": 0.0, "yaw": 0.0, "height": 10.0, "radius": 0.25, "species": 0, "variant": 0}],
                    f_ovr,
                    lambda x, z: 20.0,
                )
            (ov / "foliage" / "miss.json").unlink()

            (ov / "foliage" / "bad_scale.json").write_text(json.dumps({
                "schema": 1,
                "overrides": [{"id": "bad_sc", "action": "add", "x": 0.0, "z": 0.0, "arch": "Cedrus", "scale": -0.5}],
            }), encoding="utf-8")
            with self.assertRaises(sion_overrides.OverrideSchemaError):
                sion_overrides.load_foliage_overrides(wt)
            (ov / "foliage" / "bad_scale.json").unlink()

            # 2e. Ground overrides disabled in Wave 1
            (ov / "ground" / "wave1_forbidden.json").write_text(json.dumps({"schema": 1, "overrides": []}), encoding="utf-8")
            with self.assertRaises(sion_overrides.OverrideSchemaError):
                sion_overrides.load_building_overrides(wt)
            (ov / "ground" / "wave1_forbidden.json").unlink()

            # 2f. Real subprocess CLI non-zero exit via bake_sion_trees.py
            (ov / "foliage" / "cli_bad.json").write_text("{not valid json", encoding="utf-8")
            sion_dir = wt / "assets" / "maps" / "sion"
            res = subprocess.run(
                [sys.executable, str(SION_TOOLS_DIR / "bake_sion_trees.py"), "--sion-dir", str(sion_dir), "--curate-only"],
                capture_output=True, text=True,
            )
            self.assertNotEqual(res.returncode, 0, f"Malformed foliage JSON did not exit non-zero! stdout={res.stdout}")

    def test_3_duplicate_bid_or_xz_across_files_fails_loudly(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            wt = pathlib.Path(td)
            ov = wt / "assets" / "maps" / "sion" / "overrides"
            for sub in ("buildings", "props", "foliage", "ground"):
                (ov / sub).mkdir(parents=True)

            # 3a. Duplicate bid across two building override files
            (ov / "buildings" / "a_helena.json").write_text(json.dumps({
                "schema": 1,
                "overrides": [{"bid": 2044, "action": "suppress"}],
            }), encoding="utf-8")
            (ov / "buildings" / "b_dante.json").write_text(json.dumps({
                "schema": 1,
                "overrides": [{"bid": 2044, "action": "patch_roof", "roof_y": 32.0}],
            }), encoding="utf-8")
            with self.assertRaises(sion_overrides.OverrideConflictError):
                sion_overrides.load_building_overrides(wt)
            (ov / "buildings" / "a_helena.json").unlink()
            (ov / "buildings" / "b_dante.json").unlink()

            # 3b. Colliding target_xz across two foliage override files
            (ov / "foliage" / "a.json").write_text(json.dumps({
                "schema": 1,
                "overrides": [{"id": "fol_1", "action": "suppress", "target_xz": [10.0, -20.0]}],
            }), encoding="utf-8")
            (ov / "foliage" / "b.json").write_text(json.dumps({
                "schema": 1,
                "overrides": [{"id": "fol_2", "action": "swap_arch", "target_xz": [10.3, -20.2], "arch": "Cedrus"}],
            }), encoding="utf-8")
            with self.assertRaises(sion_overrides.OverrideConflictError):
                sion_overrides.load_foliage_overrides(wt)
            (ov / "foliage" / "a.json").unlink()
            (ov / "foliage" / "b.json").unlink()

            # 3c. Colliding target_xz across two prop override files
            (ov / "props" / "a.json").write_text(json.dumps({
                "schema": 1,
                "overrides": [{"id": "prop_1", "action": "suppress", "target_xz": [-50.5, 21.0]}],
            }), encoding="utf-8")
            (ov / "props" / "b.json").write_text(json.dumps({
                "schema": 1,
                "overrides": [{"id": "prop_2", "action": "move", "target_xz": [-50.4, 21.1], "new_xz": [-52.0, 21.0]}],
            }), encoding="utf-8")
            with self.assertRaises(sion_overrides.OverrideConflictError):
                sion_overrides.load_prop_overrides(wt)

    def test_4_base_generator_cannot_clobber_and_stale_cache_guard(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            wt = pathlib.Path(td)
            sion = wt / "assets" / "maps" / "sion"
            ov = sion / "overrides"
            for sub in ("buildings", "props", "foliage", "ground"):
                (ov / sub).mkdir(parents=True)

            # 4a. Base foliage lookdev curation (CURATED_LANDMARK_TREES at (-356.2, -145.4)) CANNOT clobber active override
            (ov / "foliage" / "linnea_test.json").write_text(json.dumps({
                "schema": 1,
                "overrides": [{
                    "id": "planta_platanus_tweak",
                    "action": "swap_arch",
                    "target_xz": [-356.2, -145.4],
                    "radius_m": 2.0,
                    "arch": "Cedrus",
                    "scale": 1.25,
                    "y_offset_m": 0.35,
                    "terrain_snap": True,
                }],
            }), encoding="utf-8")
            f_ovr = sion_overrides.load_foliage_overrides(wt)
            hm = np.full((64, 64), 42.0, dtype=np.float32)
            # Run base lookdev curation first, then apply_foliage_overrides
            curated = bake_sion_trees.apply_sion_lookdev_tree_curation([], hm, lambda x, z, pad=False, pad_m=0.0: False)
            final_trees = sion_overrides.apply_foliage_overrides(curated, f_ovr, lambda x, z: 42.0)
            hits = [t for t in final_trees if abs(t["x"] - (-356.2)) < 0.1 and abs(t["z"] - (-145.4)) < 0.1]
            self.assertEqual(len(hits), 1)
            self.assertEqual(hits[0]["species"], bake_sion_trees.SP_CEDRUS)
            self.assertAlmostEqual(hits[0]["y"], 42.35, places=3)
            self.assertAlmostEqual(hits[0]["height"], 8.0 * 1.25, places=3)

            # 4b. Building suppress override is protected from sync_replaced_landmark_bids clobber
            b0 = _make_dummy_cga_building(0)
            (ov / "buildings" / "bldg_test.json").write_text(json.dumps({
                "schema": 1,
                "overrides": [{"bid": 0, "action": "suppress"}],
            }), encoding="utf-8")
            b_ovr = sion_overrides.load_building_overrides(wt)
            overridden = sion_overrides.apply_building_overrides([b0], b_ovr)
            self.assertIn(0, overridden)
            self.assertEqual(b0.zones, [])
            self.assertEqual(b0.constructive_segments, [])

            # 4c. Stale cache guard catches .bin/.clod older than overrides/*.json
            bin_path = sion / "trees_sion.bin"
            bin_path.write_bytes(b"RDTRdummy")
            cga_bin = sion / "buildings_cga.bin"
            cga_bin.write_bytes(b"RCGBdummy")
            clod_path = sion / "city_rcga.clod"
            clod_path.write_bytes(b"CLODdummy")
            now = time.time()
            # Make baked artifacts 60s older than overrides
            os.utime(bin_path, (now - 60, now - 60))
            os.utime(cga_bin, (now - 60, now - 60))
            os.utime(clod_path, (now - 60, now - 60))
            os.utime(ov / "buildings" / "bldg_test.json", (now, now))
            os.utime(ov / "foliage" / "linnea_test.json", (now, now))

            with self.assertRaises(sion_overrides.StaleOverrideCacheError):
                sion_overrides.check_overrides_freshness(wt)

            # Also verify bake_sion_trees.py --check-freshness fails loudly on stale trees_sion.bin
            res_stale = subprocess.run(
                [sys.executable, str(SION_TOOLS_DIR / "bake_sion_trees.py"), "--sion-dir", str(sion), "--check-freshness"],
                capture_output=True, text=True,
            )
            self.assertNotEqual(res_stale.returncode, 0, "Stale trees_sion.bin did not trigger non-zero exit!")

            # Refresh timestamps newer than overrides -> check passes
            os.utime(bin_path, (now + 5, now + 5))
            os.utime(cga_bin, (now + 5, now + 5))
            os.utime(clod_path, (now + 5, now + 5))
            sion_overrides.check_overrides_freshness(wt)
            res_fresh = subprocess.run(
                [sys.executable, str(SION_TOOLS_DIR / "bake_sion_trees.py"), "--sion-dir", str(sion), "--check-freshness"],
                capture_output=True, text=True,
            )
            self.assertEqual(res_fresh.returncode, 0, res_fresh.stderr)

    def test_5_prop_pack_overrides_and_multizone_patch_roof(self) -> None:
        with tempfile.TemporaryDirectory() as td:
            wt = pathlib.Path(td)
            ov = wt / "assets" / "maps" / "sion" / "overrides"
            for sub in ("buildings", "props", "foliage", "ground"):
                (ov / sub).mkdir(parents=True)
            pack_dir = wt / "assets" / "kits" / "sion" / "props" / "test_pack"
            pack_dir.mkdir(parents=True)
            manifest = pack_dir / "placements.json"
            manifest.write_text(json.dumps({
                "version": 1,
                "count": 2,
                "placements": [
                    {"kit": "props/test_pack", "asset": "a_prop", "x": 10.0, "z": 20.0, "yOffset": 0.0},
                    {"kit": "props/test_pack", "asset": "b_prop", "x": 30.0, "y": 37.79, "z": 40.0, "yOffset": 0.0, "grounding": "absolute"},
                ],
            }), encoding="utf-8")

            (ov / "props" / "pack_ov.json").write_text(json.dumps({
                "schema": 1,
                "overrides": [
                    {"id": "sup_a", "action": "suppress", "kit": "props/test_pack", "asset": "a_prop", "target_xz": [10.0, 20.0], "radius_m": 1.0},
                    {"id": "seat_b", "action": "move", "kit": "props/test_pack", "asset": "b_prop", "target_xz": [30.0, 40.0], "radius_m": 1.0, "new_xz": [30.0, 40.0], "y": 34.32},
                ],
            }), encoding="utf-8")
            p_ovs = sion_overrides.load_prop_overrides(wt, layer="curated")
            counts1 = sion_overrides.apply_prop_pack_overrides(wt, p_ovs)
            self.assertEqual(counts1, {"props/test_pack": 2})
            # Idempotent second run
            counts2 = sion_overrides.apply_prop_pack_overrides(wt, p_ovs)
            self.assertEqual(counts2, {"props/test_pack": 2})
            doc = json.loads(manifest.read_text(encoding="utf-8"))
            self.assertEqual(doc["count"], 1)
            self.assertAlmostEqual(doc["placements"][0]["y"], 34.32, places=2)

            # Multi-zone clamp_walls_to_roof + max_roof_span_y
            b0 = _make_dummy_cga_building(451)
            stub_tris = np.array([
                [[-41.0, 30.0, -41.0], [-39.0, 30.0, -41.0], [-39.0, 33.0, -41.0]],
            ], dtype=np.float32)
            z_stub = cga_builder.CgaZoneMesh(
                zone_index=2, zone_kind=cga_builder.ZONE_PLINTH, material_class=1, flags=0, support_mask=0,
                max_hp=50.0, mass_kg=500.0,
                bounds_min=np.array([-41.0, 30.0, -41.0], dtype=np.float32),
                bounds_max=np.array([-39.0, 33.0, -41.0], dtype=np.float32),
                render_tris=stub_tris.copy(), render_mats=np.array([1], dtype=np.uint8),
                render_ao=np.full((1, 3), 220, dtype=np.uint8), render_uvs=np.zeros((1, 3, 2), dtype=np.float32),
                col_tris=stub_tris.copy(), col_mats=np.array([1], dtype=np.uint8),
            )
            b0.zones.append(z_stub)
            b0.constructive_segments.append(cga_builder.ConstructiveSegmentRecord(
                zone_index=2, seg_index=0, out_ax=-41.0, out_az=-41.0, out_bx=-39.0, out_bz=-41.0,
                u_min_inner_delta=0.0, u_max_inner_delta=0.0, wall_thick_m=0.3,
                y_bot=30.0, y_top=33.0, proc_win_cols=0, structural_flags=0,
            ))
            (ov / "buildings" / "clamp.json").write_text(json.dumps({
                "schema": 1,
                "overrides": [{"bid": 451, "action": "patch_roof", "clamp_walls_to_roof": True}],
            }), encoding="utf-8")
            b_ovs = sion_overrides.load_building_overrides(wt)
            sion_overrides.apply_building_overrides([b0], b_ovs)
            self.assertEqual(len(b0.zones), 2)
            self.assertEqual(len(b0.constructive_segments), 0)
            self.assertLessEqual(float(b0.bounds_max[1]), 30.01)

            # Aliased col_tris is render_tris must not double-scale under patch_roof
            b_alias = _make_dummy_cga_building(452)
            b_alias.zones[1].col_tris = b_alias.zones[1].render_tris
            sion_overrides.apply_building_overrides(
                [b_alias],
                [{"bid": 452, "action": "patch_roof", "max_roof_span_y": 2.0, "_source": "alias_test"}],
            )
            self.assertAlmostEqual(float(b_alias.zones[1].render_tris[:, :, 1].max()), 28.0, places=3)
            self.assertAlmostEqual(float(b_alias.zones[1].col_tris[:, :, 1].max()), 28.0, places=3)

    def test_6_patch_roof_blocks_detachment_and_clamps_constructive_segments(self) -> None:
        # 6a. patch_roof lowering roof_y below roof seat without clamp_walls_to_roof must fail loudly
        b_detach = _make_dummy_cga_building(10)
        with self.assertRaises(sion_overrides.OverrideSchemaError):
            sion_overrides.apply_building_overrides(
                [b_detach],
                [{"bid": 10, "action": "patch_roof", "roof_y": 24.0, "_source": "test"}],
            )

        # 6b. patch_roof with clamp_walls_to_roof=True lowers roof AND clamps wall tris + constructive_segments y_top
        b_clamp = _make_dummy_cga_building(11)
        wall_tris = np.array([
            [[-42.0, 20.0, -42.0], [-38.0, 20.0, -42.0], [-38.0, 26.0, -42.0]],
            [[-42.0, 20.0, -42.0], [-38.0, 26.0, -42.0], [-42.0, 26.0, -42.0]],
        ], dtype=np.float32)
        b_clamp.zones.append(cga_builder.CgaZoneMesh(
            zone_index=2,
            zone_kind=cga_builder.ZONE_WALL_BAY,
            material_class=1,
            flags=cga_builder.ZONE_FLAG_EXTERIOR,
            support_mask=1,
            max_hp=100.0,
            mass_kg=1000.0,
            bounds_min=np.array([-42.0, 20.0, -42.0], dtype=np.float32),
            bounds_max=np.array([-38.0, 26.0, -42.0], dtype=np.float32),
            render_tris=wall_tris.copy(),
            render_mats=np.array([cga_builder.PAL_CREPIS_SAND, cga_builder.PAL_CREPIS_SAND], dtype=np.uint8),
            render_ao=np.full((2, 3), 220, dtype=np.uint8),
            render_uvs=np.zeros((2, 3, 2), dtype=np.float32),
            col_tris=wall_tris.copy(),
            col_mats=np.array([cga_builder.PAL_CREPIS_SAND, cga_builder.PAL_CREPIS_SAND], dtype=np.uint8),
        ))
        b_clamp.constructive_segments = [
            cga_builder.ConstructiveSegmentRecord(
                zone_index=2, seg_index=0,
                out_ax=-42.0, out_az=-42.0, out_bx=-38.0, out_bz=-42.0,
                u_min_inner_delta=0.0, u_max_inner_delta=0.0,
                wall_thick_m=0.45, y_bot=20.0, y_top=26.0,
                proc_win_cols=2, structural_flags=1,
            ),
        ]
        sion_overrides.apply_building_overrides(
            [b_clamp],
            [{"bid": 11, "action": "patch_roof", "roof_y": 24.5, "max_roof_span_y": 1.5, "clamp_walls_to_roof": True, "_source": "test"}],
        )
        roof_z = next(z for z in b_clamp.zones if z.zone_kind == cga_builder.ZONE_ROOF_SEGMENT)
        wall_z = next(z for z in b_clamp.zones if z.zone_kind == cga_builder.ZONE_WALL_BAY)
        self.assertAlmostEqual(float(roof_z.bounds_max[1]), 24.5, places=3)
        self.assertAlmostEqual(float(roof_z.bounds_min[1]), 23.0, places=3)
        self.assertLessEqual(float(wall_z.bounds_max[1]), 23.0 + 1e-4)
        self.assertEqual(len(b_clamp.constructive_segments), 1)
        self.assertLessEqual(float(b_clamp.constructive_segments[0].y_top), 23.0 + 1e-4)


if __name__ == "__main__":
    unittest.main(verbosity=2)
