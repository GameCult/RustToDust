#!/usr/bin/env python3
"""High-craft Blender 5.3.1 generator & riverbank-grounded placement builder for
Sion's Rhone & Borgne Bridges, Canal Parapets & Waterfront Lighting Pack (Wave 6-B).

Outputs (strictly inside owned paths):
  - assets/kits/sion/props/sion_bridges_waterfront/bridge_parapet_bay_8m.glb
  - assets/kits/sion/props/sion_bridges_waterfront/bridge_abutment_pylon.glb
  - assets/kits/sion/props/sion_bridges_waterfront/bridge_twin_luminaire.glb
  - assets/kits/sion/props/sion_bridges_waterfront/river_flood_gauge_pier.glb
  - assets/kits/sion/props/sion_bridges_waterfront/canal_parapet_bench_bay_6m.glb
  - assets/kits/sion/props/sion_bridges_waterfront/footbridge_obs_balcony.glb
  - assets/kits/sion/props/sion_bridges_waterfront/placements.json

Contract:
  - Embedded glTF 2.0 JPEG PBR textures only (zero Draco / meshopt / KTX2).
  - Every material doubleSided=false.
  - Total GLB footprint strictly <= 1.6 MiB (1,677,721 bytes).
  - Auto-loaded by client/SionCuratedPropsRenderer.cs (zero C# edits).
  - Open graphic/plaque/gauge quads never use recalc_face_normals; -Z back faces
    flip U left-to-right; dot(normal, expected) > 0.99 asserted on every quad.
  - Deep buried skirts (-0.8 m to -1.5 m) on all piers, parapets, abutments, and pads.
  - Verified 0 overlaps vs buildings_cga.bin (>=3.5m), trees_sion.bin (>=3.5m),
    all existing curated manifests incl. rhone_promenade (>=3.5m),
    streets_sion.rstr carriageway/rail/markings, tracks_sion.rdtk,
    crossings_sion.json, and terrain_surface_mask.png water pixels.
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
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "sion_bridges_waterfront"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.6 * 1024 * 1024)  # 1,677,721 bytes hard budget

PROP_NAMES = [
    "bridge_parapet_bay_8m",
    "bridge_abutment_pylon",
    "bridge_twin_luminaire",
    "river_flood_gauge_pier",
    "canal_parapet_bench_bay_6m",
    "footbridge_obs_balcony",
]

# Crisp 5x7 bitmap font (French/Valais accented uppercase + lowercase units)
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
    "7": ("#####", "....#", "...#.", "..#..", ".#...", ".#...", "#...."),
    "8": (".###.", "#...#", "#...#", ".###.", "#...#", "#...#", ".###."),
    "9": (".###.", "#...#", "#...#", ".####", "....#", "....#", ".###."),
    "m": (".....", ".....", "##.#.", "#.#.#", "#.#.#", "#.#.#", "#.#.#"),
    ".": (".....", ".....", ".....", ".....", ".....", ".##..", ".##.."),
    "-": (".....", ".....", ".....", ".###.", ".....", ".....", "....."),
    "&": (".##..", "#..#.", ".##..", "#.#.#", "#..#.", "#..#.", ".##.#"),
    "•": (".....", ".....", "..#..", ".###.", "..#..", ".....", "....."),
    "/": ("....#", "...#.", "...#.", "..#..", ".#...", ".#...", "#...."),
    " ": (".....", ".....", ".....", ".....", ".....", ".....", "....."),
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


def _draw_text_centered(canvas, text: str, cx: int, y0: int, scale: int, color: tuple[int, int, int], gap: int = 1) -> None:
    tw = _text_width(text, scale, gap)
    _draw_text(canvas, text, cx - tw // 2, y0, scale, color, gap)


def _draw_rect_border(canvas, x0: int, y0: int, x1: int, y1: int, t: int, color: tuple[int, int, int]) -> None:
    canvas[y0:y0 + t, x0:x1] = color
    canvas[y1 - t:y1, x0:x1] = color
    canvas[y0:y1, x0:x0 + t] = color
    canvas[y0:y1, x1 - t:x1] = color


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

    # Right-handed coordinate conversion: Godot Y-up (x, y, z) <-> Blender Z-up (x, -z, y)
    def g2b(pt: Sequence[float] | Vector) -> Vector:
        return Vector((float(pt[0]), -float(pt[2]), float(pt[1])))

    def make_xf_g(center: Sequence[float], rot_deg: Sequence[float] = (0.0, 0.0, 0.0)) -> Matrix:
        t = Matrix.Translation(Vector((float(center[0]), float(center[1]), float(center[2]))))
        r = Euler((math.radians(rot_deg[0]), math.radians(rot_deg[1]), math.radians(rot_deg[2])), "YXZ").to_matrix().to_4x4()
        return t @ r

    # -----------------------------------------------------------------------
    # Procedural tileable PBR texture synthesis (compact embedded JPEGs)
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

    def save_jpeg(tmp_dir: pathlib.Path, name: str, arr_u8: np.ndarray, quality: int = 78) -> pathlib.Path:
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

        # 1) Poured Swiss bridge concrete (subtle formwork tie holes + alpine weathering)
        res = 256
        n1 = tileable_fbm(res, [(4, 0.35), (12, 0.35), (32, 0.20), (64, 0.10)], 601)
        n2 = tileable_fbm(res, [(16, 0.55), (48, 0.45)], 602)
        yy = np.arange(res, dtype=np.float32)[:, None] / res
        xx = np.arange(res, dtype=np.float32)[None, :] / res
        # Subtle vertical rain-streaking + horizontal formwork board lift lines
        streak = tileable_fbm(res, [(16, 0.7), (32, 0.3)], 603)
        streak_col = np.mean(streak, axis=0, keepdims=True)
        lift = np.minimum((yy * 4.0) % 1.0, 1.0 - ((yy * 4.0) % 1.0))
        lift_ao = np.clip(lift / 0.025, 0.80, 1.0)
        # Tie-rod dimples
        dy = ((yy * 2.0 + 0.5) % 1.0) - 0.5
        dx = ((xx * 4.0 + 0.5) % 1.0) - 0.5
        tie = np.clip((np.hypot(dx * 0.5, dy) - 0.025) / 0.015, 0.62, 1.0)
        val = (0.56 + 0.16 * (n1 - 0.5) + 0.08 * (n2 - 0.5) - 0.06 * (streak_col - 0.5)) * lift_ao * tie
        c_rgb = np.clip(np.stack([val * 1.01, val * 1.00, val * 0.96], axis=-1) * 255.0, 0, 255).astype(np.uint8)
        c_h = np.clip(n1 * 0.5 + n2 * 0.35 + lift_ao * 0.15, 0.0, 1.0)
        tex["concrete"] = {
            "alb": save_jpeg(td, "concrete_alb", c_rgb, 76),
            "nrm": save_jpeg(td, "concrete_nrm", height_to_normal(c_h, 3.0), 66),
        }

        # 2) Valais dressed limestone / gneiss ashlar (warm silver-beige blocks, crisp joints)
        res = 256
        rng = np.random.default_rng(612)
        warp = (tileable_fbm(res, [(4, 0.6), (8, 0.4)], 613) - 0.5) * 0.014
        n_courses = 6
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
            ns = int(rng.integers(3, 5))
            offs = 0.5 / ns if (c % 2 == 1) else 0.0
            wj = rng.uniform(0.82, 1.20, size=ns)
            edges = np.concatenate([[0.0], np.cumsum(wj) / np.sum(wj)])
            xs = (xx_s + offs) % 1.0
            sid = np.clip(np.searchsorted(edges, xs, side="right") - 1, 0, ns - 1)
            du = np.minimum(xs - edges[sid], edges[sid + 1] - xs) * ns
            dv = np.minimum(in_row, 1.0 - in_row)
            jmask = np.clip(np.minimum(du / 0.045, dv / 0.065), 0.0, 1.0)
            st_val = np.broadcast_to(rng.uniform(0.50, 0.72, size=ns)[sid], (res, res))
            st_warm = np.broadcast_to(rng.uniform(-0.03, 0.05, size=ns)[sid], (res, res))
            h_st[m] = jmask[m] * (0.60 + 0.40 * st_val[m])
            tone[m] = st_val[m]
            warm[m] = st_warm[m]
            joint[m] = 1.0 - jmask[m]
        micro = tileable_fbm(res, [(16, 0.45), (32, 0.35), (64, 0.20)], 614)
        h_st = np.clip(h_st * 0.8 + micro * 0.22, 0.0, 1.0)
        sr = np.clip(tone * 1.05 + warm * 1.3 + (micro - 0.5) * 0.14, 0.20, 0.88)
        sg = np.clip(tone * 1.00 + warm * 0.7 + (micro - 0.5) * 0.13, 0.20, 0.84)
        sb = np.clip(tone * 0.91 - warm * 0.3 + (micro - 0.5) * 0.11, 0.18, 0.78)
        stone_rgb = np.stack([sr, sg, sb], axis=-1)
        stone_rgb = stone_rgb * (1.0 - 0.68 * joint[..., None]) + np.array([0.20, 0.19, 0.17]) * (0.68 * joint[..., None])
        tex["limestone"] = {
            "alb": save_jpeg(td, "limestone_alb", np.clip(stone_rgb * 255, 0, 255).astype(np.uint8), 78),
            "nrm": save_jpeg(td, "limestone_nrm", height_to_normal(h_st, 4.8), 68),
        }

        # 3) Dark Valais gneiss / riprap stone (pier base & canal lower skirt)
        g_rgb = stone_rgb * np.array([0.62, 0.63, 0.66])
        tex["gneiss"] = {
            "alb": save_jpeg(td, "gneiss_alb", np.clip(g_rgb * 255, 0, 255).astype(np.uint8), 76),
            "nrm": tex["limestone"]["nrm"],
        }

        # 4) Warm Swiss alpine larch decking / bench slats
        res = 256
        ng = tileable_fbm(res, [(4, 0.35), (8, 0.25), (32, 0.25), (64, 0.15)], 621)
        yy = np.arange(res, dtype=np.float32)[:, None] / res
        stripes = 0.5 + 0.5 * np.sin((yy * 40.0 + ng * 3.8) * math.pi * 2.0)
        fib = tileable_fbm(res, [(16, 0.5), (64, 0.5)], 622)
        hw = np.clip(0.55 * stripes + 0.25 * ng + 0.20 * fib, 0.0, 1.0)
        seam = np.minimum((yy * 5.0) % 1.0, 1.0 - ((yy * 5.0) % 1.0))
        seam_ao = np.clip(seam / 0.032, 0.50, 1.0)
        lr = (0.50 + 0.20 * hw) * seam_ao
        lg = (0.36 + 0.15 * hw) * seam_ao
        lb = (0.22 + 0.08 * hw) * seam_ao
        larch_rgb = np.clip(np.stack([lr, lg, lb], axis=-1) * 255.0, 0, 255).astype(np.uint8)
        tex["larch"] = {
            "alb": save_jpeg(td, "larch_alb", larch_rgb, 78),
            "nrm": save_jpeg(td, "larch_nrm", height_to_normal(hw * seam_ao, 3.0), 66),
        }

        # 5) Galvanized steel spangle
        res = 128
        sp = tileable_fbm(res, [(6, 0.4), (16, 0.35), (40, 0.25)], 631)
        base = 0.64 + 0.16 * sp
        galv_rgb = np.clip(np.stack([base * 0.96, base * 0.99, base * 1.04], axis=-1) * 255.0, 0, 255).astype(np.uint8)
        tex["galv"] = {
            "alb": save_jpeg(td, "galv_alb", galv_rgb, 74),
            "nrm": save_jpeg(td, "galv_nrm", height_to_normal(sp, 1.3), 62),
        }

        # 6) Anthracite powder-coated bridge steel (RAL 7016)
        res = 128
        an = tileable_fbm(res, [(8, 0.5), (24, 0.5)], 641)
        av = 0.19 + 0.06 * an
        ant_rgb = np.clip(np.stack([av * 0.95, av * 1.00, av * 1.08], axis=-1) * 255.0, 0, 255).astype(np.uint8)
        tex["anthracite"] = {
            "alb": save_jpeg(td, "anthracite_alb", ant_rgb, 74),
        }

        # 7) Bronze heritage river plaques ATLAS (512x256, top=LE RHONE, bottom=LA BORGNE)
        pw, ph = 512, 256
        bn = tileable_fbm(256, [(8, 0.4), (24, 0.35), (64, 0.25)], 651)
        bn_wide = np.hstack([bn, bn])  # 256x512
        plaque = np.zeros((ph, pw, 3), dtype=np.float32)
        # Aged dark oxidized bronze field with warm verdigris/brass sheen
        plaque[..., 0] = 0.18 + 0.10 * bn_wide
        plaque[..., 1] = 0.15 + 0.08 * bn_wide
        plaque[..., 2] = 0.10 + 0.05 * bn_wide
        p_u8 = np.clip(plaque * 255.0, 0, 255).astype(np.uint8)

        brass = (224, 186, 108)
        brass_hi = (242, 212, 142)
        dark_in = (34, 28, 20)
        for idx_half, (title, subtitle) in enumerate([
            ("LE RHÔNE", "SION • VALAIS • 483m"),
            ("LA BORGNE", "SION • VALAIS • 483m"),
        ]):
            y_base = idx_half * 128
            # Outer raised brass frame & recessed dark inner bevel
            _draw_rect_border(p_u8, 8, y_base + 8, pw - 8, y_base + 120, 6, brass)
            _draw_rect_border(p_u8, 18, y_base + 18, pw - 18, y_base + 110, 2, dark_in)
            # Corner rivets
            for rx in (24, pw - 30):
                for ry in (y_base + 24, y_base + 98):
                    p_u8[ry:ry + 6, rx:rx + 6] = brass_hi
            # Mini Valais split shield left of text
            sx, sy = 38, y_base + 38
            p_u8[sy:sy + 52, sx:sx + 20] = (238, 232, 214)
            p_u8[sy:sy + 52, sx + 20:sx + 40] = (182, 40, 38)
            _draw_rect_border(p_u8, sx, sy, sx + 40, sy + 52, 2, brass)
            # Stylized Valais stars (simple crisp dots)
            for sry in (sy + 10, sy + 24, sy + 38):
                p_u8[sry:sry + 5, sx + 7:sx + 12] = (182, 40, 38)
                p_u8[sry:sry + 5, sx + 27:sx + 32] = (242, 236, 222)
            # Main river title + subtitle
            _draw_text_centered(p_u8, title, 286, y_base + 30, 5, brass_hi, gap=1)
            p_u8[y_base + 72:y_base + 75, 118:454] = brass
            _draw_text_centered(p_u8, subtitle, 286, y_base + 82, 2, brass, gap=1)

        tex["bronze_plaque"] = {"alb": save_jpeg(td, "bronze_plaque", p_u8, 86)}

        # 8) Hydrological staff flood gauge board (Swiss OFEV/FOEN style, 256x512!)
        gw, gh = 256, 512
        gauge = np.full((gh, gw, 3), (238, 240, 236), dtype=np.uint8)
        # Subtle steel border & mounting rivets
        _draw_rect_border(gauge, 0, 0, gw, gh, 8, (48, 54, 58))
        # Header band at top: OFEV / COTE RHONE
        gauge[8:64, 8:gw - 8] = (20, 54, 96)
        _draw_text_centered(gauge, "OFEV • SION", gw // 2, 16, 2, (244, 246, 248))
        _draw_text_centered(gauge, "COTE RHÔNE", gw // 2, 38, 2, (248, 210, 82))
        # Vertical scale 484m (top y=74) down to 480m (bottom y=474) -> 100 px per meter!
        # Draw classic E-pattern black/red alternating meter ticks!
        for meter_idx, label in enumerate(["484", "483", "482", "481", "480"]):
            ym = 76 + meter_idx * 94
            # Alternating meter vertical bar color (red for >= 483 flood alert, black below)
            col_bar = (196, 32, 34) if int(label) >= 483 else (22, 24, 28)
            gauge[ym:ym + 6, 12:92] = col_bar
            # Draw 5 sub-ticks per meter (0.2m intervals)
            if meter_idx < 4:
                for sub in range(1, 5):
                    ys = ym + int(sub * (94 / 5))
                    tick_w = 54 if sub % 2 == 0 else 34
                    gauge[ys - 2:ys + 3, 12:12 + tick_w] = col_bar
                # Right-side red/amber/blue flood warning stripe
                stripe_c = (212, 46, 40) if int(label) >= 484 else ((232, 148, 32) if int(label) == 483 else (46, 118, 178))
                gauge[ym + 4:ym + 90, gw - 24:gw - 12] = stripe_c
            # Big crisp elevation number cleanly in open white enamel space (x >= 100)
            num_y = ym + 6 if meter_idx == 0 else (ym - 30 if meter_idx == 4 else ym - 12)
            _draw_text(gauge, label + "m", 102, num_y, 4, col_bar, gap=1)
        # Bottom caption band
        gauge[476:gh - 8, 8:gw - 8] = (232, 234, 230)
        gauge[476:480, 8:gw - 8] = (48, 54, 58)
        _draw_text_centered(gauge, "M.S.M. VALAIS", gw // 2, 486, 2, (36, 40, 44))
        tex["flood_gauge"] = {"alb": save_jpeg(td, "flood_gauge", gauge, 86)}

        # 9) Observation balcony interpretive plaque (512x256, alpine peaks + LE RHONE)
        ow, oh = 512, 256
        obs = np.full((oh, ow, 3), (26, 38, 52), dtype=np.uint8)
        _draw_rect_border(obs, 6, 6, ow - 6, oh - 6, 5, (206, 178, 116))
        # Subtle alpine sky gradient
        for y in range(14, 150):
            t = (y - 14) / 136.0
            obs[y, 14:ow - 14] = (int(34 + 30 * t), int(58 + 52 * t), int(92 + 54 * t))
        # Crisp Pennine Alps silhouette ridge
        xs = np.arange(14, ow - 14)
        ridge = (
            118
            - 38 * np.exp(-((xs - 140) / 48.0) ** 2)
            - 52 * np.exp(-((xs - 270) / 56.0) ** 2)
            - 34 * np.exp(-((xs - 395) / 52.0) ** 2)
            - 10 * np.sin(xs * 0.08)
        ).astype(np.int32)
        for xi, ry in zip(xs, ridge):
            obs[max(18, ry):150, xi] = (232, 236, 240) if ry < 90 else (188, 198, 212)
            obs[min(150, max(18, ry + 8)):150, xi] = (46, 58, 72)
        # River ribbon across base
        obs[136:152, 14:ow - 14] = (38, 128, 172)
        # Labels on silhouette
        _draw_text_centered(obs, "VALÈRE", 140, 56, 2, (250, 246, 228))
        _draw_text_centered(obs, "LES ALPES", 270, 38, 2, (250, 246, 228))
        _draw_text_centered(obs, "LA BORGNE", 395, 62, 2, (250, 246, 228))
        # Bottom title panel
        obs[154:oh - 12, 12:ow - 12] = (24, 30, 36)
        _draw_text_centered(obs, "RHÔNE & BORGNE", ow // 2, 168, 4, (238, 206, 132))
        _draw_text_centered(obs, "SION • ALT. 483m • VALAIS", ow // 2, 210, 2, (226, 230, 234))
        tex["obs_plaque"] = {"alb": save_jpeg(td, "obs_plaque", obs, 86)}

        return tex

    def make_pbr_mat(name: str, maps: dict[str, pathlib.Path], metallic: float, roughness: float,
                     nrm_strength: float = 1.0, emissive: tuple[float, float, float] | None = None,
                     base_rgba: tuple[float, float, float, float] | None = None) -> bpy.types.Material:
        mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        nt = mat.node_tree
        nt.nodes.clear()
        out = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        if base_rgba is not None:
            bsdf.inputs["Base Color"].default_value = base_rgba
        if "alb" in maps:
            t_alb = nt.nodes.new("ShaderNodeTexImage")
            t_alb.image = bpy.data.images.load(str(maps["alb"]), check_existing=False)
            t_alb.image.colorspace_settings.name = "sRGB"
            nt.links.new(t_alb.outputs["Color"], bsdf.inputs["Base Color"])
        if "nrm" in maps:
            t_nrm = nt.nodes.new("ShaderNodeTexImage")
            t_nrm.image = bpy.data.images.load(str(maps["nrm"]), check_existing=False)
            t_nrm.image.colorspace_settings.name = "Non-Color"
            nrm = nt.nodes.new("ShaderNodeNormalMap")
            nrm.inputs["Strength"].default_value = nrm_strength
            nt.links.new(t_nrm.outputs["Color"], nrm.inputs["Color"])
            nt.links.new(nrm.outputs["Normal"], bsdf.inputs["Normal"])
        if emissive is not None:
            bsdf.inputs["Emission Color"].default_value = (*emissive, 1.0)
            bsdf.inputs["Emission Strength"].default_value = 3.0
        return mat

    def build_materials(tex: dict[str, dict[str, pathlib.Path]]) -> dict[str, bpy.types.Material]:
        return {
            "concrete": make_pbr_mat("concrete", tex["concrete"], 0.0, 0.88, 1.05),
            "limestone": make_pbr_mat("limestone", tex["limestone"], 0.0, 0.84, 1.35),
            "gneiss": make_pbr_mat("gneiss", tex["gneiss"], 0.0, 0.86, 1.25),
            "larch": make_pbr_mat("larch", tex["larch"], 0.0, 0.72, 0.95),
            "galv": make_pbr_mat("galv", tex["galv"], 0.86, 0.34, 0.45),
            "anthracite": make_pbr_mat("anthracite", tex["anthracite"], 0.65, 0.42, 0.3),
            "iron": make_pbr_mat("iron_dark", {}, 0.82, 0.44, base_rgba=(0.06, 0.065, 0.07, 1.0)),
            "bronze_trim": make_pbr_mat("bronze_trim", {}, 0.78, 0.38, base_rgba=(0.48, 0.36, 0.18, 1.0)),
            "lamp_warm": make_pbr_mat("lamp_warm", {}, 0.0, 0.18, base_rgba=(1.0, 0.84, 0.56, 1.0), emissive=(1.0, 0.76, 0.36)),
            "lantern_glass": make_pbr_mat("lantern_glass", {}, 0.0, 0.15, base_rgba=(1.0, 0.88, 0.64, 1.0), emissive=(1.0, 0.74, 0.32)),
            "bronze_plaque": make_pbr_mat("bronze_plaque", tex["bronze_plaque"], 0.35, 0.44),
            "flood_gauge": make_pbr_mat("flood_gauge", tex["flood_gauge"], 0.05, 0.28),
            "obs_plaque": make_pbr_mat("obs_plaque", tex["obs_plaque"], 0.15, 0.30),
        }

    # -----------------------------------------------------------------------
    # Geometry helpers (clean box-projected UVs + strictly outward open quads)
    # -----------------------------------------------------------------------

    def _apply_box_uv(bm: bmesh.types.BMesh, uv_layer, faces: list[bmesh.types.BMFace], scale: float) -> None:
        for f in faces:
            if not f.is_valid:
                continue
            f.normal_update()
            n = f.normal
            ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
            for loop in f.loops:
                co = loop.vert.co
                if az >= ax and az >= ay:
                    u, v = co.x * scale, co.y * scale
                elif ax >= ay:
                    u, v = co.y * scale, co.z * scale
                else:
                    u, v = co.x * scale, co.z * scale
                loop[uv_layer].uv = (u, v)

    def add_box(bm: bmesh.types.BMesh, uv_layer, size: Sequence[float], center_g: Sequence[float],
                mat_idx: int, rot_deg: Sequence[float] = (0.0, 0.0, 0.0),
                bevel: float = 0.0, uv_scale: float = 0.5) -> None:
        # Build unit cube in Godot local space, transform, convert to Blender Z-up
        xf = make_xf_g(center_g, rot_deg)
        res = bmesh.ops.create_cube(bm, size=1.0)
        verts = res["verts"]
        sx, sy, sz = float(size[0]), float(size[1]), float(size[2])
        for v in verts:
            local = Vector((v.co.x * sx, v.co.y * sy, v.co.z * sz))
            v.co = g2b(xf @ local)
        vert_set = set(verts)
        edges = [e for e in bm.edges if e.verts[0] in vert_set and e.verts[1] in vert_set]
        faces = [f for f in bm.faces if all(v in vert_set for v in f.verts)]
        if bevel > 0.0:
            bev = bmesh.ops.bevel(bm, geom=edges, offset=bevel, segments=1, affect="EDGES", clamp_overlap=True)
            faces = [f for f in (set(faces) | {g for g in bev.get("faces", [])}) if f.is_valid]
            bmesh.ops.recalc_face_normals(bm, faces=faces)
        else:
            bmesh.ops.recalc_face_normals(bm, faces=faces)
        for f in faces:
            f.material_index = mat_idx
            f.smooth = False
        _apply_box_uv(bm, uv_layer, faces, uv_scale)

    def add_cyl(bm: bmesh.types.BMesh, uv_layer, r0: float, r1: float, depth: float,
                center_g: Sequence[float], mat_idx: int, segs: int = 10,
                rot_deg: Sequence[float] = (0.0, 0.0, 0.0), smooth: bool = True,
                uv_scale: float = 0.8) -> None:
        # Cylinder axis along Godot +Y (vertical); rotate using Godot YXZ Euler
        xf = make_xf_g(center_g, rot_deg)
        res = bmesh.ops.create_cone(bm, cap_ends=True, cap_tris=False, segments=segs,
                                    radius1=r0, radius2=r1, depth=depth)
        verts = res["verts"]
        for v in verts:
            # Blender create_cone has axis along Z; treat (x, z, -y) as Godot (x, y_up, z)
            local_g = Vector((v.co.x, v.co.z, -v.co.y))
            v.co = g2b(xf @ local_g)
        vert_set = set(verts)
        faces = [f for f in bm.faces if all(v in vert_set for v in f.verts)]
        bmesh.ops.recalc_face_normals(bm, faces=faces)
        for f in faces:
            f.material_index = mat_idx
            f.smooth = smooth
        _apply_box_uv(bm, uv_layer, faces, uv_scale)

    def add_tube(bm: bmesh.types.BMesh, uv_layer, pts_g: list[tuple[float, float, float]],
                 radius: float, mat_idx: int, segs: int = 8, cap_ends: bool = True,
                 smooth: bool = True) -> None:
        """Sweep a circular tube along a 3D polyline in Godot coordinates."""
        pts = [g2b(p) for p in pts_g]
        rings: list[list[bmesh.types.BMVert]] = []
        up_ref = Vector((0.0, 0.0, 1.0))
        for i, p in enumerate(pts):
            if i == 0:
                tang = (pts[1] - pts[0]).normalized()
            elif i == len(pts) - 1:
                tang = (pts[-1] - pts[-2]).normalized()
            else:
                tang = (pts[i + 1] - pts[i - 1]).normalized()
            ref = Vector((1.0, 0.0, 0.0)) if abs(tang.dot(up_ref)) > 0.92 else up_ref
            n1 = tang.cross(ref).normalized()
            n2 = tang.cross(n1).normalized()
            ring = []
            for s in range(segs):
                a = 2.0 * math.pi * s / segs
                ring.append(bm.verts.new(p + (n1 * math.cos(a) + n2 * math.sin(a)) * radius))
            rings.append(ring)
        faces = []
        for i in range(len(rings) - 1):
            r0, r1 = rings[i], rings[i + 1]
            for s in range(segs):
                sn = (s + 1) % segs
                faces.append(bm.faces.new([r0[s], r0[sn], r1[sn], r1[s]]))
        if cap_ends:
            faces.append(bm.faces.new(list(reversed(rings[0]))))
            faces.append(bm.faces.new(rings[-1]))
        bmesh.ops.recalc_face_normals(bm, faces=faces)
        for f in faces:
            f.material_index = mat_idx
            f.smooth = smooth
        _apply_box_uv(bm, uv_layer, faces, 1.2)

    def add_oriented_quad(bm: bmesh.types.BMesh, uv_layer,
                          center_g: Sequence[float], right_g: Sequence[float], up_g: Sequence[float],
                          width: float, height: float,
                          u0: float, v0: float, u1: float, v1: float,
                          mat_idx: int, label: str) -> None:
        """Create an open graphic/plaque/gauge quad with guaranteed outward normal
        and left-to-right readable UVs. NEVER calls recalc_face_normals."""
        c = Vector(center_g)
        r = Vector(right_g).normalized()
        u = Vector(up_g).normalized()
        expected_g = r.cross(u).normalized()
        hw, hh = width * 0.5, height * 0.5
        v_bl = bm.verts.new(g2b(c - r * hw - u * hh))
        v_br = bm.verts.new(g2b(c + r * hw - u * hh))
        v_tr = bm.verts.new(g2b(c + r * hw + u * hh))
        v_tl = bm.verts.new(g2b(c - r * hw + u * hh))
        f = bm.faces.new([v_bl, v_br, v_tr, v_tl])
        f.material_index = mat_idx
        f.smooth = False
        f.normal_update()
        exp_b = g2b(expected_g).normalized()
        dot = f.normal.dot(exp_b)
        assert dot > 0.99, f"Sign quad '{label}' normal dot={dot:.4f} <= 0.99!"
        uvs = [(u0, v0), (u1, v0), (u1, v1), (u0, v1)]
        for loop, uv in zip(f.loops, uvs):
            loop[uv_layer].uv = uv

    def finish_mesh(name: str, bm: bmesh.types.BMesh, mat_list: list[bpy.types.Material]) -> bpy.types.Object:
        bm.normal_update()
        mesh = bpy.data.meshes.new(name)
        bm.to_mesh(mesh)
        bm.free()
        for m in mat_list:
            mesh.materials.append(m)
        obj = bpy.data.objects.new(name, mesh)
        bpy.context.scene.collection.objects.link(obj)
        return obj

    # -----------------------------------------------------------------------
    # 1) Swiss steel-arch bridge parapet & low Valais stone floodwall bay (8.0 m)
    # -----------------------------------------------------------------------
    def build_parapet_bay_8m(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        bm = bmesh.new()
        uv = bm.loops.layers.uv.new("UVMap")
        ml = [mats["concrete"], mats["galv"], mats["anthracite"], mats["iron"], mats["limestone"], mats["gneiss"]]
        M_CONC, M_GALV, M_ANT, M_IRON, M_LIME, M_GNEISS = 0, 1, 2, 3, 4, 5

        # Deep buried dark Valais gneiss floodwall foundation skirt (-1.50 m to +0.02 m)
        add_box(bm, uv, (8.02, 1.52, 0.56), (0.0, -0.74, 0.0), M_GNEISS, uv_scale=0.42)
        # Low dressed Valais limestone floodwall plinth (y = 0.02..0.38 m)
        add_box(bm, uv, (8.02, 0.36, 0.52), (0.0, 0.20, 0.0), M_LIME, bevel=0.018, uv_scale=0.45)
        # Bevelled concrete/limestone floodwall coping slabs with expansion joint reveals (y = 0.38..0.48 m)
        for cx in (-2.66, 0.0, 2.66):
            add_box(bm, uv, (2.60, 0.10, 0.62), (cx, 0.43, 0.01), M_CONC, bevel=0.014, uv_scale=0.40)
        # End dressed stone floodwall pilasters framing each 8 m bay
        for ex in (-3.92, 3.92):
            add_box(bm, uv, (0.24, 0.46, 0.60), (ex, 0.23, 0.0), M_GNEISS, bevel=0.015, uv_scale=0.50)
        # Drainage scupper notches with dark recessed steel grates
        for sx in (-2.0, 0.0, 2.0):
            add_box(bm, uv, (0.38, 0.07, 0.56), (sx, 0.10, 0.0), M_IRON)

        # Arch height profile: rises gracefully from 1.24 m at ends to 1.44 m at mid-span
        def arch_y(x: float) -> float:
            t = x / 4.0
            return 1.24 + 0.20 * (1.0 - t * t)

        # 5 galvanized steel H-profile stanchions with bolted baseplates
        post_xs = [-3.85, -1.925, 0.0, 1.925, 3.85]
        for px in post_xs:
            top_y = arch_y(px)
            post_h = top_y - 0.48
            mid_y = 0.48 + post_h * 0.5
            # Bolted base plate + 4 anchor bolts on coping top (y = 0.48)
            add_box(bm, uv, (0.24, 0.026, 0.24), (px, 0.493, 0.0), M_GALV, bevel=0.004)
            for bx in (-0.085, 0.085):
                for bz in (-0.085, 0.085):
                    add_cyl(bm, uv, 0.014, 0.014, 0.032, (px + bx, 0.515, bz), M_IRON, segs=6, smooth=False)
            # H-section web & front/back flanges
            add_box(bm, uv, (0.034, post_h, 0.11), (px, mid_y, 0.0), M_GALV)
            add_box(bm, uv, (0.11, post_h, 0.022), (px, mid_y, 0.06), M_GALV)
            add_box(bm, uv, (0.11, post_h, 0.022), (px, mid_y, -0.06), M_GALV)
            # Gusset stiffening plates at base
            add_box(bm, uv, (0.020, 0.16, 0.18), (px, 0.58, 0.0), M_ANT)
            # Saddle bracket cradling curved top rail
            add_box(bm, uv, (0.11, 0.075, 0.12), (px, top_y - 0.01, 0.0), M_ANT, bevel=0.008)

        # Sweeping steel-arch curved tubular top rail (anthracite)
        arch_pts = [(x, arch_y(x) + 0.04, 0.0) for x in [(-4.0 + i * 0.5) for i in range(17)]]
        add_tube(bm, uv, arch_pts, 0.048, M_ANT, segs=10)
        # Parallel brushed-galvanized inner pedestrian handrail on -Z side
        hand_pts = [(x, arch_y(x) - 0.10, -0.11) for x in [(-4.0 + i * 0.5) for i in range(17)]]
        add_tube(bm, uv, hand_pts, 0.028, M_GALV, segs=8)
        for px in post_xs:
            ty = arch_y(px) - 0.10
            add_box(bm, uv, (0.028, 0.028, 0.12), (px, ty, -0.055), M_ANT)

        # 5 horizontal stainless tension cables + end turnbuckles
        for cy in (0.60, 0.73, 0.86, 0.99, 1.12):
            add_tube(bm, uv, [(-3.98, cy, 0.0), (3.98, cy, 0.0)], 0.012, M_GALV, segs=6)
            for ex in (-3.92, 3.92):
                add_cyl(bm, uv, 0.020, 0.020, 0.11, (ex, cy, 0.0), M_IRON, segs=6, rot_deg=(0, 0, 90), smooth=False)

        # Secondary vertical intermediate galvanized pickets between stanchions (classic Swiss river rail)
        for ix in (-2.89, -0.96, 0.96, 2.89):
            iy_top = arch_y(ix) - 0.02
            ih = iy_top - 0.50
            add_cyl(bm, uv, 0.016, 0.016, ih, (ix, 0.50 + ih * 0.5, 0.0), M_GALV, segs=6, smooth=False)

        # Shallow steel arch belly rib connecting stanchions underneath top rail
        rib_pts = [(x, 0.54 + 0.52 * (1.0 - (x / 4.0) ** 2), 0.0) for x in [(-3.85 + i * 0.55) for i in range(15)]]
        add_tube(bm, uv, rib_pts, 0.030, M_ANT, segs=8)

        return finish_mesh("bridge_parapet_bay_8m", bm, ml)

    # -----------------------------------------------------------------------
    # 2) Historic dressed-limestone bridge abutment & corner pylon with heritage lantern
    # -----------------------------------------------------------------------
    def build_abutment_pylon(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        bm = bmesh.new()
        uv = bm.loops.layers.uv.new("UVMap")
        ml = [
            mats["limestone"], mats["gneiss"], mats["iron"],
            mats["bronze_trim"], mats["lantern_glass"], mats["bronze_plaque"],
        ]
        M_LIME, M_GNEISS, M_IRON, M_BRZ, M_GLOW, M_PLAQ = 0, 1, 2, 3, 4, 5

        # Deep buried gneiss foundation skirt (-1.40 m to +0.30 m)
        add_box(bm, uv, (1.82, 1.70, 1.62), (0.0, -0.55, 0.0), M_GNEISS, bevel=0.025, uv_scale=0.52)
        # Battered stepped gneiss plinth courses
        add_box(bm, uv, (1.68, 0.20, 1.48), (0.0, 0.40, 0.0), M_GNEISS, bevel=0.025, uv_scale=0.52)
        add_box(bm, uv, (1.56, 0.14, 1.36), (0.0, 0.57, 0.0), M_LIME, bevel=0.022, uv_scale=0.54)

        # Main dressed Valais limestone ashlar shaft
        add_box(bm, uv, (1.40, 1.68, 1.22), (0.0, 1.48, 0.0), M_LIME, bevel=0.022, uv_scale=0.50)
        # Alternating rusticated corner quoins (gneiss & limestone blocks)
        for qi, qy in enumerate((0.82, 1.14, 1.46, 1.78, 2.10)):
            qmat = M_GNEISS if (qi % 2 == 0) else M_LIME
            qw = 0.24 if (qi % 2 == 0) else 0.18
            for qx in (-0.66, 0.66):
                for qz in (-0.57, 0.57):
                    add_box(bm, uv, (qw, 0.28, 0.20), (qx, qy, qz), qmat, bevel=0.016, uv_scale=0.58)
        # Bronze-accented belt moulding & heavy overhanging cornice cap
        add_box(bm, uv, (1.48, 0.08, 1.30), (0.0, 0.72, 0.0), M_GNEISS, bevel=0.016, uv_scale=0.55)
        add_box(bm, uv, (1.62, 0.14, 1.44), (0.0, 2.34, 0.0), M_LIME, bevel=0.022, uv_scale=0.55)
        add_box(bm, uv, (1.76, 0.18, 1.58), (0.0, 2.50, 0.0), M_LIME, bevel=0.026, uv_scale=0.55)
        add_box(bm, uv, (1.50, 0.04, 1.32), (0.0, 2.61, 0.0), M_BRZ, bevel=0.008)
        # Sculpted stepped pyramidal Valais stone cap
        add_box(bm, uv, (1.38, 0.14, 1.20), (0.0, 2.70, 0.0), M_LIME, bevel=0.025, uv_scale=0.55)
        add_box(bm, uv, (0.96, 0.14, 0.82), (0.0, 2.84, 0.0), M_GNEISS, bevel=0.020, uv_scale=0.55)

        # Bronze bezel frames + OPEN non-mirrored plaques on +Z ("LE RHONE") and -Z ("LA BORGNE")
        # Front +Z plaque (atlas top half: v=[0.5, 1.0])
        add_box(bm, uv, (1.06, 0.58, 0.055), (0.0, 1.56, 0.615), M_BRZ, bevel=0.008)
        add_oriented_quad(
            bm, uv,
            center_g=(0.0, 1.56, 0.650),
            right_g=(1.0, 0.0, 0.0),   # looking from +Z toward origin: right is +X, normal=+Z
            up_g=(0.0, 1.0, 0.0),
            width=0.96, height=0.48,
            u0=0.0, v0=0.5, u1=1.0, v1=1.0,
            mat_idx=M_PLAQ,
            label="pylon_front_le_rhone",
        )
        # Back -Z plaque (atlas bottom half: v=[0.0, 0.5]; flipped viewer-right = -X!)
        add_box(bm, uv, (1.06, 0.58, 0.055), (0.0, 1.56, -0.615), M_BRZ, bevel=0.008)
        add_oriented_quad(
            bm, uv,
            center_g=(0.0, 1.56, -0.650),
            right_g=(-1.0, 0.0, 0.0),  # looking from -Z toward origin: right is -X, normal=-Z
            up_g=(0.0, 1.0, 0.0),
            width=0.96, height=0.48,
            u0=0.0, v0=0.0, u1=1.0, v1=0.5,
            mat_idx=M_PLAQ,
            label="pylon_back_la_borgne",
        )

        # Tall wrought-iron heritage abutment lantern + ornate scroll brackets + glowing hexagonal glass
        add_box(bm, uv, (0.56, 0.06, 0.56), (0.0, 2.94, 0.0), M_IRON, bevel=0.008)
        add_cyl(bm, uv, 0.085, 0.058, 0.62, (0.0, 3.28, 0.0), M_IRON, segs=8, smooth=False)
        add_cyl(bm, uv, 0.115, 0.115, 0.05, (0.0, 3.30, 0.0), M_BRZ, segs=8, smooth=False)
        for ang in (0, 90, 180, 270):
            rad = math.radians(ang)
            cx, cz = math.cos(rad), math.sin(rad)
            pts = [
                (cx * 0.25, 2.96, cz * 0.25),
                (cx * 0.30, 3.22, cz * 0.30),
                (cx * 0.18, 3.44, cz * 0.18),
                (cx * 0.08, 3.54, cz * 0.08),
            ]
            add_tube(bm, uv, pts, 0.018, M_IRON, segs=6)
        # Lantern base, warm glowing hexagonal glass cage, corner mullions, peaked roof & bronze finial
        add_cyl(bm, uv, 0.18, 0.24, 0.10, (0.0, 3.60, 0.0), M_IRON, segs=6, smooth=False)
        add_cyl(bm, uv, 0.21, 0.26, 0.54, (0.0, 3.92, 0.0), M_GLOW, segs=6, smooth=False)
        for k in range(6):
            a = k * math.pi / 3.0
            pts = [
                (math.cos(a) * 0.22, 3.62, math.sin(a) * 0.22),
                (math.cos(a) * 0.27, 4.19, math.sin(a) * 0.27),
            ]
            add_tube(bm, uv, pts, 0.015, M_IRON, segs=5)
        add_cyl(bm, uv, 0.32, 0.09, 0.26, (0.0, 4.32, 0.0), M_IRON, segs=6, smooth=False)
        add_cyl(bm, uv, 0.10, 0.10, 0.05, (0.0, 4.46, 0.0), M_BRZ, segs=6, smooth=False)
        add_cyl(bm, uv, 0.038, 0.010, 0.26, (0.0, 4.61, 0.0), M_BRZ, segs=6, smooth=False)

        return finish_mesh("bridge_abutment_pylon", bm, ml)

    # -----------------------------------------------------------------------
    # 3) Tall twin-arm Swiss alpine bridge luminaire (6.8 m tall, 4.2 m span)
    # -----------------------------------------------------------------------
    def build_twin_luminaire(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        bm = bmesh.new()
        uv = bm.loops.layers.uv.new("UVMap")
        ml = [mats["concrete"], mats["anthracite"], mats["galv"], mats["lamp_warm"], mats["iron"]]
        M_CONC, M_ANT, M_GALV, M_GLOW, M_IRON = 0, 1, 2, 3, 4

        # Deep octagonal concrete pier footing skirted to -0.80 m
        add_cyl(bm, uv, 0.40, 0.34, 1.05, (0.0, -0.275, 0.0), M_CONC, segs=8, smooth=False, uv_scale=0.6)
        add_cyl(bm, uv, 0.30, 0.28, 0.04, (0.0, 0.27, 0.0), M_ANT, segs=8, smooth=False)
        for k in range(6):
            a = k * math.pi / 3.0
            add_cyl(bm, uv, 0.018, 0.018, 0.05, (math.cos(a) * 0.22, 0.31, math.sin(a) * 0.22), M_IRON, segs=6, smooth=False)

        # Tapered octagonal Swiss highway-bridge mast (lower galvanized collar + anthracite shaft)
        add_cyl(bm, uv, 0.165, 0.135, 1.15, (0.0, 0.86, 0.0), M_GALV, segs=8, smooth=False)
        add_box(bm, uv, (0.11, 0.42, 0.03), (0.0, 0.92, 0.155), M_ANT, bevel=0.004)  # inspection hatch
        add_cyl(bm, uv, 0.148, 0.148, 0.06, (0.0, 1.46, 0.0), M_ANT, segs=8, smooth=False)
        add_cyl(bm, uv, 0.130, 0.088, 4.95, (0.0, 3.96, 0.0), M_ANT, segs=8, smooth=True)
        # Crown collar & lightning/cap finial
        add_cyl(bm, uv, 0.105, 0.105, 0.12, (0.0, 6.46, 0.0), M_GALV, segs=8, smooth=False)
        add_cyl(bm, uv, 0.095, 0.025, 0.20, (0.0, 6.62, 0.0), M_ANT, segs=8, smooth=False)

        # Sweeping dual curved cantilever arms (+/-X, 4.2 m span tip-to-tip)
        for side in (-1.0, 1.0):
            arm_pts = [
                (side * 0.05, 5.78, 0.0),
                (side * 0.35, 6.12, 0.0),
                (side * 0.82, 6.38, 0.0),
                (side * 1.32, 6.50, 0.0),
                (side * 1.72, 6.54, 0.0),
            ]
            add_tube(bm, uv, arm_pts, 0.044, M_GALV, segs=8)
            # Welded diagonal gusset strut bracing arm
            strut_pts = [(side * 0.09, 5.45, 0.0), (side * 0.68, 6.26, 0.0)]
            add_tube(bm, uv, strut_pts, 0.022, M_ANT, segs=6)
            # Sleek aerodynamic LED cobra head housing
            hx = side * 1.92
            add_box(bm, uv, (0.64, 0.095, 0.34), (hx, 6.56, 0.0), M_ANT, bevel=0.018)
            # Cooling fin ribs on top
            for fz in (-0.11, 0.0, 0.11):
                add_box(bm, uv, (0.50, 0.032, 0.028), (hx, 6.62, fz), M_GALV)
            # Recessed warm amber LED optical diffuser panel facing downward
            add_box(bm, uv, (0.50, 0.024, 0.24), (hx, 6.504, 0.0), M_GLOW)

        return finish_mesh("bridge_twin_luminaire", bm, ml)

    # -----------------------------------------------------------------------
    # 4) Concrete & gneiss stepped river-bank mooring / flood-gauge pier
    # -----------------------------------------------------------------------
    def build_flood_gauge_pier(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        bm = bmesh.new()
        uv = bm.loops.layers.uv.new("UVMap")
        ml = [mats["concrete"], mats["gneiss"], mats["galv"], mats["iron"], mats["flood_gauge"]]
        M_CONC, M_GNEISS, M_GALV, M_IRON, M_GAUGE = 0, 1, 2, 3, 4

        # Deep buried gneiss riprap/ashlar retaining block (-1.50 m to +0.20 m)
        add_box(bm, uv, (3.20, 1.70, 2.20), (0.0, -0.65, 0.0), M_GNEISS, bevel=0.03, uv_scale=0.45)
        # Upper stepped river-bank concrete deck tier (z=-1.05..+0.40, y=0..0.72)
        add_box(bm, uv, (3.10, 0.56, 1.48), (0.0, 0.44, -0.34), M_CONC, bevel=0.025, uv_scale=0.40)
        # Lower riverside mooring landing step (+Z water side)
        add_box(bm, uv, (2.20, 0.28, 0.90), (-0.42, 0.26, 0.72), M_CONC, bevel=0.02, uv_scale=0.42)
        # Coping edge strip along upper lip
        add_box(bm, uv, (3.16, 0.09, 0.40), (0.0, 0.745, 0.26), M_CONC, bevel=0.014, uv_scale=0.45)

        # Vertical hydrological staff gauge monolith pylon on right riverside corner (+X, +Z)
        add_box(bm, uv, (0.76, 3.92, 0.48), (1.06, 0.46, 0.84), M_CONC, bevel=0.02, uv_scale=0.45)
        add_box(bm, uv, (0.84, 0.14, 0.56), (1.06, 2.49, 0.84), M_CONC, bevel=0.02, uv_scale=0.50)

        # Crisp enameled FOEN/OFEV flood gauge board (480m..484m) on +Z water face!
        add_box(bm, uv, (0.58, 1.96, 0.03), (1.06, 1.18, 1.095), M_IRON, bevel=0.005)
        add_oriented_quad(
            bm, uv,
            center_g=(1.06, 1.18, 1.116),
            right_g=(1.0, 0.0, 0.0),   # facing +Z, normal=+Z
            up_g=(0.0, 1.0, 0.0),
            width=0.54, height=1.90,
            u0=0.0, v0=0.0, u1=1.0, v1=1.0,
            mat_idx=M_GAUGE,
            label="gauge_front_480_484",
        )
        # Back -Z readable inspection gauge board raised cleanly above the +0.79m coping deck!
        # Flipped right_g = -X, normal = -Z, text reads left-to-right; 480m..484m fully unoccluded!
        add_box(bm, uv, (0.58, 1.54, 0.03), (1.06, 1.65, 0.585), M_IRON, bevel=0.005)
        add_oriented_quad(
            bm, uv,
            center_g=(1.06, 1.65, 0.564),
            right_g=(-1.0, 0.0, 0.0),  # facing -Z, normal=-Z, text reads left-to-right!
            up_g=(0.0, 1.0, 0.0),
            width=0.54, height=1.48,
            u0=0.0, v0=0.0, u1=1.0, v1=1.0,
            mat_idx=M_GAUGE,
            label="gauge_back_480_484",
        )

        # Galvanized steel vertical access ladder on +Z face with curved grab-loops
        lx = -0.58
        for side in (-0.23, 0.23):
            add_cyl(bm, uv, 0.022, 0.022, 2.02, (lx + side, 0.08, 1.24), M_GALV, segs=8)
            # Curved grab handle rising onto upper pier deck
            loop_pts = [
                (lx + side, 1.08, 1.24),
                (lx + side, 1.38, 1.18),
                (lx + side, 1.46, 0.92),
                (lx + side, 1.34, 0.60),
                (lx + side, 0.72, 0.56),
            ]
            add_tube(bm, uv, loop_pts, 0.020, M_GALV, segs=6)
            # Wall standoffs
            for sy in (-0.55, 0.15, 0.75):
                add_box(bm, uv, (0.04, 0.04, 0.20), (lx + side, sy, 1.14), M_IRON)
        for ry in (-0.75, -0.45, -0.15, 0.15, 0.45, 0.75, 1.02):
            add_cyl(bm, uv, 0.015, 0.015, 0.48, (lx, ry, 1.24), M_GALV, segs=6, rot_deg=(0, 0, 90))

        # 2 forged iron mooring rings in recessed wall plates
        for rx in (-1.26, 0.26):
            add_box(bm, uv, (0.20, 0.20, 0.04), (rx, 0.44, 0.42), M_IRON, bevel=0.005)
            ring_pts = [
                (rx + math.cos(i * math.pi / 5.0) * 0.10, 0.34 + math.sin(i * math.pi / 5.0) * 0.10, 0.49)
                for i in range(11)
            ]
            add_tube(bm, uv, ring_pts, 0.018, M_IRON, segs=6, cap_ends=False)

        # Cast-iron mooring mushroom bollard on upper corner
        add_box(bm, uv, (0.34, 0.04, 0.34), (-1.12, 0.74, -0.42), M_IRON, bevel=0.005)
        add_cyl(bm, uv, 0.095, 0.080, 0.36, (-1.12, 0.94, -0.42), M_IRON, segs=10)
        add_cyl(bm, uv, 0.145, 0.125, 0.08, (-1.12, 1.12, -0.42), M_IRON, segs=10)

        return finish_mesh("river_flood_gauge_pier", bm, ml)

    # -----------------------------------------------------------------------
    # 5) Swiss canal-bank stone parapet & pedestrian bench bay (6.0 m)
    # -----------------------------------------------------------------------
    def build_canal_parapet_bench_6m(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        bm = bmesh.new()
        uv = bm.loops.layers.uv.new("UVMap")
        ml = [mats["limestone"], mats["gneiss"], mats["larch"], mats["anthracite"], mats["galv"]]
        M_LIME, M_GNEISS, M_LARCH, M_ANT, M_GALV = 0, 1, 2, 3, 4

        # Buried paved limestone apron pad (-1.00 m to +0.06 m) so bench & wall never float!
        add_box(bm, uv, (6.02, 1.06, 1.66), (0.0, -0.47, -0.18), M_GNEISS, bevel=0.015, uv_scale=0.45)
        add_box(bm, uv, (6.00, 0.10, 1.56), (0.0, 0.05, -0.22), M_LIME, bevel=0.015, uv_scale=0.42)

        # Stone canal-bank low floodwall along +Z water edge (top y=0.92 m, buried down to -1.00 m!)
        add_box(bm, uv, (6.02, 1.38, 0.54), (0.0, -0.31, 0.42), M_GNEISS, bevel=0.016, uv_scale=0.46)
        add_box(bm, uv, (6.02, 0.46, 0.50), (0.0, 0.58, 0.42), M_LIME, bevel=0.018, uv_scale=0.48)
        # Bevelled overhanging coping slabs with joint reveals
        for cx in (-1.98, 0.0, 1.98):
            add_box(bm, uv, (1.94, 0.14, 0.62), (cx, 0.85, 0.42), M_LIME, bevel=0.022, uv_scale=0.52)
        # Galvanized steel safety rail crowning the low floodwall
        for rx in (-2.42, -0.82, 0.82, 2.42):
            add_cyl(bm, uv, 0.020, 0.020, 0.24, (rx, 1.03, 0.42), M_ANT, segs=6, smooth=False)
        add_tube(bm, uv, [(-2.60, 1.15, 0.42), (2.60, 1.15, 0.42)], 0.024, M_GALV, segs=8)
        # End return stone piers framing the 6 m bay
        for px in (-2.76, 2.76):
            add_box(bm, uv, (0.52, 1.06, 0.64), (px, 0.50, 0.42), M_LIME, bevel=0.022, uv_scale=0.55)
            add_box(bm, uv, (0.60, 0.12, 0.72), (px, 1.06, 0.42), M_GNEISS, bevel=0.022, uv_scale=0.55)

        # Compact galvanized Swiss promenade litter bin on right end of apron (matching rhone_promenade_way.jpg)
        add_cyl(bm, uv, 0.04, 0.04, 0.72, (2.18, 0.46, -0.34), M_ANT, segs=8, smooth=False)
        add_cyl(bm, uv, 0.17, 0.18, 0.52, (2.18, 0.68, -0.34), M_GALV, segs=10, smooth=True)
        add_cyl(bm, uv, 0.19, 0.15, 0.10, (2.18, 0.98, -0.34), M_ANT, segs=10, smooth=False)

        # Integrated cantilevered Alpine larch & anthracite-steel bench facing the river (+Z)
        for lx in (-1.12, 0.0, 1.12):
            add_box(bm, uv, (0.07, 0.42, 0.08), (lx, 0.28, -0.34), M_ANT, bevel=0.006)
            add_box(bm, uv, (0.14, 0.02, 0.46), (lx, 0.11, -0.30), M_GALV, bevel=0.003)
            # Seat cradle arm
            add_box(bm, uv, (0.06, 0.06, 0.50), (lx, 0.47, -0.26), M_ANT, bevel=0.005)
            # Backrest angled spine
            add_box(bm, uv, (0.06, 0.48, 0.055), (lx, 0.69, -0.52), M_ANT, rot_deg=(-14, 0, 0), bevel=0.005)
        # Armrests on outer ends
        for ax in (-1.34, 1.34):
            add_box(bm, uv, (0.055, 0.038, 0.40), (ax, 0.66, -0.28), M_GALV, bevel=0.006)
            add_box(bm, uv, (0.04, 0.20, 0.04), (ax, 0.56, -0.11), M_ANT)
        # 5 seat larch slats
        for i in range(5):
            sz = -0.46 + i * 0.098
            add_box(bm, uv, (2.78, 0.042, 0.078), (0.0, 0.515, sz), M_LARCH, bevel=0.006, uv_scale=0.65)
        # 3 angled backrest larch slats
        for i in range(3):
            by = 0.66 + i * 0.115
            bz = -0.49 - i * 0.028
            add_box(bm, uv, (2.78, 0.088, 0.038), (0.0, by, bz), M_LARCH, rot_deg=(-14, 0, 0), bevel=0.006, uv_scale=0.65)

        return finish_mesh("canal_parapet_bench_bay_6m", bm, ml)

    # -----------------------------------------------------------------------
    # 6) Cantilevered timber-and-steel river-crossing observation balcony
    # -----------------------------------------------------------------------
    def build_obs_balcony(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
        bm = bmesh.new()
        uv = bm.loops.layers.uv.new("UVMap")
        ml = [mats["concrete"], mats["gneiss"], mats["anthracite"], mats["galv"], mats["larch"], mats["obs_plaque"]]
        M_CONC, M_GNEISS, M_ANT, M_GALV, M_LARCH, M_PLAQ = 0, 1, 2, 3, 4, 5

        # Heavy riverside abutment anchor block deeply buried to -1.50 m!
        add_box(bm, uv, (4.80, 1.50, 1.30), (0.0, -0.75, -0.82), M_GNEISS, bevel=0.025, uv_scale=0.45)
        add_box(bm, uv, (4.86, 0.24, 1.36), (0.0, 0.06, -0.82), M_CONC, bevel=0.02, uv_scale=0.42)

        # Twin cantilevered steel I-beam girders + angled diagonal knee-braces projecting over +Z
        for gx in (-1.55, 1.55):
            # Top/bottom flanges & web
            add_box(bm, uv, (0.20, 0.036, 2.75), (gx, 0.05, 0.36), M_ANT)
            add_box(bm, uv, (0.20, 0.036, 2.75), (gx, -0.21, 0.36), M_ANT)
            add_box(bm, uv, (0.044, 0.24, 2.75), (gx, -0.08, 0.36), M_ANT)
            # Diagonal structural knee brace from buried abutment up to outer deck beam
            add_tube(bm, uv, [(gx, -1.08, -0.26), (gx, -0.18, 1.32)], 0.065, M_ANT, segs=8)
            # Gusset plate at abutment socket
            add_box(bm, uv, (0.36, 0.56, 0.08), (gx, -0.10, -0.18), M_GALV, bevel=0.008)
        # Front & mid steel cross-beams
        for cz in (-0.12, 0.78, 1.66):
            add_box(bm, uv, (4.48, 0.16, 0.12), (0.0, -0.06, cz), M_ANT, bevel=0.008)

        # Alpine larch plank deck (4.4 m wide x 2.65 m deep, individual chamfered boards!)
        n_planks = 14
        for i in range(n_planks):
            pz = -0.82 + i * 0.192
            add_box(bm, uv, (4.42, 0.06, 0.166), (0.0, 0.10, pz), M_LARCH, bevel=0.008, uv_scale=0.52)
        # Perimeter steel deck edge fascia channel
        add_box(bm, uv, (4.50, 0.22, 0.06), (0.0, 0.04, 1.78), M_GALV, bevel=0.006)
        for sx in (-2.22, 2.22):
            add_box(bm, uv, (0.06, 0.22, 2.68), (sx, 0.04, 0.44), M_GALV, bevel=0.006)

        # Galvanized steel perimeter safety railing + warm larch handrail cap
        front_posts = [-2.16, -0.72, 0.72, 2.16]
        for px in front_posts:
            add_box(bm, uv, (0.065, 1.12, 0.065), (px, 0.68, 1.72), M_GALV, bevel=0.006)
            add_box(bm, uv, (0.14, 0.024, 0.14), (px, 0.14, 1.72), M_ANT)
        for sx in (-2.16, 2.16):
            for sz in (-0.82, 0.04, 0.90):
                add_box(bm, uv, (0.065, 1.12, 0.065), (sx, 0.68, sz), M_GALV, bevel=0.006)
        # Brushed larch handrail caps
        add_box(bm, uv, (4.44, 0.065, 0.12), (0.0, 1.25, 1.72), M_LARCH, bevel=0.012, uv_scale=0.60)
        for sx in (-2.16, 2.16):
            add_box(bm, uv, (0.12, 0.065, 2.64), (sx, 1.25, 0.44), M_LARCH, bevel=0.012, uv_scale=0.60)
        # 5 stainless tension cables along front & both sides
        for cy in (0.30, 0.48, 0.66, 0.84, 1.02):
            add_tube(bm, uv, [(-2.16, cy, 1.72), (2.16, cy, 1.72)], 0.010, M_GALV, segs=6)
            for sx in (-2.16, 2.16):
                add_tube(bm, uv, [(sx, cy, -0.82), (sx, cy, 1.72)], 0.010, M_GALV, segs=6)

        # Tilted interpretive bronze/enamel plaque facing inland (-Z viewer looking out toward +Z river!)
        # Build backing frame directly from the EXACT (right_q, up_q, nrm_q) orthonormal basis
        tilt = math.radians(42.0)  # tilted 42° up from -Z toward +Y
        up_q = Vector((0.0, math.cos(tilt), math.sin(tilt)))
        right_q = Vector((-1.0, 0.0, 0.0))  # (-1,0,0) x (0,c,s) = (0, s, -c)
        nrm_q = right_q.cross(up_q).normalized()
        c_frame = Vector((0.0, 1.18, 1.56))
        # Create bevelled steel backing plate directly in (right_q, up_q, nrm_q) frame
        bw, bh, bt = 0.98 * 0.5, 0.52 * 0.5, 0.045 * 0.5
        res_f = bmesh.ops.create_cube(bm, size=1.0)
        fv = res_f["verts"]
        for v in fv:
            local_g = c_frame + right_q * (v.co.x * 2.0 * bw) + up_q * (v.co.y * 2.0 * bh) + nrm_q * (v.co.z * 2.0 * bt)
            v.co = g2b(local_g)
        fset = set(fv)
        ffaces = [f for f in bm.faces if all(v in fset for v in f.verts)]
        bmesh.ops.recalc_face_normals(bm, faces=ffaces)
        for f in ffaces:
            f.material_index = M_ANT
            f.smooth = False
        _apply_box_uv(bm, uv, ffaces, 0.8)

        c_plaque = c_frame + nrm_q * (bt + 0.008)
        add_oriented_quad(
            bm, uv,
            center_g=tuple(c_plaque),
            right_g=tuple(right_q),
            up_g=tuple(up_q),
            width=0.90, height=0.45,
            u0=0.0, v0=0.0, u1=1.0, v1=1.0,
            mat_idx=M_PLAQ,
            label="balcony_interpretive_plaque",
        )
        # Twin angled steel lectern legs anchoring plaque frame to front rail
        for lx in (-0.36, 0.36):
            add_tube(bm, uv, [(lx, 1.04, 1.63), (lx, 0.98, 1.72)], 0.018, M_ANT, segs=6)

        return finish_mesh("footbridge_obs_balcony", bm, ml)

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
        for img in doc.get("images", []):
            mt = img.get("mimeType", "")
            assert mt == "image/jpeg", f"Expected image/jpeg, got '{mt}' in {path.name}"
        return {
            "name": path.name,
            "bytes": len(raw),
            "mats": len(doc.get("materials", [])),
            "imgs": len(doc.get("images", [])),
        }

    bpy.ops.wm.read_factory_settings(use_empty=True)
    results = []
    with tempfile.TemporaryDirectory(prefix="sion_bridges_tex_") as td:
        tex = generate_textures(pathlib.Path(td))
        mats = build_materials(tex)
        builders = [
            build_parapet_bay_8m,
            build_abutment_pylon,
            build_twin_luminaire,
            build_flood_gauge_pier,
            build_canal_parapet_bench_6m,
            build_obs_balcony,
        ]
        for fn, pname in zip(builders, PROP_NAMES):
            obj = fn(mats)
            info = export_glb_verified(obj, out_dir / f"{pname}.glb")
            results.append(info)
            bpy.data.objects.remove(obj, do_unlink=True)

    total_bytes = sum(r["bytes"] for r in results)
    print(f"[BRIDGES BUILD] Exported {len(results)} GLBs:")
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

    preview_dir.mkdir(parents=True, exist_ok=True)

    def setup_scene(res_x: int, res_y: int):
        bpy.ops.wm.read_factory_settings(use_empty=True)
        sc = bpy.context.scene
        sc.render.engine = "BLENDER_EEVEE"
        sc.render.resolution_x = res_x
        sc.render.resolution_y = res_y
        sc.render.resolution_percentage = 100
        sc.render.image_settings.file_format = "PNG"
        sc.view_settings.view_transform = "Standard"
        sc.view_settings.look = "None"
        sc.view_settings.exposure = 0.15
        world = bpy.data.worlds.new("World")
        sc.world = world
        world.use_nodes = True
        bg = world.node_tree.nodes.get("Background")
        bg.inputs["Color"].default_value = (0.72, 0.80, 0.90, 1.0)
        bg.inputs["Strength"].default_value = 0.95
        # Sun key light
        sun_d = bpy.data.lights.new("Sun", type="SUN")
        sun_d.energy = 3.2
        sun_d.color = (1.0, 0.95, 0.86)
        sun = bpy.data.objects.new("Sun", sun_d)
        sc.collection.objects.link(sun)
        sun.rotation_euler = (math.radians(52), math.radians(12), math.radians(34))
        # Cool fill light from opposite side
        fill_d = bpy.data.lights.new("Fill", type="AREA")
        fill_d.energy = 280.0
        fill_d.size = 10.0
        fill_d.color = (0.82, 0.90, 1.0)
        fill = bpy.data.objects.new("Fill", fill_d)
        sc.collection.objects.link(fill)
        fill.location = (-8.0, 8.0, 6.0)
        fill.rotation_euler = (math.radians(60), 0.0, math.radians(-135))
        return sc

    def add_ground(sc, w=40.0, d=40.0, z=0.0, col=(0.44, 0.46, 0.44, 1.0)):
        bpy.ops.mesh.primitive_plane_add(size=1.0, location=(0.0, 0.0, z))
        g = bpy.context.active_object
        g.scale = (w, d, 1.0)
        m = bpy.data.materials.new("Ground")
        m.use_nodes = True
        bsdf = m.node_tree.nodes["Principled BSDF"]
        bsdf.inputs["Base Color"].default_value = col
        bsdf.inputs["Roughness"].default_value = 0.92
        g.data.materials.append(m)
        return g

    def import_glb(path: pathlib.Path, loc=(0, 0, 0), rot_z_deg=0.0):
        before = set(bpy.data.objects)
        bpy.ops.import_scene.gltf(filepath=str(path))
        new_objs = [o for o in bpy.data.objects if o not in before]
        root = bpy.data.objects.new(f"grp_{path.stem}", None)
        bpy.context.scene.collection.objects.link(root)
        root.location = loc
        root.rotation_euler = (0.0, 0.0, math.radians(rot_z_deg))
        for o in new_objs:
            if o.parent is None:
                o.parent = root
        return root

    def look_cam(sc, pos, target, lens=42.0):
        cd = bpy.data.cameras.new("Cam")
        cd.lens = lens
        cd.clip_end = 200.0
        cam = bpy.data.objects.new("Cam", cd)
        sc.collection.objects.link(cam)
        cam.location = Vector(pos)
        direction = Vector(target) - Vector(pos)
        cam.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
        sc.camera = cam
        return cam

    def render_tile(sc, path: pathlib.Path):
        sc.render.filepath = str(path)
        bpy.ops.render.render(write_still=True)

    def read_png_rgb(path: pathlib.Path) -> np.ndarray:
        img = bpy.data.images.load(str(path), check_existing=False)
        w, h = img.size
        px = np.array(img.pixels[:], dtype=np.float32).reshape(h, w, 4)
        bpy.data.images.remove(img)
        return np.clip(px[::-1, :, :3] * 255.0 + 0.5, 0, 255).astype(np.uint8)

    with tempfile.TemporaryDirectory(prefix="br_prev_") as td:
        tmp = pathlib.Path(td)

        # 1) 2x3 studio contact sheet of all 6 props
        # Note: glTF imports with Godot +Z -> Blender -Y (facing -Y camera side!)
        specs = [
            ("bridge_parapet_bay_8m",      (6.8, -6.2, 2.3),  (0.0, 0.0, 0.72), 40.0),
            ("bridge_abutment_pylon",      (3.0, -5.8, 2.6),  (0.0, 0.0, 1.95), 36.0),
            ("bridge_twin_luminaire",      (5.2, -9.2, 4.4),  (0.0, 0.0, 3.45), 36.0),
            ("river_flood_gauge_pier",     (3.6, -5.8, 1.7),  (0.0, -0.2, 0.85), 42.0),
            ("canal_parapet_bench_bay_6m", (4.8,  5.6, 2.2),  (0.0, 0.0, 0.55), 40.0),
            ("footbridge_obs_balcony",     (4.8, -6.4, 2.4),  (0.0, -0.5, 0.62), 40.0),
        ]
        tiles = []
        for name, cpos, ctgt, lens in specs:
            sc = setup_scene(520, 390)
            add_ground(sc, z=0.0)
            import_glb(out_dir / f"{name}.glb")
            look_cam(sc, cpos, ctgt, lens=lens)
            tp = tmp / f"{name}.png"
            render_tile(sc, tp)
            arr = read_png_rgb(tp)
            # Clean title bar overlay at bottom-left
            arr[354:390, :, :] = (arr[354:390, :, :] * 0.35 + 14).astype(np.uint8)
            _draw_text(arr, name.upper().replace("_", " "), 12, 363, 2, (245, 240, 224))
            tiles.append(arr)
        row1 = np.hstack(tiles[0:3])
        row2 = np.hstack(tiles[3:6])
        sheet = np.vstack([row1, row2])
        cs_path = preview_dir / "contact_sheet.png"
        write_png_u8(cs_path, sheet)
        print(f"[BRIDGES PREVIEW] Wrote {cs_path}")

        # 2) Plaque / signage orientation verification sheet (4 panels!)
        # Godot +Z = Blender -Y; Godot -Z = Blender +Y
        plaque_views = [
            ("bridge_abutment_pylon",  (0.0, -2.55, 1.42), (0.0, -0.60, 1.38), "FRONT +Z: LE RHÔNE"),
            ("bridge_abutment_pylon",  (0.0,  2.55, 1.42), (0.0,  0.60, 1.38), "BACK -Z: LA BORGNE"),
            ("river_flood_gauge_pier", (1.06, -3.55, 1.20), (1.06, -1.10, 1.18), "GAUGE +Z: 480-484m"),
            ("river_flood_gauge_pier", (1.06,  2.65, 1.68), (1.06, -0.56, 1.65), "GAUGE -Z: ABOVE DECK"),
        ]
        ptiles = []
        for idx, (name, cpos, ctgt, label) in enumerate(plaque_views):
            sc = setup_scene(520, 390)
            add_ground(sc, z=0.0)
            import_glb(out_dir / f"{name}.glb")
            look_cam(sc, cpos, ctgt, lens=46.0)
            # Add extra front fill so plaque is crisp & evenly lit
            ld = bpy.data.lights.new("PFill", type="AREA")
            ld.energy = 80.0
            ld.size = 3.0
            lo = bpy.data.objects.new("PFill", ld)
            sc.collection.objects.link(lo)
            lo.location = Vector(cpos) + Vector((0.3, 0.0, 0.6))
            tp = tmp / f"plaque_{idx}.png"
            render_tile(sc, tp)
            arr = read_png_rgb(tp)
            arr[354:390, :, :] = (arr[354:390, :, :] * 0.32 + 12).astype(np.uint8)
            _draw_text(arr, label, 12, 363, 2, (248, 224, 148))
            ptiles.append(arr)
        pq_path = preview_dir / "plaque_check.png"
        write_png_u8(pq_path, np.vstack([np.hstack(ptiles[0:2]), np.hstack(ptiles[2:4])]))
        print(f"[BRIDGES PREVIEW] Wrote {pq_path}")

        # 3) Assembled river-embankment bridge cluster diorama preview!
        sc = setup_scene(1120, 640)
        # Riverbank concrete/grass embankment + blue water below!
        add_ground(sc, w=48.0, d=14.0, z=0.0, col=(0.45, 0.48, 0.40, 1.0))
        bpy.ops.mesh.primitive_cube_add(size=1.0, location=(0.0, -5.0, -1.6))
        slope = bpy.context.active_object
        slope.scale = (48.0, 4.0, 3.2)
        sm = bpy.data.materials.new("Embankment")
        sm.use_nodes = True
        sm.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.34, 0.35, 0.32, 1.0)
        slope.data.materials.append(sm)
        bpy.ops.mesh.primitive_plane_add(size=1.0, location=(0.0, -13.0, -2.2))
        wat = bpy.context.active_object
        wat.scale = (48.0, 18.0, 1.0)
        wm = bpy.data.materials.new("RhoneWater")
        wm.use_nodes = True
        wb = wm.node_tree.nodes["Principled BSDF"]
        wb.inputs["Base Color"].default_value = (0.09, 0.30, 0.40, 1.0)
        wb.inputs["Roughness"].default_value = 0.08
        wat.data.materials.append(wm)

        # Place assembled promenade along bank edge Y=-3.0 facing river (-Y in Blender = +Z in Godot)
        import_glb(out_dir / "bridge_abutment_pylon.glb", loc=(-10.0, -3.0, 0.0), rot_z_deg=0.0)
        import_glb(out_dir / "bridge_parapet_bay_8m.glb", loc=(-5.2, -3.0, 0.0), rot_z_deg=0.0)
        import_glb(out_dir / "footbridge_obs_balcony.glb", loc=(1.4, -3.0, 0.0), rot_z_deg=0.0)
        import_glb(out_dir / "bridge_parapet_bay_8m.glb", loc=(8.0, -3.0, 0.0), rot_z_deg=0.0)
        import_glb(out_dir / "bridge_abutment_pylon.glb", loc=(12.8, -3.0, 0.0), rot_z_deg=0.0)
        import_glb(out_dir / "bridge_twin_luminaire.glb", loc=(-2.2, -0.4, 0.0), rot_z_deg=0.0)
        import_glb(out_dir / "bridge_twin_luminaire.glb", loc=(6.0, -0.4, 0.0), rot_z_deg=0.0)
        import_glb(out_dir / "river_flood_gauge_pier.glb", loc=(-5.8, -4.8, -0.45), rot_z_deg=0.0)
        import_glb(out_dir / "canal_parapet_bench_bay_6m.glb", loc=(-14.6, -3.0, 0.0), rot_z_deg=0.0)

        look_cam(sc, (-19.5, -19.5, 8.2), (0.0, -2.5, 1.3), lens=32.0)
        cp_path = preview_dir / "cluster_preview.png"
        render_tile(sc, cp_path)
        print(f"[BRIDGES PREVIEW] Wrote {cp_path}")


# ===========================================================================
# PART 2: SION RHONE & BORGNE GROUNDED PLACEMENT + STRICT CLEARANCE AUDIT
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

    # 1) Load heightmap_05m.u16z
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

    # 2) Load terrain_surface_mask.png (alpha > 20 = water)
    smask = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface_mask.png"))
    mh, mw = smask.shape[:2]

    def water_alpha(x: float, z: float) -> int:
        mx = int(np.clip((x + 1536.0) / 3072.0 * mw, 0, mw - 1))
        mz = int(np.clip((z + 1536.0) / 3072.0 * mh, 0, mh - 1))
        return int(smask[mz, mx, 3])

    def min_dist_to_water(x: float, z: float, max_r: float = 16.0) -> float:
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

    def min_bldg_dist(x: float, z: float) -> float:
        best = 999.0
        for bx0, bx1, bz0, bz1 in bldgs:
            dx = max(0.0, bx0 - x, x - bx1)
            dz = max(0.0, bz0 - z, z - bz1)
            d = math.hypot(dx, dz)
            if d < best:
                best = d
        return best

    # 4) Load streets_sion.rstr
    rstr = pcp.RstrIndex(SION_MAP_DIR / "streets_sion.rstr")
    FORBIDDEN_SURFS = {0, 5, 6, 7, 8}  # asphalt, rail ballast, rail timber, stadium, roundabout
    CARRIAGEWAY_FEAT_MASK = (1 << 0) | (1 << 1) | (1 << 2) | (1 << 4) | (1 << 7)

    # 5) Load tracks_sion.rdtk & crossings_sion.json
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
        gt_grid.setdefault((int(math.floor(g[0] / 64.0)), int(math.floor(g[1] / 64.0))), []).append(g)
    gr_grid: dict[tuple[int, int], list] = {}
    for g in graded_ramps:
        gr_grid.setdefault((int(math.floor(g[0] / 64.0)), int(math.floor(g[1] / 64.0))), []).append(g)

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

    # 6) Load trees_sion.bin
    traw = (SION_MAP_DIR / "trees_sion.bin").read_bytes()
    _, _, tcnt, _ = struct.unpack_from("<4sIII", traw, 0)
    tree_grid: dict[tuple[int, int], list[tuple[float, float]]] = {}
    for i in range(tcnt):
        _tid, _tx, _tz, tx, _ty, tz, _yaw, _hm, _cr = struct.unpack_from("<HBBffffff", traw, 16 + i * 30)
        tree_grid.setdefault((int(math.floor(tx / 32.0)), int(math.floor(tz / 32.0))), []).append((tx, tz))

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

    # 7) Load ALL existing curated placements (incl. rhone_promenade!)
    existing_pts: list[tuple[float, float, str]] = []
    for p in sorted(KITS_DIR.rglob("placements.json")) + [KITS_DIR / "sion_curated_placements.json"]:
        if p.parent == out_dir or not p.exists():
            continue
        data = json.loads(p.read_text(encoding="utf-8"))
        items = data if isinstance(data, list) else data.get("placements", [])
        for it in items:
            if "x" in it and "z" in it:
                existing_pts.append((float(it["x"]), float(it["z"]), p.parent.name))

    def min_existing_dist(x: float, z: float) -> float:
        return min((math.hypot(x - ex, z - ez) for ex, ez, _ in existing_pts), default=999.0)

    # Hard clearance thresholds (prompt contract: min_dist >= 3.5 m for buildings/trees/existing props!)
    BLDG_PAD_M = 3.6
    TREE_PAD_M = 3.6
    EXISTING_PAD_M = 3.6
    GRADED_CUT_PAD_M = 7.0
    WATER_PAD_M = 2.4
    ROAD_PAD_M = 1.6

    def footprint_clear(x: float, z: float, yaw_deg: float, half_len: float, half_depth: float,
                        water_pad: float = WATER_PAD_M, max_slope: float = 16.0,
                        max_corner_drop: float = 1.15) -> tuple[bool, str]:
        yr = math.radians(yaw_deg)
        fx, fz = math.sin(yr), math.cos(yr)
        rx, rz = math.cos(yr), -math.sin(yr)
        cy = sample_hm(x, z)
        pts = [(x, z)]
        for sx in (-half_len, 0.0, half_len):
            for sz in (-half_depth, 0.0, half_depth):
                pts.append((x + sx * rx + sz * fx, z + sx * rz + sz * fz))
        for px, pz in pts:
            if not (-900 <= px <= 1280 and -760 <= pz <= 1100):
                return False, "bbox"
            if water_alpha(px, pz) > 20:
                return False, "water"
            if min_dist_to_water(px, pz, max_r=water_pad + 0.5) < water_pad:
                return False, "near_water"
            rs = rstr.sample(px, pz)
            if rs is not None and (rs[1] in FORBIDDEN_SURFS or (rs[2] & CARRIAGEWAY_FEAT_MASK)):
                return False, f"rstr_{rs[1]}"
            for k in range(4):
                ang = k * math.pi * 0.5
                rs2 = rstr.sample(px + ROAD_PAD_M * math.cos(ang), pz + ROAD_PAD_M * math.sin(ang))
                if rs2 is not None and (rs2[1] in FORBIDDEN_SURFS or (rs2[2] & CARRIAGEWAY_FEAT_MASK)):
                    return False, "near_road"
            if min_bldg_dist(px, pz) < BLDG_PAD_M:
                return False, "bldg"
            if min_graded_cut_dist(px, pz) < GRADED_CUT_PAD_M:
                return False, "graded_cut"
            if min_tree_dist(px, pz) < TREE_PAD_M:
                return False, "tree"
            if min_existing_dist(px, pz) < EXISTING_PAD_M:
                return False, "existing"
            if sample_slope(px, pz, 2.0) > max_slope:
                return False, "steep"
            py = sample_hm(px, pz)
            if abs(py - cy) > max_corner_drop:
                return False, "uneven_drop"
        return True, "ok"

    # Local geometry grounding metrics: (skirt_bottom_y, deck_top_y_or_None)
    # Decked/apron props lift slightly ABOVE max corner DEM while keeping buried skirt > 0.25m underground!
    ASSET_GROUNDING = {
        "bridge_parapet_bay_8m":      (-1.50, None),
        "bridge_abutment_pylon":      (-1.40, None),
        "bridge_twin_luminaire":      (-0.80, None),
        "river_flood_gauge_pier":     (-1.50, 0.40),
        "canal_parapet_bench_bay_6m": (-1.00, 0.10),
        "footbridge_obs_balcony":     (-1.50, 0.13),
    }

    def footprint_dem_minmax(x: float, z: float, yaw_deg: float, half_len: float, half_depth: float) -> tuple[float, float, float]:
        cy = sample_hm(x, z)
        yr = math.radians(yaw_deg)
        fx, fz = math.sin(yr), math.cos(yr)
        rx, rz = math.cos(yr), -math.sin(yr)
        min_y = max_y = cy
        for sx in (-half_len, 0.0, half_len):
            for sz in (-half_depth, 0.0, half_depth):
                py = sample_hm(x + sx * rx + sz * fx, z + sx * rz + sz * fz)
                if py < min_y:
                    min_y = py
                if py > max_y:
                    max_y = py
        return cy, min_y, max_y

    def compute_y_offset(asset: str, x: float, z: float, yaw_deg: float, half_len: float, half_depth: float,
                         base_sink: float = 0.08) -> tuple[float, float, float, float]:
        cy, min_y, max_y = footprint_dem_minmax(x, z, yaw_deg, half_len, half_depth)
        skirt_y, deck_top = ASSET_GROUNDING[asset]
        if deck_top is not None:
            # Lift deck/apron cleanly above EVERY footprint corner (+0.05m margin, at least +0.08m)
            y_off = round(max(0.08, (max_y - cy) + 0.05 - deck_top), 3)
        else:
            y_off = round(min(0.0, min_y - cy) - base_sink, 3)
        skirt_margin = min_y - (cy + y_off + skirt_y)
        return y_off, round(cy, 3), skirt_margin, (cy + y_off + (deck_top if deck_top is not None else 0.0)) - max_y

    # Trace main Rhone banks inside Z in [-720, 1090] (covers Pont d'Herens, Route 572, Dixence & Aval!)
    bank_rows: list[tuple[float, float, float]] = []
    prev_cx = 920.0
    for wz in range(-720, 1095, 6):
        mz = int(np.clip((wz + 1536.0) / 3072.0 * mh, 0, mh - 1))
        wxs = np.where(smask[mz, :, 3] > 60)[0]
        wx_vals = (wxs + 0.5) / mw * 3072.0 - 1536.0
        near = wx_vals[np.abs(wx_vals - prev_cx) < 180]
        if len(near) < 8:
            continue
        near = np.sort(near)
        splits = np.where(np.diff(near) > 8.0)[0] + 1
        runs = [r for r in np.split(near, splits) if len(r) >= 10]
        if not runs:
            continue
        main = max(runs, key=len)
        wl, wr = float(main.min()), float(main.max())
        prev_cx = 0.5 * (wl + wr)
        bank_rows.append((float(wz), wl, wr))

    def build_bank_curve(side: str, z_min: float, z_max: float) -> list[tuple[float, float]]:
        pts = [(wl if side == "W" else wr, wz) for wz, wl, wr in bank_rows if z_min <= wz <= z_max]
        if len(pts) < 5:
            return pts
        sm = []
        for i in range(len(pts)):
            lo = max(0, i - 1)
            hi = min(len(pts), i + 2)
            sm.append((sum(p[0] for p in pts[lo:hi]) / (hi - lo), sum(p[1] for p in pts[lo:hi]) / (hi - lo)))
        return sm

    def resample_frames(curve: list[tuple[float, float]], step: float, side: str):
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
            n1x, n1z = tz, -tx
            if (side == "W" and n1x > 0) or (side == "E" and n1x < 0):
                nwx, nwz = n1x, n1z
            else:
                nwx, nwz = -n1x, -n1z
            out.append((x, z, tx, tz, -nwx, -nwz, nwx, nwz))
            s += step
        return out

    # Target bridge/embankment corridors spanning Pont d'Herens, Route 572, Pont de la Dixence & Rhone Aval
    corridors = [
        ("rhone_herens_west_bank",   "W", -710.0, -480.0, {"parapet": 4, "pylon": 3, "luminaire": 3, "gauge": 1, "canal_bench": 3, "balcony": 1}),
        ("rhone_herens_east_bank",   "E", -710.0, -480.0, {"parapet": 4, "pylon": 3, "luminaire": 3, "gauge": 1, "canal_bench": 3, "balcony": 1}),
        ("rhone_north_west_bank",    "W", -190.0,  260.0, {"parapet": 5, "pylon": 4, "luminaire": 4, "gauge": 2, "canal_bench": 4, "balcony": 2}),
        ("rhone_north_east_bank",    "E", -190.0,  310.0, {"parapet": 5, "pylon": 4, "luminaire": 4, "gauge": 2, "canal_bench": 4, "balcony": 2}),
        ("rhone_dixence_west_bank",  "W",  290.0,  540.0, {"parapet": 6, "pylon": 4, "luminaire": 3, "gauge": 2, "canal_bench": 4, "balcony": 2}),
        ("rhone_dixence_east_bank",  "E",  310.0,  540.0, {"parapet": 6, "pylon": 4, "luminaire": 3, "gauge": 2, "canal_bench": 4, "balcony": 2}),
        ("rhone_south_west_bank",    "W",  540.0, 1070.0, {"parapet": 4, "pylon": 3, "luminaire": 3, "gauge": 2, "canal_bench": 3, "balcony": 1}),
        ("rhone_aval_east_bank",     "E",  640.0, 1070.0, {"parapet": 3, "pylon": 2, "luminaire": 2, "gauge": 1, "canal_bench": 2, "balcony": 1}),
    ]

    placed: list[dict[str, Any]] = []
    occupied: list[tuple[float, float, float, str]] = []
    rng = random.Random(20261228)

    def can_space(x: float, z: float, r: float) -> bool:
        return all(math.hypot(x - ox, z - oz) >= (r + orad) for ox, oz, orad, _ in occupied)

    def min_same_cat(x: float, z: float, cat: str) -> float:
        return min((math.hypot(x - ox, z - oz) for ox, oz, _, c in occupied if c == cat), default=999.0)

    def yaw_facing(dx: float, dz: float) -> float:
        return math.degrees(math.atan2(dx, dz))

    def add_prop(asset: str, group: str, x: float, z: float, yaw_deg: float,
                 hl: float, hd: float, sink: float, scale: float, cull_m: float,
                 cat: str, space_r: float) -> bool:
        y_off, dem_y, skirt_margin, deck_margin = compute_y_offset(asset, x, z, yaw_deg, hl * scale, hd * scale, base_sink=sink)
        if skirt_margin <= 0.25:
            return False
        if ASSET_GROUNDING[asset][1] is not None and deck_margin <= 0.04:
            return False
        sl = sample_slope(x, z, 2.0)
        placed.append({
            "kit": "props/sion_bridges_waterfront",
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
        return True

    targets = {
        "parapet": 34,
        "pylon": 24,
        "luminaire": 22,
        "gauge": 11,
        "canal_bench": 24,
        "balcony": 11,
    }
    made = Counter()

    def try_place_corridor(grp: str, side: str, z0: float, z1: float, caps: dict[str, int]) -> None:
        curve = build_bank_curve(side, z0, z1)
        frames = resample_frames(curve, 7.5, side)
        if not frames:
            return
        local_made = Counter()

        # A) Steel-arch pedestrian bridge parapet & low floodwall bays (8 m)
        for bx, bz, tx, tz, nix, niz, nwx, nwz in frames:
            if made["parapet"] >= targets["parapet"] or local_made["parapet"] >= caps["parapet"]:
                break
            yw = yaw_facing(nwx, nwz)
            for off in (5.5, 7.5, 10.0, 13.0, 16.5, 20.5, 25.0):
                px, pz = bx + nix * off, bz + niz * off
                if min_same_cat(px, pz, "parapet") < 18.0:
                    continue
                ok, _ = footprint_clear(px, pz, yw, 4.02, 0.35, water_pad=2.6, max_slope=15.5, max_corner_drop=1.05)
                if ok and can_space(px, pz, 4.1):
                    if add_prop("bridge_parapet_bay_8m", grp, px, pz, yw, 4.02, 0.32, sink=0.14, scale=1.0, cull_m=850.0, cat="parapet", space_r=4.1):
                        made["parapet"] += 1
                        local_made["parapet"] += 1
                        break

        # B) Historic dressed-limestone bridge abutment & corner pylons with heritage lanterns
        for bx, bz, tx, tz, nix, niz, nwx, nwz in frames:
            if made["pylon"] >= targets["pylon"] or local_made["pylon"] >= caps["pylon"]:
                break
            yw = yaw_facing(nwx, nwz)
            for off in (5.5, 7.5, 10.0, 13.0, 16.5, 21.0, 26.0):
                px, pz = bx + nix * off, bz + niz * off
                if min_same_cat(px, pz, "pylon") < 32.0:
                    continue
                ok, _ = footprint_clear(px, pz, yw, 0.92, 0.82, water_pad=2.5, max_slope=15.5, max_corner_drop=0.90)
                if ok and can_space(px, pz, 2.2):
                    if add_prop("bridge_abutment_pylon", grp, px, pz, yw, 0.92, 0.82, sink=0.14, scale=1.0, cull_m=900.0, cat="pylon", space_r=2.2):
                        made["pylon"] += 1
                        local_made["pylon"] += 1
                        break

        # C) Tall twin-arm Swiss alpine bridge luminaires
        for bx, bz, tx, tz, nix, niz, nwx, nwz in frames:
            if made["luminaire"] >= targets["luminaire"] or local_made["luminaire"] >= caps["luminaire"]:
                break
            yw = yaw_facing(nwx, nwz)
            for off in (8.5, 11.0, 14.0, 17.5, 22.0, 27.0):
                px, pz = bx + nix * off, bz + niz * off
                if min_same_cat(px, pz, "luminaire") < 36.0:
                    continue
                ok, _ = footprint_clear(px, pz, yw, 2.15, 0.55, water_pad=3.0, max_slope=14.0, max_corner_drop=0.80)
                if ok and can_space(px, pz, 2.4):
                    if add_prop("bridge_twin_luminaire", grp, px, pz, yw, 0.45, 0.45, sink=0.10, scale=1.0, cull_m=950.0, cat="luminaire", space_r=2.4):
                        made["luminaire"] += 1
                        local_made["luminaire"] += 1
                        break

        # D) Concrete & gneiss stepped mooring / flood-gauge piers (hug closest legal crest!)
        for bx, bz, tx, tz, nix, niz, nwx, nwz in frames:
            if made["gauge"] >= targets["gauge"] or local_made["gauge"] >= caps["gauge"]:
                break
            yw = yaw_facing(nwx, nwz)
            for off in (6.0, 8.5, 11.5, 15.0, 19.0):
                px, pz = bx + nix * off, bz + niz * off
                if min_same_cat(px, pz, "gauge") < 72.0:
                    continue
                ok, _ = footprint_clear(px, pz, yw, 1.62, 1.15, water_pad=2.5, max_slope=16.0, max_corner_drop=1.10)
                if ok and can_space(px, pz, 2.8):
                    if add_prop("river_flood_gauge_pier", grp, px, pz, yw, 1.60, 1.12, sink=0.18, scale=1.0, cull_m=720.0, cat="gauge", space_r=2.8):
                        made["gauge"] += 1
                        local_made["gauge"] += 1
                        break

        # E) Swiss canal-bank stone floodwall & pedestrian bench bays (6 m)
        for bx, bz, tx, tz, nix, niz, nwx, nwz in frames:
            if made["canal_bench"] >= targets["canal_bench"] or local_made["canal_bench"] >= caps["canal_bench"]:
                break
            yw = yaw_facing(nwx, nwz)
            for off in (7.5, 10.0, 13.0, 16.5, 20.5, 25.0):
                px, pz = bx + nix * off, bz + niz * off
                if min_same_cat(px, pz, "canal_bench") < 30.0:
                    continue
                ok, _ = footprint_clear(px, pz, yw, 3.02, 0.96, water_pad=2.6, max_slope=14.0, max_corner_drop=0.90)
                if ok and can_space(px, pz, 3.6):
                    if add_prop("canal_parapet_bench_bay_6m", grp, px, pz, yw, 3.02, 0.95, sink=0.14, scale=1.0, cull_m=760.0, cat="canal_bench", space_r=3.6):
                        made["canal_bench"] += 1
                        local_made["canal_bench"] += 1
                        break

        # F) Cantilevered timber-and-steel observation balconies
        for bx, bz, tx, tz, nix, niz, nwx, nwz in frames:
            if made["balcony"] >= targets["balcony"] or local_made["balcony"] >= caps["balcony"]:
                break
            yw = yaw_facing(nwx, nwz)
            for off in (7.0, 9.5, 12.5, 16.5, 21.0):
                px, pz = bx + nix * off, bz + niz * off
                if min_same_cat(px, pz, "balcony") < 80.0:
                    continue
                ok, _ = footprint_clear(px, pz, yw, 2.42, 1.65, water_pad=2.6, max_slope=15.5, max_corner_drop=1.10)
                if ok and can_space(px, pz, 3.4):
                    if add_prop("footbridge_obs_balcony", grp, px, pz, yw, 2.42, 1.60, sink=0.18, scale=1.0, cull_m=820.0, cat="balcony", space_r=3.4):
                        made["balcony"] += 1
                        local_made["balcony"] += 1
                        break

    for grp, side, z0, z1, caps in corridors:
        try_place_corridor(grp, side, z0, z1, caps)

    # Second pass if below 100 placements: relax spacing slightly along still-open bank spans
    if len(placed) < 100:
        for grp, side, z0, z1, _caps in corridors:
            curve = build_bank_curve(side, z0, z1)
            frames = resample_frames(curve, 11.0, side)
            for bx, bz, tx, tz, nix, niz, nwx, nwz in frames:
                if len(placed) >= 120:
                    break
                yw = yaw_facing(nwx, nwz)
                for asset, cat, hl, hd, sink, sr, cm in [
                    ("bridge_parapet_bay_8m",      "parapet",     4.02, 0.32, 0.14, 4.1, 850.0),
                    ("canal_parapet_bench_bay_6m", "canal_bench", 3.02, 0.95, 0.14, 3.6, 760.0),
                    ("bridge_twin_luminaire",      "luminaire",   0.45, 0.45, 0.10, 2.4, 950.0),
                    ("bridge_abutment_pylon",      "pylon",       0.92, 0.82, 0.14, 2.2, 900.0),
                ]:
                    if made[cat] >= targets[cat]:
                        continue
                    for off in (6.5, 9.5, 13.0, 17.5, 23.0, 29.0):
                        px, pz = bx + nix * off, bz + niz * off
                        if min_same_cat(px, pz, cat) < 18.0:
                            continue
                        ok, _ = footprint_clear(px, pz, yw, hl, hd, water_pad=2.5, max_slope=16.0, max_corner_drop=1.10)
                        if ok and can_space(px, pz, sr):
                            if add_prop(asset, grp, px, pz, yw, hl, hd, sink=sink, scale=1.0, cull_m=cm, cat=cat, space_r=sr):
                                made[cat] += 1
                                break

    # Hard assertion gate on EVERY placed instance!
    asset_fp = {
        "bridge_parapet_bay_8m":      (4.02, 0.32),
        "bridge_abutment_pylon":      (0.92, 0.82),
        "bridge_twin_luminaire":      (0.45, 0.45),
        "river_flood_gauge_pier":     (1.60, 1.12),
        "canal_parapet_bench_bay_6m": (3.02, 0.95),
        "footbridge_obs_balcony":     (2.42, 1.60),
    }
    failures = []
    min_water_d = min_bldg_d = min_cut_d = min_tree_d = min_exist_d = 999.0
    worst_skirt_margin = 999.0
    worst_deck_margin = 999.0
    for idx, p in enumerate(placed):
        hl, hd = asset_fp[p["asset"]]
        sc = p["scale"]
        ok, why = footprint_clear(p["x"], p["z"], p["yawDeg"], hl * sc, hd * sc,
                                  water_pad=2.4, max_slope=16.5, max_corner_drop=1.18)
        wd = min_dist_to_water(p["x"], p["z"], max_r=24.0)
        bd = min_bldg_dist(p["x"], p["z"])
        cd = min_graded_cut_dist(p["x"], p["z"])
        td = min_tree_dist(p["x"], p["z"])
        ed = min_existing_dist(p["x"], p["z"])
        cy, min_y, max_y = footprint_dem_minmax(p["x"], p["z"], p["yawDeg"], hl * sc, hd * sc)
        skirt_y, deck_top = ASSET_GROUNDING[p["asset"]]
        skirt_margin = min_y - (cy + p["yOffset"] + skirt_y)
        worst_skirt_margin = min(worst_skirt_margin, skirt_margin)
        if deck_top is not None:
            deck_margin = (cy + p["yOffset"] + deck_top) - max_y
            worst_deck_margin = min(worst_deck_margin, deck_margin)
            if deck_margin <= 0.04:
                failures.append((idx, p["asset"], p["x"], p["z"], f"low_deck_{deck_margin:.3f}"))
        if skirt_margin <= 0.25:
            failures.append((idx, p["asset"], p["x"], p["z"], f"shallow_skirt_{skirt_margin:.3f}"))
        min_water_d = min(min_water_d, wd)
        min_bldg_d = min(min_bldg_d, bd)
        min_cut_d = min(min_cut_d, cd)
        min_tree_d = min(min_tree_d, td)
        min_exist_d = min(min_exist_d, ed)
        if not ok:
            failures.append((idx, p["asset"], p["x"], p["z"], why))
        if deck_top is None and p["yOffset"] > 0.0:
            failures.append((idx, p["asset"], p["x"], p["z"], f"positive_yOffset_{p['yOffset']}"))
    if failures:
        raise RuntimeError(f"Clearance audit FAILED ({len(failures)} issues): {failures[:6]}")
    if not (85 <= len(placed) <= 135):
        raise RuntimeError(f"Placement count {len(placed)} outside required [85, 135] range!")
    assert min_bldg_d >= 3.5, f"Building clearance {min_bldg_d:.2f} < 3.5m!"
    assert min_tree_d >= 3.5, f"Tree clearance {min_tree_d:.2f} < 3.5m!"
    assert min_exist_d >= 3.5, f"Existing prop clearance {min_exist_d:.2f} < 3.5m!"
    assert worst_skirt_margin > 0.25, f"Worst skirt margin {worst_skirt_margin:.3f} <= 0.25m!"
    assert worst_deck_margin > 0.04, f"Worst deck margin {worst_deck_margin:.3f} <= 0.04m!"

    counts_by_asset = Counter(p["asset"] for p in placed)
    counts_by_group = Counter(p["group"] for p in placed)
    xs = [p["x"] for p in placed]
    zs = [p["z"] for p in placed]
    manifest = {
        "version": 1,
        "zone": "sion_bridges_waterfront",
        "bounds": {
            "wx": [round(min(xs), 1), round(max(xs), 1)],
            "wz": [round(min(zs), 1), round(max(zs), 1)],
        },
        "notes": "Wave 6-B Sion Rhone & Borgne bridges, canal parapets & waterfront lighting pack (steel-arch 8m parapet bays, dressed-limestone abutment pylons with LE RHONE / LA BORGNE bronze plaques, twin-arm alpine bridge luminaires, FOEN/OFEV 480-484m flood-gauge piers with unoccluded front & raised back gauges, 6m stone canal-bank bench bays, cantilevered larch-and-steel observation balconies). Grounded to heightmap_05m.u16z: decked/apron props lifted above max corner DEM (deck_margin > +0.04m) while buried skirts (-0.8m..-1.5m) stay >0.25m underground on every corner. Verified >=3.5m clearance from buildings, trees, and existing curated props (incl. rhone_promenade), 0 road/water overlaps.",
        "total_bytes": total_bytes,
        "count": len(placed),
        "grounding_margins_min_m": {
            "worst_skirt_margin": round(worst_skirt_margin, 3),
            "worst_deck_margin": round(worst_deck_margin, 3),
        },
        "clearances_min_m": {
            "water": round(min_water_d, 2),
            "building": round(min_bldg_d, 2),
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

    print(f"[BRIDGES PLACE] Wrote {len(placed)} grounded placements to {manifest_path}")
    for k, v in sorted(counts_by_asset.items()):
        print(f"  - {k}: {v}")
    print("  Groups:", dict(counts_by_group))
    print(f"  Min clearances: water={min_water_d:.2f}m bldg={min_bldg_d:.2f}m cut={min_cut_d:.2f}m tree={min_tree_d:.2f}m existing={min_exist_d:.2f}m")
    print(f"  Grounding margins: worst_skirt_margin={worst_skirt_margin:.3f}m (>0.25m) worst_deck_margin={worst_deck_margin:.3f}m (>0.04m)")
    slopes = [p["slopeDeg"] for p in placed]
    yoffs = [p["yOffset"] for p in placed]
    print(f"  Slope range: [{min(slopes):.1f}°, {max(slopes):.1f}°] (median {np.median(slopes):.1f}°)")
    print(f"  yOffset range: [{min(yoffs):.3f} m, {max(yoffs):.3f} m]")
    print(f"  Total GLB footprint: {total_bytes:,} bytes ({total_bytes/(1024*1024):.3f} MiB)")

    if preview_dir is not None:
        preview_dir.mkdir(parents=True, exist_ok=True)
        srgb = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface.png"))
        sh, sw = srgb.shape[:2]
        x0 = max(0, int((-220 + 1536) / 3072 * sw))
        x1 = min(sw, int((820 + 1536) / 3072 * sw))
        z0 = max(0, int((-220 + 1536) / 3072 * sh))
        z1 = min(sh, int((1120 + 1536) / 3072 * sh))
        crop = srgb[z0:z1, x0:x1, :3].copy()
        ch, cw = crop.shape[:2]
        mx_idx = np.clip(((x0 + np.arange(cw)) / sw * mw).astype(np.int32), 0, mw - 1)
        mz_idx = np.clip(((z0 + np.arange(ch)) / sh * mh).astype(np.int32), 0, mh - 1)
        w_crop = smask[mz_idx[:, None], mx_idx[None, :], 3] > 20
        crop[w_crop] = (crop[w_crop] * 0.30 + np.array([20, 200, 255]) * 0.70).astype(np.uint8)
        for ex, ez, nm in existing_pts:
            px = int((ex + 1536) / 3072 * sw) - x0
            pz = int((ez + 1536) / 3072 * sh) - z0
            if 3 <= px < cw - 3 and 3 <= pz < ch - 3:
                col = [255, 225, 0] if nm == "rhone_promenade" else [205, 45, 205]
                crop[pz - 3:pz + 4, px - 3:px + 4] = col
        colors = {
            "bridge_parapet_bay_8m":      [255, 110, 20],
            "bridge_abutment_pylon":      [255, 255, 255],
            "bridge_twin_luminaire":      [255, 240, 120],
            "river_flood_gauge_pier":     [255, 35, 35],
            "canal_parapet_bench_bay_6m": [70, 255, 100],
            "footbridge_obs_balcony":     [0, 255, 230],
        }
        for p in placed:
            px = int((p["x"] + 1536) / 3072 * sw) - x0
            pz = int((p["z"] + 1536) / 3072 * sh) - z0
            r = 5
            if r <= px < cw - r and r <= pz < ch - r:
                crop[pz - r:pz + r + 1, px - r:px + r + 1] = colors[p["asset"]]
        out_path = preview_dir / "placement_map.png"
        write_png_u8(out_path, crop)
        print(f"[BRIDGES PLACE] Wrote {out_path}")


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--out-dir", type=pathlib.Path, default=DEFAULT_OUT_DIR)
    parser.add_argument("--preview-dir", type=pathlib.Path, default=None)
    parser.add_argument("--place-only", action="store_true")
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else sys.argv[1:]
    args = parser.parse_args(argv)
    if args.place_only:
        _place_in_venv(args.out_dir, args.preview_dir)
    else:
        _build_in_blender(args.out_dir, args.preview_dir)


if __name__ == "__main__":
    main()
