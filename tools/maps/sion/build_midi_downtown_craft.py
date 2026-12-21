#!/usr/bin/env python3
"""High-craft Blender 5.3.1 generator & grounded placement builder for
Sion Wave 6-A: Place du Midi & Avenue de la Gare Civic Centerpiece &
Storefront/Boulevard Pack.

Outputs (strictly inside owned paths):
  - assets/kits/sion/props/midi_downtown_craft/midi_granite_stepped_fountain.glb
  - assets/kits/sion/props/midi_downtown_craft/midi_boutique_cafe_terrace.glb
  - assets/kits/sion/props/midi_downtown_craft/midi_civic_clock_column.glb
  - assets/kits/sion/props/midi_downtown_craft/midi_boulevard_plane_tree.glb
  - assets/kits/sion/props/midi_downtown_craft/midi_wayfinding_monolith_bollard.glb
  - assets/kits/sion/props/midi_downtown_craft/midi_granite_oak_seating_island.glb
  - assets/kits/sion/props/midi_downtown_craft/placements.json

Hard-won Soul contracts:
  - Embedded glTF 2.0 PBR textures (JPEG only; zero Draco / meshopt / KTX2).
  - Every material doubleSided=false.
  - Any glass/water translucent material strictly named "window_glass".
  - Total GLB footprint strictly <= 1.6 MiB (1,677,721 bytes).
  - Auto-loaded by SionCuratedPropsRenderer (zero C# edits).
  - Outward & non-mirrored signage UVs: never recalc_face_normals on open graphic
    quads; flip U on -Z back faces; assert every sign/poster/clock face normal
    satisfies dot(normal, expected_outward) > 0.99.
  - Raised plinths/pads at +0.10..+0.14m with buried skirts down to -0.45m.
  - Strict non-straddling 9-point grounding: ALL 9 on walkable RSTR
    (surf in {1,2,4}, zero carriageway flags, max_rstr_dy <= 0.12m -> "street")
    OR ALL 9 off RSTR (max_dem_dy <= 0.15m -> "terrain").
  - Zero overlaps vs real RCGA building triangles, RSTR asphalt/rail/curb/markings,
    tracks_sion.rdtk, crossings_sion.json, trees_sion.bin, water, and ALL prior
    curated manifests (min_dist >= 3.5m).

Usage:
  1) Build GLBs + verify normals + render contact sheet / UV strip / plaza diorama:
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/build_midi_downtown_craft.py -- \\
       --preview-dir <scratch/artist-w6-midi>

  2) Generate & validate 65-85 grounded placements (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_midi_downtown_craft.py \\
       --place-only --preview-dir <scratch/artist-w6-midi>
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
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "midi_downtown_craft"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.6 * 1024 * 1024)  # 1,677,721 bytes

PROP_NAMES = [
    "midi_granite_stepped_fountain",
    "midi_boutique_cafe_terrace",
    "midi_civic_clock_column",
    "midi_boulevard_plane_tree",
    "midi_wayfinding_monolith_bollard",
    "midi_granite_oak_seating_island",
]

ZONE_X0, ZONE_X1 = -160.0, 40.0
ZONE_Z0, ZONE_Z1 = -20.0, 260.0

# Crisp 5x7 bitmap font with French accents used in Valais civic signage
FONT_5X7: dict[str, tuple[str, ...]] = {
    "A": (".###.", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"),
    "B": ("####.", "#...#", "#...#", "####.", "#...#", "#...#", "####."),
    "C": (".####", "#....", "#....", "#....", "#....", "#....", ".####"),
    "D": ("####.", "#...#", "#...#", "#...#", "#...#", "#...#", "####."),
    "E": ("#####", "#....", "#....", "####.", "#....", "#....", "#####"),
    "È": (".#...", "..#..", "#####", "#....", "####.", "#....", "#####"),
    "É": ("...#.", "..#..", "#####", "#....", "####.", "#....", "#####"),
    "Ê": ("..#..", ".#.#.", "#####", "#....", "####.", "#....", "#####"),
    "Â": ("..#..", ".#.#.", ".###.", "#...#", "#####", "#...#", "#...#"),
    "À": (".#...", "..#..", ".###.", "#...#", "#####", "#...#", "#...#"),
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
    "'": ("..#..", "..#..", ".#...", ".....", ".....", ".....", "....."),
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


def _draw_text_centered(canvas, text: str, yc: int, scale: int, color: tuple[int, int, int], gap: int = 1) -> None:
    tw = _text_width(text, scale, gap)
    x0 = (canvas.shape[1] - tw) // 2
    _draw_text(canvas, text, x0, yc - (7 * scale) // 2, scale, color, gap)


def _draw_arrow(canvas, cx: int, cy: int, size: int, direction: str, color: tuple[int, int, int]) -> None:
    h, w, _ = canvas.shape
    t = max(2, size // 4)
    for dy in range(-size, size + 1):
        for dx in range(-size, size + 1):
            px, py = cx + dx, cy + dy
            if not (0 <= px < w and 0 <= py < h):
                continue
            hit = False
            if direction == "L":
                hit = (abs(dy) <= t // 2 and dx >= -size // 2) or (dx <= 0 and abs(dx) + abs(dy) <= size and abs(abs(dy) - (dx + size)) <= t)
            elif direction == "R":
                hit = (abs(dy) <= t // 2 and dx <= size // 2) or (dx >= 0 and abs(dx) + abs(dy) <= size and abs(abs(dy) - (size - dx)) <= t)
            elif direction == "U":
                hit = (abs(dx) <= t // 2 and dy >= -size // 2) or (dy <= 0 and abs(dx) + abs(dy) <= size and abs(abs(dx) - (dy + size)) <= t)
            if hit:
                canvas[py, px] = color


def _draw_swiss_cross(canvas, cx: int, cy: int, arm: int, color: tuple[int, int, int]) -> None:
    h, w, _ = canvas.shape
    th = max(2, int(round(arm * 0.60)))
    canvas[max(0, cy - th // 2):min(h, cy + (th + 1) // 2), max(0, cx - arm):min(w, cx + arm)] = color
    canvas[max(0, cy - arm):min(h, cy + arm), max(0, cx - th // 2):min(w, cx + (th + 1) // 2)] = color


# ===========================================================================
# PART 1: BLENDER 5.3.1 HIGH-CRAFT ASSET & EMBEDDED JPEG PBR GENERATOR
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
    # Procedural tileable PBR textures (compact embedded JPEGs)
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

    def generate_textures(td: pathlib.Path) -> dict[str, dict[str, pathlib.Path]]:
        tex: dict[str, dict[str, pathlib.Path]] = {}
        R = 256

        # 1) Flamed Swiss Valais Grey Granite (warm crystalline fleck + fine ashlar seam)
        n1 = tileable_fbm(R, [(6, 0.35), (16, 0.30), (32, 0.20), (64, 0.15)], 101)
        speck = tileable_fbm(R, [(48, 0.5), (96, 0.5)], 102)
        base = 0.52 + 0.22 * (n1 - 0.5) + 0.20 * (speck - 0.5)
        rgb = np.stack([base * 1.01, base * 0.99, base * 0.96], axis=-1)
        # Subtle ashlar granite slab joints
        seam = np.ones((R, R), dtype=np.float32)
        seam[0:2, :] = 0.62; seam[128:130, :] = 0.62
        seam[0:128, 0:2] = 0.62; seam[128:256, 128:130] = 0.62
        rgb = np.clip(rgb * seam[:, :, None] * 255.0, 0, 255).astype(np.uint8)
        tex["granite"] = {
            "bc": save_jpeg(td, "granite_bc", rgb, 78),
            "nm": save_jpeg(td, "granite_nm", height_to_normal(n1 * 0.55 + speck * 0.3 + seam * 0.35, 3.0), 74),
        }

        # 2) Honed Dark Basalt Coping (deep warm charcoal-slate stone)
        bn = tileable_fbm(R, [(8, 0.4), (24, 0.35), (64, 0.25)], 203)
        b_lum = 0.17 + 0.08 * (bn - 0.5)
        b_rgb = np.clip(np.stack([b_lum * 1.00, b_lum * 1.02, b_lum * 1.08], axis=-1) * 255.0, 0, 255).astype(np.uint8)
        tex["basalt"] = {
            "bc": save_jpeg(td, "basalt_bc", b_rgb, 78),
            "nm": save_jpeg(td, "basalt_nm", height_to_normal(bn, 2.2), 72),
        }

        # 3) Warm Oiled Swiss Oak slats (rich amber-honey woodgrain)
        yy, xx = np.mgrid[0:R, 0:R].astype(np.float32)
        grain = tileable_fbm(R, [(4, 0.45), (16, 0.30), (48, 0.25)], 305)
        rings = 0.5 + 0.5 * np.sin((yy / R) * 2.0 * math.pi * 10.0 + grain * 4.5)
        plank = (np.floor(yy / 64.0) % 2.0) * 0.06
        o_lum = np.clip(0.84 + 0.24 * (rings - 0.5) + 0.12 * (grain - 0.5) - plank, 0.45, 1.15)
        o_rgb = np.stack([o_lum * 188, o_lum * 124, o_lum * 68], axis=-1)
        gap_mask = (np.mod(yy, 64.0) < 2.0)
        o_rgb[gap_mask] *= 0.42
        o_rgb = np.clip(o_rgb, 0, 255).astype(np.uint8)
        tex["oak"] = {
            "bc": save_jpeg(td, "oak_bc", o_rgb, 78),
            "nm": save_jpeg(td, "oak_nm", height_to_normal(rings * 0.4 + grain * 0.35 - gap_mask.astype(np.float32) * 0.5, 2.8), 72),
        }

        # 4) Boutique Café Terracotta & Charcoal Striped Canvas Awning (woven fabric)
        weave = (np.sin(xx * 0.8) * np.sin(yy * 0.8)) * 0.04
        stripe_phase = (xx % 64.0)
        aw_rgb = np.zeros((R, R, 3), dtype=np.float32)
        is_terra = stripe_phase < 36.0
        is_pin = (stripe_phase >= 36.0) & (stripe_phase < 40.0)
        is_char = stripe_phase >= 40.0
        aw_rgb[is_terra] = (176, 68, 44)      # warm Valais terracotta-rust
        aw_rgb[is_pin] = (232, 220, 196)      # crisp cream pinstripe
        aw_rgb[is_char] = (38, 42, 48)        # architectural charcoal
        aw_f = tileable_fbm(R, [(8, 0.5), (32, 0.5)], 409)
        aw_rgb *= (0.90 + 0.16 * aw_f[:, :, None] + weave[:, :, None])
        tex["awning"] = {
            "bc": save_jpeg(td, "awning_bc", np.clip(aw_rgb, 0, 255).astype(np.uint8), 80),
            "nm": save_jpeg(td, "awning_nm", height_to_normal(aw_f * 0.35 + weave * 3.0, 2.0), 70),
        }

        # 5) London Plane (Platanus × acerifolia) Mottled Camouflage Bark!
        bn1 = tileable_fbm(R, [(4, 0.45), (10, 0.35), (24, 0.20)], 501)
        bn2 = tileable_fbm(R, [(6, 0.55), (18, 0.45)], 507)
        bark = np.zeros((R, R, 3), dtype=np.float32)
        # Characteristic cream-olive-grey-brown flaking patches
        bark[bn1 < 0.36] = (92, 84, 72)       # dark weathered brown-grey outer plate
        bark[(bn1 >= 0.36) & (bn1 < 0.58)] = (140, 134, 116)  # warm grey-olive
        bark[(bn1 >= 0.58) & (bn1 < 0.76)] = (172, 168, 138)  # pale yellow-olive patch
        bark[bn1 >= 0.76] = (206, 200, 178)   # exposed cream-buff inner bark
        bark *= (0.86 + 0.24 * bn2[:, :, None])
        tex["plane_bark"] = {
            "bc": save_jpeg(td, "plane_bark_bc", np.clip(bark, 0, 255).astype(np.uint8), 78),
            "nm": save_jpeg(td, "plane_bark_nm", height_to_normal(bn1 * 0.65 + bn2 * 0.35, 3.6), 72),
        }

        # 6) Plane Tree Leaf Cluster Texture (multi-tone warm sunny chartreuse to deep green)
        lf = tileable_fbm(R, [(8, 0.35), (20, 0.35), (48, 0.30)], 611)
        lf2 = tileable_fbm(R, [(12, 0.5), (36, 0.5)], 613)
        leaf = np.stack([
            58 + 78 * lf + 22 * lf2,
            96 + 88 * lf + 14 * (1.0 - lf2),
            34 + 36 * lf,
        ], axis=-1)
        tex["plane_leaf"] = {
            "bc": save_jpeg(td, "plane_leaf_bc", np.clip(leaf, 0, 255).astype(np.uint8), 76),
            "nm": save_jpeg(td, "plane_leaf_nm", height_to_normal(lf * 0.6 + lf2 * 0.4, 3.8), 70),
        }

        # 7) Darker shaded plane canopy + Boxwood hedge textures
        leaf_dk = np.clip(leaf.astype(np.float32) * np.array([0.74, 0.78, 0.80]), 0, 255).astype(np.uint8)
        tex["plane_leaf_dk"] = {"bc": save_jpeg(td, "plane_leaf_dk_bc", leaf_dk, 74)}

        bx = tileable_fbm(R, [(16, 0.45), (40, 0.35), (64, 0.20)], 701)
        box = np.stack([36 + 52 * bx, 78 + 72 * bx, 32 + 34 * bx], axis=-1)
        tex["boxwood"] = {
            "bc": save_jpeg(td, "boxwood_bc", np.clip(box, 0, 255).astype(np.uint8), 76),
            "nm": save_jpeg(td, "boxwood_nm", height_to_normal(bx, 3.6), 70),
        }

        # 8) Fountain Basin Wet Turquoise-Slate Floor
        sl = tileable_fbm(R, [(8, 0.4), (24, 0.35), (48, 0.25)], 801)
        caust = 0.5 + 0.5 * np.sin((xx + yy) * 0.14 + sl * 5.0) * np.cos((xx - yy) * 0.12 - sl * 4.0)
        w_slate = np.stack([
            28 + 38 * sl + 28 * caust,
            78 + 56 * sl + 42 * caust,
            92 + 64 * sl + 48 * caust,
        ], axis=-1)
        tex["basin_slate"] = {
            "bc": save_jpeg(td, "basin_slate_bc", np.clip(w_slate, 0, 255).astype(np.uint8), 78),
        }

        # 9) Non-mirrored Graphic: Café Fascia Banner (512x128)
        bw, bh = 512, 128
        caf = np.full((bh, bw, 3), (30, 34, 40), dtype=np.uint8)
        caf[0:10, :] = (178, 70, 44)
        caf[-10:, :] = (178, 70, 44)
        caf[16:18, 22:bw - 22] = (212, 174, 112)
        caf[bh - 18:bh - 16, 22:bw - 22] = (212, 174, 112)
        _draw_text_centered(caf, "CAFÉ DU MIDI", 48, 4, (248, 240, 222), gap=1)
        _draw_text_centered(caf, "TERRASSE • SION", 88, 2, (232, 190, 126), gap=1)
        tex["cafe_fascia"] = {"bc": save_jpeg(td, "cafe_fascia", caf, 86)}

        # 10) Non-mirrored Graphic: A-Frame Chalkboard Menu Easel (256x320)
        mw, mh = 256, 320
        menu = np.full((mh, mw, 3), (32, 36, 38), dtype=np.uint8)
        cn = tileable_fbm(256, [(16, 0.5), (48, 0.5)], 901)
        menu[:256, :] = np.clip(menu[:256, :].astype(np.float32) * (0.85 + 0.30 * cn[:, :, None]), 0, 255).astype(np.uint8)
        menu[12:16, 16:mw - 16] = (224, 178, 108)
        menu[-16:-12, 16:mw - 16] = (224, 178, 108)
        _draw_text_centered(menu, "CAFÉ DU MIDI", 38, 2, (248, 242, 226), gap=1)
        _draw_text_centered(menu, "MENU DU JOUR", 66, 2, (236, 146, 98), gap=1)
        menu[84:86, 32:mw - 32] = (180, 174, 160)
        for ry, lbl, col in [
            (114, "ESPRESSO   4.50", (242, 240, 232)),
            (144, "CROISSANT  2.80", (242, 240, 232)),
            (174, "FENDANT    6.00", (244, 212, 128)),
            (204, "PLAT JOUR 22.00", (242, 240, 232)),
            (234, "TARTE ABRI 7.50", (236, 168, 118)),
        ]:
            _draw_text_centered(menu, lbl, ry, 2, col, gap=1)
        menu[260:262, 42:mw - 42] = (180, 174, 160)
        _draw_text_centered(menu, "BIENVENUE!", 284, 2, (216, 228, 206), gap=1)
        tex["cafe_menu"] = {"bc": save_jpeg(td, "cafe_menu", menu, 86)}

        # 11) Non-mirrored Graphic: 3 Sion Cultural Posters for Civic Clock Column (256x320 each)
        # Poster A: OPÉRA DU VALAIS (burgundy & gold modernist alpine arch)
        p1 = np.full((320, 256, 3), (118, 24, 34), dtype=np.uint8)
        p1[0:32, :] = (242, 232, 204)
        _draw_text_centered(p1, "THÉÂTRE DE VALÈRE", 18, 1, (38, 18, 18), gap=1)
        py_g, px_g = np.mgrid[0:320, 0:256].astype(np.float32)
        # Stylized Swiss poster spotlight arches
        arch1 = np.hypot(px_g - 128.0, py_g - 156.0)
        p1[(arch1 < 74) & (py_g < 192)] = (218, 172, 74)
        p1[(arch1 < 52) & (py_g < 192)] = (34, 22, 28)
        p1[(arch1 < 28) & (py_g < 192)] = (242, 232, 204)
        _draw_text_centered(p1, "OPÉRA DU", 220, 3, (248, 242, 224), gap=1)
        _draw_text_centered(p1, "VALAIS", 252, 4, (242, 198, 92), gap=1)
        _draw_text_centered(p1, "SAISON 2026", 292, 2, (238, 228, 210), gap=1)
        tex["poster_opera"] = {"bc": save_jpeg(td, "poster_opera", p1, 86)}

        # Poster B: FÊTE DES VINS • SION (Swiss cream/amber/terracotta harvest poster)
        p2 = np.full((320, 256, 3), (244, 238, 222), dtype=np.uint8)
        p2[0:48, :] = (182, 42, 42)
        _draw_text_centered(p2, "SION • VALAIS", 24, 2, (252, 248, 238), gap=1)
        # Stylized grape cluster circle motif
        for gx_o, gy_o in [(-24, 0), (0, 0), (24, 0), (-12, 20), (12, 20), (0, 40)]:
            m = np.hypot(px_g - (128 + gx_o), py_g - (108 + gy_o)) <= 13.0
            p2[m] = (92, 34, 72)
        p2[76:90, 125:131] = (54, 96, 48)
        # Alpine sun bar
        p2[176:194, 26:230] = (218, 152, 42)
        _draw_text_centered(p2, "FÊTE DES", 222, 3, (34, 28, 28), gap=1)
        _draw_text_centered(p2, "VINS 2026", 256, 3, (164, 34, 36), gap=1)
        _draw_text_centered(p2, "PLACE DU MIDI", 292, 2, (62, 58, 52), gap=1)
        tex["poster_vins"] = {"bc": save_jpeg(td, "poster_vins", p2, 86)}

        # Poster C: MUSÉE D'ART • VALÈRE (bold Swiss cobalt-blue modernist poster)
        p3 = np.full((320, 256, 3), (22, 62, 124), dtype=np.uint8)
        p3[44:168, 28:124] = (242, 244, 248)
        # Stylized Valère mountain triangle silhouette
        tri1 = (py_g >= 74) & (py_g <= 168) & (np.abs(px_g - 76) <= (py_g - 74) * 0.56)
        p3[tri1] = (214, 54, 48)
        tri2 = (py_g >= 96) & (py_g <= 168) & (np.abs(px_g - 156) <= (py_g - 96) * 0.65)
        p3[tri2] = (232, 188, 62)
        p3[168:174, 24:232] = (248, 248, 250)
        _draw_text_centered(p3, "MUSÉE D'ART", 214, 2, (248, 250, 252), gap=1)
        _draw_text_centered(p3, "VALÈRE", 248, 4, (246, 212, 92), gap=1)
        _draw_text_centered(p3, "ENTRÉE LIBRE", 292, 2, (214, 228, 244), gap=1)
        tex["poster_musee"] = {"bc": save_jpeg(td, "poster_musee", p3, 86)}

        # 12) Swiss Illuminated Clock Dial (256x256, bold black ticks + iconic red lollipop second hand!)
        cs = 256
        clk = np.full((cs, cs, 3), (248, 248, 244), dtype=np.uint8)
        cy_g, cx_g = np.mgrid[0:cs, 0:cs].astype(np.float32)
        rr = np.hypot(cx_g - 128.0, cy_g - 128.0)
        # Soft warm backlit outer vignette + thin bezel
        clk[rr > 118] = (46, 48, 52)
        clk[(rr >= 112) & (rr <= 118)] = (212, 178, 112)
        # 60 minute ticks + 12 bold SBB baton hour marks
        for i in range(60):
            ang = math.radians(i * 6.0 - 90.0)
            ca, sa = math.cos(ang), math.sin(ang)
            r0 = 84.0 if i % 5 == 0 else 98.0
            r1 = 107.0
            hw = 4.6 if i % 5 == 0 else 1.8
            rx = (cx_g - 128.0) * ca + (cy_g - 128.0) * sa
            ry = -(cx_g - 128.0) * sa + (cy_g - 128.0) * ca
            clk[(rx >= r0) & (rx <= r1) & (np.abs(ry) <= hw)] = (20, 22, 26)
        # Hour hand (~10:10), Minute hand (~10:10), iconic Red SBB lollipop second hand (~24s)
        def draw_hand(deg: float, r_back: float, r_tip: float, hw: float, col: tuple[int, int, int]):
            ang = math.radians(deg - 90.0)
            ca, sa = math.cos(ang), math.sin(ang)
            rx = (cx_g - 128.0) * ca + (cy_g - 128.0) * sa
            ry = -(cx_g - 128.0) * sa + (cy_g - 128.0) * ca
            clk[(rx >= -r_back) & (rx <= r_tip) & (np.abs(ry) <= hw)] = col

        draw_hand(305.0, 14.0, 62.0, 5.8, (20, 22, 26))   # Hour
        draw_hand(58.0, 16.0, 88.0, 4.2, (20, 22, 26))    # Minute
        draw_hand(142.0, 20.0, 74.0, 2.0, (214, 28, 28))  # Red SBB second shaft
        sa_r = math.radians(142.0 - 90.0)
        lx, ly = 128.0 + math.cos(sa_r) * 74.0, 128.0 + math.sin(sa_r) * 74.0
        clk[np.hypot(cx_g - lx, cy_g - ly) <= 8.5] = (214, 28, 28)  # Red lollipop disc
        clk[rr <= 6.5] = (214, 28, 28)
        tex["clock_dial"] = {"bc": save_jpeg(td, "clock_dial", clk, 88)}

        # 13) Swiss Wayfinding Monolith Sign Panel (256x512, crisp non-mirrored!)
        ww, wh = 256, 512
        wf = np.full((wh, ww, 3), (24, 38, 62), dtype=np.uint8)  # deep Swiss civic navy
        # Top red Valais accent bar + Swiss cross
        wf[0:66, :] = (196, 36, 36)
        _draw_swiss_cross(wf, 36, 33, 16, (252, 252, 252))
        _draw_text(wf, "SION", 66, 16, 4, (252, 252, 252), gap=1)
        _draw_text(wf, "VALAIS", 68, 46, 2, (248, 226, 210), gap=1)
        # White directional information block
        wf[74:334, 14:ww - 14] = (244, 245, 248)
        # Row 1: PLACE DU MIDI
        _draw_arrow(wf, 38, 118, 12, "L", (196, 36, 36))
        _draw_text(wf, "PLACE DU", 62, 100, 2, (24, 34, 52), gap=1)
        _draw_text(wf, "MIDI   40M", 62, 122, 2, (196, 36, 36), gap=1)
        wf[152:154, 26:ww - 26] = (202, 208, 218)
        # Row 2: GARE CFF
        _draw_arrow(wf, 38, 198, 12, "U", (24, 62, 124))
        _draw_text(wf, "GARE CFF", 62, 180, 2, (24, 34, 52), gap=1)
        _draw_text(wf, "6 MIN  CFF", 62, 202, 2, (24, 62, 124), gap=1)
        wf[232:234, 26:ww - 26] = (202, 208, 218)
        # Row 3: VIEILLE VILLE
        _draw_arrow(wf, 38, 278, 12, "R", (184, 98, 34))
        _draw_text(wf, "VIEILLE", 62, 260, 2, (24, 34, 52), gap=1)
        _draw_text(wf, "VILLE  3MN", 62, 282, 2, (184, 98, 34), gap=1)
        # Bottom minimalist Sion city map card
        wf[350:486, 18:ww - 18] = (224, 228, 222)
        # City blocks
        for x0, y0, x1, y1 in [
            (32, 362, 92, 412), (108, 362, 178, 404), (192, 362, 226, 424),
            (32, 428, 86, 474), (106, 420, 172, 474), (188, 438, 226, 474),
        ]:
            wf[y0:y1, x0:x1] = (188, 182, 170)
        # Avenue de la Gare bold yellow line
        wf[406:418, 22:234] = (238, 198, 64)
        # You-are-here red pin
        my_g, mx_g = np.mgrid[0:wh, 0:ww].astype(np.float32)
        wf[np.hypot(mx_g - 102.0, my_g - 412.0) <= 9.0] = (204, 32, 32)
        wf[np.hypot(mx_g - 102.0, my_g - 412.0) <= 4.0] = (252, 252, 252)
        _draw_text_centered(wf, "VOUS ÊTES ICI", 498, 1, (226, 232, 240), gap=1)
        tex["wayfinding"] = {"bc": save_jpeg(td, "wayfinding", wf, 88)}

        # 14) Bronze Fountain Plaque (256x96)
        pl = np.full((96, 256, 3), (68, 52, 36), dtype=np.uint8)
        pl[6:10, 8:248] = (208, 168, 96)
        pl[-10:-6, 8:248] = (208, 168, 96)
        _draw_text_centered(pl, "FONTAINE DU MIDI", 36, 2, (238, 206, 134), gap=1)
        _draw_text_centered(pl, "SION • VALAIS", 64, 2, (222, 192, 124), gap=1)
        tex["fountain_plaque"] = {"bc": save_jpeg(td, "fountain_plaque", pl, 86)}

        return tex

    # -----------------------------------------------------------------------
    # Material factory (strictly doubleSided=False + window_glass rule!)
    # -----------------------------------------------------------------------

    def make_mat(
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
            "granite": make_mat("MidiGranite", tex["granite"]["bc"], tex["granite"]["nm"], roughness=0.82, normal_strength=0.95),
            "basalt": make_mat("MidiBasalt", tex["basalt"]["bc"], tex["basalt"]["nm"], roughness=0.30, normal_strength=0.75),
            "oak": make_mat("MidiSwissOak", tex["oak"]["bc"], tex["oak"]["nm"], roughness=0.60, normal_strength=0.90),
            "awning": make_mat("MidiCafeAwning", tex["awning"]["bc"], tex["awning"]["nm"], roughness=0.88, normal_strength=0.85),
            "plane_bark": make_mat("MidiPlaneBark", tex["plane_bark"]["bc"], tex["plane_bark"]["nm"], roughness=0.90, normal_strength=1.10),
            "plane_leaf": make_mat("MidiPlaneLeaf", tex["plane_leaf"]["bc"], tex["plane_leaf"]["nm"], roughness=0.78, normal_strength=0.95),
            "plane_leaf_dk": make_mat("MidiPlaneLeafDark", tex["plane_leaf_dk"]["bc"], tex["plane_leaf"]["nm"], roughness=0.82, normal_strength=0.95),
            "boxwood": make_mat("MidiBoxwood", tex["boxwood"]["bc"], tex["boxwood"]["nm"], roughness=0.80, normal_strength=1.0),
            "basin_slate": make_mat("MidiBasinSlate", tex["basin_slate"]["bc"], roughness=0.28),
            "anthracite": make_mat("MidiAnthracite", base_col=(0.065, 0.072, 0.085, 1.0), metallic=0.72, roughness=0.36),
            "cast_iron": make_mat("MidiCastIron", base_col=(0.09, 0.095, 0.105, 1.0), metallic=0.78, roughness=0.48),
            "stainless": make_mat("MidiStainless", base_col=(0.74, 0.77, 0.80, 1.0), metallic=0.94, roughness=0.18),
            "bronze": make_mat("MidiBronze", base_col=(0.24, 0.17, 0.11, 1.0), metallic=0.84, roughness=0.32),
            "terracotta": make_mat("MidiTerracotta", base_col=(0.56, 0.21, 0.12, 1.0), metallic=0.0, roughness=0.78),
            "copper_patina": make_mat("MidiCopperRoof", base_col=(0.14, 0.21, 0.19, 1.0), metallic=0.68, roughness=0.40),
            "soil": make_mat("MidiSoil", base_col=(0.085, 0.055, 0.036, 1.0), roughness=0.96),
            "cream_cup": make_mat("MidiCreamPorcelain", base_col=(0.90, 0.86, 0.78, 1.0), roughness=0.24),
            "lavender": make_mat("MidiLavender", base_col=(0.34, 0.22, 0.56, 1.0), roughness=0.84),
            "maple_leaf": make_mat("MidiOrnamentalLeaf", base_col=(0.56, 0.24, 0.11, 1.0), roughness=0.76),
            # CRITICAL Soul contract: ALL translucent glass/water material MUST be named "window_glass"!
            "window_glass": make_mat("window_glass", base_col=(0.44, 0.72, 0.82, 0.34), metallic=0.08, roughness=0.06, alpha=0.34),
            "led_warm": make_mat("MidiLedWarm", base_col=(1.0, 0.86, 0.62, 1.0), roughness=0.2, emissive=(1.0, 0.82, 0.52), emissive_strength=2.1),
            "led_aqua": make_mat("MidiLedAqua", base_col=(0.52, 0.90, 1.0, 1.0), roughness=0.2, emissive=(0.38, 0.84, 1.0), emissive_strength=1.8),
            "cafe_fascia": make_mat("MidiCafeFascia", tex["cafe_fascia"]["bc"], roughness=0.42),
            "cafe_menu": make_mat("MidiCafeMenu", tex["cafe_menu"]["bc"], roughness=0.76),
            "poster_opera": make_mat("MidiPosterOpera", tex["poster_opera"]["bc"], roughness=0.48),
            "poster_vins": make_mat("MidiPosterVins", tex["poster_vins"]["bc"], roughness=0.48),
            "poster_musee": make_mat("MidiPosterMusee", tex["poster_musee"]["bc"], roughness=0.48),
            "clock_dial": make_mat("MidiClockDial", tex["clock_dial"]["bc"], roughness=0.20, emissive=(0.95, 0.92, 0.82), emissive_strength=0.26),
            "wayfinding": make_mat("MidiWayfinding", tex["wayfinding"]["bc"], roughness=0.22, emissive=None),
            "fountain_plaque": make_mat("MidiFountainPlaque", tex["fountain_plaque"]["bc"], metallic=0.55, roughness=0.36),
        }

    # -----------------------------------------------------------------------
    # Solid geometry builder + Outward Graphic Normal Registry
    # -----------------------------------------------------------------------

    class SolidBuilder:
        def __init__(self, name: str, mats: dict[str, bpy.types.Material]):
            self.name = name
            self.mats = mats
            self.bm = bmesh.new()
            self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
            self.mat_idx: dict[str, int] = {}
            self.mat_list: list[bpy.types.Material] = []
            # Each entry: (face, expected_outward_normal_blender, label)
            self.graphic_checks: list[tuple[bmesh.types.BMFace, Vector, str]] = []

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
                p = xf @ Vector((v.co.x, v.co.z, v.co.y))
                v.co = g2b(p)
            faces = list({f for v in verts for f in v.link_faces})
            for f in faces:
                f.material_index = mi
                f.smooth = smooth
            self._orient_outward(faces)
            self._box_uv(faces, uv_scale)

        def add_beam(self, p0: Sequence[float], p1: Sequence[float], r0: float, r1: float | None, mat: str,
                     segs: int = 8, smooth: bool = True) -> None:
            a = Vector((float(p0[0]), float(p0[1]), float(p0[2])))
            b = Vector((float(p1[0]), float(p1[1]), float(p1[2])))
            d = b - a
            length = d.length
            if length < 1e-4:
                return
            rad_top = r0 * 0.90 if r1 is None else r1
            mid = (a + b) * 0.5
            q = Vector((0.0, 1.0, 0.0)).rotation_difference(d.normalized())
            xf = Matrix.Translation(mid) @ q.to_matrix().to_4x4()
            mi = self._mi(mat)
            res = bmesh.ops.create_cone(
                self.bm, cap_ends=True, cap_tris=False, segments=segs,
                radius1=r0, radius2=rad_top, depth=length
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
            self._box_uv(faces, 1.2)

        def add_uv_panel(
            self,
            width: float,
            height: float,
            depth: float,
            center: Sequence[float],
            mat_face: str,
            mat_side: str,
            rot_deg: Sequence[float] = (0.0, 0.0, 0.0),
            back_face: bool = True,
            label: str = "sign",
        ) -> None:
            """Closed thin slab with non-mirrored UVs on +Z front and -Z back.
            Never runs recalc_face_normals — verifies outward dot > 0.99 directly!
            """
            mi_f = self._mi(mat_face)
            mi_s = self._mi(mat_side)
            xf = make_xf_godot(center, rot_deg)
            rot_m = xf.to_3x3()
            hw, hh, hd = width * 0.5, height * 0.5, depth * 0.5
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

            self._orient_outward([f_front, f_back] + side_faces)
            exp_f = g2b(rot_m @ Vector((0.0, 0.0, 1.0))).normalized()
            exp_b = g2b(rot_m @ Vector((0.0, 0.0, -1.0))).normalized()
            if f_front.normal.dot(exp_f) < 0.0:
                f_front.normal_flip()
                f_front.normal_update()
            if f_back.normal.dot(exp_b) < 0.0:
                f_back.normal_flip()
                f_back.normal_update()

            self.graphic_checks.append((f_front, exp_f, f"{label}_front"))
            if back_face:
                self.graphic_checks.append((f_back, exp_b, f"{label}_back"))

            uv_l = self.uv_layer
            inv_xf = xf.inverted()
            for f, is_back in ((f_front, False), (f_back, True)):
                for l in f.loops:
                    c = inv_xf @ b2g(l.vert.co)
                    u = (c.x + hw) / max(width, 1e-4)
                    if is_back:
                        u = 1.0 - u  # Non-mirrored reading from -Z!
                    v = (c.y + hh) / max(height, 1e-4)
                    l[uv_l].uv = (u, v)
            self._box_uv(side_faces, 2.0)

        def add_curved_poster(
            self,
            radius: float,
            y0: float,
            y1: float,
            ang_start_deg: float,
            ang_span_deg: float,
            segs: int,
            mat: str,
            label: str,
        ) -> None:
            """Outward-facing cylindrical poster wrap with non-mirrored left-to-right UVs."""
            mi = self._mi(mat)
            uv_l = self.uv_layer
            r = radius
            bot_v = []
            top_v = []
            for i in range(segs + 1):
                t = i / segs
                a = math.radians(ang_start_deg + t * ang_span_deg)
                # Godot angle: 0=+Z front, +90=+X right (so viewer looking at front sees left->right as ang increases!)
                x, z = math.sin(a) * r, math.cos(a) * r
                bot_v.append(self.bm.verts.new(g2b((x, y0, z))))
                top_v.append(self.bm.verts.new(g2b((x, y1, z))))
            for i in range(segs):
                f = self.bm.faces.new([bot_v[i], bot_v[i + 1], top_v[i + 1], top_v[i]])
                f.material_index = mi
                f.smooth = True
                f.normal_update()
                amid = math.radians(ang_start_deg + (i + 0.5) / segs * ang_span_deg)
                exp_n = g2b((math.sin(amid), 0.0, math.cos(amid))).normalized()
                if f.normal.dot(exp_n) < 0.0:
                    f.normal_flip()
                    f.normal_update()
                self.graphic_checks.append((f, exp_n, f"{label}_seg{i}"))
                u0, u1 = i / segs, (i + 1) / segs
                # Assign UVs by actual loop vertex identity so winding flip never scrambles UVs!
                for l in f.loops:
                    if l.vert is bot_v[i]:
                        l[uv_l].uv = (u0, 0.0)
                    elif l.vert is bot_v[i + 1]:
                        l[uv_l].uv = (u1, 0.0)
                    elif l.vert is top_v[i + 1]:
                        l[uv_l].uv = (u1, 1.0)
                    else:
                        l[uv_l].uv = (u0, 1.0)

        def add_foliage_lobe(
            self,
            radii: Sequence[float],
            center: Sequence[float],
            mat: str,
            seed: int,
            subdiv: int = 2,
            amp: float = 0.28,
            twist: float = 0.26,
            flatten_bottom: float = 0.36,
            uv_scale: float = 0.55,
        ) -> None:
            """Organic sculpted multi-lobed foliage crown (ZERO smooth spheres!)."""
            mi = self._mi(mat)
            rng = random.Random(seed)
            ph1, ph2, ph3 = rng.uniform(0, 6.28), rng.uniform(0, 6.28), rng.uniform(0, 6.28)
            res = bmesh.ops.create_icosphere(self.bm, subdivisions=subdiv, radius=1.0)
            verts = res["verts"]
            cx, cy, cz = float(center[0]), float(center[1]), float(center[2])
            rx, ry, rz = float(radii[0]), float(radii[1]), float(radii[2])
            for v in verts:
                p = v.co.copy()
                n = (
                    0.48 * math.sin(p.x * 3.1 + ph1) * math.cos(p.z * 2.7 + ph2)
                    + 0.32 * math.sin(p.y * 4.5 + ph3 + p.x * 1.9)
                    + 0.20 * math.cos(p.z * 5.4 - p.x * 3.2 + ph1)
                )
                s = 1.0 + amp * n
                gx, gy, gz = p.x * s, p.z * s, -p.y * s
                if gy < 0.0:
                    gy *= (1.0 - flatten_bottom)
                ang = twist * gy
                ca, sa = math.cos(ang), math.sin(ang)
                tx, tz = gx * ca - gz * sa, gx * sa + gz * ca
                v.co = g2b((cx + tx * rx, cy + gy * ry, cz + tz * rz))
            faces = list({f for v in verts for f in v.link_faces})
            for f in faces:
                f.material_index = mi
                f.smooth = False
            self._orient_outward(faces)
            self._box_uv(faces, uv_scale)

        def finalize(self) -> bpy.types.Object:
            # Strict outward normal assertion on EVERY graphic/sign/poster/clock face!
            for face, exp_n, label in self.graphic_checks:
                assert face.is_valid, f"Invalid graphic face {label} in {self.name}"
                face.normal_update()
                d = face.normal.dot(exp_n)
                assert d > 0.99, f"Graphic face {label} in {self.name} normal dot={d:.4f} <= 0.99!"
            mesh = bpy.data.meshes.new(self.name)
            self.bm.to_mesh(mesh)
            self.bm.free()
            for m in self.mat_list:
                mesh.materials.append(m)
            obj = bpy.data.objects.new(self.name, mesh)
            bpy.context.scene.collection.objects.link(obj)
            print(f"  [NORMALS OK] {self.name}: verified {len(self.graphic_checks)} graphic faces dot>0.99")
            return obj

    # -----------------------------------------------------------------------
    # 6 High-Craft Downtown Sion Assets (Godot Y-up, origin Y=0, skirt -0.45m!)
    # -----------------------------------------------------------------------

    def build_granite_stepped_fountain(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        sb = SolidBuilder("midi_granite_stepped_fountain", mats)
        # 1) Buried granite foundation skirt to -0.45m + stepped plaza apron (+0.12m)
        sb.add_box((5.20, 0.57, 3.20), (0.0, -0.165, 0.0), "granite", bevel=0.03, uv_scale=0.45)
        # 2) Outer stepped granite seating basin plinth (+0.48m) + chamfered dark basalt coping (+0.54m)
        sb.add_box((4.40, 0.36, 2.40), (0.0, 0.30, 0.0), "granite", bevel=0.025, uv_scale=0.5)
        # Basin perimeter coping walls (dark honed basalt rim)
        sb.add_box((4.52, 0.08, 0.32), (0.0, 0.50,  1.06), "basalt", bevel=0.02, uv_scale=0.6)
        sb.add_box((4.52, 0.08, 0.32), (0.0, 0.50, -1.06), "basalt", bevel=0.02, uv_scale=0.6)
        sb.add_box((0.32, 0.08, 1.88), (-2.10, 0.50, 0.0), "basalt", bevel=0.02, uv_scale=0.6)
        sb.add_box((0.32, 0.08, 1.88), ( 2.10, 0.50, 0.0), "basalt", bevel=0.02, uv_scale=0.6)
        # Warm backlit LED rim strip tucked under outer coping overhang!
        sb.add_box((4.36, 0.03, 0.04), (0.0, 0.455,  1.19), "led_aqua")
        sb.add_box((4.36, 0.03, 0.04), (0.0, 0.455, -1.19), "led_aqua")
        # 3) Recessed wet turquoise-slate basin floor + translucent window_glass water surface
        sb.add_box((3.88, 0.14, 1.82), (0.0, 0.30, 0.0), "basin_slate", uv_scale=0.55)
        sb.add_box((3.86, 0.03, 1.80), (0.0, 0.47, 0.0), "window_glass")
        # 4) Central stepped contemporary granite weir monolith (+0.96m)
        sb.add_box((2.80, 0.44, 0.72), (0.0, 0.50, 0.0), "basalt", bevel=0.025, uv_scale=0.6)
        sb.add_box((2.20, 0.28, 0.44), (0.0, 0.84, 0.0), "granite", bevel=0.02, uv_scale=0.7)
        # Subtle warm spillway LED bar on central weir
        sb.add_box((2.12, 0.025, 0.03), (0.0, 0.71,  0.23), "led_warm")
        sb.add_box((2.12, 0.025, 0.03), (0.0, 0.71, -0.23), "led_warm")
        # 5) 5 brushed stainless-steel fountain nozzles + parabolic arcing water jets + frothy splash rings
        for jx in (-0.82, -0.41, 0.0, 0.41, 0.82):
            jh = 0.20 if abs(jx) < 0.05 else (0.16 if abs(jx) < 0.5 else 0.12)
            apex = 1.88 if abs(jx) < 0.05 else (1.58 if abs(jx) < 0.5 else 1.38)
            sb.add_cyl(0.040, 0.026, jh, (jx, 0.98 + jh * 0.5, 0.0), "stainless", segs=12)
            # Graceful center crown plume + 3-segment parabolic side arcs spilling into water!
            sb.add_cyl(0.022, 0.068, (apex - (0.98 + jh)) * 0.86, (jx, 0.98 + jh + (apex - (0.98 + jh)) * 0.43, 0.0), "window_glass", segs=10)
            for sgn in (-1.0, 1.0):
                z_reach = 0.72 if abs(jx) < 0.05 else 0.62
                arc_pts = []
                for step in range(5):
                    t = step / 4.0
                    pz = sgn * z_reach * t
                    py = (0.98 + jh) * (1.0 - t) + 0.48 * t + (apex - 0.98) * 1.45 * t * (1.0 - t)
                    arc_pts.append((jx, py, pz))
                for k in range(len(arc_pts) - 1):
                    sb.add_beam(arc_pts[k], arc_pts[k + 1], 0.015, 0.022, "window_glass", segs=8)
                # Frothy translucent splash ring where arc meets basin water
                sb.add_cyl(0.085, 0.072, 0.024, (jx, 0.49, sgn * z_reach), "window_glass", segs=10)
                sb.add_cyl(0.042, 0.036, 0.022, (jx, 0.492, sgn * z_reach), "led_aqua", segs=8)
        # 6) Subtle slatted oak plaza perch strips along both corners of outer ledge
        for sx in (-1.65, 1.65):
            for sz in (-0.08, 0.0, 0.08):
                sb.add_box((0.58, 0.035, 0.055), (sx, 0.558, sz + 1.06), "oak", bevel=0.005, uv_scale=1.2)
                sb.add_box((0.58, 0.035, 0.055), (sx, 0.558, sz - 1.06), "oak", bevel=0.005, uv_scale=1.2)
        # 7) Non-mirrored bronze dedication plaque on +Z and -Z front face
        sb.add_uv_panel(0.72, 0.24, 0.026, (0.0, 0.30,  1.215), "fountain_plaque", "bronze", back_face=False, label="fountain_plaque_f")
        sb.add_uv_panel(0.72, 0.24, 0.026, (0.0, 0.30, -1.215), "fountain_plaque", "bronze", back_face=True, label="fountain_plaque_b")
        return sb.finalize()

    def build_boutique_cafe_terrace(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        sb = SolidBuilder("midi_boutique_cafe_terrace", mats)
        # 1) Raised granite terrace deck (+0.12m) with buried skirt (-0.45m) + dark anthracite kerb trim
        sb.add_box((4.40, 0.57, 2.80), (0.0, -0.165, 0.0), "granite", bevel=0.025, uv_scale=0.5)
        sb.add_box((4.46, 0.05, 0.06), (0.0, 0.11,  1.40), "anthracite")
        sb.add_box((4.46, 0.05, 0.06), (0.0, 0.11, -1.40), "anthracite")
        # 2) Slim structural anthracite steel awning portal frame along rear (-Z) edge
        for px in (-1.95, 0.0, 1.95):
            sb.add_box((0.09, 2.98, 0.09), (px, 1.61, -1.16), "anthracite", bevel=0.008)
            sb.add_box((0.18, 0.05, 0.18), (px, 0.145, -1.16), "stainless", bevel=0.006)
        sb.add_box((4.16, 0.12, 0.14), (0.0, 3.06, -1.16), "anthracite", bevel=0.01)
        # Side diagonal retractable awning support arms
        for px in (-1.95, 1.95):
            sb.add_beam((px, 2.52, -1.12), (px, 2.46, 1.08), 0.028, 0.028, "anthracite", segs=8)
            sb.add_beam((px, 2.92, -1.12), (px, 2.48, 0.25), 0.022, 0.022, "stainless", segs=8)
        # 3) Retractable sloped terracotta & charcoal striped canvas awning (pitched toward +Z)
        sb.add_box((4.14, 0.045, 2.38), (0.0, 2.74, -0.02), "awning", rot_deg=(14.0, 0.0, 0.0), uv_scale=0.52)
        sb.add_cyl(0.042, 0.042, 4.18, (0.0, 2.45, 1.12), "anthracite", segs=12, rot_deg=(0.0, 0.0, 90.0))
        # Crisp non-mirrored fascia banner on front awning valance (+Z outward)
        sb.add_uv_panel(2.60, 0.42, 0.036, (0.0, 2.28, 1.14), "cafe_fascia", "anthracite", back_face=True, label="cafe_fascia")
        # 4) Two Swiss bistro tables with espresso cups & saucers
        for tx in (-0.98, 0.92):
            tz = 0.06
            sb.add_cyl(0.24, 0.22, 0.035, (tx, 0.138, tz), "cast_iron", segs=14)
            sb.add_cyl(0.032, 0.030, 0.72, (tx, 0.50, tz), "cast_iron", segs=10)
            sb.add_cyl(0.42, 0.42, 0.034, (tx, 0.87, tz), "oak", segs=18, uv_scale=0.9)
            sb.add_cyl(0.435, 0.435, 0.024, (tx, 0.865, tz), "bronze", segs=18, cap_ends=False)
            # Espresso cups & saucer
            for cx_o, cz_o in [(-0.14, -0.08), (0.12, 0.10)]:
                sb.add_cyl(0.055, 0.055, 0.012, (tx + cx_o, 0.892, tz + cz_o), "cream_cup", segs=10)
                sb.add_cyl(0.032, 0.038, 0.055, (tx + cx_o, 0.922, tz + cz_o), "cream_cup", segs=10)
            # 2 modern anthracite & oiled oak bistro chairs flanking each table
            for sgn in (-1.0, 1.0):
                chx = tx + sgn * 0.62
                chz = tz + (0.05 if sgn > 0 else -0.05)
                yaw = -82.0 if sgn > 0 else 82.0
                # Seat pad
                sb.add_box((0.40, 0.035, 0.40), (chx, 0.58, chz), "oak", rot_deg=(0.0, yaw, 0.0), bevel=0.008, uv_scale=1.2)
                # Backrest curved slats
                bx = chx + math.sin(math.radians(yaw)) * (-0.18)
                bz = chz + math.cos(math.radians(yaw)) * (-0.18)
                sb.add_box((0.38, 0.16, 0.032), (bx, 0.88, bz), "oak", rot_deg=(-8.0, yaw, 0.0), bevel=0.006, uv_scale=1.2)
                sb.add_box((0.38, 0.09, 0.032), (bx, 0.72, bz), "oak", rot_deg=(-8.0, yaw, 0.0), bevel=0.006, uv_scale=1.2)
                # 4 slender steel legs
                for lx in (-0.15, 0.15):
                    for lz in (-0.15, 0.15):
                        yr = math.radians(yaw)
                        px_l = chx + lx * math.cos(yr) + lz * math.sin(yr)
                        pz_l = chz - lx * math.sin(yr) + lz * math.cos(yr)
                        h_leg = 0.84 if lz < -0.1 else 0.46
                        sb.add_cyl(0.014, 0.013, h_leg, (px_l, 0.12 + h_leg * 0.5, pz_l), "anthracite", segs=6)
        # 5) Terracotta & granite boxwood planter dividers flanking terrace
        for side_x in (-1.92, 1.92):
            sb.add_box((0.46, 0.50, 1.66), (side_x, 0.37, 0.12), "terracotta", bevel=0.02, uv_scale=0.8)
            sb.add_box((0.38, 0.08, 1.56), (side_x, 0.60, 0.12), "soil")
            for idx, dz in enumerate((-0.48, 0.0, 0.48)):
                sb.add_foliage_lobe((0.26, 0.30, 0.28), (side_x, 0.86, 0.12 + dz), "boxwood", seed=120 + idx + int(side_x * 10), subdiv=2, amp=0.22, flatten_bottom=0.25)
        # 6) A-frame oak menu easel on front corner (+X, +Z) with non-mirrored menu chalkboard!
        ex, ez = 1.44, 1.06
        sb.add_box((0.54, 0.90, 0.045), (ex, 0.56, ez - 0.11), "oak", rot_deg=(12.0, 0.0, 0.0), bevel=0.008)
        sb.add_uv_panel(0.48, 0.66, 0.036, (ex, 0.60, ez + 0.07), "cafe_menu", "oak", rot_deg=(-12.0, 0.0, 0.0), back_face=False, label="cafe_menu")
        sb.add_box((0.54, 0.90, 0.045), (ex, 0.56, ez + 0.06), "oak", rot_deg=(-12.0, 0.0, 0.0), bevel=0.008)
        # Warm under-beam bistro string-light bar
        sb.add_box((3.70, 0.03, 0.04), (0.0, 2.94, -0.96), "led_warm")
        return sb.finalize()

    def build_civic_clock_column(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        sb = SolidBuilder("midi_civic_clock_column", mats)
        # 1) Octagonal granite plinth (+0.12m) + buried skirt (-0.45m)
        sb.add_cyl(0.84, 0.80, 0.57, (0.0, -0.165, 0.0), "granite", segs=8, smooth=False, uv_scale=0.6)
        # Dark bronze stepped kick collar
        sb.add_cyl(0.68, 0.64, 0.28, (0.0, 0.26, 0.0), "bronze", segs=16)
        sb.add_cyl(0.63, 0.63, 0.08, (0.0, 0.42, 0.0), "basalt", segs=16)
        # 2) Cylindrical structural drum + 3 non-mirrored Sion cultural posters!
        sb.add_cyl(0.57, 0.57, 1.98, (0.0, 1.44, 0.0), "anthracite", segs=18)
        sb.add_curved_poster(0.595, 0.54, 2.34, -54.0, 108.0, 8, "poster_opera", "poster_opera")
        sb.add_curved_poster(0.595, 0.54, 2.34,  66.0, 108.0, 8, "poster_vins",  "poster_vins")
        sb.add_curved_poster(0.595, 0.54, 2.34, 186.0, 108.0, 8, "poster_musee", "poster_musee")
        # Vertical bronze divider ribs between posters
        for ang_deg in (-60.0, 60.0, 180.0):
            ar = math.radians(ang_deg)
            sb.add_box((0.05, 1.94, 0.05), (math.sin(ar) * 0.595, 1.44, math.cos(ar) * 0.595), "bronze", rot_deg=(0.0, ang_deg, 0.0))
        # 3) Fluted bronze cornice ring + backlit translucent window_glass announcement collar
        sb.add_cyl(0.72, 0.68, 0.14, (0.0, 2.48, 0.0), "bronze", segs=16)
        sb.add_cyl(0.56, 0.56, 0.24, (0.0, 2.66, 0.0), "led_warm", segs=16)
        sb.add_cyl(0.60, 0.60, 0.28, (0.0, 2.66, 0.0), "window_glass", segs=16, cap_ends=False)
        sb.add_cyl(0.70, 0.72, 0.12, (0.0, 2.86, 0.0), "bronze", segs=16)
        # 4) Top 4-faced illuminated Swiss civic clock housing (+3.30m)
        sb.add_box((0.88, 0.86, 0.88), (0.0, 3.34, 0.0), "anthracite", bevel=0.04)
        for ang_deg in (0.0, 90.0, 180.0, 270.0):
            ar = math.radians(ang_deg)
            cx_d, cz_d = math.sin(ar) * 0.455, math.cos(ar) * 0.455
            sb.add_uv_panel(0.72, 0.72, 0.036, (cx_d, 3.34, cz_d), "clock_dial", "bronze", rot_deg=(0.0, ang_deg, 0.0), back_face=False, label=f"clock_{int(ang_deg)}")
        # 5) Tiered patinated copper domed finial roof (+4.35m)
        sb.add_cyl(0.68, 0.56, 0.12, (0.0, 3.82, 0.0), "bronze", segs=16)
        sb.add_cyl(0.54, 0.26, 0.26, (0.0, 4.01, 0.0), "copper_patina", segs=12, smooth=False)
        sb.add_cyl(0.24, 0.06, 0.22, (0.0, 4.24, 0.0), "copper_patina", segs=12, smooth=False)
        sb.add_cyl(0.055, 0.015, 0.18, (0.0, 4.44, 0.0), "bronze", segs=10)
        return sb.finalize()

    def build_boulevard_plane_tree(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        sb = SolidBuilder("midi_boulevard_plane_tree", mats)
        # 1) Square bevelled grey Valais granite kerb (+0.13m, buried skirt -0.45m!)
        sb.add_box((2.20, 0.58, 2.20), (0.0, -0.16, 0.0), "granite", bevel=0.03, uv_scale=0.55)
        # Dark recessed soil pit core
        sb.add_box((1.72, 0.08, 1.72), (0.0, 0.08, 0.0), "soil")
        # 2) Recessed cast-iron radial/slot urban tree grate (crisp shadow detail!)
        for offset in (-0.72, -0.48, -0.26, 0.26, 0.48, 0.72):
            sb.add_box((1.74, 0.032, 0.045), (0.0, 0.136, offset), "cast_iron")
            sb.add_box((0.045, 0.032, 1.74), (offset, 0.136, 0.0), "cast_iron")
        # Grate outer frame border + circular collar ring around trunk
        for sgn in (-1.0, 1.0):
            sb.add_box((1.78, 0.038, 0.07), (0.0, 0.138, sgn * 0.86), "cast_iron")
            sb.add_box((0.07, 0.038, 1.78), (sgn * 0.86, 0.138, 0.0), "cast_iron")
        # 4 slender steel corner tree-guard posts
        for sx in (-0.98, 0.98):
            for sz in (-0.98, 0.98):
                sb.add_cyl(0.026, 0.024, 0.66, (sx, 0.44, sz), "anthracite", segs=8)
                sb.add_cyl(0.028, 0.028, 0.05, (sx, 0.75, sz), "stainless", segs=8)
        # 3) Flared London Plane (Platanus) trunk splitting organically into structural limbs!
        sb.add_beam((0.0, 0.06, 0.0), (0.04, 1.45, -0.02), 0.29, 0.22, "plane_bark", segs=10)
        sb.add_beam((0.04, 1.38, -0.02), (-0.06, 2.85, 0.05), 0.22, 0.17, "plane_bark", segs=10)
        # Root flares
        for ang in (0, 72, 144, 216, 288):
            ar = math.radians(ang)
            sb.add_beam((math.sin(ar) * 0.14, 0.50, math.cos(ar) * 0.14), (math.sin(ar) * 0.34, 0.08, math.cos(ar) * 0.34), 0.08, 0.045, "plane_bark", segs=6)
        # 4 primary ascending boughs + 8 secondary forked limbs
        boughs = [
            ((-0.04, 2.65, 0.04), ( 0.95, 4.35,  0.80), ( 1.55, 5.45,  1.22)),
            ((-0.04, 2.75, 0.04), (-1.05, 4.25,  0.72), (-1.62, 5.38,  1.15)),
            ((-0.04, 2.70, 0.04), ( 0.88, 4.48, -0.92), ( 1.38, 5.62, -1.45)),
            ((-0.04, 2.80, 0.04), (-0.82, 4.60, -0.84), (-1.35, 5.75, -1.28)),
        ]
        for p0, p1, p2 in boughs:
            sb.add_beam(p0, p1, 0.115, 0.075, "plane_bark", segs=8)
            sb.add_beam(p1, p2, 0.072, 0.038, "plane_bark", segs=7)
            # Side fork twig
            mid = ((p1[0] + p2[0]) * 0.5, (p1[1] + p2[1]) * 0.5, (p1[2] + p2[2]) * 0.5)
            side = (p2[0] * 0.65 - p2[2] * 0.30, p2[1] - 0.15, p2[2] * 0.65 + p2[0] * 0.30)
            sb.add_beam(mid, side, 0.048, 0.025, "plane_bark", segs=6)
        # Central leader
        sb.add_beam((-0.06, 2.80, 0.05), (0.08, 5.55, -0.06), 0.105, 0.048, "plane_bark", segs=8)

        # 4) Organic multi-tier sculpted foliage crown (11 asymmetric faceted lobes, zero spheres!)
        lobes = [
            ((1.18, 0.86, 1.12), ( 1.45, 5.35,  1.15), "plane_leaf",    201),
            ((1.12, 0.84, 1.08), (-1.52, 5.20,  1.05), "plane_leaf_dk", 202),
            ((1.16, 0.90, 1.06), ( 1.28, 5.55, -1.32), "plane_leaf_dk", 203),
            ((1.08, 0.82, 1.14), (-1.22, 5.65, -1.18), "plane_leaf",    204),
            ((1.28, 0.88, 1.22), ( 0.05, 6.45,  0.12), "plane_leaf",    205),
            ((0.92, 0.68, 0.90), ( 0.88, 6.72, -0.45), "plane_leaf",    206),
            ((0.90, 0.72, 0.84), (-0.82, 6.55,  0.65), "plane_leaf",    207),
            ((0.88, 0.64, 0.88), ( 0.18, 4.78,  1.58), "plane_leaf_dk", 208),
            ((0.86, 0.66, 0.86), (-0.28, 4.82, -1.55), "plane_leaf_dk", 209),
            ((0.82, 0.62, 0.82), ( 1.82, 4.65, -0.18), "plane_leaf_dk", 210),
            ((0.82, 0.62, 0.84), (-1.78, 4.72, -0.05), "plane_leaf",    211),
        ]
        for rads, ctr, mat, sd in lobes:
            sb.add_foliage_lobe(rads, ctr, mat, seed=sd, subdiv=2, amp=0.30, twist=0.28, flatten_bottom=0.38, uv_scale=0.45)
        return sb.finalize()

    def build_wayfinding_monolith_bollard(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        sb = SolidBuilder("midi_wayfinding_monolith_bollard", mats)
        # 1) Raised honed granite base pad (+0.11m, buried skirt -0.45m!)
        sb.add_box((2.10, 0.56, 0.84), (0.0, -0.17, 0.0), "granite", bevel=0.025, uv_scale=0.6)
        # 2) Central illuminated Swiss downtown wayfinding monolith (+2.75m tall)
        mx = 0.0
        sb.add_box((0.96, 0.16, 0.30), (mx, 0.19, 0.0), "basalt", bevel=0.015)
        sb.add_box((0.88, 2.38, 0.19), (mx, 1.46, 0.0), "anthracite", bevel=0.018)
        # Warm glowing side edge light bars
        sb.add_box((0.032, 2.26, 0.05), (mx - 0.45, 1.46, 0.0), "led_warm")
        sb.add_box((0.032, 2.26, 0.05), (mx + 0.45, 1.46, 0.0), "led_warm")
        # Bronze architectural cap header
        sb.add_box((0.92, 0.11, 0.24), (mx, 2.70, 0.0), "bronze", bevel=0.015)
        # Non-mirrored Front (+Z) & Back (-Z) Swiss Wayfinding Panels (direct crisp glossy face, zero fogging sheet!)
        sb.add_uv_panel(0.76, 1.56, 0.032, (mx, 1.66,  0.105), "wayfinding", "anthracite", back_face=False, label="wayfinding_front")
        sb.add_uv_panel(0.76, 1.56, 0.032, (mx, 1.66, -0.105), "wayfinding", "anthracite", back_face=True,  label="wayfinding_back")
        # Slim bronze perimeter display bezel around graphic panel
        for sgn in (-1.0, 1.0):
            sb.add_box((0.80, 0.028, 0.026), (mx, 2.45, sgn * 0.118), "bronze")
            sb.add_box((0.80, 0.028, 0.026), (mx, 0.87, sgn * 0.118), "bronze")
            sb.add_box((0.026, 1.60, 0.026), (mx - 0.39, 1.66, sgn * 0.118), "bronze")
            sb.add_box((0.026, 1.60, 0.026), (mx + 0.39, 1.66, sgn * 0.118), "bronze")
        # 3) Two flanking Swiss contemporary pedestrian bollards (anthracite cast iron + stainless collar + warm cap ring)
        for bx in (-0.82, 0.82):
            sb.add_cyl(0.115, 0.105, 0.08, (bx, 0.15, 0.0), "basalt", segs=12)
            sb.add_cyl(0.082, 0.072, 0.72, (bx, 0.54, 0.0), "cast_iron", segs=14)
            sb.add_cyl(0.078, 0.078, 0.06, (bx, 0.72, 0.0), "stainless", segs=14)
            sb.add_cyl(0.074, 0.074, 0.025, (bx, 0.86, 0.0), "led_warm", segs=14)
            sb.add_cyl(0.074, 0.030, 0.07, (bx, 0.92, 0.0), "cast_iron", segs=14)
        return sb.finalize()

    def build_granite_oak_seating_island(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        sb = SolidBuilder("midi_granite_oak_seating_island", mats)
        # 1) Stepped flamed-granite plinth base (+0.12m, buried skirt -0.45m!)
        sb.add_box((4.40, 0.57, 2.20), (0.0, -0.165, 0.0), "granite", bevel=0.03, uv_scale=0.5)
        # 2) Curved/angled 3-segment stepped architectural social bench along front (+Z)
        segs = [
            ((-1.32, 0.0, 0.42),  18.0, 1.38),
            (( 0.00, 0.0, 0.62),   0.0, 1.56),
            (( 1.32, 0.0, 0.42), -18.0, 1.38),
        ]
        for (sx, _, sz), yaw, w in segs:
            # Granite riser block
            sb.add_box((w, 0.34, 0.56), (sx, 0.29, sz), "granite", rot_deg=(0.0, yaw, 0.0), bevel=0.02, uv_scale=0.6)
            # Recessed warm LED shadow-gap under bench seat
            sb.add_box((w - 0.12, 0.03, 0.04), (sx, 0.44, sz + 0.26), "led_warm", rot_deg=(0.0, yaw, 0.0))
            # Warm oiled Swiss oak slatted seat deck (4 planks)
            for iz in (-0.18, -0.06, 0.06, 0.18):
                yr = math.radians(yaw)
                px = sx + iz * math.sin(yr)
                pz = sz + iz * math.cos(yr)
                sb.add_box((w + 0.06, 0.052, 0.095), (px, 0.52, pz), "oak", rot_deg=(0.0, yaw, 0.0), bevel=0.008, uv_scale=1.1)
            # Ergonomic oak backrest on outer segments only
            if abs(yaw) > 1.0:
                yr = math.radians(yaw)
                bx = sx - 0.24 * math.sin(yr)
                bz = sz - 0.24 * math.cos(yr)
                sb.add_box((w * 0.72, 0.18, 0.05), (bx, 0.86, bz), "oak", rot_deg=(-12.0, yaw, 0.0), bevel=0.008, uv_scale=1.1)
                for ax in (-0.36, 0.36):
                    sx_p = bx + ax * math.cos(yr)
                    sz_p = bz - ax * math.sin(yr)
                    sb.add_box((0.04, 0.36, 0.04), (sx_p, 0.68, sz_p), "anthracite", rot_deg=(0.0, yaw, 0.0))
        # Dark anthracite armrests dividing center seat
        for ax in (-0.72, 0.72):
            sb.add_box((0.045, 0.18, 0.42), (ax, 0.62, 0.60), "anthracite", bevel=0.006)
        # 3) Integrated raised dark-basalt planter core behind the bench curve (-Z)
        sb.add_box((3.20, 0.56, 1.04), (0.0, 0.40, -0.34), "basalt", bevel=0.025, uv_scale=0.6)
        sb.add_box((2.96, 0.08, 0.82), (0.0, 0.67, -0.34), "soil")
        # 4) Ornamental alpine shrubs, lavender blooms & compact multi-stem courtyard sapling
        shrubs = [
            ((0.36, 0.28, 0.34), (-1.05, 0.84, -0.32), "boxwood",    301),
            ((0.32, 0.24, 0.30), (-0.56, 0.82, -0.44), "lavender",   302),
            ((0.34, 0.26, 0.32), ( 0.62, 0.82, -0.40), "lavender",   303),
            ((0.38, 0.30, 0.36), ( 1.08, 0.86, -0.30), "boxwood",    304),
            ((0.28, 0.24, 0.26), ( 0.04, 0.80, -0.14), "boxwood",    305),
        ]
        for rads, ctr, mat, sd in shrubs:
            sb.add_foliage_lobe(rads, ctr, mat, seed=sd, subdiv=2, amp=0.28, flatten_bottom=0.28, uv_scale=0.8)
        # Compact ornamental multi-stem sapling rising gently to +2.50m (layered irregular leaf tufts!)
        sb.add_beam((-0.08, 0.66, -0.38), (-0.42, 1.88, -0.24), 0.055, 0.026, "plane_bark", segs=7)
        sb.add_beam(( 0.06, 0.66, -0.40), ( 0.38, 1.96, -0.32), 0.052, 0.024, "plane_bark", segs=7)
        sb.add_beam(( 0.00, 0.66, -0.44), (-0.04, 2.26, -0.52), 0.046, 0.020, "plane_bark", segs=7)
        sb.add_foliage_lobe((0.44, 0.28, 0.42), (-0.46, 1.98, -0.22), "plane_leaf",    311, subdiv=2, amp=0.34, flatten_bottom=0.40)
        sb.add_foliage_lobe((0.34, 0.22, 0.32), (-0.22, 2.18, -0.16), "plane_leaf_dk", 314, subdiv=2, amp=0.32, flatten_bottom=0.38)
        sb.add_foliage_lobe((0.38, 0.24, 0.34), ( 0.36, 2.02, -0.28), "maple_leaf",    312, subdiv=2, amp=0.34, flatten_bottom=0.42)
        sb.add_foliage_lobe((0.28, 0.19, 0.26), ( 0.54, 2.18, -0.38), "maple_leaf",    315, subdiv=2, amp=0.32, flatten_bottom=0.40)
        sb.add_foliage_lobe((0.42, 0.26, 0.38), (-0.04, 2.38, -0.50), "plane_leaf_dk", 313, subdiv=2, amp=0.34, flatten_bottom=0.40)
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
            if mat.get("alphaMode") == "BLEND":
                assert mat.get("name") == "window_glass", f"Transparent material must be named window_glass, got {mat.get('name')}"
        return {
            "name": path.name,
            "bytes": len(raw),
            "mats": len(doc.get("materials", [])),
            "imgs": len(doc.get("images", [])),
        }

    bpy.ops.wm.read_factory_settings(use_empty=True)
    results = []
    with tempfile.TemporaryDirectory(prefix="midi_tex_") as td:
        tex = generate_textures(pathlib.Path(td))
        mats = build_materials(tex)
        builders = [
            build_granite_stepped_fountain,
            build_boutique_cafe_terrace,
            build_civic_clock_column,
            build_boulevard_plane_tree,
            build_wayfinding_monolith_bollard,
            build_granite_oak_seating_island,
        ]
        for fn, pname in zip(builders, PROP_NAMES):
            obj = fn(mats)
            info = export_glb_verified(obj, out_dir / f"{pname}.glb")
            results.append(info)
            bpy.data.objects.remove(obj, do_unlink=True)

    total_bytes = sum(r["bytes"] for r in results)
    print(f"[MIDI BUILD] Exported {len(results)} GLBs:")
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

    def setup_scene(sc, sun_energy: float = 4.4, sky_col=(0.48, 0.67, 0.90, 1.0)):
        sc.render.engine = "BLENDER_EEVEE"
        sc.eevee.taa_render_samples = 24
        sc.view_settings.view_transform = "AgX"
        sc.view_settings.exposure = -0.05
        world = bpy.data.worlds.new("MidiWorld")
        sc.world = world
        world.use_nodes = True
        bg = world.node_tree.nodes.get("Background")
        if bg:
            bg.inputs["Color"].default_value = sky_col
            bg.inputs["Strength"].default_value = 0.95
        sun = bpy.data.lights.new("Sun", type="SUN")
        sun.energy = sun_energy
        sun.color = (1.0, 0.95, 0.84)
        sun.angle = math.radians(1.4)
        sun_o = bpy.data.objects.new("Sun", sun)
        sun_o.rotation_euler = (math.radians(46), math.radians(10), math.radians(-38))
        sc.collection.objects.link(sun_o)
        fill = bpy.data.lights.new("Fill", type="AREA")
        fill.energy = 100.0
        fill.color = (0.76, 0.87, 1.0)
        fill.size = 10.0
        fill_o = bpy.data.objects.new("Fill", fill)
        fill_o.location = (-6.0, 6.0, 6.0)
        fill_o.rotation_euler = (math.radians(52), 0.0, math.radians(-140))
        sc.collection.objects.link(fill_o)

    def aim(cam, loc: Vector, tgt: Vector, lens: float = 38.0):
        cam.location = loc
        cam.rotation_euler = (tgt - loc).normalized().to_track_quat("-Z", "Y").to_euler()
        cam.data.lens = lens

    def add_ground(sc, color=(0.44, 0.42, 0.39, 1.0), size=50.0):
        bpy.ops.mesh.primitive_plane_add(size=size, location=(0.0, 0.0, 0.0))
        g = bpy.context.active_object
        gm = bpy.data.materials.new("Ground")
        gm.use_nodes = True
        bsdf = gm.node_tree.nodes.get("Principled BSDF")
        bsdf.inputs["Base Color"].default_value = color
        bsdf.inputs["Roughness"].default_value = 0.88
        g.data.materials.append(gm)

    # 1) 3x2 Studio Contact Sheet (1920x960)
    cells = [
        ("midi_granite_stepped_fountain",   Vector((4.6, -6.2, 2.8)),  Vector((0.0, 0.0, 0.72)), 34.0),
        ("midi_boutique_cafe_terrace",      Vector((3.8, -6.4, 2.6)),  Vector((0.0, 0.0, 1.25)), 34.0),
        ("midi_civic_clock_column",         Vector((2.4, -6.0, 2.8)),  Vector((0.0, 0.0, 2.18)), 34.0),
        ("midi_boulevard_plane_tree",       Vector((6.4, -10.8, 4.4)), Vector((0.0, 0.0, 3.35)), 34.0),
        ("midi_wayfinding_monolith_bollard", Vector((2.2, -5.0, 2.0)), Vector((0.0, 0.0, 1.35)), 36.0),
        ("midi_granite_oak_seating_island", Vector((3.8, -5.6, 2.2)),  Vector((0.0, 0.0, 0.90)), 34.0),
    ]
    cw, ch = 640, 480
    sheet = np.zeros((ch * 2, cw * 3, 4), dtype=np.uint8)
    with tempfile.TemporaryDirectory(prefix="midi_cells_") as td:
        for idx, (pname, loc, tgt, lens) in enumerate(cells):
            bpy.ops.wm.read_factory_settings(use_empty=True)
            sc = bpy.context.scene
            setup_scene(sc, sun_energy=4.2)
            bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{pname}.glb"))
            add_ground(sc, color=(0.46, 0.44, 0.40, 1.0))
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
    sheet_path = preview_dir / "midi_contact_sheet.png"
    write_png_u8(sheet_path, sheet)
    print(f"[MIDI PREVIEW] Wrote {sheet_path}")

    # 2) Front & Back Signage UV Readability Strip (3 rows x 2 cols)
    vw, vh = 640, 360
    uv_checks = [
        ("midi_wayfinding_monolith_bollard", Vector((0.0, -3.4, 1.65)), Vector((0.0, 0.0, 1.65)), Vector((0.0, 3.4, 1.65)), Vector((0.0, 0.0, 1.65)), 38.0),
        ("midi_civic_clock_column",          Vector((0.0, -3.8, 2.25)), Vector((0.0, 0.0, 2.25)), Vector((3.3, 1.9, 2.25)), Vector((0.0, 0.0, 2.25)), 34.0),
        ("midi_boutique_cafe_terrace",       Vector((0.6, -4.4, 1.65)), Vector((0.3, -1.0, 1.65)), Vector((1.44, -2.5, 0.65)), Vector((1.44, -1.0, 0.60)), 34.0),
    ]
    strip = np.zeros((vh * len(uv_checks), vw * 2, 4), dtype=np.uint8)
    with tempfile.TemporaryDirectory(prefix="midi_uv_") as td:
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
    uv_path = preview_dir / "midi_signage_front_back.png"
    write_png_u8(uv_path, strip)
    print(f"[MIDI PREVIEW] Wrote {uv_path}")

    # 3) Sunlit Downtown Sion Place du Midi Cluster Diorama (1280x720)
    bpy.ops.wm.read_factory_settings(use_empty=True)
    sc = bpy.context.scene
    setup_scene(sc, sun_energy=4.6, sky_col=(0.45, 0.65, 0.90, 1.0))

    # Plaza granite pavement ground
    add_ground(sc, color=(0.48, 0.45, 0.41, 1.0), size=64.0)
    # Simulated bid=251 architectural backdrop slab (concrete + warm cornice hint)
    bpy.ops.mesh.primitive_cube_add(size=1.0, location=(0.0, 9.0, 6.0))
    bg_b = bpy.context.active_object
    bg_b.scale = (34.0, 4.0, 12.0)
    bm = bpy.data.materials.new("Backdrop")
    bm.use_nodes = True
    bm.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.56, 0.54, 0.50, 1.0)
    bm.node_tree.nodes["Principled BSDF"].inputs["Roughness"].default_value = 0.88
    bg_b.data.materials.append(bm)
    # Subtle Avenue de la Gare asphalt ribbon along foreground
    bpy.ops.mesh.primitive_plane_add(size=1.0, location=(0.0, -9.2, 0.015))
    rd = bpy.context.active_object
    rd.scale = (44.0, 4.8, 1.0)
    rm = bpy.data.materials.new("Road")
    rm.use_nodes = True
    rm.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.14, 0.15, 0.17, 1.0)
    rm.node_tree.nodes["Principled BSDF"].inputs["Roughness"].default_value = 0.88
    rd.data.materials.append(rm)

    def place_glb(name: str, x: float, y: float, z: float, yaw_deg: float = 0.0):
        before = set(sc.objects)
        bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{name}.glb"))
        added = [o for o in sc.objects if o not in before and o.parent is None]
        for o in added:
            o.location = (x, y, z)
            o.rotation_euler = (0.0, 0.0, math.radians(yaw_deg))

    # Hero Place du Midi stepped fountain centerpiece
    place_glb("midi_granite_stepped_fountain", 0.0, -1.2, 0.0, 0.0)
    # Boutique cafe terraces framing the concrete facade behind!
    place_glb("midi_boutique_cafe_terrace", -5.8, 4.4, 0.0, 0.0)
    place_glb("midi_boutique_cafe_terrace",  5.2, 4.4, 0.0, 0.0)
    # Civic clock column anchor
    place_glb("midi_civic_clock_column", -6.2, -2.0, 0.0, 12.0)
    # Avenue de la Gare boulevard plane trees
    place_glb("midi_boulevard_plane_tree", -9.6, -3.2, 0.0, 22.0)
    place_glb("midi_boulevard_plane_tree",  9.8, -2.4, 0.0, -140.0)
    # Wayfinding monolith + bollards at crosswalk approach
    place_glb("midi_wayfinding_monolith_bollard", 4.6, -5.2, 0.0, 0.0)
    # Granite & oak seating islands framing fountain cleanly (unobstructed silhouettes!)
    place_glb("midi_granite_oak_seating_island", -0.2, 4.2, 0.0, 0.0)
    place_glb("midi_granite_oak_seating_island", -6.6, 0.8, 0.0, 62.0)

    cam_d = bpy.data.cameras.new("HeroCam")
    cam_o = bpy.data.objects.new("HeroCam", cam_d)
    sc.collection.objects.link(cam_o)
    sc.camera = cam_o
    aim(cam_o, Vector((10.6, -13.2, 4.4)), Vector((-0.2, 0.2, 1.5)), 28.0)

    sc.render.resolution_x = 1280
    sc.render.resolution_y = 720
    sc.render.image_settings.file_format = "PNG"
    cl_path = preview_dir / "midi_plaza_cluster_preview.png"
    sc.render.filepath = str(cl_path)
    bpy.ops.render.render(write_still=True)
    print(f"[MIDI PREVIEW] Wrote {cl_path}")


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

    # 2) Load terrain_surface_mask.png (alpha channel = water)
    smask = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface_mask.png"))
    mh, mw = smask.shape[:2]

    def water_alpha(x: float, z: float) -> int:
        mx = int(np.clip((x + 1536.0) / 3072.0 * mw, 0, mw - 1))
        mz = int(np.clip((z + 1536.0) / 3072.0 * mh, 0, mh - 1))
        return int(smask[mz, mx, 3])

    # 3) Fast 1m rasterized RSTR & real RCGA building triangle masks
    rstr = pcp.RstrIndex(SION_MAP_DIR / "streets_sion.rstr")
    rcga = pcp.RcgaIndex(SION_MAP_DIR / "tiles")
    WALK_SURFS = {1, 2, 4}  # oldtown cobble, sidewalk, plaza
    FORBIDDEN_SURFS = {0, 3, 5, 6, 7, 8}  # asphalt, curb, rail ballast, rail timber, stadium, roundabout
    CARRIAGEWAY_FEAT_MASK = (1 << 0) | (1 << 1) | (1 << 2) | (1 << 4) | (1 << 7)

    W, H = int(ZONE_X1 - ZONE_X0), int(ZONE_Z1 - ZONE_Z0)
    surf_map = np.full((H, W), -1, dtype=np.int8)
    feat_map = np.zeros((H, W), dtype=np.int32)
    y_map = np.full((H, W), np.nan, dtype=np.float32)
    bldg_mask = np.zeros((H, W), dtype=bool)
    bid251_mask = np.zeros((H, W), dtype=bool)

    rstr_grid: dict[tuple[int, int], list] = {}
    for tx in range(7, 10):
        for tz in range(7, 10):
            tris = rstr.load_tile(tx, tz)
            if tris:
                for tr in tris:
                    minx, maxx, minz, maxz, v0, v1, v2 = tr
                    if maxx < ZONE_X0 or minx > ZONE_X1 or maxz < ZONE_Z0 or minz > ZONE_Z1:
                        continue
                    # Add to 8m spatial hash for O(1) exact triangle lookup!
                    gx0, gx1 = int(math.floor(minx / 8.0)), int(math.floor(maxx / 8.0))
                    gz0, gz1 = int(math.floor(minz / 8.0)), int(math.floor(maxz / 8.0))
                    for gxx in range(gx0, gx1 + 1):
                        for gzz in range(gz0, gz1 + 1):
                            rstr_grid.setdefault((gxx, gzz), []).append(tr)
                    ix0, ix1 = max(0, int(minx - ZONE_X0)), min(W - 1, int(maxx - ZONE_X0))
                    iz0, iz1 = max(0, int(minz - ZONE_Z0)), min(H - 1, int(maxz - ZONE_Z0))
                    if ix1 < ix0 or iz1 < iz0:
                        continue
                    xs = (np.arange(ix0, ix1 + 1) + ZONE_X0 + 0.5)[None, :]
                    zs = (np.arange(iz0, iz1 + 1) + ZONE_Z0 + 0.5)[:, None]
                    v0x, v0z = v1[0] - v0[0], v1[2] - v0[2]
                    v1x, v1z = v2[0] - v0[0], v2[2] - v0[2]
                    den = v0x * v1z - v0z * v1x
                    if abs(den) < 1e-6:
                        continue
                    dx, dz = xs - v0[0], zs - v0[2]
                    u = (dx * v1z - dz * v1x) / den
                    v = (v0x * dz - v0z * dx) / den
                    hit = (u >= -0.02) & (v >= -0.02) & (u + v <= 1.02)
                    tri_y = (v0[1] + u * (v1[1] - v0[1]) + v * (v2[1] - v0[1])).astype(np.float32)
                    sub_y = y_map[iz0:iz1 + 1, ix0:ix1 + 1]
                    better = hit & (np.isnan(sub_y) | (tri_y > sub_y))
                    sub_y[better] = tri_y[better]
                    surf_map[iz0:iz1 + 1, ix0:ix1 + 1][better] = int(v0[3])
                    feat_map[iz0:iz1 + 1, ix0:ix1 + 1][better] = int(v0[4])

            all_tris, _ = rcga.load_tile(tx, tz)
            for minx, maxx, minz, maxz, a, b, c, bid in all_tris:
                if maxx < ZONE_X0 or minx > ZONE_X1 or maxz < ZONE_Z0 or minz > ZONE_Z1:
                    continue
                ix0, ix1 = max(0, int(minx - ZONE_X0)), min(W - 1, int(maxx - ZONE_X0))
                iz0, iz1 = max(0, int(minz - ZONE_Z0)), min(H - 1, int(maxz - ZONE_Z0))
                if ix1 < ix0 or iz1 < iz0:
                    continue
                xs = (np.arange(ix0, ix1 + 1) + ZONE_X0 + 0.5)[None, :]
                zs = (np.arange(iz0, iz1 + 1) + ZONE_Z0 + 0.5)[:, None]
                v0x, v0z = b[0] - a[0], b[2] - a[2]
                v1x, v1z = c[0] - a[0], c[2] - a[2]
                den = v0x * v1z - v0z * v1x
                if abs(den) < 1e-6:
                    continue
                dx, dz = xs - a[0], zs - a[2]
                u = (dx * v1z - dz * v1x) / den
                v = (v0x * dz - v0z * dx) / den
                hit = (u >= -0.05) & (v >= -0.05) & (u + v <= 1.05)
                bldg_mask[iz0:iz1 + 1, ix0:ix1 + 1] |= hit
                if bid == 251:
                    bid251_mask[iz0:iz1 + 1, ix0:ix1 + 1] |= hit

    def exact_rstr_sample(x: float, z: float):
        best = None
        for minx, maxx, minz, maxz, v0, v1, v2 in rstr_grid.get((int(math.floor(x / 8.0)), int(math.floor(z / 8.0))), ()):
            if x < minx - 0.02 or x > maxx + 0.02 or z < minz - 0.02 or z > maxz + 0.02:
                continue
            v0x, v0z = v1[0] - v0[0], v1[2] - v0[2]
            v1x, v1z = v2[0] - v0[0], v2[2] - v0[2]
            den = v0x * v1z - v0z * v1x
            if abs(den) < 1e-6:
                continue
            dx, dz = x - v0[0], z - v0[2]
            u = (dx * v1z - dz * v1x) / den
            v = (v0x * dz - v0z * dx) / den
            if u >= -0.01 and v >= -0.01 and u + v <= 1.01:
                y = v0[1] + u * (v1[1] - v0[1]) + v * (v2[1] - v0[1])
                if best is None or y > best[0]:
                    best = (y, v0[3], v0[4])
        return best

    # Precompute distance-to-building via fast local window check
    def bldg_clear(x: float, z: float, pad: float) -> bool:
        ix0 = max(0, int(math.floor(x - pad - ZONE_X0)))
        ix1 = min(W - 1, int(math.ceil(x + pad - ZONE_X0)))
        iz0 = max(0, int(math.floor(z - pad - ZONE_Z0)))
        iz1 = min(H - 1, int(math.ceil(z + pad - ZONE_Z0)))
        if ix0 > ix1 or iz0 > iz1:
            return True
        if not np.any(bldg_mask[iz0:iz1 + 1, ix0:ix1 + 1]):
            return True
        ys, xs = np.where(bldg_mask[iz0:iz1 + 1, ix0:ix1 + 1])
        wx = ZONE_X0 + ix0 + xs + 0.5
        wz = ZONE_Z0 + iz0 + ys + 0.5
        return float(np.min(np.hypot(wx - x, wz - z))) >= pad

    def min_bldg_dist(x: float, z: float, max_r: float = 12.0) -> float:
        ix0 = max(0, int(math.floor(x - max_r - ZONE_X0)))
        ix1 = min(W - 1, int(math.ceil(x + max_r - ZONE_X0)))
        iz0 = max(0, int(math.floor(z - max_r - ZONE_Z0)))
        iz1 = min(H - 1, int(math.ceil(z + max_r - ZONE_Z0)))
        sub = bldg_mask[iz0:iz1 + 1, ix0:ix1 + 1]
        if not np.any(sub):
            return max_r + 1.0
        ys, xs = np.where(sub)
        return float(np.min(np.hypot(ZONE_X0 + ix0 + xs + 0.5 - x, ZONE_Z0 + iz0 + ys + 0.5 - z)))

    # 4) Load tracks_sion.rdtk & crossings_sion.json
    rdtk_raw = (SION_MAP_DIR / "tracks_sion.rdtk").read_bytes()
    r_magic, r_ver, r_cnt, _, _, _ = struct.unpack_from("<4sIIffI", rdtk_raw, 0)
    if r_magic != b"RDTK" or r_ver != 1:
        raise RuntimeError(f"Unexpected tracks_sion.rdtk header: {r_magic} v{r_ver}")
    graded_tracks = [
        g for g in (struct.unpack_from("<5f", rdtk_raw, 24 + i * 44) for i in range(r_cnt))
        if ZONE_X0 - 80 <= g[0] <= ZONE_X1 + 80 and ZONE_Z0 - 80 <= g[1] <= ZONE_Z1 + 80
    ]
    crossings_doc = json.loads((SION_MAP_DIR / "crossings_sion.json").read_text(encoding="utf-8"))
    graded_ramps = [
        (float(r["x"]), float(r["z"]), float(r["yawRad"]), float(r["halfLen"]), float(r["halfWidth"]))
        for r in crossings_doc.get("ramps", [])
        if ZONE_X0 - 80 <= float(r["x"]) <= ZONE_X1 + 80 and ZONE_Z0 - 80 <= float(r["z"]) <= ZONE_Z1 + 80
    ]
    print(f"  [FILTER] graded_tracks={len(graded_tracks)}, graded_ramps={len(graded_ramps)} near zone", flush=True)

    def _obb_dist(x: float, z: float, cx: float, cz: float, yaw: float, hl: float, hw: float) -> float:
        c, s = math.cos(yaw), math.sin(yaw)
        dx, dz = x - cx, z - cz
        return math.hypot(max(0.0, abs(dx * c + dz * s) - hl), max(0.0, abs(-dx * s + dz * c) - hw))

    def min_graded_cut_dist(x: float, z: float) -> float:
        best = 999.0
        for tx, tz, yaw, hl, hw in graded_tracks:
            best = min(best, _obb_dist(x, z, tx, tz, yaw, hl, hw))
        for rx, rz, yaw, hl, hw in graded_ramps:
            best = min(best, _obb_dist(x, z, rx, rz, yaw, hl, hw), _obb_dist(x, z, rx, rz, -yaw, hl, hw))
        return best

    # 5) Load trees_sion.bin
    traw = (SION_MAP_DIR / "trees_sion.bin").read_bytes()
    _, _, tcnt, _ = struct.unpack_from("<4sIII", traw, 0)
    trees: list[tuple[float, float]] = []
    for i in range(tcnt):
        _tid, _tx, _tz, tx, _ty, tz, _yaw, _hm, _cr = struct.unpack_from("<HBBffffff", traw, 16 + i * 30)
        if ZONE_X0 - 20 <= tx <= ZONE_X1 + 20 and ZONE_Z0 - 20 <= tz <= ZONE_Z1 + 20:
            trees.append((tx, tz))

    def min_tree_dist(x: float, z: float) -> float:
        return min((math.hypot(x - tx, z - tz) for tx, tz in trees), default=999.0)

    # 6) Load ALL prior curated manifests (strict min_dist >= 3.5m!)
    existing_pts: list[tuple[float, float, str]] = []
    for p in sorted(KITS_DIR.rglob("placements.json")) + [KITS_DIR / "sion_curated_placements.json"]:
        if p.parent == out_dir or not p.exists():
            continue
        data = json.loads(p.read_text(encoding="utf-8"))
        items = data if isinstance(data, list) else data.get("placements", [])
        label = p.parent.name if p.name == "placements.json" else p.name
        for it in items:
            if "x" in it and "z" in it:
                ex, ez = float(it["x"]), float(it["z"])
                if ZONE_X0 - 25 <= ex <= ZONE_X1 + 25 and ZONE_Z0 - 25 <= ez <= ZONE_Z1 + 25:
                    existing_pts.append((ex, ez, label))

    def min_existing_dist(x: float, z: float) -> float:
        return min((math.hypot(x - ex, z - ez) for ex, ez, _ in existing_pts), default=999.0)

    def find_nearest_road_dir(x: float, z: float, max_r: float = 12.0) -> tuple[float, float, float] | None:
        ix0, ix1 = max(0, int(x - max_r - ZONE_X0)), min(W - 1, int(x + max_r - ZONE_X0))
        iz0, iz1 = max(0, int(z - max_r - ZONE_Z0)), min(H - 1, int(z + max_r - ZONE_Z0))
        sub = surf_map[iz0:iz1 + 1, ix0:ix1 + 1] == 0
        if not np.any(sub):
            return None
        ys, xs = np.where(sub)
        wx = ZONE_X0 + ix0 + xs + 0.5
        wz = ZONE_Z0 + iz0 + ys + 0.5
        dists = np.hypot(wx - x, wz - z)
        bi = int(np.argmin(dists))
        d = float(dists[bi])
        if d < 1e-4 or d > max_r:
            return None
        return (d, float((wx[bi] - x) / d), float((wz[bi] - z) / d))

    def find_nearest_bldg_dir(x: float, z: float, max_r: float = 12.0) -> tuple[float, float, float] | None:
        ix0, ix1 = max(0, int(x - max_r - ZONE_X0)), min(W - 1, int(x + max_r - ZONE_X0))
        iz0, iz1 = max(0, int(z - max_r - ZONE_Z0)), min(H - 1, int(z + max_r - ZONE_Z0))
        sub = bldg_mask[iz0:iz1 + 1, ix0:ix1 + 1]
        if not np.any(sub):
            return None
        ys, xs = np.where(sub)
        wx = ZONE_X0 + ix0 + xs + 0.5
        wz = ZONE_Z0 + iz0 + ys + 0.5
        dists = np.hypot(wx - x, wz - z)
        bi = int(np.argmin(dists))
        d = float(dists[bi])
        if d < 1e-4 or d > max_r:
            return None
        # Return direction AWAY from building facade (so terrace faces out onto plaza!)
        return (d, float((x - wx[bi]) / d), float((z - wz[bi]) / d))

    # Fast 1m rasterized pre-check + exact triangle rstr.sample verification!
    def fast_rstr(px: float, pz: float):
        ix = int(math.floor(px - ZONE_X0))
        iz = int(math.floor(pz - ZONE_Z0))
        if not (0 <= ix < W and 0 <= iz < H):
            return None
        sid = int(surf_map[iz, ix])
        if sid < 0:
            return None
        return (float(y_map[iz, ix]), sid, int(feat_map[iz, ix]))

    # Strict 9-point footprint validator (ALL 9 on walkable RSTR OR ALL 9 off RSTR!)
    def footprint_clear(
        x: float, z: float, yaw_deg: float, half_len: float, half_depth: float,
        bldg_pad: float = 1.6, graded_pad: float = 5.0, tree_pad: float = 2.6,
        existing_pad: float = 3.8, road_pad: float = 0.85, allow_terrain: bool = True,
        exact_rstr: bool = False,
    ) -> tuple[bool, str, str, float, float]:
        yr = math.radians(yaw_deg)
        fx, fz = math.sin(yr), math.cos(yr)
        rx, rz = math.cos(yr), -math.sin(yr)
        pts = [
            (x + sx * rx + sz * fx, z + sx * rz + sz * fz)
            for sx in (-half_len, 0.0, half_len)
            for sz in (-half_depth, 0.0, half_depth)
        ]

        # Fast rejection pass on 1m raster masks before exact triangle verification!
        walk_count = 0
        rstr_hit_count = 0
        dem_ys: list[float] = []
        rstr_ys: list[float] = []
        for px, pz in pts:
            if not (ZONE_X0 + 3.0 <= px <= ZONE_X1 - 3.0 and ZONE_Z0 + 3.0 <= pz <= ZONE_Z1 - 3.0):
                return False, "oob", "street", 0.0, 0.0
            if water_alpha(px, pz) > 20:
                return False, "water", "street", 0.0, 0.0
            rs = exact_rstr_sample(px, pz) if exact_rstr else fast_rstr(px, pz)
            if rs is not None:
                rstr_hit_count += 1
                if rs[1] in FORBIDDEN_SURFS or (rs[2] & CARRIAGEWAY_FEAT_MASK):
                    return False, f"rstr_{rs[1]}", "street", 0.0, 0.0
                if rs[1] in WALK_SURFS:
                    walk_count += 1
                    rstr_ys.append(float(rs[0]))
            # Road/rail clearance ring on raster map
            if road_pad > 0.0:
                ix0, ix1 = max(0, int(px - road_pad - ZONE_X0)), min(W - 1, int(px + road_pad - ZONE_X0))
                iz0, iz1 = max(0, int(pz - road_pad - ZONE_Z0)), min(H - 1, int(pz + road_pad - ZONE_Z0))
                sub_s = surf_map[iz0:iz1 + 1, ix0:ix1 + 1]
                sub_f = feat_map[iz0:iz1 + 1, ix0:ix1 + 1]
                if np.any(np.isin(sub_s, [0, 3, 5, 6, 7, 8])) or np.any((sub_f & CARRIAGEWAY_FEAT_MASK) != 0):
                    return False, "near_road", "street", 0.0, 0.0
            if not bldg_clear(px, pz, bldg_pad):
                return False, "bldg", "street", 0.0, 0.0
            if min_graded_cut_dist(px, pz) < graded_pad:
                return False, "graded_cut", "street", 0.0, 0.0
            if min_tree_dist(px, pz) < tree_pad:
                return False, "tree", "street", 0.0, 0.0
            if min_existing_dist(px, pz) < existing_pad:
                return False, "existing", "street", 0.0, 0.0
            dem_ys.append(sample_hm(px, pz))

        if walk_count == len(pts):
            rs_c = exact_rstr_sample(x, z) if exact_rstr else fast_rstr(x, z)
            if rs_c is None or rs_c[1] not in WALK_SURFS:
                return False, "straddle", "street", 0.0, 0.0
            cy = float(rs_c[0])
            ys = rstr_ys
            if (max(ys) - min(ys)) > 0.12:
                return False, "uneven_street", "street", cy, 0.0
            grounding = "street"
        elif rstr_hit_count == 0 and allow_terrain:
            cy = sample_hm(x, z)
            ys = dem_ys
            if (max(ys) - min(ys)) > 0.15:
                return False, "uneven_terrain", "terrain", cy, 0.0
            grounding = "terrain"
        else:
            return False, "straddle", "street", 0.0, 0.0

        # Upgrade fast candidate to exact RSTR triangle check before accepting!
        if not exact_rstr:
            return footprint_clear(
                x, z, yaw_deg, half_len, half_depth,
                bldg_pad=bldg_pad, graded_pad=graded_pad, tree_pad=tree_pad,
                existing_pad=existing_pad, road_pad=road_pad,
                allow_terrain=allow_terrain, exact_rstr=True,
            )

        y_off = min(0.0, min(ys) - cy) - 0.03
        return True, "ok", grounding, round(cy, 3), round(y_off, 3)

    def district_of(x: float, z: float) -> str:
        if z < 38.0:
            return "place_du_midi_center"
        if -125.0 <= x <= -30.0 and 68.0 <= z <= 142.0:
            return "bid251_courtyard_plaza"
        if z < 200.0:
            return "avenue_de_la_gare_boulevard"
        return "midi_south_courtyards"

    placed: list[dict[str, Any]] = []
    occupied: list[tuple[float, float, float]] = []

    def can_space(x: float, z: float, r: float) -> bool:
        return all(math.hypot(x - ox, z - oz) >= (r + orad) for ox, oz, orad in occupied)

    def add_prop(asset: str, x: float, z: float, yaw_deg: float, grounding: str, cy: float, y_off: float,
                 scale: float, cull_m: float, space_r: float) -> None:
        placed.append({
            "kit": "props/midi_downtown_craft",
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
            "surfaceY": cy,
        })
        occupied.append((x, z, space_r))

    rng = random.Random(2026122106)

    # Scan candidate cells on a crisp 2m grid across our zone (pre-filtered by free walkable / open courtyard)
    def scan_grid(step: int = 3):
        for wz in range(int(ZONE_Z0) + 4, int(ZONE_Z1) - 4, step):
            iz = int(wz - ZONE_Z0)
            for wx in range(int(ZONE_X0) + 4, int(ZONE_X1) - 4, step):
                ix = int(wx - ZONE_X0)
                if bldg_mask[iz, ix]:
                    continue
                sid = int(surf_map[iz, ix])
                if sid in (1, 2, 4, -1):
                    yield float(wx), float(wz), sid

    # 1) HERO: Place du Midi Contemporary Granite Stepped Fountain (target: 3 focal centerpieces!)
    fnt_cands = []
    for wx, wz, sid in scan_grid(3):
        if sid not in (1, 2, 4):
            continue
        yaw = rng.choice([0.0, 16.0, -18.0, 90.0])
        ok, _, grd, cy, yoff = footprint_clear(wx, wz, yaw, 2.55, 1.55, bldg_pad=2.8, existing_pad=6.0, road_pad=1.8, allow_terrain=False)
        if ok:
            # Prefer Place du Midi center + bid=251 courtyard plaza + south boulevard plaza!
            bd = min_bldg_dist(wx, wz, 14.0)
            prio = 0 if (district_of(wx, wz) in ("place_du_midi_center", "bid251_courtyard_plaza")) else 1
            fnt_cands.append((prio, -bd, wx, wz, yaw, grd, cy, yoff))
    fnt_cands.sort(key=lambda t: (t[0], t[1]))
    fnt_cnt = 0
    for _, _, wx, wz, yaw, grd, cy, yoff in fnt_cands:
        if fnt_cnt >= 3:
            break
        if can_space(wx, wz, 22.0):
            add_prop("midi_granite_stepped_fountain", wx, wz, yaw, grd, cy, yoff, 1.0, 650.0, 5.5)
            fnt_cnt += 1

    # 2) HERO: Civic Clock-and-Poster Column (target: 6 vertical civic landmarks!)
    clk_cands = []
    for wx, wz, sid in scan_grid(3):
        if sid not in (1, 2, 4):
            continue
        yaw = rng.uniform(0.0, 90.0)
        ok, _, grd, cy, yoff = footprint_clear(wx, wz, yaw, 0.85, 0.85, bldg_pad=2.2, existing_pad=4.5, road_pad=1.2, allow_terrain=False)
        if ok:
            rd = find_nearest_road_dir(wx, wz, 12.0)
            score = rd[0] if rd else 10.0
            clk_cands.append((score, rng.random(), wx, wz, yaw, grd, cy, yoff))
    clk_cands.sort(key=lambda t: (t[0], t[1]))
    clk_cnt = 0
    for _, _, wx, wz, yaw, grd, cy, yoff in clk_cands:
        if clk_cnt >= 6:
            break
        if can_space(wx, wz, 24.0):
            add_prop("midi_civic_clock_column", wx, wz, yaw, grd, cy, yoff, 1.0, 580.0, 3.0)
            clk_cnt += 1

    # 3) Boutique Café Awning & Sidewalk Terrace Set (target: 14 framing building facades!)
    cafe_cands = []
    for wx, wz, sid in scan_grid(2):
        if sid not in (1, 2, 4):
            continue
        bd_info = find_nearest_bldg_dir(wx, wz, 8.0)
        if bd_info is None or not (2.4 <= bd_info[0] <= 6.2):
            continue
        yaw = math.degrees(math.atan2(bd_info[1], bd_info[2]))  # face AWAY from facade onto plaza!
        ok, _, grd, cy, yoff = footprint_clear(wx, wz, yaw, 2.15, 1.35, bldg_pad=1.2, existing_pad=4.2, road_pad=1.1, allow_terrain=False)
        if ok:
            prio = 0 if district_of(wx, wz) in ("place_du_midi_center", "bid251_courtyard_plaza") else 1
            cafe_cands.append((prio, abs(bd_info[0] - 3.6), rng.random(), wx, wz, yaw, grd, cy, yoff))
    cafe_cands.sort(key=lambda t: (t[0], t[1], t[2]))
    cafe_cnt = 0
    for _, _, _, wx, wz, yaw, grd, cy, yoff in cafe_cands:
        if cafe_cnt >= 14:
            break
        if can_space(wx, wz, 8.5):
            add_prop("midi_boutique_cafe_terrace", wx, wz, yaw, grd, cy, yoff, 1.0, 480.0, 3.4)
            cafe_cnt += 1

    # 4) Urban Boulevard Plane Trees in Granite Kerbs + Iron Grates (target: 20 rhythmic boulevard/courtyard canopy!)
    tree_cands = []
    for wx, wz, sid in scan_grid(3):
        if sid not in (1, 2, 4, -1):
            continue
        yaw = rng.uniform(-180.0, 180.0)
        sc = rng.uniform(0.92, 1.12)
        ok, _, grd, cy, yoff = footprint_clear(wx, wz, yaw, 1.10 * sc, 1.10 * sc, bldg_pad=2.4, existing_pad=4.0, road_pad=1.2, allow_terrain=True)
        if ok:
            rd = find_nearest_road_dir(wx, wz, 10.0)
            prio = 0 if (sid in (2, 4) and rd is not None and 2.2 <= rd[0] <= 7.0) else (1 if sid in (1, 2, 4) else 2)
            tree_cands.append((prio, rng.random(), wx, wz, yaw, grd, cy, yoff, sc))
    tree_cands.sort(key=lambda t: (t[0], t[1]))
    tree_cnt = 0
    for _, _, wx, wz, yaw, grd, cy, yoff, sc in tree_cands:
        if tree_cnt >= 20:
            break
        if can_space(wx, wz, 10.5):
            add_prop("midi_boulevard_plane_tree", wx, wz, yaw, grd, cy, yoff, sc, 720.0, 3.2)
            tree_cnt += 1

    # 5) Illuminated Wayfinding Monolith + Pedestrian Bollards (target: 14 near street edges & crossings!)
    wf_cands = []
    for wx, wz, sid in scan_grid(2):
        if sid not in (1, 2, 4):
            continue
        rd = find_nearest_road_dir(wx, wz, 9.0)
        if rd is None or not (1.6 <= rd[0] <= 6.2):
            continue
        yaw = math.degrees(math.atan2(rd[1], rd[2]))
        ok, _, grd, cy, yoff = footprint_clear(wx, wz, yaw, 1.05, 0.42, bldg_pad=1.5, existing_pad=3.8, road_pad=0.8, allow_terrain=False)
        if ok:
            wf_cands.append((abs(rd[0] - 2.8), rng.random(), wx, wz, yaw, grd, cy, yoff))
    wf_cands.sort(key=lambda t: (t[0], t[1]))
    wf_cnt = 0
    for _, _, wx, wz, yaw, grd, cy, yoff in wf_cands:
        if wf_cnt >= 14:
            break
        if can_space(wx, wz, 13.0):
            add_prop("midi_wayfinding_monolith_bollard", wx, wz, yaw, grd, cy, yoff, 1.0, 440.0, 2.2)
            wf_cnt += 1

    # 6) Modern Granite & Oak Civic Seating Islands (target: 18 social anchors across plazas & boulevards!)
    seat_cands = []
    # Seed inviting seating islands facing our hero fountains!
    fnt_locs = [(p["x"], p["z"]) for p in placed if p["asset"] == "midi_granite_stepped_fountain"]
    for fx, fz in fnt_locs:
        for ang_deg in range(0, 360, 45):
            ar = math.radians(ang_deg)
            sx, sz = fx + math.cos(ar) * 7.2, fz + math.sin(ar) * 7.2
            yaw = math.degrees(math.atan2(fx - sx, fz - sz))
            ok, _, grd, cy, yoff = footprint_clear(sx, sz, yaw, 2.15, 1.08, bldg_pad=1.6, existing_pad=3.8, road_pad=1.0, allow_terrain=False)
            if ok:
                seat_cands.append((0, rng.random(), sx, sz, yaw, grd, cy, yoff))
    for wx, wz, sid in scan_grid(3):
        if sid not in (1, 2, 4, -1):
            continue
        yaw = rng.choice([0.0, 18.0, -18.0, 72.0, -72.0, 90.0, 180.0])
        ok, _, grd, cy, yoff = footprint_clear(wx, wz, yaw, 2.15, 1.08, bldg_pad=1.8, existing_pad=3.8, road_pad=1.2, allow_terrain=True)
        if ok:
            prio = 1 if sid in (1, 2, 4) else 2
            seat_cands.append((prio, rng.random(), wx, wz, yaw, grd, cy, yoff))
    seat_cands.sort(key=lambda t: (t[0], t[1]))
    seat_cnt = 0
    for prio, _, wx, wz, yaw, grd, cy, yoff in seat_cands:
        if seat_cnt >= 18:
            break
        min_r = 6.5 if prio == 0 else 8.8
        if can_space(wx, wz, min_r):
            add_prop("midi_granite_oak_seating_island", wx, wz, yaw, grd, cy, yoff, 1.0, 480.0, 3.0)
            seat_cnt += 1

    # Final exhaustive self-audit across EVERY placed instance!
    min_bldg = 999.0
    min_graded = 999.0
    min_tree = 999.0
    min_existing = 999.0
    rstr_bad = 0
    floating = 0
    for it in placed:
        x, z = it["x"], it["z"]
        min_bldg = min(min_bldg, min_bldg_dist(x, z, 15.0))
        min_graded = min(min_graded, min_graded_cut_dist(x, z))
        min_tree = min(min_tree, min_tree_dist(x, z))
        min_existing = min(min_existing, min_existing_dist(x, z))
        rs = exact_rstr_sample(x, z)
        if rs is not None and (rs[1] in FORBIDDEN_SURFS or (rs[2] & CARRIAGEWAY_FEAT_MASK)):
            rstr_bad += 1
        if it["yOffset"] > 0.0:
            floating += 1
    assert rstr_bad == 0, f"Found {rstr_bad} RSTR forbidden overlaps!"
    assert floating == 0, f"Found {floating} floating props!"
    assert min_existing >= 3.5, f"Too close to prior curated prop: {min_existing:.2f}m < 3.5m!"
    assert min_bldg >= 1.0, f"Too close to building triangle: {min_bldg:.2f}m!"
    assert min_graded >= 4.5, f"Too close to graded track/ramp: {min_graded:.2f}m!"
    assert 65 <= len(placed) <= 85, f"Expected 65-85 placements, got {len(placed)}!"

    counts_by_asset = Counter(p["asset"] for p in placed)
    counts_by_group = Counter(p["group"] for p in placed)
    counts_by_grounding = Counter(p["grounding"] for p in placed)
    xs = [p["x"] for p in placed]
    zs = [p["z"] for p in placed]

    manifest = {
        "version": 1,
        "zone": "midi_downtown_craft",
        "bounds": {
            "wx": [round(min(xs), 1), round(max(xs), 1)],
            "wz": [round(min(zs), 1), round(max(zs), 1)],
        },
        "notes": (
            "Wave 6-A high-craft downtown Sion Place du Midi & Avenue de la Gare civic centerpiece "
            "& storefront/boulevard pack (stepped Valais granite fountain with stainless jets, "
            "boutique cafe terracotta-charcoal awning terrace, civic clock-and-poster Litfasssaule, "
            "urban London plane boulevard trees in square granite kerbs + cast-iron grates, "
            "illuminated wayfinding monolith + pedestrian bollards, and curved granite & oak seating islands). "
            "Strict 9-point non-straddling grounding, verified 0 overlaps vs RCGA triangles, RSTR asphalt/rail/curb/"
            "markings, tracks_sion.rdtk, crossings_sion.json, trees_sion.bin, water, and all prior curated manifests."
        ),
        "total_bytes": total_bytes,
        "count": len(placed),
        "clearances_min_m": {
            "building_tri": round(min_bldg, 2),
            "graded_cut": round(min_graded, 2),
            "tree": round(min_tree, 2),
            "existing_curated": round(min_existing, 2),
        },
        "counts_by_asset": dict(counts_by_asset),
        "counts_by_group": dict(counts_by_group),
        "counts_by_grounding": dict(counts_by_grounding),
        "placements": placed,
    }
    manifest_path = out_dir / "placements.json"
    manifest_path.write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    print(f"[MIDI PLACE] Wrote {len(placed)} grounded placements -> {manifest_path}")
    print(f"  Assets: {dict(counts_by_asset)}")
    print(f"  Groups: {dict(counts_by_group)}")
    print(f"  Grounding: {dict(counts_by_grounding)}")
    print(f"  Min clearances (m): {manifest['clearances_min_m']}")
    print(f"  RSTR bad={rstr_bad}, floating={floating}, total_bytes={total_bytes:,} ({total_bytes/(1024*1024):.3f} MiB)")

    if preview_dir is not None:
        preview_dir.mkdir(parents=True, exist_ok=True)
        img = np.full((H, W, 3), (58, 86, 52), dtype=np.uint8)
        colors = {
            0: (58, 62, 70),
            1: (138, 132, 120),
            2: (212, 204, 186),
            3: (180, 175, 165),
            4: (186, 176, 158),
            5: (140, 72, 52),
            6: (120, 56, 42),
        }
        for sid, col in colors.items():
            img[surf_map == sid] = col
        img[bldg_mask] = (145, 96, 82)
        img[bid251_mask] = (218, 108, 82)
        for ex, ez, lbl in existing_pts:
            ix, iz = int(ex - ZONE_X0), int(ez - ZONE_Z0)
            if 0 <= ix < W and 0 <= iz < H:
                col = (255, 228, 0) if lbl == "midi_gare_civic" else (0, 220, 255)
                img[max(0, iz - 2):min(H, iz + 3), max(0, ix - 2):min(W, ix + 3)] = col
        palette = {
            "midi_granite_stepped_fountain": (0, 180, 255),
            "midi_boutique_cafe_terrace": (255, 80, 180),
            "midi_civic_clock_column": (255, 140, 0),
            "midi_boulevard_plane_tree": (60, 255, 90),
            "midi_wayfinding_monolith_bollard": (255, 45, 45),
            "midi_granite_oak_seating_island": (190, 110, 255),
        }
        for it in placed:
            ix, iz = int(it["x"] - ZONE_X0), int(it["z"] - ZONE_Z0)
            col = palette[it["asset"]]
            r = 4 if "fountain" in it["asset"] else 3
            img[max(0, iz - r):min(H, iz + r + 1), max(0, ix - r):min(W, ix + r + 1)] = col
        big = np.repeat(np.repeat(img, 3, axis=0), 3, axis=1)
        mp = preview_dir / "midi_placements_map.png"
        write_png_u8(mp, big)
        print(f"[MIDI PLACE] Wrote overlay map -> {mp}")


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
