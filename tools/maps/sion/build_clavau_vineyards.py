#!/usr/bin/env python3
"""High-craft Blender 5.3.1 generator & DTM contour placement builder for the
Clavau UNESCO-style Valais terraced vineyards below Château de Tourbillon, Sion.

Outputs (strictly inside owned paths):
  - assets/kits/sion/props/clavau_vineyards/clavau_dry_stone_wall_6m.glb
  - assets/kits/sion/props/clavau_vineyards/clavau_dry_stone_wall_10m.glb
  - assets/kits/sion/props/clavau_vineyards/clavau_vine_trellis_row_6m.glb
  - assets/kits/sion/props/clavau_vineyards/clavau_mazot_guerite.glb
  - assets/kits/sion/props/clavau_vineyards/clavau_barrel_crate_stack.glb
  - assets/kits/sion/props/clavau_vineyards/clavau_stair_gatepost_sign.glb
  - assets/kits/sion/props/clavau_vineyards/placements.json

Contract:
  - Embedded glTF 2.0 PBR textures (PNG / JPEG only; zero Draco / meshopt / KTX2).
  - Total GLB footprint strictly <= 1.8 MiB (1,887,436 bytes).
  - Auto-loaded by client/SionCuratedPropsRenderer.cs (zero C# changes required).
  - Exact heightmap_05m.u16z grounding ("grounding": "terrain"), avoiding
    buildings_cga.bin footprints, streets_sion.rstr road triangles, and steep rock cliffs.

Usage:
  1) Build GLBs + 3x2 contact sheet + hillside cluster preview (Blender 5.3.1):
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/build_clavau_vineyards.py -- \\
       --preview-dir <scratch/artist-w3-clavau>

  2) Sample & validate DTM-grounded terrace placements (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_clavau_vineyards.py --place-only \\
       --preview-dir <scratch/artist-w3-clavau>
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
from typing import Any

REPO_ROOT = pathlib.Path(__file__).resolve().parents[3]
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "clavau_vineyards"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.8 * 1024 * 1024)  # 1.8 MiB hard budget

PROP_NAMES = [
    "clavau_dry_stone_wall_6m",
    "clavau_dry_stone_wall_10m",
    "clavau_vine_trellis_row_6m",
    "clavau_mazot_guerite",
    "clavau_barrel_crate_stack",
    "clavau_stair_gatepost_sign",
]

# Crisp 5x7 bitmap font for the painted CLAVAU heritage vineyard sign
FONT_5X7: dict[str, tuple[str, ...]] = {
    "A": (".###.", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"),
    "B": ("####.", "#...#", "#...#", "####.", "#...#", "#...#", "####."),
    "C": (".####", "#....", "#....", "#....", "#....", "#....", ".####"),
    "D": ("####.", "#...#", "#...#", "#...#", "#...#", "#...#", "####."),
    "E": ("#####", "#....", "#....", "####.", "#....", "#....", "#####"),
    "F": ("#####", "#....", "#....", "####.", "#....", "#....", "#...."),
    "G": (".####", "#....", "#....", "#..##", "#...#", "#...#", ".###."),
    "H": ("#...#", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"),
    "I": ("#####", "..#..", "..#..", "..#..", "..#..", "..#..", "#####"),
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
    "3": ("####.", "....#", "....#", ".###.", "....#", "....#", "####."),
    "4": ("#...#", "#...#", "#...#", "#####", "....#", "....#", "....#"),
    "5": ("#####", "#....", "####.", "....#", "....#", "#...#", ".###."),
    "-": (".....", ".....", ".....", ".###.", ".....", ".....", "....."),
    ".": (".....", ".....", ".....", ".....", ".....", ".##..", ".##.."),
    "'": ("..#..", "..#..", ".#...", ".....", ".....", ".....", "....."),
    " ": (".....", ".....", ".....", ".....", ".....", ".....", "....."),
    "•": (".....", ".....", "..#..", ".###.", "..#..", ".....", "....."),
}


# ---------------------------------------------------------------------------
# Pure-Python PNG writer (used by both Blender & venv modes)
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
    png += chunk(b"IDAT", zlib.compress(raw, level=9))
    png += chunk(b"IEND", b"")
    path.write_bytes(png)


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
    # Deterministic procedural noise & PBR texture baking (tileable!)
    # -----------------------------------------------------------------------

    def _tileable_fbm(res: int, octaves: list[tuple[int, float]], seed: int) -> np.ndarray:
        """Tileable value noise fBM in [0, 1]."""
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
            ty = (fy - np.floor(fy)).astype(np.float32)
            tx = (fx - np.floor(fx)).astype(np.float32)
            ty = ty * ty * (3.0 - 2.0 * ty)
            tx = tx * tx * (3.0 - 2.0 * tx)
            v00 = grid[y0[:, None], x0[None, :]]
            v10 = grid[y0[:, None], x1[None, :]]
            v01 = grid[y1[:, None], x0[None, :]]
            v11 = grid[y1[:, None], x1[None, :]]
            val = (v00 * (1.0 - tx[None, :]) + v10 * tx[None, :]) * (1.0 - ty[:, None]) + \
                  (v01 * (1.0 - tx[None, :]) + v11 * tx[None, :]) * ty[:, None]
            acc += val * amp
            total_w += amp
        return np.clip(acc / max(total_w, 1e-6), 0.0, 1.0)

    def _height_to_normal(height: np.ndarray, strength: float) -> np.ndarray:
        """Convert tileable [0,1] heightmap to OpenGL/glTF tangent-space RGB uint8 normal map."""
        dhdx = (np.roll(height, -1, axis=1) - np.roll(height, 1, axis=1)) * 0.5 * strength
        dhdy = (np.roll(height, -1, axis=0) - np.roll(height, 1, axis=0)) * 0.5 * strength
        # Note: image row 0 is TOP (+V in glTF/Blender flips Y), so +dhdy points down (-V)
        nx = -dhdx
        ny = dhdy
        nz = np.ones_like(height)
        inv = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
        rgb = np.stack([nx * inv * 0.5 + 0.5, ny * inv * 0.5 + 0.5, nz * inv * 0.5 + 0.5], axis=-1)
        return np.clip(rgb * 255.0 + 0.5, 0, 255).astype(np.uint8)

    def _save_jpeg_via_blender(tmp_dir: pathlib.Path, name: str, arr_u8: np.ndarray, quality: int = 80) -> pathlib.Path:
        """Save RGB uint8 numpy array as compact JPEG using Blender's Raw pipeline (zero color shift)."""
        h, w, _ = arr_u8.shape
        png_tmp = tmp_dir / f"{name}_tmp.png"
        write_png_u8(png_tmp, arr_u8)
        img = bpy.data.images.load(str(png_tmp), check_existing=False)
        img.colorspace_settings.name = "Non-Color"
        out_jpg = tmp_dir / f"{name}.jpg"
        sc = bpy.context.scene
        prev_fmt = sc.render.image_settings.file_format
        prev_mode = sc.render.image_settings.color_mode
        prev_q = sc.render.image_settings.quality
        prev_vt = sc.view_settings.view_transform
        prev_look = sc.view_settings.look
        prev_exp = sc.view_settings.exposure
        prev_gam = sc.view_settings.gamma
        sc.view_settings.view_transform = "Raw"
        sc.view_settings.look = "None"
        sc.view_settings.exposure = 0.0
        sc.view_settings.gamma = 1.0
        sc.render.image_settings.file_format = "JPEG"
        sc.render.image_settings.color_mode = "RGB"
        sc.render.image_settings.quality = quality
        img.save_render(str(out_jpg), scene=sc)
        sc.render.image_settings.file_format = prev_fmt
        sc.render.image_settings.color_mode = prev_mode
        sc.render.image_settings.quality = prev_q
        sc.view_settings.view_transform = prev_vt
        sc.view_settings.look = prev_look
        sc.view_settings.exposure = prev_exp
        sc.view_settings.gamma = prev_gam
        bpy.data.images.remove(img)
        png_tmp.unlink(missing_ok=True)
        return out_jpg

    def generate_textures(tex_dir: pathlib.Path) -> dict[str, dict[str, pathlib.Path]]:
        """Generate all Valais Clavau procedural PBR textures into tex_dir."""
        tex: dict[str, dict[str, pathlib.Path]] = {}

        # 1) Dry-stone Valais schist/gneiss wall (384x384 tileable coursed rubble!)
        def make_schist(res: int, seed: int, q_alb: int = 80, q_nrm: int = 76) -> dict[str, pathlib.Path]:
            rng = np.random.default_rng(seed)
            n_courses = 12
            yy = np.arange(res, dtype=np.float32)[:, None] / res
            xx = np.arange(res, dtype=np.float32)[None, :] / res
            warp = (_tileable_fbm(res, [(4, 0.6), (8, 0.3), (16, 0.1)], seed + 1) - 0.5) * 0.028
            yw = (yy + warp) % 1.0
            row_h = 1.0 / n_courses
            course_pos = yw / row_h
            course_id = np.floor(course_pos).astype(np.int32) % n_courses
            in_row = course_pos - np.floor(course_pos)

            # Vary stone widths per course using deterministic hash
            height = np.zeros((res, res), dtype=np.float32)
            stone_tone = np.zeros((res, res), dtype=np.float32)
            stone_warm = np.zeros((res, res), dtype=np.float32)
            mortar_mask = np.zeros((res, res), dtype=np.float32)
            for c in range(n_courses):
                m = course_id == c
                n_stones = int(rng.integers(4, 8))
                offs = float(rng.random())
                w_jit = rng.uniform(0.75, 1.35, size=n_stones)
                edges = np.cumsum(w_jit) / np.sum(w_jit)
                edges = np.concatenate([[0.0], edges])
                xs = (xx + offs + warp * 0.55) % 1.0
                sid = np.searchsorted(edges, xs, side="right") - 1
                sid = np.clip(sid, 0, n_stones - 1)
                s_left = edges[sid]
                s_right = edges[sid + 1]
                du = np.minimum(xs - s_left, s_right - xs) * n_stones
                dv = np.minimum(in_row, 1.0 - in_row)
                # Tight dry-stone joints (no thick grey mortar!)
                j_edge = np.minimum(np.clip(du / 0.085, 0.0, 1.0), np.clip(dv / 0.115, 0.0, 1.0))
                bevel = np.power(j_edge, 0.42)
                tone_lut = rng.uniform(0.30, 0.88, size=n_stones).astype(np.float32)
                warm_lut = rng.uniform(0.0, 1.0, size=n_stones).astype(np.float32)
                proud_lut = rng.uniform(0.55, 1.0, size=n_stones).astype(np.float32)
                height[m] = (bevel * proud_lut[sid])[m]
                stone_tone[m] = tone_lut[sid][m]
                stone_warm[m] = warm_lut[sid][m]
                mortar_mask[m] = (1.0 - np.clip(j_edge / 0.65, 0.0, 1.0))[m]

            grain = _tileable_fbm(res, [(8, 0.35), (16, 0.30), (32, 0.20), (64, 0.15)], seed + 2)
            # Horizontal schist foliation streaks
            strata = _tileable_fbm(res, [(16, 0.5), (32, 0.3), (64, 0.2)], seed + 3)
            strata_h = np.mean(np.stack([np.roll(strata, k, axis=1) for k in (-2, -1, 0, 1, 2)], axis=0), axis=0)
            height = np.clip(height * 0.76 + grain * 0.16 + strata_h * 0.08, 0.0, 1.0)

            # Warm ochre iron-stained Valais schist mixed with cool blue-grey gneiss & pale quartz
            cool = np.array([0.46, 0.45, 0.42], dtype=np.float32)
            warm = np.array([0.62, 0.51, 0.38], dtype=np.float32)
            pale = np.array([0.70, 0.66, 0.58], dtype=np.float32)
            base = cool[None, None, :] * (1.0 - stone_warm[:, :, None]) + warm[None, None, :] * stone_warm[:, :, None]
            pale_mix = np.clip((stone_tone - 0.68) * 2.2, 0.0, 0.65)[:, :, None]
            base = base * (1.0 - pale_mix) + pale[None, None, :] * pale_mix
            shade = (0.58 + 0.52 * stone_tone)[:, :, None] * (0.78 + 0.36 * grain[:, :, None])
            albedo = base * shade
            # Deep dark dry-stone shadow crevices (authentic pierres sèches!)
            crevice = mortar_mask[:, :, None]
            albedo = albedo * (1.0 - 0.76 * crevice) + np.array([0.075, 0.068, 0.056], dtype=np.float32) * (0.76 * crevice)
            # Subtle golden-olive alpine lichen patches
            lichen_n = _tileable_fbm(res, [(6, 0.6), (16, 0.4)], seed + 4)
            lichen = np.clip((lichen_n - 0.73) * 5.0, 0.0, 0.45) * (1.0 - mortar_mask)
            albedo = albedo * (1.0 - lichen[:, :, None]) + np.array([0.48, 0.50, 0.28], dtype=np.float32) * lichen[:, :, None]

            alb_u8 = np.clip(albedo * 255.0 + 0.5, 0, 255).astype(np.uint8)
            nrm_u8 = _height_to_normal(height, strength=9.5)
            return {
                "albedo": _save_jpeg_via_blender(tex_dir, f"schist_{seed}_alb", alb_u8, quality=q_alb),
                "normal": _save_jpeg_via_blender(tex_dir, f"schist_{seed}_nrm", nrm_u8, quality=q_nrm),
            }

        tex["schist"] = make_schist(384, seed=101, q_alb=80, q_nrm=76)

        # 2) Sun-darkened Valais larch log timber (horizontal beams, 384x384)
        def make_larch(res: int, seed: int) -> dict[str, pathlib.Path]:
            rng = np.random.default_rng(seed)
            n_logs = 8
            yy = np.arange(res, dtype=np.float32)[:, None] / res
            xx = np.arange(res, dtype=np.float32)[None, :] / res
            pos = yy * n_logs
            lid = np.floor(pos).astype(np.int32) % n_logs
            in_l = pos - np.floor(pos)
            # Horizontal fiber stretch
            g_raw = _tileable_fbm(res, [(8, 0.35), (16, 0.35), (32, 0.20), (64, 0.10)], seed + 1)
            rings = 0.5 + 0.5 * np.sin((yy * 145.0 + g_raw * 6.5) * 2.0 * math.pi * 0.35)
            streak = _tileable_fbm(res, [(4, 0.5), (12, 0.3), (24, 0.2)], seed + 2)
            # Inter-log shadow seam
            dl = np.minimum(in_l, 1.0 - in_l)
            seam = np.clip(dl / 0.09, 0.0, 1.0)
            seam_c = np.power(seam, 0.55)
            tone_lut = rng.uniform(0.72, 1.24, size=n_logs).astype(np.float32)
            # Authentic Valais sun-burned larch: rich weathered dark chestnut / amber-brown
            c_dark = np.array([0.145, 0.088, 0.052], dtype=np.float32)
            c_warm = np.array([0.335, 0.200, 0.112], dtype=np.float32)
            blend = np.clip(rings * 0.55 + streak * 0.45, 0.0, 1.0)
            albedo = (c_dark * (1.0 - blend[:, :, None]) + c_warm * blend[:, :, None]) * tone_lut[lid][:, :, None]
            # Slight silvering on upper half of logs (alpine UV exposure)
            silver = np.clip((streak - 0.55) * 1.4, 0.0, 0.35) * (in_l > 0.35)
            albedo = albedo * (1.0 - silver[:, :, None]) + np.array([0.34, 0.30, 0.26], dtype=np.float32) * silver[:, :, None]
            albedo *= (0.28 + 0.72 * seam_c[:, :, None])
            height = np.clip(seam_c * 0.72 + rings * 0.16 + g_raw * 0.12, 0.0, 1.0)
            return {
                "albedo": _save_jpeg_via_blender(tex_dir, "larch_alb", np.clip(albedo * 255, 0, 255).astype(np.uint8), quality=78),
                "normal": _save_jpeg_via_blender(tex_dir, "larch_nrm", _height_to_normal(height, 6.2), quality=74),
            }

        tex["larch"] = make_larch(384, seed=202)

        # 3) Valais lauze stone-slate roof (overlapping charcoal schist slabs, 384x384)
        def make_lauze(res: int, seed: int) -> dict[str, pathlib.Path]:
            rng = np.random.default_rng(seed)
            n_rows = 10
            yy = np.arange(res, dtype=np.float32)[:, None] / res
            xx = np.arange(res, dtype=np.float32)[None, :] / res
            rpos = yy * n_rows
            rid = np.floor(rpos).astype(np.int32) % n_rows
            in_r = rpos - np.floor(rpos)
            height = np.zeros((res, res), dtype=np.float32)
            tone = np.zeros((res, res), dtype=np.float32)
            moss = np.zeros((res, res), dtype=np.float32)
            edge_ao = np.ones((res, res), dtype=np.float32)
            for r in range(n_rows):
                m = np.broadcast_to(rid == r, (res, res))
                ns = int(rng.integers(5, 8))
                offs = float(rng.random())
                xs = (xx + offs) % 1.0 * ns
                sid = np.floor(xs).astype(np.int32) % ns
                in_s = xs - np.floor(xs)
                t_lut = rng.uniform(0.66, 1.25, size=ns).astype(np.float32)
                m_lut = rng.uniform(0.0, 1.0, size=ns).astype(np.float32)
                # Shingle overlap ramp: top is tucked under previous row, bottom drops off sharply
                h_slab = 0.25 + 0.75 * in_r
                side_gap = np.clip(np.minimum(in_s, 1.0 - in_s) / 0.055, 0.0, 1.0)
                lip = np.clip((1.0 - in_r) / 0.08, 0.0, 1.0)
                height[m] = np.broadcast_to(h_slab * side_gap * (0.4 + 0.6 * lip), (res, res))[m]
                tone[m] = np.broadcast_to(t_lut[sid], (res, res))[m]
                moss[m] = np.broadcast_to(m_lut[sid] * np.clip(1.0 - in_r * 2.2, 0.0, 1.0), (res, res))[m]
                edge_ao[m] = np.broadcast_to(0.45 + 0.55 * side_gap * (0.45 + 0.55 * np.clip(in_r / 0.14, 0.0, 1.0)), (res, res))[m]
            grain = _tileable_fbm(res, [(8, 0.4), (16, 0.35), (32, 0.25)], seed + 1)
            base_slate = np.array([0.23, 0.24, 0.265], dtype=np.float32)
            albedo = base_slate[None, None, :] * tone[:, :, None] * (0.76 + 0.42 * grain[:, :, None]) * edge_ao[:, :, None]
            # Warm rust/lichen accents on lauze slate
            lichen = np.clip((moss - 0.42) * 1.4, 0.0, 0.42)
            albedo = albedo * (1.0 - lichen[:, :, None]) + np.array([0.34, 0.36, 0.22], dtype=np.float32) * lichen[:, :, None]
            height = np.clip(height * 0.85 + grain * 0.15, 0.0, 1.0)
            return {
                "albedo": _save_jpeg_via_blender(tex_dir, "lauze_alb", np.clip(albedo * 255, 0, 255).astype(np.uint8), quality=78),
                "normal": _save_jpeg_via_blender(tex_dir, "lauze_nrm", _height_to_normal(height, 8.2), quality=74),
            }

        tex["lauze"] = make_lauze(384, seed=303)

        # 4) Toasted Valais oak staves (barrels, 256x256)
        def make_oak(res: int, seed: int) -> dict[str, pathlib.Path]:
            rng = np.random.default_rng(seed)
            n_staves = 16
            xx = np.arange(res, dtype=np.float32)[None, :] / res
            yy = np.arange(res, dtype=np.float32)[:, None] / res
            sp = xx * n_staves
            sid = np.floor(sp).astype(np.int32) % n_staves
            in_s = sp - np.floor(sp)
            g = _tileable_fbm(res, [(8, 0.4), (16, 0.35), (32, 0.25)], seed + 1)
            grain = 0.5 + 0.5 * np.sin((xx * 95.0 + g * 5.0) * 2.0 * math.pi * 0.3)
            seam = np.clip(np.minimum(in_s, 1.0 - in_s) / 0.06, 0.0, 1.0)
            lut = rng.uniform(0.76, 1.18, size=n_staves).astype(np.float32)
            c0 = np.array([0.28, 0.155, 0.075], dtype=np.float32)
            c1 = np.array([0.52, 0.32, 0.16], dtype=np.float32)
            albedo = (c0 * (1.0 - grain[:, :, None]) + c1 * grain[:, :, None]) * lut[sid][:, :, None]
            albedo *= (0.35 + 0.65 * seam[:, :, None])
            # Faint wine-stain tint around center
            stain = np.exp(-((yy - 0.5) / 0.28) ** 2) * 0.16
            albedo = albedo * (1.0 - stain[:, :, None]) + np.array([0.32, 0.08, 0.09], dtype=np.float32) * stain[:, :, None]
            return {
                "albedo": _save_jpeg_via_blender(tex_dir, "oak_alb", np.clip(albedo * 255, 0, 255).astype(np.uint8), quality=78),
                "normal": _save_jpeg_via_blender(tex_dir, "oak_nrm", _height_to_normal(seam * 0.7 + grain * 0.3, 4.8), quality=74),
            }

        tex["oak"] = make_oak(256, seed=404)

        # 5) Aged pine harvest crate wood (256x256)
        def make_pine(res: int, seed: int) -> dict[str, pathlib.Path]:
            g = _tileable_fbm(res, [(6, 0.45), (16, 0.35), (32, 0.20)], seed + 1)
            yy = np.arange(res, dtype=np.float32)[:, None] / res
            rings = 0.5 + 0.5 * np.sin((yy * 52.0 + g * 4.5) * 2.0 * math.pi * 0.4)
            c0 = np.array([0.48, 0.34, 0.19], dtype=np.float32)
            c1 = np.array([0.74, 0.56, 0.33], dtype=np.float32)
            albedo = c0 * (1.0 - rings[:, :, None]) + c1 * rings[:, :, None]
            albedo *= (0.85 + 0.25 * g[:, :, None])
            return {
                "albedo": _save_jpeg_via_blender(tex_dir, "pine_alb", np.clip(albedo * 255, 0, 255).astype(np.uint8), quality=78),
            }

        tex["pine"] = make_pine(256, seed=505)

        # 6) Vineyard bark (gnarled grapevine trunks, 256x256)
        def make_bark(res: int, seed: int) -> dict[str, pathlib.Path]:
            g = _tileable_fbm(res, [(8, 0.35), (16, 0.35), (32, 0.30)], seed + 1)
            xx = np.arange(res, dtype=np.float32)[None, :] / res
            furrow = np.abs(np.sin((xx * 18.0 + g * 2.8) * math.pi))
            c0 = np.array([0.16, 0.12, 0.085], dtype=np.float32)
            c1 = np.array([0.38, 0.31, 0.24], dtype=np.float32)
            albedo = c0 * (1.0 - furrow[:, :, None]) + c1 * furrow[:, :, None]
            return {
                "albedo": _save_jpeg_via_blender(tex_dir, "bark_alb", np.clip(albedo * 255, 0, 255).astype(np.uint8), quality=76),
                "normal": _save_jpeg_via_blender(tex_dir, "bark_nrm", _height_to_normal(furrow * 0.75 + g * 0.25, 6.5), quality=72),
            }

        tex["bark"] = make_bark(256, seed=606)

        # 7) Stony tilled Valais vineyard earth (256x256)
        def make_soil(res: int, seed: int) -> dict[str, pathlib.Path]:
            g1 = _tileable_fbm(res, [(4, 0.4), (12, 0.35), (28, 0.25)], seed + 1)
            g2 = _tileable_fbm(res, [(16, 0.4), (32, 0.35), (64, 0.25)], seed + 2)
            pebbles = np.clip((g2 - 0.66) * 4.5, 0.0, 1.0)
            c_earth = np.array([0.31, 0.23, 0.155], dtype=np.float32) * (0.72 + 0.56 * g1[:, :, None])
            c_peb = np.array([0.58, 0.54, 0.47], dtype=np.float32)
            albedo = c_earth * (1.0 - 0.68 * pebbles[:, :, None]) + c_peb * (0.68 * pebbles[:, :, None])
            return {
                "albedo": _save_jpeg_via_blender(tex_dir, "soil_alb", np.clip(albedo * 255, 0, 255).astype(np.uint8), quality=76),
                "normal": _save_jpeg_via_blender(tex_dir, "soil_nrm", _height_to_normal(g1 * 0.5 + pebbles * 0.5, 5.5), quality=72),
            }

        tex["soil"] = make_soil(256, seed=707)

        # 8) Botanical serrated grapevine leaf cluster RGBA PNG (384x384 — crisp alpha cutout!)
        def make_vine_leaves(res: int, seed: int) -> dict[str, pathlib.Path]:
            rng = np.random.default_rng(seed)
            canvas = np.zeros((res, res, 4), dtype=np.float32)
            yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)
            # Draw woody trailing twigs first
            twigs = [
                (0.18, 0.88, 0.50, 0.48),
                (0.82, 0.82, 0.50, 0.48),
                (0.50, 0.94, 0.50, 0.18),
                (0.50, 0.52, 0.22, 0.26),
                (0.50, 0.50, 0.78, 0.28),
            ]
            for x0, y0, x1, y1 in twigs:
                ax, ay = x0 * res, y0 * res
                bx, by = x1 * res, y1 * res
                vx, vy = bx - ax, by - ay
                vlen2 = max(vx * vx + vy * vy, 1e-4)
                t = np.clip(((xx - ax) * vx + (yy - ay) * vy) / vlen2, 0.0, 1.0)
                dist = np.hypot(xx - (ax + t * vx), yy - (ay + t * vy))
                m = dist < 3.4
                canvas[m, :3] = [0.28, 0.19, 0.11]
                canvas[m, 3] = 1.0

            # Draw 11 overlapping lobed Vitis vinifera leaves (varied Valais sunlit green -> golden amber!)
            leaves = [
                # cx, cy, radius, angle_rad, color_rgb
                (0.28, 0.70, 0.19, -0.8, (0.19, 0.34, 0.10)),
                (0.72, 0.68, 0.19,  0.7, (0.16, 0.31, 0.09)),
                (0.50, 0.74, 0.20,  0.05, (0.14, 0.28, 0.08)),
                (0.21, 0.46, 0.19, -1.2, (0.24, 0.41, 0.12)),
                (0.79, 0.45, 0.19,  1.15, (0.27, 0.43, 0.13)),
                (0.39, 0.52, 0.21, -0.35, (0.21, 0.39, 0.11)),
                (0.62, 0.51, 0.21,  0.40, (0.25, 0.44, 0.12)),
                (0.31, 0.26, 0.17, -0.55, (0.34, 0.49, 0.14)),
                (0.69, 0.25, 0.17,  0.50, (0.38, 0.52, 0.15)),
                (0.50, 0.29, 0.20,  0.02, (0.32, 0.50, 0.14)),
                (0.50, 0.16, 0.14,  0.12, (0.48, 0.54, 0.16)),  # warm sun-kissed Valais top shoot
            ]
            for cx, cy, rad, ang, col in leaves:
                px = (xx / res - cx)
                py = (yy / res - cy)
                ca, sa = math.cos(ang), math.sin(ang)
                lx = px * ca + py * sa
                ly = -px * sa + py * ca
                # Flip so stem base is at bottom (+ly), tip points upward (-ly)
                r = np.hypot(lx, ly)
                theta = np.arctan2(lx, -ly)  # 0 at tip, +-pi at stem notch
                # Authentic 5-lobed serrated grapevine silhouette
                lobe = (
                    0.74
                    + 0.24 * np.cos(theta * 3.0)
                    + 0.13 * np.cos(theta * 5.0)
                    + 0.045 * np.cos(theta * 21.0)  # fine serration teeth
                )
                # Deep stem sinus notch at bottom (|theta| near pi)
                notch = 1.0 - 0.58 * np.exp(-((np.pi - np.abs(theta)) / 0.36) ** 2)
                edge_r = rad * lobe * notch
                inside = r < edge_r
                if not np.any(inside):
                    continue
                # Radiating palmate veins + warm edge highlight
                rn = np.clip(r / np.maximum(edge_r, 1e-4), 0.0, 1.0)
                vein = (
                    np.exp(-((np.sin(theta * 2.5)) / 0.075) ** 2) * (1.0 - rn * 0.7) * (np.abs(theta) < 2.2)
                )
                vein += np.exp(-(np.abs(theta) / 0.065) ** 2) * (1.0 - rn * 0.65)
                vein = np.clip(vein, 0.0, 1.0)
                leaf_c = np.zeros((res, res, 3), dtype=np.float32)
                base_c = np.array(col, dtype=np.float32)
                # Slight natural rust/golden sun-blush on leaf margins
                edge_warm = np.clip((rn - 0.72) * 3.0, 0.0, 1.0) * rng.uniform(0.15, 0.55)
                leaf_c = (
                    base_c[None, None, :] * (0.76 + 0.36 * rn[:, :, None])
                    + np.array([0.16, 0.18, 0.04], dtype=np.float32) * vein[:, :, None]
                    + np.array([0.22, 0.14, 0.02], dtype=np.float32) * edge_warm[:, :, None]
                )
                canvas[inside, :3] = np.clip(leaf_c[inside], 0.0, 1.0)
                canvas[inside, 3] = 1.0

            out_png = tex_dir / "vine_leaves_rgba.png"
            write_png_u8(out_png, np.clip(canvas * 255.0 + 0.5, 0, 255).astype(np.uint8))
            return {"albedo": out_png}

        tex["vine_leaves"] = make_vine_leaves(384, seed=808)

        # 9) Crisp painted Valais CLAVAU vineyard sign (512x256 PNG)
        def make_clavau_sign() -> dict[str, pathlib.Path]:
            w, h = 512, 256
            img = np.zeros((h, w, 4), dtype=np.uint8)
            # Warm cream enamel background
            img[:, :] = [238, 229, 206, 255]
            # Subtle brushed weathering grain
            rng = np.random.default_rng(909)
            noise = rng.integers(-6, 7, size=(h, w, 1), dtype=np.int16)
            img[:, :, :3] = np.clip(img[:, :, :3].astype(np.int16) + noise, 0, 255).astype(np.uint8)

            # Deep Valais burgundy outer border & thin double inner rule
            burg = [118, 22, 30, 255]
            img[:14, :] = burg; img[-14:, :] = burg; img[:, :14] = burg; img[:, -14:] = burg
            img[22:26, 22:-22] = burg; img[-26:-22, 22:-22] = burg
            img[22:-22, 22:26] = burg; img[22:-22, -26:-22] = burg

            # Left Valais coat-of-arms heraldic shield bar (half white, half red, 13 stars)
            sx0, sx1, sy0, sy1 = 40, 96, 44, 162
            mid_x = (sx0 + sx1) // 2
            img[sy0:sy1, sx0:mid_x] = [245, 243, 238, 255]
            img[sy0:sy1, mid_x:sx1] = [188, 26, 30, 255]
            img[sy0 - 2:sy0 + 2, sx0 - 2:sx1 + 2] = [48, 36, 30, 255]
            img[sy1 - 2:sy1 + 2, sx0 - 2:sx1 + 2] = [48, 36, 30, 255]
            img[sy0:sy1, sx0 - 2:sx0 + 2] = [48, 36, 30, 255]
            img[sy0:sy1, sx1 - 2:sx1 + 2] = [48, 36, 30, 255]
            # 13 small heraldic stars (4 left red, 4 right white, 5 center split)
            for k in range(4):
                ry = sy0 + 22 + k * 26
                img[ry - 4:ry + 4, sx0 + 10:sx0 + 18] = [188, 26, 30, 255]
                img[ry - 4:ry + 4, sx1 - 18:sx1 - 10] = [245, 243, 238, 255]
            for k in range(5):
                ry = sy0 + 14 + k * 23
                img[ry - 4:ry + 4, mid_x - 4:mid_x] = [188, 26, 30, 255]
                img[ry - 4:ry + 4, mid_x:mid_x + 4] = [245, 243, 238, 255]

            # Draw grape bunch icon on right side (shifted cleanly clear of "CLAVAU")
            gx, gy = 452, 92
            for row_idx, cnt in enumerate([3, 4, 3, 2, 1]):
                for c in range(cnt):
                    cx = gx + (c - (cnt - 1) * 0.5) * 11
                    cy = gy - 18 + row_idx * 10
                    yy, xx = np.ogrid[max(0, int(cy - 6)):min(h, int(cy + 7)), max(0, int(cx - 6)):min(w, int(cx + 7))]
                    m = (xx - cx) ** 2 + (yy - cy) ** 2 <= 24
                    patch = img[max(0, int(cy - 6)):min(h, int(cy + 7)), max(0, int(cx - 6)):min(w, int(cx + 7))]
                    patch[m] = [78, 24, 62, 255]
            img[gy - 34:gy - 20, gx - 2:gx + 3] = [82, 54, 30, 255]
            img[gy - 32:gy - 24, gx + 3:gx + 15] = [56, 108, 42, 255]

            def draw_text(text: str, cx: int, cy: int, scale: int, col: list[int]) -> None:
                s = text.upper()
                adv = 6 * scale
                tw = len(s) * adv - scale
                ox = cx - tw // 2
                oy = cy - (7 * scale) // 2
                for ch in s:
                    glyph = FONT_5X7.get(ch, FONT_5X7[" "])
                    for gy_i, row in enumerate(glyph):
                        for gx_i, c in enumerate(row):
                            if c == "#":
                                x0, y0 = ox + gx_i * scale, oy + gy_i * scale
                                img[max(0, y0):min(h, y0 + scale), max(0, x0):min(w, x0 + scale)] = col
                    ox += adv

            draw_text("CLAVAU", 262, 92, 8, [42, 24, 20, 255])
            img[142:146, 122:406] = [148, 32, 36, 255]
            draw_text("VIGNOBLES DE SION", 264, 174, 3, [98, 28, 30, 255])
            draw_text("VALAIS • ALT 545M", 264, 208, 2, [76, 62, 48, 255])

            out_png = tex_dir / "clavau_sign.png"
            write_png_u8(out_png, img)
            return {"albedo": out_png}

        tex["sign"] = make_clavau_sign()
        return tex

    # -----------------------------------------------------------------------
    # Material factory (creates Principled BSDF mapped cleanly to glTF 2.0)
    # -----------------------------------------------------------------------

    def make_tex_material(
        name: str,
        tex_paths: dict[str, pathlib.Path] | None = None,
        base_color: tuple[float, float, float, float] = (1.0, 1.0, 1.0, 1.0),
        metallic: float = 0.0,
        roughness: float = 0.85,
        normal_scale: float = 1.0,
        alpha_mask: bool = False,
        double_sided: bool = False,
    ):
        mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        mat.use_backface_culling = not double_sided
        nt = mat.node_tree
        nt.nodes.clear()
        out = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        bsdf.inputs["Base Color"].default_value = base_color
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])

        if tex_paths:
            if "albedo" in tex_paths:
                img = bpy.data.images.load(str(tex_paths["albedo"]), check_existing=True)
                img.colorspace_settings.name = "sRGB"
                img.pack()
                ti = nt.nodes.new("ShaderNodeTexImage")
                ti.image = img
                nt.links.new(ti.outputs["Color"], bsdf.inputs["Base Color"])
                if alpha_mask:
                    nt.links.new(ti.outputs["Alpha"], bsdf.inputs["Alpha"])
                    if hasattr(mat, "blend_method"):
                        mat.blend_method = "CLIP"
                    if hasattr(mat, "alpha_threshold"):
                        mat.alpha_threshold = 0.45
                    # Ensure glTF exporter writes alphaMode: "MASK"
                    mat.surface_render_method = "DITHERED"
            if "normal" in tex_paths:
                img = bpy.data.images.load(str(tex_paths["normal"]), check_existing=True)
                img.colorspace_settings.name = "Non-Color"
                img.pack()
                ti = nt.nodes.new("ShaderNodeTexImage")
                ti.image = img
                nm = nt.nodes.new("ShaderNodeNormalMap")
                nm.inputs["Strength"].default_value = normal_scale
                nt.links.new(ti.outputs["Color"], nm.inputs["Color"])
                nt.links.new(nm.outputs["Normal"], bsdf.inputs["Normal"])
        return mat

    # -----------------------------------------------------------------------
    # Geometry helpers (Blender coords: +X right, -Y front/downhill, +Z up)
    # -----------------------------------------------------------------------

    def clear_scene() -> None:
        bpy.ops.wm.read_factory_settings(use_empty=True)

    def create_mesh_obj(name: str, bm, mat, smooth: bool = False):
        mesh = bpy.data.meshes.new(name)
        bm.normal_update()
        bm.to_mesh(mesh)
        bm.free()
        if smooth:
            mesh.polygons.foreach_set("use_smooth", [True] * len(mesh.polygons))
        obj = bpy.data.objects.new(name, mesh)
        obj.data.materials.append(mat)
        bpy.context.collection.objects.link(obj)
        return obj

    def box_project_uvs(bm, scale: float = 0.5) -> None:
        # Must update normals BEFORE choosing dominant projection axis!
        bm.normal_update()
        uv_layer = bm.loops.layers.uv.verify()
        for f in bm.faces:
            n = f.normal
            ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
            for loop in f.loops:
                co = loop.vert.co
                if az >= ax and az >= ay:
                    loop[uv_layer].uv = (co.x * scale, co.y * scale)
                elif ax >= ay:
                    loop[uv_layer].uv = (co.y * scale, co.z * scale)
                else:
                    loop[uv_layer].uv = (co.x * scale, co.z * scale)

    def add_box(bm, x0: float, x1: float, y0: float, y1: float, z0: float, z1: float,
                sub_x: int = 1, jitter: float = 0.0, rng: random.Random | None = None) -> None:
        """Axis-aligned box helper (prevents accidental y_top/x parameter swaps)."""
        add_battered_box(bm, x0, x1, y0, y1, y0, y1, z0, z1, sub_x=sub_x, jitter=jitter, rng=rng)

    def add_battered_box(
        bm,
        x0: float, x1: float,
        y0_bot: float, y1_bot: float,
        y0_top: float, y1_top: float,
        z0: float, z1: float,
        sub_x: int = 1,
        jitter: float = 0.0,
        rng: random.Random | None = None,
    ) -> None:
        """Add subdivided battered wall/block slab (front=-Y facing downhill)."""
        xs = [x0 + (x1 - x0) * i / sub_x for i in range(sub_x + 1)]
        rings = []
        for iz, z in enumerate((z0, z1)):
            t = iz
            yf = y0_bot + (y0_top - y0_bot) * t
            yb = y1_bot + (y1_top - y1_bot) * t
            front_v = []
            back_v = []
            for ix, x in enumerate(xs):
                dy = rng.uniform(-jitter, jitter) if (rng and 0 < ix < sub_x) else 0.0
                front_v.append(bm.verts.new((x, yf + dy, z)))
                back_v.append(bm.verts.new((x, yb, z)))
            rings.append((front_v, back_v))
        (bf, bb), (tf, tb) = rings
        for i in range(sub_x):
            # Front (-Y), Back (+Y), Top (+Z), Bottom (-Z)
            bm.faces.new((bf[i], bf[i + 1], tf[i + 1], tf[i]))
            bm.faces.new((bb[i + 1], bb[i], tb[i], tb[i + 1]))
            bm.faces.new((tf[i], tf[i + 1], tb[i + 1], tb[i]))
            bm.faces.new((bb[i], bb[i + 1], bf[i + 1], bf[i]))
        bm.faces.new((bb[0], bf[0], tf[0], tb[0]))
        bm.faces.new((bf[-1], bb[-1], tb[-1], tf[-1]))

    def add_cylinder(
        bm,
        p0: Vector,
        p1: Vector,
        r0: float,
        r1: float,
        segs: int = 8,
        cap: bool = True,
    ) -> None:
        axis = p1 - p0
        length = axis.length
        if length < 1e-5:
            return
        z_dir = axis / length
        ref = Vector((0, 0, 1)) if abs(z_dir.z) < 0.9 else Vector((1, 0, 0))
        x_dir = ref.cross(z_dir).normalized()
        y_dir = z_dir.cross(x_dir).normalized()
        ring0 = []
        ring1 = []
        for s in range(segs):
            a = 2.0 * math.pi * s / segs
            ca, sa = math.cos(a), math.sin(a)
            radial = x_dir * ca + y_dir * sa
            ring0.append(bm.verts.new(p0 + radial * r0))
            ring1.append(bm.verts.new(p1 + radial * r1))
        for s in range(segs):
            sn = (s + 1) % segs
            bm.faces.new((ring0[s], ring0[sn], ring1[sn], ring1[s]))
        if cap:
            bm.faces.new(list(reversed(ring0)))
            bm.faces.new(ring1)

    def add_tube(bm, pts: list[Vector], radii: list[float], segs: int = 6) -> None:
        """Sweep organic tapered grapevine trunk / cane along polyline."""
        rings = []
        for i, p in enumerate(pts):
            if i == 0:
                t = (pts[1] - pts[0]).normalized()
            elif i == len(pts) - 1:
                t = (pts[-1] - pts[-2]).normalized()
            else:
                t = (pts[i + 1] - pts[i - 1]).normalized()
            ref = Vector((0, 1, 0)) if abs(t.y) < 0.85 else Vector((1, 0, 0))
            xd = ref.cross(t).normalized()
            yd = t.cross(xd).normalized()
            r = radii[i]
            ring = [bm.verts.new(p + (xd * math.cos(2 * math.pi * s / segs) + yd * math.sin(2 * math.pi * s / segs)) * r) for s in range(segs)]
            rings.append(ring)
        for i in range(len(rings) - 1):
            r0, r1 = rings[i], rings[i + 1]
            for s in range(segs):
                sn = (s + 1) % segs
                bm.faces.new((r0[s], r0[sn], r1[sn], r1[s]))
        bm.faces.new(list(reversed(rings[0])))
        bm.faces.new(rings[-1])

    def add_grape_cluster(bm, center: Vector, scale: float, rng: random.Random) -> None:
        """Compact stylized hanging Valais grape cluster (7-9 faceted drupes)."""
        offsets = [
            (0.0, 0.0, -0.02),
            (-0.025, 0.015, -0.045), (0.025, 0.012, -0.048), (0.0, -0.026, -0.046),
            (-0.020, -0.018, -0.075), (0.022, -0.014, -0.078), (0.0, 0.022, -0.080),
            (0.0, 0.0, -0.105),
        ]
        for ox, oy, oz in offsets:
            m = Matrix.Translation(center + Vector((ox, oy, oz)) * scale)
            bmesh.ops.create_icosphere(bm, subdivisions=1, radius=0.024 * scale * rng.uniform(0.88, 1.12), matrix=m)

    def add_leaf_card(bm, uv_layer, center: Vector, rot_euler: Euler, width: float, height: float, fold: float = 0.07) -> None:
        """Add V-folded curved botanical leaf cluster card (non-flat silhouette!)."""
        m = Matrix.Translation(center) @ rot_euler.to_matrix().to_4x4()
        hw = width * 0.5
        hh = height * 0.5
        # 3x2 grid gently arched & V-cupped
        grid = []
        for iz, v in enumerate((0.0, 0.5, 1.0)):
            row = []
            z = (v - 0.5) * height
            arch = -math.sin(v * math.pi) * fold * 0.65
            for ix, u in enumerate((0.0, 0.5, 1.0)):
                x = (u - 0.5) * width
                cup = abs(u - 0.5) * 2.0 * fold
                p = m @ Vector((x, arch + cup, z))
                row.append((bm.verts.new(p), u, v))
            grid.append(row)
        for iz in range(2):
            for ix in range(2):
                v00, u00, w00 = grid[iz][ix]
                v10, u10, w10 = grid[iz][ix + 1]
                v11, u11, w11 = grid[iz + 1][ix + 1]
                v01, u01, w01 = grid[iz + 1][ix]
                f = bm.faces.new((v00, v10, v11, v01))
                for loop, uv in zip(f.loops, ((u00, w00), (u10, w10), (u11, w11), (u01, w01))):
                    loop[uv_layer].uv = uv

    def export_glb(path: pathlib.Path) -> None:
        bpy.ops.export_scene.gltf(
            filepath=str(path),
            export_format="GLB",
            export_yup=True,
            export_apply=True,
            export_texcoords=True,
            export_normals=True,
            export_materials="EXPORT",
            export_image_format="AUTO",
        )
        # Verify glTF JSON enforces no Draco/meshopt/KTX2
        raw = path.read_bytes()
        jlen, _ = struct.unpack_from("<II", raw, 12)
        gltf = json.loads(raw[20:20 + jlen].decode("utf-8"))
        exts = set(gltf.get("extensionsUsed", []))
        forbidden = exts & {"KHR_draco_mesh_compression", "EXT_meshopt_compression", "KHR_texture_basisu"}
        if forbidden:
            raise RuntimeError(f"{path.name} uses forbidden glTF extensions: {forbidden}")
        # Patch doubleSided: false on opaque non-foliage materials if desired; keep true on alpha mask leaves
        mats = gltf.get("materials", [])
        changed = False
        for m in mats:
            if m.get("alphaMode") == "MASK":
                if not m.get("doubleSided", False):
                    m["doubleSided"] = True
                    changed = True
            else:
                if "doubleSided" not in m:
                    m["doubleSided"] = False
                    changed = True
        if changed:
            new_j = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
            pad = (-len(new_j)) % 4
            new_j += b" " * pad
            bin_off = 20 + jlen
            bin_chunk = raw[bin_off:]
            total = 12 + 8 + len(new_j) + len(bin_chunk)
            out_bytes = (
                struct.pack("<III", 0x46546C67, 2, total)
                + struct.pack("<II", len(new_j), 0x4E4F534A)
                + new_j
                + bin_chunk
            )
            path.write_bytes(out_bytes)

    # -----------------------------------------------------------------------
    # 1 & 2) Valais Dry-Stone Retaining Walls (6m & 10m, buried -1.8m/-2.0m!)
    # -----------------------------------------------------------------------

    def build_dry_stone_wall(tex, out_path: pathlib.Path, length: float, height: float, skirt: float, pilaster_xs: list[float], seed: int) -> None:
        clear_scene()
        rng = random.Random(seed)
        mat_stone = make_tex_material("clavau_schist_wall", tex["schist"], roughness=0.92, normal_scale=1.18)
        mat_cope = make_tex_material("clavau_schist_coping", tex["schist"], base_color=(0.86, 0.85, 0.82, 1.0), roughness=0.88, normal_scale=0.95)
        mat_soil = make_tex_material("clavau_terrace_soil", tex["soil"], roughness=0.96, normal_scale=0.85)

        hl = length * 0.5
        bm_wall = bmesh.new()
        # Main battered dry-stone body (front face -Y slopes backward by 0.13*height)
        batter = 0.13 * (height + skirt)
        add_battered_box(
            bm_wall,
            -hl, hl,
            -0.55, 0.55,
            -0.55 + batter, 0.55,
            -skirt, height - 0.11,
            sub_x=max(6, int(length * 1.4)),
            jitter=0.045,
            rng=rng,
        )
        # End return wing buttresses slightly proud so walls terminate cleanly into hillsides
        for sx in (-1.0, 1.0):
            ex0 = sx * (hl - 0.45) if sx > 0 else -hl - 0.08
            ex1 = hl + 0.08 if sx > 0 else sx * (hl - 0.45)
            add_battered_box(
                bm_wall, ex0, ex1,
                -0.64, 0.92, -0.64 + batter * 0.92, 0.92,
                -skirt, height - 0.08,
            )
        # Intermediate stone pilaster buttresses on 10m wall
        for px in pilaster_xs:
            add_battered_box(
                bm_wall, px - 0.30, px + 0.30,
                -0.70, 0.52, -0.70 + batter * 0.95, 0.52,
                -skirt, height - 0.11,
            )
        # Protruding header stones ("pierres traversantes") for real grazing-light silhouette!
        n_hdr = int(length * 1.5)
        for _ in range(n_hdr):
            hx = rng.uniform(-hl + 0.45, hl - 0.45)
            hz = rng.uniform(0.25, height - 0.35)
            t = (hz + skirt) / (height + skirt)
            yf = -0.55 + batter * t
            hw = rng.uniform(0.14, 0.28)
            hh = rng.uniform(0.08, 0.14)
            add_battered_box(bm_wall, hx - hw, hx + hw, yf - rng.uniform(0.06, 0.13), yf + 0.06, yf - rng.uniform(0.05, 0.11), yf + 0.06, hz - hh, hz + hh)
        box_project_uvs(bm_wall, scale=0.42)
        create_mesh_obj("DryStoneWall", bm_wall, mat_stone)

        # Individual projecting flat schist coping slabs (*dalles de couronnement*)
        bm_cope = bmesh.new()
        x = -hl - 0.10
        while x < hl + 0.08:
            sw = min(rng.uniform(0.55, 0.95), hl + 0.12 - x)
            if sw < 0.20:
                break
            yf_top = -0.55 + batter - rng.uniform(0.08, 0.14)
            yb_top = 0.62 + rng.uniform(0.02, 0.08)
            dz = rng.uniform(-0.015, 0.022)
            thick = rng.uniform(0.11, 0.15)
            add_battered_box(
                bm_cope, x + 0.015, x + sw - 0.015,
                yf_top, yb_top, yf_top, yb_top,
                height - 0.12 + dz, height - 0.12 + dz + thick,
            )
            x += sw
        box_project_uvs(bm_cope, scale=0.55)
        create_mesh_obj("WallCopingSlabs", bm_cope, mat_cope)

        # Compact recessed backfill wedge tucked strictly inside stone end-returns
        # (never juts out the sides or back of curved hillsides!).
        bm_soil = bmesh.new()
        sx0, sx1 = -hl + 0.34, hl - 0.34
        sy_front, sy_back = 0.38, 1.05
        sz_top_f = height - 0.22
        sz_top_b = max(0.15, height - 1.15)
        sz_bot = -skirt
        v_fl_b = bm_soil.verts.new((sx0, sy_front, sz_bot))
        v_fr_b = bm_soil.verts.new((sx1, sy_front, sz_bot))
        v_bl_b = bm_soil.verts.new((sx0, sy_back, sz_bot))
        v_br_b = bm_soil.verts.new((sx1, sy_back, sz_bot))
        v_fl_t = bm_soil.verts.new((sx0, sy_front, sz_top_f))
        v_fr_t = bm_soil.verts.new((sx1, sy_front, sz_top_f))
        v_bl_t = bm_soil.verts.new((sx0, sy_back, sz_top_b))
        v_br_t = bm_soil.verts.new((sx1, sy_back, sz_top_b))
        bm_soil.faces.new((v_fl_t, v_fr_t, v_br_t, v_bl_t))  # sloped top lip plunging into hill
        bm_soil.faces.new((v_bl_b, v_br_b, v_fr_b, v_fl_b))  # bottom
        bm_soil.faces.new((v_br_b, v_bl_b, v_bl_t, v_br_t))  # back
        bm_soil.faces.new((v_fl_b, v_fr_b, v_fr_t, v_fl_t))  # front (inside wall)
        bm_soil.faces.new((v_bl_b, v_fl_b, v_fl_t, v_bl_t))  # left (tucked inside stone wing)
        bm_soil.faces.new((v_fr_b, v_br_b, v_br_t, v_fr_t))  # right (tucked inside stone wing)
        box_project_uvs(bm_soil, scale=0.45)
        create_mesh_obj("TerraceSoilLip", bm_soil, mat_soil)

        export_glb(out_path)

    # -----------------------------------------------------------------------
    # 3) Wooden Vine-Trellis Row (6m Guyot-trained Valaisan grapevines)
    # -----------------------------------------------------------------------

    def build_vine_trellis_row(tex, out_path: pathlib.Path, seed: int = 33) -> None:
        clear_scene()
        rng = random.Random(seed)
        mat_wood = make_tex_material("clavau_chestnut_stake", tex["larch"], base_color=(0.95, 0.90, 0.84, 1.0), roughness=0.90, normal_scale=0.8)
        mat_wire = make_tex_material("clavau_galv_wire", base_color=(0.48, 0.50, 0.52, 1.0), metallic=0.85, roughness=0.40)
        mat_bark = make_tex_material("clavau_vine_bark", tex["bark"], roughness=0.94, normal_scale=1.0)
        mat_soil = make_tex_material("clavau_vine_soil", tex["soil"], roughness=0.96, normal_scale=0.9)
        mat_leaf = make_tex_material("clavau_vine_leaves", tex["vine_leaves"], roughness=0.72, alpha_mask=True, double_sided=True)
        mat_grape_red = make_tex_material("clavau_pinot_grapes", base_color=(0.14, 0.04, 0.18, 1.0), roughness=0.42)
        mat_grape_gold = make_tex_material("clavau_fendant_grapes", base_color=(0.56, 0.62, 0.16, 1.0), roughness=0.44)

        # Narrow tilled dark stony soil berm along row (-1.05m buried skirt for steep slopes)
        bm_soil = bmesh.new()
        add_battered_box(bm_soil, -3.15, 3.15, -0.48, 0.48, -0.26, 0.26, -1.05, 0.11, sub_x=8, jitter=0.05, rng=rng)
        box_project_uvs(bm_soil, scale=0.45)
        create_mesh_obj("VineSoilBerm", bm_soil, mat_soil)

        # 4 cleft larch/chestnut stakes (*échalas*) driven -1.1m into slope + diagonal end braces
        bm_wood = bmesh.new()
        stake_xs = [-2.85, -0.95, 0.95, 2.85]
        for idx, sx in enumerate(stake_xs):
            lean = rng.uniform(-0.04, 0.04)
            top_x = sx + (-0.10 if idx == 0 else (0.10 if idx == 3 else lean))
            add_cylinder(bm_wood, Vector((sx, 0.0, -1.10)), Vector((top_x, lean * 0.5, 1.62)), 0.048, 0.036, segs=7)
        # Diagonal end braces + ground deadman pegs
        for side in (-1.0, 1.0):
            ax = side * 2.85
            bx = side * 3.45
            add_cylinder(bm_wood, Vector((ax, 0.0, 1.05)), Vector((bx, 0.0, -0.22)), 0.038, 0.032, segs=6)
            add_cylinder(bm_wood, Vector((bx, 0.0, -0.65)), Vector((bx + side * 0.05, 0.0, 0.24)), 0.036, 0.030, segs=6)
        box_project_uvs(bm_wood, scale=0.9)
        create_mesh_obj("TrellisStakes", bm_wood, mat_wood)

        # 4 taut galvanized training wires
        bm_wire = bmesh.new()
        for wz in (0.58, 0.92, 1.24, 1.52):
            add_cylinder(bm_wire, Vector((-2.95, 0.02, wz)), Vector((2.95, 0.02, wz)), 0.009, 0.009, segs=4)
        create_mesh_obj("TrellisWires", bm_wire, mat_wire)

        # 6 gnarled twisted grapevine trunks (*ceps*) + fruiting Guyot canes
        bm_bark = bmesh.new()
        bm_g_red = bmesh.new()
        bm_g_gold = bmesh.new()
        vine_xs = [-2.40, -1.44, -0.48, 0.48, 1.44, 2.40]
        use_gold = (seed % 2 == 1)
        for i, vx in enumerate(vine_xs):
            pts = [
                Vector((vx, rng.uniform(-0.04, 0.04), -0.05)),
                Vector((vx + rng.uniform(-0.06, 0.06), rng.uniform(-0.06, 0.06), 0.18)),
                Vector((vx + rng.uniform(-0.07, 0.07), rng.uniform(-0.05, 0.05), 0.40)),
                Vector((vx + rng.uniform(-0.03, 0.03), 0.01, 0.58)),
            ]
            add_tube(bm_bark, pts, [0.052, 0.044, 0.036, 0.028], segs=6)
            # Split horizontal fruiting canes along wire at z=0.58..0.64
            c_top = pts[-1]
            for sgn in (-1.0, 1.0):
                cane = [
                    c_top,
                    c_top + Vector((sgn * 0.22, rng.uniform(-0.04, 0.04), rng.uniform(-0.03, 0.05))),
                    c_top + Vector((sgn * 0.46, rng.uniform(-0.05, 0.05), rng.uniform(0.02, 0.08))),
                ]
                add_tube(bm_bark, cane, [0.022, 0.015, 0.010], segs=5)
                # Hanging grape bunches right beneath the fruiting canes
                g_bm = bm_g_gold if (use_gold and i % 2 == 0) else bm_g_red
                for g_off in (0.16, 0.36):
                    gp = c_top + Vector((sgn * g_off, rng.uniform(-0.14, 0.14), rng.uniform(-0.02, 0.10)))
                    add_grape_cluster(g_bm, gp, scale=rng.uniform(0.95, 1.32), rng=rng)
        box_project_uvs(bm_bark, scale=1.2)
        create_mesh_obj("VineTrunks", bm_bark, mat_bark, smooth=True)
        create_mesh_obj("GrapesPinot", bm_g_red, mat_grape_red, smooth=True)
        if len(bm_g_gold.verts) > 0:
            create_mesh_obj("GrapesFendant", bm_g_gold, mat_grape_gold, smooth=True)
        else:
            bm_g_gold.free()

        # Lush displaced botanical grapevine canopy (36 overlapping V-folded alpha-masked cards!)
        bm_leaf = bmesh.new()
        uv_layer = bm_leaf.loops.layers.uv.verify()
        for vx in vine_xs:
            # Build lush multi-angle canopy around each vine (facing both sides & slightly tilted overhead)
            for layer in range(6):
                lx = vx + rng.uniform(-0.34, 0.34)
                side = -1.0 if (layer % 2 == 0) else 1.0
                ly = side * rng.uniform(0.08, 0.25)
                lz = rng.uniform(0.72, 1.46)
                rx = rng.uniform(-0.55, 0.55)
                ry = rng.uniform(-0.42, 0.42)
                rz = (0.0 if side < 0 else math.pi) + rng.uniform(-0.68, 0.68)
                w = rng.uniform(0.68, 0.96)
                h = rng.uniform(0.62, 0.88)
                add_leaf_card(bm_leaf, uv_layer, Vector((lx, ly, lz)), Euler((rx, ry, rz), "XYZ"), w, h, fold=0.09)
        create_mesh_obj("VineCanopyLeaves", bm_leaf, mat_leaf, smooth=True)

        export_glb(out_path)

    # -----------------------------------------------------------------------
    # 4) Traditional Valais Stone-and-Larch Mazot / Vineyard Guérite Hut
    # -----------------------------------------------------------------------

    def build_mazot_guerite(tex, out_path: pathlib.Path) -> None:
        clear_scene()
        rng = random.Random(404)
        mat_stone = make_tex_material("mazot_schist_plinth", tex["schist"], roughness=0.92, normal_scale=1.15)
        mat_larch = make_tex_material("mazot_larch_logs", tex["larch"], roughness=0.88, normal_scale=1.05)
        mat_lauze = make_tex_material("mazot_lauze_roof", tex["lauze"], roughness=0.84, normal_scale=1.22)
        mat_oak = make_tex_material("mazot_oak_door", tex["oak"], base_color=(0.75, 0.66, 0.58, 1.0), roughness=0.84)
        mat_iron = make_tex_material("mazot_wrought_iron", base_color=(0.07, 0.07, 0.075, 1.0), metallic=0.82, roughness=0.48)
        mat_shutter = make_tex_material("mazot_valais_red_shutter", base_color=(0.22, 0.018, 0.022, 1.0), roughness=0.62)
        mat_glass = make_tex_material("mazot_window_dark", base_color=(0.04, 0.055, 0.075, 1.0), metallic=0.15, roughness=0.14)

        hw, hd = 1.90, 1.60  # 3.8m x 3.2m footprint
        # 1) Deep dry-stone schist plinth base (-4.2m buried hillside skirt up to z=1.55m!)
        #    Plus a battered dry-stone retaining foundation pier under the downhill (-Y) balcony
        #    so zero corner or stilt ever floats or looks perched on 34-43 deg Tourbillon slopes.
        bm_stone = bmesh.new()
        add_battered_box(bm_stone, -hw, hw, -hd, hd, -hd * 0.94, hd * 0.96, -4.2, 1.55, sub_x=4, jitter=0.03, rng=rng)
        # Solid battered Valais stone foundation terrace under front (-Y) balcony (-1.90..-0.56)
        add_battered_box(bm_stone, -hw, -0.56, -hd - 0.80, -hd + 0.12, -hd - 0.74, -hd + 0.10, -4.2, 1.56, sub_x=2, jitter=0.025, rng=rng)
        # Front stone threshold step & cellar doorway lintel + jambs (deep-skirted into slope)
        add_box(bm_stone, -0.78, 0.78, -hd - 0.56, -hd + 0.10, -4.2, 0.16)
        add_box(bm_stone, -0.62, 0.62, -hd - 0.09, -hd + 0.08, 1.24, 1.46)
        # Stone chimney stack piercing roof ridge
        add_box(bm_stone, 0.85, 1.38, 0.25, 0.78, 3.1, 4.92)
        add_box(bm_stone, 0.78, 1.45, 0.18, 0.85, 4.90, 5.04)
        # Iconic Valais mouse-guard slate discs (*palets / pierres à souris*) on corner stilts
        for sx in (-1.0, 1.0):
            for sy in (-1.0, 1.0):
                cx, cy = sx * (hw - 0.20), sy * (hd - 0.20)
                add_cylinder(bm_stone, Vector((cx, cy, 1.62)), Vector((cx, cy, 1.71)), 0.34, 0.32, segs=10)
        box_project_uvs(bm_stone, scale=0.45)
        create_mesh_obj("MazotStonePlinth", bm_stone, mat_stone)

        # 2) Sun-darkened Valais larch log cabin upper chamber + projecting notched log corner tails!
        bm_larch = bmesh.new()
        # Corner short timber stilt pedestals supporting mouse-guards
        for sx in (-1.0, 1.0):
            for sy in (-1.0, 1.0):
                cx, cy = sx * (hw - 0.20), sy * (hd - 0.20)
                add_cylinder(bm_larch, Vector((cx, cy, 1.48)), Vector((cx, cy, 1.64)), 0.14, 0.14, segs=6)
        # Main upper cabin timber core (z=1.71..3.42)
        add_box(bm_larch, -hw + 0.04, hw - 0.04, -hd + 0.04, hd - 0.04, 1.71, 3.42)
        # Projecting saddle-notched horizontal log tails at all 4 corners (unmistakable Valais mazot!)
        for iz in range(9):
            lz = 1.78 + iz * 0.185
            for sy in (-hd + 0.14, hd - 0.14):
                add_box(bm_larch, -hw - 0.26, -hw + 0.08, sy - 0.08, sy + 0.08, lz, lz + 0.15)
                add_box(bm_larch, hw - 0.08, hw + 0.26, sy - 0.08, sy + 0.08, lz, lz + 0.15)
            for sx in (-hw + 0.14, hw - 0.14):
                add_box(bm_larch, sx - 0.08, sx + 0.08, -hd - 0.26, -hd + 0.08, lz + 0.04, lz + 0.18)
                add_box(bm_larch, sx - 0.08, sx + 0.08, hd - 0.08, hd + 0.26, lz + 0.04, lz + 0.18)
        # Timber gable triangles (left & right end walls rise to ridge z=4.68)
        g_l = [bm_larch.verts.new((-hw + 0.04, -hd + 0.04, 3.40)), bm_larch.verts.new((-hw + 0.04, hd - 0.04, 3.40)), bm_larch.verts.new((-hw + 0.04, 0.0, 4.68))]
        g_r = [bm_larch.verts.new((hw - 0.04, hd - 0.04, 3.40)), bm_larch.verts.new((hw - 0.04, -hd + 0.04, 3.40)), bm_larch.verts.new((hw - 0.04, 0.0, 4.68))]
        bm_larch.faces.new(g_l); bm_larch.faces.new(g_r)
        # Solid inner gable slab depth
        add_box(bm_larch, -hw + 0.04, hw - 0.04, -0.25, 0.25, 3.40, 4.55)
        # Overhanging purlin beams under gable eaves
        for py, pz in ((-1.85, 3.42), (-0.95, 4.02), (0.0, 4.62), (0.95, 4.02), (1.85, 3.42)):
            add_box(bm_larch, -hw - 0.56, hw + 0.56, py - 0.075, py + 0.075, pz - 0.14, pz)
        # Small upper side balcony/landing rail overlooking vines on front (-Y), seated directly on stone foundation terrace
        add_box(bm_larch, -1.85, -0.65, -hd - 0.72, -hd + 0.05, 1.56, 1.71)
        for bx in (-1.75, -1.25, -0.75):
            add_cylinder(bm_larch, Vector((bx, -hd - 0.66, 1.68)), Vector((bx, -hd - 0.66, 2.52)), 0.045, 0.042, segs=6)
        add_box(bm_larch, -1.82, -0.68, -hd - 0.70, -hd - 0.60, 2.48, 2.56)
        box_project_uvs(bm_larch, scale=0.45)
        create_mesh_obj("MazotLarchCabin", bm_larch, mat_larch)

        # 3) Overhanging pitched Valais lauze stone-slate roof (thick slabs + heavy ridge cap!)
        bm_roof = bmesh.new()
        oh_x = 0.68
        oh_y = 0.72
        rx0, rx1 = -hw - oh_x, hw + oh_x
        ridge_z = 4.78
        eave_z = 3.16
        thick = 0.16
        for sgn in (-1.0, 1.0):
            # Slope plane vertices (bottom + top surface)
            p_r0 = Vector((rx0, 0.0, ridge_z))
            p_r1 = Vector((rx1, 0.0, ridge_z))
            p_e0 = Vector((rx0, sgn * (hd + oh_y), eave_z))
            p_e1 = Vector((rx1, sgn * (hd + oh_y), eave_z))
            n_up = Vector((0.0, -sgn * (ridge_z - eave_z), hd + oh_y)).normalized() * -1.0
            if n_up.z < 0:
                n_up = -n_up
            off = n_up * thick
            b0, b1, b2, b3 = bm_roof.verts.new(p_r0), bm_roof.verts.new(p_r1), bm_roof.verts.new(p_e1), bm_roof.verts.new(p_e0)
            t0, t1, t2, t3 = bm_roof.verts.new(p_r0 + off), bm_roof.verts.new(p_r1 + off), bm_roof.verts.new(p_e1 + off), bm_roof.verts.new(p_e0 + off)
            if sgn < 0:
                bm_roof.faces.new((t0, t3, t2, t1))
                bm_roof.faces.new((b0, b1, b2, b3))
                bm_roof.faces.new((b3, b2, t2, t3))
                bm_roof.faces.new((b0, t0, t1, b1))
                bm_roof.faces.new((b0, b3, t3, t0))
                bm_roof.faces.new((b1, t1, t2, b2))
            else:
                bm_roof.faces.new((t0, t1, t2, t3))
                bm_roof.faces.new((b0, b3, b2, b1))
                bm_roof.faces.new((b2, b3, t3, t2))
                bm_roof.faces.new((b1, t1, t0, b0))
                bm_roof.faces.new((b3, b0, t0, t3))
                bm_roof.faces.new((b2, t2, t1, b1))
        # Heavy stone ridge cap slabs along apex
        add_battered_box(bm_roof, rx0 - 0.04, rx1 + 0.04, -0.18, 0.18, -0.15, 0.15, ridge_z + 0.06, ridge_z + 0.28)
        box_project_uvs(bm_roof, scale=0.45)
        create_mesh_obj("MazotLauzeRoof", bm_roof, mat_lauze)

        # 4) Cellar oak plank door & wrought iron hinges
        bm_door = bmesh.new()
        add_box(bm_door, -0.48, 0.48, -hd - 0.08, -hd + 0.04, 0.14, 1.26)
        box_project_uvs(bm_door, scale=0.8)
        create_mesh_obj("MazotOakDoor", bm_door, mat_oak)

        bm_iron = bmesh.new()
        for hz in (0.42, 0.98):
            add_box(bm_iron, -0.46, 0.18, -hd - 0.11, -hd - 0.075, hz, hz + 0.055)
        add_box(bm_iron, 0.28, 0.34, -hd - 0.14, -hd - 0.075, 0.68, 0.78)
        create_mesh_obj("MazotIronHardware", bm_iron, mat_iron)

        # 5) Upper south window with authentic Valais red painted timber shutters!
        bm_glass = bmesh.new()
        add_box(bm_glass, 0.26, 1.12, -hd - 0.015, -hd + 0.06, 2.26, 3.00)
        create_mesh_obj("MazotWindowGlass", bm_glass, mat_glass)

        bm_sh = bmesh.new()
        # Window frame + flanking open shutters
        add_box(bm_sh, -0.06, 0.26, -hd - 0.06, -hd + 0.05, 2.26, 3.00)
        add_box(bm_sh, 1.12, 1.44, -hd - 0.06, -hd + 0.05, 2.26, 3.00)
        # Sill
        add_box(bm_sh, 0.18, 1.20, -hd - 0.11, -hd + 0.05, 2.18, 2.26)
        # Back window shutters on +Y
        add_box(bm_sh, -0.90, -0.58, hd - 0.05, hd + 0.06, 2.28, 2.94)
        add_box(bm_sh, 0.18, 0.50, hd - 0.05, hd + 0.06, 2.28, 2.94)
        create_mesh_obj("MazotRedShutters", bm_sh, mat_shutter)

        export_glb(out_path)

    # -----------------------------------------------------------------------
    # 5) Oak Wine Barrel Pair & Grape-Harvest Crate Stack
    # -----------------------------------------------------------------------

    def build_barrel_crate_stack(tex, out_path: pathlib.Path) -> None:
        clear_scene()
        rng = random.Random(505)
        mat_stone = make_tex_material("harvest_stone_pad", tex["schist"], roughness=0.92, normal_scale=0.9)
        mat_oak = make_tex_material("harvest_oak_barrel", tex["oak"], roughness=0.80, normal_scale=0.95)
        mat_iron = make_tex_material("harvest_iron_hoop", base_color=(0.065, 0.062, 0.065, 1.0), metallic=0.85, roughness=0.44)
        mat_pine = make_tex_material("harvest_pine_crate", tex["pine"], roughness=0.86)
        mat_g_red = make_tex_material("harvest_pinot_grapes", base_color=(0.15, 0.04, 0.19, 1.0), roughness=0.42)
        mat_g_gold = make_tex_material("harvest_fendant_grapes", base_color=(0.56, 0.62, 0.17, 1.0), roughness=0.44)

        # Low schist curb pad buried -1.10m so stack never floats on sloped landings!
        bm_pad = bmesh.new()
        add_box(bm_pad, -1.25, 1.25, -0.92, 0.92, -1.10, 0.06, sub_x=3, jitter=0.02, rng=rng)
        box_project_uvs(bm_pad, scale=0.6)
        create_mesh_obj("HarvestStonePad", bm_pad, mat_stone)

        def add_barrel(bm_w, bm_i, m: Matrix, height: float = 0.92, r_end: float = 0.28, r_mid: float = 0.34, segs: int = 16):
            rings = []
            hs = [-0.5, -0.32, -0.10, 0.10, 0.32, 0.5]
            rs = [r_end, r_mid * 0.94, r_mid, r_mid, r_mid * 0.94, r_end]
            for h_t, rad in zip(hs, rs):
                z = h_t * height
                ring = [bm_w.verts.new(m @ Vector((math.cos(2 * math.pi * s / segs) * rad, math.sin(2 * math.pi * s / segs) * rad, z))) for s in range(segs)]
                rings.append(ring)
            for k in range(len(rings) - 1):
                for s in range(segs):
                    sn = (s + 1) % segs
                    bm_w.faces.new((rings[k][s], rings[k][sn], rings[k + 1][sn], rings[k + 1][s]))
            # Recessed flat barrel heads
            bm_w.faces.new(list(reversed(rings[0])))
            bm_w.faces.new(rings[-1])
            # 4 solid hammered-iron barrel hoops (outer + inner + top/bottom rims)
            for h_t, rad in ((-0.42, r_end + 0.018), (-0.18, r_mid - 0.004), (0.18, r_mid - 0.004), (0.42, r_end + 0.018)):
                z0 = h_t * height - 0.024
                z1 = h_t * height + 0.024
                r_in = rad - 0.004
                r_out = rad + 0.016
                ro0 = [bm_i.verts.new(m @ Vector((math.cos(2 * math.pi * s / segs) * r_out, math.sin(2 * math.pi * s / segs) * r_out, z0))) for s in range(segs)]
                ro1 = [bm_i.verts.new(m @ Vector((math.cos(2 * math.pi * s / segs) * r_out, math.sin(2 * math.pi * s / segs) * r_out, z1))) for s in range(segs)]
                ri0 = [bm_i.verts.new(m @ Vector((math.cos(2 * math.pi * s / segs) * r_in, math.sin(2 * math.pi * s / segs) * r_in, z0))) for s in range(segs)]
                ri1 = [bm_i.verts.new(m @ Vector((math.cos(2 * math.pi * s / segs) * r_in, math.sin(2 * math.pi * s / segs) * r_in, z1))) for s in range(segs)]
                for s in range(segs):
                    sn = (s + 1) % segs
                    bm_i.faces.new((ro0[s], ro0[sn], ro1[sn], ro1[s]))
                    bm_i.faces.new((ri1[s], ri1[sn], ri0[sn], ri0[s]))
                    bm_i.faces.new((ro1[s], ro1[sn], ri1[sn], ri1[s]))
                    bm_i.faces.new((ri0[s], ri0[sn], ro0[sn], ro0[s]))

        bm_oak = bmesh.new()
        bm_iron = bmesh.new()
        # Barrel 1: upright barrique
        add_barrel(bm_oak, bm_iron, Matrix.Translation(Vector((-0.58, 0.22, 0.52))))
        # Barrel 2: lying horizontally on timber chocks!
        m_horiz = (
            Matrix.Translation(Vector((-0.18, -0.34, 0.44)))
            @ Euler((0.0, math.pi * 0.5, 0.32), "XYZ").to_matrix().to_4x4()
        )
        add_barrel(bm_oak, bm_iron, m_horiz, height=0.88, r_end=0.26, r_mid=0.32)
        # Cradle chocks under horizontal barrel
        bm_pine = bmesh.new()
        for cx in (-0.42, 0.04):
            add_battered_box(bm_pine, cx - 0.06, cx + 0.06, -0.68, -0.02, -0.68, -0.02, 0.06, 0.18)

        # 3 slatted wooden grape-harvest crates (*caissettes de vendange*)
        def add_crate(bm, bm_gr, center: Vector, yaw: float, fill_grapes: bool = False):
            m = Matrix.Translation(center) @ Euler((0.0, 0.0, yaw), "XYZ").to_matrix().to_4x4()
            hw, hd, hh = 0.34, 0.24, 0.18
            # Bottom panel
            res = bmesh.ops.create_cube(bm, size=1.0, matrix=m @ Matrix.Translation((0, 0, 0.02)) @ Matrix.Diagonal((hw * 2, hd * 2, 0.04, 1)))
            # Corner posts
            for sx in (-hw + 0.025, hw - 0.025):
                for sy in (-hd + 0.025, hd - 0.025):
                    bmesh.ops.create_cube(bm, size=1.0, matrix=m @ Matrix.Translation((sx, sy, hh)) @ Matrix.Diagonal((0.048, 0.048, hh * 2, 1)))
            # 2 slatted horizontal side rails per face
            for sz in (0.11, 0.27):
                for sy in (-hd + 0.015, hd - 0.015):
                    bmesh.ops.create_cube(bm, size=1.0, matrix=m @ Matrix.Translation((0, sy, sz)) @ Matrix.Diagonal((hw * 2, 0.026, 0.11, 1)))
                for sx in (-hw + 0.015, hw - 0.015):
                    bmesh.ops.create_cube(bm, size=1.0, matrix=m @ Matrix.Translation((sx, 0, sz)) @ Matrix.Diagonal((0.026, hd * 2, 0.11, 1)))
            if fill_grapes:
                for gx in (-0.18, -0.06, 0.08, 0.20):
                    for gy in (-0.09, 0.07):
                        add_grape_cluster(bm_gr, m @ Vector((gx + rng.uniform(-0.03, 0.03), gy + rng.uniform(-0.03, 0.03), 0.36)), scale=1.55, rng=rng)

        bm_g_red = bmesh.new()
        bm_g_gold = bmesh.new()
        add_crate(bm_pine, bm_g_red, Vector((0.58, 0.18, 0.06)), yaw=-0.16, fill_grapes=False)
        add_crate(bm_pine, bm_g_red, Vector((0.60, 0.20, 0.42)), yaw=0.22, fill_grapes=True)
        add_crate(bm_pine, bm_g_gold, Vector((0.64, -0.32, 0.06)), yaw=0.38, fill_grapes=True)

        box_project_uvs(bm_oak, scale=0.8)
        box_project_uvs(bm_pine, scale=1.1)
        create_mesh_obj("BarrelsOak", bm_oak, mat_oak, smooth=True)
        create_mesh_obj("BarrelsIronHoops", bm_iron, mat_iron)
        create_mesh_obj("HarvestCrates", bm_pine, mat_pine)
        create_mesh_obj("CrateGrapesRed", bm_g_red, mat_g_red, smooth=True)
        create_mesh_obj("CrateGrapesGold", bm_g_gold, mat_g_gold, smooth=True)

        export_glb(out_path)

    # -----------------------------------------------------------------------
    # 6) Stone Vineyard Boundary Stair & Gatepost with Painted CLAVAU Sign
    # -----------------------------------------------------------------------

    def build_stair_gatepost_sign(tex, out_path: pathlib.Path) -> None:
        clear_scene()
        rng = random.Random(606)
        mat_stone = make_tex_material("stair_schist_masonry", tex["schist"], roughness=0.92, normal_scale=1.15)
        mat_larch = make_tex_material("stair_larch_post", tex["larch"], roughness=0.88, normal_scale=0.9)
        mat_iron = make_tex_material("stair_wrought_iron", base_color=(0.065, 0.068, 0.074, 1.0), metallic=0.85, roughness=0.42)
        mat_sign = make_tex_material("stair_clavau_sign", tex["sign"], roughness=0.36, metallic=0.05)

        bm_stone = bmesh.new()
        # 7 rising rough-hewn schist slab steps ascending toward +Y (uphill), buried -2.0m deep!
        n_steps = 7
        step_w = 1.48
        step_d = 0.36
        step_h = 0.24
        for i in range(n_steps):
            y0 = -1.25 + i * step_d
            y1 = y0 + step_d + 0.04
            z_top = 0.24 + i * step_h
            add_battered_box(bm_stone, -step_w * 0.5, step_w * 0.5, y0, y1, y0, y1, -2.0, z_top, sub_x=2, jitter=0.015, rng=rng)
        # Flanking stepped battered dry-stone wing walls (fixed y0_top=wy0 typo!)
        for sgn in (-1.0, 1.0):
            wx0 = sgn * 0.74 if sgn > 0 else -1.26
            wx1 = 1.26 if sgn > 0 else -0.74
            for k in range(3):
                wy0 = -1.30 + k * 0.90
                wy1 = wy0 + 0.94
                wz = 0.86 + k * 0.52
                add_battered_box(bm_stone, wx0, wx1, wy0, wy1, wy0, wy1, -2.0, wz)
        # Sturdy right-side low stone gatepost pier with projecting flat schist cap stone
        add_box(bm_stone, 0.74, 1.48, -1.38, -0.68, -2.0, 1.46)
        add_box(bm_stone, 0.66, 1.56, -1.46, -0.60, 1.46, 1.62)
        box_project_uvs(bm_stone, scale=0.50)
        create_mesh_obj("VineyardStairMasonry", bm_stone, mat_stone)

        # Wrought-iron handrail rising along left flank of stair
        bm_iron = bmesh.new()
        for py, pz_b, pz_t in ((-1.05, 0.50, 1.38), (0.05, 1.15, 2.02), (1.05, 1.75, 2.62)):
            add_cylinder(bm_iron, Vector((-0.98, py, pz_b)), Vector((-0.98, py, pz_t)), 0.026, 0.024, segs=6)
        add_cylinder(bm_iron, Vector((-0.98, -1.16, 1.34)), Vector((-0.98, 1.16, 2.68)), 0.028, 0.028, segs=6)
        # Decorative curled end finial sphere
        bmesh.ops.create_icosphere(bm_iron, subdivisions=1, radius=0.055, matrix=Matrix.Translation((-0.98, -1.18, 1.34)))
        create_mesh_obj("StairIronHandrail", bm_iron, mat_iron)

        # Dark larch signpost standing cleanly beside the gatepost pier!
        bm_post = bmesh.new()
        add_box(bm_post, 1.10, 1.24, -1.10, -0.96, -0.2, 2.24)
        # Protective little pitched wooden cap above sign
        add_box(bm_post, 0.56, 1.78, -1.24, -0.98, 2.24, 2.34)
        # Horizontal mounting backing plank
        add_box(bm_post, 0.62, 1.72, -1.14, -1.07, 1.66, 2.21)
        box_project_uvs(bm_post, scale=0.8)
        create_mesh_obj("SignLarchPost", bm_post, mat_larch)

        # Double-sided heritage CLAVAU sign plates (front -Y AND back +Y!)
        bm_sign = bmesh.new()
        uv_layer = bm_sign.loops.layers.uv.verify()
        sx0, sx1, sz0, sz1 = 0.64, 1.70, 1.68, 2.19
        # Front plate facing downhill (-Y)
        v0 = bm_sign.verts.new((sx0, -1.155, sz0))
        v1 = bm_sign.verts.new((sx1, -1.155, sz0))
        v2 = bm_sign.verts.new((sx1, -1.155, sz1))
        v3 = bm_sign.verts.new((sx0, -1.155, sz1))
        f_front = bm_sign.faces.new((v0, v1, v2, v3))
        for loop, uv in zip(f_front.loops, ((0, 0), (1, 0), (1, 1), (0, 1))):
            loop[uv_layer].uv = uv
        # Back plate facing uphill (+Y) so readable from both directions
        b0 = bm_sign.verts.new((sx1, -1.055, sz0))
        b1 = bm_sign.verts.new((sx0, -1.055, sz0))
        b2 = bm_sign.verts.new((sx0, -1.055, sz1))
        b3 = bm_sign.verts.new((sx1, -1.055, sz1))
        f_back = bm_sign.faces.new((b0, b1, b2, b3))
        for loop, uv in zip(f_back.loops, ((0, 0), (1, 0), (1, 1), (0, 1))):
            loop[uv_layer].uv = uv
        create_mesh_obj("ClavauSignPlate", bm_sign, mat_sign)

        export_glb(out_path)

    # -----------------------------------------------------------------------
    # Build all 6 GLBs in a temp texture folder
    # -----------------------------------------------------------------------
    with tempfile.TemporaryDirectory(prefix="clavau_tex_") as td:
        tex = generate_textures(pathlib.Path(td))
        build_dry_stone_wall(tex, out_dir / "clavau_dry_stone_wall_6m.glb", length=6.0, height=2.3, skirt=2.4, pilaster_xs=[], seed=11)
        build_dry_stone_wall(tex, out_dir / "clavau_dry_stone_wall_10m.glb", length=10.0, height=2.6, skirt=2.8, pilaster_xs=[-2.4, 2.4], seed=22)
        build_vine_trellis_row(tex, out_dir / "clavau_vine_trellis_row_6m.glb", seed=33)
        build_mazot_guerite(tex, out_dir / "clavau_mazot_guerite.glb")
        build_barrel_crate_stack(tex, out_dir / "clavau_barrel_crate_stack.glb")
        build_stair_gatepost_sign(tex, out_dir / "clavau_stair_gatepost_sign.glb")

    total_bytes = sum((out_dir / f"{n}.glb").stat().st_size for n in PROP_NAMES)
    print(f"[CLAVAU BUILD] Exported {len(PROP_NAMES)} GLBs:")
    for n in PROP_NAMES:
        sz = (out_dir / f"{n}.glb").stat().st_size
        print(f"  - {n}.glb: {sz:,} bytes ({sz/1024:.1f} KiB)")
    print(f"  TOTAL: {total_bytes:,} bytes ({total_bytes/(1024*1024):.3f} MiB) / budget 1.800 MiB")
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB size {total_bytes} exceeds 1.8 MiB budget ({MAX_TOTAL_GLB_BYTES})!")

    # -----------------------------------------------------------------------
    # Render 3x2 Studio Contact Sheet + Hillside Terrace Cluster Hero Preview
    # -----------------------------------------------------------------------
    if preview_dir is not None:
        _render_previews(out_dir, preview_dir)


def _render_previews(out_dir: pathlib.Path, preview_dir: pathlib.Path) -> None:
    import bpy
    import numpy as np
    from mathutils import Vector, Euler

    def setup_valais_lighting(scene, sun_energy: float = 4.2, sky_col=(0.48, 0.64, 0.88, 1.0)):
        scene.render.engine = "BLENDER_EEVEE"
        scene.eevee.taa_render_samples = 24
        scene.view_settings.view_transform = "AgX"
        scene.view_settings.exposure = -0.15
        world = bpy.data.worlds.new("ValaisWorld")
        scene.world = world
        world.use_nodes = True
        bg = world.node_tree.nodes.get("Background")
        if bg:
            bg.inputs["Color"].default_value = sky_col
            bg.inputs["Strength"].default_value = 0.95
        sun = bpy.data.lights.new("ValaisSun", type="SUN")
        sun.energy = sun_energy
        sun.color = (1.0, 0.93, 0.80)
        sun.angle = math.radians(1.6)
        sun_obj = bpy.data.objects.new("ValaisSun", sun)
        sun_obj.rotation_euler = (math.radians(48), math.radians(12), math.radians(-38))
        scene.collection.objects.link(sun_obj)
        # Soft cool bounce fill
        fill = bpy.data.lights.new("SkyFill", type="AREA")
        fill.energy = 80.0
        fill.color = (0.72, 0.83, 1.0)
        fill.size = 10.0
        fill_obj = bpy.data.objects.new("SkyFill", fill)
        fill_obj.location = (-6.0, 6.0, 6.0)
        fill_obj.rotation_euler = (math.radians(52), 0.0, math.radians(-140))
        scene.collection.objects.link(fill_obj)

    def aim_camera(cam_obj, loc: Vector, target: Vector, lens: float = 38.0):
        cam_obj.location = loc
        direction = (target - loc).normalized()
        cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
        cam_obj.data.lens = lens

    # 1) Individual crisp studio frames -> stitched 3x2 contact sheet (1920x1280)
    cell_specs = [
        ("clavau_dry_stone_wall_6m",  Vector((4.6, -7.8, 3.6)),  Vector((0.0, 0.4, 0.7)), 38.0),
        ("clavau_dry_stone_wall_10m", Vector((7.6, -11.6, 4.4)), Vector((0.0, 0.4, 0.8)), 36.0),
        ("clavau_vine_trellis_row_6m",Vector((3.8, -5.8, 2.0)),  Vector((0.0, 0.0, 0.85)), 40.0),
        ("clavau_mazot_guerite",      Vector((5.8, -7.6, 3.6)),  Vector((0.0, 0.0, 2.15)), 38.0),
        ("clavau_barrel_crate_stack", Vector((2.6, -3.2, 1.8)),  Vector((0.05, 0.0, 0.45)), 42.0),
        ("clavau_stair_gatepost_sign",Vector((3.2, -5.2, 2.5)),  Vector((0.25, -0.35, 1.25)), 40.0),
    ]
    cw, ch = 640, 480
    sheet = np.zeros((ch * 2, cw * 3, 4), dtype=np.uint8)
    with tempfile.TemporaryDirectory(prefix="clavau_cells_") as td:
        for idx, (pname, cam_loc, cam_tgt, lens) in enumerate(cell_specs):
            bpy.ops.wm.read_factory_settings(use_empty=True)
            sc = bpy.context.scene
            setup_valais_lighting(sc, sun_energy=4.0, sky_col=(0.56, 0.68, 0.82, 1.0))
            bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{pname}.glb"))
            # Ground plane at Z=0 so buried skirts visually sit inside crisp earth/grass
            bpy.ops.mesh.primitive_plane_add(size=40.0, location=(0.0, 0.0, 0.0))
            g = bpy.context.active_object
            gmat = bpy.data.materials.new("StudioGround")
            gmat.use_nodes = True
            bsdf = gmat.node_tree.nodes.get("Principled BSDF")
            bsdf.inputs["Base Color"].default_value = (0.28, 0.30, 0.20, 1.0)
            bsdf.inputs["Roughness"].default_value = 0.94
            g.data.materials.append(gmat)

            cam_data = bpy.data.cameras.new("Cam")
            cam_obj = bpy.data.objects.new("Cam", cam_data)
            sc.collection.objects.link(cam_obj)
            sc.camera = cam_obj
            aim_camera(cam_obj, cam_loc, cam_tgt, lens=lens)

            sc.render.resolution_x = cw
            sc.render.resolution_y = ch
            sc.render.image_settings.file_format = "PNG"
            cell_png = pathlib.Path(td) / f"{pname}.png"
            sc.render.filepath = str(cell_png)
            bpy.ops.render.render(write_still=True)

            img = bpy.data.images.load(str(cell_png), check_existing=False)
            px = np.array(img.pixels[:], dtype=np.float32).reshape(ch, cw, 4)
            # Blender pixels are bottom-to-top; flip vertically for PNG array
            px_u8 = np.clip(px[::-1] * 255.0 + 0.5, 0, 255).astype(np.uint8)
            bpy.data.images.remove(img)
            r, c = divmod(idx, 3)
            sheet[r * ch:(r + 1) * ch, c * cw:(c + 1) * cw] = px_u8

    sheet_path = preview_dir / "clavau_contact_sheet.png"
    write_png_u8(sheet_path, sheet)
    print(f"[CLAVAU PREVIEW] Wrote {sheet_path}")

    # 2) Hillside Terrace Cluster Preview (realistic 24-degree south-facing Valais slope!)
    bpy.ops.wm.read_factory_settings(use_empty=True)
    sc = bpy.context.scene
    setup_valais_lighting(sc, sun_energy=4.8, sky_col=(0.38, 0.58, 0.90, 1.0))

    # Sloped terrain bed descending toward -Y (south) at 22 degrees
    slope_tan = math.tan(math.radians(22.0))
    bpy.ops.mesh.primitive_grid_add(x_subdivisions=24, y_subdivisions=24, size=48.0, location=(0.0, 2.0, 0.0))
    terr = bpy.context.active_object
    for v in terr.data.vertices:
        v.co.z = 2.0 + v.co.y * slope_tan + math.sin(v.co.x * 0.25) * 0.22
    tmat = bpy.data.materials.new("ClavauHill")
    tmat.use_nodes = True
    bsdf = tmat.node_tree.nodes.get("Principled BSDF")
    bsdf.inputs["Base Color"].default_value = (0.24, 0.28, 0.14, 1.0)
    bsdf.inputs["Roughness"].default_value = 0.96
    terr.data.materials.append(tmat)

    def place_glb(name: str, x: float, y: float, z: float, yaw_deg: float = 0.0):
        before = set(sc.objects)
        bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{name}.glb"))
        added = [o for o in sc.objects if o not in before and o.parent is None]
        for o in added:
            o.location = (x, y, z)
            o.rotation_euler = (0.0, 0.0, math.radians(yaw_deg))

    # Tier 1 (lower): 10m + 6m dry-stone walls with cascading vine rows behind
    place_glb("clavau_dry_stone_wall_10m", -3.0, -4.5, -0.3)
    place_glb("clavau_dry_stone_wall_6m", 5.2, -4.0, -0.1, yaw_deg=-8.0)
    place_glb("clavau_stair_gatepost_sign", 2.0, -4.2, -0.1, yaw_deg=0.0)
    place_glb("clavau_vine_trellis_row_6m", -5.2, -2.5, 1.8)
    place_glb("clavau_vine_trellis_row_6m", 5.8, -2.0, 2.0, yaw_deg=-8.0)

    # Tier 2 (middle): walls + double trellis rows + barrel harvest cluster
    place_glb("clavau_dry_stone_wall_10m", -1.2, 0.4, 2.0)
    place_glb("clavau_dry_stone_wall_6m", 6.8, 0.8, 2.2, yaw_deg=-6.0)
    place_glb("clavau_vine_trellis_row_6m", -3.8, 2.3, 4.3)
    place_glb("clavau_vine_trellis_row_6m", 2.6, 2.5, 4.4)
    place_glb("clavau_vine_trellis_row_6m", -3.8, 4.2, 5.1)
    place_glb("clavau_barrel_crate_stack", 5.6, 2.6, 4.3, yaw_deg=-18.0)

    # Tier 3 (upper crown): Mazot / Guérite hut overlooking terraced vines!
    place_glb("clavau_dry_stone_wall_10m", 1.8, 5.6, 4.2, yaw_deg=-4.0)
    place_glb("clavau_mazot_guerite", 2.8, 7.6, 6.2, yaw_deg=-14.0)
    place_glb("clavau_barrel_crate_stack", -0.8, 7.2, 6.2, yaw_deg=12.0)

    cam_data = bpy.data.cameras.new("HeroCam")
    cam_obj = bpy.data.objects.new("HeroCam", cam_data)
    sc.collection.objects.link(cam_obj)
    sc.camera = cam_obj
    aim_camera(cam_obj, Vector((14.8, -19.0, 8.2)), Vector((0.8, 2.0, 4.6)), lens=30.0)

    sc.render.resolution_x = 1280
    sc.render.resolution_y = 720
    sc.render.image_settings.file_format = "PNG"
    cluster_path = preview_dir / "clavau_hillside_cluster.png"
    sc.render.filepath = str(cluster_path)
    bpy.ops.render.render(write_still=True)
    print(f"[CLAVAU PREVIEW] Wrote {cluster_path}")


# ===========================================================================
# PART 2: DETERMINISTIC DTM-GROUNDED CONTOUR TERRACE PLACEMENT (Python venv)
# ===========================================================================

def _place_in_venv(out_dir: pathlib.Path, preview_dir: pathlib.Path | None) -> None:
    import numpy as np
    import imagecodecs

    sys.path.insert(0, str(REPO_ROOT / "tools" / "maps" / "sion" / "kits"))
    import place_curated_props as pcp

    # Verify GLB files exist and check total size budget
    total_bytes = 0
    for n in PROP_NAMES:
        gp = out_dir / f"{n}.glb"
        if not gp.exists():
            raise RuntimeError(f"Missing GLB {gp} — run Blender build first.")
        total_bytes += gp.stat().st_size
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB size {total_bytes} exceeds 1.8 MiB budget!")

    # Load exact Sion heightmap_05m.u16z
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

    def sample_grad(x: float, z: float, eps: float = 2.0) -> tuple[float, float, float]:
        gx = (sample_hm(x + eps, z) - sample_hm(x - eps, z)) / (2.0 * eps)
        gz = (sample_hm(x, z + eps) - sample_hm(x, z - eps)) / (2.0 * eps)
        slope_deg = math.degrees(math.atan(math.hypot(gx, gz)))
        return gx, gz, slope_deg

    # Load surface mask (green = vineyard/grass, red = rock cliff, blue = road/building)
    smask = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface_mask.png"))
    mh, mw = smask.shape[:2]

    def is_green_vineyard(x: float, z: float) -> bool:
        mx = int(np.clip((x + 1536.0) / 3072.0 * mw, 0, mw - 1))
        mz = int(np.clip((z + 1536.0) / 3072.0 * mh, 0, mh - 1))
        r, g, b = int(smask[mz, mx, 0]), int(smask[mz, mx, 1]), int(smask[mz, mx, 2])
        return g >= 145 and r <= 125 and b <= 25

    # Load buildings_cga.bin footprints
    braw = (SION_MAP_DIR / "buildings_cga.bin").read_bytes()
    _, _, bcnt, _ = struct.unpack_from("<4sIII", braw, 0)
    bbody = zlib.decompress(braw[64:])
    bldgs: list[tuple[float, float, float, float]] = []
    for i in range(bcnt):
        rec = struct.unpack_from("<HBBBBBBII3f3fffQIHH", bbody, i * 64)
        bmin, bmax = rec[9:12], rec[12:15]
        if bmax[0] >= 160 and bmin[0] <= 640 and bmax[2] >= -740 and bmin[2] <= -400:
            bldgs.append((float(bmin[0]), float(bmax[0]), float(bmin[2]), float(bmax[2])))

    # Load exact RSTR street & bisse path index
    rstr = pcp.RstrIndex(SION_MAP_DIR / "streets_sion.rstr")

    # Load graded terrain-carving brushes: tracks_sion.rdtk (GradedTrack) & crossings_sion.json (Ramp)
    rdtk_raw = (SION_MAP_DIR / "tracks_sion.rdtk").read_bytes()
    r_magic, r_ver, r_cnt, _, _, _ = struct.unpack_from("<4sIIffI", rdtk_raw, 0)
    if r_magic != b"RDTK" or r_ver != 1:
        raise RuntimeError(f"Unsupported tracks_sion.rdtk header: {r_magic} v{r_ver}")
    graded_tracks: list[tuple[float, float, float, float, float]] = []
    for i in range(r_cnt):
        cx, cz, yaw, hl, hw = struct.unpack_from("<5f", rdtk_raw, 24 + i * 44)
        if 120.0 <= cx <= 680.0 and -780.0 <= cz <= -360.0:
            graded_tracks.append((cx, cz, yaw, hl, hw))

    crossings_doc = json.loads((SION_MAP_DIR / "crossings_sion.json").read_text(encoding="utf-8"))
    graded_ramps: list[tuple[float, float, float, float, float]] = [
        (float(r["x"]), float(r["z"]), float(r["yawRad"]), float(r["halfLen"]), float(r["halfWidth"]))
        for r in crossings_doc.get("ramps", [])
        if 120.0 <= float(r["x"]) <= 680.0 and -780.0 <= float(r["z"]) <= -360.0
    ]

    def _obb_dist(x: float, z: float, cx: float, cz: float, yaw: float, hl: float, hw: float) -> float:
        c, s = math.cos(yaw), math.sin(yaw)
        dx, dz = x - cx, z - cz
        u = dx * c + dz * s
        v = -dx * s + dz * c
        return math.hypot(max(0.0, abs(u) - hl), max(0.0, abs(v) - hw))

    def min_graded_cut_dist(x: float, z: float) -> float:
        d_trk = min((_obb_dist(x, z, cx, cz, yaw, hl, hw) for cx, cz, yaw, hl, hw in graded_tracks), default=999.0)
        # Check both yaw and -yaw for crossings_sion ramps to stay strictly conservative across conventions
        d_rmp = min(
            (min(_obb_dist(x, z, cx, cz, yaw, hl, hw), _obb_dist(x, z, cx, cz, -yaw, hl, hw))
             for cx, cz, yaw, hl, hw in graded_ramps),
            default=999.0,
        )
        return min(d_trk, d_rmp)

    GRADED_CUT_PAD_M = 14.0

    def is_clear(x: float, z: float, bldg_pad: float = 6.0, road_pad: float = 3.5, require_south: bool = False) -> bool:
        if not (184.0 <= x <= 616.0 and -716.0 <= z <= -424.0):
            return False
        if not is_green_vineyard(x, z):
            return False
        # Strict graded track/ramp brush clearance (never float over terrain-carving cuts!)
        if min_graded_cut_dist(x, z) < GRADED_CUT_PAD_M:
            return False
        # Building AABB clearance
        for bx0, bx1, bz0, bz1 in bldgs:
            if (bx0 - bldg_pad) <= x <= (bx1 + bldg_pad) and (bz0 - bldg_pad) <= z <= (bz1 + bldg_pad):
                return False
        # Sample ring against RSTR roads/paths
        if rstr.sample(x, z) is not None:
            return False
        for k in range(8):
            ang = k * (math.pi * 0.25)
            if rstr.sample(x + road_pad * math.cos(ang), z + road_pad * math.sin(ang)) is not None:
                return False
        _gx, gz, sl = sample_grad(x, z, eps=2.0)
        if not (8.0 <= sl <= 43.0):
            return False
        if require_south and gz > -0.04:
            return False
        return True

    def corner_embed_offset(x: float, z: float, yaw_deg: float, half_len: float, half_depth: float, base_sink: float = 0.08) -> tuple[float, float]:
        """Compute exact yOffset so NO footprint corner floats above curved DTM."""
        cy = sample_hm(x, z)
        yr = math.radians(yaw_deg)
        # Godot local +Z -> (sin, cos), local +X -> (cos, -sin)
        fx, fz = math.sin(yr), math.cos(yr)
        rx, rz = math.cos(yr), -math.sin(yr)
        min_y_c = cy
        for sx in (-half_len, 0.0, half_len):
            for sz in (-half_depth, 0.0, half_depth):
                py = sample_hm(x + sx * rx + sz * fx, z + sx * rz + sz * fz)
                if py < min_y_c:
                    min_y_c = py
        y_off = min(0.0, min_y_c - cy) - base_sink
        return round(y_off, 3), round(cy, 3)

    # Spatial spacing registry
    placed: list[dict[str, Any]] = []
    occupied: list[tuple[float, float, float, str]] = []  # (x, z, radius, category)

    def can_space(x: float, z: float, radius: float, skip_cat: str | None = None) -> bool:
        for ox, oz, orad, ocat in occupied:
            if skip_cat and ocat == skip_cat:
                continue
            if math.hypot(x - ox, z - oz) < (radius + orad):
                return False
        return True

    def add_prop(asset: str, x: float, z: float, yaw_deg: float, half_len: float, half_depth: float,
                 base_sink: float, scale: float, cull_dist: float, group: str, cat: str, space_r: float) -> bool:
        y_off, dem_y = corner_embed_offset(x, z, yaw_deg, half_len * scale, half_depth * scale, base_sink=base_sink)
        _gx, _gz, sl = sample_grad(x, z, eps=2.0)
        placed.append({
            "kit": "props/clavau_vineyards",
            "asset": asset,
            "group": group,
            "x": round(x, 3),
            "z": round(z, 3),
            "yOffset": y_off,
            "yawDeg": round(yaw_deg, 2),
            "scale": round(scale, 3),
            "alignToSlope": False,
            "cullDistM": cull_dist,
            "shadow": True,
            "grounding": "terrain",
            "demY": dem_y,
            "slopeDeg": round(sl, 1),
        })
        occupied.append((x, z, space_r, cat))
        return True

    # Trace authentic elevation-contour terrace segments across Clavau's clear green slopes!
    # Every candidate point and wall endpoint strictly clears tracks_sion.rdtk & crossings_sion.json by >= 14m.
    zones = [
        # (group, x_range, z_range, target_elevations, require_south, wall_spacing, max_walls)
        ("clavau_south_central",     (265, 438), (-485, -424), [96, 102, 108, 114, 120, 126, 132, 138, 144, 150], True,  10.0, 18),
        ("clavau_south_west",        (186, 275), (-488, -426), [104, 112, 120, 128, 136, 144],                      True,  10.0, 10),
        ("clavau_southeast_saddle",  (390, 504), (-545, -456), [118, 124, 130, 136, 142, 148, 154, 160],            True,  10.2, 14),
        ("clavau_northeast_terrace", (260, 520), (-632, -558), [72, 78, 84, 90, 96, 102, 108, 114],                 False, 12.5, 16),
    ]

    rng = random.Random(20261221)
    wall_anchors: list[tuple[float, float, float, float, str, float]] = []  # (x, z, yaw, len, group, scale)

    for grp, (xmin, xmax), (zmin, zmax), elevs, req_s, spacing, max_w in zones:
        cnt_w = 0
        for target_y in elevs:
            if cnt_w >= max_w:
                break
            x_cur = float(xmin + 4.0)
            while x_cur <= xmax - 4.0 and cnt_w < max_w:
                best_z = None
                best_err = 999.0
                for z_cand in np.linspace(zmin, zmax, 56):
                    err = abs(sample_hm(x_cur, float(z_cand)) - target_y)
                    if err < best_err:
                        best_err = err
                        best_z = float(z_cand)
                if best_z is not None and best_err <= 2.4 and is_clear(x_cur, best_z, require_south=req_s):
                    gx, gz, sl = sample_grad(x_cur, best_z, eps=3.0)
                    yaw = math.degrees(math.atan2(-gx, -gz))
                    use_10m = (cnt_w % 2 == 0) and sl <= 38.0
                    asset = "clavau_dry_stone_wall_10m" if use_10m else "clavau_dry_stone_wall_6m"
                    wlen = 10.0 if use_10m else 6.0
                    sc = rng.uniform(0.95, 1.08)
                    yr = math.radians(yaw)
                    rx, rz = math.cos(yr), -math.sin(yr)
                    e1x, e1z = x_cur - rx * (wlen * 0.45 * sc), best_z - rz * (wlen * 0.45 * sc)
                    e2x, e2z = x_cur + rx * (wlen * 0.45 * sc), best_z + rz * (wlen * 0.45 * sc)
                    if (
                        is_clear(e1x, e1z, bldg_pad=4.5, road_pad=2.8, require_south=False)
                        and is_clear(e2x, e2z, bldg_pad=4.5, road_pad=2.8, require_south=False)
                        and can_space(x_cur, best_z, wlen * 0.43 * sc)
                    ):
                        if abs(sample_hm(e1x, e1z) - sample_hm(e2x, e2z)) <= 3.8:
                            add_prop(asset, x_cur, best_z, yaw, wlen * 0.5, 0.55, base_sink=0.14, scale=sc,
                                     cull_dist=950.0, group=grp, cat="wall", space_r=wlen * 0.42 * sc)
                            wall_anchors.append((x_cur, best_z, yaw, wlen, grp, sc))
                            cnt_w += 1
                            x_cur += spacing
                            continue
                x_cur += 4.5

    # Place lush vine-trellis rows right on the flat terrace shelf uphill behind our dry-stone walls!
    trellis_count = 0
    for wx, wz, wyaw, wlen, grp, wsc in wall_anchors:
        if trellis_count >= 38:
            break
        yr = math.radians(wyaw)
        fx, fz = math.sin(yr), math.cos(yr)
        rx, rz = math.cos(yr), -math.sin(yr)
        tx = wx - fx * 2.15
        tz = wz - fz * 2.15
        if is_clear(tx, tz, bldg_pad=4.8, road_pad=3.0) and can_space(tx, tz, 2.5, skip_cat="wall"):
            sc = rng.uniform(0.95, 1.08)
            add_prop("clavau_vine_trellis_row_6m", tx, tz, wyaw + rng.uniform(-3.0, 3.0),
                     3.0, 0.35, base_sink=0.12, scale=sc, cull_dist=750.0, group=grp, cat="vine", space_r=2.5)
            trellis_count += 1
            if wlen >= 9.5 and trellis_count < 38:
                tx2 = wx - fx * 3.85 + rx * rng.uniform(-1.4, 1.4)
                tz2 = wz - fz * 3.85 + rz * rng.uniform(-1.4, 1.4)
                if is_clear(tx2, tz2, bldg_pad=4.8, road_pad=3.0) and can_space(tx2, tz2, 2.5, skip_cat="wall"):
                    add_prop("clavau_vine_trellis_row_6m", tx2, tz2, wyaw + rng.uniform(-3.0, 3.0),
                             3.0, 0.35, base_sink=0.12, scale=rng.uniform(0.92, 1.06),
                             cull_dist=750.0, group=grp, cat="vine", space_r=2.5)
                    trellis_count += 1

    # Add 4 traditional Valais Mazot / Guérite huts crowning scenic south-facing shoulders!
    mazot_targets = [
        (325.0, -458.0, "clavau_south_central"),
        (238.0, -462.0, "clavau_south_west"),
        (438.0, -500.0, "clavau_southeast_saddle"),
        (476.0, -478.0, "clavau_southeast_saddle"),
    ]
    mazot_anchors: list[tuple[float, float, float, str]] = []
    for mx0, mz0, grp in mazot_targets:
        best = None
        best_score = 999.0
        for dx in range(-18, 19, 3):
            for dz in range(-14, 15, 3):
                cx, cz = mx0 + dx, mz0 + dz
                if not is_clear(cx, cz, bldg_pad=8.5, road_pad=5.0, require_south=True):
                    continue
                if not can_space(cx, cz, 4.0, skip_cat="wall"):
                    continue
                _gx, _gz, sl = sample_grad(cx, cz, eps=2.5)
                score = sl + math.hypot(dx, dz) * 0.28
                if score < best_score:
                    best_score = score
                    best = (cx, cz)
        if best is not None:
            cx, cz = best
            gx, gz, _sl = sample_grad(cx, cz, eps=3.0)
            yaw = math.degrees(math.atan2(-gx, -gz))
            add_prop("clavau_mazot_guerite", cx, cz, yaw, 1.9, 1.6, base_sink=0.22, scale=1.0,
                     cull_dist=1050.0, group=grp, cat="mazot", space_r=4.0)
            mazot_anchors.append((cx, cz, yaw, grp))

    # Add 7 barrel & grape-harvest crate stacks paired beside mazots & scenic terrace landings!
    harvest_added = 0
    for mx, mz, myaw, grp in mazot_anchors:
        yr = math.radians(myaw)
        rx, rz = math.cos(yr), -math.sin(yr)
        fx, fz = math.sin(yr), math.cos(yr)
        for sign_x in (1.0, -1.0):
            bx, bz = mx + sign_x * rx * 3.8 + fx * 0.5, mz + sign_x * rz * 3.8 + fz * 0.5
            if is_clear(bx, bz, bldg_pad=5.0, road_pad=3.0) and can_space(bx, bz, 1.4, skip_cat="wall"):
                add_prop("clavau_barrel_crate_stack", bx, bz, myaw + rng.uniform(-22, 22), 1.2, 0.9,
                         base_sink=0.06, scale=1.0, cull_dist=460.0, group=grp, cat="harvest", space_r=1.4)
                harvest_added += 1
                break
    for wx, wz, wyaw, wlen, grp, _sc in wall_anchors[::4]:
        if harvest_added >= 8:
            break
        yr = math.radians(wyaw)
        rx, rz = math.cos(yr), -math.sin(yr)
        fx, fz = math.sin(yr), math.cos(yr)
        for off_u in (-1.3, -2.5, 0.8):
            bx, bz = wx + rx * (wlen * 0.36) + fx * off_u, wz + rz * (wlen * 0.36) + fz * off_u
            if is_clear(bx, bz, bldg_pad=5.0, road_pad=3.0) and can_space(bx, bz, 1.4, skip_cat="wall"):
                add_prop("clavau_barrel_crate_stack", bx, bz, wyaw + rng.uniform(-16, 16), 1.2, 0.9,
                         base_sink=0.06, scale=1.0, cull_dist=460.0, group=grp, cat="harvest", space_r=1.4)
                harvest_added += 1
                break

    # Add 7 stone vineyard boundary stairs & CLAVAU gatepost signs at terrace transitions!
    sign_added = 0
    for wx, wz, wyaw, wlen, grp, _sc in wall_anchors[1::4]:
        if sign_added >= 7:
            break
        yr = math.radians(wyaw)
        rx, rz = math.cos(yr), -math.sin(yr)
        fx, fz = math.sin(yr), math.cos(yr)
        for side_s in (1.0, -1.0):
            sx, sz = wx + side_s * rx * (wlen * 0.50 + 1.4) + fx * 0.3, wz + side_s * rz * (wlen * 0.50 + 1.4) + fz * 0.3
            if is_clear(sx, sz, bldg_pad=5.0, road_pad=2.8) and can_space(sx, sz, 1.8, skip_cat="wall"):
                add_prop("clavau_stair_gatepost_sign", sx, sz, wyaw, 1.4, 1.3,
                         base_sink=0.14, scale=1.0, cull_dist=520.0, group=grp, cat="sign", space_r=1.8)
                sign_added += 1
                break

    # Hard safety gate: verify 0 placements within GRADED_CUT_PAD_M of any track/ramp brush
    graded_dists = [min_graded_cut_dist(p["x"], p["z"]) for p in placed]
    min_gdist = min(graded_dists) if graded_dists else 999.0
    overlaps = sum(1 for d_val in graded_dists if d_val < GRADED_CUT_PAD_M)
    if overlaps > 0:
        raise RuntimeError(f"Graded track/ramp clearance FAILED: {overlaps} placements < {GRADED_CUT_PAD_M}m (min={min_gdist:.2f}m)")

    # Summary & manifest export
    from collections import Counter
    counts = Counter(p["asset"] for p in placed)
    manifest = {
        "version": 1,
        "zone": "clavau_vineyards",
        "bounds": {"wx": [180, 620], "wz": [-720, -420]},
        "notes": "Contour-aligned UNESCO-style Valais terraced vineyard props on sunny Tourbillon/Clavau slopes. Grounded strictly to heightmap_05m.u16z (grounding='terrain'), clear of RCGA buildings, RSTR roads, tracks_sion.rdtk brushes, and crossings_sion.json ramps (>= 14 m).",
        "total_bytes": total_bytes,
        "count": len(placed),
        "min_graded_cut_dist_m": round(min_gdist, 2),
        "counts_by_asset": dict(counts),
        "placements": placed,
    }
    manifest_path = out_dir / "placements.json"
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    # Audit stats
    min_y_off = min(p["yOffset"] for p in placed)
    max_y_off = max(p["yOffset"] for p in placed)
    slopes = [p["slopeDeg"] for p in placed]
    print(f"[CLAVAU PLACE] Wrote {len(placed)} DTM-grounded placements to {manifest_path}")
    for k, v in sorted(counts.items()):
        print(f"  - {k}: {v}")
    print(f"  Slope range: [{min(slopes):.1f}°, {max(slopes):.1f}°] (median {np.median(slopes):.1f}°)")
    print(f"  yOffset range: [{min_y_off:.3f} m, {max_y_off:.3f} m] (every placement embedded <= 0)")
    print(f"  Graded cut clearance: min={min_gdist:.2f} m (overlaps < {GRADED_CUT_PAD_M:.0f} m = {overlaps})")
    print(f"  Total GLB footprint: {total_bytes:,} bytes ({total_bytes/(1024*1024):.3f} MiB)")

    # Write top-down placement verification overlay onto Clavau terrain RGB
    if preview_dir is not None:
        preview_dir.mkdir(parents=True, exist_ok=True)
        srgb = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface.png"))
        sh, sw = srgb.shape[:2]
        x0, z0 = int((180 + 1536) / 3072 * sw), int((-720 + 1536) / 3072 * sh)
        x1, z1 = int((620 + 1536) / 3072 * sw), int((-420 + 1536) / 3072 * sh)
        img = srgb[z0:z1, x0:x1].copy()
        ch, cw = img.shape[:2]
        # Draw buildings in translucent red
        for bx0, bx1, bz0, bz1 in bldgs:
            rx0 = max(0, int((bx0 - 180) / 440 * cw)); rx1 = min(cw, int((bx1 - 180) / 440 * cw))
            rz0 = max(0, int((bz0 + 720) / 300 * ch)); rz1 = min(ch, int((bz1 + 720) / 300 * ch))
            if rx1 > rx0 and rz1 > rz0:
                img[rz0:rz1, rx0:rx1] = (img[rz0:rz1, rx0:rx1] * 0.4 + np.array([200, 35, 35]) * 0.6).astype(np.uint8)
        col_map = {
            "clavau_dry_stone_wall_10m": (245, 224, 150),
            "clavau_dry_stone_wall_6m":  (224, 198, 120),
            "clavau_vine_trellis_row_6m": (90, 245, 110),
            "clavau_mazot_guerite":      (255, 110, 40),
            "clavau_barrel_crate_stack": (200, 110, 255),
            "clavau_stair_gatepost_sign":(70, 220, 255),
        }
        for p in placed:
            px = int((p["x"] - 180) / 440 * cw)
            pz = int((p["z"] + 720) / 300 * ch)
            col = col_map.get(p["asset"], (255, 255, 255))
            rad = 4 if "mazot" in p["asset"] else (3 if "wall" in p["asset"] or "sign" in p["asset"] else 2)
            for dy in range(-rad, rad + 1):
                for dx in range(-rad, rad + 1):
                    if dx * dx + dy * dy <= rad * rad and 0 <= px + dx < cw and 0 <= pz + dy < ch:
                        img[pz + dy, px + dx] = col
        map_out = preview_dir / "clavau_placements_map.png"
        write_png_u8(map_out, img)
        print(f"[CLAVAU PLACE] Wrote placement audit map {map_out}")


def main() -> None:
    # Strip Blender's '--' separator if present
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
