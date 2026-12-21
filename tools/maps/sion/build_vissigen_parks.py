#!/usr/bin/env python3
"""High-craft Blender 5.3.1 generator & grounded placement builder for
Sion's Vissigen & Outer Residential Neighborhoods / Parks (Wave 5-B).

Outputs (strictly inside owned paths):
  - assets/kits/sion/props/vissigen_parks/vissigen_larch_playground_set.glb
  - assets/kits/sion/props/vissigen_parks/vissigen_bus_shelter_sedunois.glb
  - assets/kits/sion/props/vissigen_parks/vissigen_post_kiosk_pad.glb
  - assets/kits/sion/props/vissigen_parks/vissigen_alpine_courtyard_grove.glb
  - assets/kits/sion/props/vissigen_parks/vissigen_courtyard_bench_hedge.glb
  - assets/kits/sion/props/vissigen_parks/vissigen_crosswalk_zone30_beacon.glb
  - assets/kits/sion/props/vissigen_parks/placements.json

Contract:
  - Embedded glTF 2.0 PBR textures (JPEG / PNG only; zero Draco / meshopt / KTX2).
  - Every material doubleSided=false.
  - Total GLB footprint strictly <= 1.6 MiB (1,677,721 bytes).
  - Auto-loaded by client/SionCuratedPropsRenderer.cs (zero C# edits).
  - Non-mirrored front/back signage UVs (never recalc_face_normals on open sign quads;
    back face flips U -> 1 - U so text reads left-to-right from both +Z and -Z).
  - Verified 0 overlaps vs buildings_cga.bin, streets_sion.rstr (asphalt/rail/markings),
    tracks_sion.rdtk (GradedTrack), crossings_sion.json (Ramp), trees_sion.bin,
    ALL prior curated placements, and terrain_surface_mask.png water pixels.

Usage:
  1) Build GLBs + contact sheet + signage UV check + park cluster diorama:
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/build_vissigen_parks.py -- \\
       --preview-dir <scratch/artist-w5-vissigen>

  2) Sample & validate Vissigen placements (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_vissigen_parks.py --place-only \\
       --preview-dir <scratch/artist-w5-vissigen>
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
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "vissigen_parks"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.6 * 1024 * 1024)  # 1,677,721 bytes hard budget

PROP_NAMES = [
    "vissigen_larch_playground_set",
    "vissigen_bus_shelter_sedunois",
    "vissigen_post_kiosk_pad",
    "vissigen_alpine_courtyard_grove",
    "vissigen_courtyard_bench_hedge",
    "vissigen_crosswalk_zone30_beacon",
]

ZONE_X0, ZONE_X1 = 240.0, 820.0
ZONE_Z0, ZONE_Z1 = -240.0, 260.0

# Crisp 5x7 bitmap font (including French accented glyphs for Valais signage)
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

    def draw_text_centered(canvas, text: str, yc: int, scale: int, color: tuple[int, int, int], gap: int = 1) -> None:
        tw = _text_width(text, scale, gap)
        x0 = (canvas.shape[1] - tw) // 2
        _draw_text(canvas, text, x0, yc - (7 * scale) // 2, scale, color, gap)

    def draw_swiss_cross(canvas, cx: int, cy: int, arm: int, color: tuple[int, int, int]) -> None:
        t = max(2, arm // 3)
        canvas[cy - arm:cy + arm + 1, cx - t:cx + t + 1] = color
        canvas[cy - t:cy + t + 1, cx - arm:cx + arm + 1] = color

    def generate_textures(td: pathlib.Path) -> dict[str, dict[str, pathlib.Path]]:
        tex: dict[str, dict[str, pathlib.Path]] = {}
        r = 256

        # 1) Warm Alpine Larch timber (playground & benches)
        n1 = tileable_fbm(r, [(4, 0.5), (8, 0.25), (16, 0.15), (32, 0.1)], 101)
        yy, xx = np.mgrid[0:r, 0:r].astype(np.float32) / r
        grain = 0.5 + 0.5 * np.sin((yy * 28.0 + n1 * 5.2) * math.pi * 2.0)
        plank = np.where(((yy * 4.0) % 1.0) < 0.04, 0.55, 1.0)
        knot = np.clip(1.0 - np.exp(-(((xx - 0.36) * 14.0) ** 2 + ((yy - 0.62) * 28.0) ** 2)) * 0.55, 0.35, 1.0)
        v = np.clip((0.55 + 0.30 * grain + 0.15 * n1) * plank * knot, 0.0, 1.0)
        col = np.stack([0.74 * v + 0.08, 0.49 * v + 0.05, 0.26 * v + 0.03], axis=-1)
        tex["larch"] = {
            "bc": save_jpeg(td, "larch_bc", np.clip(col * 255, 0, 255).astype(np.uint8), 78),
            "nm": save_jpeg(td, "larch_nm", height_to_normal(grain * 0.6 + plank * 0.4, 3.0), 72),
        }

        # 2) Precast Swiss architectural concrete (benches, kerbs, planters)
        nc = tileable_fbm(r, [(4, 0.4), (8, 0.25), (16, 0.2), (32, 0.15)], 202)
        speck = tileable_fbm(r, [(32, 0.5), (64, 0.5)], 203)
        cv = 0.64 + 0.14 * nc + 0.06 * (speck - 0.5)
        ccol = np.stack([cv * 0.99, cv * 0.98, cv * 0.94], axis=-1)
        tex["concrete"] = {
            "bc": save_jpeg(td, "concrete_bc", np.clip(ccol * 255, 0, 255).astype(np.uint8), 76),
            "nm": save_jpeg(td, "concrete_nm", height_to_normal(nc * 0.6 + speck * 0.4, 2.2), 70),
        }

        # 3) Valais granite stone / gneiss pad (post kiosk plinth, refuge kerb)
        ns = tileable_fbm(r, [(4, 0.45), (8, 0.3), (16, 0.15), (32, 0.1)], 303)
        joint_x = np.where(((xx * 3.0) % 1.0) < 0.035, 0.65, 1.0)
        joint_y = np.where(((yy * 3.0 + (np.floor(xx * 3.0) % 2) * 0.5) % 1.0) < 0.035, 0.65, 1.0)
        jv = joint_x * joint_y
        sv = (0.44 + 0.20 * ns) * jv
        scol = np.stack([sv * 0.97, sv * 0.95, sv * 0.93], axis=-1)
        tex["stone"] = {
            "bc": save_jpeg(td, "stone_bc", np.clip(scol * 255, 0, 255).astype(np.uint8), 76),
            "nm": save_jpeg(td, "stone_nm", height_to_normal(ns * 0.5 + jv * 0.5, 4.0), 72),
        }

        # 4) Playground warm bark woodchip mulch
        nm = tileable_fbm(r, [(8, 0.3), (16, 0.35), (32, 0.25), (64, 0.1)], 404)
        chip = tileable_fbm(r, [(16, 0.4), (32, 0.35), (64, 0.25)], 405)
        mv = 0.28 + 0.46 * nm
        mcol = np.stack([mv * 1.15 + 0.08 * chip, mv * 0.72 + 0.05 * chip, mv * 0.38], axis=-1)
        tex["woodchip"] = {
            "bc": save_jpeg(td, "woodchip_bc", np.clip(mcol * 255, 0, 255).astype(np.uint8), 74),
            "nm": save_jpeg(td, "woodchip_nm", height_to_normal(nm * 0.65 + chip * 0.35, 5.5), 72),
        }

        # 5) Linden bark (dark furrowed vertical ridges)
        nb = tileable_fbm(r, [(4, 0.35), (8, 0.3), (16, 0.2), (32, 0.15)], 505)
        furrow = 0.5 + 0.5 * np.sin((xx * 18.0 + nb * 3.8) * math.pi * 2.0)
        bv = 0.24 + 0.30 * furrow * (0.65 + 0.35 * nb)
        bcol = np.stack([bv * 0.96, bv * 0.80, bv * 0.62], axis=-1)
        tex["bark"] = {
            "bc": save_jpeg(td, "bark_bc", np.clip(bcol * 255, 0, 255).astype(np.uint8), 72),
            "nm": save_jpeg(td, "bark_nm", height_to_normal(furrow, 5.8), 70),
        }

        # 6) Linden sunlit olive-emerald leaf canopy texture
        nl = tileable_fbm(r, [(8, 0.35), (16, 0.35), (32, 0.2), (64, 0.1)], 606)
        leaf_d = tileable_fbm(r, [(24, 0.5), (48, 0.5)], 607)
        lv = 0.35 + 0.50 * nl * (0.65 + 0.35 * leaf_d)
        lcol = np.stack([0.24 * lv + 0.08 * leaf_d, 0.52 * lv + 0.12, 0.16 * lv + 0.03], axis=-1)
        tex["linden_leaf"] = {
            "bc": save_jpeg(td, "linden_bc", np.clip(lcol * 255, 0, 255).astype(np.uint8), 74),
            "nm": save_jpeg(td, "linden_nm", height_to_normal(nl * 0.5 + leaf_d * 0.5, 4.8), 70),
        }

        # 7) Cypress deep alpine pine-green foliage
        np_f = tileable_fbm(r, [(8, 0.35), (16, 0.35), (32, 0.3)], 707)
        pv = 0.22 + 0.44 * np_f * (0.7 + 0.3 * leaf_d)
        pcol = np.stack([0.14 * pv + 0.03, 0.38 * pv + 0.06, 0.18 * pv + 0.03], axis=-1)
        tex["cypress_leaf"] = {
            "bc": save_jpeg(td, "cypress_bc", np.clip(pcol * 255, 0, 255).astype(np.uint8), 72),
            "nm": save_jpeg(td, "cypress_nm", height_to_normal(np_f * 0.6 + leaf_d * 0.4, 5.2), 68),
        }

        # 8) Trimmed boxwood hedge micro-leaf texture
        nh = tileable_fbm(r, [(16, 0.4), (32, 0.35), (64, 0.25)], 808)
        hv = 0.28 + 0.52 * nh
        hcol = np.stack([0.22 * hv + 0.05, 0.49 * hv + 0.08, 0.15 * hv + 0.03], axis=-1)
        tex["boxwood"] = {
            "bc": save_jpeg(td, "boxwood_bc", np.clip(hcol * 255, 0, 255).astype(np.uint8), 74),
            "nm": save_jpeg(td, "boxwood_nm", height_to_normal(nh, 5.5), 70),
        }

        # -------------------------------------------------------------------
        # Crisp custom Swiss civic signage canvases (100% pure numpy!)
        # -------------------------------------------------------------------

        # A) BUS SÉDUNOIS header frieze (512x96)
        bw, bh = 512, 96
        bsign = np.full((bh, bw, 3), (248, 200, 14), dtype=np.uint8)  # PostAuto Swiss Yellow
        # Anthracite bottom pinstripe + subtle border
        bsign[bh - 12:, :] = (32, 36, 42)
        bsign[:6, :] = (255, 224, 65)
        # Cobalt BS11 badge pill on left
        bsign[18:bh - 20, 18:116] = (18, 66, 148)
        _draw_text(bsign, "BS11", 30, 32, 3, (255, 255, 255), gap=1)
        # Main bold header
        _draw_text(bsign, "BUS SÉDUNOIS", 136, 26, 4, (22, 24, 28), gap=1)
        # Small red Swiss Post horn / badge accent square on right
        bsign[20:bh - 24, bw - 58:bw - 18] = (205, 32, 32)
        draw_swiss_cross(bsign, bw - 38, 46, 12, (255, 255, 255))
        tex["bus_header"] = {"bc": save_jpeg(td, "bus_header", bsign, 90)}

        # B) Bus shelter timetable / route map vitrine (256x320)
        tw, th = 256, 320
        tt = np.full((th, tw, 3), (244, 246, 248), dtype=np.uint8)
        tt[:44, :] = (248, 200, 14)
        tt[44:50, :] = (18, 66, 148)
        _draw_text(tt, "VISSIGEN", 22, 12, 3, (20, 22, 26), gap=1)
        # Route map schematic box
        tt[66:182, 16:tw - 16] = (224, 236, 242)
        # River stripe
        tt[66:182, 92:110] = (118, 178, 220)
        # Route line + stops
        tt[120:128, 28:226] = (18, 66, 148)
        tt[86:162, 158:166] = (208, 44, 44)
        for sx in (36, 76, 134, 162, 204):
            tt[116:132, sx - 6:sx + 6] = (248, 200, 14)
            tt[119:129, sx - 3:sx + 3] = (20, 22, 26)
        # Timetable rows
        _draw_text(tt, "GARE  06:15 06:30", 20, 198, 2, (28, 32, 38), gap=1)
        _draw_text(tt, "HOP.  06:24 06:39", 20, 226, 2, (28, 32, 38), gap=1)
        _draw_text(tt, "BS11  CHATEAUNEUF", 20, 256, 2, (18, 66, 148), gap=1)
        for ry in (192, 218, 246, 278):
            tt[ry:ry + 2, 16:tw - 16] = (195, 202, 210)
        _draw_text(tt, "CARPOSTAL VALAIS", 28, 290, 2, (95, 98, 102), gap=1)
        tex["bus_timetable"] = {"bc": save_jpeg(td, "bus_timetable", tt, 88)}

        # C) Swiss Post yellow mailbox front graphic (256x320)
        pw, ph = 256, 320
        pm = np.full((ph, pw, 3), (250, 202, 12), dtype=np.uint8)
        # Black/white header band
        pm[18:62, 18:pw - 18] = (255, 255, 255)
        pm[18:22, 18:pw - 18] = (24, 24, 28)
        pm[58:62, 18:pw - 18] = (24, 24, 28)
        # Red Swiss Post badge
        pm[24:56, 24:56] = (212, 28, 28)
        draw_swiss_cross(pm, 40, 40, 10, (255, 255, 255))
        _draw_text(pm, "LA POSTE", 68, 30, 3, (22, 22, 26), gap=1)
        # White pickup schedule card
        pm[110:215, 34:pw - 34] = (252, 252, 250)
        pm[110:114, 34:pw - 34] = (22, 22, 26)
        pm[211:215, 34:pw - 34] = (22, 22, 26)
        _draw_text(pm, "LEVEE / LEERUNG", 46, 126, 2, (200, 30, 30), gap=1)
        _draw_text(pm, "LU-VE  17:30", 48, 156, 2, (24, 24, 28), gap=1)
        _draw_text(pm, "SA     11:00", 48, 182, 2, (24, 24, 28), gap=1)
        # DIE POST footer text
        draw_text_centered(pm, "DIE POST", 260, 3, (24, 24, 28), gap=1)
        draw_text_centered(pm, "1950 SION", 290, 2, (48, 44, 34), gap=1)
        tex["post_mailbox"] = {"bc": save_jpeg(td, "post_mailbox", pm, 90)}

        # D) Green municipal notice board / kiosk graphic (256x320)
        nw, nh = 256, 320
        nbd = np.full((nh, nw, 3), (174, 146, 108), dtype=np.uint8)  # warm corkboard
        cork_n = np.tile(tileable_fbm(256, [(16, 0.5), (32, 0.5)], 909), (2, 1))[:nh, :nw]
        nbd = np.clip(nbd.astype(np.float32) * (0.88 + 0.24 * cork_n[:, :, None]), 0, 255).astype(np.uint8)
        # Dark green top banner
        nbd[:46, :] = (24, 68, 44)
        draw_text_centered(nbd, "COMMUNE DE SION", 16, 2, (248, 244, 226), gap=1)
        draw_text_centered(nbd, "VISSIGEN", 34, 2, (248, 200, 14), gap=1)
        # Pinned Swiss paper notices
        nbd[62:174, 18:136] = (246, 244, 236)
        nbd[68:82, 24:130] = (205, 42, 42)
        _draw_text(nbd, "AVIS", 46, 70, 2, (255, 255, 255), gap=1)
        for ly in range(96, 160, 12):
            nbd[ly:ly + 4, 26:126 - (ly % 19)] = (72, 76, 82)
        nbd[66:158, 150:238] = (246, 232, 164)
        for ly in range(82, 146, 12):
            nbd[ly:ly + 4, 158:228] = (65, 62, 54)
        nbd[188:292, 26:228] = (238, 244, 248)
        nbd[188:208, 26:228] = (28, 92, 62)
        _draw_text(nbd, "PARC VISSIGEN", 42, 192, 2, (255, 255, 255), gap=1)
        # Mini park plan rectangle
        nbd[218:278, 42:136] = (176, 212, 156)
        nbd[242:250, 42:136] = (224, 214, 188)
        nbd[218:278, 86:94] = (224, 214, 188)
        for ly in (224, 240, 256, 270):
            nbd[ly:ly + 4, 148:216] = (75, 82, 92)
        # Pushpins
        for px, py in ((26, 70), (128, 70), (158, 74), (230, 74), (34, 196), (220, 196)):
            nbd[py - 3:py + 3, px - 3:px + 3] = (210, 32, 32)
        tex["notice_board"] = {"bc": save_jpeg(td, "notice_board", nbd, 86)}

        # E) Swiss ZONE 30 regulatory sign (256x256)
        sw = 256
        z30 = np.full((sw, sw, 3), (246, 246, 244), dtype=np.uint8)
        # Crisp black outer regulatory frame
        z30[:8, :] = (28, 30, 34); z30[-8:, :] = (28, 30, 34)
        z30[:, :8] = (28, 30, 34); z30[:, -8:] = (28, 30, 34)
        # ZONE header
        draw_text_centered(z30, "ZONE", 44, 5, (22, 24, 28), gap=1)
        # Anti-aliased red speed-limit ring
        sy, sx = np.mgrid[0:sw, 0:sw].astype(np.float32)
        dist = np.hypot(sx - 128.0, sy - 156.0)
        ring = (dist >= 56.0) & (dist <= 76.0)
        z30[ring] = (208, 28, 28)
        # Bold "30" inside ring
        draw_text_centered(z30, "30", 156, 7, (22, 24, 28), gap=1)
        tex["zone30_sign"] = {"bc": save_jpeg(td, "zone30_sign", z30, 92)}

        # F) Swiss E.12a pedestrian crossing sign (blue square + white triangle + zebra/walker)
        cw = 256
        ped = np.full((cw, cw, 3), (18, 86, 178), dtype=np.uint8)
        ped[:6, :] = (242, 244, 248); ped[-6:, :] = (242, 244, 248)
        ped[:, :6] = (242, 244, 248); ped[:, -6:] = (242, 244, 248)
        # Crisp white equilateral triangle inside blue square
        yy_c, xx_c = np.mgrid[0:cw, 0:cw].astype(np.float32)
        tri = (yy_c >= 36) & (yy_c <= 220) & (np.abs(xx_c - 128.0) <= (yy_c - 36.0) * 0.54)
        ped[tri] = (248, 248, 248)
        # Black zebra stripes
        for zx in (84, 108, 132, 156):
            ped[190:206, zx:zx + 14] = (22, 24, 28)
        # Simple crisp walking pedestrian silhouette
        head = np.hypot(xx_c - 128.0, yy_c - 108.0) <= 10.5
        ped[head] = (22, 24, 28)
        ped[122:162, 121:135] = (22, 24, 28)  # torso
        # Arms & legs (diagonal line masks)
        leg1 = (yy_c >= 156) & (yy_c <= 190) & (np.abs((xx_c - 124.0) + (yy_c - 156.0) * 0.52) < 5.2)
        leg2 = (yy_c >= 156) & (yy_c <= 190) & (np.abs((xx_c - 132.0) - (yy_c - 156.0) * 0.52) < 5.2)
        arm1 = (yy_c >= 124) & (yy_c <= 150) & (np.abs((xx_c - 122.0) + (yy_c - 124.0) * 0.72) < 4.5)
        arm2 = (yy_c >= 124) & (yy_c <= 150) & (np.abs((xx_c - 134.0) - (yy_c - 124.0) * 0.72) < 4.5)
        ped[leg1 | leg2 | arm1 | arm2] = (22, 24, 28)
        tex["ped_sign"] = {"bc": save_jpeg(td, "ped_sign", ped, 92)}

        return tex

    # -----------------------------------------------------------------------
    # Material factory (strictly doubleSided=False -> Backface Culling ON)
    # -----------------------------------------------------------------------

    def make_tex_mat(
        name: str,
        bc_path: pathlib.Path | None = None,
        nm_path: pathlib.Path | None = None,
        base_col: tuple[float, float, float, float] = (0.8, 0.8, 0.8, 1.0),
        metallic: float = 0.0,
        roughness: float = 0.72,
        normal_strength: float = 0.85,
        alpha: float = 1.0,
        emissive: tuple[float, float, float] | None = None,
        emissive_strength: float = 1.0,
    ) -> bpy.types.Material:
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

        if emissive is not None:
            bsdf.inputs["Emission Color"].default_value = (*emissive, 1.0)
            bsdf.inputs["Emission Strength"].default_value = emissive_strength
        return mat

    def build_materials(tex: dict[str, dict[str, pathlib.Path]]) -> dict[str, bpy.types.Material]:
        return {
            "larch": make_tex_mat("VissigenLarch", tex["larch"]["bc"], tex["larch"]["nm"], base_col=(0.82, 0.56, 0.28, 1.0), roughness=0.68, normal_strength=0.95),
            "concrete": make_tex_mat("VissigenConcrete", tex["concrete"]["bc"], tex["concrete"]["nm"], roughness=0.88, normal_strength=0.8),
            "stone": make_tex_mat("VissigenStone", tex["stone"]["bc"], tex["stone"]["nm"], roughness=0.86, normal_strength=0.95),
            "woodchip": make_tex_mat("VissigenWoodchip", tex["woodchip"]["bc"], tex["woodchip"]["nm"], roughness=0.96, normal_strength=1.1),
            "bark": make_tex_mat("VissigenBark", tex["bark"]["bc"], tex["bark"]["nm"], roughness=0.94, normal_strength=1.15),
            "linden_leaf": make_tex_mat("VissigenLindenLeaf", tex["linden_leaf"]["bc"], tex["linden_leaf"]["nm"], roughness=0.80, normal_strength=1.0),
            "cypress_leaf": make_tex_mat("VissigenCypressLeaf", tex["cypress_leaf"]["bc"], tex["cypress_leaf"]["nm"], roughness=0.84, normal_strength=1.0),
            "boxwood": make_tex_mat("VissigenBoxwood", tex["boxwood"]["bc"], tex["boxwood"]["nm"], roughness=0.82, normal_strength=1.0),
            "anthracite": make_tex_mat("VissigenAnthracite", base_col=(0.075, 0.085, 0.10, 1.0), metallic=0.65, roughness=0.38),
            "galv_steel": make_tex_mat("VissigenGalvSteel", base_col=(0.48, 0.51, 0.54, 1.0), metallic=0.82, roughness=0.34),
            "brushed_slide": make_tex_mat("VissigenBrushedSlide", base_col=(0.68, 0.71, 0.74, 1.0), metallic=0.92, roughness=0.22),
            "post_yellow": make_tex_mat("VissigenPostYellow", base_col=(0.98, 0.66, 0.006, 1.0), metallic=0.14, roughness=0.30),
            "kiosk_green": make_tex_mat("VissigenKioskGreen", base_col=(0.032, 0.20, 0.088, 1.0), metallic=0.25, roughness=0.40),
            "kiosk_door": make_tex_mat("VissigenKioskDoor", base_col=(0.055, 0.25, 0.115, 1.0), metallic=0.28, roughness=0.38),
            "accent_red": make_tex_mat("VissigenAccentRed", base_col=(0.66, 0.06, 0.05, 1.0), metallic=0.05, roughness=0.42),
            "rubber_black": make_tex_mat("VissigenRubberBlack", base_col=(0.035, 0.035, 0.038, 1.0), metallic=0.0, roughness=0.84),
            "soil": make_tex_mat("VissigenSoil", base_col=(0.085, 0.055, 0.035, 1.0), metallic=0.0, roughness=0.97),
            "safety_glass": make_tex_mat("window_glass", base_col=(0.56, 0.71, 0.78, 0.34), metallic=0.06, roughness=0.08, alpha=0.34),
            "reflective_white": make_tex_mat("VissigenReflectWhite", base_col=(0.90, 0.91, 0.92, 1.0), metallic=0.1, roughness=0.28),
            "amber_beacon": make_tex_mat("VissigenAmberBeacon", base_col=(1.0, 0.52, 0.04, 1.0), metallic=0.05, roughness=0.18, emissive=(1.0, 0.55, 0.08), emissive_strength=1.4),
            "bus_header": make_tex_mat("VissigenBusHeader", tex["bus_header"]["bc"], roughness=0.36),
            "bus_timetable": make_tex_mat("VissigenBusTimetable", tex["bus_timetable"]["bc"], roughness=0.34),
            "post_mailbox": make_tex_mat("VissigenPostMailbox", tex["post_mailbox"]["bc"], roughness=0.30),
            "notice_board": make_tex_mat("VissigenNoticeBoard", tex["notice_board"]["bc"], roughness=0.72),
            "zone30_sign": make_tex_mat("VissigenZone30Sign", tex["zone30_sign"]["bc"], roughness=0.28),
            "ped_sign": make_tex_mat("VissigenPedSign", tex["ped_sign"]["bc"], roughness=0.28),
        }

    # -----------------------------------------------------------------------
    # Solid geometry builder (Godot Y-up coordinates -> Blender Z-up)
    # -----------------------------------------------------------------------

    class SolidBuilder:
        def __init__(self, name: str, mats: dict[str, bpy.types.Material]):
            self.name = name
            self.mats = mats
            self.bm = bmesh.new()
            self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
            self.mat_idx: dict[str, int] = {}
            self.mat_list: list[bpy.types.Material] = []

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
            res = bmesh.ops.create_cube(self.bm, size=1.0)
            verts = res["verts"]
            for v in verts:
                p = xf @ Vector((v.co.x * sx, v.co.y * sy, v.co.z * sz))
                v.co = g2b(p)
            faces = list({f for v in verts for f in v.link_faces})
            if bevel > 0.0:
                edges = list({e for f in faces for e in f.edges})
                b_res = bmesh.ops.bevel(self.bm, geom=edges, offset=bevel, segments=bevel_segs,
                                        affect="EDGES", clamp_overlap=True)
                faces = [f for f in set(faces) | set(b_res["faces"]) if f.is_valid]
            for f in faces:
                f.material_index = mi
                f.smooth = False
            self._orient_outward(faces)
            self._box_uv(faces, uv_scale)

        def add_cyl(self, r_bot: float, r_top: float, height: float, center: Sequence[float], mat: str,
                    segs: int = 12, rot_deg: Sequence[float] = (0.0, 0.0, 0.0),
                    smooth: bool = True, uv_scale: float = 1.0, cap_ends: bool = True) -> None:
            mi = self._mi(mat)
            xf = make_xf_godot(center, rot_deg)
            res = bmesh.ops.create_cone(
                self.bm, cap_ends=cap_ends, cap_tris=False, segments=segs,
                radius1=r_bot, radius2=r_top, depth=height
            )
            verts = res["verts"]
            for v in verts:
                # Blender cone is Z-up; treat local cone axis as Godot Y-up!
                p = xf @ Vector((v.co.x, v.co.z, v.co.y))
                v.co = g2b(p)
            faces = list({f for v in verts for f in v.link_faces})
            for f in faces:
                f.material_index = mi
                f.smooth = smooth
            self._orient_outward(faces)
            self._box_uv(faces, uv_scale)

        def add_beam(self, p0: Sequence[float], p1: Sequence[float], radius: float, mat: str,
                     segs: int = 8, smooth: bool = True) -> None:
            a = Vector((float(p0[0]), float(p0[1]), float(p0[2])))
            b = Vector((float(p1[0]), float(p1[1]), float(p1[2])))
            d = b - a
            length = d.length
            if length < 1e-4:
                return
            mid = (a + b) * 0.5
            up = Vector((0.0, 1.0, 0.0))
            q = up.rotation_difference(d.normalized())
            xf = Matrix.Translation(mid) @ q.to_matrix().to_4x4()
            mi = self._mi(mat)
            res = bmesh.ops.create_cone(
                self.bm, cap_ends=True, cap_tris=False, segments=segs,
                radius1=radius, radius2=radius * 0.94, depth=length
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
            self._box_uv(faces, 1.5)

        def add_uv_panel(self, width: float, height: float, depth: float, center: Sequence[float],
                         mat_face: str, mat_side: str, rot_deg: Sequence[float] = (0.0, 0.0, 0.0),
                         back_face: bool = True) -> None:
            """Closed thin sign slab with crisp non-mirrored UVs on +Z front and -Z back.
            Never runs recalc_face_normals — flips U on -Z face so text reads left-to-right on both sides!
            """
            mi_f = self._mi(mat_face)
            mi_s = self._mi(mat_side)
            xf = make_xf_godot(center, rot_deg)
            hw, hh, hd = width * 0.5, height * 0.5, depth * 0.5
            # Front (+Z) and Back (-Z) corners in local Godot coords
            vf = [self.bm.verts.new(g2b(xf @ Vector(c))) for c in [(-hw, -hh, hd), (hw, -hh, hd), (hw, hh, hd), (-hw, hh, hd)]]
            vb = [self.bm.verts.new(g2b(xf @ Vector(c))) for c in [(-hw, -hh, -hd), (hw, -hh, -hd), (hw, hh, -hd), (-hw, hh, -hd)]]
            f_front = self.bm.faces.new([vf[0], vf[1], vf[2], vf[3]])
            f_front.material_index = mi_f
            f_back = self.bm.faces.new([vb[1], vb[0], vb[3], vb[2]])
            f_back.material_index = mi_f if back_face else mi_s
            side_faces = []
            for i in range(4):
                j = (i + 1) % 4
                sf = self.bm.faces.new([vb[i], vb[j], vf[j], vf[i]])
                sf.material_index = mi_s
                side_faces.append(sf)
            # Orient outward relative to slab center
            self._orient_outward([f_front, f_back] + side_faces)
            uv_l = self.uv_layer
            for f, is_back in ((f_front, False), (f_back, True)):
                coords = [xf.inverted() @ Vector((l.vert.co.x, l.vert.co.z, -l.vert.co.y)) for l in f.loops]
                for l, c in zip(f.loops, coords):
                    u = (c.x + hw) / max(width, 1e-4)
                    if is_back:
                        u = 1.0 - u
                    v = (c.y + hh) / max(height, 1e-4)
                    l[uv_l].uv = (u, v)
            self._box_uv(side_faces, 2.0)

        def add_sculpted_foliage_lobe(self, radii: Sequence[float], center: Sequence[float], mat: str,
                                      seed: int, subdiv: int = 2, amp: float = 0.24, twist: float = 0.25,
                                      flatten_bottom: float = 0.35, uv_scale: float = 0.55) -> None:
            """Organic multi-lobed sculpted tree crown cluster (zero smooth spheres!)."""
            mi = self._mi(mat)
            rng = random.Random(seed)
            ph1, ph2, ph3 = rng.uniform(0, 6.28), rng.uniform(0, 6.28), rng.uniform(0, 6.28)
            res = bmesh.ops.create_icosphere(self.bm, subdivisions=subdiv, radius=1.0)
            verts = res["verts"]
            cx, cy, cz = float(center[0]), float(center[1]), float(center[2])
            rx, ry, rz = float(radii[0]), float(radii[1]), float(radii[2])
            for v in verts:
                p = v.co.copy()
                # Multi-frequency directional ridge displacement
                n = (
                    0.50 * math.sin(p.x * 3.1 + ph1) * math.cos(p.z * 2.7 + ph2)
                    + 0.30 * math.sin(p.y * 4.3 + ph3 + p.x * 1.9)
                    + 0.20 * math.cos(p.z * 5.2 - p.x * 3.4 + ph1)
                )
                s = 1.0 + amp * n
                gx, gy, gz = p.x * s, p.z * s, -p.y * s  # Blender->Godot local
                if gy < 0.0:
                    gy *= (1.0 - flatten_bottom)
                ang = twist * gy
                ca, sa = math.cos(ang), math.sin(ang)
                tx, tz = gx * ca - gz * sa, gx * sa + gz * ca
                v.co = g2b(Vector((cx + tx * rx, cy + gy * ry, cz + tz * rz)))
            faces = list({f for v in verts for f in v.link_faces})
            for f in faces:
                f.material_index = mi
                f.smooth = False  # crisp sculpted painterly alpine foliage facets
            self._orient_outward(faces)
            self._box_uv(faces, uv_scale)

        def finalize(self) -> bpy.types.Object:
            mesh = bpy.data.meshes.new(self.name)
            self.bm.to_mesh(mesh)
            self.bm.free()
            for m in self.mat_list:
                mesh.materials.append(m)
            obj = bpy.data.objects.new(self.name, mesh)
            bpy.context.scene.collection.objects.link(obj)
            return obj

    # -----------------------------------------------------------------------
    # 6 High-Craft Swiss Neighborhood & Park Props (Godot Y-up, origin at Y=0)
    # -----------------------------------------------------------------------

    def build_playground_set_clean(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        sb = SolidBuilder("vissigen_larch_playground_set", mats)
        # 1) Woodchip-filled precast concrete kerbed pad (5.8 x 4.4 m, top +0.12m, kerb +0.16m, skirted -0.45m!)
        sb.add_box((5.60, 0.57, 4.20), (0.0, -0.165, 0.0), "woodchip", uv_scale=0.65)
        sb.add_box((5.88, 0.61, 0.16), (0.0, -0.145, 2.18), "concrete", bevel=0.025, uv_scale=0.5)
        sb.add_box((5.88, 0.61, 0.16), (0.0, -0.145, -2.18), "concrete", bevel=0.025, uv_scale=0.5)
        sb.add_box((0.16, 0.61, 4.22), (-2.86, -0.145, 0.0), "concrete", bevel=0.025, uv_scale=0.5)
        sb.add_box((0.16, 0.61, 4.22), (2.86, -0.145, 0.0), "concrete", bevel=0.025, uv_scale=0.5)

        # 2) Elevated Larch Climbing Tower (back-left: X=-1.35, Z=-0.75, seated on Y=+0.12m pad)
        dy_pad = 0.08
        tx, tz = -1.35, -0.75
        hw = 0.72
        for sx in (-1.0, 1.0):
            for sz in (-1.0, 1.0):
                px, pz = tx + sx * hw, tz + sz * hw
                sb.add_box((0.16, 0.14, 0.16), (px, 0.08 + dy_pad, pz), "galv_steel", bevel=0.01)
                sb.add_box((0.12, 2.74, 0.12), (px, 1.49 + dy_pad, pz), "larch", bevel=0.015, uv_scale=0.8)
        # Deck + slats
        sb.add_box((1.56, 0.10, 1.56), (tx, 1.38 + dy_pad, tz), "larch", bevel=0.01, uv_scale=0.7)
        for j in range(7):
            sb.add_box((1.48, 0.035, 0.17), (tx, 1.45 + dy_pad, tz - 0.60 + j * 0.20), "larch", bevel=0.006, uv_scale=0.9)
        # Guardrails (back -Z, left -X) + vertical safety slats
        for ry in (1.72, 1.98, 2.24):
            sb.add_box((1.44, 0.09, 0.04), (tx, ry + dy_pad, tz - hw), "larch", bevel=0.005)
            sb.add_box((0.04, 0.09, 1.44), (tx - hw, ry + dy_pad, tz), "larch", bevel=0.005)
        for i in range(5):
            sb.add_box((0.10, 0.72, 0.03), (tx - 0.50 + i * 0.25, 1.84 + dy_pad, tz - hw - 0.03), "larch", bevel=0.005)
            sb.add_box((0.03, 0.72, 0.10), (tx - hw - 0.03, 1.84 + dy_pad, tz - 0.50 + i * 0.25), "larch", bevel=0.005)
        # Swiss red accent panel under deck rail
        sb.add_box((0.46, 0.34, 0.05), (tx + 0.38, 1.96 + dy_pad, tz + hw + 0.01), "accent_red", bevel=0.01)
        # Pitched Alpine gable canopy roof
        sb.add_box((1.96, 0.08, 1.18), (tx, 2.98 + dy_pad, tz + 0.44), "larch", rot_deg=(28.0, 0.0, 0.0), bevel=0.012, uv_scale=0.6)
        sb.add_box((1.96, 0.08, 1.18), (tx, 2.98 + dy_pad, tz - 0.44), "larch", rot_deg=(-28.0, 0.0, 0.0), bevel=0.012, uv_scale=0.6)
        sb.add_box((2.04, 0.09, 0.14), (tx, 3.27 + dy_pad, tz), "accent_red", bevel=0.015)

        # 3) Sloped climbing ramp/ladder on -X front/left side (clear of slide!)
        sb.add_beam((tx - 0.78, 0.04 + dy_pad, tz + 0.36), (tx - 0.78, 1.44 + dy_pad, tz + 0.36), 0.04, "larch", segs=8)
        sb.add_beam((tx - 0.78, 0.04 + dy_pad, tz - 0.18), (tx - 0.78, 1.44 + dy_pad, tz - 0.18), 0.04, "larch", segs=8)
        for k in range(5):
            ly = 0.24 + k * 0.26 + dy_pad
            sb.add_beam((tx - 0.78, ly, tz - 0.18), (tx - 0.78, ly, tz + 0.36), 0.024, "galv_steel", segs=8)

        # 4) Brushed stainless-steel slide descending toward +Z well inside pad (Z=-0.02..+1.82!)
        sb.add_box((0.56, 0.06, 2.08), (tx, 0.78 + dy_pad, tz + 1.56), "brushed_slide", rot_deg=(35.0, 0.0, 0.0), bevel=0.01)
        for sgn in (-1.0, 1.0):
            sb.add_box((0.055, 0.18, 2.10), (tx + sgn * 0.28, 0.85 + dy_pad, tz + 1.56), "brushed_slide", rot_deg=(35.0, 0.0, 0.0), bevel=0.012)
        sb.add_box((0.68, 0.11, 0.22), (tx, 1.44 + dy_pad, tz + 0.76), "accent_red", bevel=0.015)
        sb.add_box((0.58, 0.14, 0.42), (tx, 0.11 + dy_pad, tz + 2.48), "brushed_slide", bevel=0.02)
        sb.add_cyl(0.035, 0.035, 0.18, (tx, 0.06 + dy_pad, tz + 2.54), "galv_steel", segs=8)

        # 5) Twin Swing A-frame bay extending along +X (X=-0.55..+2.35)
        top_y = 2.44 + dy_pad
        sw_z = tz + 0.10
        sb.add_beam((tx + hw, top_y, sw_z), (2.35, top_y, sw_z), 0.068, "larch", segs=10)
        sb.add_box((0.18, 0.18, 0.18), (tx + hw, top_y, sw_z), "galv_steel", bevel=0.01)
        sb.add_box((0.20, 0.18, 0.22), (2.35, top_y, sw_z), "galv_steel", bevel=0.01)
        for leg_z in (sw_z - 1.05, sw_z + 1.05):
            sb.add_beam((2.38, 0.04 + dy_pad, leg_z), (2.35, top_y, sw_z), 0.058, "larch", segs=8)
            sb.add_box((0.15, 0.12, 0.15), (2.38, 0.06 + dy_pad, leg_z), "galv_steel", bevel=0.01)
        sb.add_beam((2.37, 0.90 + dy_pad, sw_z - 0.68), (2.37, 0.90 + dy_pad, sw_z + 0.68), 0.038, "larch", segs=8)
        for sx_c, seat_mat in ((0.42, "accent_red"), (1.42, "post_yellow")):
            for sgn in (-0.23, 0.23):
                sb.add_cyl(0.025, 0.025, 0.10, (sx_c + sgn, top_y - 0.08, sw_z), "galv_steel", segs=8)
                sb.add_beam((sx_c + sgn, 0.56 + dy_pad, sw_z), (sx_c + sgn, top_y - 0.10, sw_z), 0.012, "galv_steel", segs=6)
            sb.add_box((0.48, 0.055, 0.22), (sx_c, 0.55 + dy_pad, sw_z), seat_mat, bevel=0.015)

        # 6) Playful Swiss timber stepping bollards & yellow balance box in front-right
        for bx, bz, bh in ((0.55, 1.38, 0.26), (1.12, 1.54, 0.36), (1.68, 1.34, 0.30)):
            sb.add_cyl(0.14, 0.13, bh, (bx, bh * 0.5 + 0.10, bz), "larch", segs=10)
            sb.add_cyl(0.142, 0.142, 0.04, (bx, bh + 0.11, bz), "post_yellow" if bh > 0.32 else "accent_red", segs=10)
        return sb.finalize()

    def build_bus_shelter(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        sb = SolidBuilder("vissigen_bus_shelter_sedunois", mats)
        # Concrete kerb apron base (4.5 x 1.95 m, top +0.06m, skirted -0.45m so never floats!)
        sb.add_box((4.52, 0.51, 1.96), (0.0, -0.195, 0.0), "concrete", bevel=0.02, uv_scale=0.5)

        # 4 Anthracite structural rear uprights along Z = -0.78
        for px in (-1.92, -0.64, 0.64, 1.92):
            sb.add_box((0.10, 2.52, 0.10), (px, 1.28, -0.78), "anthracite", bevel=0.01)
            sb.add_box((0.18, 0.08, 0.18), (px, 0.06, -0.78), "galv_steel", bevel=0.01)
            # Cantilevered roof arm extending forward to Z = +0.86
            sb.add_box((0.08, 0.10, 1.72), (px, 2.48, 0.04), "anthracite", rot_deg=(4.0, 0.0, 0.0), bevel=0.008)

        # Front corner slim side-panel stanchions
        for sx in (-1.92, 1.92):
            sb.add_box((0.08, 2.44, 0.08), (sx, 1.24, 0.66), "anthracite", bevel=0.008)

        # Slanted modern aluminum roof deck + rain gutter lip
        sb.add_box((4.36, 0.09, 1.92), (0.0, 2.58, 0.06), "anthracite", rot_deg=(4.0, 0.0, 0.0), bevel=0.015)
        sb.add_box((4.38, 0.07, 0.08), (0.0, 2.50, 0.98), "galv_steel", bevel=0.008)
        # Signature PostAuto Swiss Yellow top fascia header ("BUS SÉDUNOIS") front & back (non-mirrored!)
        sb.add_box((4.38, 0.34, 0.10), (0.0, 2.66, 0.94), "post_yellow", bevel=0.012)
        sb.add_uv_panel(3.10, 0.30, 0.04, (0.0, 2.66, 0.996), "bus_header", "anthracite", back_face=False)
        sb.add_uv_panel(3.10, 0.30, 0.04, (0.0, 2.66, 0.884), "bus_header", "anthracite", back_face=True)

        # Thin solid clear safety glass rear & side panels (alpha=0.28, doubleSided=False!)
        for bx in (-1.28, 0.0):
            sb.add_box((1.16, 2.02, 0.024), (bx, 1.26, -0.78), "safety_glass")
        for sx in (-1.92, 1.92):
            sb.add_box((0.024, 2.02, 1.32), (sx, 1.26, -0.06), "safety_glass")
        # Aluminum horizontal safety manifestation band across glass
        for bx in (-1.28, 0.0):
            sb.add_box((1.16, 0.06, 0.032), (bx, 1.05, -0.78), "galv_steel")
        for sx in (-1.92, 1.92):
            sb.add_box((0.032, 0.06, 1.32), (sx, 1.05, -0.06), "galv_steel")

        # Illuminated timetable & route-map vitrine box on right rear bay (X=+1.28)
        sb.add_box((1.16, 1.78, 0.14), (1.28, 1.34, -0.76), "anthracite", bevel=0.015)
        sb.add_uv_panel(1.02, 1.36, 0.04, (1.28, 1.34, -0.68), "bus_timetable", "anthracite", back_face=False)
        sb.add_uv_panel(1.02, 1.36, 0.04, (1.28, 1.34, -0.84), "bus_timetable", "anthracite", back_face=True)
        # Yellow top cap bar over timetable
        sb.add_box((1.18, 0.07, 0.16), (1.28, 2.24, -0.76), "post_yellow", bevel=0.008)

        # Warm larch slatted bench cantilevered off anthracite brackets (center-left bays)
        for bx in (-1.52, -0.64, 0.24):
            sb.add_box((0.06, 0.44, 0.44), (bx, 0.24, -0.44), "anthracite", bevel=0.008)
        for s_i in range(4):
            sb.add_box((2.18, 0.045, 0.095), (-0.64, 0.48, -0.58 + s_i * 0.115), "larch", bevel=0.008, uv_scale=0.8)
        # Tilted backrest slat
        sb.add_box((2.18, 0.18, 0.042), (-0.64, 0.78, -0.64), "larch", rot_deg=(-12.0, 0.0, 0.0), bevel=0.008, uv_scale=0.8)

        # Signature yellow cylindrical Swiss litter bin mounted beside right stanchion
        sb.add_cyl(0.16, 0.17, 0.56, (1.92, 0.56, 0.42), "post_yellow", segs=12)
        sb.add_cyl(0.17, 0.17, 0.07, (1.92, 0.87, 0.42), "anthracite", segs=12)
        return sb.finalize()

    def build_post_kiosk_pad(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        sb = SolidBuilder("vissigen_post_kiosk_pad", mats)
        # 1) Chamfered Valais granite/gneiss stone plinth (2.65 x 1.25 m, top +0.12m, skirted -0.45m!)
        sb.add_box((2.65, 0.57, 1.25), (0.0, -0.165, 0.0), "stone", bevel=0.03, uv_scale=0.7)
        dy_p = 0.06

        # 2) Classic bright-yellow Swiss Post Vetica-style freestanding mailbox (X=-0.78)
        mx = -0.78
        sb.add_box((0.40, 0.14, 0.34), (mx, 0.12 + dy_p, 0.0), "anthracite", bevel=0.015)  # kick-base
        sb.add_box((0.46, 1.06, 0.38), (mx, 0.71 + dy_p, 0.0), "post_yellow", bevel=0.055, bevel_segs=2)  # rounded monolith
        # Sloped rain hood crown
        sb.add_box((0.48, 0.10, 0.44), (mx, 1.25 + dy_p, 0.02), "post_yellow", rot_deg=(8.0, 0.0, 0.0), bevel=0.025)
        # Recessed dark C4/B4 envelope mail slot mouth + red trim bar
        sb.add_box((0.34, 0.065, 0.06), (mx, 0.99 + dy_p, 0.185), "rubber_black")
        sb.add_box((0.38, 0.025, 0.06), (mx, 1.04 + dy_p, 0.195), "accent_red")
        # Front & back crisp printed "LA POSTE / DIE POST" graphic panels (non-mirrored, proud of bevel!)
        sb.add_uv_panel(0.36, 0.48, 0.02, (mx, 0.62 + dy_p, 0.198), "post_mailbox", "post_yellow", back_face=False)
        sb.add_uv_panel(0.36, 0.48, 0.02, (mx, 0.62 + dy_p, -0.198), "post_mailbox", "post_yellow", back_face=True)

        # 3) Forest-green Swiss municipal parcel & notice kiosk (X=+0.45)
        for px in (-0.28, 0.68):
            sb.add_box((0.08, 1.98, 0.10), (px, 1.04 + dy_p, 0.0), "kiosk_green", bevel=0.01)
            sb.add_box((0.14, 0.06, 0.18), (px, 0.08 + dy_p, 0.0), "galv_steel", bevel=0.01)
        # Main framed bulletin cabinet
        sb.add_box((0.92, 1.28, 0.16), (0.20, 1.24 + dy_p, 0.0), "kiosk_green", bevel=0.015)
        # Front & back crisp Swiss notice board graphic (non-mirrored!)
        sb.add_uv_panel(0.80, 1.12, 0.03, (0.20, 1.24 + dy_p, 0.088), "notice_board", "kiosk_green", back_face=False)
        sb.add_uv_panel(0.80, 1.12, 0.03, (0.20, 1.24 + dy_p, -0.088), "notice_board", "kiosk_green", back_face=True)
        # Mini parcel locker cabinet attached on right (+0.96)
        sb.add_box((0.46, 1.38, 0.42), (0.96, 0.74 + dy_p, 0.0), "kiosk_green", bevel=0.02)
        for dy in (0.34, 0.70, 1.06):
            sb.add_box((0.38, 0.28, 0.02), (0.96, dy + dy_p, 0.212), "kiosk_door", bevel=0.004)
            sb.add_box((0.03, 0.08, 0.02), (1.10, dy + dy_p, 0.224), "galv_steel")
        # Yellow keypad panel accent
        sb.add_box((0.12, 0.14, 0.02), (0.96, 1.26 + dy_p, 0.218), "post_yellow", bevel=0.005)
        # Continuous overhanging zinc/anthracite drip roof spanning vitrine + parcel locker
        sb.add_box((1.68, 0.08, 0.62), (0.48, 2.04 + dy_p, 0.0), "anthracite", rot_deg=(6.0, 0.0, 0.0), bevel=0.015)
        return sb.finalize()

    def build_alpine_courtyard_grove(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        sb = SolidBuilder("vissigen_alpine_courtyard_grove", mats)
        # 1) Low granite-cobble curb ring around soil/mulch bed (3.2 x 2.3 m, skirted -0.42m!)
        sb.add_cyl(1.42, 1.48, 0.48, (-0.15, -0.18, 0.0), "soil", segs=14, smooth=False, uv_scale=0.6)
        for i in range(14):
            a = (i / 14.0) * math.tau
            sb.add_box((0.64, 0.52, 0.18), (-0.15 + math.cos(a) * 1.46, -0.16, math.sin(a) * 1.46),
                       "stone", rot_deg=(0.0, -math.degrees(a) + 90.0, 0.0), bevel=0.02, uv_scale=0.7)
        # Flat stepping stone at front edge
        sb.add_box((0.52, 0.08, 0.38), (0.32, 0.05, 0.92), "stone", rot_deg=(0.0, 14.0, 0.0), bevel=0.02)

        # 2) Sculpted Alpine Linden (Tilia) tree (~6.9m tall, X=-0.42, Z=0.08)
        lx, lz = -0.42, 0.08
        # Buttressed trunk flare
        sb.add_cyl(0.32, 0.20, 0.95, (lx, 0.42, lz), "bark", segs=9, smooth=False, uv_scale=0.7)
        sb.add_cyl(0.20, 0.14, 2.05, (lx + 0.04, 1.85, lz - 0.03), "bark", segs=8, rot_deg=(2.0, 0.0, -2.0), smooth=False, uv_scale=0.7)
        # 3 forked main boughs reaching into asymmetric crown lobes
        sb.add_beam((lx + 0.04, 2.55, lz - 0.02), (lx - 0.72, 4.15, lz + 0.38), 0.10, "bark", segs=7, smooth=False)
        sb.add_beam((lx + 0.04, 2.65, lz - 0.02), (lx + 0.65, 4.35, lz - 0.32), 0.09, "bark", segs=7, smooth=False)
        sb.add_beam((lx + 0.04, 2.75, lz - 0.02), (lx + 0.08, 4.78, lz + 0.18), 0.095, "bark", segs=7, smooth=False)
        # Multi-tier sculpted faceted leaf crown (ZERO smooth spheres!)
        crown_lobes = [
            ((1.30, 0.96, 1.16), (lx - 0.04, 4.38, lz + 0.04), 11, 2),
            ((0.98, 0.78, 0.92), (lx - 0.90, 4.10, lz + 0.42), 22, 2),
            ((0.94, 0.74, 0.88), (lx + 0.76, 4.30, lz - 0.34), 33, 2),
            ((0.82, 0.72, 0.80), (lx + 0.10, 5.42, lz + 0.08), 44, 2),
            ((0.78, 0.62, 0.74), (lx - 0.34, 3.60, lz - 0.68), 55, 1),
            ((0.74, 0.58, 0.70), (lx + 0.48, 3.68, lz + 0.64), 66, 1),
            ((0.72, 0.56, 0.66), (lx + 0.06, 3.58, lz + 0.02), 77, 1),
        ]
        for rad, pos, seed, sdiv in crown_lobes:
            sb.add_sculpted_foliage_lobe(rad, pos, "linden_leaf", seed=seed, subdiv=sdiv, amp=0.28, twist=0.35, flatten_bottom=0.40)

        # 3) Slender Swiss residential cypress (~6.1m tall, X=+0.92, Z=-0.28)
        cx, cz = 0.92, -0.28
        sb.add_cyl(0.14, 0.06, 2.65, (cx, 1.25, cz), "bark", segs=7, smooth=False, uv_scale=0.8)
        # 5 stacked organically sculpted irregular tapering foliage tiers
        cyp_tiers = [
            ((0.62, 0.96, 0.60), (cx, 1.85, cz), 101),
            ((0.56, 0.92, 0.54), (cx + 0.02, 2.76, cz - 0.02), 102),
            ((0.46, 0.88, 0.45), (cx - 0.02, 3.66, cz + 0.02), 103),
            ((0.35, 0.82, 0.34), (cx + 0.01, 4.52, cz - 0.01), 104),
            ((0.23, 0.72, 0.22), (cx, 5.34, cz), 105),
        ]
        for rad, pos, seed in cyp_tiers:
            sb.add_sculpted_foliage_lobe(rad, pos, "cypress_leaf", seed=seed, subdiv=2, amp=0.26, twist=0.65, flatten_bottom=0.30, uv_scale=0.8)

        # 4) Low ornamental courtyard shrub tucked at base
        sb.add_sculpted_foliage_lobe((0.48, 0.34, 0.44), (-0.98, 0.28, 0.58), "boxwood", seed=201, subdiv=1, amp=0.24, flatten_bottom=0.45)
        return sb.finalize()

    def build_courtyard_bench_hedge(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        sb = SolidBuilder("vissigen_courtyard_bench_hedge", mats)
        # 1) Precast concrete architectural bench (X=-0.82, length 1.92m)
        bx = -0.82
        for lx in (bx - 0.76, bx + 0.76):
            # Skirted concrete leg plinths (-0.42m below Y=0)
            sb.add_box((0.18, 0.84, 0.54), (lx, 0.0, 0.0), "concrete", bevel=0.018, uv_scale=0.7)
        # Galvanized steel seat & backrest support ribs
        for lx in (bx - 0.76, bx, bx + 0.76):
            sb.add_box((0.045, 0.06, 0.52), (lx, 0.43, 0.02), "galv_steel")
            sb.add_box((0.045, 0.42, 0.045), (lx, 0.64, -0.22), "galv_steel", rot_deg=(-14.0, 0.0, 0.0))
        # 4 honey-larch seat slats
        for i in range(4):
            sb.add_box((1.92, 0.046, 0.105), (bx, 0.468, -0.13 + i * 0.12), "larch", bevel=0.008, uv_scale=0.8)
        # 2 tilted backrest slats
        for i in range(2):
            sb.add_box((1.92, 0.125, 0.042), (bx, 0.66 + i * 0.155, -0.20 - i * 0.036),
                       "larch", rot_deg=(-14.0, 0.0, 0.0), bevel=0.008, uv_scale=0.8)
        # Slim side armrests
        for lx in (bx - 0.90, bx + 0.90):
            sb.add_box((0.045, 0.04, 0.36), (lx, 0.64, 0.02), "anthracite", bevel=0.006)
            sb.add_box((0.045, 0.20, 0.045), (lx, 0.54, 0.16), "anthracite")

        # 2) Precast concrete trough planter (X=+1.06, 1.56 x 0.76 x 0.54 m, skirted -0.42m!)
        px = 1.06
        sb.add_box((1.56, 0.42, 0.76), (px, -0.21, 0.0), "concrete", bevel=0.015, uv_scale=0.6)  # skirted base reveal
        sb.add_box((1.62, 0.48, 0.80), (px, 0.24, 0.0), "concrete", bevel=0.022, uv_scale=0.6)
        sb.add_box((1.42, 0.08, 0.60), (px, 0.46, 0.0), "soil", uv_scale=0.9)
        # Organic multi-lobed trimmed Swiss boxwood hedge (NOT a smooth box!)
        for j, ox in enumerate((-0.44, 0.0, 0.44)):
            sb.add_sculpted_foliage_lobe(
                (0.36, 0.34, 0.31), (px + ox, 0.69 + (j % 2) * 0.03, 0.0),
                "boxwood", seed=300 + j * 17, subdiv=2, amp=0.16, twist=0.12, flatten_bottom=0.50, uv_scale=1.1
            )
        return sb.finalize()

    def build_crosswalk_zone30_beacon(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        sb = SolidBuilder("vissigen_crosswalk_zone30_beacon", mats)
        # 1) Low tactile Valais granite refuge island kerb pad (1.35 x 0.86 m, top +0.10m, skirted -0.45m!)
        sb.add_box((1.35, 0.55, 0.86), (0.0, -0.175, 0.0), "stone", bevel=0.035, uv_scale=0.7)
        # Small white curb reflector nose bar on front
        sb.add_box((0.86, 0.045, 0.06), (0.0, 0.105, 0.38), "reflective_white", bevel=0.008)

        # 2) Tapered black-and-white striped Swiss flexible safety bollard (X=-0.38)
        bx = -0.38
        sb.add_cyl(0.088, 0.072, 0.96, (bx, 0.54, 0.0), "rubber_black", segs=12)
        for ry in (0.48, 0.72, 0.90):
            sb.add_cyl(0.083, 0.080, 0.075, (bx, ry, 0.0), "reflective_white", segs=12)
        sb.add_cyl(0.072, 0.038, 0.06, (bx, 1.05, 0.0), "post_yellow", segs=12)

        # 3) Galvanized steel signpost pole (X=+0.26, height 2.86m)
        sx = 0.26
        sb.add_cyl(0.095, 0.095, 0.07, (sx, 0.11, 0.0), "anthracite", segs=10)
        sb.add_cyl(0.042, 0.040, 2.84, (sx, 1.50, 0.0), "galv_steel", segs=12)

        # 4) Square blue Swiss pedestrian crossing sign (E.12a) at Y=1.72m (both sides unobstructed!)
        sb.add_uv_panel(0.56, 0.56, 0.032, (sx, 1.72, 0.058), "ped_sign", "galv_steel", back_face=False)
        sb.add_uv_panel(0.56, 0.56, 0.032, (sx, 1.72, -0.058), "ped_sign", "galv_steel", back_face=True)
        # 5) Rectangular white Swiss ZONE 30 regulatory sign at Y=2.42m (both sides unobstructed!)
        sb.add_uv_panel(0.58, 0.68, 0.032, (sx, 2.42, 0.058), "zone30_sign", "galv_steel", back_face=False)
        sb.add_uv_panel(0.58, 0.68, 0.032, (sx, 2.42, -0.058), "zone30_sign", "galv_steel", back_face=True)

        # 6) Dual glowing amber crosswalk beacon housing perched atop pole (Y=2.92m)
        sb.add_box((0.28, 0.18, 0.22), (sx, 2.94, 0.02), "anthracite", bevel=0.02)
        # Front & rear glowing amber lenses + sun visors
        for sgn in (-1.0, 1.0):
            sb.add_cyl(0.065, 0.065, 0.04, (sx, 2.94, 0.02 + sgn * 0.11), "amber_beacon",
                       segs=12, rot_deg=(90.0, 0.0, 0.0))
            sb.add_box((0.17, 0.02, 0.09), (sx, 3.01, 0.02 + sgn * 0.15), "anthracite", bevel=0.004)
        return sb.finalize()

    # -----------------------------------------------------------------------
    # GLB export + strict contract check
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
    with tempfile.TemporaryDirectory(prefix="vissigen_tex_") as td:
        tex = generate_textures(pathlib.Path(td))
        mats = build_materials(tex)
        builders = [
            build_playground_set_clean,
            build_bus_shelter,
            build_post_kiosk_pad,
            build_alpine_courtyard_grove,
            build_courtyard_bench_hedge,
            build_crosswalk_zone30_beacon,
        ]
        for fn, pname in zip(builders, PROP_NAMES):
            obj = fn(mats)
            info = export_glb_verified(obj, out_dir / f"{pname}.glb")
            results.append(info)
            bpy.data.objects.remove(obj, do_unlink=True)

    total_bytes = sum(r["bytes"] for r in results)
    print(f"[VISSIGEN BUILD] Exported {len(results)} GLBs:")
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
        world = bpy.data.worlds.new("VissigenWorld")
        sc.world = world
        world.use_nodes = True
        bg = world.node_tree.nodes.get("Background")
        if bg:
            bg.inputs["Color"].default_value = sky_col
            bg.inputs["Strength"].default_value = 0.95
        sun = bpy.data.lights.new("Sun", type="SUN")
        sun.energy = sun_energy
        sun.color = (1.0, 0.95, 0.84)
        sun.angle = math.radians(1.5)
        sun_o = bpy.data.objects.new("Sun", sun)
        sun_o.rotation_euler = (math.radians(46), math.radians(12), math.radians(-38))
        sc.collection.objects.link(sun_o)
        fill = bpy.data.lights.new("Fill", type="AREA")
        fill.energy = 90.0
        fill.color = (0.74, 0.86, 1.0)
        fill.size = 10.0
        fill_o = bpy.data.objects.new("Fill", fill)
        fill_o.location = (-6.0, 6.0, 6.0)
        fill_o.rotation_euler = (math.radians(52), 0.0, math.radians(-140))
        sc.collection.objects.link(fill_o)

    def aim(cam, loc: Vector, tgt: Vector, lens: float = 38.0):
        cam.location = loc
        cam.rotation_euler = (tgt - loc).normalized().to_track_quat("-Z", "Y").to_euler()
        cam.data.lens = lens

    def add_ground(sc, color=(0.28, 0.36, 0.22, 1.0), size=44.0):
        bpy.ops.mesh.primitive_plane_add(size=size, location=(0.0, 0.0, 0.0))
        g = bpy.context.active_object
        gm = bpy.data.materials.new("Ground")
        gm.use_nodes = True
        bsdf = gm.node_tree.nodes.get("Principled BSDF")
        bsdf.inputs["Base Color"].default_value = color
        bsdf.inputs["Roughness"].default_value = 0.94
        g.data.materials.append(gm)

    # 1) 3x2 Studio Contact Sheet (1920x960)
    cells = [
        ("vissigen_larch_playground_set",    Vector((4.8, -7.2, 3.2)),  Vector((0.0, 0.0, 1.25)), 32.0),
        ("vissigen_bus_shelter_sedunois",    Vector((3.4, -6.2, 2.3)),  Vector((0.0, 0.0, 1.32)), 34.0),
        ("vissigen_post_kiosk_pad",          Vector((2.2, -4.4, 1.8)),  Vector((0.05, 0.0, 1.02)), 38.0),
        ("vissigen_alpine_courtyard_grove",  Vector((6.4, -10.8, 4.4)), Vector((0.15, 0.0, 3.25)), 34.0),
        ("vissigen_courtyard_bench_hedge",   Vector((2.8, -4.8, 1.85)), Vector((0.12, 0.0, 0.56)), 36.0),
        ("vissigen_crosswalk_zone30_beacon", Vector((1.8, -4.6, 2.05)), Vector((0.12, 0.0, 1.65)), 36.0),
    ]
    cw, ch = 640, 480
    sheet = np.zeros((ch * 2, cw * 3, 4), dtype=np.uint8)
    with tempfile.TemporaryDirectory(prefix="vissigen_cells_") as td:
        for idx, (pname, loc, tgt, lens) in enumerate(cells):
            bpy.ops.wm.read_factory_settings(use_empty=True)
            sc = bpy.context.scene
            setup_scene(sc, sun_energy=4.0, sky_col=(0.56, 0.70, 0.86, 1.0))
            bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{pname}.glb"))
            add_ground(sc, color=(0.30, 0.34, 0.25, 1.0))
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
    sheet_path = preview_dir / "vissigen_contact_sheet.png"
    write_png_u8(sheet_path, sheet)
    print(f"[VISSIGEN PREVIEW] Wrote {sheet_path}")

    # 2) Front & Back Signage UV Readability Check (3 rows x 2 cols: Bus, Post, Zone 30)
    vw, vh = 640, 360
    uv_checks = [
        ("vissigen_bus_shelter_sedunois",    Vector((0.0, -4.4, 2.55)), Vector((0.0, -0.95, 2.64)), Vector((0.0,  0.95, 2.40)), Vector((0.0, -0.88, 2.66)), 24.0),
        ("vissigen_post_kiosk_pad",          Vector((0.0, -3.5, 1.25)), Vector((0.0,  0.0,  1.05)), Vector((0.0,  3.5, 1.25)), Vector((0.0,  0.0,  1.05)), 40.0),
        ("vissigen_crosswalk_zone30_beacon", Vector((0.26, -3.0, 2.15)), Vector((0.26, 0.0, 2.10)), Vector((0.26, 3.0, 2.15)), Vector((0.26, 0.0, 2.10)), 44.0),
    ]
    strip = np.zeros((vh * len(uv_checks), vw * 2, 4), dtype=np.uint8)
    with tempfile.TemporaryDirectory(prefix="vissigen_uv_") as td:
        for ri, (pname, fl, ft, bl, bt, lens) in enumerate(uv_checks):
            for ci, (label, loc, tgt) in enumerate((("front", fl, ft), ("back", bl, bt))):
                bpy.ops.wm.read_factory_settings(use_empty=True)
                sc = bpy.context.scene
                setup_scene(sc, sun_energy=4.4)
                bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{pname}.glb"))
                add_ground(sc)
                fl_light = bpy.data.lights.new("ViewFill", type="AREA")
                fl_light.energy = 115.0
                fl_light.size = 4.0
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
                cp = pathlib.Path(td) / f"{pname}_{label}.png"
                sc.render.filepath = str(cp)
                bpy.ops.render.render(write_still=True)
                img = bpy.data.images.load(str(cp), check_existing=False)
                px = np.array(img.pixels[:], dtype=np.float32).reshape(vh, vw, 4)
                bpy.data.images.remove(img)
                strip[ri * vh:(ri + 1) * vh, ci * vw:(ci + 1) * vw] = np.clip(px[::-1] * 255.0 + 0.5, 0, 255).astype(np.uint8)
    uv_path = preview_dir / "vissigen_signage_front_back.png"
    write_png_u8(uv_path, strip)
    print(f"[VISSIGEN PREVIEW] Wrote {uv_path}")

    # 3) Sunlit Swiss Neighborhood Park Cluster Diorama
    bpy.ops.wm.read_factory_settings(use_empty=True)
    sc = bpy.context.scene
    setup_scene(sc, sun_energy=4.6, sky_col=(0.45, 0.65, 0.90, 1.0))

    # Grass park lawn
    add_ground(sc, color=(0.24, 0.36, 0.17, 1.0), size=60.0)
    # Residential asphalt street strip along front edge (-Y in Blender)
    bpy.ops.mesh.primitive_plane_add(size=1.0, location=(0.0, -7.8, 0.015))
    rd = bpy.context.active_object
    rd.scale = (46.0, 5.2, 1.0)
    rm = bpy.data.materials.new("Road")
    rm.use_nodes = True
    rm.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.14, 0.15, 0.17, 1.0)
    rm.node_tree.nodes["Principled BSDF"].inputs["Roughness"].default_value = 0.88
    rd.data.materials.append(rm)
    # Sidewalk apron along park front edge
    bpy.ops.mesh.primitive_plane_add(size=1.0, location=(0.0, -4.2, 0.03))
    sw = bpy.context.active_object
    sw.scale = (46.0, 2.2, 1.0)
    sm = bpy.data.materials.new("Sidewalk")
    sm.use_nodes = True
    sm.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.48, 0.46, 0.42, 1.0)
    sm.node_tree.nodes["Principled BSDF"].inputs["Roughness"].default_value = 0.86
    sw.data.materials.append(sm)

    def place_glb(name: str, x: float, y: float, z: float, yaw_deg: float = 0.0):
        before = set(sc.objects)
        bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{name}.glb"))
        added = [o for o in sc.objects if o not in before and o.parent is None]
        for o in added:
            o.location = (x, y, z)
            o.rotation_euler = (0.0, 0.0, math.radians(yaw_deg))

    # Hero park playground + framing groves + benches
    place_glb("vissigen_larch_playground_set", -2.2, 1.8, 0.0, 8.0)
    place_glb("vissigen_alpine_courtyard_grove", -7.8, 3.2, 0.0, 22.0)
    place_glb("vissigen_alpine_courtyard_grove", 6.2, 3.8, 0.0, -135.0)
    place_glb("vissigen_courtyard_bench_hedge", -2.4, -1.8, 0.0, 0.0)
    place_glb("vissigen_courtyard_bench_hedge", 2.8, -0.8, 0.0, -42.0)
    # Streetfront bus shelter, Swiss Post kiosk pad, Zone 30 crosswalk beacon
    place_glb("vissigen_bus_shelter_sedunois", 4.6, -4.2, 0.03, 0.0)
    place_glb("vissigen_post_kiosk_pad", -6.2, -3.9, 0.03, 0.0)
    place_glb("vissigen_crosswalk_zone30_beacon", 0.4, -4.8, 0.03, 0.0)

    cam_d = bpy.data.cameras.new("HeroCam")
    cam_o = bpy.data.objects.new("HeroCam", cam_d)
    sc.collection.objects.link(cam_o)
    sc.camera = cam_o
    aim(cam_o, Vector((11.2, -13.6, 4.6)), Vector((-0.6, -0.8, 1.6)), 30.0)

    sc.render.resolution_x = 1280
    sc.render.resolution_y = 720
    sc.render.image_settings.file_format = "PNG"
    cl_path = preview_dir / "vissigen_cluster_preview.png"
    sc.render.filepath = str(cl_path)
    bpy.ops.render.render(write_still=True)
    print(f"[VISSIGEN PREVIEW] Wrote {cl_path}")


# ===========================================================================
# PART 2: DETERMINISTIC GROUNDED PLACEMENT & 7-WAY CLEARANCE AUDIT (venv)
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

    # 2) Load terrain_surface_mask.png (alpha channel = water!)
    smask = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface_mask.png"))
    mh, mw = smask.shape[:2]

    def water_alpha(x: float, z: float) -> int:
        mx = int(np.clip((x + 1536.0) / 3072.0 * mw, 0, mw - 1))
        mz = int(np.clip((z + 1536.0) / 3072.0 * mh, 0, mh - 1))
        return int(smask[mz, mx, 3])

    def min_dist_to_water(x: float, z: float, max_r: float = 12.0) -> float:
        mx0 = int(np.clip((x - max_r + 1536.0) / 3072.0 * mw, 0, mw - 1))
        mx1 = int(np.clip((x + max_r + 1536.0) / 3072.0 * mw, 0, mw - 1))
        mz0 = int(np.clip((z - max_r + 1536.0) / 3072.0 * mh, 0, mh - 1))
        mz1 = int(np.clip((z + max_r + 1536.0) / 3072.0 * mh, 0, mh - 1))
        patch = smask[mz0:mz1 + 1, mx0:mx1 + 1, 3] > 20
        if not np.any(patch):
            return max_r + 1.0
        ys, xs = np.where(patch)
        wx = (mx0 + xs + 0.5) / mw * 3072.0 - 1536.0
        wz = (mz0 + ys + 0.5) / mh * 3072.0 - 1536.0
        return float(np.min(np.hypot(wx - x, wz - z)))

    # 3) Load buildings_cga.bin (keep only AABBs near zone for fast checking)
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

    # 4) Load streets_sion.rstr (forbid asphalt, rail, stadium, roundabout, carriageway markings)
    rstr = pcp.RstrIndex(SION_MAP_DIR / "streets_sion.rstr")
    FORBIDDEN_SURFS = {0, 5, 6, 7, 8}  # asphalt, rail ballast, rail timber, stadium, roundabout
    CARRIAGEWAY_FEAT_MASK = (1 << 0) | (1 << 1) | (1 << 2) | (1 << 4) | (1 << 7)

    # 5) Load tracks_sion.rdtk (GradedTrack) & crossings_sion.json (Ramp)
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

    gt_grid: dict[tuple[int, int], list] = {}
    for g in graded_tracks:
        k = (int(math.floor(g[0] / 64.0)), int(math.floor(g[1] / 64.0)))
        gt_grid.setdefault(k, []).append(g)
    gr_grid: dict[tuple[int, int], list] = {}
    for g in graded_ramps:
        k = (int(math.floor(g[0] / 64.0)), int(math.floor(g[1] / 64.0)))
        gr_grid.setdefault(k, []).append(g)

    def min_graded_cut_dist(x: float, z: float) -> float:
        cx, cz = int(math.floor(x / 64.0)), int(math.floor(z / 64.0))
        best = 999.0
        for dx in (-2, -1, 0, 1, 2):
            for dz in (-2, -1, 0, 1, 2):
                for tx, tz, yaw, hl, hw in gt_grid.get((cx + dx, cz + dz), ()):
                    d = _obb_dist(x, z, tx, tz, yaw, hl, hw)
                    if d < best:
                        best = d
                for rx, rz, yaw, hl, hw in gr_grid.get((cx + dx, cz + dz), ()):
                    d = min(_obb_dist(x, z, rx, rz, yaw, hl, hw), _obb_dist(x, z, rx, rz, -yaw, hl, hw))
                    if d < best:
                        best = d
        return best

    # 6) Load trees_sion.bin (RDTR v1)
    traw = (SION_MAP_DIR / "trees_sion.bin").read_bytes()
    _, _, tcnt, _ = struct.unpack_from("<4sIII", traw, 0)
    tree_grid: dict[tuple[int, int], list[tuple[float, float]]] = {}
    for i in range(tcnt):
        _tid, _tx, _tz, tx, _ty, tz, _yaw, _hm, _cr = struct.unpack_from("<HBBffffff", traw, 16 + i * 30)
        if ZONE_X0 - 20 <= tx <= ZONE_X1 + 20 and ZONE_Z0 - 20 <= tz <= ZONE_Z1 + 20:
            k = (int(math.floor(tx / 32.0)), int(math.floor(tz / 32.0)))
            tree_grid.setdefault(k, []).append((tx, tz))

    def min_tree_dist(x: float, z: float) -> float:
        cx, cz = int(math.floor(x / 32.0)), int(math.floor(z / 32.0))
        best = 999.0
        for dx in (-1, 0, 1):
            for dz in (-1, 0, 1):
                for tx, tz in tree_grid.get((cx + dx, cz + dz), ()):
                    d = math.hypot(x - tx, z - tz)
                    if d < best:
                        best = d
        return best

    # 7) Load ALL existing curated placements (props + landmarks!)
    existing_pts: list[tuple[float, float, str]] = []
    for p in sorted(KITS_DIR.rglob("placements.json")) + [KITS_DIR / "sion_curated_placements.json"]:
        if p.parent == out_dir:
            continue
        if not p.exists():
            continue
        data = json.loads(p.read_text(encoding="utf-8"))
        items = data if isinstance(data, list) else data.get("placements", [])
        for it in items:
            if "x" in it and "z" in it:
                ex, ez = float(it["x"]), float(it["z"])
                if ZONE_X0 - 40 <= ex <= ZONE_X1 + 40 and ZONE_Z0 - 40 <= ez <= ZONE_Z1 + 40:
                    existing_pts.append((ex, ez, p.parent.name))

    def min_existing_dist(x: float, z: float) -> float:
        return min((math.hypot(x - ex, z - ez) for ex, ez, _ in existing_pts), default=999.0)

    def min_bldg_dist(x: float, z: float) -> float:
        best = 999.0
        for bx0, bx1, bz0, bz1 in bldgs:
            dx = max(0.0, bx0 - x, x - bx1)
            dz = max(0.0, bz0 - z, z - bz1)
            d = math.hypot(dx, dz)
            if d < best:
                best = d
        return best

    # Fast 2m coarse road/asphalt grid in Vissigen for street-facing orientation!
    GX = int((ZONE_X1 - ZONE_X0) / 2.0)
    GZ = int((ZONE_Z1 - ZONE_Z0) / 2.0)
    surf_grid = np.full((GZ, GX), -1, dtype=np.int8)
    feat_grid = np.zeros((GZ, GX), dtype=np.int32)
    for iz in range(GZ):
        wz = ZONE_Z0 + iz * 2.0 + 1.0
        for ix in range(GX):
            wx = ZONE_X0 + ix * 2.0 + 1.0
            rs = rstr.sample(wx, wz)
            if rs is not None:
                surf_grid[iz, ix] = int(rs[1])
                feat_grid[iz, ix] = int(rs[2])

    def find_nearest_road_dir(x: float, z: float, max_r: float = 10.0) -> tuple[float, float, float] | None:
        """Returns (dist_m, dir_x_to_road, dir_z_to_road) for closest asphalt cell."""
        ix0 = max(0, int((x - max_r - ZONE_X0) / 2.0))
        ix1 = min(GX - 1, int((x + max_r - ZONE_X0) / 2.0))
        iz0 = max(0, int((z - max_r - ZONE_Z0) / 2.0))
        iz1 = min(GZ - 1, int((z + max_r - ZONE_Z0) / 2.0))
        best_d = 999.0
        best_v = None
        for iz in range(iz0, iz1 + 1):
            wz = ZONE_Z0 + iz * 2.0 + 1.0
            for ix in range(ix0, ix1 + 1):
                if surf_grid[iz, ix] == 0:
                    wx = ZONE_X0 + ix * 2.0 + 1.0
                    d = math.hypot(wx - x, wz - z)
                    if d < best_d:
                        best_d = d
                        if d > 1e-4:
                            best_v = (d, (wx - x) / d, (wz - z) / d)
        return best_v

    def has_crosswalk_near(x: float, z: float, max_r: float = 12.0) -> bool:
        ix0 = max(0, int((x - max_r - ZONE_X0) / 2.0))
        ix1 = min(GX - 1, int((x + max_r - ZONE_X0) / 2.0))
        iz0 = max(0, int((z - max_r - ZONE_Z0) / 2.0))
        iz1 = min(GZ - 1, int((z + max_r - ZONE_Z0) / 2.0))
        sub = feat_grid[iz0:iz1 + 1, ix0:ix1 + 1]
        return bool(np.any((sub & ((1 << 0) | (1 << 1))) != 0))

    # Full 9-point footprint clearance validator + grounding calculator
    def footprint_clear(
        x: float, z: float, yaw_deg: float, half_len: float, half_depth: float,
        bldg_pad: float = 2.6, graded_pad: float = 6.0, water_pad: float = 3.0,
        tree_pad: float = 2.3, existing_pad: float = 3.4, road_pad: float = 1.0,
        max_slope: float = 11.0, max_corner_drop: float = 0.45, allow_rstr_walk: bool = True,
    ) -> tuple[bool, str, str, float, float]:
        yr = math.radians(yaw_deg)
        fx, fz = math.sin(yr), math.cos(yr)
        rx, rz = math.cos(yr), -math.sin(yr)
        pts = []
        for sx in (-half_len, 0.0, half_len):
            for sz in (-half_depth, 0.0, half_depth):
                pts.append((x + sx * rx + sz * fx, z + sx * rz + sz * fz))

        walk_count = 0
        rstr_hit_count = 0
        dem_ys = []
        rstr_ys = []
        for px, pz in pts:
            if not (ZONE_X0 + 3.0 <= px <= ZONE_X1 - 3.0 and ZONE_Z0 + 3.0 <= pz <= ZONE_Z1 - 3.0):
                return False, "oob", "terrain", 0.0, 0.0
            if water_alpha(px, pz) > 20 or min_dist_to_water(px, pz, max_r=water_pad + 0.5) < water_pad:
                return False, "water", "terrain", 0.0, 0.0
            rs = rstr.sample(px, pz)
            if rs is not None:
                rstr_hit_count += 1
                if rs[1] in FORBIDDEN_SURFS or (rs[2] & CARRIAGEWAY_FEAT_MASK):
                    return False, f"rstr_{rs[1]}", "terrain", 0.0, 0.0
                if rs[1] in (2, 4):
                    if not allow_rstr_walk:
                        return False, "on_walk", "terrain", 0.0, 0.0
                    walk_count += 1
                    rstr_ys.append(float(rs[0]))
            # Extra ring check against asphalt/rail edge
            if road_pad > 0.0:
                for ang in (0.0, math.pi * 0.5, math.pi, math.pi * 1.5):
                    rs2 = rstr.sample(px + road_pad * math.cos(ang), pz + road_pad * math.sin(ang))
                    if rs2 is not None and (rs2[1] in FORBIDDEN_SURFS or (rs2[2] & CARRIAGEWAY_FEAT_MASK)):
                        return False, "near_road", "terrain", 0.0, 0.0
            if min_bldg_dist(px, pz) < bldg_pad:
                return False, "bldg", "terrain", 0.0, 0.0
            if min_graded_cut_dist(px, pz) < graded_pad:
                return False, "graded_cut", "terrain", 0.0, 0.0
            if min_tree_dist(px, pz) < tree_pad:
                return False, "tree", "terrain", 0.0, 0.0
            if min_existing_dist(px, pz) < existing_pad:
                return False, "existing", "terrain", 0.0, 0.0
            if sample_slope(px, pz, 2.0) > max_slope:
                return False, "steep", "terrain", 0.0, 0.0
            dem_ys.append(sample_hm(px, pz))

        # Strict non-straddling rule: either ALL 9 points on RSTR walkable deck OR ALL 9 points off RSTR on flat terrain!
        if walk_count == len(pts) and allow_rstr_walk:
            rs_c = rstr.sample(x, z)
            if rs_c is None or rs_c[1] not in (2, 4):
                return False, "straddle", "street", 0.0, 0.0
            cy = float(rs_c[0])
            ys = rstr_ys
            grounding = "street"
            if (max(ys) - min(ys)) > 0.12:
                return False, "uneven_street", grounding, cy, 0.0
        elif rstr_hit_count == 0:
            cy = sample_hm(x, z)
            ys = dem_ys
            grounding = "terrain"
            if (max(ys) - min(ys)) > 0.15:
                return False, "uneven_terrain", grounding, cy, 0.0
        else:
            return False, "straddle", "terrain", 0.0, 0.0
        min_y = min(ys)
        y_off = min(0.0, min_y - cy) - 0.03
        return True, "ok", grounding, round(cy, 3), round(y_off, 3)

    # Sub-district label helper for clean neighborhood organization
    def district_of(x: float, z: float) -> str:
        if x < 515.0:
            return "west_hillside_park" if z < -90.0 else "west_residential_courtyards"
        return "vissigen_north_estates" if z < 20.0 else "vissigen_south_parks"

    placed: list[dict[str, Any]] = []
    occupied: list[tuple[float, float, float]] = []

    def can_space(x: float, z: float, r: float) -> bool:
        return all(math.hypot(x - ox, z - oz) >= (r + orad) for ox, oz, orad in occupied)

    def add_prop(asset: str, x: float, z: float, yaw_deg: float, grounding: str, cy: float, y_off: float,
                 scale: float, cull_m: float, space_r: float) -> None:
        placed.append({
            "kit": "props/vissigen_parks",
            "asset": asset,
            "group": district_of(x, z),
            "x": round(x, 2),
            "z": round(z, 2),
            "yOffset": y_off,
            "yawDeg": round(yaw_deg, 1),
            "scale": round(scale, 3),
            "alignToSlope": False,
            "cullDistM": cull_m,
            "shadow": True,
            "grounding": grounding,
            "demY": round(sample_hm(x, z), 3),
            "slopeDeg": round(sample_slope(x, z, 2.0), 1),
        })
        occupied.append((x, z, space_r))

    rng = random.Random(20261221)

    # 1) Hero Swiss Larch Playground Sets (target: 7 in flat open parks/courtyards)
    pg_cands = []
    for iz in range(12, GZ - 12, 5):
        wz = ZONE_Z0 + iz * 2.0 + 1.0
        for ix in range(12, GX - 12, 5):
            wx = ZONE_X0 + ix * 2.0 + 1.0
            if surf_grid[iz, ix] != -1:
                continue
            yaw = rng.choice([0.0, 18.0, -24.0, 90.0, -90.0, 180.0])
            ok, _, grd, cy, yoff = footprint_clear(
                wx, wz, yaw, 3.05, 2.30,
                bldg_pad=5.5, graded_pad=8.5, water_pad=5.0, tree_pad=3.2,
                existing_pad=8.0, road_pad=2.8, max_slope=6.5, max_corner_drop=0.34,
                allow_rstr_walk=False,
            )
            if ok:
                pg_cands.append((sample_slope(wx, wz, 2.0), wx, wz, yaw, grd, cy, yoff))
    pg_cands.sort(key=lambda t: (t[0], rng.random()))
    pg_count = 0
    for sl, wx, wz, yaw, grd, cy, yoff in pg_cands:
        if pg_count >= 7:
            break
        if can_space(wx, wz, 34.0):
            add_prop("vissigen_larch_playground_set", wx, wz, yaw, grd, cy, yoff, 1.0, 650.0, 6.0)
            pg_count += 1

    # 2) Covered Bus Sédunois Shelters (target: 9 facing residential streets!)
    bus_cands = []
    for iz in range(8, GZ - 8, 3):
        wz = ZONE_Z0 + iz * 2.0 + 1.0
        for ix in range(8, GX - 8, 3):
            wx = ZONE_X0 + ix * 2.0 + 1.0
            if surf_grid[iz, ix] not in (-1, 2, 4):
                continue
            rd = find_nearest_road_dir(wx, wz, max_r=9.0)
            if rd is None or not (3.2 <= rd[0] <= 7.8):
                continue
            yaw = math.degrees(math.atan2(rd[1], rd[2]))
            ok, _, grd, cy, yoff = footprint_clear(
                wx, wz, yaw, 2.32, 1.08,
                bldg_pad=2.8, graded_pad=7.0, water_pad=3.8, tree_pad=2.4,
                existing_pad=6.0, road_pad=1.0, max_slope=8.0, max_corner_drop=0.36,
                allow_rstr_walk=True,
            )
            if ok:
                score = abs(rd[0] - 4.8) + (0.0 if grd == "street" else 0.7)
                bus_cands.append((score, wx, wz, yaw, grd, cy, yoff))
    bus_cands.sort(key=lambda t: (t[0], rng.random()))
    bus_count = 0
    for _, wx, wz, yaw, grd, cy, yoff in bus_cands:
        if bus_count >= 9:
            break
        if can_space(wx, wz, 36.0):
            add_prop("vissigen_bus_shelter_sedunois", wx, wz, yaw, grd, cy, yoff, 1.0, 560.0, 4.5)
            bus_count += 1

    # 3) Swiss Post Yellow Mailbox + Green Notice Kiosk Pads (target: 10 near streets & courtyards)
    post_cands = []
    for iz in range(8, GZ - 8, 3):
        wz = ZONE_Z0 + iz * 2.0 + 1.0
        for ix in range(8, GX - 8, 3):
            wx = ZONE_X0 + ix * 2.0 + 1.0
            if surf_grid[iz, ix] not in (-1, 2, 4):
                continue
            rd = find_nearest_road_dir(wx, wz, max_r=11.0)
            if rd is None or not (2.8 <= rd[0] <= 9.5):
                continue
            yaw = math.degrees(math.atan2(rd[1], rd[2]))
            ok, _, grd, cy, yoff = footprint_clear(
                wx, wz, yaw, 1.40, 0.72,
                bldg_pad=2.4, graded_pad=6.5, water_pad=3.2, tree_pad=2.2,
                existing_pad=4.5, road_pad=0.9, max_slope=8.5, max_corner_drop=0.35,
                allow_rstr_walk=True,
            )
            if ok:
                bd = min_bldg_dist(wx, wz)
                score = abs(bd - 7.5) * 0.4 + (0.0 if grd == "street" else 0.5)
                post_cands.append((score, wx, wz, yaw, grd, cy, yoff))
    post_cands.sort(key=lambda t: (t[0], rng.random()))
    post_count = 0
    for _, wx, wz, yaw, grd, cy, yoff in post_cands:
        if post_count >= 10:
            break
        if can_space(wx, wz, 28.0):
            add_prop("vissigen_post_kiosk_pad", wx, wz, yaw, grd, cy, yoff, 1.0, 480.0, 3.0)
            post_count += 1

    # 4) Crosswalk ZONE 30 Refuge Beacons (target: 16 right beside roads & crossings!)
    cw_cands = []
    for iz in range(6, GZ - 6, 2):
        wz = ZONE_Z0 + iz * 2.0 + 1.0
        for ix in range(6, GX - 6, 2):
            wx = ZONE_X0 + ix * 2.0 + 1.0
            if surf_grid[iz, ix] not in (-1, 2, 4):
                continue
            rd = find_nearest_road_dir(wx, wz, max_r=6.5)
            if rd is None or not (2.0 <= rd[0] <= 5.2):
                continue
            is_cw = has_crosswalk_near(wx, wz, 11.0)
            yaw = math.degrees(math.atan2(rd[1], rd[2]))
            ok, _, grd, cy, yoff = footprint_clear(
                wx, wz, yaw, 0.72, 0.48,
                bldg_pad=2.0, graded_pad=6.0, water_pad=2.8, tree_pad=2.0,
                existing_pad=4.0, road_pad=0.6, max_slope=9.5, max_corner_drop=0.35,
                allow_rstr_walk=True,
            )
            if ok:
                cw_cands.append((0 if is_cw else 1, rd[0], wx, wz, yaw, grd, cy, yoff))
    cw_cands.sort(key=lambda t: (t[0], t[1], rng.random()))
    cw_count = 0
    for _, _, wx, wz, yaw, grd, cy, yoff in cw_cands:
        if cw_count >= 16:
            break
        if can_space(wx, wz, 22.0):
            add_prop("vissigen_crosswalk_zone30_beacon", wx, wz, yaw, grd, cy, yoff, 1.0, 440.0, 2.2)
            cw_count += 1

    # 5) Courtyard Bench + Trimmed Boxwood Hedge Planter (target: 22 framing playgrounds & parks)
    bench_cands = []
    # First seed inviting benches around our hero playgrounds!
    pg_locs = [(p["x"], p["z"]) for p in placed if p["asset"] == "vissigen_larch_playground_set"]
    for px, pz in pg_locs:
        for ang_deg in range(0, 360, 45):
            ar = math.radians(ang_deg)
            bx, bz = px + math.cos(ar) * 7.8, pz + math.sin(ar) * 7.8
            yaw = math.degrees(math.atan2(px - bx, pz - bz))  # face the playground!
            ok, _, grd, cy, yoff = footprint_clear(
                bx, bz, yaw, 1.92, 0.62,
                bldg_pad=2.6, graded_pad=6.5, water_pad=3.2, tree_pad=2.2,
                existing_pad=3.6, road_pad=1.2, max_slope=9.0, max_corner_drop=0.38,
                allow_rstr_walk=True,
            )
            if ok:
                bench_cands.append((0, bx, bz, yaw, grd, cy, yoff))
    # Plus general courtyard/sidewalk benches
    for iz in range(8, GZ - 8, 4):
        wz = ZONE_Z0 + iz * 2.0 + 1.0
        for ix in range(8, GX - 8, 4):
            wx = ZONE_X0 + ix * 2.0 + 1.0
            if surf_grid[iz, ix] not in (-1, 2, 4):
                continue
            rd = find_nearest_road_dir(wx, wz, max_r=14.0)
            yaw = math.degrees(math.atan2(rd[1], rd[2])) if rd else rng.uniform(-180.0, 180.0)
            ok, _, grd, cy, yoff = footprint_clear(
                wx, wz, yaw, 1.92, 0.62,
                bldg_pad=2.8, graded_pad=6.8, water_pad=3.5, tree_pad=2.3,
                existing_pad=4.0, road_pad=1.3, max_slope=9.0, max_corner_drop=0.38,
                allow_rstr_walk=True,
            )
            if ok:
                bench_cands.append((1, wx, wz, yaw, grd, cy, yoff))
    bench_cands.sort(key=lambda t: (t[0], rng.random()))
    bench_count = 0
    for prio, wx, wz, yaw, grd, cy, yoff in bench_cands:
        if bench_count >= 22:
            break
        min_r = 9.0 if prio == 0 else 18.0
        if can_space(wx, wz, min_r):
            add_prop("vissigen_courtyard_bench_hedge", wx, wz, yaw, grd, cy, yoff, 1.0, 460.0, 2.8)
            bench_count += 1

    # 6) Sculpted Alpine Linden + Cypress Courtyard Tree Groves (target: 20 on grassy lawns!)
    grove_cands = []
    for iz in range(10, GZ - 10, 4):
        wz = ZONE_Z0 + iz * 2.0 + 1.0
        for ix in range(10, GX - 10, 4):
            wx = ZONE_X0 + ix * 2.0 + 1.0
            if surf_grid[iz, ix] != -1:
                continue
            yaw = rng.uniform(-180.0, 180.0)
            sc = rng.uniform(0.90, 1.15)
            ok, _, grd, cy, yoff = footprint_clear(
                wx, wz, yaw, 1.65 * sc, 1.45 * sc,
                bldg_pad=4.2, graded_pad=7.5, water_pad=4.0, tree_pad=3.4,
                existing_pad=4.5, road_pad=2.2, max_slope=10.5, max_corner_drop=0.42,
                allow_rstr_walk=False,
            )
            if ok:
                grove_cands.append((wx, wz, yaw, grd, cy, yoff, sc))
    rng.shuffle(grove_cands)
    grove_count = 0
    for wx, wz, yaw, grd, cy, yoff, sc in grove_cands:
        if grove_count >= 20:
            break
        if can_space(wx, wz, 14.0):
            add_prop("vissigen_alpine_courtyard_grove", wx, wz, yaw, grd, cy, yoff, sc, 720.0, 3.6)
            grove_count += 1

    # Final exhaustive self-verification of EVERY placed instance
    min_water = 999.0
    min_bldg = 999.0
    min_graded = 999.0
    min_tree = 999.0
    min_existing = 999.0
    rstr_bad = 0
    floating = 0
    for it in placed:
        x, z = it["x"], it["z"]
        min_water = min(min_water, min_dist_to_water(x, z, max_r=25.0))
        min_bldg = min(min_bldg, min_bldg_dist(x, z))
        min_graded = min(min_graded, min_graded_cut_dist(x, z))
        min_tree = min(min_tree, min_tree_dist(x, z))
        min_existing = min(min_existing, min_existing_dist(x, z))
        rs = rstr.sample(x, z)
        if rs is not None and (rs[1] in FORBIDDEN_SURFS or (rs[2] & CARRIAGEWAY_FEAT_MASK)):
            rstr_bad += 1
        if it["yOffset"] > 0.0:
            floating += 1
    assert rstr_bad == 0, f"Found {rstr_bad} RSTR forbidden overlaps!"
    assert floating == 0, f"Found {floating} floating props (yOffset > 0)!"
    assert min_water > 2.5, f"Too close to water: {min_water:.2f}m"
    assert min_bldg > 1.8, f"Too close to building: {min_bldg:.2f}m"
    assert min_graded > 5.5, f"Too close to graded track/ramp: {min_graded:.2f}m"

    counts_by_asset = Counter(p["asset"] for p in placed)
    counts_by_group = Counter(p["group"] for p in placed)
    xs = [p["x"] for p in placed]
    zs = [p["z"] for p in placed]

    manifest = {
        "version": 1,
        "zone": "vissigen_parks",
        "bounds": {
            "wx": [round(min(xs), 1), round(max(xs), 1)],
            "wz": [round(min(zs), 1), round(max(zs), 1)],
        },
        "notes": (
            "Wave 5-B high-craft Vissigen & Outer Residential Neighborhoods / Parks kit "
            "(larch timber playground sets, Bus Sédunois shelters, yellow Swiss Post mailbox + green notice kiosks, "
            "sculpted linden/cypress courtyard groves, precast concrete/larch benches with trimmed boxwood hedges, "
            "and illuminated ZONE 30 pedestrian crosswalk beacons). Verified 0 overlaps vs RCGA buildings, "
            "RSTR asphalt/rail/markings, tracks_sion.rdtk, crossings_sion.json, trees_sion.bin, "
            "all prior curated manifests, and terrain_surface_mask.png water."
        ),
        "total_bytes": total_bytes,
        "count": len(placed),
        "clearances_min_m": {
            "water": round(min_water, 2),
            "building": round(min_bldg, 2),
            "graded_cut": round(min_graded, 2),
            "tree": round(min_tree, 2),
            "existing_curated": round(min_existing, 2),
        },
        "counts_by_asset": dict(counts_by_asset),
        "counts_by_group": dict(counts_by_group),
        "placements": placed,
    }
    manifest_path = out_dir / "placements.json"
    manifest_path.write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    print(f"[VISSIGEN PLACE] Wrote {len(placed)} grounded placements -> {manifest_path}")
    print(f"  Assets: {dict(counts_by_asset)}")
    print(f"  Groups: {dict(counts_by_group)}")
    print(f"  Min clearances (m): {manifest['clearances_min_m']}")
    print(f"  RSTR bad={rstr_bad}, floating={floating}, total_bytes={total_bytes:,} ({total_bytes/(1024*1024):.3f} MiB)")

    # Optional visual overlay map of all placements
    if preview_dir is not None:
        preview_dir.mkdir(parents=True, exist_ok=True)
        W, H = int(ZONE_X1 - ZONE_X0), int(ZONE_Z1 - ZONE_Z0)
        img = np.zeros((H, W, 3), dtype=np.uint8)
        for iz in range(H):
            wz = ZONE_Z0 + iz + 0.5
            mz = int(np.clip((wz + 1536.0) / 3072.0 * mh, 0, mh - 1))
            for ix in range(W):
                wx = ZONE_X0 + ix + 0.5
                mx = int(np.clip((wx + 1536.0) / 3072.0 * mw, 0, mw - 1))
                if smask[mz, mx, 3] > 20:
                    img[iz, ix] = (40, 110, 185)
                else:
                    img[iz, ix] = (68, 96, 56)
        for iz in range(GZ):
            for ix in range(GX):
                sid = surf_grid[iz, ix]
                if sid == 0:
                    img[iz*2:iz*2+2, ix*2:ix*2+2] = (74, 78, 86)
                elif sid == 2:
                    img[iz*2:iz*2+2, ix*2:ix*2+2] = (196, 190, 174)
                elif sid == 4:
                    img[iz*2:iz*2+2, ix*2:ix*2+2] = (160, 154, 146)
                elif sid in (5, 6):
                    img[iz*2:iz*2+2, ix*2:ix*2+2] = (145, 72, 52)
        for x0, x1, z0, z1 in bldgs:
            ix0, ix1 = max(0, min(W, int(x0 - ZONE_X0))), max(0, min(W, int(x1 - ZONE_X0) + 1))
            iz0, iz1 = max(0, min(H, int(z0 - ZONE_Z0))), max(0, min(H, int(z1 - ZONE_Z0) + 1))
            if ix1 > ix0 and iz1 > iz0:
                img[iz0:iz1, ix0:ix1] = (185, 115, 92)
        palette = {
            "vissigen_larch_playground_set": (255, 80, 220),
            "vissigen_bus_shelter_sedunois": (255, 220, 20),
            "vissigen_post_kiosk_pad": (255, 140, 20),
            "vissigen_alpine_courtyard_grove": (80, 255, 90),
            "vissigen_courtyard_bench_hedge": (80, 210, 255),
            "vissigen_crosswalk_zone30_beacon": (255, 45, 45),
        }
        for it in placed:
            ix, iz = int(it["x"] - ZONE_X0), int(it["z"] - ZONE_Z0)
            col = palette[it["asset"]]
            r = 5 if "playground" in it["asset"] else 4
            img[max(0, iz - r):min(H, iz + r + 1), max(0, ix - r):min(W, ix + r + 1)] = col
        map_path = preview_dir / "vissigen_placements_map.png"
        write_png_u8(map_path, img)
        print(f"[VISSIGEN PLACE] Wrote overlay map -> {map_path}")


def main() -> None:
    argv = sys.argv
    if "--" in argv:
        argv = argv[argv.index("--") + 1:]
    else:
        argv = argv[1:]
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
