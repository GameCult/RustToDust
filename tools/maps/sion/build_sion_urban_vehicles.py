#!/usr/bin/env python3
"""High-craft Blender 5.3.1 generator & strictly grounded off-street placement builder
for the Sion Parked Urban Vehicles & Municipal Fleet Pack (Wave 9-B).

Outputs (strictly inside owned paths, zero C# edits):
  - assets/kits/sion/props/sion_urban_vehicles/swiss_compact_hatchback_silver.glb
  - assets/kits/sion/props/sion_urban_vehicles/swiss_station_wagon_navy.glb
  - assets/kits/sion/props/sion_urban_vehicles/swiss_alpine_crossover_red.glb
  - assets/kits/sion/props/sion_urban_vehicles/sion_delivery_box_truck.glb
  - assets/kits/sion/props/sion_urban_vehicles/sion_municipal_utility_van.glb
  - assets/kits/sion/props/sion_urban_vehicles/swiss_post_delivery_van.glb
  - assets/kits/sion/props/sion_urban_vehicles/placements.json

Contracts:
  - Embedded glTF 2.0 PBR textures (JPEG only; zero Draco / meshopt / KTX2).
  - Total GLB footprint strictly <= 1.4 MiB (1,468,006 bytes).
  - Every material doubleSided=false.
  - All cabin windows strictly named `window_glass` (untextured, alphaMode="BLEND").
  - All 4 wheels flush at Y = 0.000 m (within +-0.003 m).
  - Outward non-mirrored liveries & Valais `VS` license plates (explicit normals,
    never recalc_face_normals on open graphic quads; dot > 0.99 asserted).
  - 70-90 grounded off-street parked instances auto-loaded by SionCuratedPropsRenderer:
      * ALL 4 wheels on flat non-carriageway RSTR aprons/lots (surf in {1, 2, 4}, feat == 0)
      * max_rstr_dy <= 0.08 m across all 4 wheels + center
      * 0 carriageway road markings (within >= 4.0 m)
      * 0 rail tracks (surf in {5, 6}, within >= 8.0 m)
      * 0 buildings_cga.bin clips (>= 2.0 m)
      * 0 tracks_sion.rdtk / crossings_sion.json clips (>= 6.0 m)
      * 0 trees_sion.bin clips (>= 2.5 m)
      * 0 water mask hits
      * 0 overlap with ANY prior curated manifest (>= 4.0 m)
      * >= 4.5 m pairwise center spacing (+ OBB clearance margin >= 0.8 m)

Usage:
  1) Build GLBs + studio contact sheet + livery check + diorama (Blender 5.3.1):
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/build_sion_urban_vehicles.py -- \\
       --preview-dir <scratch/artist-w9-vehicles>

  2) Generate & validate off-street parked placements + plan PNG (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_sion_urban_vehicles.py --place-only \\
       --preview-dir <scratch/artist-w9-vehicles>
"""

from __future__ import annotations

import argparse
import json
import math
import pathlib
import struct
import sys
import tempfile
import zlib
from collections import Counter
from typing import Any, Sequence

REPO_ROOT = pathlib.Path(__file__).resolve().parents[3]
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "sion_urban_vehicles"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.4 * 1024 * 1024)  # 1,468,006 bytes hard budget

PROP_NAMES = [
    "swiss_compact_hatchback_silver",
    "swiss_station_wagon_navy",
    "swiss_alpine_crossover_red",
    "sion_delivery_box_truck",
    "sion_municipal_utility_van",
    "swiss_post_delivery_van",
]

# Crisp 5x7 bitmap font for Valais plates & municipal/postal/logistics liveries
FONT_5X7: dict[str, tuple[str, ...]] = {
    "A": (".###.", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"),
    "B": ("####.", "#...#", "#...#", "####.", "#...#", "#...#", "####."),
    "C": (".####", "#....", "#....", "#....", "#....", "#....", ".####"),
    "D": ("####.", "#...#", "#...#", "#...#", "#...#", "#...#", "####."),
    "E": ("#####", "#....", "#....", "####.", "#....", "#....", "#####"),
    "F": ("#####", "#....", "#....", "####.", "#....", "#....", "#...."),
    "G": (".####", "#....", "#....", "#..##", "#...#", "#...#", ".###."),
    "H": ("#...#", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"),
    "I": (".###.", "..#..", "..#..", "..#..", "..#..", "..#..", ".###."),
    "J": ("..###", "...#.", "...#.", "...#.", "#..#.", "#..#.", ".##.."),
    "K": ("#...#", "#..#.", "#.#..", "##...", "#.#..", "#..#.", "#...#"),
    "L": ("#....", "#....", "#....", "#....", "#....", "#....", "#####"),
    "M": ("#...#", "##.##", "#.#.#", "#...#", "#...#", "#...#", "#...#"),
    "N": ("#...#", "##..#", "#.#.#", "#..##", "#...#", "#...#", "#...#"),
    "O": (".###.", "#...#", "#...#", "#...#", "#...#", "#...#", ".###."),
    "P": ("####.", "#...#", "#...#", "####.", "#....", "#....", "#...."),
    "Q": (".###.", "#...#", "#...#", "#...#", "#.#.#", "#..#.", ".##.#"),
    "R": ("####.", "#...#", "#...#", "####.", "#.#..", "#..#.", "#...#"),
    "S": (".####", "#....", "#....", ".###.", "....#", "....#", "####."),
    "T": ("#####", "..#..", "..#..", "..#..", "..#..", "..#..", "..#.."),
    "U": ("#...#", "#...#", "#...#", "#...#", "#...#", "#...#", ".###."),
    "V": ("#...#", "#...#", "#...#", "#...#", ".#.#.", ".#.#.", "..#.."),
    "W": ("#...#", "#...#", "#...#", "#...#", "#.#.#", "##.##", "#...#"),
    "X": ("#...#", "#...#", ".#.#.", "..#..", ".#.#.", "#...#", "#...#"),
    "Y": ("#...#", "#...#", ".#.#.", "..#..", "..#..", "..#..", "..#.."),
    "Z": ("#####", "....#", "...#.", "..#..", ".#...", "#....", "#####"),
    "0": (".###.", "#..##", "#.#.#", "#.#.#", "##..#", "#...#", ".###."),
    "1": ("..#..", ".##..", "..#..", "..#..", "..#..", "..#..", ".###."),
    "2": (".###.", "#...#", "....#", "..##.", ".#...", "#....", "#####"),
    "3": ("####.", "....#", "....#", ".###.", "....#", "....#", "####."),
    "4": ("#..#.", "#..#.", "#..#.", "#####", "...#.", "...#.", "...#."),
    "5": ("#####", "#....", "####.", "....#", "....#", "#...#", ".###."),
    "6": (".###.", "#....", "####.", "#...#", "#...#", "#...#", ".###."),
    "7": ("#####", "....#", "...#.", "..#..", ".#...", ".#...", ".#..."),
    "8": (".###.", "#...#", "#...#", ".###.", "#...#", "#...#", ".###."),
    "9": (".###.", "#...#", "#...#", ".####", "....#", "....#", ".###."),
    ".": (".....", ".....", ".....", ".....", ".....", ".##..", ".##.."),
    "-": (".....", ".....", ".....", ".###.", ".....", ".....", "....."),
    "/": ("....#", "...#.", "...#.", "..#..", ".#...", ".#...", "#...."),
    "•": (".....", ".....", "..#..", ".###.", "..#..", ".....", "....."),
    " ": (".....", ".....", ".....", ".....", ".....", ".....", "....."),
}

# Exact half-extents (half_width_X, half_length_Z) & wheel specs (x_off, z_front, z_rear)
VEHICLE_SPECS: dict[str, dict[str, Any]] = {
    "swiss_compact_hatchback_silver": {
        "half_w": 0.92, "half_l": 2.10, "wx": 0.77, "zf": 1.32, "zr": -1.26, "radius": 0.31,
    },
    "swiss_station_wagon_navy": {
        "half_w": 0.95, "half_l": 2.35, "wx": 0.79, "zf": 1.44, "zr": -1.28, "radius": 0.32,
    },
    "swiss_alpine_crossover_red": {
        "half_w": 0.96, "half_l": 2.20, "wx": 0.81, "zf": 1.38, "zr": -1.28, "radius": 0.36,
    },
    "sion_delivery_box_truck": {
        "half_w": 1.12, "half_l": 3.35, "wx": 0.89, "zf": 2.15, "zr": -1.75, "radius": 0.39,
    },
    "sion_municipal_utility_van": {
        "half_w": 1.06, "half_l": 2.80, "wx": 0.87, "zf": 1.82, "zr": -1.62, "radius": 0.36,
    },
    "swiss_post_delivery_van": {
        "half_w": 1.02, "half_l": 2.58, "wx": 0.84, "zf": 1.66, "zr": -1.50, "radius": 0.34,
    },
}


def write_png_u8(path: pathlib.Path, arr) -> None:
    h, w, ch = arr.shape
    color_type = 6 if ch == 4 else 2
    raw = b"".join(b"\x00" + arr[y].tobytes() for y in range(h))

    def chunk(tag: bytes, data: bytes) -> bytes:
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

    png = b"\x89PNG\r\n\x1a\n"
    png += chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, color_type, 0, 0, 0))
    png += chunk(b"IDAT", zlib.compress(raw, level=9))
    png += chunk(b"IEND", b"")
    path.write_bytes(png)


def _text_width(text: str, scale: int, gap: int = 1) -> int:
    if not text:
        return 0
    return len(text) * (5 + gap) * scale - gap * scale


def _draw_text(canvas, text: str, x0: int, y0: int, scale: int, color: tuple[int, int, int], gap: int = 1) -> int:
    h, w, _ = canvas.shape
    x = x0
    for ch in text:
        glyph = FONT_5X7.get(ch, FONT_5X7.get(ch.upper(), FONT_5X7[" "]))
        for gy, row in enumerate(glyph):
            for gx, bit in enumerate(row):
                if bit == "#":
                    px0 = x + gx * scale
                    py0 = y0 + gy * scale
                    px1 = min(w, px0 + scale)
                    py1 = min(h, py0 + scale)
                    if px0 >= 0 and py0 >= 0 and px1 > px0 and py1 > py0:
                        canvas[py0:py1, px0:px1] = color
        x += (5 + gap) * scale
    return x


def _draw_text_centered(canvas, text: str, xc: int, yc: int, scale: int, color: tuple[int, int, int], gap: int = 1) -> None:
    tw = _text_width(text, scale, gap)
    _draw_text(canvas, text, xc - tw // 2, yc - (7 * scale) // 2, scale, color, gap)


def _draw_swiss_cross(canvas, cx: int, cy: int, arm: int, color: tuple[int, int, int]) -> None:
    t = max(2, arm // 3)
    h, w, _ = canvas.shape
    canvas[max(0, cy - arm):min(h, cy + arm + 1), max(0, cx - t):min(w, cx + t + 1)] = color
    canvas[max(0, cy - t):min(h, cy + t + 1), max(0, cx - arm):min(w, cx + arm + 1)] = color


# ===========================================================================
# PART 1: BLENDER 5.3.1 HIGH-CRAFT VEHICLE GENERATOR
# ===========================================================================

def _build_in_blender(out_dir: pathlib.Path, preview_dir: pathlib.Path | None) -> None:
    import bpy
    import bmesh
    import numpy as np
    from mathutils import Euler, Matrix, Vector

    out_dir.mkdir(parents=True, exist_ok=True)
    if preview_dir is not None:
        preview_dir.mkdir(parents=True, exist_ok=True)

    # Coordinate helper: Godot Y-up (x, y_up, z_fwd) -> Blender Z-up (x, -z_fwd, y_up)
    def g2b(pt: Sequence[float] | Vector) -> Vector:
        return Vector((float(pt[0]), -float(pt[2]), float(pt[1])))

    def save_jpeg(tmp_dir: pathlib.Path, name: str, arr_u8: np.ndarray, quality: int = 84) -> pathlib.Path:
        png_tmp = tmp_dir / f"{name}_tmp.png"
        write_png_u8(png_tmp, arr_u8)
        img = bpy.data.images.load(str(png_tmp), check_existing=False)
        img.colorspace_settings.name = "Non-Color"
        out_jpg = tmp_dir / f"{name}.jpg"
        sc = bpy.context.scene
        prev = (
            sc.render.image_settings.file_format,
            sc.render.image_settings.color_mode,
            sc.render.image_settings.quality,
            sc.view_settings.view_transform,
            sc.view_settings.look,
            sc.view_settings.exposure,
            sc.view_settings.gamma,
        )
        sc.view_settings.view_transform = "Raw"
        sc.view_settings.look = "None"
        sc.view_settings.exposure = 0.0
        sc.view_settings.gamma = 1.0
        sc.render.image_settings.file_format = "JPEG"
        sc.render.image_settings.color_mode = "RGB"
        sc.render.image_settings.quality = quality
        img.save_render(str(out_jpg), scene=sc)
        (
            sc.render.image_settings.file_format,
            sc.render.image_settings.color_mode,
            sc.render.image_settings.quality,
            sc.view_settings.view_transform,
            sc.view_settings.look,
            sc.view_settings.exposure,
            sc.view_settings.gamma,
        ) = prev
        bpy.data.images.remove(img)
        png_tmp.unlink(missing_ok=True)
        return out_jpg

    def make_valais_plate(td: pathlib.Path, name: str, number: str) -> pathlib.Path:
        w, h = 256, 64
        c = np.full((h, w, 3), 244, dtype=np.uint8)
        # Thin dark border frame
        c[:3, :] = (24, 26, 30)
        c[-3:, :] = (24, 26, 30)
        c[:, :3] = (24, 26, 30)
        c[:, -3:] = (24, 26, 30)
        # Swiss national shield (left)
        c[12:46, 12:38] = (206, 20, 28)
        _draw_swiss_cross(c, 25, 29, 9, (250, 250, 250))
        # Valais cantonal shield (right: white left, red right, subtle star dots)
        c[12:46, w - 38:w - 25] = (248, 248, 248)
        c[12:46, w - 25:w - 12] = (206, 20, 28)
        # Dark outline around Valais shield
        c[11:13, w - 39:w - 11] = (40, 42, 46)
        c[45:47, w - 39:w - 11] = (40, 42, 46)
        c[12:46, w - 39:w - 37] = (40, 42, 46)
        c[12:46, w - 13:w - 11] = (40, 42, 46)
        # Star dots along center seam
        for sy in (18, 25, 32, 39):
            c[sy - 1:sy + 2, w - 26:w - 24] = (210, 40, 40)
            c[sy - 1:sy + 2, w - 24:w - 22] = (250, 246, 246)
        # Crisp black lettering: "VS 12345"
        _draw_text_centered(c, f"VS {number}", w // 2, h // 2 + 1, scale=4, color=(18, 20, 24), gap=1)
        return save_jpeg(td, name, c, quality=90)

    def generate_textures(td: pathlib.Path) -> dict[str, pathlib.Path]:
        tex: dict[str, pathlib.Path] = {}

        # Valais license plates for each vehicle
        tex["plate_hatch"] = make_valais_plate(td, "plate_vs_hatch", "48219")
        tex["plate_wagon"] = make_valais_plate(td, "plate_vs_wagon", "11204")
        tex["plate_suv"]   = make_valais_plate(td, "plate_vs_suv", "73915")
        tex["plate_truck"] = make_valais_plate(td, "plate_vs_truck", "29410")
        tex["plate_muni"]  = make_valais_plate(td, "plate_vs_muni", "8041")
        tex["plate_post"]  = make_valais_plate(td, "plate_vs_post", "55102")

        # 1) Tire rubber tread texture (128x64)
        tw, th = 128, 64
        yy, xx = np.mgrid[0:th, 0:tw].astype(np.float32)
        tire = np.full((th, tw, 3), (36, 38, 42), dtype=np.uint8)
        grooves = ((xx % 16) < 3) | ((yy % 16) < 2)
        tire[grooves] = (18, 20, 22)
        tex["tire_tread"] = save_jpeg(td, "tire_tread_bc", tire, quality=80)

        # 2) Box truck side livery: VALAIS LOGISTIQUE / SION (512x256)
        w, h = 512, 256
        bt = np.full((h, w, 3), (240, 243, 246), dtype=np.uint8)
        # Top Alpine navy stripe
        bt[:24, :] = (18, 62, 134)
        bt[24:30, :] = (46, 136, 212)
        # Bottom Alpine navy skirt band
        bt[h - 46:, :] = (18, 62, 134)
        bt[h - 52:h - 46, :] = (206, 26, 34)
        # Subtle panel vertical seams
        for sx in (128, 256, 384):
            bt[30:h - 52, sx:sx + 2] = (212, 218, 226)
        # Stylized alpine mountain peaks on left-rear corner
        yy, xx = np.mgrid[0:h, 0:w]
        m1 = (yy > 176 - np.maximum(0, 72 - np.abs(xx - 72) * 1.15)) & (yy < h - 52) & (xx < 152)
        m2 = (yy > 184 - np.maximum(0, 56 - np.abs(xx - 118) * 1.25)) & (yy < h - 52) & (xx < 176)
        bt[m1] = (28, 86, 168)
        bt[m2] = (72, 148, 218)
        # Snow caps
        bt[m1 & (yy < 128)] = (248, 250, 252)
        bt[m2 & (yy < 146)] = (244, 248, 252)
        # Red Swiss cross badge
        bt[48:92, 434:478] = (206, 24, 32)
        _draw_swiss_cross(bt, 456, 70, 14, (250, 250, 250))
        # Main text
        _draw_text_centered(bt, "VALAIS", 276, 86, scale=6, color=(16, 48, 108), gap=1)
        _draw_text_centered(bt, "LOGISTIQUE", 290, 144, scale=4, color=(28, 92, 168), gap=1)
        _draw_text_centered(bt, "SION • VALAIS", 256, 232, scale=3, color=(244, 248, 255), gap=1)
        tex["truck_livery"] = save_jpeg(td, "truck_livery_bc", bt, quality=86)

        # 3) Box truck roll-up rear shutter door (256x256)
        rw, rh = 256, 256
        roll = np.full((rh, rw, 3), (226, 230, 236), dtype=np.uint8)
        for slat in range(0, rh, 14):
            roll[slat:slat + 2, :] = (162, 168, 178)
            roll[slat + 2:slat + 5, :] = (242, 244, 248)
        # Side guide rails
        roll[:, :14] = (128, 134, 142)
        roll[:, -14:] = (128, 134, 142)
        # Small blue header band + logo
        roll[:34, 14:-14] = (18, 62, 134)
        _draw_text_centered(roll, "VALAIS", rw // 2, 17, scale=2, color=(248, 250, 252), gap=1)
        # Lower lock handle recess
        roll[rh - 42:rh - 22, rw // 2 - 22:rw // 2 + 22] = (72, 78, 86)
        roll[rh - 36:rh - 28, rw // 2 - 14:rw // 2 + 14] = (196, 200, 206)
        # Red/white reflective DOT bumper corners
        for i in range(6):
            bx0 = 14 + i * 38
            roll[rh - 14:, bx0:min(rw - 14, bx0 + 19)] = (210, 28, 32)
            roll[rh - 14:, min(rw - 14, bx0 + 19):min(rw - 14, bx0 + 38)] = (248, 248, 248)
        tex["truck_rollup"] = save_jpeg(td, "truck_rollup_bc", roll, quality=84)

        # 4) Municipal utility van side livery: VILLE DE SION • VOIRIE (512x160)
        mw, mh = 512, 160
        mu = np.full((mh, mw, 3), (236, 102, 18), dtype=np.uint8)
        # Subtle white horizontal waist band
        mu[104:134, :] = (248, 248, 248)
        mu[134:142, :] = (196, 26, 32)
        # Sion municipal shield (left): red upper / white lower with 2 stars
        mu[24:92, 22:80] = (248, 248, 248)
        mu[24:58, 22:80] = (206, 24, 32)
        # Shield border
        mu[22:25, 20:82] = (255, 255, 255)
        mu[91:94, 20:82] = (255, 255, 255)
        mu[24:92, 20:23] = (255, 255, 255)
        mu[24:92, 79:82] = (255, 255, 255)
        # Two tiny Sion stars
        mu[36:46, 34:44] = (250, 250, 250)
        mu[36:46, 58:68] = (250, 250, 250)
        mu[68:78, 34:44] = (206, 24, 32)
        mu[68:78, 58:68] = (206, 24, 32)
        # Crisp white lettering
        _draw_text_centered(mu, "VILLE DE SION", 290, 56, scale=4, color=(252, 252, 252), gap=1)
        _draw_text_centered(mu, "• VOIRIE •", 290, 119, scale=3, color=(28, 32, 38), gap=1)
        tex["muni_livery"] = save_jpeg(td, "muni_livery_bc", mu, quality=86)

        # 5) High-visibility red/white municipal chevron stripe (256x64)
        cw, ch = 256, 64
        yy, xx = np.mgrid[0:ch, 0:cw]
        chev = np.full((ch, cw, 3), (248, 248, 248), dtype=np.uint8)
        stripe = ((xx + yy) // 24) % 2 == 0
        chev[stripe] = (212, 26, 26)
        tex["hazard_chev"] = save_jpeg(td, "hazard_chev_bc", chev, quality=84)

        # 6) Swiss Post delivery van side livery: LA POSTE / DIE POST (512x160)
        pw, ph = 512, 160
        po = np.full((ph, pw, 3), (252, 204, 14), dtype=np.uint8)
        # Crisp dark black lower bar
        po[118:146, :] = (22, 24, 28)
        # Iconic red Swiss cross emblem on left
        po[26:98, 24:96] = (210, 22, 28)
        _draw_swiss_cross(po, 60, 62, 24, (252, 252, 252))
        # Black/white wordmark
        _draw_text_centered(po, "LA POSTE", 298, 60, scale=6, color=(18, 20, 24), gap=1)
        _draw_text_centered(po, "DIE POST  •  LA POSTA", 268, 132, scale=2, color=(252, 204, 14), gap=1)
        tex["post_livery"] = save_jpeg(td, "post_livery_bc", po, quality=86)

        # 7) Swiss Post rear door header graphic (256x96)
        prw, prh = 256, 96
        pr = np.full((prh, prw, 3), (252, 204, 14), dtype=np.uint8)
        pr[60:86, :] = (22, 24, 28)
        _draw_text_centered(pr, "LA POSTE", prw // 2, 30, scale=4, color=(18, 20, 24), gap=1)
        _draw_text_centered(pr, "SWISS POST EV", prw // 2, 73, scale=2, color=(112, 226, 136), gap=1)
        tex["post_rear"] = save_jpeg(td, "post_rear_bc", pr, quality=86)

        # 8) Municipal rear chevron + VOIRIE sign (256x96)
        mr = np.full((prh, prw, 3), (236, 102, 18), dtype=np.uint8)
        yy, xx = np.mgrid[0:prh, 0:prw]
        bot_mask = yy >= 54
        stripe = (((xx - prw // 2).__abs__() + yy) // 16) % 2 == 0
        mr[bot_mask] = (248, 248, 248)
        mr[bot_mask & stripe] = (212, 26, 26)
        _draw_text_centered(mr, "VOIRIE SION", prw // 2, 28, scale=3, color=(252, 252, 252), gap=1)
        tex["muni_rear"] = save_jpeg(td, "muni_rear_bc", mr, quality=86)

        return tex

    def make_mat(name: str, bc_path: pathlib.Path | None = None,
                 base_col=(0.8, 0.8, 0.8, 1.0), metallic: float = 0.0, roughness: float = 0.5,
                 alpha: float = 1.0, emissive: tuple[float, float, float] | None = None,
                 emissive_strength: float = 0.0) -> bpy.types.Material:
        mat = bpy.data.materials.new(name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        nt = mat.node_tree
        nt.nodes.clear()
        out = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])

        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        if alpha < 0.999:
            bsdf.inputs["Alpha"].default_value = alpha
            if hasattr(mat, "blend_method"):
                mat.blend_method = "BLEND"

        if bc_path is not None:
            ti = nt.nodes.new("ShaderNodeTexImage")
            img = bpy.data.images.load(str(bc_path), check_existing=False)
            img.colorspace_settings.name = "sRGB"
            img.pack()
            ti.image = img
            nt.links.new(ti.outputs["Color"], bsdf.inputs["Base Color"])
        else:
            bsdf.inputs["Base Color"].default_value = base_col

        if emissive is not None:
            bsdf.inputs["Emission Color"].default_value = (*emissive, 1.0)
            bsdf.inputs["Emission Strength"].default_value = emissive_strength
        return mat

    def build_materials(tex: dict[str, pathlib.Path]) -> dict[str, bpy.types.Material]:
        m: dict[str, bpy.types.Material] = {}
        # Mandatory untextured translucent cabin glazing
        m["window_glass"] = make_mat(
            "window_glass", base_col=(0.28, 0.42, 0.52, 1.0), metallic=0.06, roughness=0.08, alpha=0.38
        )
        # Shared automotive trim
        m["tire_rubber"] = make_mat("tire_rubber", bc_path=tex["tire_tread"], metallic=0.0, roughness=0.88)
        m["trim_black"]  = make_mat("trim_black",  base_col=(0.045, 0.048, 0.055, 1.0), metallic=0.06, roughness=0.62)
        m["interior_dark"] = make_mat("interior_dark", base_col=(0.05, 0.055, 0.065, 1.0), metallic=0.0, roughness=0.90)
        m["alloy_silver"] = make_mat("alloy_silver", base_col=(0.74, 0.76, 0.79, 1.0), metallic=0.88, roughness=0.26)
        m["chrome"]      = make_mat("chrome", base_col=(0.86, 0.88, 0.90, 1.0), metallic=0.95, roughness=0.14)
        m["headlight"]   = make_mat("headlight", base_col=(0.94, 0.96, 1.0, 1.0), metallic=0.15, roughness=0.12,
                                    emissive=(0.92, 0.94, 1.0), emissive_strength=0.6)
        m["taillight"]   = make_mat("taillight", base_col=(0.72, 0.04, 0.05, 1.0), metallic=0.10, roughness=0.18,
                                    emissive=(0.82, 0.06, 0.06), emissive_strength=0.55)
        m["amber_beacon"] = make_mat("amber_beacon", base_col=(0.98, 0.52, 0.02, 1.0), metallic=0.05, roughness=0.18,
                                     emissive=(1.0, 0.56, 0.04), emissive_strength=1.4)
        m["brake_disc"]  = make_mat("brake_disc", base_col=(0.34, 0.35, 0.37, 1.0), metallic=0.85, roughness=0.45)

        # Body paints (matched to livery sRGB->linear tones so decals blend seamlessly!)
        m["paint_silver"]  = make_mat("paint_silver",  base_col=(0.56, 0.59, 0.63, 1.0), metallic=0.78, roughness=0.24)
        m["paint_navy"]    = make_mat("paint_navy",    base_col=(0.025, 0.058, 0.165, 1.0), metallic=0.62, roughness=0.26)
        m["paint_crimson"] = make_mat("paint_crimson", base_col=(0.46, 0.032, 0.042, 1.0), metallic=0.52, roughness=0.25)
        m["paint_white"]   = make_mat("paint_white",   base_col=(0.86, 0.89, 0.92, 1.0), metallic=0.08, roughness=0.30)
        m["paint_blue_band"] = make_mat("paint_blue_band", base_col=(0.012, 0.058, 0.255, 1.0), metallic=0.16, roughness=0.32)
        m["paint_orange"]  = make_mat("paint_orange",  base_col=(0.84, 0.135, 0.009, 1.0), metallic=0.12, roughness=0.30)
        m["paint_post_yellow"] = make_mat("paint_post_yellow", base_col=(0.97, 0.59, 0.006, 1.0), metallic=0.10, roughness=0.28)
        m["skibox_black"]  = make_mat("skibox_black",  base_col=(0.035, 0.038, 0.044, 1.0), metallic=0.32, roughness=0.22)
        m["ladder_alu"]    = make_mat("ladder_alu",    base_col=(0.68, 0.70, 0.72, 1.0), metallic=0.86, roughness=0.34)
        m["ev_green"]      = make_mat("ev_green",      base_col=(0.08, 0.64, 0.24, 1.0), metallic=0.18, roughness=0.30)

        # Embedded graphic plates & liveries
        for k in (
            "plate_hatch", "plate_wagon", "plate_suv", "plate_truck", "plate_muni", "plate_post",
            "truck_livery", "truck_rollup", "muni_livery", "hazard_chev", "post_livery", "post_rear", "muni_rear"
        ):
            m[k] = make_mat(k, bc_path=tex[k], metallic=0.05, roughness=0.36)
        return m

    # -----------------------------------------------------------------------
    # Multi-material mesh builder (Godot Y-up input -> Blender Z-up bmesh)
    # -----------------------------------------------------------------------
    class VehicleBuilder:
        def __init__(self, name: str, mats: dict[str, bpy.types.Material]):
            self.name = name
            self.mats = mats
            self.bm = bmesh.new()
            self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
            self.mat_order: list[str] = []
            self.mat_idx: dict[str, int] = {}

        def _mi(self, mat_key: str) -> int:
            if mat_key not in self.mat_idx:
                self.mat_idx[mat_key] = len(self.mat_order)
                self.mat_order.append(mat_key)
            return self.mat_idx[mat_key]

        def box_uv(self, faces: list[bmesh.types.BMFace], scale: float = 1.0):
            for f in faces:
                n = f.normal
                ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
                for l in f.loops:
                    co = l.vert.co
                    if az >= ax and az >= ay:
                        l[self.uv_layer].uv = (co.x * scale, co.y * scale)
                    elif ax >= ay:
                        l[self.uv_layer].uv = (co.y * scale, co.z * scale)
                    else:
                        l[self.uv_layer].uv = (co.x * scale, co.z * scale)

        def add_box_g(self, center: Sequence[float], size: Sequence[float], mat: str,
                      rot_deg: Sequence[float] = (0.0, 0.0, 0.0), bevel: float = 0.0, segs: int = 1):
            """Box centered in Godot Y-up coordinates (cx, cy, cz), size (sx, sy, sz)."""
            sx, sy, sz = float(size[0]), float(size[1]), float(size[2])
            # Convert size to Blender (x, z_fwd, y_up)
            bm_tmp = bmesh.new()
            bmesh.ops.create_cube(bm_tmp, size=1.0)
            bmesh.ops.scale(bm_tmp, vec=(sx, sz, sy), verts=bm_tmp.verts)
            if bevel > 0.0:
                bmesh.ops.bevel(bm_tmp, geom=list(bm_tmp.edges), offset=bevel, segments=segs, affect="EDGES", clamp_overlap=True)
            # Apply rotation in Godot YXZ mapped to Blender
            r_g = Euler((math.radians(rot_deg[0]), math.radians(rot_deg[1]), math.radians(rot_deg[2])), "YXZ").to_matrix()
            # Map basis: B = C @ G @ C^-1 where C:(x,y,z)->(x,-z,y)
            C = Matrix(((1, 0, 0), (0, 0, -1), (0, 1, 0)))
            xf = Matrix.Translation(g2b(center)) @ (C @ r_g @ C.transposed()).to_4x4()
            bmesh.ops.transform(bm_tmp, matrix=xf, verts=bm_tmp.verts)
            bmesh.ops.recalc_face_normals(bm_tmp, faces=bm_tmp.faces)
            mi = self._mi(mat)
            vmap = {v: self.bm.verts.new(v.co) for v in bm_tmp.verts}
            new_faces = []
            for f in bm_tmp.faces:
                nf = self.bm.faces.new([vmap[v] for v in f.verts])
                nf.material_index = mi
                nf.smooth = (bevel > 0.0 and segs >= 2)
                new_faces.append(nf)
            bm_tmp.free()
            self.bm.normal_update()
            self.box_uv(new_faces, 1.0)
            return new_faces

        def add_profile_extrusion_g(self, profile_zy: list[tuple[float, float]], half_w: float, mat: str,
                                    bevel: float = 0.0, segs: int = 1, smooth: bool = False):
            """Extrude a closed 2D side silhouette (Godot z_fwd, y_up) symmetrically across X in [-half_w, +half_w]."""
            bm_tmp = bmesh.new()
            # CCW check in (z, y)
            area = 0.0
            n = len(profile_zy)
            for i in range(n):
                z0, y0 = profile_zy[i]
                z1, y1 = profile_zy[(i + 1) % n]
                area += (z0 * y1 - z1 * y0)
            pts = list(profile_zy) if area >= 0 else list(reversed(profile_zy))
            v_left = [bm_tmp.verts.new(g2b((-half_w, y, z))) for z, y in pts]
            v_right = [bm_tmp.verts.new(g2b((+half_w, y, z))) for z, y in pts]
            # Sides
            bm_tmp.faces.new(list(reversed(v_left)))
            bm_tmp.faces.new(v_right)
            for i in range(n):
                j = (i + 1) % n
                bm_tmp.faces.new([v_left[i], v_left[j], v_right[j], v_right[i]])
            bmesh.ops.recalc_face_normals(bm_tmp, faces=bm_tmp.faces)
            if bevel > 0.0:
                bmesh.ops.bevel(bm_tmp, geom=list(bm_tmp.edges), offset=bevel, segments=segs, affect="EDGES", clamp_overlap=True)
            bmesh.ops.recalc_face_normals(bm_tmp, faces=bm_tmp.faces)
            mi = self._mi(mat)
            vmap = {v: self.bm.verts.new(v.co) for v in bm_tmp.verts}
            new_faces = []
            for f in bm_tmp.faces:
                nf = self.bm.faces.new([vmap[v] for v in f.verts])
                nf.material_index = mi
                nf.smooth = smooth
                new_faces.append(nf)
            bm_tmp.free()
            self.bm.normal_update()
            self.box_uv(new_faces, 0.5)
            return new_faces

        def add_cylinder_x_g(self, center: Sequence[float], radius: float, width: float, mat: str,
                             segs: int = 18, smooth: bool = True, uv_mode: str = "box"):
            """Horizontal cylinder whose axis runs along X (wheels, rims, axles)."""
            bm_tmp = bmesh.new()
            bmesh.ops.create_cone(
                bm_tmp, cap_ends=True, cap_tris=False, segments=segs,
                radius1=radius, radius2=radius, depth=width
            )
            # Default cone axis is Blender Z -> rotate 90 deg around Y so axis is X
            rot = Matrix.Rotation(math.pi * 0.5, 4, "Y")
            xf = Matrix.Translation(g2b(center)) @ rot
            bmesh.ops.transform(bm_tmp, matrix=xf, verts=bm_tmp.verts)
            bmesh.ops.recalc_face_normals(bm_tmp, faces=bm_tmp.faces)
            mi = self._mi(mat)
            vmap = {v: self.bm.verts.new(v.co) for v in bm_tmp.verts}
            new_faces = []
            for f in bm_tmp.faces:
                nf = self.bm.faces.new([vmap[v] for v in f.verts])
                nf.material_index = mi
                nf.smooth = smooth and (abs(f.normal.x) < 0.8)
                new_faces.append(nf)
            bm_tmp.free()
            self.bm.normal_update()
            if uv_mode == "tire":
                cx, cy, cz = g2b(center)
                for f in new_faces:
                    for l in f.loops:
                        co = l.vert.co
                        ang = math.atan2(co.z - cz, co.y - cy) / (2.0 * math.pi) + 0.5
                        u = ang * 4.0
                        v = (co.x - (cx - width * 0.5)) / max(width, 1e-4)
                        l[self.uv_layer].uv = (u, v)
            else:
                self.box_uv(new_faces, 2.0)
            return new_faces

        def add_cylinder_y_g(self, center: Sequence[float], radius: float, height: float, mat: str,
                             segs: int = 14, smooth: bool = True):
            """Vertical cylinder along Godot Y (beacons, antennas)."""
            bm_tmp = bmesh.new()
            bmesh.ops.create_cone(
                bm_tmp, cap_ends=True, cap_tris=False, segments=segs,
                radius1=radius, radius2=radius, depth=height
            )
            bmesh.ops.transform(bm_tmp, matrix=Matrix.Translation(g2b(center)), verts=bm_tmp.verts)
            bmesh.ops.recalc_face_normals(bm_tmp, faces=bm_tmp.faces)
            mi = self._mi(mat)
            vmap = {v: self.bm.verts.new(v.co) for v in bm_tmp.verts}
            new_faces = []
            for f in bm_tmp.faces:
                nf = self.bm.faces.new([vmap[v] for v in f.verts])
                nf.material_index = mi
                nf.smooth = smooth and (abs(f.normal.z) < 0.8)
                new_faces.append(nf)
            bm_tmp.free()
            self.bm.normal_update()
            self.box_uv(new_faces, 2.0)
            return new_faces

        def add_quad_g(self, p_bl: Sequence[float], p_br: Sequence[float], p_tr: Sequence[float], p_tl: Sequence[float],
                       expected_out_g: Sequence[float], mat: str, u0: float = 0.0, u1: float = 1.0,
                       v0: float = 0.0, v1: float = 1.0):
            """Open graphic quad with explicit CCW winding looking FROM outside toward face.
            Never runs recalc_face_normals! Asserts dot(face_normal, expected_out) > 0.99.
            """
            pts = [g2b(p_bl), g2b(p_br), g2b(p_tr), g2b(p_tl)]
            vs = [self.bm.verts.new(p) for p in pts]
            f = self.bm.faces.new(vs)
            f.material_index = self._mi(mat)
            f.smooth = False
            f.normal_update()
            exp_b = g2b(expected_out_g).normalized()
            dot = f.normal.dot(exp_b)
            assert dot > 0.99, f"[{self.name}] Open graphic quad normal dot={dot:.4f} <= 0.99 for mat={mat}!"
            uvs = [(u0, v0), (u1, v0), (u1, v1), (u0, v1)]
            for l, uv in zip(f.loops, uvs):
                l[self.uv_layer].uv = uv
            return f

        def add_plate_pair_g(self, z_front: float, y_front: float, z_rear: float, y_rear: float, mat: str,
                             w: float = 0.50, h: float = 0.115):
            """Non-mirrored Valais front (+Z) and rear (-Z) license plates with black surround frames."""
            # Front backing frame (+Z)
            self.add_box_g((0.0, y_front, z_front - 0.008), (w + 0.03, h + 0.02, 0.016), "trim_black")
            # Looking at +Z face from outside (+Z toward origin, up=+Y): right=(0,0,-1)x(0,1,0)=+X, left=-X.
            self.add_quad_g(
                (-w * 0.5, y_front - h * 0.5, z_front + 0.002),
                (+w * 0.5, y_front - h * 0.5, z_front + 0.002),
                (+w * 0.5, y_front + h * 0.5, z_front + 0.002),
                (-w * 0.5, y_front + h * 0.5, z_front + 0.002),
                (0.0, 0.0, 1.0), mat,
            )
            # Rear backing frame (-Z)
            self.add_box_g((0.0, y_rear, z_rear + 0.008), (w + 0.03, h + 0.02, 0.016), "trim_black")
            # Looking at -Z face from outside (-Z toward origin, up=+Y): right=(0,0,+1)x(0,1,0)=-X, left=+X.
            self.add_quad_g(
                (+w * 0.5, y_rear - h * 0.5, z_rear - 0.002),
                (-w * 0.5, y_rear - h * 0.5, z_rear - 0.002),
                (-w * 0.5, y_rear + h * 0.5, z_rear - 0.002),
                (+w * 0.5, y_rear + h * 0.5, z_rear - 0.002),
                (0.0, 0.0, -1.0), mat,
            )

        def add_side_liveries_g(self, x_abs: float, z_rear: float, z_front: float, y_bot: float, y_top: float, mat: str):
            """Outward non-mirrored side livery quads on both +X and -X sides!"""
            # Viewing +X side from outside (+X looking at origin, up=+Y):
            # right=(-1,0,0)x(0,1,0)=-Z (rear), left=+Z (front).
            self.add_quad_g(
                (+x_abs, y_bot, z_front),
                (+x_abs, y_bot, z_rear),
                (+x_abs, y_top, z_rear),
                (+x_abs, y_top, z_front),
                (1.0, 0.0, 0.0), mat,
            )
            # Viewing -X side from outside (-X looking at origin, up=+Y):
            # right=(+1,0,0)x(0,1,0)=+Z (front), left=-Z (rear).
            self.add_quad_g(
                (-x_abs, y_bot, z_rear),
                (-x_abs, y_bot, z_front),
                (-x_abs, y_top, z_front),
                (-x_abs, y_top, z_rear),
                (-1.0, 0.0, 0.0), mat,
            )

        def add_wheel_g(self, cx: float, z: float, radius: float, width: float, rim_spokes: int = 5):
            """Single realistic wheel centered at Godot y = radius so bottom touches Y = 0.000 EXACTLY."""
            cy = radius
            sign = 1.0 if cx >= 0 else -1.0
            # Outer rubber tire
            self.add_cylinder_x_g((cx, cy, z), radius, width, "tire_rubber", segs=20, smooth=True, uv_mode="tire")
            # Tire sidewall bevel ring (slightly recessed)
            self.add_cylinder_x_g((cx, cy, z), radius * 0.96, width + 0.012, "trim_black", segs=20, smooth=True)
            # Brake disc inside
            self.add_cylinder_x_g((cx + sign * width * 0.16, cy, z), radius * 0.54, width * 0.25, "brake_disc", segs=14, smooth=True)
            # Alloy outer rim barrel + hub cap
            self.add_cylinder_x_g((cx + sign * width * 0.36, cy, z), radius * 0.64, width * 0.28, "alloy_silver", segs=16, smooth=True)
            self.add_cylinder_x_g((cx + sign * width * 0.50, cy, z), radius * 0.18, 0.04, "chrome", segs=10, smooth=True)
            # Sculpted radial spoke bars (matching right-handed X rotation: -ang!)
            for i in range(rim_spokes):
                ang = i * (360.0 / rim_spokes)
                rad = math.radians(ang)
                sp_r = radius * 0.34
                py = cy + math.sin(rad) * sp_r
                pz = z + math.cos(rad) * sp_r
                self.add_box_g((cx + sign * width * 0.49, py, pz), (0.026, 0.052, radius * 0.56),
                               "alloy_silver", rot_deg=(-ang, 0.0, 0.0))

        def add_sloped_glass_g(self, p_bot_y: float, p_bot_z: float, p_top_y: float, p_top_z: float,
                               width: float, out_sign: float = 1.0):
            """Flush sloped windshield/rear glass with dark interior backing directly behind it!"""
            cy = (p_bot_y + p_top_y) * 0.5
            cz = (p_bot_z + p_top_z) * 0.5
            dy = p_top_y - p_bot_y
            dz = p_top_z - p_bot_z
            length = math.hypot(dy, dz)
            # Normal angle: in (Z, Y) plane, tangent is (dz, dy), outward normal along +/-Z
            pitch_deg = -math.degrees(math.atan2(-dz, dy)) * out_sign
            if out_sign < 0:
                pitch_deg = math.degrees(math.atan2(dz, dy))
            else:
                pitch_deg = -math.degrees(math.atan2(dz, dy))
            # Backing strictly inset along opposite Z so window_glass reads as crisp tinted cabin glass!
            back_z = cz - out_sign * 0.018
            glass_z = cz + out_sign * 0.012
            self.add_box_g((0.0, cy, back_z), (width - 0.04, length - 0.03, 0.02), "interior_dark",
                           rot_deg=(-pitch_deg, 0.0, 0.0))
            self.add_box_g((0.0, cy, glass_z), (width, length, 0.022), "window_glass",
                           rot_deg=(-pitch_deg, 0.0, 0.0))

        def add_side_window_g(self, x_abs: float, cy: float, cz: float, height: float, length: float):
            """Side window_glass with dark interior backing inset 1.8cm inside so paint never bleeds through!"""
            for sx in (-x_abs, +x_abs):
                sign = 1.0 if sx >= 0 else -1.0
                self.add_box_g((sx - sign * 0.012, cy, cz), (0.02, height - 0.02, length - 0.02), "interior_dark")
                self.add_box_g((sx + sign * 0.012, cy, cz), (0.02, height, length), "window_glass")

        def add_wheel_arch_g(self, sx: float, wz: float, cy: float, r_in: float, r_out: float, width: float,
                             mat: str = "trim_black", segs: int = 12):
            """Upper semicircular wheel-arch flare strictly above the rocker line (never dips below Y=0)."""
            sign = 1.0 if sx >= 0 else -1.0
            for i in range(segs):
                a0 = math.radians(-10.0 + i * (200.0 / segs))
                a1 = math.radians(-10.0 + (i + 1) * (200.0 / segs))
                am = (a0 + a1) * 0.5
                rm = (r_in + r_out) * 0.5
                seg_len = 2.0 * rm * math.sin((a1 - a0) * 0.5) * 1.15
                py = cy + math.sin(am) * rm
                pz = wz + math.cos(am) * rm
                if py < 0.22:
                    continue
                self.add_box_g(
                    (sx + sign * width * 0.15, py, pz),
                    (width, r_out - r_in, seg_len),
                    mat,
                    rot_deg=(-math.degrees(am) + 90.0, 0.0, 0.0),
                )

        def add_all_wheels(self, wx: float, zf: float, zr: float, radius: float, width: float, spokes: int = 5):
            for sx in (-wx, +wx):
                self.add_wheel_g(sx, zf, radius, width, spokes)
                self.add_wheel_g(sx, zr, radius, width, spokes)
            # Dark wheel arch underbody shadow hubs
            self.add_box_g((0.0, radius, zf), (wx * 1.9, radius * 0.30, 0.10), "trim_black")
            self.add_box_g((0.0, radius, zr), (wx * 1.9, radius * 0.30, 0.10), "trim_black")

        def finalize(self) -> bpy.types.Object:
            mesh = bpy.data.meshes.new(self.name)
            self.bm.to_mesh(mesh)
            self.bm.free()
            for mk in self.mat_order:
                mesh.materials.append(self.mats[mk])
            obj = bpy.data.objects.new(self.name, mesh)
            bpy.context.scene.collection.objects.link(obj)
            # Assert exact ground seating in Blender (min Z == 0.000)
            zs = [v.co.z for v in mesh.vertices]
            min_z = min(zs)
            assert abs(min_z) <= 0.005, f"[{self.name}] Wheels not flush at Y=0! min_y={min_z:.4f}"
            return obj

    # -----------------------------------------------------------------------
    # 1) Swiss Compact Hatchback (Metallic Silver)
    # -----------------------------------------------------------------------
    def build_hatchback(mats):
        vb = VehicleBuilder("swiss_compact_hatchback_silver", mats)
        r = 0.31
        vb.add_all_wheels(0.77, 1.32, -1.26, r, 0.22, spokes=5)
        # Sculpted side profile (z_fwd, y_up)
        prof = [
            (-2.06, 0.26), (2.06, 0.25), (2.10, 0.56), (1.96, 0.78),
            (1.18, 0.90), (0.50, 1.44), (-1.42, 1.44), (-1.94, 0.92), (-2.08, 0.62)
        ]
        vb.add_profile_extrusion_g(prof, 0.85, "paint_silver", bevel=0.055, segs=2, smooth=True)
        # Black lower rocker skirt & front/rear bumper diffusers
        vb.add_box_g((0.0, 0.24, 0.0), (1.76, 0.14, 3.86), "trim_black", bevel=0.02)
        vb.add_box_g((0.0, 0.28, 2.04), (1.72, 0.18, 0.14), "trim_black", bevel=0.02)
        vb.add_box_g((0.0, 0.30, -2.02), (1.72, 0.20, 0.14), "trim_black", bevel=0.02)
        # Dark wheel arch flares (upper semicircular arches only!)
        for sx in (-0.84, 0.84):
            for wz in (1.32, -1.26):
                vb.add_wheel_arch_g(sx, wz, r + 0.01, r + 0.03, r + 0.10, 0.09, "trim_black")
        # Recessed dark interior silhouette + flush sloped window_glass glazing!
        vb.add_sloped_glass_g(0.92, 1.19, 1.40, 0.52, 1.42, out_sign=1.0)
        vb.add_sloped_glass_g(0.96, -1.92, 1.40, -1.44, 1.36, out_sign=-1.0)
        vb.add_side_window_g(0.855, 1.16, -0.38, 0.36, 1.94)
        for sx in (-0.865, 0.865):
            # Black A/B/C pillars
            vb.add_box_g((sx + (0.012 if sx > 0 else -0.012), 1.16, -0.22), (0.03, 0.39, 0.09), "trim_black")
            vb.add_box_g((sx + (0.012 if sx > 0 else -0.012), 1.16, -1.16), (0.03, 0.39, 0.11), "trim_black")
            # Side mirrors & door handles
            vb.add_box_g((sx + (0.12 if sx > 0 else -0.12), 0.96, 0.72), (0.20, 0.11, 0.13), "paint_silver", bevel=0.015)
            vb.add_box_g((sx + (0.03 if sx > 0 else -0.03), 0.84, 0.05), (0.04, 0.04, 0.18), "paint_silver")
            vb.add_box_g((sx + (0.03 if sx > 0 else -0.03), 0.84, -0.78), (0.04, 0.04, 0.18), "paint_silver")
        # Rear roof spoiler + antenna
        vb.add_box_g((0.0, 1.46, -1.48), (1.52, 0.06, 0.24), "trim_black", bevel=0.01)
        vb.add_box_g((0.0, 1.50, -1.06), (0.04, 0.09, 0.16), "trim_black")
        # Grille, chrome bar, headlights & taillights
        vb.add_box_g((0.0, 0.56, 2.09), (0.96, 0.16, 0.05), "trim_black")
        vb.add_box_g((0.0, 0.59, 2.11), (0.86, 0.03, 0.03), "chrome")
        for sx in (-0.64, 0.64):
            vb.add_box_g((sx, 0.66, 2.05), (0.34, 0.13, 0.12), "headlight", bevel=0.015)
            vb.add_box_g((sx, 0.78, -2.02), (0.40, 0.14, 0.12), "taillight", bevel=0.015)
        # Valais VS 48219 plates
        vb.add_plate_pair_g(2.12, 0.36, -2.09, 0.44, "plate_hatch")
        return vb.finalize()

    # -----------------------------------------------------------------------
    # 2) Swiss Station Wagon / Estate (Dark Alpine Navy + Roof Rails & Ski Box)
    # -----------------------------------------------------------------------
    def build_wagon(mats):
        vb = VehicleBuilder("swiss_station_wagon_navy", mats)
        r = 0.32
        vb.add_all_wheels(0.79, 1.44, -1.28, r, 0.23, spokes=6)
        prof = [
            (-2.30, 0.27), (2.30, 0.26), (2.34, 0.56), (2.20, 0.80),
            (1.26, 0.92), (0.58, 1.46), (-1.92, 1.46), (-2.26, 0.92), (-2.33, 0.58)
        ]
        vb.add_profile_extrusion_g(prof, 0.88, "paint_navy", bevel=0.055, segs=2, smooth=True)
        # Lower trim & bumpers
        vb.add_box_g((0.0, 0.25, 0.0), (1.80, 0.15, 4.44), "trim_black", bevel=0.02)
        vb.add_box_g((0.0, 0.30, 2.28), (1.76, 0.18, 0.14), "trim_black", bevel=0.02)
        vb.add_box_g((0.0, 0.32, -2.26), (1.76, 0.20, 0.14), "trim_black", bevel=0.02)
        # Twin chrome exhaust tips
        for sx in (-0.54, 0.54):
            vb.add_box_g((sx, 0.26, -2.33), (0.14, 0.06, 0.06), "chrome")
        for sx in (-0.87, 0.87):
            for wz in (1.44, -1.28):
                vb.add_wheel_arch_g(sx, wz, r + 0.01, r + 0.03, r + 0.10, 0.09, "trim_black")
        # Flush sloped wrap-around window_glass with dark interior backing
        vb.add_sloped_glass_g(0.95, 1.27, 1.42, 0.60, 1.48, out_sign=1.0)
        vb.add_sloped_glass_g(0.96, -2.25, 1.42, -1.94, 1.40, out_sign=-1.0)
        vb.add_side_window_g(0.885, 1.17, -0.56, 0.37, 2.50)
        for sx in (-0.895, 0.895):
            # Chrome beltline strip
            vb.add_box_g((sx + (0.014 if sx > 0 else -0.014), 0.97, -0.54), (0.02, 0.028, 2.66), "chrome")
            # Pillars B, C, D
            for pz in (0.02, -0.94, -1.78):
                vb.add_box_g((sx + (0.014 if sx > 0 else -0.014), 1.17, pz), (0.03, 0.39, 0.09), "trim_black")
            # Mirrors + door handles
            vb.add_box_g((sx + (0.12 if sx > 0 else -0.12), 0.98, 0.80), (0.20, 0.11, 0.14), "paint_navy", bevel=0.015)
            for hz in (0.18, -0.68):
                vb.add_box_g((sx + (0.03 if sx > 0 else -0.03), 0.86, hz), (0.04, 0.04, 0.18), "chrome")
        # Brushed silver roof rails + crossbars
        for sx in (-0.64, 0.64):
            vb.add_box_g((sx, 1.52, -0.68), (0.05, 0.05, 2.26), "alloy_silver", bevel=0.01)
            for cz in (0.24, -0.68, -1.56):
                vb.add_box_g((sx, 1.48, cz), (0.06, 0.06, 0.08), "trim_black")
        for cz in (-0.08, -1.24):
            vb.add_box_g((0.0, 1.55, cz), (1.32, 0.035, 0.07), "alloy_silver")
        # Sleek aerodynamic Alpine ski box on roof!
        ski_prof = [
            (-1.58, 1.58), (0.38, 1.58), (0.48, 1.66), (0.18, 1.80),
            (-0.78, 1.84), (-1.48, 1.80), (-1.62, 1.68)
        ]
        vb.add_profile_extrusion_g(ski_prof, 0.36, "skibox_black", bevel=0.04, segs=2, smooth=True)
        # Subtle metallic accent band on ski box
        vb.add_box_g((0.0, 1.66, -0.56), (0.74, 0.03, 1.72), "alloy_silver")
        # Grille, chrome bars, headlights & taillights
        vb.add_box_g((0.0, 0.57, 2.33), (1.02, 0.18, 0.05), "trim_black")
        vb.add_box_g((0.0, 0.62, 2.35), (0.94, 0.03, 0.03), "chrome")
        for sx in (-0.67, 0.67):
            vb.add_box_g((sx, 0.68, 2.29), (0.36, 0.12, 0.12), "headlight", bevel=0.015)
            vb.add_box_g((sx, 0.80, -2.28), (0.44, 0.14, 0.12), "taillight", bevel=0.015)
        # Valais VS 11204 plates
        vb.add_plate_pair_g(2.36, 0.37, -2.35, 0.48, "plate_wagon")
        return vb.finalize()

    # -----------------------------------------------------------------------
    # 3) Swiss Alpine Crossover SUV (Valais Crimson Red)
    # -----------------------------------------------------------------------
    def build_suv(mats):
        vb = VehicleBuilder("swiss_alpine_crossover_red", mats)
        r = 0.36
        vb.add_all_wheels(0.81, 1.38, -1.28, r, 0.25, spokes=5)
        prof = [
            (-2.14, 0.34), (2.14, 0.33), (2.18, 0.68), (2.02, 0.94),
            (1.18, 1.04), (0.48, 1.60), (-1.62, 1.60), (-2.08, 1.04), (-2.16, 0.68)
        ]
        vb.add_profile_extrusion_g(prof, 0.90, "paint_crimson", bevel=0.06, segs=2, smooth=True)
        # Rugged matte-black SUV cladding + silver front/rear skid plates
        vb.add_box_g((0.0, 0.34, 0.0), (1.86, 0.18, 4.16), "trim_black", bevel=0.025)
        vb.add_box_g((0.0, 0.30, 2.13), (1.10, 0.14, 0.10), "alloy_silver", bevel=0.015)
        vb.add_box_g((0.0, 0.31, -2.11), (1.10, 0.14, 0.10), "alloy_silver", bevel=0.015)
        for sx in (-0.89, 0.89):
            for wz in (1.38, -1.28):
                vb.add_wheel_arch_g(sx, wz, r + 0.01, r + 0.03, r + 0.11, 0.11, "trim_black")
        # Flush sloped window_glass greenhouse with dark interior backing
        vb.add_sloped_glass_g(1.07, 1.19, 1.56, 0.50, 1.50, out_sign=1.0)
        vb.add_sloped_glass_g(1.08, -2.06, 1.56, -1.64, 1.44, out_sign=-1.0)
        vb.add_side_window_g(0.905, 1.30, -0.46, 0.37, 2.14)
        for sx in (-0.915, 0.915):
            for pz in (-0.18, -1.16):
                vb.add_box_g((sx + (0.014 if sx > 0 else -0.014), 1.30, pz), (0.03, 0.40, 0.10), "trim_black")
            vb.add_box_g((sx + (0.13 if sx > 0 else -0.13), 1.09, 0.72), (0.22, 0.13, 0.15), "trim_black", bevel=0.015)
            for hz in (0.12, -0.78):
                vb.add_box_g((sx + (0.03 if sx > 0 else -0.03), 0.98, hz), (0.04, 0.04, 0.18), "paint_crimson")
        # Roof rails & rear spoiler
        for sx in (-0.68, 0.68):
            vb.add_box_g((sx, 1.66, -0.56), (0.05, 0.06, 1.98), "trim_black", bevel=0.01)
        vb.add_box_g((0.0, 1.62, -1.68), (1.60, 0.07, 0.24), "trim_black", bevel=0.01)
        # Upright grille + headlights + fog pods + taillights
        vb.add_box_g((0.0, 0.72, 2.16), (0.98, 0.28, 0.06), "trim_black")
        vb.add_box_g((0.0, 0.78, 2.19), (0.92, 0.03, 0.03), "chrome")
        vb.add_box_g((0.0, 0.66, 2.19), (0.86, 0.03, 0.03), "chrome")
        for sx in (-0.69, 0.69):
            vb.add_box_g((sx, 0.80, 2.12), (0.34, 0.14, 0.12), "headlight", bevel=0.015)
            vb.add_box_g((sx * 0.92, 0.46, 2.14), (0.18, 0.10, 0.08), "headlight", bevel=0.01)
            vb.add_box_g((sx, 0.92, -2.11), (0.44, 0.16, 0.12), "taillight", bevel=0.015)
        # Valais VS 73915 plates
        vb.add_plate_pair_g(2.20, 0.48, -2.18, 0.56, "plate_suv")
        return vb.finalize()

    # -----------------------------------------------------------------------
    # 4) Sion Commercial Delivery Box Truck (VALAIS LOGISTIQUE / SION)
    # -----------------------------------------------------------------------
    def build_box_truck(mats):
        vb = VehicleBuilder("sion_delivery_box_truck", mats)
        r = 0.39
        # Front single tires, wider rear tires (twin rear axle look)
        for sx in (-0.89, 0.89):
            vb.add_wheel_g(sx, 2.15, r, 0.26, rim_spokes=6)
            vb.add_wheel_g(sx, -1.75, r, 0.40, rim_spokes=6)
        # Heavy steel chassis frame rails
        vb.add_box_g((0.0, 0.52, -0.25), (1.36, 0.24, 5.75), "trim_black")
        # Rear mudflaps & safety underrun bar
        for sx in (-0.88, 0.88):
            vb.add_box_g((sx, 0.34, -2.28), (0.44, 0.34, 0.04), "trim_black")
        vb.add_box_g((0.0, 0.40, -3.26), (1.96, 0.14, 0.12), "trim_black")
        # White cab profile (front nose + sloped windshield)
        cab_prof = [
            (1.12, 0.42), (3.20, 0.42), (3.28, 0.78), (3.12, 1.18),
            (2.42, 1.38), (1.94, 2.34), (1.12, 2.34)
        ]
        vb.add_profile_extrusion_g(cab_prof, 1.00, "paint_white", bevel=0.05, segs=2, smooth=True)
        # Blue commercial front cab bumper & lower skirt
        vb.add_box_g((0.0, 0.52, 3.22), (2.06, 0.30, 0.22), "paint_blue_band", bevel=0.025)
        # Cab flush sloped window_glass windshield & side windows with dark backing
        vb.add_sloped_glass_g(1.42, 2.43, 2.24, 1.98, 1.76, out_sign=1.0)
        vb.add_side_window_g(1.005, 1.78, 1.68, 0.68, 0.84)
        for sx in (-1.015, 1.015):
            # Commercial twin-arm side mirrors
            vb.add_box_g((sx + (0.14 if sx > 0 else -0.14), 1.86, 2.22), (0.18, 0.05, 0.05), "trim_black")
            vb.add_box_g((sx + (0.14 if sx > 0 else -0.14), 1.56, 2.22), (0.18, 0.05, 0.05), "trim_black")
            vb.add_box_g((sx + (0.24 if sx > 0 else -0.24), 1.70, 2.22), (0.08, 0.38, 0.16), "trim_black", bevel=0.01)
            # Cab entry step (pulled cleanly behind front tire: tire rear z=1.76, step z=[1.15, 1.65])
            vb.add_box_g((sx * 0.98, 0.56, 1.40), (0.12, 0.06, 0.50), "alloy_silver")
        # Front grille + headlights
        vb.add_box_g((0.0, 0.90, 3.24), (1.28, 0.34, 0.06), "trim_black")
        vb.add_box_g((0.0, 0.96, 3.27), (1.20, 0.04, 0.03), "chrome")
        for sx in (-0.78, 0.78):
            vb.add_box_g((sx, 0.88, 3.21), (0.32, 0.20, 0.12), "headlight", bevel=0.015)
            vb.add_box_g((sx, 0.54, -3.28), (0.38, 0.14, 0.08), "taillight", bevel=0.01)
        # Main insulated cargo box (y from 0.82 to 3.08, z from -3.24 to +1.08)
        vb.add_box_g((0.0, 1.95, -1.08), (2.16, 2.26, 4.32), "paint_white", bevel=0.03, segs=1)
        # Aerodynamic roof wind deflector over cab
        def_prof = [(1.08, 2.34), (1.88, 2.34), (1.38, 2.74), (1.08, 3.02)]
        vb.add_profile_extrusion_g(def_prof, 0.92, "paint_blue_band", bevel=0.025)
        # Side aluminum rub rails & amber marker lights on box roof corners
        for sx in (-1.09, 1.09):
            vb.add_box_g((sx, 0.84, -1.08), (0.04, 0.10, 4.32), "alloy_silver")
            vb.add_box_g((sx, 3.04, 0.96), (0.06, 0.06, 0.10), "amber_beacon")
            vb.add_box_g((sx, 3.04, -3.14), (0.06, 0.06, 0.10), "taillight")
        # Outward non-mirrored side livery quads (VALAIS LOGISTIQUE / SION)
        vb.add_side_liveries_g(1.088, -3.18, 1.02, 0.90, 3.02, "truck_livery")
        # Outward non-mirrored roll-up rear shutter door (-Z face)
        vb.add_quad_g(
            (+1.00, 0.88, -3.248),
            (-1.00, 0.88, -3.248),
            (-1.00, 3.00, -3.248),
            (+1.00, 3.00, -3.248),
            (0.0, 0.0, -1.0), "truck_rollup",
        )
        # Rear hydraulic dock bumpers
        for sx in (-0.88, 0.88):
            vb.add_box_g((sx, 0.78, -3.30), (0.20, 0.18, 0.10), "trim_black")
        # Valais VS 29410 plates
        vb.add_plate_pair_g(3.34, 0.48, -3.33, 0.40, "plate_truck", w=0.52, h=0.12)
        return vb.finalize()

    # -----------------------------------------------------------------------
    # 5) Sion Municipal Maintenance Utility Van (VILLE DE SION • VOIRIE)
    # -----------------------------------------------------------------------
    def build_muni_van(mats):
        vb = VehicleBuilder("sion_municipal_utility_van", mats)
        r = 0.36
        vb.add_all_wheels(0.87, 1.82, -1.62, r, 0.25, spokes=5)
        prof = [
            (-2.72, 0.32), (2.56, 0.32), (2.76, 0.66), (2.68, 1.06),
            (2.04, 1.24), (1.38, 2.48), (-2.64, 2.48), (-2.74, 1.20)
        ]
        vb.add_profile_extrusion_g(prof, 0.99, "paint_orange", bevel=0.055, segs=2, smooth=True)
        # Black lower bumpers, split sill cladding (strictly clear of wheel arches!), wheel arches
        # Front wheel arch z=[1.36, 2.28], rear wheel arch z=[-2.08, -1.16]
        vb.add_box_g((0.0, 0.36, 0.10), (2.02, 0.20, 2.48), "trim_black", bevel=0.025)   # center sill [-1.14, 1.34]
        vb.add_box_g((0.0, 0.36, 2.52), (2.00, 0.20, 0.44), "trim_black", bevel=0.02)    # front apron [2.30, 2.74]
        vb.add_box_g((0.0, 0.36, -2.40), (2.00, 0.20, 0.60), "trim_black", bevel=0.02)   # rear apron [-2.70, -2.10]
        vb.add_box_g((0.0, 0.42, 2.70), (2.00, 0.26, 0.18), "trim_black", bevel=0.02)
        vb.add_box_g((0.0, 0.44, -2.68), (2.00, 0.26, 0.18), "alloy_silver", bevel=0.02)
        for sx in (-1.00, 1.00):
            vb.add_box_g((sx, 0.72, 0.10), (0.04, 0.14, 2.48), "trim_black")             # center rub strip
            vb.add_box_g((sx, 0.72, 2.49), (0.04, 0.14, 0.38), "trim_black")             # front rub strip
            vb.add_box_g((sx, 0.72, -2.35), (0.04, 0.14, 0.50), "trim_black")            # rear rub strip
            for wz in (1.82, -1.62):
                vb.add_wheel_arch_g(sx * 0.98, wz, r + 0.01, r + 0.03, r + 0.10, 0.10, "trim_black")
        # High-visibility front red/white hazard chevron strip (+Z face)
        vb.add_quad_g(
            (-0.92, 0.40, 2.796), (+0.92, 0.40, 2.796), (+0.92, 0.56, 2.796), (-0.92, 0.56, 2.796),
            (0.0, 0.0, 1.0), "hazard_chev",
        )
        # Cab flush sloped window_glass windshield & side windows with dark backing
        vb.add_sloped_glass_g(1.30, 2.04, 2.38, 1.44, 1.76, out_sign=1.0)
        vb.add_side_window_g(0.995, 1.82, 1.06, 0.68, 0.98)
        for sx in (-1.00, 1.00):
            vb.add_box_g((sx + (0.16 if sx > 0 else -0.16), 1.66, 1.56), (0.16, 0.34, 0.14), "trim_black", bevel=0.01)
            vb.add_box_g((sx + (0.08 if sx > 0 else -0.08), 1.66, 1.56), (0.14, 0.06, 0.06), "trim_black")
        # Rear double-door vertical seam + hinges + grab handle
        vb.add_box_g((0.0, 1.48, -2.748), (0.03, 1.86, 0.02), "trim_black")
        vb.add_box_g((-0.14, 1.16, -2.755), (0.05, 0.22, 0.04), "trim_black")
        # Roof aluminum utility ladder rack + strapped extension ladder + dual amber beacons!
        for sx in (-0.78, 0.78):
            vb.add_box_g((sx, 2.58, -0.78), (0.06, 0.06, 3.62), "ladder_alu")
        for cz in (0.78, -0.22, -1.22, -2.22):
            vb.add_box_g((0.0, 2.55, cz), (1.62, 0.05, 0.06), "ladder_alu")
            for sx in (-0.76, 0.76):
                vb.add_box_g((sx, 2.51, cz), (0.06, 0.10, 0.07), "trim_black")
        # Aluminum extension ladder resting on rack (offset left-side +X)
        for lx in (0.18, 0.62):
            vb.add_box_g((lx, 2.64, -0.78), (0.045, 0.09, 3.44), "ladder_alu")
        for rz in range(-230, 82, 34):
            vb.add_box_g((0.40, 2.64, rz / 100.0), (0.44, 0.035, 0.035), "ladder_alu")
        # Dual amber rotating roof beacons (front & rear corners)
        for bx, bz in ((-0.52, 0.96), (0.52, -2.38)):
            vb.add_cylinder_y_g((bx, 2.58, bz), 0.11, 0.16, "amber_beacon", segs=14)
            vb.add_cylinder_y_g((bx, 2.50, bz), 0.12, 0.04, "trim_black", segs=14)
        # Outward non-mirrored side livery quads (VILLE DE SION • VOIRIE)
        vb.add_side_liveries_g(0.998, -2.58, 0.44, 1.04, 2.02, "muni_livery")
        # Outward non-mirrored rear municipal hazard/VOIRIE quad (-Z)
        vb.add_quad_g(
            (+0.88, 0.72, -2.752), (-0.88, 0.72, -2.752), (-0.88, 1.44, -2.752), (+0.88, 1.44, -2.752),
            (0.0, 0.0, -1.0), "muni_rear",
        )
        # Grille, headlights, taillights
        vb.add_box_g((0.0, 0.86, 2.74), (1.16, 0.28, 0.06), "trim_black")
        for sx in (-0.74, 0.74):
            vb.add_box_g((sx, 0.90, 2.71), (0.30, 0.18, 0.12), "headlight", bevel=0.015)
            vb.add_box_g((sx, 1.06, -2.74), (0.20, 0.46, 0.08), "taillight", bevel=0.01)
        # Valais VS 8041 plates
        vb.add_plate_pair_g(2.80, 0.62, -2.76, 0.56, "plate_muni")
        return vb.finalize()

    # -----------------------------------------------------------------------
    # 6) Swiss Post Electric Parcel Van (LA POSTE / DIE POST — Iconic Yellow)
    # -----------------------------------------------------------------------
    def build_post_van(mats):
        vb = VehicleBuilder("swiss_post_delivery_van", mats)
        r = 0.34
        vb.add_all_wheels(0.84, 1.66, -1.50, r, 0.24, spokes=5)
        prof = [
            (-2.50, 0.28), (2.34, 0.28), (2.54, 0.62), (2.44, 0.98),
            (1.80, 1.18), (1.16, 2.24), (-2.42, 2.24), (-2.52, 1.12)
        ]
        vb.add_profile_extrusion_g(prof, 0.96, "paint_post_yellow", bevel=0.06, segs=2, smooth=True)
        # Black lower bumpers, split sill cladding (strictly clear of wheel arches!), sliding door rail
        # Front wheel arch z=[1.22, 2.10], rear wheel arch z=[-1.94, -1.06]
        vb.add_box_g((0.0, 0.32, 0.08), (1.96, 0.18, 2.24), "trim_black", bevel=0.025)   # center sill [-1.04, 1.20]
        vb.add_box_g((0.0, 0.32, 2.32), (1.94, 0.18, 0.40), "trim_black", bevel=0.02)    # front apron [2.12, 2.52]
        vb.add_box_g((0.0, 0.32, -2.22), (1.94, 0.18, 0.52), "trim_black", bevel=0.02)   # rear apron [-2.48, -1.96]
        vb.add_box_g((0.0, 0.38, 2.48), (1.94, 0.24, 0.16), "trim_black", bevel=0.02)
        vb.add_box_g((0.0, 0.40, -2.46), (1.94, 0.22, 0.16), "trim_black", bevel=0.02)
        for sx in (-0.97, 0.97):
            vb.add_box_g((sx, 0.68, 0.08), (0.04, 0.12, 2.24), "trim_black")             # center rub strip
            vb.add_box_g((sx, 0.68, 2.29), (0.04, 0.12, 0.34), "trim_black")             # front rub strip
            vb.add_box_g((sx, 0.68, -2.18), (0.04, 0.12, 0.44), "trim_black")            # rear rub strip
            # Sliding-door track rail (positioned neatly BELOW the livery black bar!)
            vb.add_box_g((sx, 0.88, -1.04), (0.03, 0.042, 1.48), "trim_black")
            # EV green charge-port stripe accent on front fender
            vb.add_box_g((sx, 0.88, 1.98), (0.03, 0.06, 0.48), "ev_green")
            for wz in (1.66, -1.50):
                vb.add_wheel_arch_g(sx * 0.98, wz, r + 0.01, r + 0.03, r + 0.10, 0.10, "trim_black")
        # Cab flush sloped window_glass windshield & side windows with dark backing
        vb.add_sloped_glass_g(1.24, 1.80, 2.14, 1.24, 1.68, out_sign=1.0)
        vb.add_side_window_g(0.965, 1.66, 0.88, 0.62, 0.88)
        for sx in (-0.97, 0.97):
            vb.add_box_g((sx + (0.14 if sx > 0 else -0.14), 1.46, 1.38), (0.18, 0.24, 0.13), "trim_black", bevel=0.015)
        # Rear double door seam (below banner so text stays clean!) + handle + high brake light
        vb.add_box_g((0.0, 0.94, -2.525), (0.03, 0.84, 0.02), "trim_black")
        vb.add_box_g((0.14, 1.00, -2.532), (0.05, 0.20, 0.04), "trim_black")
        vb.add_box_g((0.0, 2.20, -2.47), (0.48, 0.06, 0.06), "taillight")
        # Outward non-mirrored side livery quads (LA POSTE / DIE POST)
        vb.add_side_liveries_g(0.968, -2.38, 0.26, 0.94, 1.88, "post_livery")
        # Outward non-mirrored rear LA POSTE graphic quad (-Z)
        vb.add_quad_g(
            (+0.84, 1.38, -2.530), (-0.84, 1.38, -2.530), (-0.84, 2.04, -2.530), (+0.84, 2.04, -2.530),
            (0.0, 0.0, -1.0), "post_rear",
        )
        # Grille, EV stripe, headlights, taillights
        vb.add_box_g((0.0, 0.78, 2.52), (1.06, 0.24, 0.06), "trim_black")
        vb.add_box_g((0.0, 0.88, 2.54), (1.00, 0.035, 0.03), "ev_green")
        for sx in (-0.70, 0.70):
            vb.add_box_g((sx, 0.84, 2.49), (0.30, 0.16, 0.12), "headlight", bevel=0.015)
            vb.add_box_g((sx, 0.96, -2.52), (0.18, 0.42, 0.08), "taillight", bevel=0.01)
        # Valais VS 55102 plates
        vb.add_plate_pair_g(2.57, 0.48, -2.54, 0.52, "plate_post")
        return vb.finalize()

    # -----------------------------------------------------------------------
    # GLB Export + Strict Contract Verification
    # -----------------------------------------------------------------------
    def export_glb_verified(obj: bpy.types.Object, path: pathlib.Path) -> dict[str, Any]:
        bpy.ops.object.select_all(action="DESELECT")
        obj.select_set(True)
        bpy.context.view_layer.objects.active = obj
        bpy.ops.export_scene.gltf(
            filepath=str(path),
            export_format="GLB",
            use_selection=True,
            export_yup=True,
            export_apply=True,
            export_texcoords=True,
            export_normals=True,
            export_materials="EXPORT",
            export_draco_mesh_compression_enable=False,
        )
        raw = path.read_bytes()
        magic, ver, _ = struct.unpack_from("<III", raw, 0)
        assert magic == 0x46546C67 and ver == 2, f"Bad GLB header on {path.name}"
        jlen, jtype = struct.unpack_from("<II", raw, 12)
        assert jtype == 0x4E4F534A, f"Missing JSON chunk on {path.name}"
        doc = json.loads(raw[20:20 + jlen].decode("utf-8"))
        blen, btype = struct.unpack_from("<II", raw, 20 + jlen)
        assert btype == 0x004E4942, f"Missing BIN chunk on {path.name}"
        bin_data = raw[28 + jlen:28 + jlen + blen]

        exts = set(doc.get("extensionsRequired", [])) | set(doc.get("extensionsUsed", []))
        bad = exts & {"KHR_draco_mesh_compression", "EXT_meshopt_compression", "KHR_texture_basisu"}
        assert not bad, f"Forbidden extension(s) in {path.name}: {bad}"

        # Assert doubleSided=false on ALL materials & verify window_glass contract
        found_glass = False
        for mat in doc.get("materials", []):
            mname = mat.get("name", "")
            assert not mat.get("doubleSided", False), f"doubleSided=true on {mname} in {path.name}"
            if mname == "window_glass":
                found_glass = True
                assert mat.get("alphaMode") == "BLEND", f"window_glass alphaMode != BLEND in {path.name}: {mat}"
                pbr = mat.get("pbrMetallicRoughness", {})
                assert "baseColorTexture" not in pbr and "normalTexture" not in mat, f"window_glass must be untextured in {path.name}"
        assert found_glass, f"Missing window_glass material in {path.name}"

        # Assert embedded JPEG images only (zero PNG/WebP/KTX2)
        for idx, img in enumerate(doc.get("images", [])):
            mt = img.get("mimeType", "")
            assert mt == "image/jpeg", f"Non-JPEG image[{idx}] ({mt}) in {path.name}"
            bv = doc["bufferViews"][img["bufferView"]]
            off = bv.get("byteOffset", 0)
            assert bin_data[off:off + 2] == b"\xff\xd8", f"Image[{idx}] in {path.name} missing JPEG SOI!"

        # Check mesh min Y == 0.000
        min_y = min(acc["min"][1] for acc in doc.get("accessors", []) if acc.get("type") == "VEC3" and "min" in acc)
        # Note: normal accessors also have VEC3 min=-1; check POSITION accessors specifically
        pos_mins = []
        for mesh in doc.get("meshes", []):
            for prim in mesh.get("primitives", []):
                pi = prim.get("attributes", {}).get("POSITION")
                if pi is not None:
                    pos_mins.append(doc["accessors"][pi]["min"][1])
        mesh_min_y = min(pos_mins)
        assert abs(mesh_min_y) <= 0.004, f"{path.name} wheel bottom min_y={mesh_min_y:.4f} != 0.0!"

        return {
            "name": path.name,
            "bytes": len(raw),
            "mats": len(doc.get("materials", [])),
            "imgs": len(doc.get("images", [])),
            "min_y": mesh_min_y,
        }

    bpy.ops.wm.read_factory_settings(use_empty=True)
    results = []
    with tempfile.TemporaryDirectory(prefix="sion_vehicles_tex_") as td:
        tex = generate_textures(pathlib.Path(td))
        mats = build_materials(tex)
        builders = [
            build_hatchback,
            build_wagon,
            build_suv,
            build_box_truck,
            build_muni_van,
            build_post_van,
        ]
        for fn, pname in zip(builders, PROP_NAMES):
            obj = fn(mats)
            info = export_glb_verified(obj, out_dir / f"{pname}.glb")
            results.append(info)
            bpy.data.objects.remove(obj, do_unlink=True)

    total_bytes = sum(r["bytes"] for r in results)
    print(f"[VEHICLES BUILD] Exported {len(results)} GLBs:")
    for r in results:
        print(f"  - {r['name']}: {r['bytes']:,} bytes ({r['bytes']/1024:.1f} KiB) | mats={r['mats']} imgs={r['imgs']} min_y={r['min_y']:.4f}")
    print(f"  TOTAL: {total_bytes:,} bytes ({total_bytes/(1024*1024):.3f} MiB) / budget 1.400 MiB")
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB footprint {total_bytes} exceeds 1.4 MiB budget ({MAX_TOTAL_GLB_BYTES})!")

    if preview_dir is not None:
        _render_previews(out_dir, preview_dir)


def _render_previews(out_dir: pathlib.Path, preview_dir: pathlib.Path) -> None:
    import bpy
    import numpy as np
    from mathutils import Vector

    def setup_scene(sc, sun_energy: float = 4.2, sky_col=(0.56, 0.72, 0.92, 1.0)):
        sc.render.engine = "BLENDER_EEVEE"
        sc.eevee.taa_render_samples = 24
        sc.view_settings.view_transform = "AgX"
        sc.view_settings.exposure = -0.1
        world = bpy.data.worlds.new("VehWorld")
        sc.world = world
        world.use_nodes = True
        bg = world.node_tree.nodes.get("Background")
        if bg:
            bg.inputs["Color"].default_value = sky_col
            bg.inputs["Strength"].default_value = 0.95
        sun = bpy.data.lights.new("Sun", type="SUN")
        sun.energy = sun_energy
        sun.color = (1.0, 0.95, 0.88)
        sun.angle = math.radians(1.6)
        sun_o = bpy.data.objects.new("Sun", sun)
        sun_o.rotation_euler = (math.radians(46), math.radians(14), math.radians(-38))
        sc.collection.objects.link(sun_o)
        fill = bpy.data.lights.new("Fill", type="AREA")
        fill.energy = 140.0
        fill.color = (0.76, 0.88, 1.0)
        fill.size = 12.0
        fill_o = bpy.data.objects.new("Fill", fill)
        fill_o.location = (-8.0, 8.0, 7.0)
        fill_o.rotation_euler = (math.radians(52), 0.0, math.radians(-140))
        sc.collection.objects.link(fill_o)

    def aim(cam, loc: Vector, tgt: Vector, lens: float = 38.0):
        cam.location = loc
        cam.rotation_euler = (tgt - loc).normalized().to_track_quat("-Z", "Y").to_euler()
        cam.data.lens = lens

    def add_ground(sc, color=(0.24, 0.25, 0.27, 1.0), size=90.0):
        bpy.ops.mesh.primitive_plane_add(size=size, location=(0.0, 0.0, 0.0))
        g = bpy.context.active_object
        gm = bpy.data.materials.new("Ground")
        gm.use_nodes = True
        bsdf = gm.node_tree.nodes.get("Principled BSDF")
        bsdf.inputs["Base Color"].default_value = color
        bsdf.inputs["Roughness"].default_value = 0.90
        g.data.materials.append(gm)

    # 1) 3x2 Studio Contact Sheet (1920x960) — front 3/4 hero views of all 6 vehicles
    cells = [
        ("swiss_compact_hatchback_silver", Vector((4.6, -5.2, 2.0)), Vector((0.0, 0.0, 0.72)), 40.0),
        ("swiss_station_wagon_navy",       Vector((5.0, -5.6, 2.2)), Vector((0.0, 0.0, 0.85)), 40.0),
        ("swiss_alpine_crossover_red",     Vector((4.8, -5.4, 2.1)), Vector((0.0, 0.0, 0.82)), 40.0),
        ("sion_delivery_box_truck",        Vector((6.8, -7.8, 3.0)), Vector((0.0, 0.0, 1.45)), 38.0),
        ("sion_municipal_utility_van",     Vector((6.0, -6.8, 2.6)), Vector((0.0, 0.0, 1.25)), 38.0),
        ("swiss_post_delivery_van",        Vector((5.6, -6.4, 2.4)), Vector((0.0, 0.0, 1.12)), 38.0),
    ]
    cw, ch = 640, 480
    sheet = np.zeros((ch * 2, cw * 3, 4), dtype=np.uint8)
    sheet[:, :, :3] = (32, 38, 48)
    sheet[:, :, 3] = 255

    with tempfile.TemporaryDirectory(prefix="veh_cells_") as td:
        for idx, (pname, loc, tgt, lens) in enumerate(cells):
            bpy.ops.wm.read_factory_settings(use_empty=True)
            sc = bpy.context.scene
            setup_scene(sc, sun_energy=4.4, sky_col=(0.58, 0.74, 0.92, 1.0))
            bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{pname}.glb"))
            add_ground(sc, color=(0.24, 0.26, 0.28, 1.0))
            cam_d = bpy.data.cameras.new("Cam")
            cam_o = bpy.data.objects.new("Cam", cam_d)
            sc.collection.objects.link(cam_o)
            sc.camera = cam_o
            aim(cam_o, loc, tgt, lens)
            sc.render.resolution_x = cw
            sc.render.resolution_y = ch
            sc.render.image_settings.file_format = "PNG"
            p = pathlib.Path(td) / f"{idx}.png"
            sc.render.filepath = str(p)
            bpy.ops.render.render(write_still=True)
            im = bpy.data.images.load(str(p))
            arr = (np.array(im.pixels[:], dtype=np.float32).reshape(ch, cw, 4)[::-1] * 255.0).clip(0, 255).astype(np.uint8)
            bpy.data.images.remove(im)
            r0, c0 = (idx // 3) * ch, (idx % 3) * cw
            sheet[r0:r0 + ch, c0:c0 + cw] = arr
    out_sheet = preview_dir / "vehicles_contact_sheet.png"
    write_png_u8(out_sheet, sheet)
    print(f"[VEHICLES PREVIEW] Wrote {out_sheet}")

    # 2) 3x2 Livery & Valais Plate Non-Mirroring Check (1920x960)
    # Shows opposite sides (+X, -X) and rear (-Z) of the commercial/municipal/post vans + front/rear car plates!
    lcells = [
        ("sion_delivery_box_truck",    Vector((9.2, 0.0, 2.0)),    Vector((0.0, 0.0, 1.65)), 40.0),  # +X side
        ("sion_delivery_box_truck",    Vector((-9.2, 0.0, 2.0)),   Vector((0.0, 0.0, 1.65)), 40.0),  # -X side
        ("sion_delivery_box_truck",    Vector((0.0, 9.2, 1.85)),   Vector((0.0, 0.0, 1.55)), 42.0),  # rear rollup + VS plate
        ("sion_municipal_utility_van", Vector((-8.2, 0.6, 1.6)),   Vector((0.0, 0.4, 1.35)), 42.0),  # -X VOIRIE
        ("swiss_post_delivery_van",    Vector((7.6, 0.5, 1.45)),   Vector((0.0, 0.3, 1.25)), 42.0),  # +X LA POSTE
        ("swiss_post_delivery_van",    Vector((0.0, 6.8, 1.35)),   Vector((0.0, 0.0, 1.12)), 44.0),  # rear LA POSTE + VS plate
    ]
    lsheet = np.zeros((ch * 2, cw * 3, 4), dtype=np.uint8)
    lsheet[:, :, :3] = (32, 38, 48)
    lsheet[:, :, 3] = 255
    with tempfile.TemporaryDirectory(prefix="veh_livery_") as td:
        for idx, (pname, loc, tgt, lens) in enumerate(lcells):
            bpy.ops.wm.read_factory_settings(use_empty=True)
            sc = bpy.context.scene
            setup_scene(sc, sun_energy=3.8, sky_col=(0.68, 0.78, 0.90, 1.0))
            bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{pname}.glb"))
            add_ground(sc, color=(0.24, 0.26, 0.28, 1.0))
            cam_d = bpy.data.cameras.new("Cam")
            cam_o = bpy.data.objects.new("Cam", cam_d)
            sc.collection.objects.link(cam_o)
            sc.camera = cam_o
            aim(cam_o, loc, tgt, lens)
            sc.render.resolution_x = cw
            sc.render.resolution_y = ch
            sc.render.image_settings.file_format = "PNG"
            p = pathlib.Path(td) / f"l{idx}.png"
            sc.render.filepath = str(p)
            bpy.ops.render.render(write_still=True)
            im = bpy.data.images.load(str(p))
            arr = (np.array(im.pixels[:], dtype=np.float32).reshape(ch, cw, 4)[::-1] * 255.0).clip(0, 255).astype(np.uint8)
            bpy.data.images.remove(im)
            r0, c0 = (idx // 3) * ch, (idx % 3) * cw
            lsheet[r0:r0 + ch, c0:c0 + cw] = arr
    out_liv = preview_dir / "vehicles_livery_check.png"
    write_png_u8(out_liv, lsheet)
    print(f"[VEHICLES PREVIEW] Wrote {out_liv}")

    # 3) Sunlit Swiss Parking Lot & Loading Apron Diorama (1280x720)
    bpy.ops.wm.read_factory_settings(use_empty=True)
    sc = bpy.context.scene
    setup_scene(sc, sun_energy=4.6, sky_col=(0.50, 0.70, 0.94, 1.0))
    add_ground(sc, color=(0.21, 0.22, 0.24, 1.0), size=120.0)
    # Paint crisp white parking stall lines + concrete apron curb
    line_mat = bpy.data.materials.new("ParkingLine")
    line_mat.use_nodes = True
    line_mat.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.86, 0.87, 0.88, 1.0)
    curb_mat = bpy.data.materials.new("Curb")
    curb_mat.use_nodes = True
    curb_mat.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.56, 0.55, 0.52, 1.0)

    for sx in (-6.5, -3.2, 0.1, 3.4, 6.7):
        bpy.ops.mesh.primitive_cube_add(size=1.0, location=(sx, 0.2, 0.008))
        ln = bpy.context.active_object
        ln.scale = (0.12, 5.4, 0.015)
        ln.data.materials.append(line_mat)
    bpy.ops.mesh.primitive_cube_add(size=1.0, location=(0.0, 3.6, 0.09))
    cb = bpy.context.active_object
    cb.scale = (28.0, 0.36, 0.18)
    cb.data.materials.append(curb_mat)

    placements = [
        ("swiss_compact_hatchback_silver", (-4.85, 0.0, 0.0), 0.0),
        ("swiss_station_wagon_navy",       (-1.55, 0.0, 0.0), 0.0),
        ("swiss_alpine_crossover_red",     ( 1.75, 0.0, 0.0), 180.0),
        ("swiss_post_delivery_van",        ( 5.05, 0.0, 0.0), 0.0),
        ("sion_municipal_utility_van",     (-4.20, -8.2, 0.0), 90.0),
        ("sion_delivery_box_truck",        ( 3.60, -8.4, 0.0), -90.0),
    ]
    for pname, pos, yaw_d in placements:
        before = set(bpy.data.objects)
        bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{pname}.glb"))
        added = [o for o in bpy.data.objects if o not in before and o.parent is None]
        for o in added:
            o.location = pos
            o.rotation_euler = (0.0, 0.0, math.radians(yaw_d))

    cam_d = bpy.data.cameras.new("Cam")
    cam_o = bpy.data.objects.new("Cam", cam_d)
    sc.collection.objects.link(cam_o)
    sc.camera = cam_o
    aim(cam_o, Vector((15.5, -18.5, 8.8)), Vector((-0.6, -2.2, 1.0)), 30.0)
    sc.render.resolution_x = 1280
    sc.render.resolution_y = 720
    sc.render.image_settings.file_format = "PNG"
    dio_path = preview_dir / "vehicles_parking_diorama.png"
    sc.render.filepath = str(dio_path)
    bpy.ops.render.render(write_still=True)
    print(f"[VEHICLES PREVIEW] Wrote {dio_path}")


# ===========================================================================
# PART 2: STRICT OFF-STREET PARKING GROUNDING & FLEET PLACEMENT GENERATOR
# ===========================================================================

def _place_in_venv(out_dir: pathlib.Path, preview_dir: pathlib.Path | None) -> None:
    import imagecodecs
    import numpy as np
    from scipy.ndimage import distance_transform_edt

    sys.path.insert(0, str(REPO_ROOT / "tools" / "maps" / "sion" / "kits"))
    import place_curated_props as pcp

    # Verify GLBs & strict 1.4 MiB budget
    total_bytes = 0
    for n in PROP_NAMES:
        gp = out_dir / f"{n}.glb"
        if not gp.exists():
            raise RuntimeError(f"Missing GLB: {gp}")
        total_bytes += gp.stat().st_size
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB footprint {total_bytes} exceeds 1.4 MiB budget ({MAX_TOTAL_GLB_BYTES})!")

    # 1) Load RSTR streets & rails
    rstr = pcp.RstrIndex(SION_MAP_DIR / "streets_sion.rstr")

    # 2) Water mask
    smask = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface_mask.png"))
    mh, mw = smask.shape[:2]

    def water_alpha(x: float, z: float) -> int:
        mx = int(np.clip((x + 1536.0) / 3072.0 * mw, 0, mw - 1))
        mz = int(np.clip((z + 1536.0) / 3072.0 * mh, 0, mh - 1))
        return int(smask[mz, mx, 3])

    # 3) Buildings (ALL Sion AABBs in inner bounds)
    braw = (SION_MAP_DIR / "buildings_cga.bin").read_bytes()
    _, _, bcnt, _ = struct.unpack_from("<4sIII", braw, 0)
    bbody = zlib.decompress(braw[64:])
    bldgs: list[tuple[float, float, float, float]] = []
    for i in range(bcnt):
        rec = struct.unpack_from("<HBBBBBBII3f3fffQIHH", bbody, i * 64)
        bx0, bz0 = float(rec[9]), float(rec[11])
        bx1, bz1 = float(rec[12]), float(rec[14])
        if bx1 >= -1250 and bx0 <= 1250 and bz1 >= -950 and bz0 <= 1050:
            bldgs.append((bx0, bx1, bz0, bz1))

    # 4) tracks_sion.rdtk & crossings_sion.json
    rdtk_raw = (SION_MAP_DIR / "tracks_sion.rdtk").read_bytes()
    r_magic, r_ver, r_cnt, _, _, _ = struct.unpack_from("<4sIIffI", rdtk_raw, 0)
    if r_magic != b"RDTK" or r_ver != 1:
        raise RuntimeError(f"Unexpected tracks_sion.rdtk header: {r_magic} v{r_ver}")
    graded_tracks = [struct.unpack_from("<5f", rdtk_raw, 24 + i * 44) for i in range(r_cnt)]
    crossings_doc = json.loads((SION_MAP_DIR / "crossings_sion.json").read_text(encoding="utf-8"))
    graded_ramps = [
        (float(r["x"]), float(r["z"]), float(r["yawRad"]), float(r["halfLen"]), float(r["halfWidth"]))
        for r in crossings_doc.get("ramps", [])
    ]

    def _obb_dist(x: float, z: float, cx: float, cz: float, yaw: float, hl: float, hw: float) -> float:
        c, s = math.cos(yaw), math.sin(yaw)
        dx, dz = x - cx, z - cz
        u = dx * c + dz * s
        v = -dx * s + dz * c
        return math.hypot(max(0.0, abs(u) - hl), max(0.0, abs(v) - hw))

    def min_graded_cut_dist(x: float, z: float) -> float:
        best = 999.0
        for tx, tz, yaw, hl, hw in graded_tracks:
            if abs(tx - x) > 85 or abs(tz - z) > 85:
                continue
            d = _obb_dist(x, z, tx, tz, yaw, hl, hw)
            if d < best:
                best = d
        for rx, rz, yaw, hl, hw in graded_ramps:
            if abs(rx - x) > 85 or abs(rz - z) > 85:
                continue
            d = min(_obb_dist(x, z, rx, rz, yaw, hl, hw), _obb_dist(x, z, rx, rz, -yaw, hl, hw))
            if d < best:
                best = d
        return best

    # 5) Trees
    traw = (SION_MAP_DIR / "trees_sion.bin").read_bytes()
    _, _, tcnt, _ = struct.unpack_from("<4sIII", traw, 0)
    trees: list[tuple[float, float]] = []
    for i in range(tcnt):
        _tid, _tx, _tz, tx, _ty, tz, _yaw, _hm, _cr = struct.unpack_from("<HBBffffff", traw, 16 + i * 30)
        if -1250 <= tx <= 1250 and -950 <= tz <= 1050:
            trees.append((tx, tz))

    # 6) ALL prior curated placements (props + landmarks + root manifest)
    existing_pts: list[tuple[float, float, str]] = []
    for p in sorted(KITS_DIR.rglob("placements.json")) + [KITS_DIR / "sion_curated_placements.json"]:
        if p.parent == out_dir or not p.exists():
            continue
        data = json.loads(p.read_text(encoding="utf-8"))
        items = data if isinstance(data, list) else data.get("placements", [])
        for it in items:
            if "x" in it and "z" in it:
                ex, ez = float(it["x"]), float(it["z"])
                existing_pts.append((ex, ez, p.parent.name))

    # Spatial grid accelerators for blazing-fast city-wide search
    CELL = 32.0

    def build_spatial(pts, pad=0.0):
        g: dict[tuple[int, int], list] = {}
        for item in pts:
            ix = int(math.floor(item[0] / CELL))
            iz = int(math.floor(item[1] / CELL))
            g.setdefault((ix, iz), []).append(item)
        return g

    tree_grid = build_spatial(trees)
    exist_grid = build_spatial(existing_pts)

    bldg_grid: dict[tuple[int, int], list] = {}
    for b in bldgs:
        x0, x1, z0, z1 = b
        for ix in range(int(math.floor((x0 - 8) / CELL)), int(math.floor((x1 + 8) / CELL)) + 1):
            for iz in range(int(math.floor((z0 - 8) / CELL)), int(math.floor((z1 + 8) / CELL)) + 1):
                bldg_grid.setdefault((ix, iz), []).append(b)

    def min_bldg_dist(x: float, z: float) -> float:
        best = 999.0
        for bx0, bx1, bz0, bz1 in bldg_grid.get((int(math.floor(x / CELL)), int(math.floor(z / CELL))), ()):
            dx = max(0.0, bx0 - x, x - bx1)
            dz = max(0.0, bz0 - z, z - bz1)
            d = math.hypot(dx, dz)
            if d < best:
                best = d
        return best

    def min_pt_dist(grid, x: float, z: float) -> float:
        cx, cz = int(math.floor(x / CELL)), int(math.floor(z / CELL))
        best = 999.0
        for ix in (cx - 1, cx, cx + 1):
            for iz in (cz - 1, cz, cz + 1):
                for item in grid.get((ix, iz), ()):
                    d = math.hypot(x - item[0], z - item[1])
                    if d < best:
                        best = d
        return best

    # Coarse 4m city raster solely for discovering wide off-street parking lots & aprons!
    X0, X1, Z0, Z1 = -1120, 1080, -720, 960
    STEP = 4
    GW, GH = (X1 - X0) // STEP, (Z1 - Z0) // STEP
    surf_grid = np.full((GH, GW), -1, dtype=np.int16)
    feat_grid = np.zeros((GH, GW), dtype=np.int16)
    for tz in range(16):
        for tx in range(16):
            tris = rstr.load_tile(tx, tz)
            if not tris:
                continue
            bx0 = -1536 + tx * 192
            bz0 = -1536 + tz * 192
            if bx0 + 192 < X0 or bx0 >= X1 or bz0 + 192 < Z0 or bz0 >= Z1:
                continue
            for minx, maxx, minz, maxz, v0, v1, v2 in tris:
                if maxx < X0 or minx >= X1 or maxz < Z0 or minz >= Z1:
                    continue
                cx = (v0[0] + v1[0] + v2[0]) / 3.0
                cz = (v0[2] + v1[2] + v2[2]) / 3.0
                gx = int((cx - X0) // STEP)
                gz = int((cz - Z0) // STEP)
                if 0 <= gx < GW and 0 <= gz < GH:
                    if surf_grid[gz, gx] == -1 or (v0[4] != 0) or (v0[3] in (5, 6)):
                        surf_grid[gz, gx] = v0[3]
                        feat_grid[gz, gx] = v0[4]

    dist_cw = distance_transform_edt(feat_grid == 0) * STEP
    dist_rail = distance_transform_edt(~np.isin(surf_grid, [5, 6])) * STEP
    dist_asph = distance_transform_edt(surf_grid != 0) * STEP

    # Exact RSTR validator for every vehicle footprint & all 4 wheels!
    ALLOWED_SURFS = {1, 2, 4}  # OldTownPaves, SidewalkGranite/Apron, PlazaPaves (never Asphalt/Rail/Curb/Stadium/Roundabout)

    def validate_vehicle(x: float, z: float, yaw_deg: float, asset: str) -> tuple[bool, str, float, float, float, float]:
        sp = VEHICLE_SPECS[asset]
        hw, hl = sp["half_w"], sp["half_l"]
        wx_o, zf, zr = sp["wx"], sp["zf"], sp["zr"]
        yr = math.radians(yaw_deg)
        fx, fz = math.sin(yr), math.cos(yr)
        rx, rz = math.cos(yr), -math.sin(yr)

        def to_w(lx: float, lz: float) -> tuple[float, float]:
            return x + lx * rx + lz * fx, z + lx * rz + lz * fz

        # 1) All 4 wheels + center must be strictly flat non-carriageway RSTR apron/lot
        wheel_pts = [
            to_w(-wx_o, zf), to_w(+wx_o, zf),
            to_w(-wx_o, zr), to_w(+wx_o, zr),
            (x, z),
        ]
        # Bumper/corner checks for full body envelope
        body_pts = wheel_pts + [
            to_w(-hw, -hl), to_w(+hw, -hl), to_w(-hw, +hl), to_w(+hw, +hl),
            to_w(0.0, -hl), to_w(0.0, +hl), to_w(-hw, 0.0), to_w(+hw, 0.0),
        ]

        ys_wheels = []
        for px, pz in body_pts:
            if not (X0 + 8 <= px <= X1 - 8 and Z0 + 8 <= pz <= Z1 - 8):
                return False, "oob", 0.0, 0.0, 0.0, 0.0
            if water_alpha(px, pz) > 15:
                return False, "water", 0.0, 0.0, 0.0, 0.0
            rs = rstr.sample(px, pz)
            if rs is None:
                return False, "off_rstr", 0.0, 0.0, 0.0, 0.0
            ry, surf, feat = rs
            if surf not in ALLOWED_SURFS:
                return False, f"surf({surf})", 0.0, 0.0, 0.0, 0.0
            if feat != 0:
                return False, f"feat({feat})", 0.0, 0.0, 0.0, 0.0
            if (px, pz) in wheel_pts:
                ys_wheels.append(ry)

        cy = ys_wheels[4]
        max_dy = max(ys_wheels) - min(ys_wheels)
        if max_dy > 0.08:
            return False, f"dy({max_dy:.3f})", cy, max_dy, 0.0, 0.0

        # 2) Clearance halo vs carriageway markings & rail tracks
        for ang in range(0, 360, 45):
            rad = math.radians(ang)
            ca, sa = math.cos(rad), math.sin(rad)
            # 4.0m ring: zero marked carriageway, zero rail
            for px, pz in body_pts[::2]:
                rs4 = rstr.sample(px + 4.0 * ca, pz + 4.0 * sa)
                if rs4 is not None:
                    if rs4[2] != 0:
                        return False, "near_cw_mark", cy, max_dy, 0.0, 0.0
                    if rs4[1] in (5, 6):
                        return False, "near_rail", cy, max_dy, 0.0, 0.0
                # Check asphalt carriageway proximity (keep parked cars off active asphalt road lanes!)
                rs2 = rstr.sample(px + 2.2 * ca, pz + 2.2 * sa)
                if rs2 is not None and rs2[1] == 0:
                    return False, "near_asphalt", cy, max_dy, 0.0, 0.0
            # 8.0m cardinal ring: zero rail
            if ang % 90 == 0:
                rs8 = rstr.sample(x + 8.0 * ca, z + 8.0 * sa)
                if rs8 is not None and rs8[1] in (5, 6):
                    return False, "rail_8m", cy, max_dy, 0.0, 0.0

        # 3) Buildings, graded rail cuts/ramps, trees, ALL prior curated manifests
        min_ed = 999.0
        for px, pz in body_pts:
            if min_bldg_dist(px, pz) < 2.0:
                return False, "bldg", cy, max_dy, 0.0, 0.0
            if min_graded_cut_dist(px, pz) < 6.0:
                return False, "graded_cut", cy, max_dy, 0.0, 0.0
            if min_pt_dist(tree_grid, px, pz) < 2.5:
                return False, "tree", cy, max_dy, 0.0, 0.0
            ed = min_pt_dist(exist_grid, px, pz)
            if ed < 4.0:
                return False, "existing", cy, max_dy, 0.0, ed
            if ed < min_ed:
                min_ed = ed

        # Seat wheels gently flush (lowest wheel minus 0.008m contact patch depression)
        y_off = min(0.0, min(ys_wheels) - cy) - 0.008
        return True, "ok", round(cy, 3), round(max_dy, 4), round(y_off, 4), round(min_ed, 2)

    def obb_overlap(a: dict[str, Any], b: dict[str, Any], margin: float = 0.85) -> bool:
        def corners(it):
            sp = VEHICLE_SPECS[it["asset"]]
            hw, hl = sp["half_w"] + margin * 0.5, sp["half_l"] + margin * 0.5
            yr = math.radians(it["yawDeg"])
            fx, fz = math.sin(yr), math.cos(yr)
            rx, rz = math.cos(yr), -math.sin(yr)
            cx, cz = it["x"], it["z"]
            return [
                (cx + sx * rx + sz * fx, cz + sx * rz + sz * fz)
                for sx, sz in ((-hw, -hl), (hw, -hl), (hw, hl), (-hw, hl))
            ]

        ca, cb = corners(a), corners(b)
        for poly in (ca, cb):
            for i in range(4):
                x0, z0 = poly[i]
                x1, z1 = poly[(i + 1) % 4]
                ax, az = -(z1 - z0), (x1 - x0)
                pa = [px * ax + pz * az for px, pz in ca]
                pb = [px * ax + pz * az for px, pz in cb]
                if max(pa) <= min(pb) or max(pb) <= min(pa):
                    return False
        return True

    # District-authentic vehicle mixes across Sion's wide off-street parking aprons!
    # Format: (zone_name, x0, x1, z0, z1, base_yaw, step_u, step_v, target_count, pool)
    ZONES = [
        # Ronquoz commercial & industrial loading yards (south of SBB rail tracks!)
        ("ronquoz_loading_west",   -1080, -760,  560,  920,  0.0, 5.2, 10.2, 16,
         ["sion_delivery_box_truck", "sion_delivery_box_truck", "swiss_post_delivery_van",
          "sion_municipal_utility_van", "swiss_compact_hatchback_silver", "swiss_alpine_crossover_red",
          "swiss_station_wagon_navy"]),
        ("ronquoz_loading_center",  -680, -180,  580,  920,  0.0, 5.2, 10.2, 20,
         ["sion_delivery_box_truck", "sion_delivery_box_truck", "swiss_post_delivery_van",
          "sion_municipal_utility_van", "swiss_compact_hatchback_silver", "swiss_station_wagon_navy",
          "swiss_alpine_crossover_red"]),
        # Vissigen / East bank commercial & residential parking aprons
        ("vissigen_east_north",      660, 1020, -480,  -40, 12.0, 4.9, 9.6, 14,
         ["swiss_compact_hatchback_silver", "swiss_station_wagon_navy", "swiss_alpine_crossover_red",
          "swiss_post_delivery_van", "sion_municipal_utility_van"]),
        ("vissigen_east_south",      660, 1020,  100,  920,  8.0, 4.9, 9.6, 14,
         ["swiss_compact_hatchback_silver", "swiss_station_wagon_navy", "swiss_alpine_crossover_red",
          "swiss_post_delivery_van", "sion_delivery_box_truck"]),
        # West Sion residential courtyards & commercial side aprons
        ("west_sion_aprons",       -1080, -460, -560,  500, -6.0, 4.9, 9.6, 14,
         ["swiss_compact_hatchback_silver", "swiss_station_wagon_navy", "swiss_alpine_crossover_red",
          "swiss_post_delivery_van", "sion_municipal_utility_van"]),
        # Central-East & near-Gare side aprons
        ("central_east_aprons",      140,  580,  180,  620, -12.0, 4.9, 9.6, 10,
         ["swiss_compact_hatchback_silver", "swiss_station_wagon_navy", "swiss_alpine_crossover_red",
          "swiss_post_delivery_van", "sion_municipal_utility_van"]),
    ]

    placements: list[dict[str, Any]] = []
    rejects: Counter[str] = Counter()
    min_prior_global = 999.0
    max_dy_global = 0.0
    min_pair_global = 999.0

    # Deterministic per-zone parking row generator!
    import random
    rng = random.Random(20261221)

    for zname, zx0, zx1, zz0, zz1, base_yaw, step_u, step_v, target, pool in ZONES:
        # Collect good flat candidate apron anchors from the 4m raster inside this zone
        anchors = []
        gx0, gx1 = max(0, (zx0 - X0) // STEP), min(GW - 1, (zx1 - X0) // STEP)
        gz0, gz1 = max(0, (zz0 - Z0) // STEP), min(GH - 1, (zz1 - Z0) // STEP)
        for gz in range(gz0, gz1, 2):
            for gx in range(gx0, gx1, 2):
                if surf_grid[gz, gx] in (2, 4) and feat_grid[gz, gx] == 0:
                    if dist_cw[gz, gx] >= 6.0 and dist_rail[gz, gx] >= 10.0 and dist_asph[gz, gx] >= 4.0:
                        wx = X0 + (gx + 0.5) * STEP
                        wz = Z0 + (gz + 0.5) * STEP
                        anchors.append((wx, wz))
        rng.shuffle(anchors)

        placed_in_zone = 0
        zone_idx = 0
        # Build tidy parallel parking clusters when an anchor passes validation!
        for ax, az in anchors:
            if placed_in_zone >= target:
                break
            # Try spawning a neat row of up to 4 parked vehicles aligned at base_yaw (or flipped 180 deg)
            yr = math.radians(base_yaw)
            rx, rz = math.cos(yr), -math.sin(yr)
            fx, fz = math.sin(yr), math.cos(yr)
            for row_j in (0, 1):
                for col_i in range(4):
                    if placed_in_zone >= target:
                        break
                    asset = pool[(zone_idx + col_i + row_j) % len(pool)]
                    du = (col_i - 1.5) * step_u
                    dv = row_j * step_v
                    wx = ax + du * rx + dv * fx
                    wz = az + du * rz + dv * fz
                    # Realistic parking: occasional reversed nose-in / backed-in
                    yaw = (base_yaw + (180.0 if (row_j == 1 or (col_i % 3 == 2)) else 0.0)) % 360.0
                    # Small natural steering jitter (+-2.5 deg) so fleet looks lived-in!
                    yaw = round((yaw + rng.uniform(-2.5, 2.5)) % 360.0, 2)

                    if not (zx0 <= wx <= zx1 and zz0 <= wz <= zz1):
                        continue
                    # Enforce >= 4.5 m center-to-center spacing against all already-placed vehicles
                    too_close = False
                    for prev in placements:
                        if math.hypot(wx - prev["x"], wz - prev["z"]) < 4.5:
                            too_close = True
                            break
                    if too_close:
                        continue

                    ok, reason, cy, max_dy, y_off, min_ed = validate_vehicle(wx, wz, yaw, asset)
                    if not ok:
                        rejects[reason] += 1
                        continue
                    item = {
                        "kit": "props/sion_urban_vehicles",
                        "asset": asset,
                        "group": zname,
                        "x": round(wx, 3),
                        "y": cy,
                        "z": round(wz, 3),
                        "grounding": "street",
                        "yOffset": y_off,
                        "yawDeg": yaw,
                        "scale": 1.0,
                        "alignToSlope": True,
                        "cullDistM": 520.0,
                        "shadow": True,
                    }
                    if any(obb_overlap(item, prev, margin=0.85) for prev in placements):
                        rejects["self_obb"] += 1
                        continue
                    placements.append(item)
                    placed_in_zone += 1
                    zone_idx += 1
                    min_prior_global = min(min_prior_global, min_ed)
                    max_dy_global = max(max_dy_global, max_dy)

        print(f"  [{zname}] placed {placed_in_zone}/{target}")

    # Compute exact pairwise minimum center distance
    for i in range(len(placements)):
        for j in range(i + 1, len(placements)):
            d = math.hypot(placements[i]["x"] - placements[j]["x"], placements[i]["z"] - placements[j]["z"])
            if d < min_pair_global:
                min_pair_global = d

    counts = dict(sorted(Counter(p["asset"] for p in placements).items()))
    zone_counts = dict(sorted(Counter(p["group"] for p in placements).items()))

    manifest = {
        "version": 1,
        "zone": "sion_urban_vehicles",
        "notes": (
            "Wave 9-B Sion Parked Urban Vehicles & Municipal Fleet Pack. "
            "Strictly off-street non-carriageway RSTR apron/lot grounding (surf in {1,2,4}, feat==0, "
            "max_rstr_dy <= 0.08m across all 4 wheels, zero road markings/rails/buildings/trees/water, "
            ">=4.0m vs all prior curated manifests, >=4.5m pairwise center spacing + OBB margin >=0.85m)."
        ),
        "count": len(placements),
        "counts": counts,
        "zones": zone_counts,
        "max_rstr_dy_m": round(max_dy_global, 4),
        "min_prior_manifest_dist_m": round(min_prior_global, 2),
        "min_pairwise_center_dist_m": round(min_pair_global, 2),
        "total_glb_bytes": total_bytes,
        "placements": placements,
    }
    manifest_path = out_dir / "placements.json"
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    print(f"\n[VEHICLES PLACEMENTS] Wrote {len(placements)} grounded instances -> {manifest_path}")
    print(f"  Asset counts: {counts}")
    print(f"  Zone counts:  {zone_counts}")
    print(f"  Max 4-wheel RSTR dy:         {max_dy_global:.4f} m (contract <= 0.08 m)")
    print(f"  Min prior manifest distance: {min_prior_global:.2f} m (contract >= 4.0 m)")
    print(f"  Min pairwise center dist:    {min_pair_global:.2f} m (contract >= 4.5 m)")
    print(f"  Total GLB bytes:             {total_bytes:,} ({total_bytes/(1024*1024):.3f} MiB) / 1.400 MiB")
    if rejects:
        print(f"  Reject summary: {dict(rejects.most_common(12))}")

    if not (70 <= len(placements) <= 90):
        print(f"WARNING: Placed count {len(placements)} outside target 70-90 window!")
    assert max_dy_global <= 0.08, f"max_rstr_dy {max_dy_global} > 0.08!"
    assert min_prior_global >= 4.0, f"min_prior_dist {min_prior_global} < 4.0!"
    assert min_pair_global >= 4.5, f"min_pairwise_dist {min_pair_global} < 4.5!"

    # Render overhead placement verification map PNG!
    if preview_dir is not None:
        preview_dir.mkdir(parents=True, exist_ok=True)
        img = np.full((GH, GW, 3), (38, 46, 36), dtype=np.uint8)
        img[surf_grid == 0] = (86, 88, 94)
        img[surf_grid == 1] = (146, 138, 120)
        img[surf_grid == 2] = (168, 168, 158)
        img[surf_grid == 4] = (202, 192, 164)
        img[np.isin(surf_grid, [5, 6])] = (112, 68, 52)
        img[feat_grid != 0] = (232, 200, 72)
        for bx0, bx1, bz0, bz1 in bldgs:
            px0, px1 = max(0, int((bx0 - X0) // STEP)), min(GW, int((bx1 - X0) // STEP) + 1)
            pz0, pz1 = max(0, int((bz0 - Z0) // STEP)), min(GH, int((bz1 - Z0) // STEP) + 1)
            if px1 > px0 and pz1 > pz0:
                img[pz0:pz1, px0:px1] = (142, 58, 52)
        for ex, ez, _ in existing_pts:
            gx, gz = int((ex - X0) // STEP), int((ez - Z0) // STEP)
            if 0 <= gx < GW and 0 <= gz < GH:
                img[max(0, gz - 1):min(GH, gz + 2), max(0, gx - 1):min(GW, gx + 2)] = (0, 210, 240)
        COLORS = {
            "swiss_compact_hatchback_silver": (220, 226, 232),
            "swiss_station_wagon_navy":       (60, 120, 255),
            "swiss_alpine_crossover_red":     (255, 58, 72),
            "sion_delivery_box_truck":        (255, 255, 255),
            "sion_municipal_utility_van":     (255, 132, 22),
            "swiss_post_delivery_van":        (255, 224, 24),
        }
        # Upscale 2x so vehicle markers are super crisp & legible
        img2 = np.repeat(np.repeat(img, 2, axis=0), 2, axis=1)
        H2, W2 = img2.shape[:2]
        for it in placements:
            gx = int((it["x"] - X0) / STEP * 2)
            gz = int((it["z"] - Z0) / STEP * 2)
            col = COLORS[it["asset"]]
            img2[max(0, gz - 3):min(H2, gz + 4), max(0, gx - 3):min(W2, gx + 4)] = (12, 14, 18)
            img2[max(0, gz - 2):min(H2, gz + 3), max(0, gx - 2):min(W2, gx + 3)] = col
        plan_path = preview_dir / "vehicles_placement_plan.png"
        write_png_u8(plan_path, img2)
        print(f"[VEHICLES PLAN] Wrote {plan_path}")


def main() -> None:
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else sys.argv[1:]
    ap = argparse.ArgumentParser()
    ap.add_argument("--out-dir", type=pathlib.Path, default=DEFAULT_OUT_DIR)
    ap.add_argument("--preview-dir", type=pathlib.Path, default=None)
    ap.add_argument("--place-only", action="store_true")
    args = ap.parse_args(argv)

    if args.place_only:
        _place_in_venv(args.out_dir, args.preview_dir)
    else:
        _build_in_blender(args.out_dir, args.preview_dir)


if __name__ == "__main__":
    main()
