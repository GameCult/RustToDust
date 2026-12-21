#!/usr/bin/env python3
"""High-craft Blender 5.3.1 generator & grounded placement builder for Wave 9-A:
Sion Alpine Civic Parks, Bandstand & Formal Garden Pack.

Outputs (strictly inside owned paths):
  - assets/kits/sion/props/sion_civic_parks/park_swiss_bandstand_kiosk.glb
  - assets/kits/sion/props/sion_civic_parks/park_formal_flowerbed_fountain.glb
  - assets/kits/sion/props/sion_civic_parks/park_alpine_pergola_walkway.glb
  - assets/kits/sion/props/sion_civic_parks/park_petanque_court_pad.glb
  - assets/kits/sion/props/sion_civic_parks/park_heritage_cedar_grove.glb
  - assets/kits/sion/props/sion_civic_parks/park_drinking_fountain_lamp.glb
  - assets/kits/sion/props/sion_civic_parks/placements.json

Hard Contracts:
  - Embedded JPEG PBR textures only (zero Draco / meshopt / KTX2, doubleSided=false).
  - Total GLB footprint strictly <= 1.5 MiB (1,572,864 bytes).
  - Auto-loaded by client/SionCuratedPropsRenderer.cs (zero C# edits).
  - Never sink top pads underground: yOffset in [0.0, +0.08], pad_top >= +0.08 m,
    buried skirts -0.60 m..-0.80 m => deck_margin >= 0.04 m, worst_skirt_margin > 0.25 m.
  - All 9 footprint points strictly off-RSTR on flat green park lawns (max_dem_dy <= 0.20 m),
    >= 10 m from tracks_sion.rdtk / crossings_sion.json graded cuts,
    >= 5 m from water (terrain_surface_mask.png alpha > 0),
    >= 3.5 m from trees_sion.bin, >= 4.5 m from buildings_cga.bin,
    >= 4.0 m from ALL prior curated manifests (including Stade Tourbillon pitch exclusion).

Usage:
  1) Build GLBs + contact sheet + park cluster diorama (Blender 5.3.1):
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/build_sion_civic_parks.py -- \\
       --preview-dir <scratch/artist-w9-parks>

  2) Sample, validate & write placements.json (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_sion_civic_parks.py --place-only \\
       --preview-dir <scratch/artist-w9-parks>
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
from typing import Any

REPO_ROOT = pathlib.Path(__file__).resolve().parents[3]
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "sion_civic_parks"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.5 * 1024 * 1024)  # 1,572,864 bytes hard ceiling

PROP_NAMES = [
    "park_swiss_bandstand_kiosk",
    "park_formal_flowerbed_fountain",
    "park_alpine_pergola_walkway",
    "park_petanque_court_pad",
    "park_heritage_cedar_grove",
    "park_drinking_fountain_lamp",
]

# Known footprint half-extents (glTF X, Z), top pad height above local Y=0, skirt depth below Y=0
PROP_SPECS: dict[str, dict[str, float]] = {
    "park_swiss_bandstand_kiosk":      {"hx": 3.45, "hz": 3.45, "pad_top": 0.35, "skirt": 0.80, "cull": 760.0},
    "park_formal_flowerbed_fountain":  {"hx": 2.55, "hz": 2.55, "pad_top": 0.12, "skirt": 0.60, "cull": 580.0},
    "park_alpine_pergola_walkway":     {"hx": 1.85, "hz": 3.25, "pad_top": 0.10, "skirt": 0.60, "cull": 640.0},
    "park_petanque_court_pad":         {"hx": 5.20, "hz": 2.35, "pad_top": 0.10, "skirt": 0.60, "cull": 620.0},
    "park_heritage_cedar_grove":       {"hx": 3.00, "hz": 3.00, "pad_top": 0.14, "skirt": 0.60, "cull": 820.0},
    "park_drinking_fountain_lamp":     {"hx": 1.15, "hz": 1.15, "pad_top": 0.10, "skirt": 0.60, "cull": 480.0},
}

# Stade de Tourbillon stadium/pitch exclusion center & radius
STADE_CENTER_XZ = (1014.924, -161.846)
STADE_EXCL_RADIUS = 130.0

# 5x7 crisp bitmap font for scoreboard signage
FONT_5X7: dict[str, tuple[str, ...]] = {
    "A": (".###.", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"),
    "B": ("####.", "#...#", "#...#", "####.", "#...#", "#...#", "####."),
    "C": (".####", "#....", "#....", "#....", "#....", "#....", ".####"),
    "E": ("#####", "#....", "#....", "####.", "#....", "#....", "#####"),
    "G": (".####", "#....", "#....", "#..##", "#...#", "#...#", ".###."),
    "I": (".###.", "..#..", "..#..", "..#..", "..#..", "..#..", ".###."),
    "L": ("#....", "#....", "#....", "#....", "#....", "#....", "#####"),
    "N": ("#...#", "##..#", "#.#.#", "#..##", "#...#", "#...#", "#...#"),
    "O": (".###.", "#...#", "#...#", "#...#", "#...#", "#...#", ".###."),
    "P": ("####.", "#...#", "#...#", "####.", "#....", "#....", "#...."),
    "Q": (".###.", "#...#", "#...#", "#...#", "#.#.#", "#..#.", ".##.#"),
    "R": ("####.", "#...#", "#...#", "####.", "#.#..", "#..#.", "#...#"),
    "S": (".####", "#....", "#....", ".###.", "....#", "....#", "####."),
    "T": ("#####", "..#..", "..#..", "..#..", "..#..", "..#..", "..#.."),
    "U": ("#...#", "#...#", "#...#", "#...#", "#...#", "#...#", ".###."),
    "0": (".###.", "#..##", "#.#.#", "#.#.#", "##..#", "#...#", ".###."),
    "1": ("..#..", ".##..", "..#..", "..#..", "..#..", "..#..", ".###."),
    "3": ("####.", "....#", "....#", ".###.", "....#", "....#", "####."),
    "5": ("#####", "#....", "####.", "....#", "....#", "#...#", ".###."),
    "7": ("#####", "....#", "...#.", "..#..", ".#...", ".#...", ".#..."),
    "9": (".###.", "#...#", "#...#", ".####", "....#", "....#", ".###."),
    "-": (".....", ".....", ".....", ".###.", ".....", ".....", "....."),
    " ": (".....", ".....", ".....", ".....", ".....", ".....", "....."),
    "É": ("...#.", "..#..", "#####", "#....", "####.", "#....", "#####"),
}


# ---------------------------------------------------------------------------
# Pure-Python PNG writer & GLB v2 auditor
# ---------------------------------------------------------------------------

def write_png_u8(path: pathlib.Path, arr) -> None:
    """Write HxWx3 (RGB) or HxWx4 (RGBA) uint8 numpy array to PNG."""
    h, w, ch = arr.shape
    color_type = 6 if ch == 4 else 2
    raw = b"".join(b"\x00" + arr[y].tobytes() for y in range(h))

    def chunk(tag: bytes, data: bytes) -> bytes:
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

    png = b"\x89PNG\r\n\x1a\n"
    png += chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, color_type, 0, 0, 0))
    png += chunk(b"IDAT", zlib.compress(raw, level=7))
    png += chunk(b"IEND", b"")
    path.write_bytes(png)


def _draw_text(canvas, text: str, x0: int, y0: int, scale: int, color: tuple[int, int, int], gap: int = 1) -> None:
    h, w = canvas.shape[:2]
    cx = x0
    for ch in text:
        glyph = FONT_5X7.get(ch.upper(), FONT_5X7[" "])
        for ry, row in enumerate(glyph):
            for rx, px in enumerate(row):
                if px == "#":
                    for dy in range(scale):
                        for dx in range(scale):
                            py, pxx = y0 + ry * scale + dy, cx + rx * scale + dx
                            if 0 <= py < h and 0 <= pxx < w:
                                canvas[py, pxx] = color
        cx += (5 + gap) * scale


def _text_width(text: str, scale: int, gap: int = 1) -> int:
    if not text:
        return 0
    return (len(text) * 5 + (len(text) - 1) * gap) * scale


def audit_glb(glb_path: pathlib.Path) -> dict[str, Any]:
    """Validate GLB v2 binary header, extensions, JPEG-only MIME, and doubleSided=false."""
    data = glb_path.read_bytes()
    magic, ver, total_len = struct.unpack_from("<4sII", data, 0)
    if magic != b"glTF" or ver != 2 or total_len != len(data):
        raise RuntimeError(f"Invalid GLB header in {glb_path.name}")
    json_len, json_type = struct.unpack_from("<II", data, 12)
    if json_type != 0x4E4F534A:
        raise RuntimeError(f"First chunk not JSON in {glb_path.name}")
    gltf = json.loads(data[20:20 + json_len].decode("utf-8"))

    forbidden_exts = {"KHR_draco_mesh_compression", "EXT_meshopt_compression", "KHR_texture_basisu"}
    used = set(gltf.get("extensionsUsed", [])) | set(gltf.get("extensionsRequired", []))
    bad_ext = used & forbidden_exts
    if bad_ext:
        raise RuntimeError(f"Forbidden glTF extensions in {glb_path.name}: {sorted(bad_ext)}")

    mimes = sorted({img.get("mimeType", "") for img in gltf.get("images", [])})
    for m in mimes:
        if m != "image/jpeg":
            raise RuntimeError(f"Expected image/jpeg only in {glb_path.name}, found {m}")

    bad_ds = [mat.get("name", f"#{i}") for i, mat in enumerate(gltf.get("materials", [])) if mat.get("doubleSided", False)]
    if bad_ds:
        raise RuntimeError(f"doubleSided=true materials in {glb_path.name}: {bad_ds}")

    tri_count = 0
    accessors = gltf.get("accessors", [])
    for mesh in gltf.get("meshes", []):
        for prim in mesh.get("primitives", []):
            idx = prim.get("indices")
            if idx is not None:
                tri_count += accessors[idx]["count"] // 3
    return {
        "name": glb_path.stem,
        "bytes": len(data),
        "tris": tri_count,
        "materials": len(gltf.get("materials", [])),
        "images": len(gltf.get("images", [])),
        "mimes": mimes,
    }


# ===========================================================================
# PART 1: BLENDER 5.3.1 ASSET & PBR TEXTURE GENERATOR
# ===========================================================================

def _build_in_blender(out_dir: pathlib.Path, preview_dir: pathlib.Path | None) -> None:
    import bpy
    import bmesh
    import numpy as np
    from mathutils import Matrix, Vector, Euler

    out_dir.mkdir(parents=True, exist_ok=True)
    if preview_dir is not None:
        preview_dir.mkdir(parents=True, exist_ok=True)

    # -----------------------------------------------------------------------
    # Deterministic procedural tileable JPEG PBR texture baking (compact!)
    # -----------------------------------------------------------------------

    def _tileable_fbm(res: int, octaves: list[tuple[int, float]], seed: int) -> np.ndarray:
        rng = np.random.default_rng(seed)
        acc = np.zeros((res, res), dtype=np.float32)
        total_w = 0.0
        yy = np.arange(res, dtype=np.float32)
        xx = np.arange(res, dtype=np.float32)
        for freq, amp in octaves:
            grid = rng.random((freq, freq), dtype=np.float32)
            fy = (yy / res) * freq
            fx = (xx / res) * freq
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
            val = ((v00 * (1.0 - tx[None, :]) + v10 * tx[None, :]) * (1.0 - ty[:, None])
                   + (v01 * (1.0 - tx[None, :]) + v11 * tx[None, :]) * ty[:, None])
            acc += val * amp
            total_w += amp
        return np.clip(acc / max(total_w, 1e-6), 0.0, 1.0)

    def _height_to_normal(height: np.ndarray, strength: float) -> np.ndarray:
        dhdx = (np.roll(height, -1, axis=1) - np.roll(height, 1, axis=1)) * 0.5 * strength
        dhdy = (np.roll(height, -1, axis=0) - np.roll(height, 1, axis=0)) * 0.5 * strength
        nx, ny, nz = -dhdx, dhdy, np.ones_like(height)
        inv = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
        rgb = np.stack([nx * inv * 0.5 + 0.5, ny * inv * 0.5 + 0.5, nz * inv * 0.5 + 0.5], axis=-1)
        return np.clip(rgb * 255.0 + 0.5, 0, 255).astype(np.uint8)

    def _save_jpeg(tmp_dir: pathlib.Path, name: str, arr_u8: np.ndarray, quality: int = 74) -> pathlib.Path:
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
        bpy.data.images.remove(img)
        (
            sc.render.image_settings.file_format,
            sc.render.image_settings.color_mode,
            sc.render.image_settings.quality,
            sc.view_settings.view_transform,
            sc.view_settings.look,
            sc.view_settings.exposure,
            sc.view_settings.gamma,
        ) = prev
        png_tmp.unlink(missing_ok=True)
        return out_jpg

    def generate_textures(tex_dir: pathlib.Path) -> dict[str, dict[str, pathlib.Path]]:
        bpy.ops.wm.read_factory_settings(use_empty=True)
        out: dict[str, dict[str, pathlib.Path]] = {}
        res = 256

        # 1) Dressed Valais pale cream-buff limestone ashlar
        def make_ashlar(seed: int, base_rgb, mortar_rgb, n_rows: int = 8, q_a: int = 72, q_n: int = 66):
            rng = np.random.default_rng(seed)
            yy = np.arange(res, dtype=np.float32)[:, None] / res
            xx = np.arange(res, dtype=np.float32)[None, :] / res
            h = np.zeros((res, res), dtype=np.float32)
            tone = np.zeros((res, res), dtype=np.float32)
            mortar = np.zeros((res, res), dtype=np.float32)
            for r in range(n_rows):
                r0, r1 = r / n_rows, (r + 1) / n_rows
                m = ((yy >= r0) & (yy < r1))[:, 0]
                n_st = int(rng.integers(3, 5))
                px = (xx + (r % 2) * 0.43 + float(rng.uniform(-0.08, 0.08))) % 1.0 * n_st
                sid = np.floor(px).astype(np.int32) % n_st
                u = px - np.floor(px)
                v = (yy - r0) / (r1 - r0)
                edge = np.minimum(np.clip(np.minimum(u, 1.0 - u) / 0.055, 0.0, 1.0),
                                  np.clip(np.minimum(v, 1.0 - v) / 0.09, 0.0, 1.0))
                t_lut = rng.uniform(0.84, 1.12, n_st).astype(np.float32)
                tone[m] = t_lut[sid]
                h[m] = (0.35 + 0.65 * edge)[m]
                mortar[m] = (1.0 - edge)[m]
            grain = _tileable_fbm(res, [(8, 0.4), (24, 0.35), (64, 0.25)], seed + 11)
            h = np.clip(h * 0.8 + grain * 0.2, 0.0, 1.0)
            alb = np.zeros((res, res, 3), dtype=np.float32)
            for c in range(3):
                stone_c = base_rgb[c] * tone * (0.88 + 0.24 * grain)
                alb[..., c] = stone_c * (1.0 - mortar * 0.72) + mortar_rgb[c] * (mortar * 0.72)
            return np.clip(alb * 255.0, 0, 255).astype(np.uint8), _height_to_normal(h, 4.2), q_a, q_n

        alb, nrm, qa, qn = make_ashlar(901, (0.76, 0.72, 0.64), (0.50, 0.48, 0.43), n_rows=8)
        out["limestone"] = {
            "albedo": _save_jpeg(tex_dir, "limestone_alb", alb, qa),
            "normal": _save_jpeg(tex_dir, "limestone_nrm", nrm, qn),
        }

        # 2) Valais grey-buff dressed granite paving
        alb_g, nrm_g, qa, qn = make_ashlar(902, (0.56, 0.57, 0.55), (0.34, 0.35, 0.34), n_rows=10, q_a=70, q_n=64)
        out["granite"] = {
            "albedo": _save_jpeg(tex_dir, "granite_alb", alb_g, qa),
            "normal": _save_jpeg(tex_dir, "granite_nrm", nrm_g, qn),
        }

        # 3) Warm compacted park limestone gravel (ochre-cream with fine pebbles!)
        n1 = _tileable_fbm(res, [(6, 0.25), (16, 0.30), (48, 0.25), (96, 0.20)], 903)
        speck = _tileable_fbm(res, [(64, 0.5), (128, 0.5)], 904)
        alb_gr = np.stack([
            0.70 + 0.16 * (n1 - 0.5) + 0.14 * (speck - 0.5),
            0.64 + 0.15 * (n1 - 0.5) + 0.12 * (speck - 0.5),
            0.52 + 0.12 * (n1 - 0.5) + 0.10 * (speck - 0.5),
        ], axis=-1)
        out["gravel"] = {
            "albedo": _save_jpeg(tex_dir, "gravel_alb", np.clip(alb_gr * 255.0, 0, 255).astype(np.uint8), 72),
            "normal": _save_jpeg(tex_dir, "gravel_nrm", _height_to_normal(0.4 * n1 + 0.6 * speck, 5.2), 66),
        }

        # 4) Warm Swiss Alpine larch planks (honey-amber wood grain + subtle plank seams)
        yy = np.arange(res, dtype=np.float32)[:, None] / res
        xx = np.arange(res, dtype=np.float32)[None, :] / res
        n_planks = 8
        py = yy * n_planks
        pid = np.floor(py).astype(np.int32)
        pv = py - pid
        seam = np.clip(np.minimum(pv, 1.0 - pv) / 0.06, 0.0, 1.0)
        rng = np.random.default_rng(905)
        p_tone = rng.uniform(0.84, 1.12, n_planks).astype(np.float32)[pid[:, 0]][:, None]
        grain_u = _tileable_fbm(res, [(4, 0.3), (16, 0.4), (64, 0.3)], 906)
        streak = 0.5 + 0.5 * np.sin((yy * 52.0 + grain_u * 4.5) * math.pi)
        wval = p_tone * (0.76 + 0.24 * streak) * (0.45 + 0.55 * seam)
        alb_larch = np.stack([0.62 * wval, 0.40 * wval, 0.23 * wval], axis=-1)
        out["larch"] = {
            "albedo": _save_jpeg(tex_dir, "larch_alb", np.clip(alb_larch * 255.0, 0, 255).astype(np.uint8), 72),
            "normal": _save_jpeg(tex_dir, "larch_nrm", _height_to_normal(0.65 * seam + 0.35 * streak, 3.8), 64),
        }

        # 5) Patinated Swiss verdigris copper standing-seam roofing
        n_seam = 12
        sx = xx * n_seam
        su = sx - np.floor(sx)
        rib = np.exp(-((np.minimum(su, 1.0 - su)) / 0.06) ** 2)
        patina = _tileable_fbm(res, [(6, 0.45), (18, 0.35), (48, 0.20)], 907)
        streak_v = _tileable_fbm(res, [(16, 0.5), (32, 0.5)], 908)
        alb_cop = np.stack([
            0.22 + 0.13 * patina - 0.06 * rib + 0.05 * (streak_v - 0.5),
            0.44 + 0.14 * patina - 0.08 * rib + 0.04 * (streak_v - 0.5),
            0.39 + 0.11 * patina - 0.06 * rib + 0.03 * (streak_v - 0.5),
        ], axis=-1)
        out["copper_patina"] = {
            "albedo": _save_jpeg(tex_dir, "copper_alb", np.clip(alb_cop * 255.0, 0, 255).astype(np.uint8), 72),
            "normal": _save_jpeg(tex_dir, "copper_nrm", _height_to_normal(0.7 * rib + 0.3 * patina, 4.6), 66),
        }

        # 6) Weathered Alpine bark (dark cedar / oak furrows)
        bf = _tileable_fbm(res, [(12, 0.45), (32, 0.35), (64, 0.20)], 909)
        furrow = 0.5 + 0.5 * np.sin((xx * 22.0 + bf * 3.8) * math.pi)
        b_h = np.clip(0.55 * furrow + 0.45 * bf, 0.0, 1.0)
        alb_bark = np.stack([0.27 * (0.65 + 0.55 * b_h), 0.20 * (0.65 + 0.50 * b_h), 0.14 * (0.65 + 0.45 * b_h)], axis=-1)
        out["bark_cedar"] = {
            "albedo": _save_jpeg(tex_dir, "bark_cedar_alb", np.clip(alb_bark * 255.0, 0, 255).astype(np.uint8), 70),
            "normal": _save_jpeg(tex_dir, "bark_cedar_nrm", _height_to_normal(b_h, 5.0), 64),
        }

        # 7) Silvery-white birch bark with dark horizontal lenticels
        birch_n = _tileable_fbm(res, [(6, 0.4), (24, 0.4), (64, 0.2)], 910)
        lent_band = _tileable_fbm(res, [(10, 0.5), (40, 0.5)], 911)
        lent_mask = np.clip((lent_band * (0.5 + 0.5 * np.sin(yy * 78.0)) - 0.56) * 8.0, 0.0, 1.0)
        alb_birch = np.stack([
            (0.84 - 0.08 * birch_n) * (1.0 - 0.72 * lent_mask),
            (0.82 - 0.08 * birch_n) * (1.0 - 0.74 * lent_mask),
            (0.77 - 0.09 * birch_n) * (1.0 - 0.76 * lent_mask),
        ], axis=-1)
        out["bark_birch"] = {
            "albedo": _save_jpeg(tex_dir, "bark_birch_alb", np.clip(alb_birch * 255.0, 0, 255).astype(np.uint8), 70),
        }

        # 8) Rich dark garden mulch / soil
        sn = _tileable_fbm(res, [(8, 0.3), (24, 0.35), (64, 0.35)], 912)
        alb_soil = np.stack([0.22 + 0.12 * sn, 0.16 + 0.08 * sn, 0.11 + 0.06 * sn], axis=-1)
        out["soil"] = {
            "albedo": _save_jpeg(tex_dir, "soil_alb", np.clip(alb_soil * 255.0, 0, 255).astype(np.uint8), 70),
        }

        # 9) Pétanque wooden chalkboard scoreboard sign (crisp non-mirrored French Valais layout!)
        sb = np.zeros((256, 256, 3), dtype=np.uint8)
        sb[:, :] = (32, 42, 36)  # classic dark green-slate chalkboard
        # Warm cream border frame
        sb[8:16, 8:248] = (212, 198, 166)
        sb[240:248, 8:248] = (212, 198, 166)
        sb[8:248, 8:16] = (212, 198, 166)
        sb[8:248, 240:248] = (212, 198, 166)
        # Valais red header strip
        sb[16:66, 16:240] = (176, 34, 34)
        tw = _text_width("PÉTANQUE", 4, 1)
        _draw_text(sb, "PÉTANQUE", (256 - tw) // 2, 26, 4, (246, 242, 232), gap=1)
        # Two columns: SION vs VALAIS
        sb[76:230, 126:130] = (186, 178, 152)
        tw_a = _text_width("SION", 3, 1)
        _draw_text(sb, "SION", 70 - tw_a // 2, 86, 3, (238, 224, 168), gap=1)
        tw_b = _text_width("13", 6, 1)
        _draw_text(sb, "13", 70 - tw_b // 2, 128, 6, (250, 250, 242), gap=1)
        tw_c = _text_width("BOULE", 3, 1)
        _draw_text(sb, "BOULE", 186 - tw_c // 2, 86, 3, (238, 224, 168), gap=1)
        tw_d = _text_width("09", 6, 1)
        _draw_text(sb, "09", 186 - tw_d // 2, 128, 6, (250, 250, 242), gap=1)
        # Score peg rail dots along bottom
        for k in range(7):
            px = 26 + k * 14
            sb[206:218, px:px + 8] = (218, 178, 72) if k < 5 else (95, 92, 82)
            px2 = 142 + k * 14
            sb[206:218, px2:px2 + 8] = (218, 178, 72) if k < 3 else (95, 92, 82)
        out["scoreboard"] = {
            "albedo": _save_jpeg(tex_dir, "petanque_scoreboard", sb, 82),
        }

        return out

    def _make_pbr_mat(name: str, tex_entry: dict[str, pathlib.Path] | None,
                      base_col=(0.5, 0.5, 0.5, 1.0), roughness: float = 0.78,
                      metallic: float = 0.0, emission=None, emission_strength: float = 0.0):
        mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        nt = mat.node_tree
        nt.nodes.clear()
        out_n = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        bsdf.inputs["Roughness"].default_value = roughness
        bsdf.inputs["Metallic"].default_value = metallic
        if emission is not None:
            bsdf.inputs["Emission Color"].default_value = emission
            bsdf.inputs["Emission Strength"].default_value = emission_strength
        nt.links.new(bsdf.outputs["BSDF"], out_n.inputs["Surface"])

        if tex_entry and "albedo" in tex_entry:
            t_alb = nt.nodes.new("ShaderNodeTexImage")
            t_alb.image = bpy.data.images.load(str(tex_entry["albedo"]), check_existing=True)
            t_alb.image.colorspace_settings.name = "sRGB"
            nt.links.new(t_alb.outputs["Color"], bsdf.inputs["Base Color"])
        else:
            bsdf.inputs["Base Color"].default_value = base_col

        if tex_entry and "normal" in tex_entry:
            t_nrm = nt.nodes.new("ShaderNodeTexImage")
            t_nrm.image = bpy.data.images.load(str(tex_entry["normal"]), check_existing=True)
            t_nrm.image.colorspace_settings.name = "Non-Color"
            nmap = nt.nodes.new("ShaderNodeNormalMap")
            nmap.inputs["Strength"].default_value = 0.85
            nt.links.new(t_nrm.outputs["Color"], nmap.inputs["Color"])
            nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])

        return mat

    def make_shared_mats(tex):
        return {
            "limestone": _make_pbr_mat("ValaisLimestone", tex["limestone"], roughness=0.84),
            "granite": _make_pbr_mat("ValaisGranite", tex["granite"], roughness=0.78),
            "gravel": _make_pbr_mat("ParkGravel", tex["gravel"], roughness=0.94),
            "larch": _make_pbr_mat("AlpineLarch", tex["larch"], roughness=0.76),
            "larch_dark": _make_pbr_mat("AlpineLarchDark", tex["larch"], roughness=0.82),
            "copper_patina": _make_pbr_mat("PatinaCopper", tex["copper_patina"], roughness=0.44, metallic=0.58),
            "bark_cedar": _make_pbr_mat("CedarBark", tex["bark_cedar"], roughness=0.92),
            "bark_birch": _make_pbr_mat("BirchBark", tex["bark_birch"], roughness=0.84),
            "soil": _make_pbr_mat("GardenSoil", tex["soil"], roughness=0.96),
            "scoreboard": _make_pbr_mat("PetanqueScoreboard", tex["scoreboard"], roughness=0.72),
            "iron": _make_pbr_mat("SwissWroughtIron", None, base_col=(0.025, 0.036, 0.030, 1.0), roughness=0.42, metallic=0.82),
            "iron_green": _make_pbr_mat("ParkCastIronGreen", None, base_col=(0.018, 0.072, 0.038, 1.0), roughness=0.40, metallic=0.72),
            "brass": _make_pbr_mat("AgedBrass", None, base_col=(0.66, 0.44, 0.14, 1.0), roughness=0.32, metallic=0.88),
            "steel_boule": _make_pbr_mat("SteelBoule", None, base_col=(0.68, 0.72, 0.76, 1.0), roughness=0.22, metallic=0.96),
            "cochonnet": _make_pbr_mat("CochonnetRed", None, base_col=(0.68, 0.04, 0.03, 1.0), roughness=0.46),
            "water": _make_pbr_mat("AlpineBasinWater", None, base_col=(0.03, 0.26, 0.34, 1.0), roughness=0.12, metallic=0.10),
            "opal_glass": _make_pbr_mat("LampOpalGlass", None, base_col=(0.98, 0.92, 0.76, 1.0), roughness=0.22,
                                        emission=(1.0, 0.86, 0.58, 1.0), emission_strength=1.5),
            "boxwood": _make_pbr_mat("BoxwoodHedge", None, base_col=(0.032, 0.125, 0.028, 1.0), roughness=0.84),
            "cedar_dark": _make_pbr_mat("DeodarCedarDark", None, base_col=(0.024, 0.092, 0.044, 1.0), roughness=0.84),
            "cedar_mid": _make_pbr_mat("DeodarCedarMid", None, base_col=(0.048, 0.148, 0.056, 1.0), roughness=0.82),
            "birch_leaf": _make_pbr_mat("WeepingBirchLeaf", None, base_col=(0.16, 0.32, 0.042, 1.0), roughness=0.78),
            "birch_gold": _make_pbr_mat("WeepingBirchTip", None, base_col=(0.34, 0.44, 0.068, 1.0), roughness=0.76),
            "ivy_leaf": _make_pbr_mat("ClimbingIvy", None, base_col=(0.044, 0.175, 0.034, 1.0), roughness=0.80),
            "wisteria": _make_pbr_mat("WisteriaBloom", None, base_col=(0.24, 0.11, 0.52, 1.0), roughness=0.78),
            "geranium_red": _make_pbr_mat("ValaisGeraniumRed", None, base_col=(0.58, 0.024, 0.030, 1.0), roughness=0.74),
            "lavender": _make_pbr_mat("AlpineLavender", None, base_col=(0.18, 0.068, 0.46, 1.0), roughness=0.80),
            "timber_sleeper": _make_pbr_mat("WeatheredSleeper", None, base_col=(0.11, 0.065, 0.035, 1.0), roughness=0.88),
        }

    # -----------------------------------------------------------------------
    # Clean BMesh builder (Blender Z-up -> glTF export_yup=True maps Z -> Y)
    # -----------------------------------------------------------------------

    class MeshBuilder:
        def __init__(self, name: str, mats: dict[str, Any]):
            self.name = name
            self.mats = mats
            self.bm = bmesh.new()
            self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
            self.mat_order: list[str] = []
            self._mat_idx: dict[str, int] = {}

        def _mid(self, key: str) -> int:
            if key not in self._mat_idx:
                self._mat_idx[key] = len(self.mat_order)
                self.mat_order.append(key)
            return self._mat_idx[key]

        def _box_uv_face(self, f, uv_scale: float = 0.55):
            n = f.normal
            ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
            for lp in f.loops:
                co = lp.vert.co
                if az >= ax and az >= ay:
                    lp[self.uv_layer].uv = (co.x * uv_scale, co.y * uv_scale)
                elif ax >= ay:
                    lp[self.uv_layer].uv = (co.y * uv_scale, co.z * uv_scale)
                else:
                    lp[self.uv_layer].uv = (co.x * uv_scale, co.z * uv_scale)

        def add_box(self, center, size, rot_deg=(0, 0, 0), mat="limestone", uv_scale: float = 0.55):
            xf = (Matrix.Translation(Vector(center))
                  @ Euler(tuple(math.radians(a) for a in rot_deg), "XYZ").to_matrix().to_4x4()
                  @ Matrix.Diagonal((size[0], size[1], size[2], 1.0)))
            res = bmesh.ops.create_cube(self.bm, size=1.0, matrix=xf)
            faces = list({f for v in res["verts"] for f in v.link_faces})
            mi = self._mid(mat)
            self.bm.normal_update()
            for f in faces:
                if f.is_valid:
                    f.material_index = mi
                    self._box_uv_face(f, uv_scale=uv_scale)

        def add_beam(self, p0, p1, w: float, h: float, mat="iron", uv_scale: float = 0.65):
            v0, v1 = Vector(p0), Vector(p1)
            d = v1 - v0
            length = d.length
            if length < 1e-4:
                return
            mid = (v0 + v1) * 0.5
            quat = d.normalized().to_track_quat("Z", "X")
            xf = Matrix.Translation(mid) @ quat.to_matrix().to_4x4() @ Matrix.Diagonal((w, h, length, 1.0))
            res = bmesh.ops.create_cube(self.bm, size=1.0, matrix=xf)
            faces = list({f for v in res["verts"] for f in v.link_faces})
            mi = self._mid(mat)
            self.bm.normal_update()
            for f in faces:
                if f.is_valid:
                    f.material_index = mi
                    self._box_uv_face(f, uv_scale=uv_scale)

        def add_cyl(self, center, r_bot: float, r_top: float, height: float, segs: int = 12,
                    rot_deg=(0, 0, 0), mat="limestone", uv_scale: float = 0.55):
            xf = (Matrix.Translation(Vector(center))
                  @ Euler(tuple(math.radians(a) for a in rot_deg), "XYZ").to_matrix().to_4x4())
            res = bmesh.ops.create_cone(
                self.bm, cap_ends=True, cap_tris=False, segments=segs,
                radius1=r_bot, radius2=r_top, depth=height, matrix=xf,
            )
            faces = list({f for v in res["verts"] for f in v.link_faces})
            mi = self._mid(mat)
            self.bm.normal_update()
            for f in faces:
                if f.is_valid:
                    f.material_index = mi
                    self._box_uv_face(f, uv_scale=uv_scale)

        def add_cyl_between(self, p0, p1, r_bot: float, r_top: float, segs: int = 8,
                            mat="iron", uv_scale: float = 0.65):
            v0, v1 = Vector(p0), Vector(p1)
            d = v1 - v0
            length = d.length
            if length < 1e-4:
                return
            mid = (v0 + v1) * 0.5
            quat = d.normalized().to_track_quat("Z", "X")
            xf = Matrix.Translation(mid) @ quat.to_matrix().to_4x4()
            res = bmesh.ops.create_cone(
                self.bm, cap_ends=True, cap_tris=False, segments=segs,
                radius1=r_bot, radius2=r_top, depth=length, matrix=xf,
            )
            faces = list({f for v in res["verts"] for f in v.link_faces})
            mi = self._mid(mat)
            self.bm.normal_update()
            for f in faces:
                if f.is_valid:
                    f.material_index = mi
                    self._box_uv_face(f, uv_scale=uv_scale)

        def add_hollow_ring(self, r_in: float, r_out: float, z_bot: float, z_top: float,
                            segs: int = 8, rot_offset: float = 0.0, mat: str = "limestone",
                            mat_top: str | None = None, uv_scale: float = 0.50):
            mi = self._mid(mat)
            mi_t = self._mid(mat_top or mat)
            ib, it, ob, ot = [], [], [], []
            for i in range(segs):
                a = rot_offset + 2.0 * math.pi * i / segs
                ca, sa = math.cos(a), math.sin(a)
                ib.append(self.bm.verts.new((r_in * ca, r_in * sa, z_bot)))
                it.append(self.bm.verts.new((r_in * ca, r_in * sa, z_top)))
                ob.append(self.bm.verts.new((r_out * ca, r_out * sa, z_bot)))
                ot.append(self.bm.verts.new((r_out * ca, r_out * sa, z_top)))
            new_faces = []
            for i in range(segs):
                j = (i + 1) % segs
                f_o = self.bm.faces.new((ob[i], ob[j], ot[j], ot[i])); f_o.material_index = mi
                f_i = self.bm.faces.new((ib[j], ib[i], it[i], it[j])); f_i.material_index = mi
                f_t = self.bm.faces.new((it[i], ot[i], ot[j], it[j])); f_t.material_index = mi_t
                f_b = self.bm.faces.new((ob[i], ib[i], ib[j], ob[j])); f_b.material_index = mi
                new_faces.extend((f_o, f_i, f_t, f_b))
            self.bm.normal_update()
            for f in new_faces:
                self._box_uv_face(f, uv_scale=uv_scale)

        def add_poly_prism(self, pts_xy, z_bot: float, z_top: float, mat="limestone",
                           mat_side: str | None = None, uv_scale: float = 0.45):
            mi_top = self._mid(mat)
            mi_side = self._mid(mat_side or mat)
            vb = [self.bm.verts.new((x, y, z_bot)) for x, y in pts_xy]
            vt = [self.bm.verts.new((x, y, z_top)) for x, y in pts_xy]
            f_top = self.bm.faces.new(vt); f_top.material_index = mi_top
            f_bot = self.bm.faces.new(list(reversed(vb))); f_bot.material_index = mi_side
            new_faces = [f_top, f_bot]
            n = len(pts_xy)
            for i in range(n):
                j = (i + 1) % n
                fs = self.bm.faces.new((vb[i], vb[j], vt[j], vt[i])); fs.material_index = mi_side
                new_faces.append(fs)
            self.bm.normal_update()
            for f in new_faces:
                self._box_uv_face(f, uv_scale=uv_scale)

        def add_faceted_foliage(self, center, rx: float, ry: float, rz: float,
                                rot_deg=(0, 0, 0), mat="cedar_mid", seed: int = 0,
                                subdiv: int = 1, jitter_lo: float = 0.78, jitter_hi: float = 1.24,
                                droop: float = 0.0):
            """Organic closed multi-faceted foliage bough cluster (zero smooth spheres!)."""
            rng = random.Random(seed)
            xf = (Matrix.Translation(Vector(center))
                  @ Euler(tuple(math.radians(a) for a in rot_deg), "XYZ").to_matrix().to_4x4())
            res = bmesh.ops.create_icosphere(self.bm, subdivisions=subdiv, radius=1.0)
            for v in res["verts"]:
                j = rng.uniform(jitter_lo, jitter_hi)
                lx = v.co.x * rx * j
                ly = v.co.y * ry * j
                r_xy = math.hypot(v.co.x, v.co.y)
                lz = v.co.z * rz * j - droop * (r_xy ** 1.6)
                v.co = xf @ Vector((lx, ly, lz))
            faces = list({f for v in res["verts"] for f in v.link_faces})
            mi = self._mid(mat)
            self.bm.normal_update()
            for f in faces:
                if f.is_valid:
                    f.material_index = mi
                    self._box_uv_face(f, uv_scale=0.80)

        def add_quad_uv(self, p0, p1, p2, p3, uvs, mat="scoreboard"):
            vs = [self.bm.verts.new(p) for p in (p0, p1, p2, p3)]
            f = self.bm.faces.new(vs)
            f.material_index = self._mid(mat)
            for lp, uv in zip(f.loops, uvs):
                lp[self.uv_layer].uv = uv
            return f

        def finalize_and_export(self, out_path: pathlib.Path, recalc_normals: bool = True):
            if recalc_normals:
                bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces)
            bmesh.ops.triangulate(self.bm, faces=self.bm.faces)
            mesh = bpy.data.meshes.new(self.name)
            self.bm.to_mesh(mesh)
            self.bm.free()
            for mn in self.mat_order:
                mesh.materials.append(self.mats[mn])
            mesh.polygons.foreach_set("use_smooth", [False] * len(mesh.polygons))
            mesh.update()
            obj = bpy.data.objects.new(self.name, mesh)
            bpy.context.scene.collection.objects.link(obj)
            bpy.ops.object.select_all(action="DESELECT")
            obj.select_set(True)
            bpy.context.view_layer.objects.active = obj
            bpy.ops.export_scene.gltf(
                filepath=str(out_path),
                export_format="GLB",
                use_selection=True,
                export_yup=True,
                export_apply=True,
                export_texcoords=True,
                export_normals=True,
                export_materials="EXPORT",
                export_image_format="JPEG",
                export_jpeg_quality=76,
            )
            bpy.data.objects.remove(obj, do_unlink=True)
            bpy.data.meshes.remove(mesh)

    # -----------------------------------------------------------------------
    # Prop 1: Swiss Octagonal Wrought-Iron & Timber Bandstand ("Kiosque à musique")
    # -----------------------------------------------------------------------
    def build_bandstand(mats, out_path: pathlib.Path):
        mb = MeshBuilder("park_swiss_bandstand_kiosk", mats)
        rot_off = math.pi / 8.0  # Flat face directly toward front (-Y Blender / +Z glTF)!
        r_plinth = 3.30
        pts_plinth = [(r_plinth * math.cos(rot_off + i * math.pi / 4.0),
                       r_plinth * math.sin(rot_off + i * math.pi / 4.0)) for i in range(8)]
        pts_cap = [((r_plinth + 0.14) * math.cos(rot_off + i * math.pi / 4.0),
                    (r_plinth + 0.14) * math.sin(rot_off + i * math.pi / 4.0)) for i in range(8)]
        pts_deck = [(3.06 * math.cos(rot_off + i * math.pi / 4.0),
                     3.06 * math.sin(rot_off + i * math.pi / 4.0)) for i in range(8)]

        # Raised Valais limestone octagonal plinth (-0.80 m buried skirt .. +0.35 m deck top)
        mb.add_poly_prism(pts_plinth, -0.80, 0.28, mat="limestone", mat_side="limestone", uv_scale=0.40)
        mb.add_poly_prism(pts_cap, 0.26, 0.34, mat="limestone", mat_side="granite", uv_scale=0.45)
        mb.add_poly_prism(pts_deck, 0.30, 0.36, mat="larch", mat_side="larch_dark", uv_scale=0.55)

        # Entrance limestone steps on front (-Y Blender = +Z glTF, face index 5 -> mid angle -pi/2)
        for st_i in range(3):
            sz_top = 0.26 - st_i * 0.10
            sy_ctr = -3.12 - st_i * 0.28
            mb.add_box((0.0, sy_ctr, sz_top * 0.5 - 0.15), (1.72, 0.32, sz_top + 0.30), mat="granite", uv_scale=0.5)

        # 8 Wrought-iron fluted columns with cast bases, collars & decorative diagonal brackets
        r_col = 2.92
        z_base = 0.36
        z_eave = 3.22
        col_pts = []
        for i in range(8):
            a = rot_off + i * math.pi / 4.0
            cx, cy = r_col * math.cos(a), r_col * math.sin(a)
            col_pts.append((cx, cy, a))
            # Square cast base plinth & collar
            mb.add_box((cx, cy, z_base + 0.16), (0.24, 0.24, 0.32), rot_deg=(0, 0, math.degrees(a)), mat="iron", uv_scale=0.8)
            mb.add_cyl((cx, cy, (z_base + z_eave) * 0.5), 0.082, 0.072, z_eave - z_base, segs=8, mat="iron")
            mb.add_cyl((cx, cy, z_base + 1.05), 0.105, 0.105, 0.08, segs=8, mat="brass")
            mb.add_cyl((cx, cy, z_eave - 0.18), 0.115, 0.145, 0.14, segs=8, mat="iron")

        # Balustrades on 7 sides (leave front stair bay between vertex 5 & 6 open! Check: -pi/2 is angle between 5pi/4+pi/8=11pi/8 and 13pi/8)
        for i in range(8):
            x0, y0, a0 = col_pts[i]
            x1, y1, a1 = col_pts[(i + 1) % 8]
            mx, my = (x0 + x1) * 0.5, (y0 + y1) * 0.5
            mid_ang = math.atan2(my, mx)
            is_front = abs(mid_ang + math.pi * 0.5) < 0.25

            # Overhead ring beam & scalloped frieze trim (all 8 sides!)
            mb.add_beam((x0, y0, z_eave), (x1, y1, z_eave), 0.16, 0.22, mat="iron")
            mb.add_beam((x0, y0, z_eave - 0.16), (x1, y1, z_eave - 0.16), 0.08, 0.08, mat="brass")
            # Scalloped iron cornice drops along each bay
            for k in range(5):
                t = (k + 0.5) / 5.0
                sx = x0 + (x1 - x0) * t
                sy = y0 + (y1 - y0) * t
                mb.add_box((sx, sy, z_eave - 0.23), (0.28, 0.05, 0.16),
                           rot_deg=(0, 0, math.degrees(math.atan2(y1 - y0, x1 - x0))), mat="iron")
            # Decorative capital knee braces
            for ex, ey, ox, oy in ((x0, y0, x1, y1), (x1, y1, x0, y0)):
                bx = ex + (ox - ex) * 0.20
                by = ey + (oy - ey) * 0.20
                mb.add_beam((ex, ey, z_eave - 0.52), (bx, by, z_eave - 0.04), 0.05, 0.05, mat="iron")

            if not is_front:
                # Top & bottom balustrade rails + wrought-iron vertical pickets
                mb.add_beam((x0, y0, z_base + 0.96), (x1, y1, z_base + 0.96), 0.09, 0.07, mat="larch_dark")
                mb.add_beam((x0, y0, z_base + 0.20), (x1, y1, z_base + 0.20), 0.07, 0.06, mat="iron")
                for p in range(1, 8):
                    t = p / 8.0
                    px = x0 + (x1 - x0) * t
                    py = y0 + (y1 - y0) * t
                    mb.add_cyl((px, py, z_base + 0.58), 0.022, 0.022, 0.74, segs=6, mat="iron")
                # Center decorative diamond medallion
                mb.add_box((mx, my, z_base + 0.58), (0.24, 0.04, 0.24),
                           rot_deg=(0, 45, math.degrees(math.atan2(y1 - y0, x1 - x0))), mat="brass")

        # Warm timber inner soffit ceiling + patinated copper bell/ogee octagonal cupola roof!
        pts_eave = [(3.48 * math.cos(rot_off + i * math.pi / 4.0),
                     3.48 * math.sin(rot_off + i * math.pi / 4.0)) for i in range(8)]
        mb.add_poly_prism(pts_eave, z_eave + 0.06, z_eave + 0.16, mat="copper_patina", mat_side="iron", uv_scale=0.55)
        mb.add_poly_prism([(3.18 * math.cos(rot_off + i * math.pi / 4.0),
                            3.18 * math.sin(rot_off + i * math.pi / 4.0)) for i in range(8)],
                          z_eave - 0.02, z_eave + 0.07, mat="larch", mat_side="larch_dark", uv_scale=0.55)

        # Tiered ogee cupola profile (4 graceful concave rings -> rich historic Swiss silhouette!)
        profile = [
            (3.46, z_eave + 0.16),
            (2.55, z_eave + 0.72),
            (1.62, z_eave + 1.38),
            (0.92, z_eave + 1.98),
            (0.42, z_eave + 2.46),
        ]
        for s_i in range(len(profile) - 1):
            r0, z0 = profile[s_i]
            r1, z1 = profile[s_i + 1]
            v_ring0, v_ring1 = [], []
            for i in range(8):
                a = rot_off + i * math.pi / 4.0
                v_ring0.append(mb.bm.verts.new((r0 * math.cos(a), r0 * math.sin(a), z0)))
                v_ring1.append(mb.bm.verts.new((r1 * math.cos(a), r1 * math.sin(a), z1)))
            mi_c = mb._mid("copper_patina")
            for i in range(8):
                j = (i + 1) % 8
                f = mb.bm.faces.new((v_ring0[i], v_ring0[j], v_ring1[j], v_ring1[i]))
                f.material_index = mi_c
                mb._box_uv_face(f, uv_scale=0.55)
            # Cap bottom/top at ends to stay manifold
            if s_i == len(profile) - 2:
                ft = mb.bm.faces.new(v_ring1)
                ft.material_index = mi_c
                mb._box_uv_face(ft, uv_scale=0.55)

        # Raised brass/iron standing-seam hip ribs along the 8 roof ridges
        for i in range(8):
            a = rot_off + i * math.pi / 4.0
            ca, sa = math.cos(a), math.sin(a)
            for s_i in range(len(profile) - 1):
                r0, z0 = profile[s_i]
                r1, z1 = profile[s_i + 1]
                mb.add_beam((r0 * ca, r0 * sa, z0 + 0.02), (r1 * ca, r1 * sa, z1 + 0.02), 0.055, 0.065, mat="iron")

        # Lantern finial spire on peak
        z_top = z_eave + 2.46
        mb.add_cyl((0, 0, z_top + 0.14), 0.40, 0.24, 0.28, segs=8, mat="brass")
        mb.add_cyl((0, 0, z_top + 0.42), 0.20, 0.20, 0.26, segs=8, mat="iron")
        mb.add_cyl((0, 0, z_top + 0.62), 0.26, 0.05, 0.26, segs=8, mat="copper_patina")
        mb.add_cyl((0, 0, z_top + 0.96), 0.032, 0.012, 0.56, segs=6, mat="brass")
        mb.add_cyl((0, 0, z_top + 0.88), 0.095, 0.095, 0.14, segs=8, mat="brass")

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Prop 2: Formal Octagonal Flowerbed Planter & Tiered Limestone Fountain
    # -----------------------------------------------------------------------
    def build_flowerbed_fountain(mats, out_path: pathlib.Path):
        mb = MeshBuilder("park_formal_flowerbed_fountain", mats)
        rot_off = math.pi / 8.0

        # Gravel apron ring (+0.12 m top, -0.60 m buried limestone skirt)
        pts_apron = [(2.50 * math.cos(rot_off + i * math.pi / 4.0),
                      2.50 * math.sin(rot_off + i * math.pi / 4.0)) for i in range(8)]
        mb.add_poly_prism(pts_apron, -0.60, 0.12, mat="gravel", mat_side="limestone", uv_scale=0.55)

        # Raised octagonal limestone planter curb + rich dark soil bed
        mb.add_hollow_ring(1.66, 2.02, 0.08, 0.36, segs=8, rot_offset=rot_off, mat="limestone", mat_top="granite", uv_scale=0.55)
        pts_soil = [(1.70 * math.cos(rot_off + i * math.pi / 4.0),
                     1.70 * math.sin(rot_off + i * math.pi / 4.0)) for i in range(8)]
        mb.add_poly_prism(pts_soil, 0.06, 0.28, mat="soil", mat_side="soil", uv_scale=0.65)

        # Clipped low boxwood border hedges framing all 8 sides inside the curb
        rng = random.Random(202692)
        for i in range(8):
            a = rot_off + (i + 0.5) * math.pi / 4.0
            bx, by = 1.48 * math.cos(a), 1.48 * math.sin(a)
            mb.add_box((bx, by, 0.39), (0.86, 0.22, 0.24),
                       rot_deg=(0, 0, math.degrees(a) + 90.0), mat="boxwood", uv_scale=0.9)

        # Sculpted colorful alpine flower clusters (alternating crimson geraniums & lavender tufts!)
        for i in range(16):
            a = (i + 0.25) * math.pi / 8.0
            rr = 1.15 + (i % 2) * 0.12
            fx, fy = rr * math.cos(a), rr * math.sin(a)
            # Leafy green base tuft
            mb.add_faceted_foliage((fx, fy, 0.36), 0.24, 0.22, 0.12,
                                   mat="boxwood", seed=500 + i, subdiv=1, jitter_lo=0.80, jitter_hi=1.20)
            if i % 2 == 0:
                # Vibrant Valais crimson geranium blooms
                for k in range(3):
                    oa = a + (k - 1) * 0.18
                    mb.add_faceted_foliage((fx + 0.08 * math.cos(oa), fy + 0.08 * math.sin(oa), 0.49 + rng.uniform(-0.02, 0.04)),
                                           0.12, 0.11, 0.10, mat="geranium_red", seed=600 + i * 3 + k, subdiv=1)
            else:
                # Alpine lavender spikes
                for k in range(3):
                    oa = a + (k - 1) * 0.20
                    mb.add_faceted_foliage((fx + 0.07 * math.cos(oa), fy + 0.07 * math.sin(oa), 0.50 + rng.uniform(-0.02, 0.06)),
                                           0.09, 0.09, 0.18, mat="lavender", seed=700 + i * 3 + k, subdiv=1)

        # Tiered carved Valais limestone centerpiece fountain / birdbath
        mb.add_cyl((0, 0, 0.38), 0.72, 0.64, 0.20, segs=8, rot_deg=(0, 0, 22.5), mat="limestone")
        mb.add_cyl((0, 0, 0.68), 0.34, 0.24, 0.44, segs=8, rot_deg=(0, 0, 22.5), mat="limestone")
        mb.add_cyl((0, 0, 0.94), 0.24, 0.76, 0.16, segs=12, mat="limestone")
        mb.add_hollow_ring(0.62, 0.80, 1.00, 1.18, segs=12, mat="limestone", mat_top="granite", uv_scale=0.6)
        mb.add_cyl((0, 0, 1.11), 0.64, 0.64, 0.05, segs=12, mat="water")
        # Upper pedestal + small bowl + bronze finial spout
        mb.add_cyl((0, 0, 1.38), 0.20, 0.14, 0.48, segs=8, mat="limestone")
        mb.add_cyl((0, 0, 1.66), 0.16, 0.42, 0.12, segs=10, mat="limestone")
        mb.add_hollow_ring(0.32, 0.45, 1.70, 1.82, segs=10, mat="limestone", mat_top="granite", uv_scale=0.7)
        mb.add_cyl((0, 0, 1.78), 0.34, 0.34, 0.04, segs=10, mat="water")
        mb.add_cyl((0, 0, 1.98), 0.08, 0.03, 0.32, segs=8, mat="brass")
        mb.add_faceted_foliage((0, 0, 2.16), 0.075, 0.075, 0.10, mat="brass", seed=909, subdiv=1)

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Prop 3: Arched Larch-Timber & Stone-Pier Park Pergola Walkway (6 m)
    # -----------------------------------------------------------------------
    def build_pergola(mats, out_path: pathlib.Path):
        mb = MeshBuilder("park_alpine_pergola_walkway", mats)

        # Grounded stone-curbed compacted gravel walkway pad (+0.10 m top, -0.60 m buried skirt)
        mb.add_box((0.0, 0.0, -0.25), (3.55, 6.30, 0.70), mat="limestone", uv_scale=0.45)
        mb.add_box((0.0, 0.0, 0.075), (3.18, 6.08, 0.055), mat="gravel", uv_scale=0.55)

        # 6 Dressed Valais stone piers (3 per side at Y = -2.4, 0, +2.4)
        pier_xs = (-1.45, 1.45)
        pier_ys = (-2.40, 0.0, 2.40)
        z_top_pier = 0.88
        z_beam = 2.74
        for px in pier_xs:
            for py in pier_ys:
                mb.add_box((px, py, z_top_pier * 0.5 + 0.05), (0.48, 0.48, z_top_pier), mat="limestone", uv_scale=0.60)
                mb.add_box((px, py, z_top_pier + 0.09), (0.56, 0.56, 0.10), mat="granite", uv_scale=0.65)
                # Upright larch timber post + iron shoe
                mb.add_box((px, py, z_top_pier + 0.17), (0.24, 0.24, 0.08), mat="iron")
                mb.add_box((px, py, (z_top_pier + 0.18 + z_beam) * 0.5), (0.18, 0.18, z_beam - (z_top_pier + 0.18)),
                           mat="larch", uv_scale=0.65)
                # Longitudinal knee braces
                for dy in (-0.52, 0.52):
                    if -2.8 <= py + dy <= 2.8:
                        mb.add_beam((px, py, z_beam - 0.56), (px, py + dy, z_beam - 0.06), 0.09, 0.09, mat="larch_dark")

        # Double longitudinal larch header beams along both sides
        for px in pier_xs:
            for dx in (-0.11, 0.11):
                mb.add_box((px + dx, 0.0, z_beam + 0.06), (0.08, 6.20, 0.22), mat="larch_dark", uv_scale=0.55)

        # 7 Arched larch cross-rafters + longitudinal purlin slats overhead
        for r_i in range(7):
            ry = -2.70 + r_i * 0.90
            segs = 6
            pts = []
            for s in range(segs + 1):
                t = -1.0 + 2.0 * s / segs
                ax = t * 1.72
                az = z_beam + 0.18 + 0.44 * (1.0 - t * t)
                pts.append((ax, ry, az))
            for s in range(segs):
                mb.add_beam(pts[s], pts[s + 1], 0.09, 0.15, mat="larch")
        for sx in (-1.15, -0.58, 0.0, 0.58, 1.15):
            t = sx / 1.72
            az = z_beam + 0.28 + 0.44 * (1.0 - t * t)
            mb.add_box((sx, 0.0, az), (0.065, 6.32, 0.065), mat="larch_dark", uv_scale=0.65)

        # Lush faceted climbing ivy & violet wisteria canopy draped organically over top rafters
        rng = random.Random(202693)
        for i in range(28):
            cx = rng.uniform(-1.60, 1.60)
            cy = rng.uniform(-2.85, 2.85)
            t = cx / 1.72
            cz = z_beam + 0.36 + 0.44 * (1.0 - min(1.0, t * t)) + rng.uniform(-0.04, 0.14)
            mb.add_faceted_foliage((cx, cy, cz), rng.uniform(0.42, 0.66), rng.uniform(0.44, 0.72), rng.uniform(0.18, 0.30),
                                   mat="ivy_leaf" if i % 3 != 0 else "cedar_mid", seed=1200 + i, subdiv=1)
        # Hanging wisteria blossom clusters along the edges & rafters!
        for i in range(18):
            wx = rng.choice((-1.48, -1.12, 1.12, 1.48)) + rng.uniform(-0.18, 0.18)
            wy = rng.uniform(-2.60, 2.60)
            wz = z_beam + 0.02 + rng.uniform(-0.18, 0.08)
            mb.add_faceted_foliage((wx, wy, wz), 0.15, 0.15, rng.uniform(0.26, 0.40),
                                   mat="wisteria", seed=1400 + i, subdiv=1)
        # Side vine stems climbing the piers
        for px in pier_xs:
            for py in (-2.40, 2.40):
                mb.add_cyl_between((px * 0.90, py, 0.12), (px * 0.92, py + 0.08, z_beam + 0.18), 0.045, 0.028, segs=6, mat="bark_cedar")

        # Classic dark-green wrought-iron & slatted larch park bench tucked underneath on west side
        bx = -0.92
        for by in (-0.82, 0.0, 0.82):
            mb.add_box((bx - 0.18, by, 0.29), (0.06, 0.06, 0.42), mat="iron_green")
            mb.add_box((bx + 0.18, by, 0.29), (0.06, 0.06, 0.42), mat="iron_green")
            mb.add_beam((bx - 0.18, by, 0.46), (bx - 0.30, by, 0.92), 0.055, 0.055, mat="iron_green")
        for s_i in range(4):
            mb.add_box((bx - 0.14 + s_i * 0.10, 0.0, 0.50), (0.08, 1.92, 0.036), mat="larch", uv_scale=0.65)
        for s_i in range(3):
            mb.add_box((bx - 0.22 - s_i * 0.03, 0.0, 0.64 + s_i * 0.11), (0.036, 1.92, 0.085),
                       rot_deg=(0, -14, 0), mat="larch", uv_scale=0.65)

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Prop 4: Valais Pétanque / Boule Gravel Court (10 m x 4 m + scoreboard + bench + boules)
    # -----------------------------------------------------------------------
    def build_petanque_court(mats, out_path: pathlib.Path):
        mb = MeshBuilder("park_petanque_court_pad", mats)

        # Buried limestone edge skirt (-0.60 m .. +0.08 m) + warm compacted gravel court (+0.10 m top)
        mb.add_box((0.0, 0.0, -0.26), (10.30, 4.55, 0.68), mat="limestone", uv_scale=0.42)
        mb.add_box((0.0, 0.0, 0.06), (9.96, 3.96, 0.08), mat="gravel", uv_scale=0.48)

        # Heavy weathered larch railway-sleeper timber curbing around the 10 x 4 m court
        curb_h, curb_w = 0.22, 0.20
        curb_z = 0.14
        mb.add_box((0.0, -2.06, curb_z), (10.36, curb_w, curb_h), mat="timber_sleeper", uv_scale=0.55)
        mb.add_box((0.0, 2.06, curb_z), (10.36, curb_w, curb_h), mat="timber_sleeper", uv_scale=0.55)
        mb.add_box((-5.08, 0.0, curb_z), (curb_w, 4.32, curb_h), mat="timber_sleeper", uv_scale=0.55)
        mb.add_box((5.08, 0.0, curb_z), (curb_w, 4.32, curb_h), mat="timber_sleeper", uv_scale=0.55)
        # Corner iron bracket plates
        for cx in (-5.12, 5.12):
            for cy in (-2.10, 2.10):
                mb.add_box((cx, cy, curb_z + 0.02), (0.28, 0.28, 0.24), mat="iron")

        # Wooden chalkboard scoreboard post at east end (post terminates neatly beneath board frame!)
        sb_x, sb_y = 4.92, -1.35
        mb.add_cyl((sb_x, sb_y, 0.56), 0.075, 0.068, 0.96, segs=8, mat="timber_sleeper")
        # Board backing box (oriented thin along X, wide along Y)
        mb.add_box((sb_x, sb_y, 1.48), (0.09, 0.92, 0.92), mat="timber_sleeper")
        # Small pitched cap rooflet over scoreboard
        mb.add_box((sb_x, sb_y, 1.98), (0.22, 1.04, 0.06), mat="larch_dark")
        # Non-mirrored crisp front (-X facing court) & back (+X) scoreboard quads!
        mb.add_quad_uv(
            (sb_x - 0.048, sb_y + 0.42, 1.06),
            (sb_x - 0.048, sb_y - 0.42, 1.06),
            (sb_x - 0.048, sb_y - 0.42, 1.90),
            (sb_x - 0.048, sb_y + 0.42, 1.90),
            ((0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)),
            mat="scoreboard",
        )
        mb.add_quad_uv(
            (sb_x + 0.048, sb_y - 0.42, 1.06),
            (sb_x + 0.048, sb_y + 0.42, 1.06),
            (sb_x + 0.048, sb_y + 0.42, 1.90),
            (sb_x + 0.048, sb_y - 0.42, 1.90),
            ((0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)),
            mat="scoreboard",
        )

        # Spectator slatted larch bench tucked outside north edge (+Y side)
        by = 2.42
        for bx in (-1.35, -0.45, 0.45):
            mb.add_box((bx, by - 0.14, 0.25), (0.06, 0.06, 0.42), mat="iron_green")
            mb.add_box((bx, by + 0.14, 0.25), (0.06, 0.06, 0.42), mat="iron_green")
        for s_i in range(4):
            mb.add_box((-0.45, by - 0.14 + s_i * 0.09, 0.47), (2.05, 0.075, 0.036), mat="larch", uv_scale=0.65)

        # Throwing circle hoop ring at west end
        v_before = set(mb.bm.verts)
        mb.add_hollow_ring(0.24, 0.28, 0.10, 0.135, segs=12, mat="cochonnet", uv_scale=0.9)
        for v in mb.bm.verts:
            if v not in v_before:
                v.co.x -= 3.65

        # Gleaming metallic steel boules + bright red wooden cochonnet near east target end!
        boules = [
            (2.45, -0.18), (2.78, 0.14), (2.22, 0.26),
            (3.04, -0.22), (2.68, 0.44), (1.88, -0.35),
        ]
        for idx, (bx, by) in enumerate(boules):
            res = bmesh.ops.create_icosphere(mb.bm, subdivisions=2, radius=0.095)
            mi = mb._mid("steel_boule")
            for v in res["verts"]:
                v.co += Vector((bx, by, 0.18))
            for f in {f for v in res["verts"] for f in v.link_faces}:
                f.material_index = mi
                mb._box_uv_face(f, uv_scale=1.0)
        # Red cochonnet jack
        res_j = bmesh.ops.create_icosphere(mb.bm, subdivisions=1, radius=0.055)
        mi_j = mb._mid("cochonnet")
        for v in res_j["verts"]:
            v.co += Vector((2.60, 0.04, 0.145))
        for f in {f for v in res_j["verts"] for f in v.link_faces}:
            f.material_index = mi_j
            mb._box_uv_face(f, uv_scale=1.0)

        mb.finalize_and_export(out_path, recalc_normals=False)

    # -----------------------------------------------------------------------
    # Prop 5: Heritage Deodar Cedar & Weeping Birch Park Tree Pair in Curbed Island
    # -----------------------------------------------------------------------
    def build_heritage_cedar_grove(mats, out_path: pathlib.Path):
        mb = MeshBuilder("park_heritage_cedar_grove", mats)

        # Sculpted chamfered 10-gon limestone-curbed island (+0.14 m top, -0.60 m buried skirt)
        pts = []
        for i in range(10):
            a = 2.0 * math.pi * i / 10.0
            rx = 2.95 * (1.0 + 0.08 * math.cos(2.0 * a))
            ry = 2.75 * (1.0 - 0.06 * math.cos(2.0 * a))
            pts.append((rx * math.cos(a), ry * math.sin(a)))
        mb.add_poly_prism(pts, -0.60, 0.14, mat="soil", mat_side="limestone", uv_scale=0.45)
        # Raised stone curb rim ring around edge
        mb.add_hollow_ring(2.58, 2.86, 0.10, 0.24, segs=10, mat="limestone", mat_top="granite", uv_scale=0.52)

        # Decorative alpine granite boulder + low fern/boxwood shrubs at base
        mb.add_faceted_foliage((-0.25, -1.25, 0.26), 0.56, 0.44, 0.28, mat="granite", seed=201, subdiv=1)
        for i in range(7):
            a = i * 2.0 * math.pi / 7.0 + 0.4
            rr = 1.65 + (i % 2) * 0.25
            mb.add_faceted_foliage((rr * math.cos(a), rr * math.sin(a), 0.26),
                                   0.42, 0.36, 0.20, mat="boxwood", seed=220 + i, subdiv=1)

        # --- GRAND DEODAR CEDAR (slightly offset left/back at (-0.65, 0.35)) ---
        cx, cy = -0.65, 0.35
        # Buttress roots
        for i in range(5):
            a = i * 2.0 * math.pi / 5.0 + 0.2
            mb.add_cyl_between((cx + 0.16 * math.cos(a), cy + 0.16 * math.sin(a), 0.55),
                               (cx + 0.85 * math.cos(a), cy + 0.85 * math.sin(a), 0.12),
                               0.16, 0.08, segs=6, mat="bark_cedar")
        # Gently curving tapered cedar trunk
        trunk_pts = [
            (cx, cy, 0.08, 0.36),
            (cx + 0.06, cy - 0.05, 2.20, 0.28),
            (cx + 0.02, cy + 0.04, 4.40, 0.21),
            (cx - 0.04, cy + 0.06, 6.40, 0.14),
            (cx - 0.02, cy + 0.02, 7.65, 0.07),
        ]
        for s in range(len(trunk_pts) - 1):
            x0, y0, z0, r0 = trunk_pts[s]
            x1, y1, z1, r1 = trunk_pts[s + 1]
            mb.add_cyl_between((x0, y0, z0), (x1, y1, z1), r0, r1, segs=8, mat="bark_cedar")

        # 7 staggered drooping organic-faceted cedar foliage tiers (star-lobed, zero spheres/cones!)
        tiers = [
            (2.25, 2.38, 0.44, 0.42, "cedar_dark", 5),
            (3.15, 2.08, 0.42, 0.36, "cedar_mid", 5),
            (4.02, 1.76, 0.40, 0.32, "cedar_dark", 5),
            (4.85, 1.46, 0.38, 0.28, "cedar_mid", 4),
            (5.62, 1.16, 0.36, 0.24, "cedar_dark", 4),
            (6.32, 0.88, 0.34, 0.20, "cedar_mid", 4),
            (6.98, 0.56, 0.34, 0.14, "cedar_mid", 3),
        ]
        rng = random.Random(202695)
        for t_i, (tz, spread, rz, dr, mat_k, n_lobes) in enumerate(tiers):
            ang_base = t_i * 0.72
            for l_i in range(n_lobes):
                la = ang_base + l_i * (2.0 * math.pi / n_lobes) + rng.uniform(-0.18, 0.18)
                ox = cx + spread * 0.56 * math.cos(la)
                oy = cy + spread * 0.56 * math.sin(la)
                mb.add_faceted_foliage((ox, oy, tz), spread * 0.58, spread * 0.46, rz,
                                       rot_deg=(rng.uniform(-6, 6), rng.uniform(-6, 6), math.degrees(la)),
                                       mat=mat_k, seed=3000 + t_i * 10 + l_i, subdiv=1, droop=dr)
            # Central crown cap tying lobes into trunk
            mb.add_faceted_foliage((cx, cy, tz + rz * 0.35), spread * 0.52, spread * 0.52, rz * 0.82,
                                   mat="cedar_mid" if mat_k == "cedar_dark" else "cedar_dark",
                                   seed=3200 + t_i, subdiv=1, droop=dr * 0.5)

        # --- GRACEFUL WEEPING BIRCH (right/front at (1.30, -0.45)) ---
        bx, by = 1.30, -0.45
        mb.add_cyl_between((bx, by, 0.08), (bx + 0.14, by + 0.08, 2.35), 0.17, 0.12, segs=7, mat="bark_birch")
        mb.add_cyl_between((bx + 0.14, by + 0.08, 2.30), (bx + 0.30, by + 0.18, 4.10), 0.12, 0.075, segs=7, mat="bark_birch")
        mb.add_cyl_between((bx + 0.14, by + 0.08, 2.30), (bx - 0.18, by - 0.16, 3.85), 0.10, 0.06, segs=6, mat="bark_birch")
        # Pendulous weeping birch foliage curtains
        birch_boughs = [
            (bx + 0.42, by + 0.25, 4.18, 0.92, 0.86, 0.65, "birch_leaf"),
            (bx - 0.22, by - 0.24, 3.85, 0.82, 0.78, 0.58, "birch_gold"),
            (bx + 0.08, by + 0.55, 3.55, 0.72, 0.68, 0.78, "birch_leaf"),
            (bx + 0.78, by - 0.10, 3.25, 0.56, 0.54, 0.88, "birch_gold"),
            (bx - 0.50, by - 0.45, 3.10, 0.52, 0.52, 0.84, "birch_leaf"),
            (bx + 0.35, by - 0.42, 3.05, 0.48, 0.48, 0.82, "birch_gold"),
            (bx + 0.12, by + 0.06, 4.65, 0.78, 0.74, 0.52, "birch_gold"),
        ]
        for b_i, (lx, ly, lz, rx, ry, rz, mk) in enumerate(birch_boughs):
            mb.add_faceted_foliage((lx, ly, lz), rx, ry, rz, mat=mk, seed=4100 + b_i,
                                   subdiv=1, jitter_lo=0.76, jitter_hi=1.24, droop=0.35)

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Prop 6: Historic Cast-Iron Drinking Fountain + Tall Swiss Globe Park Lamp
    # -----------------------------------------------------------------------
    def build_drinking_fountain_lamp(mats, out_path: pathlib.Path):
        mb = MeshBuilder("park_drinking_fountain_lamp", mats)

        # Dressed Valais granite paving pad (+0.10 m top, -0.60 m buried skirt)
        pts_pad = [((1.12) * math.cos(math.pi / 8.0 + i * math.pi / 4.0),
                    (1.12) * math.sin(math.pi / 8.0 + i * math.pi / 4.0)) for i in range(8)]
        mb.add_poly_prism(pts_pad, -0.60, 0.10, mat="granite", mat_side="limestone", uv_scale=0.58)

        # --- Historic cast-iron drinking fountain (left-front at (-0.42, -0.10)) ---
        fx, fy = -0.42, -0.10
        mb.add_cyl((fx, fy, 0.18), 0.30, 0.25, 0.16, segs=8, mat="iron_green")
        mb.add_cyl((fx, fy, 0.62), 0.15, 0.12, 0.74, segs=8, mat="iron_green")
        mb.add_cyl((fx, fy, 0.96), 0.18, 0.18, 0.08, segs=8, mat="brass")
        mb.add_cyl((fx, fy, 1.16), 0.12, 0.11, 0.34, segs=8, mat="iron_green")
        # Catch basin projecting toward front (-Y)
        mb.add_cyl((fx, fy - 0.28, 0.80), 0.14, 0.25, 0.18, segs=10, mat="iron_green")
        mb.add_cyl((fx, fy - 0.28, 0.89), 0.21, 0.21, 0.03, segs=10, mat="water")
        # Ornate brass spout + push knob + finial
        mb.add_cyl_between((fx, fy - 0.08, 1.06), (fx, fy - 0.24, 1.00), 0.032, 0.024, segs=6, mat="brass")
        mb.add_box((fx + 0.13, fy, 0.96), (0.06, 0.04, 0.04), mat="brass")
        mb.add_cyl((fx, fy, 1.38), 0.14, 0.05, 0.16, segs=8, mat="iron_green")
        mb.add_faceted_foliage((fx, fy, 1.49), 0.055, 0.055, 0.075, mat="brass", seed=610, subdiv=1)

        # --- Tall historic Swiss globe park lamp (right-back at (+0.45, +0.20)) ---
        lx, ly = 0.45, 0.20
        mb.add_cyl((lx, ly, 0.20), 0.24, 0.18, 0.22, segs=8, mat="iron")
        mb.add_cyl((lx, ly, 0.56), 0.16, 0.11, 0.54, segs=8, mat="iron")
        mb.add_cyl((lx, ly, 0.86), 0.13, 0.13, 0.08, segs=8, mat="brass")
        mb.add_cyl((lx, ly, 2.28), 0.085, 0.055, 2.78, segs=8, mat="iron")
        # Decorative lantern collar & opal glass faceted globe
        mb.add_cyl((lx, ly, 3.68), 0.12, 0.19, 0.16, segs=8, mat="iron")
        mb.add_faceted_foliage((lx, ly, 3.98), 0.27, 0.27, 0.29, mat="opal_glass", seed=620,
                               subdiv=1, jitter_lo=0.96, jitter_hi=1.04)
        # Brass/copper cap hood & spire finial
        mb.add_cyl((lx, ly, 4.26), 0.34, 0.10, 0.20, segs=8, mat="copper_patina")
        mb.add_cyl((lx, ly, 4.44), 0.032, 0.012, 0.24, segs=6, mat="brass")

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Build all 6 GLBs & verify strict <= 1.5 MiB budget + GLB contract audit
    # -----------------------------------------------------------------------
    with tempfile.TemporaryDirectory(prefix="w9_parks_tex_") as td:
        tex = generate_textures(pathlib.Path(td))
        mats = make_shared_mats(tex)
        build_bandstand(mats, out_dir / "park_swiss_bandstand_kiosk.glb")
        build_flowerbed_fountain(mats, out_dir / "park_formal_flowerbed_fountain.glb")
        build_pergola(mats, out_dir / "park_alpine_pergola_walkway.glb")
        build_petanque_court(mats, out_dir / "park_petanque_court_pad.glb")
        build_heritage_cedar_grove(mats, out_dir / "park_heritage_cedar_grove.glb")
        build_drinking_fountain_lamp(mats, out_dir / "park_drinking_fountain_lamp.glb")

    total_bytes = 0
    print(f"[W9 BUILD] Exported {len(PROP_NAMES)} GLBs:")
    for n in PROP_NAMES:
        st = audit_glb(out_dir / f"{n}.glb")
        total_bytes += st["bytes"]
        print(f"  - {n}.glb: {st['bytes']:,} B ({st['bytes']/1024:.1f} KiB) | tris={st['tris']} mats={st['materials']} imgs={st['images']} {st['mimes']}")
    print(f"  TOTAL: {total_bytes:,} bytes ({total_bytes/(1024*1024):.3f} MiB) / budget 1.500 MiB ({MAX_TOTAL_GLB_BYTES:,} B)")
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.5 MiB ceiling!")

    if preview_dir is not None:
        _render_previews(out_dir, preview_dir)


def _render_previews(out_dir: pathlib.Path, preview_dir: pathlib.Path) -> None:
    import bpy
    import numpy as np
    from mathutils import Vector

    def setup_scene(engine: str = "BLENDER_EEVEE", res=(1280, 760), sun_energy: float = 4.2):
        bpy.ops.wm.read_factory_settings(use_empty=True)
        sc = bpy.context.scene
        sc.render.engine = engine
        sc.render.resolution_x, sc.render.resolution_y = res
        sc.render.resolution_percentage = 100
        sc.render.image_settings.file_format = "PNG"
        sc.view_settings.view_transform = "AgX" if "AgX" in [i.identifier for i in sc.view_settings.bl_rna.properties["view_transform"].enum_items] else "Filmic"
        sc.view_settings.look = "None"
        sc.view_settings.exposure = 0.0

        world = bpy.data.worlds.new("ParkWorld")
        sc.world = world
        world.use_nodes = True
        bg = world.node_tree.nodes.get("Background")
        if bg:
            bg.inputs[0].default_value = (0.50, 0.68, 0.90, 1.0)
            bg.inputs[1].default_value = 0.85

        sun_data = bpy.data.lights.new("Sun", type="SUN")
        sun_data.energy = sun_energy
        sun_data.angle = math.radians(2.0)
        sun_obj = bpy.data.objects.new("Sun", sun_data)
        sc.collection.objects.link(sun_obj)
        sun_obj.rotation_euler = (math.radians(52), math.radians(16), math.radians(-38))

        fill_data = bpy.data.lights.new("Fill", type="SUN")
        fill_data.energy = 1.05
        fill_obj = bpy.data.objects.new("Fill", fill_data)
        sc.collection.objects.link(fill_obj)
        fill_obj.rotation_euler = (math.radians(65), 0.0, math.radians(145))

        return sc

    def add_ground_plane(size_x: float, size_y: float, col=(0.23, 0.42, 0.16, 1.0)):
        bpy.ops.mesh.primitive_plane_add(size=1.0, location=(0, 0, 0))
        gp = bpy.context.active_object
        gp.scale = (size_x, size_y, 1.0)
        mat = bpy.data.materials.new("ParkTurfPreview")
        mat.use_nodes = True
        bsdf = mat.node_tree.nodes.get("Principled BSDF")
        bsdf.inputs["Base Color"].default_value = col
        bsdf.inputs["Roughness"].default_value = 0.94
        gp.data.materials.append(mat)

    def aim_cam(pos, target, lens: float = 34.0):
        sc = bpy.context.scene
        cam_data = bpy.data.cameras.new("Cam")
        cam_data.lens = lens
        cam_obj = bpy.data.objects.new("Cam", cam_data)
        sc.collection.objects.link(cam_obj)
        cam_obj.location = Vector(pos)
        direction = Vector(target) - cam_obj.location
        cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
        sc.camera = cam_obj

    def import_glb(path: pathlib.Path, loc=(0, 0, 0), rot_z_deg: float = 0.0):
        before = set(bpy.data.objects)
        bpy.ops.import_scene.gltf(filepath=str(path))
        new_objs = [o for o in bpy.data.objects if o not in before]
        for o in new_objs:
            if o.parent is None:
                o.location += Vector(loc)
                o.rotation_euler.z += math.radians(rot_z_deg)
        return new_objs

    # 1) Contact sheet: 2 rows x 3 cols showing every single prop cleanly spaced on lawn!
    sc = setup_scene(res=(1440, 900))
    add_ground_plane(44.0, 32.0, col=(0.24, 0.44, 0.17, 1.0))
    positions = [
        ("park_swiss_bandstand_kiosk",     (-9.5,  5.5, 0.0),   0.0),
        ("park_formal_flowerbed_fountain", ( 0.0,  5.5, 0.0),  15.0),
        ("park_heritage_cedar_grove",      ( 9.5,  5.5, 0.0), -12.0),
        ("park_alpine_pergola_walkway",    (-9.5, -5.2, 0.0),  18.0),
        ("park_petanque_court_pad",        ( 1.2, -5.2, 0.0),   0.0),
        ("park_drinking_fountain_lamp",    (10.8, -5.2, 0.0), -15.0),
    ]
    for name, loc, rdeg in positions:
        import_glb(out_dir / f"{name}.glb", loc=loc, rot_z_deg=rdeg)
    aim_cam((0.5, -24.5, 13.8), (0.5, 0.2, 1.4), lens=32.0)
    cs_path = preview_dir / "w9_contact_sheet.png"
    sc.render.filepath = str(cs_path)
    bpy.ops.render.render(write_still=True)

    # 2) Close-up park cluster diorama (Place de la Gare / Civic Park feel!)
    sc = setup_scene(res=(1440, 860))
    add_ground_plane(56.0, 46.0, col=(0.22, 0.43, 0.15, 1.0))
    import_glb(out_dir / "park_swiss_bandstand_kiosk.glb", loc=(0.0, 0.0, 0.0), rot_z_deg=0.0)
    import_glb(out_dir / "park_formal_flowerbed_fountain.glb", loc=(0.0, -8.2, 0.0), rot_z_deg=0.0)
    import_glb(out_dir / "park_alpine_pergola_walkway.glb", loc=(-7.8, -2.0, 0.0), rot_z_deg=12.0)
    import_glb(out_dir / "park_petanque_court_pad.glb", loc=(9.6, -4.6, 0.0), rot_z_deg=8.0)
    import_glb(out_dir / "park_heritage_cedar_grove.glb", loc=(-6.5, 7.6, 0.0), rot_z_deg=25.0)
    import_glb(out_dir / "park_heritage_cedar_grove.glb", loc=(8.2, 7.2, 0.0), rot_z_deg=-40.0)
    import_glb(out_dir / "park_drinking_fountain_lamp.glb", loc=(4.8, -8.6, 0.0), rot_z_deg=-20.0)
    import_glb(out_dir / "park_drinking_fountain_lamp.glb", loc=(-4.8, -8.6, 0.0), rot_z_deg=18.0)
    aim_cam((11.5, -21.0, 9.2), (0.8, -1.0, 1.8), lens=30.0)
    dio_path = preview_dir / "w9_park_cluster_diorama.png"
    sc.render.filepath = str(dio_path)
    bpy.ops.render.render(write_still=True)

    # 3) Close-up scoreboard & bandstand/fountain detail shot (checks non-mirrored UVs + flowers!)
    sc = setup_scene(res=(1280, 720))
    add_ground_plane(26.0, 20.0, col=(0.24, 0.44, 0.16, 1.0))
    import_glb(out_dir / "park_petanque_court_pad.glb", loc=(-1.0, 0.0, 0.0), rot_z_deg=0.0)
    import_glb(out_dir / "park_formal_flowerbed_fountain.glb", loc=(2.6, 6.2, 0.0), rot_z_deg=0.0)
    import_glb(out_dir / "park_drinking_fountain_lamp.glb", loc=(5.2, 1.2, 0.0), rot_z_deg=25.0)
    aim_cam((-2.8, -1.8, 2.2), (3.8, -1.0, 1.15), lens=38.0)
    det_path = preview_dir / "w9_scoreboard_detail.png"
    sc.render.filepath = str(det_path)
    bpy.ops.render.render(write_still=True)

    print(f"[W9 PREVIEW] Rendered {cs_path}, {dio_path}, {det_path}")


# ===========================================================================
# PART 2: PLACEMENT GENERATOR & HARD-CONTRACT AUDITOR (sion-venv)
# ===========================================================================

def _place_in_venv(out_dir: pathlib.Path, preview_dir: pathlib.Path | None) -> None:
    import numpy as np
    import imagecodecs

    sys.path.insert(0, str(REPO_ROOT / "tools" / "maps" / "sion" / "kits"))
    import place_curated_props as pcp

    # 1) Audit every GLB file before placing & read exact GLB XZ bounds (single source of truth!)
    def read_glb_bounds(glb_path: pathlib.Path) -> tuple[float, float, float, float, float]:
        d = glb_path.read_bytes()
        jl, _ = struct.unpack_from("<II", d, 12)
        g = json.loads(d[20:20 + jl].decode("utf-8"))
        accs = g["accessors"]
        mins, maxs = [], []
        for m in g["meshes"]:
            for pr in m["primitives"]:
                a = accs[pr["attributes"]["POSITION"]]
                mins.append(a["min"])
                maxs.append(a["max"])
        mn = np.min(mins, axis=0)
        mx = np.max(maxs, axis=0)
        return float(mn[0]), float(mx[0]), float(mn[2]), float(mx[2]), float(mn[1])

    total_bytes = 0
    glb_bounds: dict[str, tuple[float, float, float, float, float]] = {}
    for n in PROP_NAMES:
        gp = out_dir / f"{n}.glb"
        st = audit_glb(gp)
        total_bytes += st["bytes"]
        glb_bounds[n] = read_glb_bounds(gp)
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.5 MiB budget!")

    # 2) Load exact heightmap_05m.u16z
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
    # Match SionMapLoader.SampleBaseDemBilinear bit-for-bit!
    dem_step = 3072.0 / (gr - 1)

    def sample_hm(x: float, z: float) -> float:
        fx = float(np.clip((x + 1536.0) / dem_step, 0.0, gr - 1.0001))
        fz = float(np.clip((z + 1536.0) / dem_step, 0.0, gr - 1.0001))
        ix, iz = int(math.floor(fx)), int(math.floor(fz))
        tx, tz = fx - ix, fz - iz
        x1 = min(ix + 1, gr - 1)
        z1 = min(iz + 1, gr - 1)
        return float(
            (hm[iz, ix] * (1.0 - tx) + hm[iz, x1] * tx) * (1.0 - tz)
            + (hm[z1, ix] * (1.0 - tx) + hm[z1, x1] * tx) * tz
        )

    def sample_hm_batch(pts: list[tuple[float, float]]) -> np.ndarray:
        arr = np.asarray(pts, dtype=np.float64)
        fx = np.clip((arr[:, 0] + 1536.0) / dem_step, 0.0, gr - 1.0001)
        fz = np.clip((arr[:, 1] + 1536.0) / dem_step, 0.0, gr - 1.0001)
        ix = np.floor(fx).astype(np.int32)
        iz = np.floor(fz).astype(np.int32)
        tx = (fx - ix).astype(np.float32)
        tz = (fz - iz).astype(np.float32)
        x1 = np.minimum(ix + 1, gr - 1)
        z1 = np.minimum(iz + 1, gr - 1)
        return (
            (hm[iz, ix] * (1.0 - tx) + hm[iz, x1] * tx) * (1.0 - tz)
            + (hm[z1, ix] * (1.0 - tx) + hm[z1, x1] * tx) * tz
        )

    def _local_to_world(x: float, z: float, yaw_deg: float, lx: float, lz: float) -> tuple[float, float]:
        yr = math.radians(yaw_deg)
        c, s = math.cos(yr), math.sin(yr)
        # Matches Godot Basis(Vector3.Up, yawRad) on (lx, 0, lz)
        return (x + lx * c + lz * s, z - lx * s + lz * c)

    def sample_footprint_corners_and_edges(x: float, z: float, yaw_deg: float,
                                           xmin: float, xmax: float, zmin: float, zmax: float) -> list[tuple[float, float]]:
        xmid, zmid = 0.5 * (xmin + xmax), 0.5 * (zmin + zmax)
        return [
            _local_to_world(x, z, yaw_deg, lx, lz)
            for lx in (xmin, xmid, xmax)
            for lz in (zmin, zmid, zmax)
        ]

    def sample_dense_grid_pts(x: float, z: float, yaw_deg: float,
                              xmin: float, xmax: float, zmin: float, zmax: float,
                              grid_step: float = 0.5) -> list[tuple[float, float]]:
        nx = max(2, int(math.ceil((xmax - xmin) / grid_step)))
        nz = max(2, int(math.ceil((zmax - zmin) / grid_step)))
        xs = np.linspace(xmin, xmax, nx + 1)
        zs = np.linspace(zmin, zmax, nz + 1)
        pts: list[tuple[float, float]] = []
        for lx in xs:
            for lz in zs:
                pts.append(_local_to_world(x, z, yaw_deg, float(lx), float(lz)))
        return pts

    # 3) Load surface mask (green park lawn + alpha water channel!)
    smask = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface_mask.png"))
    mh, mw = smask.shape[:2]

    def is_green_lawn(x: float, z: float) -> bool:
        mx = int(np.clip((x + 1536.0) / 3072.0 * mw, 0, mw - 1))
        mz = int(np.clip((z + 1536.0) / 3072.0 * mh, 0, mh - 1))
        r, g, b = int(smask[mz, mx, 0]), int(smask[mz, mx, 1]), int(smask[mz, mx, 2])
        a = int(smask[mz, mx, 3]) if smask.shape[2] >= 4 else 0
        return a == 0 and g >= 135 and g > r + 45 and g > b + 45

    def water_alpha_radius(x: float, z: float, rad: float = 5.0) -> bool:
        """Returns True if any water pixel lies within `rad` meters."""
        if smask.shape[2] < 4:
            return False
        step = 3072.0 / mw  # ~1.5 m
        px0 = int(np.clip((x - rad + 1536.0) / 3072.0 * mw, 0, mw - 1))
        px1 = int(np.clip((x + rad + 1536.0) / 3072.0 * mw, 0, mw - 1))
        pz0 = int(np.clip((z - rad + 1536.0) / 3072.0 * mh, 0, mh - 1))
        pz1 = int(np.clip((z + rad + 1536.0) / 3072.0 * mh, 0, mh - 1))
        sub = smask[pz0:pz1 + 1, px0:px1 + 1, 3]
        if not np.any(sub > 0):
            return False
        ys, xs = np.nonzero(sub > 0)
        for iy, ix in zip(ys, xs):
            wx = (px0 + ix + 0.5) * step - 1536.0
            wz = (pz0 + iy + 0.5) * step - 1536.0
            if math.hypot(wx - x, wz - z) < rad:
                return True
        return False

    # 4) Spatial hash indexes for fast exact clearances
    braw = (SION_MAP_DIR / "buildings_cga.bin").read_bytes()
    _, _, bcnt, _ = struct.unpack_from("<4sIII", braw, 0)
    bbody = zlib.decompress(braw[64:])
    b_grid: dict[tuple[int, int], list[tuple[float, float, float, float]]] = {}
    for i in range(bcnt):
        rec = struct.unpack_from("<HBBBBBBII3f3fffQIHH", bbody, i * 64)
        bx0, bx1, bz0, bz1 = float(rec[9]), float(rec[12]), float(rec[11]), float(rec[14])
        for gx in range(int(math.floor(bx0 / 24.0)), int(math.floor(bx1 / 24.0)) + 1):
            for gz in range(int(math.floor(bz0 / 24.0)), int(math.floor(bz1 / 24.0)) + 1):
                b_grid.setdefault((gx, gz), []).append((bx0, bx1, bz0, bz1))

    def min_bldg_dist(x: float, z: float) -> float:
        gx, gz = int(math.floor(x / 24.0)), int(math.floor(z / 24.0))
        best = 999.0
        for dx in (-1, 0, 1):
            for dz in (-1, 0, 1):
                for bx0, bx1, bz0, bz1 in b_grid.get((gx + dx, gz + dz), ()):
                    d = math.hypot(max(0.0, bx0 - x, x - bx1), max(0.0, bz0 - z, z - bz1))
                    if d < best:
                        best = d
        return best

    rstr = pcp.RstrIndex(SION_MAP_DIR / "streets_sion.rstr")

    rdtk_raw = (SION_MAP_DIR / "tracks_sion.rdtk").read_bytes()
    r_magic, r_ver, r_cnt, _, _, _ = struct.unpack_from("<4sIIffI", rdtk_raw, 0)
    if r_magic != b"RDTK" or r_ver != 1:
        raise RuntimeError(f"Unsupported tracks_sion.rdtk header: {r_magic} v{r_ver}")
    tracks = [struct.unpack_from("<5f", rdtk_raw, 24 + i * 44) for i in range(r_cnt)]
    t_grid: dict[tuple[int, int], list[tuple[float, float, float, float, float]]] = {}
    for trk in tracks:
        cx, cz, yaw, hl, hw = trk
        rad = math.hypot(hl, hw) + 12.0
        for gx in range(int(math.floor((cx - rad) / 40.0)), int(math.floor((cx + rad) / 40.0)) + 1):
            for gz in range(int(math.floor((cz - rad) / 40.0)), int(math.floor((cz + rad) / 40.0)) + 1):
                t_grid.setdefault((gx, gz), []).append(trk)

    crossings_doc = json.loads((SION_MAP_DIR / "crossings_sion.json").read_text(encoding="utf-8"))
    ramps = [
        (float(r["x"]), float(r["z"]), float(r["yawRad"]), float(r["halfLen"]), float(r["halfWidth"]))
        for r in crossings_doc.get("ramps", [])
    ]
    rmp_grid: dict[tuple[int, int], list[tuple[float, float, float, float, float]]] = {}
    for rmp in ramps:
        cx, cz, yaw, hl, hw = rmp
        rad = math.hypot(hl, hw) + 12.0
        for gx in range(int(math.floor((cx - rad) / 40.0)), int(math.floor((cx + rad) / 40.0)) + 1):
            for gz in range(int(math.floor((cz - rad) / 40.0)), int(math.floor((cz + rad) / 40.0)) + 1):
                rmp_grid.setdefault((gx, gz), []).append(rmp)

    def _obb_dist(x: float, z: float, cx: float, cz: float, yaw: float, hl: float, hw: float) -> float:
        c, s = math.cos(yaw), math.sin(yaw)
        dx, dz = x - cx, z - cz
        return math.hypot(max(0.0, abs(dx * c + dz * s) - hl), max(0.0, abs(-dx * s + dz * c) - hw))

    def min_graded_cut_dist(x: float, z: float) -> float:
        gx, gz = int(math.floor(x / 40.0)), int(math.floor(z / 40.0))
        best = 999.0
        for cx, cz, yaw, hl, hw in t_grid.get((gx, gz), ()):
            d = _obb_dist(x, z, cx, cz, yaw, hl, hw)
            if d < best:
                best = d
        for cx, cz, yaw, hl, hw in rmp_grid.get((gx, gz), ()):
            d = min(_obb_dist(x, z, cx, cz, yaw, hl, hw), _obb_dist(x, z, cx, cz, -yaw, hl, hw))
            if d < best:
                best = d
        return best

    traw = (SION_MAP_DIR / "trees_sion.bin").read_bytes()
    _, _, tcnt, _ = struct.unpack_from("<4sIII", traw, 0)
    tree_grid: dict[tuple[int, int], list[tuple[float, float]]] = {}
    for i in range(tcnt):
        _tid, _tx, _tz, tx, _ty, tz, _yaw, _hm, _cr = struct.unpack_from("<HBBffffff", traw, 16 + i * 30)
        tree_grid.setdefault((int(math.floor(tx / 20.0)), int(math.floor(tz / 20.0))), []).append((tx, tz))

    def min_tree_dist(x: float, z: float) -> float:
        gx, gz = int(math.floor(x / 20.0)), int(math.floor(z / 20.0))
        best = 999.0
        for dx in (-1, 0, 1):
            for dz in (-1, 0, 1):
                for tx, tz in tree_grid.get((gx + dx, gz + dz), ()):
                    d = math.hypot(x - tx, z - tz)
                    if d < best:
                        best = d
        return best

    # ALL prior curated manifests (props + landmarks + sion_curated_placements.json)
    exist_grid: dict[tuple[int, int], list[tuple[float, float, str]]] = {}
    exist_all: list[tuple[float, float, str]] = []
    for p in sorted(KITS_DIR.rglob("placements.json")) + [KITS_DIR / "sion_curated_placements.json"]:
        if p.parent == out_dir or not p.exists():
            continue
        data = json.loads(p.read_text(encoding="utf-8"))
        items = data if isinstance(data, list) else data.get("placements", [])
        kname = p.parent.name if p.name == "placements.json" else p.stem
        for it in items:
            if "x" in it and "z" in it:
                ex, ez = float(it["x"]), float(it["z"])
                exist_grid.setdefault((int(math.floor(ex / 20.0)), int(math.floor(ez / 20.0))), []).append((ex, ez, kname))
                exist_all.append((ex, ez, kname))

    def min_existing_dist(x: float, z: float) -> float:
        gx, gz = int(math.floor(x / 20.0)), int(math.floor(z / 20.0))
        best = 999.0
        for dx in (-1, 0, 1):
            for dz in (-1, 0, 1):
                for ex, ez, _ in exist_grid.get((gx + dx, gz + dz), ()):
                    d = math.hypot(x - ex, z - ez)
                    if d < best:
                        best = d
        return best

    # 5) Check placement candidate against ALL hard contracts!
    placed: list[dict[str, Any]] = []
    placed_bounds: list[tuple[float, float, float, str]] = []  # (x, z, circumradius, asset)

    def try_eval_candidate(asset: str, x: float, z: float, yaw_deg: float, sc: float) -> dict[str, Any] | None:
        if math.hypot(x - STADE_CENTER_XZ[0], z - STADE_CENTER_XZ[1]) < STADE_EXCL_RADIUS:
            return None
        sp = PROP_SPECS[asset]
        bxmin, bxmax, bzmin, bzmax, bymin = glb_bounds[asset]
        xmin, xmax = bxmin * sc, bxmax * sc
        zmin, zmax = bzmin * sc, bzmax * sc
        pad_top = sp["pad_top"] * sc
        skirt = (-bymin) * sc
        rad = max(
            math.hypot(xmin, zmin), math.hypot(xmin, zmax),
            math.hypot(xmax, zmin), math.hypot(xmax, zmax),
        )

        # Pairwise clearance vs our own already-placed park props
        for px, pz, prad, _ in placed_bounds:
            if math.hypot(x - px, z - pz) < (rad + prad + 1.4):
                return None

        # Fast rejections first: green lawn, existing props, buildings, trees, water, graded cuts
        key_pts = sample_footprint_corners_and_edges(x, z, yaw_deg, xmin, xmax, zmin, zmax)
        for px, pz in key_pts:
            if not is_green_lawn(px, pz):
                return None
            if min_existing_dist(px, pz) < 4.0:
                return None
            if min_bldg_dist(px, pz) < 4.5:
                return None
            if min_tree_dist(px, pz) < 3.5:
                return None
            if water_alpha_radius(px, pz, 5.0):
                return None
            if min_graded_cut_dist(px, pz) < 10.0:
                return None

        # Vectorized dense 0.5 m interior grid across ENTIRE actual GLB XZ footprint (no interior mounds!)
        dense_pts = sample_dense_grid_pts(x, z, yaw_deg, xmin, xmax, zmin, zmax, grid_step=0.5)
        ys = sample_hm_batch(dense_pts)
        cy = sample_hm(x, z)
        min_y, max_y = float(ys.min()), float(ys.max())
        max_dem_dy = max_y - min_y
        if max_dem_dy > 0.20:
            return None

        # Hard-won Soul contract: pad_top + yOffset >= max_dense_dem_y + 0.045 m!
        y_off = max(0.0, max_y - cy + 0.045 - pad_top)
        if y_off > 0.08:
            return None
        deck_y = cy + y_off + pad_top
        deck_margin = deck_y - max_y
        skirt_bot = cy + y_off - skirt
        worst_skirt_margin = min_y - skirt_bot
        if deck_margin < 0.045 or worst_skirt_margin <= 0.25:
            return None

        # Fast RSTR gate on perimeter/center; interior dense RSTR is verified on the selected best candidate.
        for px, pz in key_pts:
            if rstr.sample(px, pz) is not None:
                return None

        return {
            "kit": "props/sion_civic_parks",
            "asset": asset,
            "x": round(x, 3),
            "z": round(z, 3),
            "yOffset": round(y_off, 3),
            "yawDeg": round(yaw_deg, 2),
            "scale": round(sc, 3),
            "alignToSlope": False,
            "cullDistM": sp["cull"],
            "shadow": True,
            "grounding": "terrain",
            "demY": round(cy, 3),
            "maxDemDyM": round(max_dem_dy, 3),
            "deckMarginM": round(deck_margin, 3),
            "skirtMarginM": round(worst_skirt_margin, 3),
            "_rad": rad,
        }

    # 6) Deliberate curated Civic Park Zones across Sion's flat green lawns!
    # Format: (zone_name, x0, x1, z0, z1, desired_assets_list, yaw_base)
    zones = [
        ("planta_west_park", -465, -345, -245, -145, [
            "park_swiss_bandstand_kiosk",
            "park_formal_flowerbed_fountain",
            "park_drinking_fountain_lamp",
            "park_alpine_pergola_walkway",
            "park_heritage_cedar_grove",
            "park_drinking_fountain_lamp",
        ], 16.0),
        ("parc_du_nord", -650, -495, -370, -240, [
            "park_formal_flowerbed_fountain",
            "park_alpine_pergola_walkway",
            "park_heritage_cedar_grove",
            "park_drinking_fountain_lamp",
            "park_formal_flowerbed_fountain",
            "park_drinking_fountain_lamp",
        ], -14.0),
        ("gare_east_park", -235, -10, 345, 465, [
            "park_swiss_bandstand_kiosk",
            "park_formal_flowerbed_fountain",
            "park_formal_flowerbed_fountain",
            "park_petanque_court_pad",
            "park_petanque_court_pad",
            "park_alpine_pergola_walkway",
            "park_alpine_pergola_walkway",
            "park_heritage_cedar_grove",
            "park_heritage_cedar_grove",
            "park_heritage_cedar_grove",
            "park_drinking_fountain_lamp",
            "park_drinking_fountain_lamp",
            "park_drinking_fountain_lamp",
            "park_drinking_fountain_lamp",
            "park_formal_flowerbed_fountain",
            "park_alpine_pergola_walkway",
            "park_heritage_cedar_grove",
            "park_petanque_court_pad",
            "park_drinking_fountain_lamp",
        ], 10.0),
        ("ave_de_france_west_park", -845, -610, 335, 515, [
            "park_swiss_bandstand_kiosk",
            "park_formal_flowerbed_fountain",
            "park_petanque_court_pad",
            "park_alpine_pergola_walkway",
            "park_alpine_pergola_walkway",
            "park_heritage_cedar_grove",
            "park_heritage_cedar_grove",
            "park_heritage_cedar_grove",
            "park_drinking_fountain_lamp",
            "park_drinking_fountain_lamp",
            "park_drinking_fountain_lamp",
            "park_formal_flowerbed_fountain",
            "park_petanque_court_pad",
            "park_alpine_pergola_walkway",
        ], 4.0),
        ("rhone_bend_triangle", 445, 540, -225, -105, [
            "park_formal_flowerbed_fountain",
            "park_alpine_pergola_walkway",
            "park_heritage_cedar_grove",
            "park_drinking_fountain_lamp",
            "park_drinking_fountain_lamp",
        ], -24.0),
        ("mid_south_pocket_lawns", -210, 0, 210, 335, [
            "park_formal_flowerbed_fountain",
            "park_alpine_pergola_walkway",
            "park_drinking_fountain_lamp",
            "park_heritage_cedar_grove",
        ], 14.0),
        ("east_central_pocket_lawns", 255, 545, -225, 75, [
            "park_formal_flowerbed_fountain",
            "park_alpine_pergola_walkway",
            "park_heritage_cedar_grove",
            "park_drinking_fountain_lamp",
            "park_formal_flowerbed_fountain",
            "park_drinking_fountain_lamp",
            "park_heritage_cedar_grove",
            "park_alpine_pergola_walkway",
        ], -10.0),
        ("vissigen_platta_east_parks", 565, 860, 115, 490, [
            "park_swiss_bandstand_kiosk",
            "park_petanque_court_pad",
            "park_petanque_court_pad",
            "park_formal_flowerbed_fountain",
            "park_formal_flowerbed_fountain",
            "park_alpine_pergola_walkway",
            "park_alpine_pergola_walkway",
            "park_heritage_cedar_grove",
            "park_heritage_cedar_grove",
            "park_heritage_cedar_grove",
            "park_drinking_fountain_lamp",
            "park_drinking_fountain_lamp",
            "park_drinking_fountain_lamp",
            "park_formal_flowerbed_fountain",
            "park_alpine_pergola_walkway",
            "park_heritage_cedar_grove",
        ], -32.0),
        ("ronquoz_south_margin", -545, -100, 585, 860, [
            "park_swiss_bandstand_kiosk",
            "park_petanque_court_pad",
            "park_formal_flowerbed_fountain",
            "park_formal_flowerbed_fountain",
            "park_alpine_pergola_walkway",
            "park_alpine_pergola_walkway",
            "park_heritage_cedar_grove",
            "park_heritage_cedar_grove",
            "park_drinking_fountain_lamp",
            "park_drinking_fountain_lamp",
            "park_drinking_fountain_lamp",
            "park_petanque_court_pad",
        ], 12.0),
    ]

    rng = random.Random(202612219)
    # Pre-scan valid flat green cells per zone (step 4 m for crisp packing!)
    for zname, x0, x1, z0, z1, asset_list, yaw_base in zones:
        valid_seeds = []
        for x in range(x0, x1 + 1, 5):
            for z in range(z0, z1 + 1, 5):
                if is_green_lawn(x, z) and rstr.sample(x, z) is None:
                    valid_seeds.append((float(x), float(z)))
        rng.shuffle(valid_seeds)

        # Deterministic spacing: place large hero structures first, then scatter smaller props cleanly
        z_placed = 0
        for asset in asset_list:
            # Find the best candidate maximizing visual spacing & flatness (minimum max_dem_dy)
            best = None
            tried = 0
            for sx, sz in valid_seeds:
                if tried > 280 and best is not None:
                    break
                # Slight natural jitter to avoid robotic grid
                tx = sx + rng.uniform(-1.5, 1.5)
                tz = sz + rng.uniform(-1.5, 1.5)
                yaw = yaw_base + rng.choice((0.0, 90.0, -90.0, 180.0)) + rng.uniform(-12.0, 12.0)
                if asset == "park_petanque_court_pad":
                    yaw = yaw_base + rng.uniform(-6.0, 6.0)
                sc = rng.uniform(0.95, 1.05) if asset != "park_swiss_bandstand_kiosk" else 1.0
                cand = try_eval_candidate(asset, tx, tz, yaw, sc)
                tried += 1
                if cand is None:
                    continue
                # Score: prefer flat ground + comfortable park spacing (>= 12 m from same asset)
                same_d = min((math.hypot(tx - px, tz - pz) for px, pz, _, pa in placed_bounds if pa == asset), default=99.0)
                score = min(same_d, 28.0) - cand["maxDemDyM"] * 25.0
                if best is None or score > best[0]:
                    best = (score, cand)
            if best is not None:
                c = best[1]
                rad = c.pop("_rad")
                c["zone"] = zname
                placed.append(c)
                placed_bounds.append((c["x"], c["z"], rad, c["asset"]))
                z_placed += 1
        print(f"  zone {zname:28s}: {z_placed:2d} / {len(asset_list):2d} placed", flush=True)

    # 7) HARD CONTRACT ASSERTIONS (MUST PASS 100% BEFORE WRITING MANIFEST!)
    assert 70 <= len(placed) <= 95, f"Placement count {len(placed)} outside target 70..95!"
    min_yoff = min(p["yOffset"] for p in placed)
    max_yoff = max(p["yOffset"] for p in placed)
    # Re-verify ALL actual GLB corners + dense 0.5 m interior grid independently using EXACT C# DEM formula!
    min_gdist = 999.0
    min_edist = 999.0
    min_tdist = 999.0
    min_bdist = 999.0
    min_stade = 999.0
    worst_skirt = 999.0
    worst_deck = 999.0
    worst_dy = 0.0
    water_hits = 0
    road_hits = 0
    for p in placed:
        sp = PROP_SPECS[p["asset"]]
        sc = p["scale"]
        bxmin, bxmax, bzmin, bzmax, bymin = glb_bounds[p["asset"]]
        xmin, xmax, zmin, zmax = bxmin * sc, bxmax * sc, bzmin * sc, bzmax * sc
        pad_top = sp["pad_top"] * sc
        skirt = (-bymin) * sc
        cy = sample_hm(p["x"], p["z"])
        min_stade = min(min_stade, math.hypot(p["x"] - STADE_CENTER_XZ[0], p["z"] - STADE_CENTER_XZ[1]))

        key_pts = sample_footprint_corners_and_edges(p["x"], p["z"], p["yawDeg"], xmin, xmax, zmin, zmax)
        for px, pz in key_pts:
            if rstr.sample(px, pz) is not None:
                road_hits += 1
            if water_alpha_radius(px, pz, 5.0):
                water_hits += 1
            min_gdist = min(min_gdist, min_graded_cut_dist(px, pz))
            min_edist = min(min_edist, min_existing_dist(px, pz))
            min_tdist = min(min_tdist, min_tree_dist(px, pz))
            min_bdist = min(min_bdist, min_bldg_dist(px, pz))

        dense_pts = sample_dense_grid_pts(p["x"], p["z"], p["yawDeg"], xmin, xmax, zmin, zmax, grid_step=0.5)
        ys = sample_hm_batch(dense_pts)
        for px, pz in dense_pts[::3]:
            if rstr.sample(px, pz) is not None:
                road_hits += 1
        d_min, d_max = float(ys.min()), float(ys.max())
        d_dy = d_max - d_min
        d_deck = (cy + p["yOffset"] + pad_top) - d_max
        d_skirt = d_min - (cy + p["yOffset"] - skirt)
        worst_dy = max(worst_dy, d_dy)
        worst_deck = min(worst_deck, d_deck)
        worst_skirt = min(worst_skirt, d_skirt)

    assert 0.0 <= min_yoff and max_yoff <= 0.08, f"yOffset out of [0.0,+0.08]: [{min_yoff}, {max_yoff}]"
    assert worst_skirt > 0.25, f"worst_skirt_margin {worst_skirt:.3f} <= 0.25 m!"
    assert worst_deck >= 0.040, f"worst_dense_deck_margin {worst_deck:.3f} < 0.040 m!"
    assert worst_dy <= 0.20, f"max_dense_dem_dy {worst_dy:.3f} > 0.20 m!"
    assert min_gdist >= 10.0, f"graded cut clearance {min_gdist:.2f} < 10.0 m!"
    assert min_edist >= 4.0, f"existing prop corner clearance {min_edist:.2f} < 4.0 m!"
    assert min_tdist >= 3.5, f"tree clearance {min_tdist:.2f} < 3.5 m!"
    assert min_bdist >= 4.5, f"building clearance {min_bdist:.2f} < 4.5 m!"
    assert min_stade >= STADE_EXCL_RADIUS, f"stade pitch clearance {min_stade:.1f} < {STADE_EXCL_RADIUS} m!"
    assert water_hits == 0, f"water hits = {water_hits}"
    assert road_hits == 0, f"road hits = {road_hits}"

    counts = Counter(p["asset"] for p in placed)
    zone_counts = Counter(p["zone"] for p in placed)
    manifest = {
        "version": 1,
        "zone": "sion_civic_parks",
        "notes": "Wave 9-A: Sion Alpine Civic Parks, Bandstand & Formal Garden Pack (-0.60..-0.80 m skirts, pads >= +0.10 m). Verified with exact SionMapLoader.SampleBaseDemBilinear and 0.5 m dense interior grid across actual GLB bounds. Zero C# edits; auto-loaded by SionCuratedPropsRenderer.",
        "total_bytes": total_bytes,
        "count": len(placed),
        "y_offset_range": [min_yoff, max_yoff],
        "worst_dense_deck_margin_m": round(worst_deck, 3),
        "worst_skirt_margin_m": round(worst_skirt, 3),
        "max_dense_dem_dy_m": round(worst_dy, 3),
        "min_graded_cut_dist_m": round(min_gdist, 2),
        "min_existing_prop_corner_dist_m": round(min_edist, 2),
        "min_tree_dist_m": round(min_tdist, 2),
        "min_bldg_dist_m": round(min_bdist, 2),
        "min_stade_dist_m": round(min_stade, 1),
        "water_hits": water_hits,
        "road_hits": road_hits,
        "counts_by_asset": dict(counts),
        "counts_by_zone": dict(zone_counts),
        "placements": placed,
    }
    manifest_path = out_dir / "placements.json"
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    print(f"\n[W9 PLACE] Wrote {len(placed)} placements to {manifest_path}")
    for k, v in sorted(counts.items()):
        print(f"  - {k}: {v}")
    print(f"  yOffset range: [{min_yoff:+.3f}, {max_yoff:+.3f}] m (contract [0.0, +0.08])")
    print(f"  worst_dense_deck_margin: {worst_deck:.3f} m (contract >= 0.040 m)")
    print(f"  worst_skirt_margin: {worst_skirt:.3f} m (contract > 0.250 m)")
    print(f"  max_dense_dem_dy: {worst_dy:.3f} m (contract <= 0.200 m)")
    print(f"  min_graded_cut_dist: {min_gdist:.2f} m (contract >= 10.0 m)")
    print(f"  min_existing_prop_corner_dist: {min_edist:.2f} m (contract >= 4.0 m)")
    print(f"  min_tree_dist: {min_tdist:.2f} m (contract >= 3.5 m)")
    print(f"  min_bldg_dist: {min_bdist:.2f} m (contract >= 4.5 m)")
    print(f"  min_stade_dist: {min_stade:.1f} m (contract >= {STADE_EXCL_RADIUS:.0f} m)")
    print(f"  water_hits={water_hits} | road_hits={road_hits}")
    print(f"  Total GLB footprint: {total_bytes:,} bytes ({total_bytes/(1024*1024):.3f} MiB)")

    if preview_dir is not None:
        preview_dir.mkdir(parents=True, exist_ok=True)
        srgb = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface.png"))
        sh, sw = srgb.shape[:2]
        x0, x1, z0, z1 = -900, 920, -400, 900
        px0, pz0 = int((x0 + 1536) / 3072 * sw), int((z0 + 1536) / 3072 * sh)
        px1, pz1 = int((x1 + 1536) / 3072 * sw), int((z1 + 1536) / 3072 * sh)
        img = srgb[pz0:pz1, px0:px1, :3].copy()
        ch, cw = img.shape[:2]

        def w2p(x: float, z: float) -> tuple[int, int]:
            return int((x - x0) / (x1 - x0) * cw), int((z - z0) / (z1 - z0) * ch)

        def dot(x: float, z: float, col, rad: int = 4):
            cx, cz = w2p(x, z)
            for dy in range(-rad, rad + 1):
                for dx in range(-rad, rad + 1):
                    if dx * dx + dy * dy <= rad * rad and 0 <= cx + dx < cw and 0 <= cz + dy < ch:
                        img[cz + dy, cx + dx] = col

        for ex, ez, _ in exist_all:
            if x0 <= ex <= x1 and z0 <= ez <= z1:
                dot(ex, ez, (255, 110, 220), 2)
        palette = {
            "park_swiss_bandstand_kiosk":     (255, 210, 40),
            "park_formal_flowerbed_fountain": (255, 65, 95),
            "park_alpine_pergola_walkway":    (120, 255, 130),
            "park_petanque_court_pad":        (255, 145, 45),
            "park_heritage_cedar_grove":      (50, 240, 240),
            "park_drinking_fountain_lamp":    (255, 255, 255),
        }
        for p in placed:
            dot(p["x"], p["z"], palette[p["asset"]], 5)

        map_out = preview_dir / "w9_placements_audit_map.png"
        write_png_u8(map_out, img)
        print(f"[W9 PLACE] Wrote placement audit map {map_out}")


def main() -> None:
    argv = sys.argv[1:]
    if "--" in argv:
        argv = argv[argv.index("--") + 1:]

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
