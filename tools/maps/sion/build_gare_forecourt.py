#!/usr/bin/env python3
"""High-craft Blender 5.3.1 generator & grounded placement builder for
Place de la Gare Sion — CarPostal Bus Terminal & Station Forecourt (Wave 7-B).

Outputs (strictly inside owned paths, zero C# edits):
  - assets/kits/sion/props/gare_forecourt/carpostal_swiss_bus.glb
  - assets/kits/sion/props/gare_forecourt/gare_bus_bay_canopy.glb
  - assets/kits/sion/props/gare_forecourt/gare_forecourt_paving_island.glb
  - assets/kits/sion/props/gare_forecourt/gare_departure_board_gantry.glb
  - assets/kits/sion/props/gare_forecourt/gare_taxi_stand_shelter.glb
  - assets/kits/sion/props/gare_forecourt/placements.json

Contract:
  - Embedded glTF 2.0 PBR textures (JPEG only; zero Draco / meshopt / KTX2).
  - Every material doubleSided=false.
  - Translucent glass materials strictly named `window_glass`.
  - Total GLB footprint strictly <= 1.6 MiB (1,677,721 bytes).
  - Auto-loaded by client/SionCuratedPropsRenderer.cs (zero C# edits).
  - Non-mirrored signage UVs (never recalc_face_normals on open graphic quads;
    back/-Z face flips U -> 1 - U, +X/-X sides oriented left-to-right from viewer;
    explicit outward normal dot > 0.99 asserted).
  - Strict 9-point non-straddling grounding & zero overlaps vs buildings_cga.bin,
    streets_sion.rstr, tracks_sion.rdtk, crossings_sion.json, trees_sion.bin,
    terrain_surface_mask.png water, and ALL prior curated manifests
    (min_dist >= 3.5 m).

Usage:
  1) Build GLBs + studio contact sheet + front/back signage check + diorama:
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/build_gare_forecourt.py -- \\
       --preview-dir <scratch/artist-w7-gare-forecourt>

  2) Generate & validate Place de la Gare placements + plan PNG (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_gare_forecourt.py --place-only \\
       --preview-dir <scratch/artist-w7-gare-forecourt>
"""

from __future__ import annotations

import argparse
import json
import math
import pathlib
import random
import struct
import sys
import tempfile
import zlib
from collections import Counter
from typing import Any, Sequence

REPO_ROOT = pathlib.Path(__file__).resolve().parents[3]
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "gare_forecourt"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.6 * 1024 * 1024)  # 1,677,721 bytes hard budget

PROP_NAMES = [
    "carpostal_swiss_bus",
    "gare_bus_bay_canopy",
    "gare_forecourt_paving_island",
    "gare_departure_board_gantry",
    "gare_taxi_stand_shelter",
]

# Place de la Gare empty green wedge north-northeast of Gare de Sion station hall
ZONE_X0, ZONE_X1 = -265.0, -55.0
ZONE_Z0, ZONE_Z1 = 350.0, 466.0

# Station-aligned axis matching Gare de Sion (landmarks/gare_cff: -13.375 deg)
STATION_AXIS_DEG = -13.375

# Crisp 5x7 bitmap font (French accented glyphs for Valais transit signage)
FONT_5X7: dict[str, tuple[str, ...]] = {
    "A": (".###.", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"),
    "B": ("####.", "#...#", "#...#", "####.", "#...#", "#...#", "####."),
    "C": (".####", "#....", "#....", "#....", "#....", "#....", ".####"),
    "D": ("####.", "#...#", "#...#", "#...#", "#...#", "#...#", "####."),
    "E": ("#####", "#....", "#....", "####.", "#....", "#....", "#####"),
    "È": (".#...", "..#..", "#####", "#....", "####.", "#....", "#####"),
    "É": ("...#.", "..#..", "#####", "#....", "####.", "#....", "#####"),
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
    ":": (".....", ".##..", ".##..", ".....", ".##..", ".##..", "....."),
    ".": (".....", ".....", ".....", ".....", ".....", ".##..", ".##.."),
    "'": ("..#..", "..#..", ".#...", ".....", ".....", ".....", "....."),
    "-": (".....", ".....", ".....", ".###.", ".....", ".....", "....."),
    "/": ("....#", "...#.", "...#.", "..#..", ".#...", ".#...", "#...."),
    "•": (".....", ".....", "..#..", ".###.", "..#..", ".....", "....."),
    " ": (".....", ".....", ".....", ".....", ".....", ".....", "....."),
}


def write_png_u8(path: pathlib.Path, arr) -> None:
    """Write HxWx3 (RGB) or HxWx4 (RGBA) uint8 numpy array to PNG."""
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


def _text_width(text: str, scale: int, gap: int = 1) -> int:
    if not text:
        return 0
    return len(text) * (5 + gap) * scale - gap * scale


def _draw_text_centered(canvas, text: str, yc: int, scale: int, color: tuple[int, int, int], gap: int = 1) -> None:
    tw = _text_width(text, scale, gap)
    x0 = (canvas.shape[1] - tw) // 2
    _draw_text(canvas, text, x0, yc - (7 * scale) // 2, scale, color, gap)


def _draw_swiss_cross(canvas, cx: int, cy: int, arm: int, color: tuple[int, int, int]) -> None:
    t = max(2, arm // 3)
    h, w, _ = canvas.shape
    canvas[max(0, cy - arm):min(h, cy + arm + 1), max(0, cx - t):min(w, cx + t + 1)] = color
    canvas[max(0, cy - t):min(h, cy + t + 1), max(0, cx - arm):min(w, cx + arm + 1)] = color


# ===========================================================================
# PART 1: BLENDER 5.3.1 HIGH-CRAFT ASSET & PBR TEXTURE GENERATOR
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

    def b2g(pt: Sequence[float] | Vector) -> Vector:
        return Vector((float(pt[0]), float(pt[2]), -float(pt[1])))

    def make_xf_godot(center: Sequence[float], rot_deg: Sequence[float] = (0.0, 0.0, 0.0)) -> Matrix:
        t = Matrix.Translation(Vector((float(center[0]), float(center[1]), float(center[2]))))
        r = Euler((math.radians(rot_deg[0]), math.radians(rot_deg[1]), math.radians(rot_deg[2])), "YXZ").to_matrix().to_4x4()
        return t @ r

    # -----------------------------------------------------------------------
    # Procedural tileable PBR texture synthesis
    # -----------------------------------------------------------------------

    def tileable_fbm(res: int, octaves: list[tuple[int, float]], seed: int) -> np.ndarray:
        rng = np.random.default_rng(seed)
        acc = np.zeros((res, res), dtype=np.float32)
        tw = 0.0
        idx = np.arange(res, dtype=np.float32)
        for freq, amp in octaves:
            grid = rng.random((freq, freq), dtype=np.float32)
            fy = (idx / res) * freq
            fx = (idx / res) * freq
            y0 = np.floor(fy).astype(np.int32) % freq
            x0 = np.floor(fx).astype(np.int32) % freq
            y1 = (y0 + 1) % freq
            x1 = (x0 + 1) % freq
            ty = fy - np.floor(fy)
            tx = fx - np.floor(fx)
            ty = ty * ty * (3.0 - 2.0 * ty)
            tx = tx * tx * (3.0 - 2.0 * tx)
            v00 = grid[y0[:, None], x0[None, :]]
            v10 = grid[y0[:, None], x1[None, :]]
            v01 = grid[y1[:, None], x0[None, :]]
            v11 = grid[y1[:, None], x1[None, :]]
            acc += ((v00 * (1 - tx[None, :]) + v10 * tx[None, :]) * (1 - ty[:, None])
                    + (v01 * (1 - tx[None, :]) + v11 * tx[None, :]) * ty[:, None]) * amp
            tw += amp
        return np.clip(acc / max(tw, 1e-6), 0.0, 1.0)

    def height_to_normal(height: np.ndarray, strength: float) -> np.ndarray:
        dhdx = (np.roll(height, -1, axis=1) - np.roll(height, 1, axis=1)) * 0.5 * strength
        dhdy = (np.roll(height, -1, axis=0) - np.roll(height, 1, axis=0)) * 0.5 * strength
        nx, ny, nz = -dhdx, dhdy, np.ones_like(height)
        inv = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
        rgb = np.stack([nx * inv * 0.5 + 0.5, ny * inv * 0.5 + 0.5, nz * inv * 0.5 + 0.5], axis=-1)
        return np.clip(rgb * 255.0 + 0.5, 0, 255).astype(np.uint8)

    def save_jpeg(tmp_dir: pathlib.Path, name: str, arr_u8: np.ndarray, quality: int = 80) -> pathlib.Path:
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

    def draw_led_text(canvas, text: str, x0: int, y0: int, scale: int, color: tuple[int, int, int], gap: int = 1) -> int:
        """Dot-matrix amber LED style text (crisp circular/square pixels with faint pitch)."""
        h, w, _ = canvas.shape
        x = x0
        pad = max(1, scale // 4) if scale >= 4 else 0
        for ch in text:
            glyph = FONT_5X7.get(ch, FONT_5X7.get(ch.upper(), FONT_5X7[" "]))
            for gy, row in enumerate(glyph):
                for gx, bit in enumerate(row):
                    if bit == "#":
                        px0 = x + gx * scale + pad
                        py0 = y0 + gy * scale + pad
                        px1 = min(w, x + (gx + 1) * scale - pad)
                        py1 = min(h, y0 + (gy + 1) * scale - pad)
                        if px0 >= 0 and py0 >= 0 and px1 > px0 and py1 > py0:
                            canvas[py0:py1, px0:px1] = color
            x += (5 + gap) * scale
        return x

    def draw_led_centered(canvas, text: str, yc: int, scale: int, color: tuple[int, int, int], gap: int = 1) -> None:
        tw = _text_width(text, scale, gap)
        x0 = (canvas.shape[1] - tw) // 2
        draw_led_text(canvas, text, x0, yc - (7 * scale) // 2, scale, color, gap)

    def generate_textures(td: pathlib.Path) -> dict[str, dict[str, pathlib.Path]]:
        tex: dict[str, dict[str, pathlib.Path]] = {}
        r = 256
        yy, xx = np.mgrid[0:r, 0:r].astype(np.float32) / r

        # 1) Valais granite ashlar plaza pavers (warm grey-silver with subtle mineral grain)
        n_g = tileable_fbm(r, [(4, 0.4), (8, 0.25), (16, 0.2), (32, 0.15)], 701)
        speck = tileable_fbm(r, [(32, 0.55), (64, 0.45)], 702)
        rows = 4.0
        cols = 2.0
        row_idx = np.floor(yy * rows)
        shift_x = (xx * cols + (row_idx % 2) * 0.5) % 1.0
        fy = (yy * rows) % 1.0
        joint = np.where((fy < 0.04) | (shift_x < 0.025), 0.58, 1.0)
        tile_var = 0.88 + 0.18 * np.sin((row_idx * 7.3 + np.floor(xx * cols + (row_idx % 2) * 0.5) * 13.7))
        gv = np.clip((0.50 + 0.18 * n_g + 0.08 * (speck - 0.5)) * tile_var * joint, 0.18, 0.88)
        gcol = np.stack([gv * 0.99, gv * 0.97, gv * 0.93], axis=-1)
        tex["granite_plaza"] = {
            "bc": save_jpeg(td, "granite_plaza_bc", np.clip(gcol * 255, 0, 255).astype(np.uint8), 76),
            "nm": save_jpeg(td, "granite_plaza_nm", height_to_normal(n_g * 0.45 + speck * 0.2 + joint * 0.35, 3.8), 72),
        }

        # 2) Tactile Swiss guidance paving strip (cream fluted concrete bars)
        flute = 0.5 + 0.5 * np.sin(xx * 18.0 * math.pi * 2.0)
        tv = 0.72 + 0.16 * flute + 0.05 * (n_g - 0.5)
        tcol = np.stack([tv * 1.00, tv * 0.98, tv * 0.90], axis=-1)
        tex["tactile"] = {
            "bc": save_jpeg(td, "tactile_bc", np.clip(tcol * 255, 0, 255).astype(np.uint8), 76),
            "nm": save_jpeg(td, "tactile_nm", height_to_normal(flute, 4.5), 72),
        }

        # 3) Architectural concrete (planters, curbs)
        nc = tileable_fbm(r, [(4, 0.45), (8, 0.25), (16, 0.15), (32, 0.15)], 703)
        cv = 0.62 + 0.14 * nc + 0.05 * (speck - 0.5)
        ccol = np.stack([cv * 0.99, cv * 0.97, cv * 0.94], axis=-1)
        tex["concrete"] = {
            "bc": save_jpeg(td, "concrete_bc", np.clip(ccol * 255, 0, 255).astype(np.uint8), 74),
            "nm": save_jpeg(td, "concrete_nm", height_to_normal(nc * 0.6 + speck * 0.4, 2.2), 70),
        }

        # 4) Warm Alpine Larch slats (benches)
        nl = tileable_fbm(r, [(4, 0.5), (8, 0.25), (16, 0.15), (32, 0.1)], 704)
        grain = 0.5 + 0.5 * np.sin((yy * 28.0 + nl * 4.8) * math.pi * 2.0)
        plank = np.where(((yy * 4.0) % 1.0) < 0.04, 0.55, 1.0)
        lv = np.clip((0.55 + 0.30 * grain + 0.15 * nl) * plank, 0.0, 1.0)
        lcol = np.stack([0.74 * lv + 0.07, 0.49 * lv + 0.04, 0.25 * lv + 0.03], axis=-1)
        tex["larch"] = {
            "bc": save_jpeg(td, "larch_bc", np.clip(lcol * 255, 0, 255).astype(np.uint8), 74),
            "nm": save_jpeg(td, "larch_nm", height_to_normal(grain * 0.6 + plank * 0.4, 2.8), 70),
        }

        # 5) Tree bark & sunlit Swiss courtyard foliage
        nb = tileable_fbm(r, [(4, 0.35), (8, 0.3), (16, 0.2), (32, 0.15)], 705)
        bark_v = 0.20 + 0.24 * (0.5 + 0.5 * np.sin(xx * 24.0 * math.pi + nb * 6.0))
        bcol = np.stack([bark_v * 1.15, bark_v * 0.86, bark_v * 0.64], axis=-1)
        tex["bark"] = {
            "bc": save_jpeg(td, "bark_bc", np.clip(bcol * 255, 0, 255).astype(np.uint8), 72),
        }

        nf = tileable_fbm(r, [(8, 0.35), (16, 0.35), (32, 0.2), (64, 0.1)], 706)
        spots = tileable_fbm(r, [(16, 0.4), (32, 0.35), (64, 0.25)], 707)
        fv = 0.42 + 0.48 * nf
        fcol = np.stack([fv * 0.42 + 0.10 * spots, fv * 0.72 + 0.12 * spots, fv * 0.26], axis=-1)
        tex["foliage"] = {
            "bc": save_jpeg(td, "foliage_bc", np.clip(fcol * 255, 0, 255).astype(np.uint8), 74),
        }

        # 6) CarPostal side livery panel (512 x 128): iconic Swiss Post yellow + red stripe + POSTAUTO / CARPOSTAL + horn mark
        lw, lh = 512, 128
        liv = np.zeros((lh, lw, 3), dtype=np.uint8)
        liv[:, :] = (252, 200, 12)  # Swiss Post Yellow
        # Crisp red corporate stripe near bottom edge
        liv[92:112, :] = (212, 22, 28)
        liv[112:118, :] = (245, 245, 245)
        # Subtle dark lower rub-rail
        liv[118:, :] = (36, 40, 46)
        # Red Swiss-cross badge at left
        liv[22:78, 18:74] = (212, 22, 28)
        _draw_swiss_cross(liv, 46, 50, 18, (250, 250, 250))
        # Bold black & white typography: CARPOSTAL / POSTAUTO
        _draw_text(liv, "CARPOSTAL", 92, 22, 5, (18, 20, 24), gap=1)
        _draw_text(liv, "POSTAUTO  VALAIS", 94, 65, 3, (150, 18, 22), gap=1)
        # Stylized post horn loop cue at right
        yy_l, xx_l = np.mgrid[0:lh, 0:lw]
        dist = np.hypot(xx_l - 462, yy_l - 50)
        horn = (dist > 14) & (dist < 22)
        liv[horn] = (18, 20, 24)
        liv[44:52, 422:452] = (18, 20, 24)
        liv[41:55, 412:424] = (18, 20, 24)
        tex["bus_livery"] = {"bc": save_jpeg(td, "bus_livery_bc", liv, 86)}

        # 7) CarPostal amber LED destination board (512 x 80): "351 NENDAZ"
        dw, dh = 512, 80
        dest = np.zeros((dh, dw, 3), dtype=np.uint8)
        dest[:, :] = (12, 13, 16)
        # subtle frame border
        dest[:4, :] = (30, 32, 38)
        dest[-4:, :] = (30, 32, 38)
        dest[:, :6] = (30, 32, 38)
        dest[:, -6:] = (30, 32, 38)
        # Route number pill on left in bright amber
        dest[12:68, 18:132] = (230, 138, 10)
        _draw_text(dest, "351", 28, 19, 6, (16, 14, 10), gap=1)
        # Amber LED destination text
        draw_led_text(dest, "NENDAZ", 156, 19, 6, (255, 178, 26), gap=2)
        tex["bus_led"] = {"bc": save_jpeg(td, "bus_led_bc", dest, 88)}

        # 8) Valais license plate (256 x 64): "VS 142 351"
        pw, ph = 256, 64
        plate = np.full((ph, pw, 3), 244, dtype=np.uint8)
        plate[:3, :] = (32, 36, 40)
        plate[-3:, :] = (32, 36, 40)
        plate[:, :3] = (32, 36, 40)
        plate[:, -3:] = (32, 36, 40)
        # Swiss cross shield left
        plate[10:36, 10:34] = (205, 22, 28)
        _draw_swiss_cross(plate, 22, 23, 8, (250, 250, 250))
        # Valais red/white crest hint right
        plate[10:36, pw - 34:pw - 22] = (250, 250, 250)
        plate[10:36, pw - 22:pw - 10] = (205, 22, 28)
        _draw_text_centered(plate, "VS 142 351", 34, 3, (18, 20, 24), gap=1)
        tex["vs_plate"] = {"bc": save_jpeg(td, "vs_plate_bc", plate, 88)}

        # 9) Bus bay canopy yellow CarPostal fascia (512 x 64): "QUAI A  CARPOSTAL"
        fw, fh = 512, 64
        fascia = np.zeros((fh, fw, 3), dtype=np.uint8)
        fascia[:, :] = (252, 200, 12)
        fascia[50:, :] = (212, 22, 28)
        fascia[:6, :] = (28, 32, 38)
        # Left cobalt square badge with white "A"
        fascia[8:48, 14:64] = (18, 56, 138)
        _draw_text(fascia, "A", 26, 14, 4, (252, 252, 252), gap=1)
        _draw_text(fascia, "QUAI A  CARPOSTAL", 84, 17, 4, (18, 20, 24), gap=1)
        tex["canopy_fascia"] = {"bc": save_jpeg(td, "canopy_fascia_bc", fascia, 88)}

        # 10) Bus shelter illuminated timetable vitrine (256 x 320)
        tw_t, th_t = 256, 320
        tt = np.full((th_t, tw_t, 3), 240, dtype=np.uint8)
        tt[:48, :] = (252, 200, 12)
        tt[48:56, :] = (212, 22, 28)
        _draw_text_centered(tt, "HORAIRES SION", 24, 2, (18, 20, 24), gap=1)
        rows_tt = [
            ("351 NENDAZ", "03'"),
            ("361 EVOLENE", "08'"),
            ("371 SAVIESE", "12'"),
            ("341 ANZERE", "17'"),
            ("381 VEX", "22'"),
            ("353 VEYSONNAZ", "28'"),
        ]
        for idx, (lbl, mins) in enumerate(rows_tt):
            y0 = 68 + idx * 32
            bg = (228, 232, 238) if idx % 2 == 0 else (246, 246, 242)
            tt[y0:y0 + 26, 10:tw_t - 10] = bg
            tt[y0:y0 + 26, 10:18] = (252, 200, 12)
            _draw_text(tt, lbl, 24, y0 + 6, 2, (20, 24, 30), gap=1)
            _draw_text(tt, mins, tw_t - 52, y0 + 6, 2, (180, 24, 28), gap=1)
        # Map mini-strip at bottom
        tt[268:308, 12:tw_t - 12] = (24, 62, 138)
        _draw_text_centered(tt, "QUAI A  GARE CFF", 288, 2, (250, 250, 250), gap=1)
        tex["timetable"] = {"bc": save_jpeg(td, "timetable_bc", tt, 86)}

        # 11) Departure board gantry main dual-sided display (512 x 384)
        gw, gh = 512, 384
        gantry = np.zeros((gh, gw, 3), dtype=np.uint8)
        # Cobalt SBB header
        gantry[:74, :] = (16, 54, 138)
        gantry[74:82, :] = (212, 22, 28)
        gantry[12:62, 16:66] = (212, 22, 28)
        _draw_swiss_cross(gantry, 41, 37, 16, (252, 252, 252))
        _draw_text(gantry, "GARE DE SION", 84, 22, 5, (250, 252, 255), gap=1)
        # CarPostal yellow sub-header
        gantry[82:132, :] = (252, 200, 12)
        _draw_text_centered(gantry, "DEPARTS CARPOSTAL", 107, 3, (18, 20, 24), gap=2)
        # Dark LED departure matrix
        gantry[132:, :] = (12, 16, 24)
        deps = [
            ("351 NENDAZ",   "QUAI A", "03'", (255, 186, 36)),
            ("371 SAVIESE",  "QUAI B", "07'", (255, 186, 36)),
            ("361 EVOLENE",  "QUAI A", "12'", (255, 186, 36)),
            ("341 ANZERE",   "QUAI C", "15'", (255, 186, 36)),
            ("IR90 GENEVE",  "VOIE 1", "18'", (130, 224, 255)),
            ("IC1  BRIG",    "VOIE 2", "22'", (130, 224, 255)),
        ]
        for idx, (route, plat, mins, col) in enumerate(deps):
            y0 = 148 + idx * 37
            gantry[y0:y0 + 30, 14:gw - 14] = (20, 26, 38)
            _draw_text(gantry, route, 26, y0 + 8, 2, col, gap=1)
            _draw_text(gantry, plat, 292, y0 + 8, 2, (230, 236, 248), gap=1)
            _draw_text(gantry, mins, 434, y0 + 8, 2, (255, 220, 96), gap=1)
        tex["departure_board"] = {"bc": save_jpeg(td, "departure_board_bc", gantry, 88)}

        # 12) Swiss TAXI stand sign (256 x 256)
        xw, xh = 256, 256
        taxi = np.zeros((xh, xw, 3), dtype=np.uint8)
        taxi[:, :] = (14, 58, 148)
        # White outer border
        taxi[:10, :] = (248, 248, 248)
        taxi[-10:, :] = (248, 248, 248)
        taxi[:, :10] = (248, 248, 248)
        taxi[:, -10:] = (248, 248, 248)
        # Black/yellow taxi checkerboard strip
        for i in range(12):
            bx0 = 16 + i * 19
            bx1 = min(xw - 16, bx0 + 19)
            c1 = (252, 200, 12) if i % 2 == 0 else (18, 20, 24)
            c2 = (18, 20, 24) if i % 2 == 0 else (252, 200, 12)
            taxi[146:162, bx0:bx1] = c1
            taxi[162:178, bx0:bx1] = c2
        _draw_text_centered(taxi, "TAXI", 86, 8, (255, 255, 255), gap=2)
        _draw_text_centered(taxi, "GARE DE SION", 210, 2, (252, 204, 24), gap=1)
        tex["taxi_sign"] = {"bc": save_jpeg(td, "taxi_sign_bc", taxi, 88)}

        # 13) SBB station clock dial (128 x 128) — iconic Mondaine white face, black ticks, red lollipop hand
        cw = 128
        clk = np.full((cw, cw, 3), 246, dtype=np.uint8)
        yc, xc = np.mgrid[0:cw, 0:cw]
        rr = np.hypot(xc - 64, yc - 64)
        clk[rr > 56] = (34, 38, 44)
        for hr in range(12):
            a = hr * math.pi / 6.0
            for t in range(38, 52):
                px = int(64 + math.cos(a) * t)
                py = int(64 + math.sin(a) * t)
                clk[py - 2:py + 3, px - 2:px + 3] = (18, 20, 24)
        # Hour hand (~10:10 iconic Swiss railway time)
        for t in range(0, 34):
            a = math.radians(-145)
            clk[int(64 + math.sin(a) * t) - 2:int(64 + math.sin(a) * t) + 3,
                int(64 + math.cos(a) * t) - 2:int(64 + math.cos(a) * t) + 3] = (18, 20, 24)
        # Minute hand
        for t in range(0, 46):
            a = math.radians(-30)
            clk[int(64 + math.sin(a) * t) - 1:int(64 + math.sin(a) * t) + 2,
                int(64 + math.cos(a) * t) - 1:int(64 + math.cos(a) * t) + 2] = (18, 20, 24)
        # Red second hand + lollipop disc
        for t in range(-10, 38):
            a = math.radians(90)
            clk[int(64 + math.sin(a) * t) - 1:int(64 + math.sin(a) * t) + 2,
                int(64 + math.cos(a) * t) - 1:int(64 + math.cos(a) * t) + 2] = (212, 22, 28)
        clk[np.hypot(xc - 64, yc - 28) < 5.5] = (212, 22, 28)
        tex["sbb_clock"] = {"bc": save_jpeg(td, "sbb_clock_bc", clk, 88)}

        return tex

    def make_mat(name: str, bc_path: pathlib.Path | None = None, nm_path: pathlib.Path | None = None,
                 base_col=(0.8, 0.8, 0.8, 1.0), metallic: float = 0.0, roughness: float = 0.55,
                 alpha: float = 1.0, normal_strength: float = 1.0,
                 emissive: tuple[float, float, float] | None = None, emissive_strength: float = 0.0,
                 emissive_tex: bool = False) -> bpy.types.Material:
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
            if emissive_tex:
                nt.links.new(ti.outputs["Color"], bsdf.inputs["Emission Color"])
                bsdf.inputs["Emission Strength"].default_value = emissive_strength
        else:
            bsdf.inputs["Base Color"].default_value = base_col

        if nm_path is not None:
            ti_n = nt.nodes.new("ShaderNodeTexImage")
            img_n = bpy.data.images.load(str(nm_path), check_existing=False)
            img_n.colorspace_settings.name = "Non-Color"
            img_n.pack()
            ti_n.image = img_n
            nmap = nt.nodes.new("ShaderNodeNormalMap")
            nmap.inputs["Strength"].default_value = normal_strength
            nt.links.new(ti_n.outputs["Color"], nmap.inputs["Color"])
            nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])

        if emissive is not None and not emissive_tex:
            bsdf.inputs["Emission Color"].default_value = (*emissive, 1.0)
            bsdf.inputs["Emission Strength"].default_value = emissive_strength
        return mat

    def build_materials(tex: dict[str, dict[str, pathlib.Path]]) -> dict[str, bpy.types.Material]:
        return {
            # Core architectural materials
            "granite": make_mat("GareGranite", tex["granite_plaza"]["bc"], tex["granite_plaza"]["nm"], roughness=0.84, normal_strength=0.95),
            "granite_curb": make_mat("GareGraniteCurb", base_col=(0.44, 0.43, 0.41, 1.0), metallic=0.0, roughness=0.78),
            "tactile": make_mat("GareTactile", tex["tactile"]["bc"], tex["tactile"]["nm"], roughness=0.82, normal_strength=1.0),
            "concrete": make_mat("GareConcrete", tex["concrete"]["bc"], tex["concrete"]["nm"], roughness=0.88, normal_strength=0.8),
            "larch": make_mat("GareLarch", tex["larch"]["bc"], tex["larch"]["nm"], roughness=0.66, normal_strength=0.9),
            "bark": make_mat("GareBark", tex["bark"]["bc"], roughness=0.94),
            "foliage": make_mat("GareFoliage", tex["foliage"]["bc"], roughness=0.80),
            "soil": make_mat("GareSoil", base_col=(0.08, 0.055, 0.035, 1.0), roughness=0.97),
            # Metals & Swiss transit paints
            "anthracite": make_mat("GareAnthracite", base_col=(0.065, 0.072, 0.086, 1.0), metallic=0.72, roughness=0.34),
            "steel_dark": make_mat("GareSteelDark", base_col=(0.14, 0.155, 0.18, 1.0), metallic=0.80, roughness=0.30),
            "galv_steel": make_mat("GareGalvSteel", base_col=(0.58, 0.61, 0.64, 1.0), metallic=0.88, roughness=0.28),
            "chrome": make_mat("GareChrome", base_col=(0.78, 0.80, 0.82, 1.0), metallic=0.95, roughness=0.16),
            "post_yellow": make_mat("CarPostalYellow", base_col=(0.98, 0.66, 0.008, 1.0), metallic=0.20, roughness=0.26),
            "swiss_red": make_mat("SwissTransitRed", base_col=(0.68, 0.04, 0.045, 1.0), metallic=0.12, roughness=0.32),
            "sbb_cobalt": make_mat("SbbCobalt", base_col=(0.024, 0.10, 0.34, 1.0), metallic=0.15, roughness=0.34),
            "rubber": make_mat("TireRubber", base_col=(0.028, 0.028, 0.032, 1.0), metallic=0.0, roughness=0.86),
            "bus_roof": make_mat("BusRoofWhite", base_col=(0.82, 0.83, 0.84, 1.0), metallic=0.10, roughness=0.38),
            "interior_dark": make_mat("BusInterior", base_col=(0.06, 0.07, 0.09, 1.0), roughness=0.85),
            "seat_blue": make_mat("BusSeatBlue", base_col=(0.08, 0.18, 0.38, 1.0), roughness=0.82),
            # Translucent glass — strictly named window_glass!
            "window_glass": make_mat("window_glass", base_col=(0.50, 0.67, 0.78, 0.38), metallic=0.08, roughness=0.06, alpha=0.38),
            # Lights & emissives
            "headlight": make_mat("BusHeadlight", base_col=(0.98, 0.98, 0.92, 1.0), roughness=0.12, emissive=(1.0, 0.96, 0.85), emissive_strength=1.5),
            "taillight": make_mat("BusTaillight", base_col=(0.92, 0.06, 0.04, 1.0), roughness=0.16, emissive=(1.0, 0.12, 0.06), emissive_strength=1.4),
            "amber_light": make_mat("AmberLight", base_col=(1.0, 0.56, 0.05, 1.0), roughness=0.18, emissive=(1.0, 0.55, 0.08), emissive_strength=1.4),
            "canopy_led": make_mat("CanopyLed", base_col=(1.0, 0.96, 0.86, 1.0), roughness=0.2, emissive=(1.0, 0.95, 0.84), emissive_strength=1.3),
            # Graphic signage textures
            "bus_livery": make_mat("CarPostalLivery", tex["bus_livery"]["bc"], roughness=0.28),
            "bus_led": make_mat("CarPostalLed", tex["bus_led"]["bc"], roughness=0.24, emissive_tex=True, emissive_strength=0.95),
            "vs_plate": make_mat("ValaisPlate", tex["vs_plate"]["bc"], roughness=0.32),
            "canopy_fascia": make_mat("CanopyFascia", tex["canopy_fascia"]["bc"], roughness=0.32),
            "timetable": make_mat("GareTimetable", tex["timetable"]["bc"], roughness=0.30, emissive_tex=True, emissive_strength=0.18),
            "departure_board": make_mat("GareDepartureBoard", tex["departure_board"]["bc"], roughness=0.28, emissive_tex=True, emissive_strength=0.45),
            "taxi_sign": make_mat("GareTaxiSign", tex["taxi_sign"]["bc"], roughness=0.26, emissive_tex=True, emissive_strength=0.30),
            "sbb_clock": make_mat("SbbClockFace", tex["sbb_clock"]["bc"], roughness=0.26, emissive_tex=True, emissive_strength=0.22),
        }

    # -----------------------------------------------------------------------
    # Solid geometry builder (Godot Y-up -> Blender Z-up) with signage checks
    # -----------------------------------------------------------------------

    class SolidBuilder:
        def __init__(self, name: str, mats: dict[str, bpy.types.Material]):
            self.name = name
            self.mats = mats
            self.bm = bmesh.new()
            self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
            self.mat_idx: dict[str, int] = {}
            self.mat_list: list[bpy.types.Material] = []
            self.sign_checks: list[tuple[bmesh.types.BMFace, Vector, str]] = []

        def _mi(self, mname: str) -> int:
            if mname not in self.mat_idx:
                self.mat_idx[mname] = len(self.mat_list)
                self.mat_list.append(self.mats[mname])
            return self.mat_idx[mname]

        def _box_uv(self, faces: list[bmesh.types.BMFace], scale: float = 1.0) -> None:
            uv_l = self.uv_layer
            for f in faces:
                n = f.normal
                ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
                for l in f.loops:
                    co = l.vert.co
                    if az >= ax and az >= ay:
                        l[uv_l].uv = (co.x * scale, co.y * scale)
                    elif ax >= ay:
                        l[uv_l].uv = (co.y * scale, co.z * scale)
                    else:
                        l[uv_l].uv = (co.x * scale, co.z * scale)

        def _orient_outward(self, faces: list[bmesh.types.BMFace]) -> None:
            verts = list({v for f in faces for v in f.verts})
            if not verts:
                return
            cen = sum((v.co for v in verts), Vector((0.0, 0.0, 0.0))) / len(verts)
            for f in faces:
                f.normal_update()
                if f.normal.dot(f.calc_center_median() - cen) < 0.0:
                    f.normal_flip()

        def add_box(self, size: Sequence[float], center: Sequence[float], mat: str,
                    rot_deg: Sequence[float] = (0.0, 0.0, 0.0), bevel: float = 0.0,
                    bevel_segs: int = 1, uv_scale: float = 1.0) -> None:
            mi = self._mi(mat)
            sx, sy, sz = float(size[0]), float(size[1]), float(size[2])
            xf = make_xf_godot(center, rot_deg)
            prev_faces = set(self.bm.faces)
            res = bmesh.ops.create_cube(self.bm, size=1.0)
            verts = res["verts"]
            for v in verts:
                p = xf @ Vector((v.co.x * sx, v.co.y * sy, v.co.z * sz))
                v.co = g2b(p)
            faces = list({f for v in verts for f in v.link_faces})
            for f in faces:
                f.material_index = mi
                f.smooth = False
            if bevel > 0.0:
                edges = list({e for f in faces for e in f.edges})
                bmesh.ops.bevel(self.bm, geom=edges, offset=bevel, segments=bevel_segs,
                                affect="EDGES", clamp_overlap=True)
                faces = [f for f in self.bm.faces if f not in prev_faces]
            for f in faces:
                f.material_index = mi
                f.smooth = False
            self._orient_outward(faces)
            self._box_uv(faces, uv_scale)

        def add_cyl(self, r_bot: float, r_top: float, height: float, center: Sequence[float], mat: str,
                    segs: int = 14, rot_deg: Sequence[float] = (0.0, 0.0, 0.0),
                    smooth: bool = True, uv_scale: float = 1.0, cap_ends: bool = True) -> None:
            mi = self._mi(mat)
            xf = make_xf_godot(center, rot_deg)
            res = bmesh.ops.create_cone(
                self.bm, cap_ends=cap_ends, cap_tris=False, segments=segs,
                radius1=r_bot, radius2=r_top, depth=height
            )
            verts = res["verts"]
            for v in verts:
                p = xf @ Vector((v.co.x, v.co.z, v.co.y))
                v.co = g2b(p)
            faces = list({f for v in verts for f in v.link_faces})
            for f in faces:
                f.material_index = mi
                f.smooth = smooth
            self._orient_outward(faces)
            self._box_uv(faces, uv_scale)

        def add_ico(self, radius: float, scale_xyz: Sequence[float], center: Sequence[float], mat: str,
                    subdivs: int = 1, jitter: float = 0.14, seed: int = 1) -> None:
            rng = random.Random(seed)
            mi = self._mi(mat)
            res = bmesh.ops.create_icosphere(self.bm, subdivisions=subdivs, radius=radius)
            verts = res["verts"]
            sx, sy, sz = float(scale_xyz[0]), float(scale_xyz[1]), float(scale_xyz[2])
            cx, cy, cz = float(center[0]), float(center[1]), float(center[2])
            for v in verts:
                k = 1.0 + rng.uniform(-jitter, jitter)
                v.co = g2b((cx + v.co.x * sx * k, cy + v.co.z * sy * k, cz + v.co.y * sz * k))
            faces = list({f for v in verts for f in v.link_faces})
            for f in faces:
                f.material_index = mi
                f.smooth = False
            self._orient_outward(faces)
            self._box_uv(faces, 0.9)

        def add_sign_quad(self, width: float, height: float, center: Sequence[float], mat: str,
                          facing: str = "+Z") -> None:
            """Single open outward-facing graphic quad with mathematically verified
            non-mirrored UVs (never recalc_face_normals!).
            facing in ('+Z', '-Z', '+X', '-X').
            """
            mi = self._mi(mat)
            cx, cy, cz = float(center[0]), float(center[1]), float(center[2])
            hw, hh = width * 0.5, height * 0.5
            # Corners ordered (bottom-left, bottom-right, top-right, top-left) AS SEEN BY VIEWER
            if facing == "+Z":
                # Viewer at +Z looking toward -Z: +X is RIGHT
                corners = [(cx - hw, cy - hh, cz), (cx + hw, cy - hh, cz),
                           (cx + hw, cy + hh, cz), (cx - hw, cy + hh, cz)]
                exp_n_godot = Vector((0.0, 0.0, 1.0))
            elif facing == "-Z":
                # Viewer at -Z looking toward +Z: -X is RIGHT
                corners = [(cx + hw, cy - hh, cz), (cx - hw, cy - hh, cz),
                           (cx - hw, cy + hh, cz), (cx + hw, cy + hh, cz)]
                exp_n_godot = Vector((0.0, 0.0, -1.0))
            elif facing == "+X":
                # Viewer at +X looking toward -X: -Z is RIGHT
                corners = [(cx, cy - hh, cz + hw), (cx, cy - hh, cz - hw),
                           (cx, cy + hh, cz - hw), (cx, cy + hh, cz + hw)]
                exp_n_godot = Vector((1.0, 0.0, 0.0))
            elif facing == "-X":
                # Viewer at -X looking toward +X: +Z is RIGHT
                corners = [(cx, cy - hh, cz - hw), (cx, cy - hh, cz + hw),
                           (cx, cy + hh, cz + hw), (cx, cy + hh, cz - hw)]
                exp_n_godot = Vector((-1.0, 0.0, 0.0))
            else:
                raise ValueError(f"Unsupported facing: {facing}")

            verts = [self.bm.verts.new(g2b(c)) for c in corners]
            f = self.bm.faces.new(verts)
            f.material_index = mi
            f.smooth = False
            f.normal_update()
            exp_n_bl = g2b(exp_n_godot).normalized()
            if f.normal.dot(exp_n_bl) < 0.0:
                f.normal_flip()
                f.normal_update()
            # Map UVs straight by corner identity: BL=(0,0), BR=(1,0), TR=(1,1), TL=(0,1)
            v_uv = {verts[0]: (0.0, 0.0), verts[1]: (1.0, 0.0), verts[2]: (1.0, 1.0), verts[3]: (0.0, 1.0)}
            for l in f.loops:
                l[self.uv_layer].uv = v_uv[l.vert]
            self.sign_checks.append((f, exp_n_bl, f"{self.name}:{mat}:{facing}"))

        def add_uv_slab(self, width: float, height: float, depth: float, center: Sequence[float],
                        mat_face: str, mat_side: str, both_sides: bool = True) -> None:
            """Closed thin sign slab with verified non-mirrored +Z front & -Z back UVs."""
            cx, cy, cz = float(center[0]), float(center[1]), float(center[2])
            hd = depth * 0.5
            self.add_box((width, height, max(0.01, depth - 0.004)), center, mat_side)
            self.add_sign_quad(width, height, (cx, cy, cz + hd + 0.001), mat_face, "+Z")
            if both_sides:
                self.add_sign_quad(width, height, (cx, cy, cz - hd - 0.001), mat_face, "-Z")

        def finalize(self) -> bpy.types.Object:
            # Strict outward normal assertion for EVERY graphic signage quad!
            for f, exp_n, label in self.sign_checks:
                f.normal_update()
                d = f.normal.dot(exp_n)
                assert d > 0.99, f"Signage normal mismatch on {label}: dot={d:.4f}"
            mesh = bpy.data.meshes.new(self.name)
            self.bm.to_mesh(mesh)
            self.bm.free()
            for m in self.mat_list:
                mesh.materials.append(m)
            obj = bpy.data.objects.new(self.name, mesh)
            bpy.context.scene.collection.objects.link(obj)
            return obj

    # -----------------------------------------------------------------------
    # ASSET 1: carpostal_swiss_bus.glb (11.8 m x 2.55 m x 3.22 m, wheels @ Y=0.0)
    # Local forward = +Z (front nose at +Z=+5.9, rear at -Z=-5.9, curb doors at +X=+1.275)
    # -----------------------------------------------------------------------
    def build_carpostal_bus(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        sb = SolidBuilder("carpostal_swiss_bus", mats)
        L = 11.80
        W = 2.55
        hl = L * 0.5
        hw = W * 0.5

        # 1) Dark chassis skirt / underbody (clears ground at y=0.30m)
        sb.add_box((W - 0.14, 0.34, L - 0.44), (0.0, 0.47, 0.0), "anthracite", bevel=0.04)

        # 2) Iconic Swiss Post Yellow lower body panels (split neatly around wheel arches)
        # Front overhang (z: +4.10 .. +5.90)
        sb.add_box((W, 1.00, 1.80), (0.0, 1.06, 5.00), "post_yellow", bevel=0.05)
        # Center bay between axles (z: -2.40 .. +2.90)
        sb.add_box((W, 1.00, 5.30), (0.0, 1.06, 0.25), "post_yellow", bevel=0.04)
        # Rear overhang (z: -5.90 .. -3.60)
        sb.add_box((W, 1.00, 2.30), (0.0, 1.06, -4.75), "post_yellow", bevel=0.05)
        # Continuous belt above wheel wells (y: 1.24 .. 1.56)
        sb.add_box((W, 0.32, L - 0.04), (0.0, 1.40, 0.0), "post_yellow", bevel=0.02)

        # 3) Swiss red accent stripe wrapping both sides, front nose & rear engine cowl
        sb.add_box((W + 0.015, 0.15, L - 0.16), (0.0, 0.78, 0.0), "swiss_red")
        sb.add_box((W + 0.015, 0.04, L - 0.16), (0.0, 0.68, 0.0), "bus_roof")
        # Front & rear bumper caps
        sb.add_box((W - 0.04, 0.28, 0.18), (0.0, 0.48, hl - 0.04), "anthracite", bevel=0.05)
        sb.add_box((W - 0.04, 0.28, 0.18), (0.0, 0.48, -hl + 0.04), "anthracite", bevel=0.05)
        # Front radiator grille + headlights + daytime LED strip
        sb.add_box((1.30, 0.34, 0.06), (0.0, 0.90, hl + 0.01), "anthracite", bevel=0.02)
        for sx in (-0.92, 0.92):
            sb.add_box((0.40, 0.16, 0.06), (sx, 0.80, hl + 0.01), "headlight", bevel=0.015)
            sb.add_box((0.36, 0.06, 0.06), (sx, 0.64, hl + 0.01), "amber_light", bevel=0.01)
            # Rear brake/tail cluster
            sb.add_box((0.32, 0.26, 0.06), (sx, 1.00, -hl - 0.01), "taillight", bevel=0.015)
            sb.add_box((0.28, 0.10, 0.06), (sx, 0.78, -hl - 0.01), "amber_light", bevel=0.01)
        # Rear engine louvers
        sb.add_box((1.40, 0.48, 0.05), (0.0, 0.98, -hl - 0.01), "anthracite", bevel=0.015)

        # 4) Dark passenger cabin interior core (visible through translucent window_glass)
        sb.add_box((W - 0.26, 0.12, L - 0.48), (0.0, 0.60, 0.0), "interior_dark")
        # Row of subtle blue alpine bus seat pairs inside
        for iz in (-4.4, -3.2, -2.0, -0.8, 0.4, 1.6, 2.8, 4.0):
            for sx in (-0.68, 0.68):
                sb.add_box((0.52, 0.56, 0.46), (sx, 1.54, iz), "seat_blue", bevel=0.03)
        # Yellow vertical grab poles visible inside
        for pz in (-2.6, 0.2, 3.0):
            sb.add_cyl(0.025, 0.025, 2.00, (-0.18, 1.65, pz), "post_yellow", segs=6)

        # 5) Dark anthracite flush window surround pillars + translucent `window_glass` panes!
        # Lower sill & upper header framing
        sb.add_box((W, 0.12, L - 0.10), (0.0, 1.58, 0.0), "anthracite")
        sb.add_box((W, 0.18, L - 0.10), (0.0, 2.66, 0.0), "anthracite")
        # Side glass panes (continuous flush Mercedes Citaro band)
        for sx in (-1.0, 1.0):
            x_g = sx * (hw - 0.02)
            # Side glazing segments separated by sleek dark pillars
            for z0, z1 in ((-5.45, -3.50), (-3.32, -1.15), (-0.98, 1.25), (1.42, 3.65), (3.82, 5.42)):
                zc = (z0 + z1) * 0.5
                sb.add_box((0.03, 0.98, (z1 - z0) - 0.04), (x_g, 2.11, zc), "window_glass")
            for zp in (-5.65, -3.41, -1.07, 1.33, 3.74, 5.65):
                sb.add_box((0.09, 1.04, 0.18), (sx * (hw - 0.04), 2.11, zp), "anthracite")
        # Front panoramic windshield + subtle rake brow
        sb.add_box((W - 0.16, 1.18, 0.05), (0.0, 2.08, hl - 0.02), "window_glass", rot_deg=(-4.0, 0.0, 0.0))
        # Rear window
        sb.add_box((W - 0.30, 0.92, 0.05), (0.0, 2.08, -hl + 0.02), "window_glass")

        # 6) Double passenger doors on curb side (+X) — distinct recessed black frames
        for dz in (4.65, 0.05):
            sb.add_box((0.05, 1.98, 1.32), (hw + 0.005, 1.42, dz), "anthracite")
            sb.add_box((0.03, 1.62, 0.54), (hw + 0.02, 1.50, dz - 0.32), "window_glass")
            sb.add_box((0.03, 1.62, 0.54), (hw + 0.02, 1.50, dz + 0.32), "window_glass")

        # 7) Bright Swiss Post Yellow roof crown + canted front destination housing + white HVAC pod
        sb.add_box((W - 0.06, 0.28, L - 0.24), (0.0, 2.86, 0.0), "post_yellow", bevel=0.07)
        sb.add_box((W - 0.18, 0.32, 0.92), (0.0, 2.88, hl - 0.48), "post_yellow", bevel=0.08)
        # Roof HVAC & battery fairing (authentic white/silver Mercedes Citaro top pod)
        sb.add_box((1.72, 0.26, 3.10), (0.0, 3.10, 0.70), "bus_roof", bevel=0.06)
        sb.add_box((1.45, 0.20, 1.55), (0.0, 3.07, -3.40), "bus_roof", bevel=0.05)

        # 8) Wing mirrors on swept anthracite arms
        for sx in (-1.0, 1.0):
            sb.add_box((0.36, 0.05, 0.05), (sx * (hw + 0.16), 2.34, hl - 0.16), "anthracite")
            sb.add_box((0.10, 0.36, 0.18), (sx * (hw + 0.32), 2.20, hl - 0.10), "anthracite", bevel=0.02)

        # 9) 2 Axles — rubber tires grounded EXACTLY FLUSH at Y = 0.0 (radius = 0.49m, center Y = 0.49m)!
        wheel_r = 0.49
        for az, is_rear in ((3.50, False), (-3.00, True)):
            tw = 0.40 if is_rear else 0.30
            for sx in (-1.0, 1.0):
                wx = sx * (hw - tw * 0.5 - 0.04)
                # Wheel arch dark recess tucked cleanly behind upper tire (keeps minY == 0.000 strictly on rubber tires!)
                sb.add_box((tw + 0.14, 0.72, (wheel_r + 0.09) * 2.0), (wx - sx * 0.07, wheel_r + 0.36, az),
                           "anthracite")
                # Rubber tire resting flush at Y = 0.000
                sb.add_cyl(wheel_r, wheel_r, tw, (wx, wheel_r, az), "rubber",
                           segs=18, rot_deg=(0.0, 0.0, 90.0))
                # Brushed silver rim & hub cap
                sb.add_cyl(0.28, 0.28, tw + 0.03, (wx, wheel_r, az), "chrome",
                           segs=12, rot_deg=(0.0, 0.0, 90.0))
                sb.add_cyl(0.11, 0.11, tw + 0.07, (wx, wheel_r, az), "anthracite",
                           segs=10, rot_deg=(0.0, 0.0, 90.0))

        # 10) Non-mirrored crisp Swiss CarPostal signage quads!
        # Front & Rear amber LED destination matrices: "351 NENDAZ"
        sb.add_sign_quad(1.92, 0.30, (0.0, 2.66, hl + 0.025), "bus_led", "+Z")
        sb.add_sign_quad(1.76, 0.26, (0.0, 2.66, -hl - 0.025), "bus_led", "-Z")
        # Curb side amber destination strip above front bay
        sb.add_sign_quad(1.36, 0.20, (hw + 0.02, 2.65, 2.55), "bus_led", "+X")
        # Side livery panels with CARPOSTAL / POSTAUTO / Swiss cross / horn (clear of mid passenger door!)
        sb.add_sign_quad(3.20, 0.78, (hw + 0.015, 1.15, -2.35), "bus_livery", "+X")
        sb.add_sign_quad(3.60, 0.84, (-hw - 0.015, 1.15, 0.20), "bus_livery", "-X")
        # Front & Rear Valais license plates: "VS 142 351"
        sb.add_sign_quad(0.54, 0.14, (0.0, 0.48, hl + 0.06), "vs_plate", "+Z")
        sb.add_sign_quad(0.54, 0.14, (0.0, 0.48, -hl - 0.06), "vs_plate", "-Z")

        return sb.finalize()

    # -----------------------------------------------------------------------
    # ASSET 2: gare_bus_bay_canopy.glb (12.0 m x 3.4 m x 3.70 m, +0.16m curb, -0.45m skirt)
    # Front boarding curb faces +Z (bus bay lane), rear windscreen faces -Z (plaza)
    # -----------------------------------------------------------------------
    def build_bus_bay_canopy(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        sb = SolidBuilder("gare_bus_bay_canopy", mats)
        L = 12.00
        D = 3.20

        # 1) Solid Valais granite boarding curb/platform (top +0.16m, skirt -0.45m)
        sb.add_box((L, 0.61, D), (0.0, -0.145, 0.0), "granite", bevel=0.02, uv_scale=0.35)
        # Beveled light-granite bus-edge coping along +Z boarding edge
        sb.add_box((L + 0.02, 0.10, 0.34), (0.0, 0.12, D * 0.5 - 0.16), "granite_curb", bevel=0.015)
        # Bright Swiss tactile guidance line (blindenleitstreifen) near boarding edge
        sb.add_box((L - 0.40, 0.025, 0.40), (0.0, 0.162, D * 0.5 - 0.72), "tactile", uv_scale=1.6)

        # 2) 3 slender dark-anthracite H-beam steel cantilever columns (anchored into platform)
        col_xs = (-4.60, 0.0, 4.60)
        for cx in col_xs:
            # Baseplate
            sb.add_box((0.40, 0.06, 0.48), (cx, 0.19, -0.82), "anthracite", bevel=0.01)
            # Upright H-column shaft
            sb.add_box((0.20, 3.16, 0.28), (cx, 1.76, -0.82), "anthracite", bevel=0.015)
            # Swept cantilever roof bracket arm reaching forward over waiting bay
            sb.add_box((0.18, 0.22, 2.75), (cx, 3.30, 0.24), "anthracite", rot_deg=(2.2, 0.0, 0.0), bevel=0.015)

        # 3) Sleek cantilevered steel & translucent `window_glass` canopy roof (12.4m x 3.6m)
        # Outer dark frame fascia
        sb.add_box((12.40, 0.26, 0.14), (0.0, 3.45, 1.66), "anthracite", bevel=0.015)
        sb.add_box((12.40, 0.24, 0.14), (0.0, 3.30, -1.78), "anthracite", bevel=0.015)
        for sx in (-6.13, 6.13):
            sb.add_box((0.14, 0.24, 3.58), (sx, 3.37, -0.06), "anthracite", rot_deg=(2.2, 0.0, 0.0))
        # Intermediate steel cross-ribs
        for rx in (-3.07, 0.0, 3.07):
            sb.add_box((0.10, 0.18, 3.46), (rx, 3.37, -0.06), "steel_dark", rot_deg=(2.2, 0.0, 0.0))
        # Translucent `window_glass` skylight panels between ribs
        for gx in (-4.60, -1.53, 1.53, 4.60):
            sb.add_box((2.92, 0.04, 3.32), (gx, 3.42, -0.06), "window_glass", rot_deg=(2.2, 0.0, 0.0))
        # Under-canopy warm LED linear light bars
        for lx in (-3.2, 0.0, 3.2):
            sb.add_box((2.10, 0.04, 0.10), (lx, 3.26, 0.55), "canopy_led")

        # 4) Bold yellow CarPostal fascia band on BOTH front (+Z) & rear (-Z) canopy edges
        sb.add_box((12.42, 0.36, 0.08), (0.0, 3.60, 1.71), "post_yellow", bevel=0.01)
        sb.add_box((12.42, 0.36, 0.08), (0.0, 3.45, -1.83), "post_yellow", bevel=0.01)
        # Non-mirrored fascia signage readable from both street (+Z) & plaza (-Z)!
        sb.add_sign_quad(4.60, 0.32, (-2.30, 3.60, 1.756), "canopy_fascia", "+Z")
        sb.add_sign_quad(4.60, 0.32, (2.30, 3.60, 1.756), "canopy_fascia", "+Z")
        sb.add_sign_quad(4.60, 0.32, (-2.30, 3.45, -1.876), "canopy_fascia", "-Z")
        sb.add_sign_quad(4.60, 0.32, (2.30, 3.45, -1.876), "canopy_fascia", "-Z")

        # 5) Back glass windscreens (`window_glass`) + side return windscreens
        for bx in (-2.30, 2.30):
            sb.add_box((4.16, 2.12, 0.04), (bx, 1.50, -0.92), "window_glass")
            # Horizontal middle safety stripe bar
            sb.add_box((4.18, 0.08, 0.06), (bx, 1.25, -0.92), "post_yellow")
            sb.add_box((4.22, 0.06, 0.08), (bx, 0.44, -0.92), "anthracite")
            sb.add_box((4.22, 0.06, 0.08), (bx, 2.58, -0.92), "anthracite")
        for sx in (-4.60, 4.60):
            sb.add_box((0.04, 2.12, 1.65), (sx, 1.50, -0.05), "window_glass")
            sb.add_box((0.06, 0.08, 1.68), (sx, 1.25, -0.05), "post_yellow")

        # 6) 2 Swiss Alpine larch timber-and-steel waiting benches
        for bx in (-2.30, 2.30):
            for lx in (-0.82, 0.82):
                sb.add_box((0.08, 0.42, 0.44), (bx + lx, 0.37, -0.22), "anthracite", bevel=0.01)
            # Seat slats
            for sz in (-0.36, -0.22, -0.08):
                sb.add_box((2.10, 0.045, 0.11), (bx, 0.60, sz), "larch", bevel=0.008)
            # Backrest slats
            for sy in (0.82, 0.96):
                sb.add_box((2.10, 0.10, 0.04), (bx, sy, -0.44), "larch", rot_deg=(-10.0, 0.0, 0.0), bevel=0.008)
            # Armrests
            for ax in (-1.00, 0.0, 1.00):
                sb.add_box((0.04, 0.22, 0.36), (bx + ax, 0.72, -0.24), "anthracite", bevel=0.008)

        # 7) Illuminated double-sided CarPostal timetable vitrine + dual-stream litter bin
        sb.add_box((0.92, 1.38, 0.16), (0.0, 1.52, -0.20), "anthracite", bevel=0.015)
        sb.add_sign_quad(0.82, 1.12, (0.0, 1.52, -0.115), "timetable", "+Z")
        sb.add_sign_quad(0.82, 1.12, (0.0, 1.52, -0.285), "timetable", "-Z")
        # Swiss yellow/anthracite litter bin near right end
        sb.add_cyl(0.21, 0.22, 0.82, (5.15, 0.57, -0.15), "anthracite", segs=12)
        sb.add_cyl(0.225, 0.225, 0.10, (5.15, 0.92, -0.15), "post_yellow", segs=12)

        return sb.finalize()

    # -----------------------------------------------------------------------
    # ASSET 3: gare_forecourt_paving_island.glb (14.0 m x 10.0 m, +0.10m top, -0.45m skirt)
    # -----------------------------------------------------------------------
    def build_forecourt_paving_island(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        sb = SolidBuilder("gare_forecourt_paving_island", mats)
        W = 14.00
        D = 10.00

        # 1) Main Valais granite plaza pad (top +0.10m, skirt -0.45m)
        sb.add_box((W, 0.55, D), (0.0, -0.175, 0.0), "granite", bevel=0.025, uv_scale=0.22)
        # Perimeter darker granite curb border strips (flush at +0.11m)
        for sz in (-D * 0.5 + 0.18, D * 0.5 - 0.18):
            sb.add_box((W + 0.02, 0.06, 0.36), (0.0, 0.09, sz), "granite_curb", bevel=0.01)
        for sx in (-W * 0.5 + 0.18, W * 0.5 - 0.18):
            sb.add_box((0.36, 0.06, D - 0.68), (sx, 0.09, 0.0), "granite_curb", bevel=0.01)

        # 2) Subtle central Swiss accessibility tactile guiding strip along length (X)
        sb.add_box((W - 1.20, 0.025, 0.44), (0.0, 0.105, -0.95), "tactile", uv_scale=1.6)
        # Geometric transverse architectural inlay bands
        for ix in (-3.2, 3.2):
            sb.add_box((0.38, 0.02, D - 1.20), (ix, 0.103, 0.0), "granite_curb")

        # 3) 4 chamfered corner granite/steel bollards with reflective bands
        for sx in (-6.15, 6.15):
            for sz in (-4.15, 4.15):
                sb.add_cyl(0.14, 0.125, 0.86, (sx, 0.53, sz), "anthracite", segs=10)
                sb.add_cyl(0.132, 0.132, 0.07, (sx, 0.80, sz), "post_yellow", segs=10)
                sb.add_cyl(0.126, 0.04, 0.08, (sx, 0.99, sz), "galv_steel", segs=10)

        # 4) 2 integrated raised concrete/granite tree planters (opposite diagonal corners)
        for p_idx, (px, pz, seed) in enumerate(((-4.35, -2.55, 17), (4.35, 2.55, 43))):
            # Planter walls
            sb.add_box((2.90, 0.52, 2.30), (px, 0.36, pz), "concrete", bevel=0.04, uv_scale=0.55)
            # Coping lip
            sb.add_box((3.04, 0.10, 2.44), (px, 0.65, pz), "granite_curb", bevel=0.02)
            # Dark soil bed
            sb.add_box((2.58, 0.08, 1.98), (px, 0.60, pz), "soil")
            # Low clipped boxwood accents around trunk base
            for hx, hz in ((-0.78, -0.52), (0.76, -0.45), (-0.70, 0.54), (0.78, 0.52)):
                sb.add_ico(0.28, (1.25, 0.75, 1.15), (px + hx, 0.82, pz + hz), "foliage", subdivs=1, jitter=0.18, seed=seed + int(abs(hx * 10)))
            # Integrated warm alpine larch bench lip along plaza-facing edge
            b_side = 1.24 if p_idx == 0 else -1.24
            sb.add_box((2.50, 0.06, 0.38), (px, 0.52, pz + b_side), "larch", bevel=0.01)
            for lx in (-0.95, 0.95):
                sb.add_box((0.08, 0.42, 0.24), (px + lx, 0.31, pz + b_side), "anthracite")
            # Sculpted young Swiss plane/linden courtyard tree (organic multi-tier crown, zero sphere look)
            sb.add_cyl(0.16, 0.105, 2.65, (px, 1.92, pz), "bark", segs=9)
            # Primary limbs
            sb.add_cyl(0.08, 0.05, 1.35, (px - 0.32, 3.05, pz + 0.18), "bark", segs=7, rot_deg=(14.0, 0.0, 28.0))
            sb.add_cyl(0.08, 0.05, 1.30, (px + 0.34, 3.08, pz - 0.20), "bark", segs=7, rot_deg=(-16.0, 0.0, -26.0))
            # Faceted multi-cluster foliage crown
            crown_pts = [
                (0.0, 4.10, 0.0, 1.35, (1.28, 0.92, 1.18)),
                (-0.92, 3.65, 0.42, 0.96, (1.15, 0.88, 1.05)),
                (0.95, 3.72, -0.36, 0.98, (1.18, 0.86, 1.08)),
                (0.18, 3.62, 0.85, 0.88, (1.12, 0.84, 1.00)),
                (-0.26, 3.60, -0.82, 0.90, (1.10, 0.86, 1.02)),
                (0.05, 4.88, 0.08, 0.88, (1.12, 0.95, 1.08)),
            ]
            for ci, (ox, oy, oz, rad, sxyz) in enumerate(crown_pts):
                sb.add_ico(rad, sxyz, (px + ox, oy, pz + oz), "foliage", subdivs=1, jitter=0.20, seed=seed * 13 + ci)

        return sb.finalize()

    # -----------------------------------------------------------------------
    # ASSET 4: gare_departure_board_gantry.glb (2.60 m x 0.58 m x 3.90 m, -0.45m footing)
    # Dual-sided cobalt & yellow SBB / CarPostal departure totem gantry
    # -----------------------------------------------------------------------
    def build_departure_board_gantry(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        sb = SolidBuilder("gare_departure_board_gantry", mats)

        # 1) Beveled granite footing plinth (top +0.12m, skirt -0.45m)
        sb.add_box((2.76, 0.57, 1.02), (0.0, -0.165, 0.0), "granite", bevel=0.025, uv_scale=0.5)
        sb.add_box((2.50, 0.08, 0.78), (0.0, 0.14, 0.0), "granite_curb", bevel=0.015)

        # 2) Twin dark anthracite vertical gantry uprights + top crossbar
        for sx in (-1.12, 1.12):
            sb.add_box((0.20, 3.22, 0.34), (sx, 1.78, 0.0), "anthracite", bevel=0.02)
            # CarPostal yellow vertical side accent strip
            sb.add_box((0.04, 2.38, 0.36), (sx + (0.105 if sx > 0 else -0.105), 1.98, 0.0), "post_yellow")
        # Protective angled rain hood / crown bar
        sb.add_box((2.64, 0.18, 0.62), (0.0, 3.44, 0.0), "anthracite", bevel=0.025)
        sb.add_box((2.68, 0.08, 0.66), (0.0, 3.54, 0.0), "sbb_cobalt", bevel=0.015)

        # 3) Main dual-sided illuminated departure cabinet (2.06m x 1.78m)
        sb.add_box((2.08, 1.82, 0.30), (0.0, 2.26, 0.0), "anthracite", bevel=0.02)
        sb.add_sign_quad(1.98, 1.66, (0.0, 2.26, 0.156), "departure_board", "+Z")
        sb.add_sign_quad(1.98, 1.66, (0.0, 2.26, -0.156), "departure_board", "-Z")

        # 4) Lower yellow wayfinding skirt bar + Swiss cross red line
        sb.add_box((2.08, 0.18, 0.28), (0.0, 1.24, 0.0), "post_yellow", bevel=0.01)
        sb.add_box((2.08, 0.05, 0.29), (0.0, 1.33, 0.0), "swiss_red")

        # 5) Iconic double-sided Mondaine SBB station clock mounted atop gantry!
        sb.add_cyl(0.05, 0.05, 0.26, (0.0, 3.68, 0.0), "anthracite", segs=10)
        sb.add_cyl(0.32, 0.32, 0.16, (0.0, 3.96, 0.0), "anthracite", segs=20, rot_deg=(90.0, 0.0, 0.0))
        sb.add_sign_quad(0.56, 0.56, (0.0, 3.96, 0.085), "sbb_clock", "+Z")
        sb.add_sign_quad(0.56, 0.56, (0.0, 3.96, -0.085), "sbb_clock", "-Z")

        return sb.finalize()

    # -----------------------------------------------------------------------
    # ASSET 5: gare_taxi_stand_shelter.glb (5.60 m x 2.40 m x 3.05 m, +0.12m pad, -0.45m skirt)
    # Modern Swiss TAXI stand sign, windscreen shelter, waiting bench & luggage bollards
    # -----------------------------------------------------------------------
    def build_taxi_stand_shelter(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        sb = SolidBuilder("gare_taxi_stand_shelter", mats)

        # 1) Granite waiting pad (top +0.12m, skirt -0.45m)
        sb.add_box((5.60, 0.57, 2.40), (0.0, -0.165, 0.0), "granite", bevel=0.02, uv_scale=0.38)
        sb.add_box((5.62, 0.07, 0.28), (0.0, 0.10, 1.06), "granite_curb", bevel=0.01)

        # 2) Compact cantilevered steel-and-glass micro-shelter (offset left: x = -0.60)
        for px in (-2.05, -0.60, 0.85):
            sb.add_box((0.12, 2.42, 0.14), (px, 1.32, -0.58), "anthracite", bevel=0.01)
            sb.add_box((0.10, 0.14, 1.48), (px, 2.52, -0.02), "anthracite", rot_deg=(2.5, 0.0, 0.0))
        # Glass roof (`window_glass`) + perimeter steel rim
        sb.add_box((3.26, 0.04, 1.56), (-0.60, 2.60, -0.02), "window_glass", rot_deg=(2.5, 0.0, 0.0))
        sb.add_box((3.34, 0.12, 0.08), (-0.60, 2.62, 0.76), "sbb_cobalt")
        sb.add_box((3.34, 0.10, 0.08), (-0.60, 2.52, -0.80), "anthracite")
        # Glass windscreen panel (`window_glass`) + cobalt accent bar
        sb.add_box((2.82, 1.92, 0.04), (-0.60, 1.34, -0.58), "window_glass")
        sb.add_box((2.84, 0.08, 0.06), (-0.60, 1.18, -0.58), "sbb_cobalt")

        # 3) Warm Alpine larch waiting bench with steel armrests
        for lx in (-1.45, 0.25):
            sb.add_box((0.08, 0.42, 0.42), (lx, 0.33, -0.18), "anthracite", bevel=0.01)
        for sz in (-0.30, -0.16, -0.02):
            sb.add_box((2.20, 0.045, 0.11), (-0.60, 0.56, sz), "larch", bevel=0.008)
        sb.add_box((2.20, 0.14, 0.04), (-0.60, 0.84, -0.38), "larch", rot_deg=(-10.0, 0.0, 0.0), bevel=0.008)
        for ax in (-1.62, 0.42):
            sb.add_box((0.04, 0.20, 0.32), (ax, 0.66, -0.18), "anthracite")

        # 4) Iconic Swiss cobalt & white TAXI pylon sign (right side: x = +1.95, double-sided!)
        sb.add_cyl(0.08, 0.08, 0.08, (1.95, 0.16, 0.32), "anthracite", segs=10)
        sb.add_cyl(0.055, 0.055, 2.75, (1.95, 1.54, 0.32), "galv_steel", segs=12)
        sb.add_box((0.86, 0.86, 0.14), (1.95, 2.66, 0.32), "sbb_cobalt", bevel=0.02)
        sb.add_sign_quad(0.80, 0.80, (1.95, 2.66, 0.396), "taxi_sign", "+Z")
        sb.add_sign_quad(0.80, 0.80, (1.95, 2.66, 0.244), "taxi_sign", "-Z")

        # 5) Luggage guard bollard cluster (3 brushed stainless steel bollards + rail)
        for bx in (1.35, 1.95, 2.50):
            sb.add_cyl(0.075, 0.07, 0.84, (bx, 0.54, -0.58), "galv_steel", segs=10)
            sb.add_cyl(0.078, 0.078, 0.06, (bx, 0.82, -0.58), "post_yellow", segs=10)
        sb.add_box((1.26, 0.05, 0.05), (1.92, 0.66, -0.58), "galv_steel")

        return sb.finalize()

    # -----------------------------------------------------------------------
    # GLB export + strict contract verification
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
        exts = set(doc.get("extensionsRequired", [])) | set(doc.get("extensionsUsed", []))
        bad = exts & {"KHR_draco_mesh_compression", "EXT_meshopt_compression", "KHR_texture_basisu"}
        assert not bad, f"Forbidden extension(s) in {path.name}: {bad}"
        for mat in doc.get("materials", []):
            assert not mat.get("doubleSided", False), f"doubleSided=true on {mat.get('name')} in {path.name}"
        return {
            "name": path.name,
            "bytes": len(raw),
            "mats": len(doc.get("materials", [])),
            "imgs": len(doc.get("images", [])),
        }

    bpy.ops.wm.read_factory_settings(use_empty=True)
    results = []
    with tempfile.TemporaryDirectory(prefix="gare_forecourt_tex_") as td:
        tex = generate_textures(pathlib.Path(td))
        mats = build_materials(tex)
        builders = [
            build_carpostal_bus,
            build_bus_bay_canopy,
            build_forecourt_paving_island,
            build_departure_board_gantry,
            build_taxi_stand_shelter,
        ]
        for fn, pname in zip(builders, PROP_NAMES):
            obj = fn(mats)
            info = export_glb_verified(obj, out_dir / f"{pname}.glb")
            results.append(info)
            bpy.data.objects.remove(obj, do_unlink=True)

    total_bytes = sum(r["bytes"] for r in results)
    print(f"[GARE FORECOURT BUILD] Exported {len(results)} GLBs:")
    for r in results:
        print(f"  - {r['name']}: {r['bytes']:,} bytes ({r['bytes']/1024:.1f} KiB) | mats={r['mats']} imgs={r['imgs']}")
    print(f"  TOTAL: {total_bytes:,} bytes ({total_bytes/(1024*1024):.3f} MiB) / budget 1.600 MiB")
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB footprint {total_bytes} exceeds 1.6 MiB budget ({MAX_TOTAL_GLB_BYTES})!")

    if preview_dir is not None:
        _render_previews(out_dir, preview_dir)


def _render_previews(out_dir: pathlib.Path, preview_dir: pathlib.Path) -> None:
    import bpy
    import numpy as np
    from mathutils import Vector

    def setup_scene(sc, sun_energy: float = 4.2, sky_col=(0.48, 0.67, 0.90, 1.0)):
        sc.render.engine = "BLENDER_EEVEE"
        sc.eevee.taa_render_samples = 24
        sc.view_settings.view_transform = "AgX"
        sc.view_settings.exposure = -0.1
        world = bpy.data.worlds.new("GareWorld")
        sc.world = world
        world.use_nodes = True
        bg = world.node_tree.nodes.get("Background")
        if bg:
            bg.inputs["Color"].default_value = sky_col
            bg.inputs["Strength"].default_value = 0.95
        sun = bpy.data.lights.new("Sun", type="SUN")
        sun.energy = sun_energy
        sun.color = (1.0, 0.95, 0.86)
        sun.angle = math.radians(1.5)
        sun_o = bpy.data.objects.new("Sun", sun)
        sun_o.rotation_euler = (math.radians(48), math.radians(12), math.radians(-38))
        sc.collection.objects.link(sun_o)
        fill = bpy.data.lights.new("Fill", type="AREA")
        fill.energy = 110.0
        fill.color = (0.76, 0.86, 1.0)
        fill.size = 12.0
        fill_o = bpy.data.objects.new("Fill", fill)
        fill_o.location = (-8.0, 8.0, 7.0)
        fill_o.rotation_euler = (math.radians(52), 0.0, math.radians(-140))
        sc.collection.objects.link(fill_o)

    def aim(cam, loc: Vector, tgt: Vector, lens: float = 36.0):
        cam.location = loc
        cam.rotation_euler = (tgt - loc).normalized().to_track_quat("-Z", "Y").to_euler()
        cam.data.lens = lens

    def add_ground(sc, color=(0.28, 0.31, 0.30, 1.0), size=80.0):
        bpy.ops.mesh.primitive_plane_add(size=size, location=(0.0, 0.0, 0.0))
        g = bpy.context.active_object
        gm = bpy.data.materials.new("Ground")
        gm.use_nodes = True
        bsdf = gm.node_tree.nodes.get("Principled BSDF")
        bsdf.inputs["Base Color"].default_value = color
        bsdf.inputs["Roughness"].default_value = 0.92
        g.data.materials.append(gm)

    # 1) 3x2 Hero Studio Contact Sheet (1920x960)
    cells = [
        ("carpostal_swiss_bus",          Vector((8.6, -12.6, 3.8)),   Vector((0.0, 0.0, 1.45)), 34.0),
        ("gare_bus_bay_canopy",          Vector((8.2, -10.8, 3.4)),   Vector((0.0, 0.0, 1.65)), 32.0),
        ("gare_forecourt_paving_island", Vector((11.5, -13.5, 8.0)),  Vector((0.0, 0.0, 1.50)), 30.0),
        ("gare_departure_board_gantry",  Vector((2.6, -6.2, 2.5)),    Vector((0.0, 0.0, 1.95)), 38.0),
        ("gare_taxi_stand_shelter",      Vector((4.6, -7.2, 2.4)),    Vector((0.0, 0.0, 1.35)), 34.0),
    ]
    cw, ch = 640, 480
    sheet = np.zeros((ch * 2, cw * 3, 4), dtype=np.uint8)
    sheet[:, :, :3] = (34, 42, 54)
    sheet[:, :, 3] = 255
    with tempfile.TemporaryDirectory(prefix="gare_cells_") as td:
        for idx, (pname, loc, tgt, lens) in enumerate(cells):
            bpy.ops.wm.read_factory_settings(use_empty=True)
            sc = bpy.context.scene
            setup_scene(sc, sun_energy=4.2, sky_col=(0.56, 0.72, 0.90, 1.0))
            bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{pname}.glb"))
            add_ground(sc, color=(0.30, 0.34, 0.32, 1.0))
            cam_d = bpy.data.cameras.new("Cam")
            cam_o = bpy.data.objects.new("Cam", cam_d)
            sc.collection.objects.link(cam_o)
            sc.camera = cam_o
            aim(cam_o, loc, tgt, lens)
            sc.render.resolution_x = cw
            sc.render.resolution_y = ch
            sc.render.image_settings.file_format = "PNG"
            cp = pathlib.Path(td) / f"{pname}.png"
            sc.render.filepath = str(cp)
            bpy.ops.render.render(write_still=True)
            img = bpy.data.images.load(str(cp), check_existing=False)
            px = np.array(img.pixels[:], dtype=np.float32).reshape(ch, cw, 4)
            bpy.data.images.remove(img)
            r, c = divmod(idx, 3)
            sheet[r * ch:(r + 1) * ch, c * cw:(c + 1) * cw] = np.clip(px[::-1] * 255.0 + 0.5, 0, 255).astype(np.uint8)
    sheet_path = preview_dir / "gare_forecourt_contact_sheet.png"
    write_png_u8(sheet_path, sheet)
    print(f"[GARE PREVIEW] Wrote {sheet_path}")

    # 2) Front & Back / Side Signage UV Readability Check (4 rows x 2 cols)
    vw, vh = 640, 320
    uv_checks = [
        # ("asset", cam1_loc, cam1_tgt, cam2_loc, cam2_tgt, lens)
        ("carpostal_swiss_bus",         Vector((6.8, 2.35, 1.35)),    Vector((1.25, 2.35, 1.15)),  Vector((-6.8, -0.2, 1.35)),  Vector((-1.25, -0.2, 1.15)), 40.0),
        ("carpostal_swiss_bus",         Vector((0.0, -10.5, 2.35)),   Vector((0.0, -5.8, 2.15)),  Vector((0.0, 10.5, 2.35)),   Vector((0.0, 5.8, 2.15)),   48.0),
        ("gare_departure_board_gantry", Vector((0.0, -4.6, 2.45)),    Vector((0.0, 0.0, 2.35)),   Vector((0.0, 4.6, 2.45)),    Vector((0.0, 0.0, 2.35)),   42.0),
        ("gare_taxi_stand_shelter",     Vector((1.95, -3.4, 2.66)),   Vector((1.95, -0.32, 2.66)), Vector((1.95, 2.8, 2.66)),  Vector((1.95, -0.32, 2.66)), 46.0),
    ]
    strip = np.zeros((vh * len(uv_checks), vw * 2, 4), dtype=np.uint8)
    with tempfile.TemporaryDirectory(prefix="gare_uv_") as td:
        for ri, (pname, fl, ft, bl, bt, lens) in enumerate(uv_checks):
            for ci, (label, loc, tgt) in enumerate((("a", fl, ft), ("b", bl, bt))):
                bpy.ops.wm.read_factory_settings(use_empty=True)
                sc = bpy.context.scene
                setup_scene(sc, sun_energy=4.4)
                bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{pname}.glb"))
                add_ground(sc)
                fl_light = bpy.data.lights.new("ViewFill", type="AREA")
                fl_light.energy = 140.0
                fl_light.size = 5.0
                fo = bpy.data.objects.new("ViewFill", fl_light)
                fo.location = loc
                fo.rotation_euler = (tgt - loc).normalized().to_track_quat("-Z", "Y").to_euler()
                sc.collection.objects.link(fo)
                cam_d = bpy.data.cameras.new("Cam")
                cam_o = bpy.data.objects.new("Cam", cam_d)
                sc.collection.objects.link(cam_o)
                sc.camera = cam_o
                aim(cam_o, loc, tgt, lens)
                sc.render.resolution_x = vw
                sc.render.resolution_y = vh
                sc.render.image_settings.file_format = "PNG"
                cp = pathlib.Path(td) / f"{pname}_{ri}_{label}.png"
                sc.render.filepath = str(cp)
                bpy.ops.render.render(write_still=True)
                img = bpy.data.images.load(str(cp), check_existing=False)
                px = np.array(img.pixels[:], dtype=np.float32).reshape(vh, vw, 4)
                bpy.data.images.remove(img)
                strip[ri * vh:(ri + 1) * vh, ci * vw:(ci + 1) * vw] = np.clip(px[::-1] * 255.0 + 0.5, 0, 255).astype(np.uint8)
    uv_path = preview_dir / "gare_forecourt_signage_front_back.png"
    write_png_u8(uv_path, strip)
    print(f"[GARE PREVIEW] Wrote {uv_path}")

    # 3) Sunlit Place de la Gare CarPostal Bus Terminal Diorama (1280x720)
    bpy.ops.wm.read_factory_settings(use_empty=True)
    sc = bpy.context.scene
    setup_scene(sc, sun_energy=4.6, sky_col=(0.45, 0.65, 0.90, 1.0))
    add_ground(sc, color=(0.24, 0.25, 0.26, 1.0), size=90.0)

    def place_glb(name: str, x: float, y: float, z: float, yaw_deg: float = 0.0):
        before = set(sc.objects)
        bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{name}.glb"))
        added = [o for o in sc.objects if o not in before and o.parent is None]
        for o in added:
            o.location = (x, y, z)
            o.rotation_euler = (0.0, 0.0, math.radians(yaw_deg))

    # Plaza promenade granite islands (back / north side in Blender +Y)
    place_glb("gare_forecourt_paving_island", -14.5, 7.5, 0.0, 0.0)
    place_glb("gare_forecourt_paving_island", 0.0, 7.5, 0.0, 0.0)
    place_glb("gare_forecourt_paving_island", 14.5, 7.5, 0.0, 0.0)
    # Taxi stand shelter & departure board gantry
    place_glb("gare_taxi_stand_shelter", -14.0, 0.6, 0.0, 0.0)
    place_glb("gare_departure_board_gantry", -7.2, 2.2, 0.0, 0.0)
    place_glb("gare_departure_board_gantry", 14.8, 2.2, 0.0, 0.0)
    # Two 12m CarPostal bus bay canopies
    place_glb("gare_bus_bay_canopy", -0.2, 0.4, 0.0, 0.0)
    place_glb("gare_bus_bay_canopy", 13.0, 0.4, 0.0, 0.0)
    # Two iconic yellow CarPostal buses pulled flush along bays! (rotated -90 deg so +Z forward drives East/+X)
    place_glb("carpostal_swiss_bus", -0.2, -4.15, 0.0, -90.0)
    place_glb("carpostal_swiss_bus", 13.8, -4.15, 0.0, -90.0)

    cam_d = bpy.data.cameras.new("HeroCam")
    cam_o = bpy.data.objects.new("HeroCam", cam_d)
    sc.collection.objects.link(cam_o)
    sc.camera = cam_o
    aim(cam_o, Vector((-22.5, -19.5, 9.2)), Vector((2.8, 1.2, 1.6)), 28.0)

    sc.render.resolution_x = 1280
    sc.render.resolution_y = 720
    sc.render.image_settings.file_format = "PNG"
    cl_path = preview_dir / "gare_forecourt_diorama.png"
    sc.render.filepath = str(cl_path)
    bpy.ops.render.render(write_still=True)
    print(f"[GARE PREVIEW] Wrote {cl_path}")


# ===========================================================================
# PART 2: DETERMINISTIC GROUNDED PLACEMENT & STRICT 9-POINT CLEARANCE AUDIT
# ===========================================================================

def _place_in_venv(out_dir: pathlib.Path, preview_dir: pathlib.Path | None) -> None:
    import imagecodecs
    import numpy as np

    sys.path.insert(0, str(REPO_ROOT / "tools" / "maps" / "sion" / "kits"))
    import place_curated_props as pcp

    # Verify GLBs & strict 1.6 MiB budget
    total_bytes = 0
    for n in PROP_NAMES:
        gp = out_dir / f"{n}.glb"
        if not gp.exists():
            raise RuntimeError(f"Missing GLB: {gp}")
        total_bytes += gp.stat().st_size
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB footprint {total_bytes} exceeds 1.6 MiB budget!")

    # 1) Load exact Sion heightmap_05m.u16z
    raw = (SION_MAP_DIR / "heightmap_05m.u16z").read_bytes()
    magic, ver, gr, min_y, scale, _ = struct.unpack_from("<4sIIffI", raw, 0)
    if magic != b"RDHM" or ver != 2:
        raise RuntimeError("Unexpected heightmap_05m.u16z format")
    zz = np.frombuffer(zlib.decompress(raw[24:]), dtype="<u2").reshape(gr, gr)
    diff = ((zz.astype(np.int32) >> 1) ^ -(zz.astype(np.int32) & 1)).astype(np.int64)
    col0 = np.cumsum(diff[:, 0]) & 0xFFFF
    q = np.empty((gr, gr), dtype=np.int64)
    q[:, 0] = col0
    q[:, 1:] = (col0[:, None] + np.cumsum(diff[:, 1:], axis=1)) & 0xFFFF
    hm = (min_y + q.astype(np.float32) * scale).astype(np.float32)
    cell = 3072.0 / gr

    def sample_hm(x: float, z: float) -> float:
        fx = float(np.clip((x + 1536.0) / cell - 0.5, 0.0, gr - 1.001))
        fz = float(np.clip((z + 1536.0) / cell - 0.5, 0.0, gr - 1.001))
        ix, iz = int(fx), int(fz)
        tx, tz = fx - ix, fz - iz
        return float(
            (hm[iz, ix] * (1.0 - tx) + hm[iz, ix + 1] * tx) * (1.0 - tz)
            + (hm[iz + 1, ix] * (1.0 - tx) + hm[iz + 1, ix + 1] * tx) * tz
        )

    def sample_slope(x: float, z: float, eps: float = 2.0) -> float:
        gx = (sample_hm(x + eps, z) - sample_hm(x - eps, z)) / (2.0 * eps)
        gz = (sample_hm(x, z + eps) - sample_hm(x, z - eps)) / (2.0 * eps)
        return math.degrees(math.atan(math.hypot(gx, gz)))

    # 2) Water mask
    smask = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface_mask.png"))
    mh, mw = smask.shape[:2]

    def water_alpha(x: float, z: float) -> int:
        mx = int(np.clip((x + 1536.0) / 3072.0 * mw, 0, mw - 1))
        mz = int(np.clip((z + 1536.0) / 3072.0 * mh, 0, mh - 1))
        return int(smask[mz, mx, 3])

    # 3) Buildings
    braw = (SION_MAP_DIR / "buildings_cga.bin").read_bytes()
    _, _, bcnt, _ = struct.unpack_from("<4sIII", braw, 0)
    bbody = zlib.decompress(braw[64:])
    bldgs: list[tuple[float, float, float, float]] = []
    for i in range(bcnt):
        rec = struct.unpack_from("<HBBBBBBII3f3fffQIHH", bbody, i * 64)
        bmin, bmax = rec[9:12], rec[12:15]
        x0, x1, z0, z1 = float(bmin[0]), float(bmax[0]), float(bmin[2]), float(bmax[2])
        if x1 >= ZONE_X0 - 20 and x0 <= ZONE_X1 + 20 and z1 >= ZONE_Z0 - 20 and z0 <= ZONE_Z1 + 20:
            bldgs.append((x0, x1, z0, z1))

    # 4) RSTR streets & rails
    rstr = pcp.RstrIndex(SION_MAP_DIR / "streets_sion.rstr")

    # 5) tracks_sion.rdtk & crossings_sion.json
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
            if abs(tx - x) > 80 or abs(tz - z) > 80:
                continue
            d = _obb_dist(x, z, tx, tz, yaw, hl, hw)
            if d < best:
                best = d
        for rx, rz, yaw, hl, hw in graded_ramps:
            if abs(rx - x) > 80 or abs(rz - z) > 80:
                continue
            d = min(_obb_dist(x, z, rx, rz, yaw, hl, hw), _obb_dist(x, z, rx, rz, -yaw, hl, hw))
            if d < best:
                best = d
        return best

    # 6) Trees
    traw = (SION_MAP_DIR / "trees_sion.bin").read_bytes()
    _, _, tcnt, _ = struct.unpack_from("<4sIII", traw, 0)
    trees: list[tuple[float, float]] = []
    for i in range(tcnt):
        _tid, _tx, _tz, tx, _ty, tz, _yaw, _hm, _cr = struct.unpack_from("<HBBffffff", traw, 16 + i * 30)
        if ZONE_X0 - 20 <= tx <= ZONE_X1 + 20 and ZONE_Z0 - 20 <= tz <= ZONE_Z1 + 20:
            trees.append((tx, tz))

    # 7) ALL prior curated placements (props + landmarks + root manifest)
    existing_pts: list[tuple[float, float, str]] = []
    for p in sorted(KITS_DIR.rglob("placements.json")) + [KITS_DIR / "sion_curated_placements.json"]:
        if p.parent == out_dir or not p.exists():
            continue
        data = json.loads(p.read_text(encoding="utf-8"))
        items = data if isinstance(data, list) else data.get("placements", [])
        for it in items:
            if "x" in it and "z" in it:
                ex, ez = float(it["x"]), float(it["z"])
                if ZONE_X0 - 40 <= ex <= ZONE_X1 + 40 and ZONE_Z0 - 40 <= ez <= ZONE_Z1 + 40:
                    existing_pts.append((ex, ez, p.parent.name))

    def min_bldg_dist(x: float, z: float) -> float:
        best = 999.0
        for bx0, bx1, bz0, bz1 in bldgs:
            dx = max(0.0, bx0 - x, x - bx1)
            dz = max(0.0, bz0 - z, z - bz1)
            d = math.hypot(dx, dz)
            if d < best:
                best = d
        return best

    def min_tree_dist(x: float, z: float) -> float:
        return min((math.hypot(x - tx, z - tz) for tx, tz in trees), default=999.0)

    def min_existing_dist(x: float, z: float) -> float:
        return min((math.hypot(x - ex, z - ez) for ex, ez, _ in existing_pts), default=999.0)

    # Half extents (local X, local Z) for strict 9-point checks
    EXTENTS = {
        "carpostal_swiss_bus":          (1.28, 5.90),
        "gare_bus_bay_canopy":          (6.00, 1.60),
        "gare_forecourt_paving_island": (7.00, 5.00),
        "gare_departure_board_gantry":  (1.38, 0.52),
        "gare_taxi_stand_shelter":      (2.80, 1.20),
    }

    # Station-aligned local basis (UX, UZ) = ENE along corridor, (VX, VZ) = SSE toward rail tracks
    rad = math.radians(STATION_AXIS_DEG)
    UX, UZ = math.cos(rad), math.sin(rad)
    VX, VZ = -UZ, UX
    if VZ < 0.0:
        VX, VZ = -VX, -VZ

    # Masterplan anchor centered in the wide flat plateau of the empty grass wedge!
    AX, AZ = -152.0, 412.0

    def uv_to_world(u: float, v: float) -> tuple[float, float]:
        return AX + u * UX + v * VX, AZ + u * UZ + v * VZ

    # Godot Y-up yawDeg: local +Z maps to (sin(yaw), cos(yaw))
    YAW_FACE_TRACKS = round(math.degrees(math.atan2(VX, VZ)), 2)       # +Z faces SSE (toward rail tracks)
    YAW_FACE_NORTH  = round(math.degrees(math.atan2(-VX, -VZ)), 2)     # +Z faces NNW (toward Ave de la Gare)
    YAW_DRIVE_EAST  = round(math.degrees(math.atan2(UX, UZ)), 2)       # +Z drives ENE
    YAW_DRIVE_WEST  = round(math.degrees(math.atan2(-UX, -UZ)), 2)     # +Z drives WSW

    # Strict 9-point footprint validator (off-RSTR flat terrain, zero straddling!)
    def validate_9pt(x: float, z: float, yaw_deg: float, asset: str,
                     bldg_pad: float = 2.5, road_pad: float = 1.5, tree_pad: float = 2.5,
                     existing_pad: float = 3.5, graded_pad: float = 6.0,
                     max_drop: float = 0.36, max_slope: float = 6.5) -> tuple[bool, str, float, float, float]:
        hlx, hlz = EXTENTS[asset]
        yr = math.radians(yaw_deg)
        fx, fz = math.sin(yr), math.cos(yr)
        rx, rz = math.cos(yr), -math.sin(yr)
        pts = [
            (x + sx * rx + sz * fx, z + sx * rz + sz * fz)
            for sx in (-hlx, 0.0, hlx)
            for sz in (-hlz, 0.0, hlz)
        ]
        ys = []
        min_ex = 999.0
        for px, pz in pts:
            if not (ZONE_X0 + 2 <= px <= ZONE_X1 - 2 and ZONE_Z0 + 2 <= pz <= ZONE_Z1 - 2):
                return False, "oob", 0.0, 0.0, 0.0
            if water_alpha(px, pz) > 20:
                return False, "water", 0.0, 0.0, 0.0
            if rstr.sample(px, pz) is not None:
                return False, "on_rstr", 0.0, 0.0, 0.0
            if road_pad > 0.0:
                for ang in (0.0, math.pi * 0.5, math.pi, math.pi * 1.5):
                    if rstr.sample(px + road_pad * math.cos(ang), pz + road_pad * math.sin(ang)) is not None:
                        return False, "near_rstr", 0.0, 0.0, 0.0
            if min_bldg_dist(px, pz) < bldg_pad:
                return False, "bldg", 0.0, 0.0, 0.0
            if min_graded_cut_dist(px, pz) < graded_pad:
                return False, "graded_cut", 0.0, 0.0, 0.0
            if min_tree_dist(px, pz) < tree_pad:
                return False, "tree", 0.0, 0.0, 0.0
            ed = min_existing_dist(px, pz)
            if ed < existing_pad:
                return False, f"existing({ed:.2f}m)", 0.0, 0.0, 0.0
            if ed < min_ex:
                min_ex = ed
            if sample_slope(px, pz, 2.0) > max_slope:
                return False, "steep", 0.0, 0.0, 0.0
            ys.append(sample_hm(px, pz))

        cy = sample_hm(x, z)
        drop = max(ys) - min(ys)
        if drop > max_drop:
            return False, f"drop({drop:.2f}m)", cy, 0.0, min_ex
        if asset == "carpostal_swiss_bus":
            # Seat tires gently flush into minimum wheel corner height so zero hover
            y_off = min(0.0, min(ys) - cy) - 0.015
        else:
            # Deep -0.45m skirts absorb gentle slope cleanly with zero floating lip
            y_off = min(0.0, min(ys) - cy) - 0.04
        return True, "ok", round(cy, 3), round(y_off, 3), round(min_ex, 2)

    # -----------------------------------------------------------------------
    # Cohesive Architectonic Place de la Gare CarPostal Terminal Masterplan!
    # -----------------------------------------------------------------------
    candidates: list[tuple[str, float, float, float, str]] = []

    # 1) Broad Valais granite Forecourt Concourse Promenade (Row A, north promenade, v=-11.5)
    for u in range(-68, 86, 15):
        candidates.append(("gare_forecourt_paving_island", float(u), -11.5, YAW_FACE_TRACKS, "forecourt_promenade"))

    # 2) Secondary south pedestrian terrace / island plazas (v=+17.5, overlooking SBB rail corridor)
    for u in range(-58, 86, 15):
        candidates.append(("gare_forecourt_paving_island", float(u), 17.5, YAW_FACE_NORTH, "south_plaza_island"))

    # 3) West entry forecourt plazas fanning out toward Gare de Sion hall (v=-1.0, u=-72..-42)
    for u in (-72.0, -56.0, -40.0):
        candidates.append(("gare_forecourt_paving_island", u, 1.5, YAW_FACE_TRACKS, "station_entry_plaza"))

    # 4) East extension plaza pads filling out the wedge lawn up toward x=-70 (v=-21.5)
    for u in (14.0, 30.0, 46.0, 62.0, 78.0):
        candidates.append(("gare_forecourt_paving_island", u, -22.5, YAW_FACE_TRACKS, "east_forecourt_plaza"))

    # 5) Main CarPostal Quai A Bus Bay Canopies (north bays facing +v / active bus lane!)
    for u in (-22.0, -7.0, 8.0, 23.0, 38.0, 53.0, 68.0):
        candidates.append(("gare_bus_bay_canopy", u, -3.5, YAW_FACE_TRACKS, "carpostal_quai_a"))

    # 6) Second CarPostal Quai B Bus Bay Canopies (south island facing -v / active bus lane!)
    for u in (-7.0, 8.0, 23.0, 38.0, 53.0):
        candidates.append(("gare_bus_bay_canopy", u, 9.8, YAW_FACE_NORTH, "carpostal_quai_b"))

    # 7) Active bright-yellow Swiss PostAuto / CarPostal bus fleet parked in central bus lane!
    # Staggered cleanly along v=+1.2 (Quai A bays) and v=+5.2 (Quai B / pass-through lane)
    for u, v, yaw in (
        (-22.0, 1.1, YAW_DRIVE_EAST),
        (-6.0,  1.1, YAW_DRIVE_EAST),
        (10.0,  1.1, YAW_DRIVE_EAST),
        (26.0,  1.1, YAW_DRIVE_EAST),
        (42.0,  1.1, YAW_DRIVE_EAST),
        (58.0,  1.1, YAW_DRIVE_EAST),
        (-14.0, 5.2, YAW_DRIVE_WEST),
        (18.0,  5.2, YAW_DRIVE_WEST),
        (50.0,  5.2, YAW_DRIVE_WEST),
    ):
        candidates.append(("carpostal_swiss_bus", u, v, yaw, "carpostal_fleet"))

    # 8) Illuminated cobalt & yellow SBB/CarPostal departure board gantries at key intersections
    for u, v, yaw in (
        (-52.0, -5.0, YAW_FACE_NORTH),
        (-30.5, -3.5, YAW_FACE_TRACKS),
        (-14.5, -3.5, YAW_FACE_TRACKS),
        (15.5,  -3.5, YAW_FACE_TRACKS),
        (45.5,  -3.5, YAW_FACE_TRACKS),
        (-18.0, 24.5, YAW_FACE_NORTH),
        (28.0,  24.5, YAW_FACE_NORTH),
        (78.0,  -3.5, YAW_FACE_TRACKS),
    ):
        candidates.append(("gare_departure_board_gantry", u, v, yaw, "wayfinding_gantries"))

    # 9) Swiss TAXI stand shelters along the north Avenue de la Gare drop-off curb & west entry
    for u, v, yaw in (
        (-46.0, -19.0, YAW_FACE_NORTH),
        (-24.0, -19.0, YAW_FACE_NORTH),
        (-4.0,  -19.0, YAW_FACE_NORTH),
        (-66.0, 12.0,  YAW_FACE_TRACKS),
        (-44.0, 13.0,  YAW_FACE_TRACKS),
        (76.0,  10.0,  YAW_FACE_NORTH),
    ):
        candidates.append(("gare_taxi_stand_shelter", u, v, yaw, "taxi_rank"))

    # Validate every candidate with strict 9-point checks & zero self-OBB overlaps!
    def obb_overlap(a: dict[str, Any], b: dict[str, Any], margin: float = 0.20) -> bool:
        def corners(it):
            hlx, hlz = EXTENTS[it["asset"]]
            hlx += margin * 0.5
            hlz += margin * 0.5
            yr = math.radians(it["yawDeg"])
            fx, fz = math.sin(yr), math.cos(yr)
            rx, rz = math.cos(yr), -math.sin(yr)
            cx, cz = it["x"], it["z"]
            return [
                (cx + sx * rx + sz * fx, cz + sx * rz + sz * fz)
                for sx, sz in ((-hlx, -hlz), (hlx, -hlz), (hlx, hlz), (-hlx, hlz))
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

    placements: list[dict[str, Any]] = []
    rejects: Counter[str] = Counter()
    min_prior_global = 999.0

    for asset, u, v, yaw, group in candidates:
        wx, wz = uv_to_world(u, v)
        max_d = 0.16 if asset == "carpostal_swiss_bus" else 0.42
        ok, reason, cy, y_off, min_ex = validate_9pt(wx, wz, yaw, asset, max_drop=max_d)
        if not ok:
            rejects[f"{asset}:{reason}"] += 1
            continue
        item = {
            "kit": "props/gare_forecourt",
            "asset": asset,
            "group": group,
            "x": round(wx, 3),
            "y": cy,
            "z": round(wz, 3),
            "grounding": "terrain",
            "yOffset": y_off,
            "yawDeg": yaw,
            "scale": 1.0,
            "alignToSlope": False,
            "cullDistM": 950.0,
            "shadow": True,
        }
        # Self-OBB check (zero overlaps inside pack!)
        if any(obb_overlap(item, prev, margin=0.25) for prev in placements):
            rejects[f"{asset}:self_overlap"] += 1
            continue
        placements.append(item)
        if min_ex < min_prior_global:
            min_prior_global = min_ex

    # Write manifest
    counts = dict(sorted(Counter(p["asset"] for p in placements).items()))
    manifest = {
        "version": 1,
        "zone": "gare_forecourt",
        "bounds": {
            "x": [ZONE_X0, ZONE_X1],
            "z": [ZONE_Z0, ZONE_Z1],
        },
        "station_axis_deg": STATION_AXIS_DEG,
        "notes": (
            "Wave 7-B Place de la Gare CarPostal Bus Terminal & Station Forecourt Pack. "
            "Aligned to Gare de Sion station axis (-13.375 deg). Strict 9-point off-RSTR "
            "terrain grounding (zero straddling), deep -0.45m skirts on all pads/curbs/footings, "
            "zero overlaps vs RCGA, RSTR, RDTK, crossings, trees, water, and all prior curated packs."
        ),
        "count": len(placements),
        "counts": counts,
        "min_prior_manifest_dist_m": round(min_prior_global, 2),
        "total_glb_bytes": total_bytes,
        "placements": placements,
    }
    manifest_path = out_dir / "placements.json"
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    print(f"[GARE PLACEMENTS] Wrote {len(placements)} grounded placements -> {manifest_path}")
    print(f"  Counts: {counts}")
    print(f"  Min distance to ANY prior curated prop/landmark: {min_prior_global:.2f} m (contract >= 3.5 m)")
    print(f"  Total GLB size: {total_bytes:,} bytes ({total_bytes/(1024*1024):.3f} MiB) / 1.600 MiB")
    if rejects:
        print(f"  Rejected candidates: {dict(rejects)}")

    # Render overhead placement verification PNG!
    if preview_dir is not None:
        preview_dir.mkdir(parents=True, exist_ok=True)
        X0, X1 = -280, -50
        Z0, Z1 = 345, 485
        SF = 4
        W, H = (X1 - X0) * SF, (Z1 - Z0) * SF
        img = np.full((H, W, 3), (48, 86, 42), dtype=np.uint8)
        # Draw RSTR road/rail backdrop (2m grid upscaled)
        for wz in range(Z0, Z1, 2):
            for wx in range(X0, X1, 2):
                rs = rstr.sample(wx + 1.0, wz + 1.0)
                if rs is not None:
                    s = int(rs[1])
                    col = {0: (82, 84, 92), 2: (192, 184, 165), 4: (212, 200, 170), 5: (108, 72, 54), 6: (86, 52, 36)}.get(s, (160, 100, 160))
                    px0, pz0 = (wx - X0) * SF, (wz - Z0) * SF
                    img[pz0:pz0 + 2 * SF, px0:px0 + 2 * SF] = col
        # Draw buildings
        for bx0, bx1, bz0, bz1 in bldgs:
            px0, px1 = max(0, int((bx0 - X0) * SF)), min(W, int((bx1 - X0) * SF))
            pz0, pz1 = max(0, int((bz0 - Z0) * SF)), min(H, int((bz1 - Z0) * SF))
            if px1 > px0 and pz1 > pz0:
                img[pz0:pz1, px0:px1] = (158, 62, 58)
        # Draw prior curated props
        for ex, ez, _ in existing_pts:
            if X0 <= ex < X1 and Z0 <= ez < Z1:
                px, pz = int((ex - X0) * SF), int((ez - Z0) * SF)
                img[max(0, pz - 4):min(H, pz + 4), max(0, px - 4):min(W, px + 4)] = (0, 220, 255)
        # Rasterize oriented boxes for all NEW gare_forecourt placements
        COLORS = {
            "gare_forecourt_paving_island": (205, 198, 185),
            "gare_bus_bay_canopy":          (240, 178, 18),
            "carpostal_swiss_bus":          (255, 226, 20),
            "gare_departure_board_gantry":  (28, 104, 240),
            "gare_taxi_stand_shelter":      (70, 168, 255),
        }
        for it in placements:
            hlx, hlz = EXTENTS[it["asset"]]
            yr = math.radians(it["yawDeg"])
            fx, fz = math.sin(yr), math.cos(yr)
            rx, rz = math.cos(yr), -math.sin(yr)
            col = COLORS[it["asset"]]
            # Sample interior grid
            nx = max(2, int(hlx * 2 * SF))
            nz = max(2, int(hlz * 2 * SF))
            for ix in range(nx):
                sx = -hlx + (ix + 0.5) / nx * (2 * hlx)
                for iz in range(nz):
                    sz = -hlz + (iz + 0.5) / nz * (2 * hlz)
                    wx = it["x"] + sx * rx + sz * fx
                    wz = it["z"] + sx * rz + sz * fz
                    px, pz = int((wx - X0) * SF), int((wz - Z0) * SF)
                    if 0 <= px < W and 0 <= pz < H:
                        is_edge = ix == 0 or ix == nx - 1 or iz == 0 or iz == nz - 1
                        img[pz, px] = (20, 22, 26) if is_edge else col
        plan_path = preview_dir / "gare_forecourt_plan.png"
        write_png_u8(plan_path, img)
        print(f"[GARE PLAN] Wrote {plan_path}")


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
