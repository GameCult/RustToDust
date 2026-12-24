#!/usr/bin/env python3
"""Unit tests for SWISSIMAGE 10cm ortho reference sampling, RGB555 transport,
district palette diversity, and 4x2 contact-sheet stitching."""

from __future__ import annotations

import os
import sys
import tempfile
import unittest
from collections import Counter
from pathlib import Path

import imagecodecs
import numpy as np

_THIS_DIR = Path(__file__).resolve().parent
if str(_THIS_DIR) not in sys.path:
    sys.path.insert(0, str(_THIS_DIR))

import cga_builder
import capture_daemon_views
import ortho_reference


class TestOrthoReference(unittest.TestCase):
    def test_lv95_to_tile_pixel_mapping(self) -> None:
        cE, cN = 2594150.0, 1120050.0
        # Arena (x=-150, z=-50) => E=2594000 (left edge of ek=2594), N=1120100 (900m below N_top=1121000)
        E, N = ortho_reference.world_xz_to_lv95(-150.0, -50.0, cE, cN)
        self.assertAlmostEqual(E, 2594000.0, places=5)
        self.assertAlmostEqual(N, 1120100.0, places=5)
        col, row = ortho_reference.lv95_to_tile_pixel(E, N, ek=2594, nk=1120)
        self.assertAlmostEqual(col, 0.0, places=4)
        self.assertAlmostEqual(row, 9000.0, places=4)

        # Top-right corner of tile (2593, 1120): E=2593999.9, N=1121000.0 -> col=9999, row=0
        col2, row2 = ortho_reference.lv95_to_tile_pixel(2593999.9, 1121000.0, ek=2593, nk=1120)
        self.assertAlmostEqual(col2, 9999.0, places=3)
        self.assertAlmostEqual(row2, 0.0, places=3)

    def test_rgb555_and_uv2_roundtrip(self) -> None:
        self.assertEqual(ortho_reference.pack_roof_rgb555(120, 80, 60, ok=False), 0)
        self.assertIsNone(ortho_reference.unpack_roof_rgb555(0))

        for r, g, b in [(0, 0, 0), (255, 255, 255), (176, 88, 56), (72, 76, 84), (195, 160, 120), (31, 140, 212)]:
            packed = ortho_reference.pack_roof_rgb555(r, g, b, ok=True)
            self.assertNotEqual(packed & 0x8000, 0)
            ur, ug, ub = ortho_reference.unpack_roof_rgb555(packed)
            self.assertLessEqual(abs(ur - r), 8)
            self.assertLessEqual(abs(ug - g), 8)
            self.assertLessEqual(abs(ub - b), 8)

            # Verify exact U16 normalized TEXCOORD_1 -> shader bit unpack roundtrip
            u16x, u16y = ortho_reference.pack_rgb555_to_uv2_u16(packed)
            uv2x = u16x / 65535.0
            uv2y = u16y / 65535.0
            rg = int(round(uv2x * 1023.0))
            bh = int(round(uv2y * 63.0))
            self.assertEqual(bh & 1, 1)
            self.assertEqual((rg >> 5) & 31, r >> 3)
            self.assertEqual(rg & 31, g >> 3)
            self.assertEqual((bh >> 1) & 31, b >> 3)

    def test_tree_shadow_glare_outlier_filter_and_classification(self) -> None:
        rng = np.random.default_rng(1234)
        # 1) Terracotta clay pitched roof contaminated with 25% green tree canopy + 10% shadow + 5% glare
        clay = np.tile(np.array([175, 92, 62], dtype=np.uint8), (60, 1))
        trees = np.tile(np.array([45, 135, 38], dtype=np.uint8), (25, 1))
        shadows = np.tile(np.array([12, 12, 14], dtype=np.uint8), (10, 1))
        glare = np.tile(np.array([252, 250, 248], dtype=np.uint8), (5, 1))
        mix = np.vstack([clay, trees, shadows, glare])
        res = ortho_reference.filter_roof_pixels_and_classify(mix, is_flat_roof=False)
        self.assertTrue(res["ok"])
        self.assertEqual(res["roof_pal"], ortho_reference.PAL_ROOF_TERRACOTTA)
        r, g, b = res["rgb_srgb_u8"]
        self.assertGreater(r, g + 40)
        self.assertGreater(r, b + 60)

        # 2) Dark Valais slate roof (90% V < 0.14): must be preserved as PAL_ROOF_LAUZES, not dropped
        slate = np.clip(rng.normal([28, 30, 32], 2.0, size=(120, 3)), 10, 50).astype(np.uint8)
        res_slate = ortho_reference.filter_roof_pixels_and_classify(slate, is_flat_roof=False, is_historic_or_civic=True)
        self.assertTrue(res_slate["ok"])
        self.assertEqual(res_slate["roof_pal"], ortho_reference.PAL_ROOF_LAUZES)
        self.assertLess(res_slate["rgb_srgb_u8"][0], 60)

        # 3) Bright flat gravel/membrane roof -> PAL_ROOF_INDUSTRIAL
        flat = np.tile(np.array([165, 162, 156], dtype=np.uint8), (80, 1))
        res_flat = ortho_reference.filter_roof_pixels_and_classify(flat, is_flat_roof=True)
        self.assertTrue(res_flat["ok"])
        self.assertEqual(res_flat["roof_pal"], ortho_reference.PAL_ROOF_INDUSTRIAL)

    def test_non_monotone_district_palettes_and_ortho_roof_override(self) -> None:
        # Gare / ModernCommercial must span multiple masonry + concrete + glass palettes
        comm_walls = Counter(
            cga_builder._choose_building_palette(h, cga_builder.MICRO_MODERN_COMMERCIAL, "Gebaeude Einzelhaus")["wall"]
            for h in range(200)
        )
        self.assertGreaterEqual(len(comm_walls), 6)
        self.assertIn(cga_builder.PAL_CREPIS_CREAM, comm_walls)
        self.assertIn(cga_builder.PAL_SANDSTONE_CIVIC, comm_walls)
        self.assertIn(cga_builder.PAL_CONCRETE_SLAB, comm_walls)

        # Vissigen must be ~70% masonry crepis + ~30% concrete-panel
        vis_classes = Counter(
            cga_builder._choose_building_palette(h, cga_builder.MICRO_VISSIGEN, "Gebaeude Einzelhaus")["wall_class"]
            for h in range(500)
        )
        vis_walls = Counter(
            cga_builder._choose_building_palette(h, cga_builder.MICRO_VISSIGEN, "Gebaeude Einzelhaus")["wall"]
            for h in range(500)
        )
        self.assertGreaterEqual(len(vis_walls), 5)
        conc_frac = vis_classes[cga_builder.MAT_CLASS_CONCRETE] / 500.0
        self.assertGreaterEqual(conc_frac, 0.25)
        self.assertLessEqual(conc_frac, 0.35)

        # Ronquoz must mix steel, galvanized, concrete, and crepis
        ronq_walls = Counter(
            cga_builder._choose_building_palette(h, cga_builder.MICRO_RONQUOZ, "Gebaeude Einzelhaus")["wall"]
            for h in range(200)
        )
        self.assertGreaterEqual(len(ronq_walls), 4)

        # Sampled ortho_roof_pal must override default roof palette
        p_lauzes = cga_builder._choose_building_palette(
            42, cga_builder.MICRO_OLD_TOWN, "Gebaeude Einzelhaus", ortho_roof_pal=cga_builder.PAL_ROOF_LAUZES
        )
        self.assertEqual(p_lauzes["roof"], cga_builder.PAL_ROOF_LAUZES)
        p_terra = cga_builder._choose_building_palette(
            42, cga_builder.MICRO_VISSIGEN, "Gebaeude Einzelhaus", ortho_roof_pal=cga_builder.PAL_ROOF_TERRACOTTA
        )
        self.assertEqual(p_terra["roof"], cga_builder.PAL_ROOF_TERRACOTTA)

    def test_ortho_panel_crop_and_4x2_contact_sheet(self) -> None:
        cache_dir = Path(os.environ.get("TEMP", "/tmp")) / "sion-cache"
        tpath = ortho_reference.swissimage_tile_path(cache_dir, 2593, 1120)
        with tempfile.TemporaryDirectory() as td:
            td_p = Path(td)
            # Test 4x2 contact sheet stitcher with pure numpy + imagecodecs
            dummy_frames: list[Path] = []
            for i in range(7):
                arr = np.full((180, 320, 3), 30 + i * 25, dtype=np.uint8)
                fp = td_p / f"f{i}.png"
                fp.write_bytes(imagecodecs.png_encode(arr))
                dummy_frames.append(fp)

            if tpath.exists():
                ortho_p = td_p / "ortho.png"
                # Building inside tile (2593, 1120): E=2593500 -> x=-650, N=1120500 -> z=-450
                ortho_reference.render_ortho_reference_panel(
                    world_aabb=[-660.0, 0.0, -460.0, -640.0, 12.0, -440.0],
                    cache_dir=cache_dir,
                    cE=2594150.0,
                    cN=1120050.0,
                    out_path=ortho_p,
                    size=(320, 180),
                )
                decoded = imagecodecs.png_decode(ortho_p.read_bytes())
                self.assertEqual(decoded.shape[:2], (180, 320))
                self.assertGreater(float(decoded.std()), 5.0)
                dummy_frames.append(ortho_p)

            sheet_p = td_p / "sheet_4x2.png"
            capture_daemon_views.stitch_contact_sheet_grid(
                dummy_frames,
                ["north", "east", "south", "west", "oblique_45", "street_level", "top_down_render", "SWISSIMAGE 10cm"],
                sheet_p,
                header_text="TEST 4X2 SHEET",
                cols=4,
                rows=2,
            )
            sheet_img = imagecodecs.png_decode(sheet_p.read_bytes())
            self.assertEqual(sheet_img.shape[0], 26 + 180 * 2)
            self.assertEqual(sheet_img.shape[1], 320 * 4)


if __name__ == "__main__":
    unittest.main()
