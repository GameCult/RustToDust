#!/usr/bin/env python3
"""High-craft Blender 5.3.1 generator & levee-grounded placement builder for
Sion's Rhone & Borgne Riverfront Promenade (Wave 4-B).

Outputs (strictly inside owned paths):
  - assets/kits/sion/props/rhone_promenade/rhone_larch_steel_railing_6m.glb
  - assets/kits/sion/props/rhone_promenade/rhone_timber_picnic_set.glb
  - assets/kits/sion/props/rhone_promenade/rhone_cycling_signpost.glb
  - assets/kits/sion/props/rhone_promenade/rhone_stone_timber_overlook.glb
  - assets/kits/sion/props/rhone_promenade/rhone_poplar_willow_cluster.glb
  - assets/kits/sion/props/rhone_promenade/rhone_km_bollard_pair.glb
  - assets/kits/sion/props/rhone_promenade/placements.json

Contract:
  - Embedded glTF 2.0 PBR textures (JPEG / PNG only; zero Draco / meshopt / KTX2).
  - Every material doubleSided=false.
  - Total GLB footprint strictly <= 1.6 MiB (1,677,721 bytes).
  - Auto-loaded by client/SionCuratedPropsRenderer.cs (zero C# edits).
  - Non-mirrored front/back signage UVs (never recalc_face_normals on open sign quads;
    back face flips U -> 1 - U so text reads left-to-right from both sides).
  - Verified 0 overlaps vs buildings_cga.bin, streets_sion.rstr (asphalt/rail/markings),
    tracks_sion.rdtk (GradedTrack), crossings_sion.json (Ramp), trees_sion.bin,
    existing curated placements, and terrain_surface_mask.png water pixels.

Usage:
  1) Build GLBs + studio contact sheet + signpost back-face check + riverfront diorama:
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/build_rhone_promenade.py -- \\
       --preview-dir <scratch/artist-w4-rhone>

  2) Sample & validate Rhone levee placements (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_rhone_promenade.py --place-only \\
       --preview-dir <scratch/artist-w4-rhone>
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
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "rhone_promenade"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.6 * 1024 * 1024)  # 1,677,721 bytes hard budget

PROP_NAMES = [
    "rhone_larch_steel_railing_6m",
    "rhone_timber_picnic_set",
    "rhone_cycling_signpost",
    "rhone_stone_timber_overlook",
    "rhone_poplar_willow_cluster",
    "rhone_km_bollard_pair",
]

# Crisp 5x7 bitmap font (including accented uppercase glyphs for French/Valais signage)
FONT_5X7: dict[str, tuple[str, ...]] = {
    "A": (".###.", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"),
    "B": ("####.", "#...#", "#...#", "####.", "#...#", "#...#", "####."),
    "C": (".####", "#....", "#....", "#....", "#....", "#....", ".####"),
    "D": ("####.", "#...#", "#...#", "#...#", "#...#", "#...#", "####."),
    "E": ("#####", "#....", "#....", "####.", "#....", "#....", "#####"),
    "È": (".#...", "..#..", "#####", "#....", "####.", "#....", "#####"),
    "É": ("...#.", "..#..", "#####", "#....", "####.", "#....", "#####"),
    "Ê": (".#.#.", "..#..", "#####", "#....", "####.", "#....", "#####"),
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
    "Ô": ("..#..", ".#.#.", ".###.", "#...#", "#...#", "#...#", ".###."),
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
    "k": ("#....", "#..#.", "#.#..", "##...", "#.#..", "#..#.", "#...#"),
    "m": (".....", ".....", "##.#.", "#.#.#", "#.#.#", "#.#.#", "#.#.#"),
    ".": (".....", ".....", ".....", ".....", ".....", ".##..", ".##.."),
    "-": (".....", ".....", ".....", ".###.", ".....", ".....", "....."),
    "•": (".....", ".....", "..#..", ".###.", "..#..", ".....", "....."),
    "/": ("....#", "...#.", "...#.", "..#..", ".#...", ".#...", "#...."),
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

    def b2g(pt: Vector) -> Vector:
        return Vector((float(pt.x), float(pt.z), -float(pt.y)))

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
            ty = (fy - np.floor(fy))
            tx = (fx - np.floor(fx))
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

        # 1) Weathered alpine larch timber (silver-honey grain with knots & planks)
        res = 256
        n_grain = tileable_fbm(res, [(4, 0.35), (8, 0.25), (32, 0.25), (64, 0.15)], 101)
        yy = np.arange(res, dtype=np.float32)[:, None] / res
        xx = np.arange(res, dtype=np.float32)[None, :] / res
        stripes = 0.5 + 0.5 * np.sin((yy * 46.0 + n_grain * 4.2) * math.pi * 2.0)
        fibers = tileable_fbm(res, [(16, 0.5), (64, 0.5)], 102)
        h_wood = np.clip(0.55 * stripes + 0.25 * n_grain + 0.20 * fibers, 0.0, 1.0)
        # Subtle plank seam horizontal shading
        seam = np.minimum((yy * 4.0) % 1.0, 1.0 - ((yy * 4.0) % 1.0))
        seam_ao = np.clip(seam / 0.035, 0.52, 1.0)
        h_wood *= seam_ao
        # Warm weathered Valais larch (honey-amber tinted toward sun-bleached driftwood grey)
        weather = np.clip(tileable_fbm(res, [(4, 0.6), (8, 0.4)], 103) * 0.9, 0.0, 1.0)
        r = (0.48 + 0.20 * h_wood) * (1.0 - 0.18 * weather) + 0.10 * weather
        g = (0.37 + 0.15 * h_wood) * (1.0 - 0.12 * weather) + 0.09 * weather
        b = (0.25 + 0.09 * h_wood) * (1.0 - 0.02 * weather) + 0.08 * weather
        larch_rgb = np.clip(np.stack([r, g, b], axis=-1) * seam_ao[..., None] * 255.0, 0, 255).astype(np.uint8)
        larch_nrm = height_to_normal(h_wood, 3.2)
        tex["larch"] = {"alb": save_jpeg(td, "larch_alb", larch_rgb, 80), "nrm": save_jpeg(td, "larch_nrm", larch_nrm, 72)}

        # 2) Valais gneiss / schist coursed stone (piers, wing walls, coping plinth)
        res = 256
        rng = np.random.default_rng(202)
        warp = (tileable_fbm(res, [(4, 0.6), (8, 0.4)], 203) - 0.5) * 0.024
        n_courses = 8
        yw = (np.arange(res, dtype=np.float32)[:, None] / res + warp) % 1.0
        cid = np.floor(yw * n_courses).astype(np.int32) % n_courses
        in_row = (yw * n_courses) - np.floor(yw * n_courses)
        h_st = np.zeros((res, res), dtype=np.float32)
        tone = np.zeros((res, res), dtype=np.float32)
        warm = np.zeros((res, res), dtype=np.float32)
        joint = np.zeros((res, res), dtype=np.float32)
        xx_s = np.arange(res, dtype=np.float32)[None, :] / res
        for c in range(n_courses):
            m = cid == c
            ns = int(rng.integers(3, 6))
            offs = float(rng.random())
            wj = rng.uniform(0.7, 1.35, size=ns)
            edges = np.concatenate([[0.0], np.cumsum(wj) / np.sum(wj)])
            xs = (xx_s + offs + warp * 0.4) % 1.0
            sid = np.clip(np.searchsorted(edges, xs, side="right") - 1, 0, ns - 1)
            du = np.minimum(xs - edges[sid], edges[sid + 1] - xs) * ns
            dv = np.minimum(in_row, 1.0 - in_row)
            jmask = np.clip(np.minimum(du / 0.06, dv / 0.08), 0.0, 1.0)
            st_val = rng.uniform(0.36, 0.66, size=ns)[sid]
            st_warm = rng.uniform(-0.04, 0.06, size=ns)[sid]
            h_st[m] = jmask[m] * (0.55 + 0.45 * st_val[m])
            tone[m] = st_val[m]
            warm[m] = st_warm[m]
            joint[m] = 1.0 - jmask[m]
        micro = tileable_fbm(res, [(16, 0.45), (32, 0.35), (64, 0.20)], 204)
        h_st = np.clip(h_st * 0.8 + micro * 0.25, 0.0, 1.0)
        sr = np.clip(tone * 1.04 + warm * 1.45 + (micro - 0.5) * 0.19, 0.15, 0.85)
        sg = np.clip(tone * 0.99 + warm * 0.65 + (micro - 0.5) * 0.17, 0.15, 0.82)
        sb = np.clip(tone * 0.92 - warm * 0.45 + 0.02 + (micro - 0.5) * 0.15, 0.15, 0.80)
        stone_rgb = np.stack([sr, sg, sb], axis=-1)
        stone_rgb = stone_rgb * (1.0 - 0.74 * joint[..., None]) + np.array([0.15, 0.14, 0.12]) * (0.74 * joint[..., None])
        tex["gneiss"] = {
            "alb": save_jpeg(td, "gneiss_alb", np.clip(stone_rgb * 255, 0, 255).astype(np.uint8), 84),
            "nrm": save_jpeg(td, "gneiss_nrm", height_to_normal(h_st, 5.4), 76),
        }

        # 3) Galvanized brushed steel (crystals / subtle spangle!)
        res = 256
        sp = tileable_fbm(res, [(8, 0.35), (24, 0.35), (64, 0.30)], 305)
        fine = tileable_fbm(res, [(32, 0.5), (96, 0.5)], 306)
        base = 0.62 + 0.16 * sp + 0.06 * (fine - 0.5)
        galv_rgb = np.clip(np.stack([base * 0.97, base * 1.00, base * 1.04], axis=-1) * 255.0, 0, 255).astype(np.uint8)
        tex["galv"] = {
            "alb": save_jpeg(td, "galv_alb", galv_rgb, 78),
            "nrm": save_jpeg(td, "galv_nrm", height_to_normal(sp * 0.6 + fine * 0.4, 1.4), 68),
        }

        # 4) Compacted river gravel pad (for picnic table & overlook terrace)
        res = 256
        gr1 = tileable_fbm(res, [(24, 0.35), (48, 0.35), (96, 0.30)], 407)
        gr2 = tileable_fbm(res, [(12, 0.5), (32, 0.5)], 408)
        val = 0.48 + 0.24 * (gr1 - 0.5) + 0.14 * (gr2 - 0.5)
        gr_rgb = np.clip(np.stack([val * 1.03, val * 1.00, val * 0.94], axis=-1) * 255.0, 0, 255).astype(np.uint8)
        tex["gravel"] = {
            "alb": save_jpeg(td, "gravel_alb", gr_rgb, 78),
            "nrm": save_jpeg(td, "gravel_nrm", height_to_normal(gr1, 3.6), 70),
        }

        # 5) Dark granite/basalt flagstone pavers (overlook alcove floor)
        res = 256
        pgrid = 4
        py = (np.arange(res, dtype=np.float32)[:, None] / res) * pgrid
        px = (np.arange(res, dtype=np.float32)[None, :] / res) * pgrid
        row_i = np.floor(py).astype(np.int32)
        px_s = (px + (row_i % 2) * 0.5) % pgrid
        du = np.minimum(px_s % 1.0, 1.0 - (px_s % 1.0))
        dv = np.minimum(py % 1.0, 1.0 - (py % 1.0))
        pm = np.clip(np.minimum(du / 0.045, dv / 0.045), 0.0, 1.0)
        pn = tileable_fbm(res, [(16, 0.5), (48, 0.5)], 509)
        pv = 0.34 + 0.11 * (pn - 0.5)
        p_rgb = np.stack([pv * 0.96, pv * 0.98, pv * 1.02], axis=-1) * (0.45 + 0.55 * pm[..., None])
        tex["paver"] = {
            "alb": save_jpeg(td, "paver_alb", np.clip(p_rgb * 255, 0, 255).astype(np.uint8), 78),
            "nrm": save_jpeg(td, "paver_nrm", height_to_normal(pm * 0.7 + pn * 0.3, 2.8), 70),
        }

        # 6) Furrowed alpine poplar / willow bark
        res = 256
        nb = tileable_fbm(res, [(8, 0.3), (16, 0.4), (32, 0.3)], 610)
        xx_b = np.arange(res, dtype=np.float32)[None, :] / res
        yy_b = np.arange(res, dtype=np.float32)[:, None] / res
        ridge = 0.5 + 0.5 * np.sin((xx_b * 18.0 + nb * 2.4 + np.sin(yy_b * math.pi * 2.0) * 0.35) * math.pi * 2.0)
        hb = np.clip(ridge * 0.70 + nb * 0.30, 0.0, 1.0)
        br = 0.25 + 0.17 * hb
        bg = 0.23 + 0.15 * hb
        bb = 0.19 + 0.13 * hb
        tex["bark"] = {
            "alb": save_jpeg(td, "bark_alb", np.clip(np.stack([br, bg, bb], axis=-1) * 255, 0, 255).astype(np.uint8), 78),
            "nrm": save_jpeg(td, "bark_nrm", height_to_normal(hb, 5.2), 72),
        }

        # 7) Layered botanical foliage atlas (rich sunlit willow-sage & poplar green, leaf veins/dapple)
        res = 256
        lf1 = tileable_fbm(res, [(6, 0.3), (14, 0.35), (28, 0.35)], 711)
        lf2 = tileable_fbm(res, [(24, 0.5), (64, 0.5)], 712)
        leaf_d = np.clip(lf1 * 0.65 + lf2 * 0.35, 0.0, 1.0)
        # Poplar (rich warm alpine olive-emerald)
        pr = 0.17 + 0.24 * leaf_d
        pg = 0.31 + 0.30 * leaf_d
        pb = 0.12 + 0.12 * leaf_d
        tex["foliage_poplar"] = {
            "alb": save_jpeg(td, "fol_poplar_alb", np.clip(np.stack([pr, pg, pb], axis=-1) * 255, 0, 255).astype(np.uint8), 80),
            "nrm": save_jpeg(td, "fol_poplar_nrm", height_to_normal(lf2, 3.0), 70),
        }
        # Willow (silvery-sage blue-green alpine river willow!)
        wr = 0.22 + 0.25 * leaf_d
        wg = 0.36 + 0.27 * leaf_d
        wb = 0.21 + 0.17 * leaf_d
        tex["foliage_willow"] = {
            "alb": save_jpeg(td, "fol_willow_alb", np.clip(np.stack([wr, wg, wb], axis=-1) * 255, 0, 255).astype(np.uint8), 80),
            "nrm": save_jpeg(td, "fol_willow_nrm", height_to_normal(lf2, 2.8), 70),
        }

        # 8) Crisp SwitzerlandMobility / Valais Signage Textures (512x128 & 256x384)
        # Separate FRONT (pointing right ->) and BACK (pointing left <-) textures so BOTH faces
        # are 100% authentic, left-to-right readable, with Route 1 badge on mast side & arrow on tip!
        def make_blade_tex(name: str, bg: tuple[int, int, int], fg: tuple[int, int, int],
                           border: tuple[int, int, int], badge_num: str | None,
                           title: str, subtitle: str, yellow_tip: bool = False,
                           point_left: bool = False) -> pathlib.Path:
            w, h = 512, 128
            c = np.zeros((h, w, 3), dtype=np.uint8)
            c[:, :] = bg
            b = 6
            c[:b, :] = border
            c[-b:, :] = border
            c[:, :b] = border
            c[:, -b:] = border

            if yellow_tip:
                if not point_left:
                    c[6:122, 434:506] = (246, 246, 246)
                    c[6:44, 434:506] = (202, 28, 34)
                    c[84:122, 434:506] = (202, 28, 34)
                    for py in range(28, 100):
                        dx = 26 - abs(py - 64) * 0.72
                        if dx > 0:
                            c[py, 456:min(502, int(456 + dx))] = (25, 25, 25)
                else:
                    c[6:122, 6:78] = (246, 246, 246)
                    c[6:44, 6:78] = (202, 28, 34)
                    c[84:122, 6:78] = (202, 28, 34)
                    for py in range(28, 100):
                        dx = 26 - abs(py - 64) * 0.72
                        if dx > 0:
                            c[py, max(10, int(56 - dx)):56] = (25, 25, 25)
            else:
                if not point_left:
                    for py in range(34, 94):
                        dx = 26 - abs(py - 64) * 0.90
                        if dx > 0:
                            xe = int(460 + dx)
                            c[py, max(446, xe - 11):min(498, xe)] = fg
                else:
                    for py in range(34, 94):
                        dx = 26 - abs(py - 64) * 0.90
                        if dx > 0:
                            xs = int(52 - dx)
                            c[py, max(14, xs):min(66, xs + 11)] = fg

            if badge_num is not None:
                if not point_left:
                    c[18:110, 18:104] = (246, 246, 246)
                    c[24:104, 24:98] = (200, 28, 34)
                    nw = _text_width(badge_num, 8)
                    _draw_text(c, badge_num, 61 - nw // 2, 36, 8, (250, 250, 250))
                    tx0 = 120
                else:
                    c[18:110, 408:494] = (246, 246, 246)
                    c[24:104, 414:488] = (200, 28, 34)
                    nw = _text_width(badge_num, 8)
                    _draw_text(c, badge_num, 451 - nw // 2, 36, 8, (250, 250, 250))
                    tx0 = 84
            else:
                tx0 = 92 if point_left else 28

            _draw_text(c, title, tx0, 26, 4, fg, gap=1)
            _draw_text(c, subtitle, tx0, 76, 3, fg, gap=1)
            return save_jpeg(td, name, c, 90)

        tex["sign_route1"] = {
            "alb": make_blade_tex("sign_route1", (198, 28, 36), (248, 248, 248), (244, 244, 244),
                                  "1", "RHÔNE ROUTE", "BRIG  54 km", point_left=False)
        }
        tex["sign_route1_back"] = {
            "alb": make_blade_tex("sign_route1_b", (198, 28, 36), (248, 248, 248), (244, 244, 244),
                                  "1", "RHÔNE ROUTE", "BRIG  54 km", point_left=True)
        }
        tex["sign_sion"] = {
            "alb": make_blade_tex("sign_sion", (198, 28, 36), (248, 248, 248), (244, 244, 244),
                                  None, "SION CENTRE", "1.4 km  GARE", point_left=False)
        }
        tex["sign_sion_back"] = {
            "alb": make_blade_tex("sign_sion_b", (198, 28, 36), (248, 248, 248), (244, 244, 244),
                                  None, "SION CENTRE", "1.4 km  GARE", point_left=True)
        }
        tex["sign_tourbillon"] = {
            "alb": make_blade_tex("sign_tourbillon", (234, 190, 26), (22, 22, 22), (38, 38, 36),
                                  None, "TOURBILLON", "VALÈRE 2.2 km", yellow_tip=True, point_left=False)
        }
        tex["sign_tourbillon_back"] = {
            "alb": make_blade_tex("sign_tourbillon_b", (234, 190, 26), (22, 22, 22), (38, 38, 36),
                                  None, "TOURBILLON", "VALÈRE 2.2 km", yellow_tip=True, point_left=True)
        }

        # Confirmation mini plaque (Valais crest + Veloland 1)
        pw, ph = 256, 160
        pc = np.full((ph, pw, 3), (244, 244, 242), dtype=np.uint8)
        pc[:6, :] = (198, 28, 36)
        pc[-6:, :] = (198, 28, 36)
        pc[:, :6] = (198, 28, 36)
        pc[:, -6:] = (198, 28, 36)
        # Split Valais heraldic shield (white left, red right)
        pc[22:102, 24:60] = (248, 248, 248)
        pc[22:102, 60:96] = (198, 28, 36)
        pc[22:25, 24:96] = (40, 40, 40)
        pc[99:102, 24:96] = (40, 40, 40)
        pc[22:102, 24:27] = (40, 40, 40)
        pc[22:102, 93:96] = (40, 40, 40)
        # Simplified Valais stars
        for sy in (34, 52, 70, 88):
            pc[sy - 3:sy + 3, 39:45] = (198, 28, 36)
            pc[sy - 3:sy + 3, 75:81] = (248, 248, 248)
        _draw_text(pc, "VALAIS", 112, 32, 3, (26, 26, 26))
        _draw_text(pc, "SION", 112, 66, 4, (198, 28, 36))
        _draw_text(pc, "VELOLAND 1", 32, 118, 3, (28, 28, 28))
        tex["sign_plaque"] = {"alb": save_jpeg(td, "sign_plaque", pc, 90)}

        # Historic stone kilometer marker plaques (front & back!)
        kw, kh = 256, 384
        kn = tileable_fbm(256, [(16, 0.5), (48, 0.5)], 815)
        kn_strip = np.vstack([kn, kn[:kh - 256]])
        kf = np.full((kh, kw, 3), (206, 204, 196), dtype=np.float32)
        kf = np.clip(kf + (kn_strip[:, :, None] - 0.5) * 26.0, 0, 255).astype(np.uint8)
        kf[:10, :] = (110, 108, 104)
        kf[-10:, :] = (110, 108, 104)
        kf[:, :10] = (110, 108, 104)
        kf[:, -10:] = (110, 108, 104)
        kf[18:366, 18:238] = (224, 222, 214)
        kf[18:24, 18:238] = (86, 84, 80)
        kf[360:366, 18:238] = (86, 84, 80)
        kf[18:366, 18:24] = (86, 84, 80)
        kf[18:366, 232:238] = (86, 84, 80)
        t_w = _text_width("RHÔNE", 5)
        _draw_text(kf, "RHÔNE", 128 - t_w // 2, 48, 5, (32, 34, 36))
        kf[104:112, 42:214] = (176, 32, 36)
        t_km = _text_width("km 78", 6)
        _draw_text(kf, "km 78", 128 - t_km // 2, 142, 6, (28, 30, 32))
        t_el = _text_width("483 m", 4)
        _draw_text(kf, "483 m", 128 - t_el // 2, 228, 4, (58, 60, 62))
        # Subtle alpine chevron
        kf[286:292, 66:190] = (86, 88, 92)
        t_vs = _text_width("VS • SION", 3)
        _draw_text(kf, "VS • SION", 128 - t_vs // 2, 312, 3, (176, 32, 36))
        tex["km_front"] = {"alb": save_jpeg(td, "km_front", kf, 88)}

        kb = np.full((kh, kw, 3), (212, 210, 202), dtype=np.float32)
        kb = np.clip(kb + (kn_strip[:, :, None] - 0.5) * 22.0, 0, 255).astype(np.uint8)
        kb[:10, :] = (110, 108, 104)
        kb[-10:, :] = (110, 108, 104)
        kb[:, :10] = (110, 108, 104)
        kb[:, -10:] = (110, 108, 104)
        # Small Valais shield on back
        kb[56:156, 88:128] = (248, 248, 248)
        kb[56:156, 128:168] = (190, 32, 36)
        kb[56:60, 88:168] = (40, 40, 40)
        kb[152:156, 88:168] = (40, 40, 40)
        kb[56:156, 88:92] = (40, 40, 40)
        kb[56:156, 164:168] = (40, 40, 40)
        tw1 = _text_width("VALAIS", 5)
        _draw_text(kb, "VALAIS", 128 - tw1 // 2, 198, 5, (32, 34, 36))
        tw2 = _text_width("R3 DIGUE", 3)
        _draw_text(kb, "R3 DIGUE", 128 - tw2 // 2, 266, 3, (176, 32, 36))
        tw3 = _text_width("SION", 5)
        _draw_text(kb, "SION", 128 - tw3 // 2, 304, 5, (32, 34, 36))
        tex["km_back"] = {"alb": save_jpeg(td, "km_back", kb, 88)}

        # Overlook interpretive rail plaque
        ow, oh = 512, 192
        oc = np.full((oh, ow, 3), (38, 46, 52), dtype=np.uint8)
        oc[:8, :] = (198, 178, 140)
        oc[-8:, :] = (198, 178, 140)
        oc[:, :8] = (198, 178, 140)
        oc[:, -8:] = (198, 178, 140)
        _draw_text(oc, "BERGES DU RHÔNE", 30, 26, 4, (240, 232, 214))
        oc[72:76, 30:482] = (198, 178, 140)
        _draw_text(oc, "SION • ALT 483m", 30, 96, 3, (218, 224, 228))
        _draw_text(oc, "PROJET R3 VALAIS", 30, 136, 3, (176, 200, 184))
        tex["overlook_plaque"] = {"alb": save_jpeg(td, "overlook_plaque", oc, 88)}

        return tex

    # -----------------------------------------------------------------------
    # Material factory (strictly doubleSided=false, embedded PBR maps)
    # -----------------------------------------------------------------------

    def make_pbr_mat(name: str, alb_path: pathlib.Path | None = None, nrm_path: pathlib.Path | None = None,
                     base_color=(0.7, 0.7, 0.7, 1.0), metallic: float = 0.0, roughness: float = 0.75,
                     nrm_strength: float = 0.9, tint=(1.0, 1.0, 1.0)) -> bpy.types.Material:
        mat = bpy.data.materials.new(name)
        mat.use_nodes = True
        mat.use_backface_culling = True  # exports doubleSided=false!
        nt = mat.node_tree
        nt.nodes.clear()
        out = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])

        if alb_path is not None:
            img = bpy.data.images.load(str(alb_path), check_existing=True)
            img.pack()
            tn = nt.nodes.new("ShaderNodeTexImage")
            tn.image = img
            if tint != (1.0, 1.0, 1.0):
                mul = nt.nodes.new("ShaderNodeMix")
                mul.data_type = "RGBA"
                mul.blend_type = "MULTIPLY"
                mul.inputs["Factor"].default_value = 1.0
                mul.inputs["B"].default_value = (tint[0], tint[1], tint[2], 1.0)
                nt.links.new(tn.outputs["Color"], mul.inputs["A"])
                nt.links.new(mul.outputs["Result"], bsdf.inputs["Base Color"])
            else:
                nt.links.new(tn.outputs["Color"], bsdf.inputs["Base Color"])
        else:
            bsdf.inputs["Base Color"].default_value = base_color

        if nrm_path is not None:
            ni = bpy.data.images.load(str(nrm_path), check_existing=True)
            ni.colorspace_settings.name = "Non-Color"
            ni.pack()
            tn_n = nt.nodes.new("ShaderNodeTexImage")
            tn_n.image = ni
            nmap = nt.nodes.new("ShaderNodeNormalMap")
            nmap.inputs["Strength"].default_value = nrm_strength
            nt.links.new(tn_n.outputs["Color"], nmap.inputs["Color"])
            nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])
        return mat

    def build_materials(tex: dict[str, dict[str, pathlib.Path]]) -> dict[str, bpy.types.Material]:
        return {
            "larch": make_pbr_mat("LarchTimber", tex["larch"]["alb"], tex["larch"]["nrm"], roughness=0.78, nrm_strength=0.95),
            "larch_dark": make_pbr_mat("LarchDark", tex["larch"]["alb"], tex["larch"]["nrm"], roughness=0.82, nrm_strength=0.95, tint=(0.76, 0.72, 0.68)),
            "gneiss": make_pbr_mat("ValaisGneiss", tex["gneiss"]["alb"], tex["gneiss"]["nrm"], roughness=0.88, nrm_strength=1.15),
            "coping": make_pbr_mat("GraniteCoping", tex["gneiss"]["alb"], tex["gneiss"]["nrm"], roughness=0.82, nrm_strength=0.55, tint=(1.12, 1.10, 1.06)),
            "galv": make_pbr_mat("GalvanizedSteel", tex["galv"]["alb"], tex["galv"]["nrm"], metallic=0.84, roughness=0.38, nrm_strength=0.45),
            "dark_steel": make_pbr_mat("DarkCastSteel", base_color=(0.14, 0.16, 0.18, 1.0), metallic=0.82, roughness=0.42),
            "cable": make_pbr_mat("StainlessCable", base_color=(0.72, 0.75, 0.78, 1.0), metallic=0.92, roughness=0.28),
            "gravel": make_pbr_mat("RiverGravel", tex["gravel"]["alb"], tex["gravel"]["nrm"], roughness=0.95, nrm_strength=0.95),
            "paver": make_pbr_mat("BasaltPaver", tex["paver"]["alb"], tex["paver"]["nrm"], roughness=0.84, nrm_strength=0.85),
            "bark": make_pbr_mat("PoplarBark", tex["bark"]["alb"], tex["bark"]["nrm"], roughness=0.93, nrm_strength=1.35),
            "fol_poplar": make_pbr_mat("PoplarFoliage", tex["foliage_poplar"]["alb"], tex["foliage_poplar"]["nrm"], roughness=0.72, nrm_strength=0.65),
            "fol_poplar_sun": make_pbr_mat("PoplarFoliageSun", tex["foliage_poplar"]["alb"], tex["foliage_poplar"]["nrm"], roughness=0.68, nrm_strength=0.6, tint=(1.22, 1.24, 0.92)),
            "fol_willow": make_pbr_mat("WillowFoliage", tex["foliage_willow"]["alb"], tex["foliage_willow"]["nrm"], roughness=0.74, nrm_strength=0.65),
            "sedge": make_pbr_mat("RiverSedge", base_color=(0.24, 0.34, 0.14, 1.0), roughness=0.88),
            "enamel_green": make_pbr_mat("ThermosGreen", base_color=(0.11, 0.27, 0.18, 1.0), metallic=0.25, roughness=0.34),
            "map_red": make_pbr_mat("SwissMapRed", base_color=(0.74, 0.14, 0.16, 1.0), roughness=0.68),
            "reflector": make_pbr_mat("ReflectorBand", base_color=(0.90, 0.92, 0.95, 1.0), metallic=0.35, roughness=0.18),
            "sign_route1": make_pbr_mat("SignRoute1", tex["sign_route1"]["alb"], roughness=0.36),
            "sign_route1_back": make_pbr_mat("SignRoute1Back", tex["sign_route1_back"]["alb"], roughness=0.36),
            "sign_sion": make_pbr_mat("SignSion", tex["sign_sion"]["alb"], roughness=0.36),
            "sign_sion_back": make_pbr_mat("SignSionBack", tex["sign_sion_back"]["alb"], roughness=0.36),
            "sign_tourbillon": make_pbr_mat("SignTourbillon", tex["sign_tourbillon"]["alb"], roughness=0.38),
            "sign_tourbillon_back": make_pbr_mat("SignTourbillonBack", tex["sign_tourbillon_back"]["alb"], roughness=0.38),
            "sign_plaque": make_pbr_mat("SignPlaque", tex["sign_plaque"]["alb"], roughness=0.38),
            "km_front": make_pbr_mat("KmFront", tex["km_front"]["alb"], roughness=0.82),
            "km_back": make_pbr_mat("KmBack", tex["km_back"]["alb"], roughness=0.82),
            "overlook_plaque": make_pbr_mat("OverlookPlaque", tex["overlook_plaque"]["alb"], roughness=0.40),
        }

    # -----------------------------------------------------------------------
    # Geometry Builder (Godot Y-up coordinates converted cleanly to Blender Z-up)
    # -----------------------------------------------------------------------

    class SolidBuilder:
        def __init__(self, mats: dict[str, bpy.types.Material]) -> None:
            self.mats = mats
            self.bm = bmesh.new()
            self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
            self.mat_order: list[str] = []
            self.mat_map: dict[str, int] = {}

        def mid(self, name: str) -> int:
            if name not in self.mat_map:
                self.mat_map[name] = len(self.mat_order)
                self.mat_order.append(name)
            return self.mat_map[name]

        def _box_uv(self, faces: list, scale: float = 0.7) -> None:
            uv_l = self.uv_layer
            for f in faces:
                f.normal_update()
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

        def add_box(self, size: Sequence[float], center: Sequence[float], mat: str,
                    rot_deg: Sequence[float] = (0.0, 0.0, 0.0), bevel: float = 0.0,
                    uv_scale: float = 0.7) -> list:
            sx, sy, sz = float(size[0]), float(size[1]), float(size[2])
            xf = make_xf_godot(center, rot_deg)
            cs = [
                (-sx * 0.5, -sy * 0.5, -sz * 0.5),
                ( sx * 0.5, -sy * 0.5, -sz * 0.5),
                ( sx * 0.5,  sy * 0.5, -sz * 0.5),
                (-sx * 0.5,  sy * 0.5, -sz * 0.5),
                (-sx * 0.5, -sy * 0.5,  sz * 0.5),
                ( sx * 0.5, -sy * 0.5,  sz * 0.5),
                ( sx * 0.5,  sy * 0.5,  sz * 0.5),
                (-sx * 0.5,  sy * 0.5,  sz * 0.5),
            ]
            verts = [self.bm.verts.new(g2b(xf @ Vector(c))) for c in cs]
            quads = [(0, 3, 2, 1), (4, 5, 6, 7), (0, 1, 5, 4), (2, 3, 7, 6), (0, 4, 7, 3), (1, 2, 6, 5)]
            mi = self.mid(mat)
            faces = []
            for q in quads:
                f = self.bm.faces.new([verts[i] for i in q])
                f.material_index = mi
                faces.append(f)
            bmesh.ops.recalc_face_normals(self.bm, faces=faces)
            if bevel > 0.0:
                edges = list({e for f in faces for e in f.edges})
                res = bmesh.ops.bevel(self.bm, geom=edges, offset=bevel, segments=1, affect="EDGES", clamp_overlap=True)
                faces = [f for f in (set(faces) | set(res.get("faces", []))) if f.is_valid]
                for f in faces:
                    f.material_index = mi
            self._box_uv(faces, scale=uv_scale)
            return faces

        def add_cylinder(self, radius_b: float, radius_t: float, height: float, center: Sequence[float],
                         mat: str, segs: int = 10, rot_deg: Sequence[float] = (0.0, 0.0, 0.0),
                         uv_scale: float = 0.85, smooth: bool = False) -> list:
            xf = make_xf_godot(center, rot_deg)
            hy = height * 0.5
            bot, top = [], []
            for i in range(segs):
                a = i * (2.0 * math.pi / segs)
                ca, sa = math.cos(a), math.sin(a)
                bot.append(self.bm.verts.new(g2b(xf @ Vector((ca * radius_b, -hy, sa * radius_b)))))
                top.append(self.bm.verts.new(g2b(xf @ Vector((ca * radius_t, hy, sa * radius_t)))))
            mi = self.mid(mat)
            faces = []
            for i in range(segs):
                j = (i + 1) % segs
                f = self.bm.faces.new([bot[i], bot[j], top[j], top[i]])
                f.material_index = mi
                f.smooth = smooth
                faces.append(f)
            fb = self.bm.faces.new(list(reversed(bot)))
            fb.material_index = mi
            ft = self.bm.faces.new(top)
            ft.material_index = mi
            faces.extend([fb, ft])
            bmesh.ops.recalc_face_normals(self.bm, faces=faces)
            self._box_uv(faces, scale=uv_scale)
            return faces

        def add_tube_segment(self, p0: Sequence[float], p1: Sequence[float], r0: float, r1: float,
                             mat: str, segs: int = 8, smooth: bool = True, uv_scale: float = 1.0) -> list:
            v0 = Vector((float(p0[0]), float(p0[1]), float(p0[2])))
            v1 = Vector((float(p1[0]), float(p1[1]), float(p1[2])))
            d = v1 - v0
            length = d.length
            if length < 1e-5:
                return []
            up = d / length
            ref = Vector((0, 0, 1)) if abs(up.z) < 0.9 else Vector((1, 0, 0))
            t = up.cross(ref).normalized()
            b = up.cross(t).normalized()
            ring0, ring1 = [], []
            for i in range(segs):
                a = i * (2.0 * math.pi / segs)
                off = t * math.cos(a) + b * math.sin(a)
                ring0.append(self.bm.verts.new(g2b(v0 + off * r0)))
                ring1.append(self.bm.verts.new(g2b(v1 + off * r1)))
            mi = self.mid(mat)
            faces = []
            for i in range(segs):
                j = (i + 1) % segs
                f = self.bm.faces.new([ring0[i], ring0[j], ring1[j], ring1[i]])
                f.material_index = mi
                f.smooth = smooth
                faces.append(f)
            f0 = self.bm.faces.new(list(reversed(ring0)))
            f1 = self.bm.faces.new(ring1)
            f0.material_index = mi
            f1.material_index = mi
            faces.extend([f0, f1])
            bmesh.ops.recalc_face_normals(self.bm, faces=faces)
            self._box_uv(faces, scale=uv_scale)
            return faces

        def add_uv_panel(self, width: float, height: float, depth: float, center: Sequence[float],
                         mat_front: str, mat_edge: str, rot_deg: Sequence[float] = (0.0, 0.0, 0.0),
                         mat_back: str | None = None, flip_front_u: bool = False) -> None:
            """Closed thin sign panel with explicit outward normals and NON-MIRRORED front/back UVs!
            Never calls recalc_face_normals on open quads. Back (-Z) flips U -> 1 - U so text reads
            left-to-right from BOTH viewing sides.
            """
            hw, hh, hd = width * 0.5, height * 0.5, depth * 0.5
            xf = make_xf_godot(center, rot_deg)
            uv_l = self.uv_layer
            mi_f = self.mid(mat_front)
            mi_b = self.mid(mat_back if mat_back else mat_front)
            mi_e = self.mid(mat_edge)

            # Front (+Z in Godot space) corners in CCW order viewed from +Z: BL, BR, TR, TL
            f_local = [(-hw, -hh, hd), (hw, -hh, hd), (hw, hh, hd), (-hw, hh, hd)]
            b_local = [(-hw, -hh, -hd), (hw, -hh, -hd), (hw, hh, -hd), (-hw, hh, -hd)]
            vf = [self.bm.verts.new(g2b(xf @ Vector(c))) for c in f_local]
            vb = [self.bm.verts.new(g2b(xf @ Vector(c))) for c in b_local]

            f_front = self.bm.faces.new([vf[0], vf[1], vf[2], vf[3]])
            f_front.material_index = mi_f
            f_uvs = [(1.0, 0.0), (0.0, 0.0), (0.0, 1.0), (1.0, 1.0)] if flip_front_u else [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
            for l, uv in zip(f_front.loops, f_uvs):
                l[uv_l].uv = uv

            # Back (-Z in Godot space) viewed from -Z: BR is on viewer's LEFT, BL on viewer's RIGHT!
            # Order CCW viewed from -Z: (1, 0, 3, 2) -> U=0 at local +X (viewer's left), U=1 at local -X (viewer's right)!
            f_back = self.bm.faces.new([vb[1], vb[0], vb[3], vb[2]])
            f_back.material_index = mi_b
            b_uvs = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
            for l, uv in zip(f_back.loops, b_uvs):
                l[uv_l].uv = uv

            # Side rim quads closing the panel (verified outward!)
            sides = [
                (vf[0], vb[0], vb[1], vf[1]),  # bottom
                (vf[2], vb[2], vb[3], vf[3]),  # top
                (vb[0], vf[0], vf[3], vb[3]),  # left (-X)
                (vf[1], vb[1], vb[2], vf[2]),  # right (+X)
            ]
            s_faces = []
            for q in sides:
                sf = self.bm.faces.new(list(q))
                sf.material_index = mi_e
                s_faces.append(sf)
            # Verify normals mathematically on front/back (NEVER flip UV-assigned quads blindly!)
            f_front.normal_update()
            exp_f = (xf.to_3x3() @ Vector((0, 0, 1))).normalized()
            exp_fg = g2b(exp_f)
            if f_front.normal.dot(exp_fg) < 0.0:
                f_front.normal_flip()
            f_back.normal_update()
            if f_back.normal.dot(-exp_fg) < 0.0:
                f_back.normal_flip()
            self._box_uv(s_faces, scale=1.5)

        def add_pointer_blade(self, length: float, height: float, depth: float, tip_len: float,
                              center: Sequence[float], mat_face: str, mat_edge: str,
                              rot_deg: Sequence[float] = (0.0, 0.0, 0.0),
                              mat_back: str | None = None) -> None:
            """Closed pointed cycling/hiking signpost blade pointing toward +X with explicit
            non-mirrored UVs on front (+Z) and back (-Z).
            """
            hw = length * 0.5
            hh = height * 0.5
            hd = depth * 0.5
            x_sh = hw - tip_len
            xf = make_xf_godot(center, rot_deg)
            uv_l = self.uv_layer
            mi_f = self.mid(mat_face)
            mi_b = self.mid(mat_back if mat_back else mat_face)
            mi_e = self.mid(mat_edge)

            # Pentagon outline in XY (pointing +X): BL, shoulderB, tip, shoulderT, TL
            pts2 = [(-hw, -hh), (x_sh, -hh), (hw, 0.0), (x_sh, hh), (-hw, hh)]
            vf = [self.bm.verts.new(g2b(xf @ Vector((px, py, hd)))) for px, py in pts2]
            vb = [self.bm.verts.new(g2b(xf @ Vector((px, py, -hd)))) for px, py in pts2]

            f_front = self.bm.faces.new(vf)
            f_front.material_index = mi_f
            for l, (px, py) in zip(f_front.loops, pts2):
                l[uv_l].uv = ((px + hw) / max(length, 1e-4), (py + hh) / max(height, 1e-4))

            # Back face reversed order (CCW viewed from -Z), U flipped so text never mirrors!
            f_back = self.bm.faces.new(list(reversed(vb)))
            f_back.material_index = mi_b
            for l, (px, py) in zip(f_back.loops, reversed(pts2)):
                u = 1.0 - (px + hw) / max(length, 1e-4)
                l[uv_l].uv = (u, (py + hh) / max(height, 1e-4))

            s_faces = []
            n = len(pts2)
            for i in range(n):
                j = (i + 1) % n
                sf = self.bm.faces.new([vf[i], vb[i], vb[j], vf[j]])
                sf.material_index = mi_e
                s_faces.append(sf)

            f_front.normal_update()
            exp_fg = g2b((xf.to_3x3() @ Vector((0, 0, 1))).normalized())
            if f_front.normal.dot(exp_fg) < 0.0:
                f_front.normal_flip()
            f_back.normal_update()
            if f_back.normal.dot(-exp_fg) < 0.0:
                f_back.normal_flip()
            self._box_uv(s_faces, scale=2.0)

        def add_tapered_frond_tuft(self, center: Sequence[float], radius_xz: float, height: float,
                                   mat: str, rng: random.Random, tilt_deg: Sequence[float] = (0, 0, 0),
                                   lobes: int = 7, flatten: float = 1.0) -> None:
            """Sculpted organic jagged botanical foliage tuft (NOT a smooth sphere!).
            Creates pinched angular crown lobes with vertical serration and crisp facet shading
            so trees read authentically as alpine poplar/willow leaf sprays.
            """
            xf = make_xf_godot(center, tilt_deg)
            mi = self.mid(mat)
            uv_l = self.uv_layer

            # Build 3 angular pinched rings + pointed top/bottom tips
            rings = []
            ring_specs = [
                (-height * 0.42, 0.56, 0.0),
                (-height * 0.06, 1.00, 0.22),
                ( height * 0.28, 0.72, -0.18),
            ]
            for ry, rs, ph in ring_specs:
                ring = []
                for i in range(lobes):
                    a = ph + i * (2.0 * math.pi / lobes) + rng.uniform(-0.14, 0.14)
                    # Alternate lobe flare & notch pinch for crisp botanical silhouette!
                    r_mod = rng.uniform(0.76, 1.18) * (1.16 if i % 2 == 0 else 0.74)
                    rx = math.cos(a) * radius_xz * rs * r_mod
                    rz = math.sin(a) * radius_xz * rs * r_mod * flatten
                    ry_j = ry + rng.uniform(-height * 0.08, height * 0.08)
                    ring.append(self.bm.verts.new(g2b(xf @ Vector((rx, ry_j, rz)))))
                rings.append(ring)
            v_bot = self.bm.verts.new(g2b(xf @ Vector((rng.uniform(-0.08, 0.08), -height * 0.55, rng.uniform(-0.08, 0.08)))))
            v_top = self.bm.verts.new(g2b(xf @ Vector((rng.uniform(-0.08, 0.08), height * 0.58, rng.uniform(-0.08, 0.08)))))

            faces = []
            for i in range(lobes):
                j = (i + 1) % lobes
                f_b = self.bm.faces.new([v_bot, rings[0][j], rings[0][i]])
                f_b.material_index = mi
                faces.append(f_b)
                for r_idx in range(len(rings) - 1):
                    # Triangulate jaggedly so facets catch sunlight like layered leaf sprays
                    f1 = self.bm.faces.new([rings[r_idx][i], rings[r_idx][j], rings[r_idx + 1][j]])
                    f2 = self.bm.faces.new([rings[r_idx][i], rings[r_idx + 1][j], rings[r_idx + 1][i]])
                    f1.material_index = mi
                    f2.material_index = mi
                    faces.extend([f1, f2])
                f_t = self.bm.faces.new([rings[-1][i], rings[-1][j], v_top])
                f_t.material_index = mi
                faces.append(f_t)
            bmesh.ops.recalc_face_normals(self.bm, faces=faces)
            for f in faces:
                f.smooth = False
                for l in f.loops:
                    co = l.vert.co
                    l[uv_l].uv = ((co.x + co.y) * 0.52, co.z * 0.52)

        def add_leaf_blade_spray(self, origin: Sequence[float], length: float, width: float,
                                 mat: str, rot_deg: Sequence[float]) -> None:
            """Closed ultra-thin curved diamond botanical spray (front & back faces, doubleSided=false safe!)."""
            xf = make_xf_godot(origin, rot_deg)
            mi = self.mid(mat)
            t = 0.032
            pts = [
                (0.0, 0.0, 0.0),
                (width * 0.5, length * 0.36, 0.04),
                (0.0, length, -0.06),
                (-width * 0.5, length * 0.36, 0.04),
            ]
            vf = [self.bm.verts.new(g2b(xf @ Vector((px, py, pz + t * 0.5)))) for px, py, pz in pts]
            vb = [self.bm.verts.new(g2b(xf @ Vector((px, py, pz - t * 0.5)))) for px, py, pz in pts]
            faces = [
                self.bm.faces.new(vf),
                self.bm.faces.new(list(reversed(vb))),
            ]
            for i in range(4):
                j = (i + 1) % 4
                faces.append(self.bm.faces.new([vf[i], vb[i], vb[j], vf[j]]))
            for f in faces:
                f.material_index = mi
            bmesh.ops.recalc_face_normals(self.bm, faces=faces)
            self._box_uv(faces, scale=0.8)

        def finish(self, name: str) -> bpy.types.Object:
            mesh = bpy.data.meshes.new(name)
            self.bm.normal_update()
            self.bm.to_mesh(mesh)
            self.bm.free()
            obj = bpy.data.objects.new(name, mesh)
            bpy.context.scene.collection.objects.link(obj)
            for mname in self.mat_order:
                obj.data.materials.append(self.mats[mname])
            return obj

    # -----------------------------------------------------------------------
    # 6 High-Craft Sion Rhone Riverfront Promenade Props
    # -----------------------------------------------------------------------

    def build_railing_6m(mats) -> bpy.types.Object:
        sb = SolidBuilder(mats)
        # Stone end piers at x = -3.0, +3.0 (buried -0.35m skirt so zero float on levee!)
        for px in (-3.0, 3.0):
            sb.add_box((0.46, 1.38, 0.46), (px, 0.34, 0.0), "gneiss", bevel=0.015, uv_scale=0.65)
            # Stepped plinth collar
            sb.add_box((0.52, 0.38, 0.52), (px, -0.16, 0.0), "gneiss", bevel=0.015, uv_scale=0.65)
            # Chamfered granite coping cap + overhang reveal
            sb.add_box((0.54, 0.09, 0.54), (px, 1.075, 0.0), "coping", bevel=0.02, uv_scale=0.75)
            sb.add_box((0.44, 0.04, 0.44), (px, 1.02, 0.0), "dark_steel")
            # Galvanized side bracket collars mounting rails into piers
            sgn = 1.0 if px < 0 else -1.0
            for cy in (0.28, 0.52, 0.76, 0.96):
                sb.add_box((0.06, 0.09, 0.14), (px + sgn * 0.23, cy, 0.0), "dark_steel", bevel=0.006)
        # Intermediate galvanized steel H-posts with bolted anchor plates
        for ix in (-1.5, 0.0, 1.5):
            sb.add_box((0.20, 0.026, 0.22), (ix, 0.013, 0.0), "dark_steel", bevel=0.004)
            sb.add_box((0.18, 0.18, 0.20), (ix, -0.09, 0.0), "coping", bevel=0.012)  # concrete pad footing
            for bx in (-0.065, 0.065):
                for bz in (-0.07, 0.07):
                    sb.add_cylinder(0.012, 0.012, 0.022, (ix + bx, 0.036, bz), "galv", segs=6)
            # Slender post flange + web
            sb.add_box((0.065, 0.99, 0.08), (ix, 0.52, 0.0), "galv", bevel=0.006, uv_scale=1.2)
            sb.add_box((0.09, 0.06, 0.11), (ix, 0.985, 0.0), "dark_steel", bevel=0.005)
        # Warm weathered alpine larch top handrail (continuous chamfered beam spanning 5.54m)
        sb.add_box((5.58, 0.068, 0.138), (0.0, 1.045, 0.0), "larch", bevel=0.014, uv_scale=0.52)
        sb.add_box((5.54, 0.036, 0.064), (0.0, 0.998, 0.0), "dark_steel", bevel=0.004)
        # Lower horizontal larch rub rail
        sb.add_box((5.54, 0.048, 0.085), (0.0, 0.28, 0.0), "larch_dark", bevel=0.008, uv_scale=0.55)
        # 3 taut horizontal stainless steel tension cables + turnbuckle ferrules
        for cy in (0.48, 0.65, 0.82):
            sb.add_tube_segment((-2.77, cy, 0.0), (2.77, cy, 0.0), 0.011, 0.011, "cable", segs=6)
            for tx in (-2.55, 2.55):
                sb.add_tube_segment((tx - 0.09, cy, 0.0), (tx + 0.09, cy, 0.0), 0.020, 0.020, "galv", segs=6)
        return sb.finish("rhone_larch_steel_railing_6m")

    def build_picnic_set(mats) -> bpy.types.Object:
        sb = SolidBuilder(mats)
        # Compacted gravel pad framed by chamfered Valais gneiss kerbstone (buried skirt -0.22m!)
        sb.add_box((3.24, 0.24, 2.84), (0.0, -0.09, 0.0), "gravel", bevel=0.015, uv_scale=0.55)
        for sz in (-1.42, 1.42):
            sb.add_box((3.42, 0.28, 0.14), (0.0, -0.09, sz), "coping", bevel=0.016, uv_scale=0.7)
        for sx in (-1.64, 1.64):
            sb.add_box((0.14, 0.28, 2.74), (sx, -0.09, 0.0), "coping", bevel=0.016, uv_scale=0.7)

        # Heavy galvanized steel A-frame legs (two trestles at x = -0.86, +0.86)
        for lx in (-0.86, 0.86):
            # Foot bars resting firmly on gravel pad (y=0.03)
            sb.add_box((0.12, 0.03, 1.88), (lx, 0.045, 0.0), "dark_steel", bevel=0.004)
            # Angled A-legs
            sb.add_tube_segment((lx, 0.05, -0.46), (lx, 0.74, -0.26), 0.042, 0.038, "galv", segs=6, smooth=False)
            sb.add_tube_segment((lx, 0.05,  0.46), (lx, 0.74,  0.26), 0.042, 0.038, "galv", segs=6, smooth=False)
            # Bench outrigger beams (cantilevered cleanly!)
            sb.add_box((0.065, 0.058, 1.94), (lx, 0.42, 0.0), "galv", bevel=0.006)
            # Tabletop crossbar
            sb.add_box((0.065, 0.055, 0.84), (lx, 0.735, 0.0), "galv", bevel=0.006)
        # Longitudinal tie beam
        sb.add_box((1.72, 0.05, 0.06), (0.0, 0.42, 0.0), "dark_steel", bevel=0.004)
        # Diagonal underside braces
        sb.add_tube_segment((-0.86, 0.42, 0.0), (-0.42, 0.73, 0.0), 0.022, 0.022, "dark_steel", segs=6)
        sb.add_tube_segment((0.86, 0.42, 0.0), (0.42, 0.73, 0.0), 0.022, 0.022, "dark_steel", segs=6)

        # Alpine larch slatted tabletop (5 thick beveled planks, 2.38 m span)
        for i in range(5):
            pz = -0.36 + i * 0.18
            sb.add_box((2.38, 0.052, 0.162), (0.0, 0.79, pz), "larch", bevel=0.008, uv_scale=0.55)
        for ex in (-1.08, 1.08):
            sb.add_box((0.06, 0.05, 0.84), (ex, 0.74, 0.0), "larch_dark", bevel=0.006)

        # Twin attached alpine larch slatted benches (3 planks per side)
        for side in (-1.0, 1.0):
            bz_c = side * 0.82
            for j in (-1, 0, 1):
                sb.add_box((2.38, 0.048, 0.122), (0.0, 0.47, bz_c + j * 0.136), "larch", bevel=0.008, uv_scale=0.55)

        # Subtle storytelling accents: Swiss green enamel thermos + folded red cycling map
        sb.add_cylinder(0.046, 0.046, 0.24, (0.68, 0.936, -0.14), "enamel_green", segs=10, smooth=True)
        sb.add_cylinder(0.048, 0.044, 0.055, (0.68, 1.075, -0.14), "galv", segs=10, smooth=True)
        sb.add_box((0.26, 0.016, 0.18), (0.44, 0.824, -0.04), "map_red", rot_deg=(0.0, 18.0, 0.0), bevel=0.003)
        sb.add_box((0.12, 0.018, 0.16), (0.41, 0.826, -0.04), "reflector", rot_deg=(0.0, 18.0, 0.0), bevel=0.002)
        return sb.finish("rhone_timber_picnic_set")

    def build_cycling_signpost(mats) -> bpy.types.Object:
        sb = SolidBuilder(mats)
        # Chamfered granite foundation collar (buried -0.28m)
        sb.add_box((0.46, 0.34, 0.46), (0.0, -0.11, 0.0), "coping", bevel=0.02, uv_scale=0.8)
        sb.add_cylinder(0.11, 0.09, 0.12, (0.0, 0.10, 0.0), "dark_steel", segs=10)
        # Main tubular galvanized steel mast (3.08m height)
        sb.add_cylinder(0.044, 0.042, 3.06, (0.0, 1.56, 0.0), "galv", segs=12, smooth=True)
        # Finial rain cap
        sb.add_cylinder(0.058, 0.022, 0.075, (0.0, 3.12, 0.0), "dark_steel", segs=12)

        # Confirmation mini plaques mounted cleanly front & rear of mast (mast sits between them!)
        sb.add_box((0.08, 0.16, 0.12), (0.0, 1.88, 0.0), "dark_steel")
        sb.add_uv_panel(0.32, 0.21, 0.020, (0.0, 1.88, 0.068), "sign_plaque", "dark_steel")
        sb.add_uv_panel(0.32, 0.21, 0.020, (0.0, 1.88, -0.068), "sign_plaque", "dark_steel")

        # 3 angled directional pointer blades — offset cleanly outside clamp bracket so zero text clips!
        # Dedicated back-face textures keep Route 1 badge on mast side & arrows at tip on BOTH sides!
        blades = [
            (2.86, 0.0,   1.04, 0.25, "sign_route1",     "sign_route1_back"),
            (2.55, 180.0, 0.98, 0.24, "sign_sion",       "sign_sion_back"),
            (2.24, 18.0,  0.98, 0.23, "sign_tourbillon", "sign_tourbillon_back"),
        ]
        for by, yaw_deg, blen, bh, mat_f, mat_b in blades:
            sb.add_cylinder(0.058, 0.058, 0.10, (0.0, by, 0.0), "dark_steel", segs=10)
            rad = math.radians(yaw_deg)
            off = blen * 0.50 + 0.048
            cx = math.cos(rad) * off
            cz = -math.sin(rad) * off
            sb.add_pointer_blade(blen, bh, 0.030, 0.14, (cx, by, cz), mat_f, "galv",
                                 rot_deg=(0.0, yaw_deg, 0.0), mat_back=mat_b)
        return sb.finish("rhone_cycling_signpost")

    def build_stone_timber_overlook(mats) -> bpy.types.Object:
        sb = SolidBuilder(mats)
        # Raised basalt flagstone riverfront overlook deck (buried -0.35m skirt!)
        sb.add_box((4.46, 0.48, 2.38), (0.0, -0.11, 0.0), "paver", bevel=0.02, uv_scale=0.58)
        # Front overhanging granite kerb facing the Rhone (+Z)
        sb.add_box((4.62, 0.50, 0.20), (0.0, -0.10, 1.24), "coping", bevel=0.022, uv_scale=0.65)
        # Rear low Valais gneiss alcove backdrop wall (curved-feel 3-segment wing enclosure!)
        sb.add_box((3.20, 1.18, 0.36), (0.0, 0.28, -1.04), "gneiss", bevel=0.018, uv_scale=0.62)
        sb.add_box((3.32, 0.09, 0.44), (0.0, 0.90, -1.04), "coping", bevel=0.018, uv_scale=0.7)
        # Angled flanking wing cheek walls terminating cleanly inside rear wall & front piers!
        for sgn in (-1.0, 1.0):
            # Span from (sgn*1.52, -1.04) to (sgn*2.18, 0.42): length ~1.60m, yaw ~ +-65.7 deg
            dx_w = sgn * (2.18 - 1.52)
            dz_w = 0.42 - (-1.04)
            wlen = math.hypot(dx_w, dz_w)
            wyaw = math.degrees(math.atan2(-dz_w, dx_w))
            wcx, wcz = sgn * 1.85, -0.31
            sb.add_box((wlen, 1.04, 0.34), (wcx, 0.22, wcz), "gneiss", rot_deg=(0.0, wyaw, 0.0), bevel=0.016, uv_scale=0.65)
            sb.add_box((wlen + 0.06, 0.085, 0.42), (wcx, 0.77, wcz), "coping", rot_deg=(0.0, wyaw, 0.0), bevel=0.018, uv_scale=0.7)
            # Low stone pier at front corners with brushed-steel cap finial
            sb.add_box((0.44, 1.12, 0.44), (sgn * 2.18, 0.27, 0.42), "gneiss", bevel=0.016, uv_scale=0.68)
            sb.add_box((0.50, 0.09, 0.50), (sgn * 2.18, 0.86, 0.42), "coping", bevel=0.018, uv_scale=0.72)

        # Warm weathered alpine larch slatted panoramic bench facing +Z (the river!)
        for bx in (-1.30, -0.42, 0.42, 1.30):
            sb.add_box((0.06, 0.40, 0.48), (bx, 0.30, -0.56), "dark_steel", bevel=0.005)
            sb.add_box((0.06, 0.56, 0.06), (bx, 0.72, -0.78), "dark_steel", rot_deg=(-14.0, 0.0, 0.0), bevel=0.004)
        for j in range(4):
            sb.add_box((3.10, 0.048, 0.11), (0.0, 0.52, -0.72 + j * 0.125), "larch", bevel=0.008, uv_scale=0.52)
        for j in range(3):
            sb.add_box((3.10, 0.105, 0.044), (0.0, 0.72 + j * 0.125, -0.80 - j * 0.03), "larch", rot_deg=(-14.0, 0.0, 0.0), bevel=0.008, uv_scale=0.52)
        # Cast dark-steel armrest dividers (3 positions)
        for ax in (-1.52, 0.0, 1.52):
            sb.add_box((0.055, 0.045, 0.48), (ax, 0.70, -0.56), "dark_steel", bevel=0.006)
            sb.add_box((0.055, 0.20, 0.05), (ax, 0.60, -0.35), "dark_steel", bevel=0.004)

        # Front low interpretive river plaque angled slightly toward seated/standing viewers!
        sb.add_box((0.06, 0.58, 0.06), (1.35, 0.39, 1.06), "dark_steel")
        sb.add_uv_panel(0.76, 0.28, 0.032, (1.35, 0.72, 1.04), "overlook_plaque", "dark_steel", rot_deg=(-36.0, 0.0, 0.0))

        # Companion timber-top safety front bar spanning center vista
        sb.add_box((2.40, 0.055, 0.095), (-0.42, 0.94, 1.24), "larch", bevel=0.01, uv_scale=0.55)
        for sx in (-1.56, 0.72):
            sb.add_box((0.06, 0.80, 0.06), (sx, 0.52, 1.24), "galv", bevel=0.005)
        return sb.finish("rhone_stone_timber_overlook")

    def build_poplar_willow_cluster(mats) -> bpy.types.Object:
        """Organic sculpted alpine riverfront black poplar + leaning willow companion.
        ZERO smooth spheres — jagged faceted leaf-tuft crowns, forked boughs, sedge root mound.
        """
        sb = SolidBuilder(mats)
        rng = random.Random(4242)

        # Natural river cobble + soil mound anchoring roots (-0.28m buried skirt!)
        sb.add_tapered_frond_tuft((0.0, -0.08, 0.0), 1.68, 0.54, "gravel", rng, lobes=9, flatten=0.88)
        for i in range(11):
            a = i * (2.0 * math.pi / 11.0) + rng.uniform(-0.2, 0.2)
            rr = rng.uniform(0.65, 1.42)
            sb.add_leaf_blade_spray(
                (math.cos(a) * rr, 0.04, math.sin(a) * rr),
                length=rng.uniform(0.55, 0.95),
                width=rng.uniform(0.14, 0.22),
                mat="sedge",
                rot_deg=(rng.uniform(-24, 24), math.degrees(a), rng.uniform(-28, 28)),
            )

        # Tree A: Tall slender Rhone Poplar (~9.8m tall)
        p_pts = [
            (-0.32, -0.25, -0.10, 0.34),
            (-0.28,  1.25, -0.06, 0.24),
            (-0.18,  2.85,  0.04, 0.19),
            (-0.08,  4.55,  0.08, 0.15),
            (-0.04,  6.25,  0.02, 0.10),
            ( 0.04,  7.75, -0.04, 0.055),
        ]
        for i in range(len(p_pts) - 1):
            a, b = p_pts[i], p_pts[i + 1]
            sb.add_tube_segment(a[:3], b[:3], a[3], b[3], "bark", segs=8, smooth=True, uv_scale=0.65)
        # Poplar ascending flared buttresses
        for a_deg in (20, 140, 260):
            ar = math.radians(a_deg)
            sb.add_tube_segment((-0.32 + math.cos(ar) * 0.42, -0.18, -0.10 + math.sin(ar) * 0.42),
                                (-0.28, 0.85, -0.06), 0.13, 0.08, "bark", segs=6)
        # Primary poplar branches + airy multi-tier botanical sprays (26+ feathery clusters, ZERO spheres or gems!)
        def add_leaf_cloud(center, r_xz: float, h_y: float, primary_mat: str, secondary_mat: str, n_sprays: int = 10) -> None:
            # Fine feathered inner crown core
            sb.add_tapered_frond_tuft(
                center, r_xz * 0.58, h_y * 0.68, primary_mat, rng,
                tilt_deg=(rng.uniform(-16, 16), rng.uniform(0, 360), rng.uniform(-16, 16)),
                lobes=8, flatten=rng.uniform(0.84, 1.12),
            )
            # Ring of overlapping thin outward botanical leaf fans creating authentic airy silhouette!
            for k in range(n_sprays):
                az = k * (2.0 * math.pi / n_sprays) + rng.uniform(-0.28, 0.28)
                elev = rng.uniform(-0.35, 0.55)
                dist = r_xz * rng.uniform(0.28, 0.68)
                ox = center[0] + math.cos(az) * dist
                oy = center[1] + elev * h_y * 0.55
                oz = center[2] + math.sin(az) * dist
                pitch = rng.uniform(22.0, 68.0) if elev >= 0 else rng.uniform(102.0, 148.0)
                sb.add_leaf_blade_spray(
                    (ox, oy, oz),
                    length=rng.uniform(r_xz * 0.72, r_xz * 1.12),
                    width=rng.uniform(r_xz * 0.52, r_xz * 0.82),
                    mat=secondary_mat if (k % 2 == 0) else primary_mat,
                    rot_deg=(pitch, -math.degrees(az) + rng.uniform(-22, 22), rng.uniform(-24, 24)),
                )

        poplar_branches = [
            ((-0.18, 2.85, 0.04), (-1.22, 4.35, 0.62), 1.12, 1.55, "fol_poplar", "fol_poplar_sun"),
            ((-0.15, 3.30, 0.06), ( 1.08, 4.78, -0.74), 1.08, 1.48, "fol_poplar", "fol_poplar_sun"),
            ((-0.10, 4.10, 0.08), (-0.72, 5.75, -1.08), 1.18, 1.62, "fol_poplar_sun", "fol_poplar"),
            ((-0.08, 4.65, 0.07), ( 1.05, 6.22,  0.76), 1.06, 1.58, "fol_poplar_sun", "fol_poplar"),
            ((-0.05, 5.55, 0.04), (-0.88, 7.05,  0.56), 1.02, 1.52, "fol_poplar", "fol_poplar_sun"),
            ((-0.02, 6.20, 0.02), ( 0.64, 7.75, -0.50), 0.94, 1.46, "fol_poplar_sun", "fol_poplar"),
            (( 0.02, 7.10, -0.02), (-0.26, 8.60,  0.14), 0.92, 1.65, "fol_poplar_sun", "fol_poplar"),
        ]
        for bp0, bp1, cr_r, cr_h, fm1, fm2 in poplar_branches:
            sb.add_tube_segment(bp0, bp1, 0.092, 0.036, "bark", segs=6)
            add_leaf_cloud(bp1, cr_r, cr_h, fm1, fm2, n_sprays=10)
        # Crown spire apex airy leaf tuft
        add_leaf_cloud((0.02, 9.10, -0.04), 0.78, 1.75, "fol_poplar_sun", "fol_poplar", n_sprays=9)

        # Tree B: Companion spreading silver-sage River Willow (~6.0m tall, leaning away with cascading curtains!)
        w_pts = [
            (0.62, -0.25, 0.38, 0.25),
            (0.86,  1.15, 0.56, 0.18),
            (1.18,  2.45, 0.78, 0.13),
            (1.42,  3.55, 0.92, 0.085),
        ]
        for i in range(len(w_pts) - 1):
            a, b = w_pts[i], w_pts[i + 1]
            sb.add_tube_segment(a[:3], b[:3], a[3], b[3], "bark", segs=7, smooth=True, uv_scale=0.7)
        willow_branches = [
            ((1.10, 2.15, 0.72), (2.22, 3.35, 1.22), 1.08, 1.20),
            ((1.22, 2.65, 0.80), (0.64, 3.98, 1.56), 1.04, 1.18),
            ((1.35, 3.20, 0.88), (2.02, 4.42, 0.26), 1.02, 1.22),
            ((1.42, 3.55, 0.92), (1.46, 4.92, 1.14), 1.08, 1.32),
        ]
        for bp0, bp1, cr_r, cr_h in willow_branches:
            sb.add_tube_segment(bp0, bp1, 0.072, 0.030, "bark", segs=6)
            add_leaf_cloud(bp1, cr_r, cr_h, "fol_willow", "fol_poplar_sun", n_sprays=9)
            # Graceful cascading willow curtain ribbons hanging downward!
            for c_i in range(4):
                az = c_i * (math.pi * 0.5) + rng.uniform(-0.4, 0.4)
                sb.add_leaf_blade_spray(
                    (bp1[0] + math.cos(az) * rng.uniform(0.32, 0.78),
                     bp1[1] + 0.05,
                     bp1[2] + math.sin(az) * rng.uniform(0.32, 0.78)),
                    length=rng.uniform(1.15, 1.65),
                    width=rng.uniform(0.28, 0.44),
                    mat="fol_willow",
                    rot_deg=(166.0 + rng.uniform(-10, 10), rng.uniform(0, 360), rng.uniform(-10, 10)),
                )
        return sb.finish("rhone_poplar_willow_cluster")

    def build_km_bollard_pair(mats) -> bpy.types.Object:
        sb = SolidBuilder(mats)
        # Compact stone kerb plinth grounding both historic marker & bollard (-0.28m buried skirt!)
        sb.add_box((1.68, 0.34, 0.64), (0.0, -0.11, 0.0), "gravel", bevel=0.015, uv_scale=0.65)
        sb.add_box((1.78, 0.36, 0.72), (0.0, -0.12, 0.0), "coping", bevel=0.018, uv_scale=0.68)

        # 1) Historic Swiss Rhone Granite Kilometer Marker Stone (at x = -0.36)
        mx = -0.36
        sb.add_box((0.46, 0.24, 0.36), (mx, 0.14, 0.0), "gneiss", bevel=0.016, uv_scale=0.72)
        sb.add_box((0.40, 0.94, 0.30), (mx, 0.70, 0.0), "coping", bevel=0.022, uv_scale=0.72)
        # Rounded/beveled shoulder cap
        sb.add_box((0.36, 0.12, 0.26), (mx, 1.20, 0.0), "coping", bevel=0.032, uv_scale=0.75)
        sb.add_box((0.26, 0.06, 0.18), (mx, 1.27, 0.0), "coping", bevel=0.022, uv_scale=0.8)
        # Inset carved front (RHONE km 78 / 483m) and back (VALAIS / R3 DIGUE / SION) plaques — ZERO mirror!
        sb.add_uv_panel(0.32, 0.50, 0.312, (mx, 0.76, 0.0), "km_front", "coping", mat_back="km_back")

        # 2) Companion Levee Security Bollard (at x = +0.52) with brushed-steel reflector collar
        bx = 0.52
        sb.add_cylinder(0.145, 0.125, 0.16, (bx, 0.13, 0.0), "gneiss", segs=12)
        sb.add_cylinder(0.118, 0.095, 0.68, (bx, 0.54, 0.0), "dark_steel", segs=12, smooth=True)
        # Crisp white/silver reflector collar band
        sb.add_cylinder(0.104, 0.101, 0.095, (bx, 0.78, 0.0), "reflector", segs=12, smooth=True)
        sb.add_cylinder(0.097, 0.095, 0.08, (bx, 0.90, 0.0), "dark_steel", segs=12, smooth=True)
        sb.add_cylinder(0.094, 0.042, 0.065, (bx, 0.97, 0.0), "galv", segs=12, smooth=True)
        return sb.finish("rhone_km_bollard_pair")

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

    # Build all 6 assets in clean factory scene
    bpy.ops.wm.read_factory_settings(use_empty=True)
    results = []
    with tempfile.TemporaryDirectory(prefix="rhone_tex_") as td:
        tex = generate_textures(pathlib.Path(td))
        mats = build_materials(tex)
        builders = [
            build_railing_6m,
            build_picnic_set,
            build_cycling_signpost,
            build_stone_timber_overlook,
            build_poplar_willow_cluster,
            build_km_bollard_pair,
        ]
        for fn, pname in zip(builders, PROP_NAMES):
            obj = fn(mats)
            info = export_glb_verified(obj, out_dir / f"{pname}.glb")
            results.append(info)
            bpy.data.objects.remove(obj, do_unlink=True)

    total_bytes = sum(r["bytes"] for r in results)
    print(f"[RHONE BUILD] Exported {len(results)} GLBs:")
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

    def setup_scene(sc, sun_energy: float = 4.2, sky_col=(0.46, 0.65, 0.90, 1.0)):
        sc.render.engine = "BLENDER_EEVEE"
        sc.eevee.taa_render_samples = 24
        sc.view_settings.view_transform = "AgX"
        sc.view_settings.exposure = -0.1
        world = bpy.data.worlds.new("RhoneWorld")
        sc.world = world
        world.use_nodes = True
        bg = world.node_tree.nodes.get("Background")
        if bg:
            bg.inputs["Color"].default_value = sky_col
            bg.inputs["Strength"].default_value = 0.95
        sun = bpy.data.lights.new("Sun", type="SUN")
        sun.energy = sun_energy
        sun.color = (1.0, 0.94, 0.82)
        sun.angle = math.radians(1.5)
        sun_o = bpy.data.objects.new("Sun", sun)
        sun_o.rotation_euler = (math.radians(46), math.radians(10), math.radians(-36))
        sc.collection.objects.link(sun_o)
        fill = bpy.data.lights.new("Fill", type="AREA")
        fill.energy = 85.0
        fill.color = (0.72, 0.84, 1.0)
        fill.size = 10.0
        fill_o = bpy.data.objects.new("Fill", fill)
        fill_o.location = (-6.0, 6.0, 6.0)
        fill_o.rotation_euler = (math.radians(52), 0.0, math.radians(-140))
        sc.collection.objects.link(fill_o)

    def aim(cam, loc: Vector, tgt: Vector, lens: float = 38.0):
        cam.location = loc
        cam.rotation_euler = (tgt - loc).normalized().to_track_quat("-Z", "Y").to_euler()
        cam.data.lens = lens

    def add_ground(sc, color=(0.30, 0.34, 0.22, 1.0), size=44.0):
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
        ("rhone_larch_steel_railing_6m", Vector((4.8, -6.2, 2.2)),  Vector((0.0, 0.0, 0.58)), 38.0),
        ("rhone_timber_picnic_set",      Vector((3.2, -3.9, 2.15)), Vector((0.0, 0.0, 0.45)), 38.0),
        ("rhone_cycling_signpost",       Vector((1.35, -3.6, 2.55)), Vector((0.12, 0.0, 2.38)), 42.0),
        ("rhone_stone_timber_overlook",  Vector((3.9, -5.2, 2.15)), Vector((0.0, 0.0, 0.45)), 36.0),
        ("rhone_poplar_willow_cluster",  Vector((7.5, -13.5, 5.2)), Vector((0.45, 0.0, 4.4)), 34.0),
        ("rhone_km_bollard_pair",        Vector((1.4, -2.9, 1.25)), Vector((0.08, 0.0, 0.62)), 44.0),
    ]
    cw, ch = 640, 480
    sheet = np.zeros((ch * 2, cw * 3, 4), dtype=np.uint8)
    with tempfile.TemporaryDirectory(prefix="rhone_cells_") as td:
        for idx, (pname, loc, tgt, lens) in enumerate(cells):
            bpy.ops.wm.read_factory_settings(use_empty=True)
            sc = bpy.context.scene
            setup_scene(sc, sun_energy=4.0, sky_col=(0.56, 0.69, 0.85, 1.0))
            bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{pname}.glb"))
            add_ground(sc)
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
    sheet_path = preview_dir / "rhone_contact_sheet.png"
    write_png_u8(sheet_path, sheet)
    print(f"[RHONE PREVIEW] Wrote {sheet_path}")

    # 2) Front & Back UV Readability Verification Strip (signpost + km stone!)
    ver_w, ver_h = 640, 480
    strip = np.zeros((ver_h, ver_w * 2, 4), dtype=np.uint8)
    with tempfile.TemporaryDirectory(prefix="rhone_uv_") as td:
        for side_i, (label, loc, tgt) in enumerate([
            ("front", Vector((0.35, -3.2, 2.30)), Vector((0.15, 0.0, 2.40))),
            ("back",  Vector((0.35,  3.2, 2.30)), Vector((0.15, 0.0, 2.40))),
        ]):
            bpy.ops.wm.read_factory_settings(use_empty=True)
            sc = bpy.context.scene
            setup_scene(sc, sun_energy=4.6)
            bpy.ops.import_scene.gltf(filepath=str(out_dir / "rhone_cycling_signpost.glb"))
            add_ground(sc)
            # Also brighten from viewing side so both front and back text are crystal clear!
            fl = bpy.data.lights.new("ViewFill", type="AREA")
            fl.energy = 110.0
            fl.size = 4.0
            fo = bpy.data.objects.new("ViewFill", fl)
            fo.location = loc
            fo.rotation_euler = (tgt - loc).normalized().to_track_quat("-Z", "Y").to_euler()
            sc.collection.objects.link(fo)
            cam_d = bpy.data.cameras.new("Cam")
            cam_o = bpy.data.objects.new("Cam", cam_d)
            sc.collection.objects.link(cam_o)
            sc.camera = cam_o
            aim(cam_o, loc, tgt, 46.0)
            sc.render.resolution_x = ver_w
            sc.render.resolution_y = ver_h
            sc.render.image_settings.file_format = "PNG"
            cp = pathlib.Path(td) / f"sign_{label}.png"
            sc.render.filepath = str(cp)
            bpy.ops.render.render(write_still=True)
            img = bpy.data.images.load(str(cp), check_existing=False)
            px = np.array(img.pixels[:], dtype=np.float32).reshape(ver_h, ver_w, 4)
            bpy.data.images.remove(img)
            strip[:, side_i * ver_w:(side_i + 1) * ver_w] = np.clip(px[::-1] * 255.0 + 0.5, 0, 255).astype(np.uint8)
    uv_path = preview_dir / "rhone_signpost_front_back.png"
    write_png_u8(uv_path, strip)
    print(f"[RHONE PREVIEW] Wrote {uv_path}")

    # 3) Sunlit Rhone Riverfront Levee Promenade Cluster Diorama
    bpy.ops.wm.read_factory_settings(use_empty=True)
    sc = bpy.context.scene
    setup_scene(sc, sun_energy=4.6, sky_col=(0.42, 0.62, 0.90, 1.0))

    # Flat levee promenade deck (Y <= 0 in Blender -> water on +Y side!)
    bpy.ops.mesh.primitive_plane_add(size=1.0, location=(0.0, -4.5, 0.0))
    deck = bpy.context.active_object
    deck.scale = (44.0, 9.5, 1.0)
    dm = bpy.data.materials.new("PromenadeDeck")
    dm.use_nodes = True
    dm.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.38, 0.37, 0.34, 1.0)
    dm.node_tree.nodes["Principled BSDF"].inputs["Roughness"].default_value = 0.92
    deck.data.materials.append(dm)

    # Park lawn strip behind promenade
    bpy.ops.mesh.primitive_plane_add(size=1.0, location=(0.0, -13.0, -0.02))
    lawn = bpy.context.active_object
    lawn.scale = (44.0, 9.0, 1.0)
    lm = bpy.data.materials.new("Lawn")
    lm.use_nodes = True
    lm.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.21, 0.32, 0.14, 1.0)
    lm.node_tree.nodes["Principled BSDF"].inputs["Roughness"].default_value = 0.95
    lawn.data.materials.append(lm)

    # Embankment riprap slope dipping down toward the glacial blue-green Rhone
    bpy.ops.mesh.primitive_plane_add(size=1.0, location=(0.0, 3.6, -1.85))
    bank = bpy.context.active_object
    bank.scale = (44.0, 8.2, 1.0)
    bank.rotation_euler = (math.radians(-26.5), 0.0, 0.0)
    bm_m = bpy.data.materials.new("Riprap")
    bm_m.use_nodes = True
    bm_m.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.36, 0.35, 0.31, 1.0)
    bm_m.node_tree.nodes["Principled BSDF"].inputs["Roughness"].default_value = 0.95
    bank.data.materials.append(bm_m)

    # Glacial turquoise-blue Rhone water plane
    bpy.ops.mesh.primitive_plane_add(size=1.0, location=(0.0, 26.0, -3.55))
    wat = bpy.context.active_object
    wat.scale = (60.0, 42.0, 1.0)
    wm = bpy.data.materials.new("RhoneWater")
    wm.use_nodes = True
    wbsdf = wm.node_tree.nodes["Principled BSDF"]
    wbsdf.inputs["Base Color"].default_value = (0.14, 0.38, 0.44, 1.0)
    wbsdf.inputs["Roughness"].default_value = 0.18
    wat.data.materials.append(wm)

    def place_glb(name: str, x: float, y: float, z: float, yaw_deg: float = 0.0):
        before = set(sc.objects)
        bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{name}.glb"))
        added = [o for o in sc.objects if o not in before and o.parent is None]
        for o in added:
            o.location = (x, y, z)
            o.rotation_euler = (0.0, 0.0, math.radians(yaw_deg))

    # Continuous balustrade along water edge
    place_glb("rhone_larch_steel_railing_6m", -9.0, 0.0, 0.0, 0.0)
    place_glb("rhone_larch_steel_railing_6m", -3.0, 0.0, 0.0, 0.0)
    place_glb("rhone_larch_steel_railing_6m",  3.0, 0.0, 0.0, 0.0)
    place_glb("rhone_larch_steel_railing_6m",  9.0, 0.0, 0.0, 0.0)
    # Stone-timber overlook alcove facing the river (+Y in Blender!)
    place_glb("rhone_stone_timber_overlook", -2.6, -2.4, 0.0, 180.0)
    # Swiss timber picnic set on gravel pad behind promenade
    place_glb("rhone_timber_picnic_set", 4.6, -5.2, 0.0, 18.0)
    # Cycling Route 1 signpost right beside path bend
    place_glb("rhone_cycling_signpost", 1.2, -1.6, 0.0, -18.0)
    # Historic kilometer marker + companion bollard
    place_glb("rhone_km_bollard_pair", -7.2, -1.2, 0.0, 0.0)
    # Framing sculpted poplar/willow riverfront tree clusters (clear of camera sightline!)
    place_glb("rhone_poplar_willow_cluster", -9.8, -5.8, 0.0, 24.0)
    place_glb("rhone_poplar_willow_cluster", 11.4, -2.6, 0.0, -110.0)

    cam_d = bpy.data.cameras.new("HeroCam")
    cam_o = bpy.data.objects.new("HeroCam", cam_d)
    sc.collection.objects.link(cam_o)
    sc.camera = cam_o
    aim(cam_o, Vector((11.6, -13.2, 4.4)), Vector((-1.4, -0.8, 1.8)), 29.0)

    sc.render.resolution_x = 1280
    sc.render.resolution_y = 720
    sc.render.image_settings.file_format = "PNG"
    cl_path = preview_dir / "rhone_cluster_preview.png"
    sc.render.filepath = str(cl_path)
    bpy.ops.render.render(write_still=True)
    print(f"[RHONE PREVIEW] Wrote {cl_path}")


# ===========================================================================
# PART 2: DETERMINISTIC LEVEE-GROUNDED PLACEMENT & FULL CLEARANCE AUDIT (venv)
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

    # 3) Load buildings_cga.bin
    braw = (SION_MAP_DIR / "buildings_cga.bin").read_bytes()
    _, _, bcnt, _ = struct.unpack_from("<4sIII", braw, 0)
    bbody = zlib.decompress(braw[64:])
    bldgs: list[tuple[float, float, float, float]] = []
    for i in range(bcnt):
        rec = struct.unpack_from("<HBBBBBBII3f3fffQIHH", bbody, i * 64)
        bmin, bmax = rec[9:12], rec[12:15]
        bldgs.append((float(bmin[0]), float(bmax[0]), float(bmin[2]), float(bmax[2])))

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

    # Spatial index for tracks & ramps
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

    # 7) Load ALL existing curated placements (never collide with W1/W2/W3 props or landmarks!)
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
                existing_pts.append((float(it["x"]), float(it["z"]), p.parent.name))

    def min_existing_dist(x: float, z: float) -> float:
        return min((math.hypot(x - ex, z - ez) for ex, ez, _ in existing_pts), default=999.0)

    # Footprint clearance test against ALL 6 datasets + water!
    GRADED_CUT_PAD_M = 8.0
    BLDG_PAD_M = 3.5
    WATER_PAD_M = 2.6
    TREE_PAD_M = 2.4
    EXISTING_PAD_M = 3.2

    def footprint_clear(x: float, z: float, yaw_deg: float, half_len: float, half_depth: float,
                        water_pad: float = WATER_PAD_M, tree_pad: float = TREE_PAD_M,
                        max_slope: float = 11.5, max_corner_drop: float = 0.52,
                        road_pad: float = 1.6) -> tuple[bool, str]:
        yr = math.radians(yaw_deg)
        fx, fz = math.sin(yr), math.cos(yr)
        rx, rz = math.cos(yr), -math.sin(yr)
        cy = sample_hm(x, z)
        # Sample full footprint grid + expanded ring
        pts = [(x, z)]
        for sx in (-half_len, 0.0, half_len):
            for sz in (-half_depth, 0.0, half_depth):
                pts.append((x + sx * rx + sz * fx, z + sx * rz + sz * fz))
        # Validate every footprint sample
        for px, pz in pts:
            if not (-1480 < px < 1480 and -1480 < pz < 1480):
                return False, "oob"
            if water_alpha(px, pz) > 20:
                return False, "water"
            if min_dist_to_water(px, pz, max_r=water_pad + 0.5) < water_pad:
                return False, "near_water"
            rs = rstr.sample(px, pz)
            if rs is not None and (rs[1] in FORBIDDEN_SURFS or (rs[2] & CARRIAGEWAY_FEAT_MASK)):
                return False, f"rstr_{rs[1]}"
            # Extra ring check against asphalt carriageway edges
            for k in range(4):
                ang = k * math.pi * 0.5
                rs2 = rstr.sample(px + road_pad * math.cos(ang), pz + road_pad * math.sin(ang))
                if rs2 is not None and (rs2[1] in FORBIDDEN_SURFS or (rs2[2] & CARRIAGEWAY_FEAT_MASK)):
                    return False, "near_road"
            for bx0, bx1, bz0, bz1 in bldgs:
                if (bx0 - BLDG_PAD_M) <= px <= (bx1 + BLDG_PAD_M) and (bz0 - BLDG_PAD_M) <= pz <= (bz1 + BLDG_PAD_M):
                    return False, "bldg"
            if min_graded_cut_dist(px, pz) < GRADED_CUT_PAD_M:
                return False, "graded_cut"
            if min_tree_dist(px, pz) < tree_pad:
                return False, "tree"
            if min_existing_dist(px, pz) < EXISTING_PAD_M:
                return False, "existing"
            if sample_slope(px, pz, 2.0) > max_slope:
                return False, "steep"
            py = sample_hm(px, pz)
            if abs(py - cy) > max_corner_drop:
                return False, "uneven_drop"
        return True, "ok"

    def corner_embed_offset(x: float, z: float, yaw_deg: float, half_len: float, half_depth: float,
                            base_sink: float = 0.05) -> tuple[float, float]:
        cy = sample_hm(x, z)
        yr = math.radians(yaw_deg)
        fx, fz = math.sin(yr), math.cos(yr)
        rx, rz = math.cos(yr), -math.sin(yr)
        min_y = cy
        for sx in (-half_len, 0.0, half_len):
            for sz in (-half_depth, 0.0, half_depth):
                py = sample_hm(x + sx * rx + sz * fx, z + sx * rz + sz * fz)
                if py < min_y:
                    min_y = py
        return round(min(0.0, min_y - cy) - base_sink, 3), round(cy, 3)

    # Trace Rhone main channel banks from wz = -1020 to +1180 in 6m steps
    bank_rows: list[tuple[float, float, float]] = []  # (wz, wl, wr)
    prev_cx = 1140.0
    for wz in range(-1020, 1200, 6):
        mz = int(np.clip((wz + 1536.0) / 3072.0 * mh, 0, mh - 1))
        wxs = np.where(smask[mz, :, 3] > 64)[0]
        wx_vals = (wxs + 0.5) / mw * 3072.0 - 1536.0
        near = wx_vals[np.abs(wx_vals - prev_cx) < 160]
        if len(near) < 8:
            continue
        near = np.sort(near)
        splits = np.where(np.diff(near) > 8.0)[0] + 1
        runs = [r for r in np.split(near, splits) if len(r) >= 12]
        if not runs:
            continue
        main = max(runs, key=len)
        wl, wr = float(main.min()), float(main.max())
        prev_cx = 0.5 * (wl + wr)
        bank_rows.append((float(wz), wl, wr))

    # Build smoothed river bank polylines (west & east)
    def build_bank_curve(side: str, z_min: float, z_max: float) -> list[tuple[float, float]]:
        pts = [(wl if side == "W" else wr, wz) for wz, wl, wr in bank_rows if z_min <= wz <= z_max]
        # Smooth with 3-tap box filter
        if len(pts) < 5:
            return pts
        sm = []
        for i in range(len(pts)):
            lo = max(0, i - 1)
            hi = min(len(pts), i + 2)
            ax = sum(p[0] for p in pts[lo:hi]) / (hi - lo)
            az = sum(p[1] for p in pts[lo:hi]) / (hi - lo)
            sm.append((ax, az))
        return sm

    def resample_bank_with_frames(curve: list[tuple[float, float]], step: float, side: str):
        """Return list of (x, z, tx, tz, nx_inland, nz_inland, nx_water, nz_water) evenly spaced."""
        if len(curve) < 2:
            return []
        cum = [0.0]
        for i in range(1, len(curve)):
            cum.append(cum[-1] + math.hypot(curve[i][0] - curve[i - 1][0], curve[i][1] - curve[i - 1][1]))
        total = cum[-1]
        out = []
        s = 0.0
        idx = 0
        while s <= total:
            while idx < len(cum) - 2 and cum[idx + 1] < s:
                idx += 1
            seg = max(cum[idx + 1] - cum[idx], 1e-5)
            t = (s - cum[idx]) / seg
            x = curve[idx][0] + t * (curve[idx + 1][0] - curve[idx][0])
            z = curve[idx][1] + t * (curve[idx + 1][1] - curve[idx][1])
            tx = curve[idx + 1][0] - curve[idx][0]
            tz = curve[idx + 1][1] - curve[idx][1]
            tl = math.hypot(tx, tz)
            tx, tz = tx / tl, tz / tl
            # Water bank side: West bank has river toward +X (east); East bank has river toward -X (west)
            # Pick normal pointing toward/away from water
            n1x, n1z = tz, -tx
            if (side == "W" and n1x > 0) or (side == "E" and n1x < 0):
                nwx, nwz = n1x, n1z
            else:
                nwx, nwz = -n1x, -n1z
            out.append((x, z, tx, tz, -nwx, -nwz, nwx, nwz))
            s += step
        return out

    # Target scenic flat levee promenade zones (curated Sion geography!)
    # Avoids existing rhone_* strip at East bank wz=[-208,-158], CFF rail line, & bridges
    corridors = [
        ("stade_east_bank_north",    "E", -1000.0, -450.0, 9),
        ("plaza_east_bank_south",    "E",   460.0,  710.0, 5),
        ("aval_east_bank_park",      "E",   780.0, 1180.0, 4),
        ("tourbillon_west_bank_mid", "W",  -240.0,  220.0, 3),
        ("aval_west_bank_park",      "W",   520.0, 1200.0, 5),
    ]

    placed: list[dict[str, Any]] = []
    occupied: list[tuple[float, float, float, str]] = []
    rng = random.Random(20261222)

    def can_space(x: float, z: float, r: float, skip_cat: str | None = None) -> bool:
        for ox, oz, orad, ocat in occupied:
            if skip_cat and ocat == skip_cat:
                continue
            if math.hypot(x - ox, z - oz) < (r + orad):
                return False
        return True

    def add_prop(asset: str, group: str, x: float, z: float, yaw_deg: float,
                 hl: float, hd: float, sink: float, scale: float, cull_m: float,
                 cat: str, space_r: float) -> None:
        y_off, dem_y = corner_embed_offset(x, z, yaw_deg, hl * scale, hd * scale, base_sink=sink)
        sl = sample_slope(x, z, 2.0)
        placed.append({
            "kit": "props/rhone_promenade",
            "asset": asset,
            "group": group,
            "x": round(x, 3),
            "z": round(z, 3),
            "yOffset": y_off,
            "yawDeg": round(yaw_deg, 2),
            "scale": round(scale, 3),
            "alignToSlope": False,
            "cullDistM": cull_m,
            "shadow": True,
            "grounding": "terrain",
            "demY": dem_y,
            "slopeDeg": round(sl, 1),
        })
        occupied.append((x, z, space_r, cat))

    # Helper: yaw in Godot where local +Z points along (dx, dz)
    def yaw_facing(dx: float, dz: float) -> float:
        return math.degrees(math.atan2(dx, dz))

    # Quotas so every asset has strong cohesive visual presence (total ~76-82 placements!)
    counts_target = {
        "railing": 24,
        "overlook": 8,
        "picnic": 11,
        "signpost": 9,
        "tree": 17,
        "km": 10,
    }
    made = Counter()

    def min_same_cat_dist(x: float, z: float, cat: str) -> float:
        return min((math.hypot(x - ox, z - oz) for ox, oz, _orad, ocat in occupied if ocat == cat), default=999.0)

    def try_place_along(grp: str, side: str, z_min: float, z_max: float, rail_cap: int) -> None:
        curve = build_bank_curve(side, z_min, z_max)
        frames = resample_bank_with_frames(curve, 6.2, side)
        if not frames:
            return

        # A) Continuous/paired 6m larch & steel riverfront balustrades along the flat crest!
        rail_here = 0
        run_len = 0
        for idx, (bx, bz, tx, tz, nix, niz, nwx, nwz) in enumerate(frames):
            if made["railing"] >= counts_target["railing"] or rail_here >= rail_cap:
                break
            yaw_rail = yaw_facing(nwx, nwz)
            placed_here = False
            for off in (8.5, 11.0, 13.5, 16.0, 19.0):
                px, pz = bx + nix * off, bz + niz * off
                ok, _ = footprint_clear(px, pz, yaw_rail, 3.05, 0.35, water_pad=2.8, tree_pad=2.2, max_slope=10.8, max_corner_drop=0.45)
                if ok and can_space(px, pz, 2.85, skip_cat=None):
                    if run_len < 3 or (idx % 4 == 0):
                        add_prop("rhone_larch_steel_railing_6m", grp, px, pz, yaw_rail,
                                 3.05, 0.32, sink=0.14, scale=1.0, cull_m=800.0, cat="railing", space_r=2.85)
                        made["railing"] += 1
                        rail_here += 1
                        run_len += 1
                        placed_here = True
                        break
            if not placed_here:
                run_len = 0

        # B) Stone & timber pedestrian overlook alcoves facing the Rhone!
        for bx, bz, tx, tz, nix, niz, nwx, nwz in frames:
            if made["overlook"] >= counts_target["overlook"]:
                break
            yaw_ov = yaw_facing(nwx, nwz)
            for off in (10.5, 13.0, 15.5, 18.5, 22.0, 26.0):
                px, pz = bx + nix * off, bz + niz * off
                if min_same_cat_dist(px, pz, "overlook") < 58.0:
                    continue
                ok, _ = footprint_clear(px, pz, yaw_ov, 2.35, 1.35, water_pad=3.0, tree_pad=2.5, max_slope=10.2, max_corner_drop=0.45)
                if ok and can_space(px, pz, 2.65):
                    add_prop("rhone_stone_timber_overlook", grp, px, pz, yaw_ov,
                             2.35, 1.30, sink=0.16, scale=1.0, cull_m=720.0, cat="overlook", space_r=2.65)
                    made["overlook"] += 1
                    break

        # C) Historic Swiss stone km marker & companion levee bollard pairs along path edge
        for bx, bz, tx, tz, nix, niz, nwx, nwz in frames:
            if made["km"] >= counts_target["km"]:
                break
            yaw_km = yaw_facing(nwx, nwz)
            for off in (9.0, 11.5, 14.5, 17.5, 21.0, 25.0):
                px, pz = bx + nix * off, bz + niz * off
                if min_same_cat_dist(px, pz, "km") < 52.0:
                    continue
                ok, _ = footprint_clear(px, pz, yaw_km, 0.92, 0.42, water_pad=2.8, tree_pad=2.2, max_slope=10.8, max_corner_drop=0.42)
                if ok and can_space(px, pz, 1.75):
                    add_prop("rhone_km_bollard_pair", grp, px, pz, yaw_km + rng.uniform(-6, 6),
                             0.90, 0.38, sink=0.12, scale=1.0, cull_m=520.0, cat="km", space_r=1.75)
                    made["km"] += 1
                    break

        # D) Valais Route 1 cycling & hiking signposts at park entries / nodes
        for bx, bz, tx, tz, nix, niz, nwx, nwz in frames:
            if made["signpost"] >= counts_target["signpost"]:
                break
            yaw_sg = yaw_facing(tx, tz) + rng.uniform(-18, 18)
            for off in (9.5, 12.5, 15.5, 19.0, 23.0, 28.0):
                px, pz = bx + nix * off, bz + niz * off
                if min_same_cat_dist(px, pz, "signpost") < 56.0:
                    continue
                ok, _ = footprint_clear(px, pz, yaw_sg, 0.72, 0.45, water_pad=2.8, tree_pad=2.4, max_slope=10.8, max_corner_drop=0.40)
                if ok and can_space(px, pz, 2.1):
                    add_prop("rhone_cycling_signpost", grp, px, pz, yaw_sg,
                             0.65, 0.35, sink=0.12, scale=1.0, cull_m=560.0, cat="signpost", space_r=2.1)
                    made["signpost"] += 1
                    break

        # E) Swiss timber picnic table sets on gravel pads (slightly inland on park lawns!)
        for bx, bz, tx, tz, nix, niz, nwx, nwz in frames:
            if made["picnic"] >= counts_target["picnic"]:
                break
            yaw_pc = yaw_facing(nwx, nwz) + rng.uniform(-16, 16)
            for off in (15.0, 18.5, 22.0, 26.0, 31.0, 36.0):
                px, pz = bx + nix * off, bz + niz * off
                if min_same_cat_dist(px, pz, "picnic") < 44.0:
                    continue
                ok, _ = footprint_clear(px, pz, yaw_pc, 1.72, 1.52, water_pad=3.2, tree_pad=2.4, max_slope=9.5, max_corner_drop=0.40)
                if ok and can_space(px, pz, 2.6):
                    add_prop("rhone_timber_picnic_set", grp, px, pz, yaw_pc,
                             1.72, 1.50, sink=0.10, scale=1.0, cull_m=620.0, cat="picnic", space_r=2.6)
                    made["picnic"] += 1
                    break

        # F) Sculpted alpine poplar / willow riverfront clusters framing the promenade!
        for bx, bz, tx, tz, nix, niz, nwx, nwz in frames:
            if made["tree"] >= counts_target["tree"]:
                break
            sc = rng.uniform(0.88, 1.18)
            yaw_tr = rng.uniform(0.0, 360.0)
            for off in (16.5, 20.5, 24.5, 29.0, 34.0, 39.0):
                px, pz = bx + nix * off, bz + niz * off
                if min_same_cat_dist(px, pz, "tree") < 30.0:
                    continue
                ok, _ = footprint_clear(px, pz, yaw_tr, 1.55 * sc, 1.45 * sc, water_pad=3.4, tree_pad=3.2, max_slope=10.8, max_corner_drop=0.52)
                if ok and can_space(px, pz, 3.6 * sc):
                    add_prop("rhone_poplar_willow_cluster", grp, px, pz, yaw_tr,
                             1.50, 1.35, sink=0.18, scale=sc, cull_m=950.0, cat="tree", space_r=3.6 * sc)
                    made["tree"] += 1
                    break

    for grp, side, z0, z1, rcap in corridors:
        try_place_along(grp, side, z0, z1, rcap)

    # Hard assertion gate on EVERY single placed instance!
    asset_fp = {
        "rhone_larch_steel_railing_6m": (3.00, 0.28),
        "rhone_timber_picnic_set":      (1.70, 1.48),
        "rhone_cycling_signpost":       (0.55, 0.30),
        "rhone_stone_timber_overlook":  (2.30, 1.25),
        "rhone_poplar_willow_cluster":  (1.45, 1.30),
        "rhone_km_bollard_pair":        (0.88, 0.36),
    }
    failures = []
    min_water_d = 999.0
    min_cut_d = 999.0
    min_tree_d = 999.0
    min_exist_d = 999.0
    for idx, p in enumerate(placed):
        hl, hd = asset_fp[p["asset"]]
        sc = p["scale"]
        ok, why = footprint_clear(p["x"], p["z"], p["yawDeg"], hl * sc, hd * sc,
                                  water_pad=2.5, tree_pad=2.1, max_slope=12.0, max_corner_drop=0.56, road_pad=1.4)
        wd = min_dist_to_water(p["x"], p["z"], max_r=20.0)
        cd = min_graded_cut_dist(p["x"], p["z"])
        td = min_tree_dist(p["x"], p["z"])
        ed = min_existing_dist(p["x"], p["z"])
        min_water_d = min(min_water_d, wd)
        min_cut_d = min(min_cut_d, cd)
        min_tree_d = min(min_tree_d, td)
        min_exist_d = min(min_exist_d, ed)
        if not ok:
            failures.append((idx, p["asset"], p["x"], p["z"], why))
        if p["yOffset"] > 0.0:
            failures.append((idx, p["asset"], p["x"], p["z"], f"positive_yOffset_{p['yOffset']}"))
    if failures:
        raise RuntimeError(f"Clearance audit FAILED ({len(failures)} issues): {failures[:5]}")

    counts_by_asset = Counter(p["asset"] for p in placed)
    counts_by_group = Counter(p["group"] for p in placed)
    xs = [p["x"] for p in placed]
    zs = [p["z"] for p in placed]
    manifest = {
        "version": 1,
        "zone": "rhone_promenade",
        "bounds": {
            "wx": [round(min(xs), 1), round(max(xs), 1)],
            "wz": [round(min(zs), 1), round(max(zs), 1)],
        },
        "notes": "Wave 4-B high-craft Rhone riverfront levee promenade kit (larch & steel balustrade, timber picnic sets, SwitzerlandMobility Route 1 signposts, stone/timber overlooks, sculpted poplar/willow clusters, historic km marker bollards). Grounded strictly to heightmap_05m.u16z (grounding='terrain', yOffset <= 0), verified 0 overlaps against RCGA buildings, RSTR asphalt/rail/markings, tracks_sion.rdtk, crossings_sion.json, trees_sion.bin, existing curated manifests, and terrain_surface_mask.png water.",
        "total_bytes": total_bytes,
        "count": len(placed),
        "clearances_min_m": {
            "water": round(min_water_d, 2),
            "graded_cut": round(min_cut_d, 2),
            "tree": round(min_tree_d, 2),
            "existing_curated": round(min_exist_d, 2),
        },
        "counts_by_asset": dict(counts_by_asset),
        "counts_by_group": dict(counts_by_group),
        "placements": placed,
    }
    manifest_path = out_dir / "placements.json"
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    print(f"[RHONE PLACE] Wrote {len(placed)} grounded placements to {manifest_path}")
    for k, v in sorted(counts_by_asset.items()):
        print(f"  - {k}: {v}")
    print("  Groups:", dict(counts_by_group))
    print(f"  Min clearances: water={min_water_d:.2f}m graded_cut={min_cut_d:.2f}m tree={min_tree_d:.2f}m existing={min_exist_d:.2f}m")
    slopes = [p["slopeDeg"] for p in placed]
    yoffs = [p["yOffset"] for p in placed]
    print(f"  Slope range: [{min(slopes):.1f}°, {max(slopes):.1f}°] (median {np.median(slopes):.1f}°)")
    print(f"  yOffset range: [{min(yoffs):.3f} m, {max(yoffs):.3f} m] (all embedded <= 0)")
    print(f"  Total GLB footprint: {total_bytes:,} bytes ({total_bytes/(1024*1024):.3f} MiB)")

    # Write annotated placement overlay PNG showing every prop on Sion Rhone corridor!
    if preview_dir is not None:
        preview_dir.mkdir(parents=True, exist_ok=True)
        srgb = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface.png"))
        sh, sw = srgb.shape[:2]
        # Crop to Rhone corridor wx=[-220, 1200], wz=[-960, 1200]
        x0 = max(0, int((-220 + 1536) / 3072 * sw))
        x1 = min(sw, int((1200 + 1536) / 3072 * sw))
        z0 = max(0, int((-960 + 1536) / 3072 * sh))
        z1 = min(sh, int((1200 + 1536) / 3072 * sh))
        crop = srgb[z0:z1, x0:x1, :3].copy()
        # Highlight water in vivid cyan-blue
        ch, cw = crop.shape[:2]
        mx_idx = np.clip(((x0 + np.arange(cw)) / sw * mw).astype(np.int32), 0, mw - 1)
        mz_idx = np.clip(((z0 + np.arange(ch)) / sh * mh).astype(np.int32), 0, mh - 1)
        w_crop = smask[mz_idx[:, None], mx_idx[None, :], 3] > 20
        crop[w_crop] = (crop[w_crop] * 0.35 + np.array([25, 195, 255]) * 0.65).astype(np.uint8)
        # Draw existing curated props in dim magenta
        for ex, ez, _ in existing_pts:
            px = int((ex + 1536) / 3072 * sw) - x0
            pz = int((ez + 1536) / 3072 * sh) - z0
            if 2 <= px < cw - 2 and 2 <= pz < ch - 2:
                crop[pz - 2:pz + 3, px - 2:px + 3] = [210, 40, 200]
        # Draw our placed Rhone promenade props color-coded by asset!
        colors = {
            "rhone_larch_steel_railing_6m": [255, 215, 0],
            "rhone_timber_picnic_set":      [255, 120, 20],
            "rhone_cycling_signpost":       [245, 35, 35],
            "rhone_stone_timber_overlook":  [255, 255, 255],
            "rhone_poplar_willow_cluster":  [50, 255, 90],
            "rhone_km_bollard_pair":        [0, 255, 230],
        }
        for p in placed:
            px = int((p["x"] + 1536) / 3072 * sw) - x0
            pz = int((p["z"] + 1536) / 3072 * sh) - z0
            col = colors[p["asset"]]
            r = 5 if "overlook" in p["asset"] or "cluster" in p["asset"] else 4
            if r <= px < cw - r and r <= pz < ch - r:
                crop[pz - r:pz + r + 1, px - r:px + r + 1] = col
        # Downsample cleanly by 2 for crisp fast inspection
        out_img = crop[::2, ::2]
        out_path = preview_dir / "rhone_placement_map.png"
        write_png_u8(out_path, out_img)
        print(f"[RHONE PLACE] Wrote {out_path}")


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--out-dir", type=pathlib.Path, default=DEFAULT_OUT_DIR)
    parser.add_argument("--preview-dir", type=pathlib.Path, default=None)
    parser.add_argument("--place-only", action="store_true")
    # Blender passes script args after `--`
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else sys.argv[1:]
    args = parser.parse_args(argv)
    if args.place_only:
        _place_in_venv(args.out_dir, args.preview_dir)
    else:
        _build_in_blender(args.out_dir, args.preview_dir)


if __name__ == "__main__":
    main()
