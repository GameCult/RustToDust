#!/usr/bin/env python3
"""High-craft Blender 5.3.1 generator & grounded placement builder for Wave 11-B:
Sion Outer Suburban & School/Sports Grounds Pack (suburban_sports_grounds).

Outputs:
  - assets/kits/sion/props/suburban_sports_grounds/swiss_clay_tennis_court.glb
  - assets/kits/sion/props/suburban_sports_grounds/schoolyard_multisport_court.glb
  - assets/kits/sion/props/suburban_sports_grounds/swiss_school_play_structure.glb
  - assets/kits/sion/props/suburban_sports_grounds/suburban_allotment_shed_garden.glb
  - assets/kits/sion/props/suburban_sports_grounds/swiss_ecopoint_recycling.glb
  - assets/kits/sion/props/suburban_sports_grounds/suburban_pergola_mailbox_cluster.glb
  - assets/kits/sion/props/suburban_sports_grounds/placements.json

Auto-discovered by client/SionCuratedPropsRenderer.cs (props/*/placements.json); zero C# edits required.

Hard Contracts:
  - Uncompressed .glb v2 only (NO Draco, NO meshopt, NO KTX2, doubleSided=false, zero *_lod1.glb).
  - Embedded JPEG PBR textures only, except untextured translucent glass material "window_glass" (alphaMode: BLEND).
  - Total pack GLBs strictly <= 1.35 MiB (1,415,577 bytes).
  - Open single-sided graphic quads (VERRE/ALU/PET, LA POSTE): never run recalc_face_normals();
    flip u on back (-Z glTF / +Y Blender) faces and assert dot > 0.99.
  - Exact SionMapLoader.SampleBaseDemBilinear (step = 3072 / (gr - 1), fx = (x + 1536) / step).
  - Dense 0.5 m interior grid across actual rotated GLB XZ bounds on every placement.
  - Courts: slope_span <= 0.85 m, -1.2 m buried skirt. Smaller pads: slope_span <= 1.10 m, -1.0 m buried skirt.
  - pad_top + yOffset >= max_dense_y + 0.045 m, worst_skirt_margin > 0.25 m.
  - Strict clearances: buildings_cga.bin, streets_sion.rstr, tracks_sion.rdtk, crossings_sion.json,
    trees_sion.bin, terrain_surface_mask.png water pixels, Stade Tourbillon pitch exclusion,
    and ALL prior curated manifests under assets/kits/sion/.
  - Outer Sion only: |x| > 320 or |z| > 280.

Usage:
  1) Build GLBs + beauty inspection sheet (Blender 5.3.1):
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/build_suburban_sports_grounds.py -- \\
       --preview-dir <scratch/w11b>

  2) Sample, validate & write placements.json (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_suburban_sports_grounds.py --place-only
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
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "suburban_sports_grounds"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.35 * 1024 * 1024)  # 1,415,577 bytes hard ceiling

PROP_NAMES = [
    "swiss_clay_tennis_court",
    "schoolyard_multisport_court",
    "swiss_school_play_structure",
    "suburban_allotment_shed_garden",
    "swiss_ecopoint_recycling",
    "suburban_pergola_mailbox_cluster",
]

PROP_SPECS: dict[str, dict[str, Any]] = {
    "swiss_clay_tennis_court": {
        "pad_top": 0.14, "skirt": 1.20, "max_slope": 0.85, "cull": 900.0, "is_court": True,
    },
    "schoolyard_multisport_court": {
        "pad_top": 0.14, "skirt": 1.20, "max_slope": 0.85, "cull": 850.0, "is_court": True,
    },
    "swiss_school_play_structure": {
        "pad_top": 0.12, "skirt": 1.00, "max_slope": 1.10, "cull": 700.0, "is_court": False,
    },
    "suburban_allotment_shed_garden": {
        "pad_top": 0.12, "skirt": 1.00, "max_slope": 1.10, "cull": 680.0, "is_court": False,
    },
    "swiss_ecopoint_recycling": {
        "pad_top": 0.12, "skirt": 1.00, "max_slope": 1.10, "cull": 600.0, "is_court": False,
    },
    "suburban_pergola_mailbox_cluster": {
        "pad_top": 0.12, "skirt": 1.00, "max_slope": 1.10, "cull": 620.0, "is_court": False,
    },
}

STADE_CENTER_XZ = (1014.924, -161.846)
STADE_EXCL_RADIUS = 130.0

# 5x7 crisp bitmap font for Swiss recycling & postal signage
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
    "L": ("#....", "#....", "#....", "#....", "#....", "#....", "#####"),
    "M": ("#...#", "##.##", "#.#.#", "#...#", "#...#", "#...#", "#...#"),
    "N": ("#...#", "##..#", "#.#.#", "#..##", "#...#", "#...#", "#...#"),
    "O": (".###.", "#...#", "#...#", "#...#", "#...#", "#...#", ".###."),
    "P": ("####.", "#...#", "#...#", "####.", "#....", "#....", "#...."),
    "R": ("####.", "#...#", "#...#", "####.", "#.#..", "#..#.", "#...#"),
    "S": (".####", "#....", "#....", ".###.", "....#", "....#", "####."),
    "T": ("#####", "..#..", "..#..", "..#..", "..#..", "..#..", "..#.."),
    "U": ("#...#", "#...#", "#...#", "#...#", "#...#", "#...#", ".###."),
    "V": ("#...#", "#...#", "#...#", "#...#", "#...#", ".#.#.", "..#.."),
    " ": (".....", ".....", ".....", ".....", ".....", ".....", "....."),
    "/": ("....#", "...#.", "...#.", "..#..", ".#...", ".#...", "#...."),
    "-": (".....", ".....", ".....", ".###.", ".....", ".....", "....."),
}


# ---------------------------------------------------------------------------
# Pure-Python PNG writer & GLB v2 auditor
# ---------------------------------------------------------------------------

def write_png_u8(path: pathlib.Path, arr) -> None:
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


def _text_width(text: str, scale: int, gap: int = 1) -> int:
    if not text:
        return 0
    return (len(text) * 5 + (len(text) - 1) * gap) * scale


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


def audit_glb(glb_path: pathlib.Path) -> dict[str, Any]:
    """Validate GLB v2 header, extensions, JPEG-only MIME, doubleSided=false, window_glass contract."""
    if glb_path.stem.endswith("_lod1"):
        raise RuntimeError(f"Forbidden *_lod1.glb asset: {glb_path.name}")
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

    bad_ds = []
    for i, mat in enumerate(gltf.get("materials", [])):
        mname = mat.get("name", f"#{i}")
        if mat.get("doubleSided", False):
            bad_ds.append(mname)
        if mname == "window_glass":
            if mat.get("alphaMode") != "BLEND":
                raise RuntimeError(f"window_glass in {glb_path.name} must have alphaMode=BLEND (got {mat.get('alphaMode')})")
            pbr = mat.get("pbrMetallicRoughness", {})
            if "baseColorTexture" in pbr or "metallicRoughnessTexture" in pbr or "normalTexture" in mat:
                raise RuntimeError(f"window_glass in {glb_path.name} must be untextured!")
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
    # Deterministic procedural tileable JPEG PBR textures (compact!)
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

        # 1) Red Valais clay court surface
        g1 = _tileable_fbm(res, [(8, 0.35), (24, 0.35), (64, 0.30)], 1101)
        g2 = _tileable_fbm(res, [(16, 0.5), (48, 0.5)], 1102)
        clay_alb = np.zeros((res, res, 3), dtype=np.float32)
        clay_alb[..., 0] = 0.67 + 0.14 * g1 - 0.06 * g2
        clay_alb[..., 1] = 0.27 + 0.08 * g1 - 0.04 * g2
        clay_alb[..., 2] = 0.16 + 0.05 * g1 - 0.02 * g2
        clay_u8 = np.clip(clay_alb * 255.0, 0, 255).astype(np.uint8)
        out["clay"] = {
            "albedo": _save_jpeg(tex_dir, "clay_alb", clay_u8, 72),
            "normal": _save_jpeg(tex_dir, "clay_nrm", _height_to_normal(g1 * 0.6 + g2 * 0.4, 2.2), 62),
        }

        # 2) Schoolyard tartan/asphalt court surface (muted Swiss blue-grey asphalt)
        g_asph = _tileable_fbm(res, [(12, 0.4), (32, 0.35), (64, 0.25)], 1110)
        asph_alb = np.zeros((res, res, 3), dtype=np.float32)
        asph_alb[..., 0] = 0.21 + 0.10 * g_asph
        asph_alb[..., 1] = 0.26 + 0.11 * g_asph
        asph_alb[..., 2] = 0.32 + 0.12 * g_asph
        out["tartan"] = {
            "albedo": _save_jpeg(tex_dir, "tartan_alb", np.clip(asph_alb * 255.0, 0, 255).astype(np.uint8), 70),
            "normal": _save_jpeg(tex_dir, "tartan_nrm", _height_to_normal(g_asph, 2.4), 60),
        }

        # 3) Concrete pad (pale grey poured concrete)
        g_con = _tileable_fbm(res, [(6, 0.45), (18, 0.35), (48, 0.20)], 1120)
        con_alb = np.zeros((res, res, 3), dtype=np.float32)
        con_alb[..., 0] = 0.62 + 0.14 * g_con
        con_alb[..., 1] = 0.61 + 0.14 * g_con
        con_alb[..., 2] = 0.58 + 0.13 * g_con
        out["concrete"] = {
            "albedo": _save_jpeg(tex_dir, "concrete_alb", np.clip(con_alb * 255.0, 0, 255).astype(np.uint8), 70),
            "normal": _save_jpeg(tex_dir, "concrete_nrm", _height_to_normal(g_con, 2.0), 58),
        }

        # 4) Weathered Alpine larch timber planks
        yy = np.arange(res, dtype=np.float32)[:, None] / res
        xx = np.arange(res, dtype=np.float32)[None, :] / res
        grain = _tileable_fbm(res, [(4, 0.45), (16, 0.35), (48, 0.20)], 1130)
        plank = np.sin(xx * math.pi * 12.0) ** 2
        seam = np.clip(plank / 0.06, 0.0, 1.0)
        wood_alb = np.zeros((res, res, 3), dtype=np.float32)
        stripe = 0.5 + 0.5 * np.sin((yy * 14.0 + grain * 1.4) * math.pi * 2.0)
        wood_alb[..., 0] = (0.48 + 0.14 * grain - 0.06 * stripe) * (0.55 + 0.45 * seam)
        wood_alb[..., 1] = (0.31 + 0.10 * grain - 0.05 * stripe) * (0.55 + 0.45 * seam)
        wood_alb[..., 2] = (0.17 + 0.06 * grain - 0.03 * stripe) * (0.55 + 0.45 * seam)
        out["larch"] = {
            "albedo": _save_jpeg(tex_dir, "larch_alb", np.clip(wood_alb * 255.0, 0, 255).astype(np.uint8), 72),
            "normal": _save_jpeg(tex_dir, "larch_nrm", _height_to_normal(seam * 0.7 + grain * 0.3, 3.0), 60),
        }

        # 5) Woodchip playground mulch
        g_chip = _tileable_fbm(res, [(16, 0.35), (48, 0.40), (96, 0.25)], 1140)
        chip_alb = np.zeros((res, res, 3), dtype=np.float32)
        chip_alb[..., 0] = 0.44 + 0.22 * g_chip
        chip_alb[..., 1] = 0.29 + 0.15 * g_chip
        chip_alb[..., 2] = 0.14 + 0.09 * g_chip
        out["woodchip"] = {
            "albedo": _save_jpeg(tex_dir, "woodchip_alb", np.clip(chip_alb * 255.0, 0, 255).astype(np.uint8), 72),
            "normal": _save_jpeg(tex_dir, "woodchip_nrm", _height_to_normal(g_chip, 3.8), 60),
        }

        # 6) Garden soil / allotment bed
        g_soil = _tileable_fbm(res, [(10, 0.45), (28, 0.35), (64, 0.20)], 1150)
        soil_alb = np.zeros((res, res, 3), dtype=np.float32)
        soil_alb[..., 0] = 0.20 + 0.12 * g_soil
        soil_alb[..., 1] = 0.14 + 0.08 * g_soil
        soil_alb[..., 2] = 0.09 + 0.06 * g_soil
        out["soil"] = {
            "albedo": _save_jpeg(tex_dir, "soil_alb", np.clip(soil_alb * 255.0, 0, 255).astype(np.uint8), 70),
        }

        # 7) Slate shingle roof
        n_rows = 10
        sh_h = np.zeros((res, res), dtype=np.float32)
        sh_tone = np.zeros((res, res), dtype=np.float32)
        rng = np.random.default_rng(1160)
        for r in range(n_rows):
            r0, r1 = r / n_rows, (r + 1) / n_rows
            m = ((yy >= r0) & (yy < r1))[:, 0]
            px = ((xx + (r % 2) * 0.5) % 1.0) * 8.0
            sid = np.floor(px).astype(np.int32) % 8
            u = px - np.floor(px)
            v = (yy - r0) / (r1 - r0)
            edge = np.minimum(np.clip(np.minimum(u, 1.0 - u) / 0.08, 0.0, 1.0),
                              np.clip(v / 0.12, 0.0, 1.0))
            tlut = rng.uniform(0.84, 1.15, 8).astype(np.float32)
            sh_tone[m] = tlut[sid]
            sh_h[m] = (0.3 + 0.7 * edge)[m]
        g_sl = _tileable_fbm(res, [(16, 0.5), (48, 0.5)], 1161)
        slate_alb = np.zeros((res, res, 3), dtype=np.float32)
        slate_alb[..., 0] = (0.20 * sh_tone) * (0.85 + 0.30 * g_sl)
        slate_alb[..., 1] = (0.22 * sh_tone) * (0.85 + 0.30 * g_sl)
        slate_alb[..., 2] = (0.25 * sh_tone) * (0.85 + 0.30 * g_sl)
        out["slate"] = {
            "albedo": _save_jpeg(tex_dir, "slate_alb", np.clip(slate_alb * 255.0, 0, 255).astype(np.uint8), 70),
            "normal": _save_jpeg(tex_dir, "slate_nrm", _height_to_normal(sh_h * 0.8 + g_sl * 0.2, 3.6), 60),
        }

        # 8) Swiss Écopoint recycling signage plaques (VERRE / ALU / PET)
        def make_sign_tex(filename: str, label: str, bg_rgb: tuple[int, int, int], fg_rgb: tuple[int, int, int], border_rgb: tuple[int, int, int], cw: int = 256, ch: int = 128):
            canvas = np.zeros((ch, cw, 3), dtype=np.uint8)
            canvas[:, :] = bg_rgb
            canvas[:8, :] = border_rgb
            canvas[-8:, :] = border_rgb
            canvas[:, :8] = border_rgb
            canvas[:, -8:] = border_rgb
            sc = 6
            while sc > 1 and _text_width(label, sc, gap=1) > cw - 32:
                sc -= 1
            tw = _text_width(label, sc, gap=1)
            tx = (cw - tw) // 2
            ty = (ch - 7 * sc) // 2
            _draw_text(canvas, label, tx, ty, sc, fg_rgb, gap=1)
            return _save_jpeg(tex_dir, filename, canvas, 84)

        out["sign_verre"] = {"albedo": make_sign_tex("sign_verre", "VERRE", (22, 92, 46), (245, 248, 242), (225, 232, 220))}
        out["sign_alu"] = {"albedo": make_sign_tex("sign_alu", "ALU", (54, 72, 92), (245, 248, 252), (210, 220, 228))}
        out["sign_pet"] = {"albedo": make_sign_tex("sign_pet", "PET", (22, 72, 148), (250, 250, 244), (240, 210, 32))}
        out["sign_poste"] = {"albedo": make_sign_tex("sign_poste", "LA POSTE", (242, 198, 18), (22, 24, 28), (22, 24, 28), cw=384, ch=128)}
        out["sign_ecopoint"] = {"albedo": make_sign_tex("sign_ecopoint", "VERRE / ALU / PET", (28, 36, 32), (244, 246, 240), (46, 134, 72), cw=512, ch=128)}

        return out

    def _make_pbr_mat(name: str, tex_entry: dict[str, pathlib.Path] | None,
                      base_col=(0.8, 0.8, 0.8, 1.0), roughness=0.75, metallic=0.0,
                      alpha=1.0, emission=None, emission_strength=0.0):
        mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        nt = mat.node_tree
        bsdf = nt.nodes.get("Principled BSDF")
        bsdf.inputs["Roughness"].default_value = roughness
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Base Color"].default_value = base_col
        if alpha < 0.999:
            bsdf.inputs["Alpha"].default_value = alpha
            mat.blend_method = "BLEND" if hasattr(mat, "blend_method") else "BLEND"
        if emission is not None and emission_strength > 0.0:
            bsdf.inputs["Emission Color"].default_value = emission
            bsdf.inputs["Emission Strength"].default_value = emission_strength
        if tex_entry and "albedo" in tex_entry:
            t_alb = nt.nodes.new("ShaderNodeTexImage")
            t_alb.image = bpy.data.images.load(str(tex_entry["albedo"]), check_existing=True)
            t_alb.image.colorspace_settings.name = "sRGB"
            nt.links.new(t_alb.outputs["Color"], bsdf.inputs["Base Color"])
        if tex_entry and "normal" in tex_entry:
            t_nrm = nt.nodes.new("ShaderNodeTexImage")
            t_nrm.image = bpy.data.images.load(str(tex_entry["normal"]), check_existing=True)
            t_nrm.image.colorspace_settings.name = "Non-Color"
            nmap = nt.nodes.new("ShaderNodeNormalMap")
            nmap.inputs["Strength"].default_value = 0.80
            nt.links.new(t_nrm.outputs["Color"], nmap.inputs["Color"])
            nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])
        return mat

    def make_shared_mats(tex):
        return {
            "clay": _make_pbr_mat("ValaisClayCourt", tex["clay"], roughness=0.90),
            "tartan": _make_pbr_mat("SchoolyardTartan", tex["tartan"], roughness=0.82),
            "concrete": _make_pbr_mat("SwissConcrete", tex["concrete"], roughness=0.86),
            "larch": _make_pbr_mat("AlpineLarch", tex["larch"], roughness=0.78),
            "larch_dark": _make_pbr_mat("AlpineLarchDark", tex["larch"], base_col=(0.45, 0.30, 0.18, 1.0), roughness=0.84),
            "woodchip": _make_pbr_mat("WoodchipMulch", tex["woodchip"], roughness=0.96),
            "soil": _make_pbr_mat("AllotmentSoil", tex["soil"], roughness=0.96),
            "slate": _make_pbr_mat("SlateShingleRoof", tex["slate"], roughness=0.72),
            "sign_verre": _make_pbr_mat("SignVerre", tex["sign_verre"], roughness=0.45),
            "sign_alu": _make_pbr_mat("SignAlu", tex["sign_alu"], roughness=0.45),
            "sign_pet": _make_pbr_mat("SignPet", tex["sign_pet"], roughness=0.45),
            "sign_poste": _make_pbr_mat("SignLaPoste", tex["sign_poste"], roughness=0.40),
            "sign_ecopoint": _make_pbr_mat("SignEcopoint", tex["sign_ecopoint"], roughness=0.45),
            # Solid PBR materials
            "court_line": _make_pbr_mat("CourtLineWhite", None, base_col=(0.94, 0.94, 0.92, 1.0), roughness=0.68),
            "fence_green": _make_pbr_mat("FenceForestGreen", None, base_col=(0.032, 0.118, 0.052, 1.0), roughness=0.46, metallic=0.62),
            "windscreen": _make_pbr_mat("WindscreenGreen", None, base_col=(0.035, 0.145, 0.068, 1.0), roughness=0.86),
            "net_dark": _make_pbr_mat("CourtNetDark", None, base_col=(0.05, 0.05, 0.055, 1.0), roughness=0.82),
            "steel_galv": _make_pbr_mat("BrushedSteel", None, base_col=(0.68, 0.71, 0.74, 1.0), roughness=0.28, metallic=0.88),
            "anthracite": _make_pbr_mat("AnthraciteMetal", None, base_col=(0.09, 0.10, 0.115, 1.0), roughness=0.42, metallic=0.72),
            "hoop_orange": _make_pbr_mat("HoopOrange", None, base_col=(0.82, 0.22, 0.04, 1.0), roughness=0.38, metallic=0.35),
            "swiss_red": _make_pbr_mat("SwissAccentRed", None, base_col=(0.68, 0.05, 0.05, 1.0), roughness=0.48),
            "poste_yellow": _make_pbr_mat("LaPosteYellow", None, base_col=(0.94, 0.74, 0.04, 1.0), roughness=0.34, metallic=0.18),
            "slide_red": _make_pbr_mat("PlayTimberRed", None, base_col=(0.62, 0.14, 0.08, 1.0), roughness=0.65),
            "rubber_black": _make_pbr_mat("SwingSeatRubber", None, base_col=(0.06, 0.06, 0.065, 1.0), roughness=0.88),
            "barrel_blue": _make_pbr_mat("RainBarrelBlue", None, base_col=(0.06, 0.24, 0.48, 1.0), roughness=0.46),
            "shutter_green": _make_pbr_mat("ChaletShutterGreen", None, base_col=(0.08, 0.26, 0.12, 1.0), roughness=0.62),
            "hedge_laurel": _make_pbr_mat("LaurelHedge", None, base_col=(0.036, 0.155, 0.038, 1.0), roughness=0.86),
            "crop_leaf": _make_pbr_mat("GardenCropLeaf", None, base_col=(0.11, 0.30, 0.06, 1.0), roughness=0.82),
            "crop_tomato": _make_pbr_mat("GardenTomato", None, base_col=(0.72, 0.09, 0.06, 1.0), roughness=0.58),
            # Hard contract: untextured translucent glass named EXACTLY "window_glass" (alphaMode: BLEND)
            "window_glass": _make_pbr_mat("window_glass", None, base_col=(0.56, 0.71, 0.78, 0.34), roughness=0.08, metallic=0.06, alpha=0.34),
        }

    # -----------------------------------------------------------------------
    # Clean BMesh Builder (Blender Z-up -> glTF export_yup=True: (x, y, z) -> (x, z, -y))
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

        def _box_uv_face(self, f, uv_scale: float = 0.50):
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

        def add_box(self, center, size, rot_deg=(0, 0, 0), mat="concrete", uv_scale: float = 0.50):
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

        def add_cyl(self, center, r_bot: float, r_top: float, height: float, segs: int = 12,
                    rot_deg=(0, 0, 0), mat="steel_galv", uv_scale: float = 0.55):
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
                            mat="fence_green", uv_scale: float = 0.65):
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

        def add_foliage_blob(self, center, rx: float, ry: float, rz: float,
                             subdiv: int = 1, seed: int = 1, mat: str = "hedge_laurel"):
            rng = random.Random(seed)
            xf = Matrix.Translation(Vector(center))
            res = bmesh.ops.create_icosphere(self.bm, subdivisions=subdiv, radius=1.0)
            for v in res["verts"]:
                j = rng.uniform(0.84, 1.14)
                v.co = xf @ Vector((v.co.x * rx * j, v.co.y * ry * j, v.co.z * rz * j))
            faces = list({f for v in res["verts"] for f in v.link_faces})
            mi = self._mid(mat)
            self.bm.normal_update()
            for f in faces:
                if f.is_valid:
                    f.material_index = mi
                    self._box_uv_face(f, uv_scale=0.80)

        def add_outward_sign_quad(self, center, w: float, h: float, facing: str, mat: str):
            """Create a single-sided outward-facing graphic quad with exact UV orientation.
            facing='front' => normal (0, -1, 0) in Blender (+Z glTF).
            facing='back'  => normal (0, +1, 0) in Blender (-Z glTF), u flipped so text reads L->R.
            Asserts dot(normal, expected) > 0.99.
            """
            cx, cy, cz = center
            hw, hh = w * 0.5, h * 0.5
            if facing == "front":
                # Looking at -Y face from outside (-Y looking toward +Y): left is -X, right is +X
                pts = [
                    (cx - hw, cy, cz - hh),
                    (cx + hw, cy, cz - hh),
                    (cx + hw, cy, cz + hh),
                    (cx - hw, cy, cz + hh),
                ]
                uvs = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
                expected = Vector((0.0, -1.0, 0.0))
            elif facing == "back":
                # Looking at +Y face from outside (+Y looking toward -Y): left is +X, right is -X
                pts = [
                    (cx + hw, cy, cz - hh),
                    (cx - hw, cy, cz - hh),
                    (cx - hw, cy, cz + hh),
                    (cx + hw, cy, cz + hh),
                ]
                uvs = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
                expected = Vector((0.0, 1.0, 0.0))
            else:
                raise ValueError(f"Unsupported facing: {facing}")

            vs = [self.bm.verts.new(p) for p in pts]
            f = self.bm.faces.new(vs)
            f.material_index = self._mid(mat)
            for lp, uv in zip(f.loops, uvs):
                lp[self.uv_layer].uv = uv
            f.normal_update()
            dot = f.normal.dot(expected)
            if dot <= 0.99:
                raise RuntimeError(f"Sign quad normal check failed for {self.name}/{mat} ({facing}): dot={dot:.4f}")
            return f

        def finalize_and_export(self, out_path: pathlib.Path, recalc_normals: bool = False):
            # Never call recalc_face_normals when open single-sided graphic quads exist!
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
    # Prop 1: Swiss Clay Tennis Court (compact club court, -1.2 m skirt)
    # -----------------------------------------------------------------------
    def build_clay_tennis_court(mats, out_path: pathlib.Path):
        mb = MeshBuilder("swiss_clay_tennis_court", mats)
        # Concrete border slab (10.0 x 18.8 m), top at Z=+0.14, buried skirt down to Z=-1.20
        sx, sy = 10.0, 18.8
        z_top = 0.14
        z_bot = -1.20
        mb.add_box((0, 0, 0.5 * (z_top + z_bot)), (sx, sy, z_top - z_bot), mat="concrete", uv_scale=0.25)
        # Clay playing surface inset slightly inside concrete curb
        cx, cy = 9.4, 18.2
        mb.add_box((0, 0, z_top + 0.015), (cx, cy, 0.03), mat="clay", uv_scale=0.35)
        zl = z_top + 0.038

        # Crisp white court lines (thin raised 3D strips, never flickering z-fighting quads)
        lx, ly = 6.8, 15.2  # doubles width & baseline length
        sx_in = 5.1         # singles width
        sy_srv = 4.4        # service line distance from net
        lw = 0.075
        lh = 0.016
        # Baselines
        for sy_pos in (-ly * 0.5, ly * 0.5):
            mb.add_box((0, sy_pos, zl), (lx + lw, lw, lh), mat="court_line")
        # Doubles sidelines
        for sx_pos in (-lx * 0.5, lx * 0.5):
            mb.add_box((sx_pos, 0, zl), (lw, ly + lw, lh), mat="court_line")
        # Singles sidelines
        for sx_pos in (-sx_in * 0.5, sx_in * 0.5):
            mb.add_box((sx_pos, 0, zl), (lw, ly, lh), mat="court_line")
        # Service lines
        for sy_pos in (-sy_srv, sy_srv):
            mb.add_box((0, sy_pos, zl), (sx_in, lw, lh), mat="court_line")
        # Center service line & center marks
        mb.add_box((0, 0, zl), (lw, sy_srv * 2.0, lh), mat="court_line")
        for sy_pos in (-ly * 0.5 + 0.16, ly * 0.5 - 0.16):
            mb.add_box((0, sy_pos, zl), (lw, 0.28, lh), mat="court_line")

        # Net posts, taut dark mesh net, white headband & center strap
        for sx_pos in (-lx * 0.5 - 0.35, lx * 0.5 + 0.35):
            mb.add_cyl((sx_pos, 0, z_top + 0.56), 0.055, 0.055, 1.12, segs=10, mat="fence_green")
            mb.add_cyl((sx_pos, 0, z_top + 1.14), 0.068, 0.052, 0.06, segs=10, mat="steel_galv")
        net_w = lx + 0.70
        mb.add_box((0, 0, z_top + 0.50), (net_w, 0.035, 0.88), mat="net_dark")
        mb.add_box((0, 0, z_top + 0.96), (net_w, 0.055, 0.08), mat="court_line")
        mb.add_box((0, 0, z_top + 0.49), (0.06, 0.075, 0.94), mat="court_line")

        # Perimeter dark-green fence posts + top rail + windscreen banners at both baselines
        fx, fy = sx * 0.5 - 0.18, sy * 0.5 - 0.18
        fh = 2.65
        post_xs = [-fx, -fx * 0.5, 0.0, fx * 0.5, fx]
        post_ys = [-fy, -fy * 0.62, -fy * 0.26, fy * 0.26, fy * 0.62, fy]
        for px in post_xs:
            for py in (-fy, fy):
                mb.add_cyl((px, py, z_top + fh * 0.5), 0.042, 0.042, fh, segs=8, mat="fence_green")
        for py in post_ys[1:-1]:
            for px in (-fx, fx):
                mb.add_cyl((px, py, z_top + fh * 0.5), 0.042, 0.042, fh, segs=8, mat="fence_green")
        # Top & mid rails
        for z_r in (z_top + fh, z_top + fh * 0.52):
            for py in (-fy, fy):
                mb.add_box((0, py, z_r), (fx * 2.0, 0.05, 0.05), mat="fence_green")
            for px in (-fx, fx):
                mb.add_box((px, 0, z_r), (0.05, fy * 2.0, 0.05), mat="fence_green")
        # Windscreen banners along both baselines
        for py in (-fy + 0.04, fy - 0.04):
            mb.add_box((0, py, z_top + 1.05), (fx * 1.92, 0.03, 1.55), mat="windscreen")

        # Wooden umpire chair beside net post (+X side)
        ux = lx * 0.5 + 0.85
        for dx in (-0.30, 0.30):
            for dy in (-0.32, 0.32):
                mb.add_box((ux + dx, dy, z_top + 0.82), (0.07, 0.07, 1.64), mat="larch")
        mb.add_box((ux, 0, z_top + 1.60), (0.68, 0.66, 0.07), mat="larch")
        mb.add_box((ux + 0.30, 0, z_top + 1.95), (0.07, 0.66, 0.62), mat="larch")
        mb.add_box((ux - 0.30, 0, z_top + 1.90), (0.08, 0.68, 0.06), mat="larch")
        # Access ladder rungs
        for rz in (0.38, 0.72, 1.06, 1.36):
            mb.add_box((ux - 0.32, 0, z_top + rz), (0.06, 0.56, 0.05), mat="larch_dark")

        mb.finalize_and_export(out_path, recalc_normals=True)

    # -----------------------------------------------------------------------
    # Prop 2: Schoolyard Multisport Court (-1.2 m skirt)
    # -----------------------------------------------------------------------
    def build_multisport_court(mats, out_path: pathlib.Path):
        mb = MeshBuilder("schoolyard_multisport_court", mats)
        sx, sy = 9.0, 15.0
        z_top = 0.14
        z_bot = -1.20
        mb.add_box((0, 0, 0.5 * (z_top + z_bot)), (sx, sy, z_top - z_bot), mat="concrete", uv_scale=0.25)
        mb.add_box((0, 0, z_top + 0.015), (sx - 0.44, sy - 0.44, 0.03), mat="tartan", uv_scale=0.32)
        zl = z_top + 0.038

        # Painted white markings
        px, py = sx - 1.3, sy - 1.3
        lw, lh = 0.075, 0.016
        for sy_pos in (-py * 0.5, py * 0.5):
            mb.add_box((0, sy_pos, zl), (px + lw, lw, lh), mat="court_line")
        for sx_pos in (-px * 0.5, px * 0.5):
            mb.add_box((sx_pos, 0, zl), (lw, py + lw, lh), mat="court_line")
        # Center line + octagon circle approximation
        mb.add_box((0, 0, zl), (px, lw, lh), mat="court_line")
        segs = 16
        rc = 1.35
        for i in range(segs):
            a0 = i * (2.0 * math.pi / segs)
            a1 = (i + 1) * (2.0 * math.pi / segs)
            mx = 0.5 * rc * (math.cos(a0) + math.cos(a1))
            my = 0.5 * rc * (math.sin(a0) + math.sin(a1))
            seg_len = rc * 2.0 * math.sin(math.pi / segs) + 0.04
            ang = math.degrees(0.5 * (a0 + a1) + math.pi * 0.5)
            mb.add_box((mx, my, zl), (seg_len, lw, lh), rot_deg=(0, 0, ang), mat="court_line")

        # Twin basketball stanchions + mini futsal/handball goals at both ends
        for sgn in (-1.0, 1.0):
            by = sgn * (sy * 0.5 - 0.52)
            # Goal frame (3.0m wide x 1.9m high)
            gw, gh, gd = 3.0, 1.85, 0.72
            for gx in (-gw * 0.5, gw * 0.5):
                mb.add_cyl((gx, by - sgn * 0.12, z_top + gh * 0.5), 0.048, 0.048, gh, segs=8, mat="court_line")
                mb.add_cyl((gx, by + sgn * gd * 0.45, z_top + gh * 0.45), 0.036, 0.036, gh * 0.92, segs=8, mat="steel_galv")
                mb.add_cyl_between((gx, by - sgn * 0.12, z_top + gh), (gx, by + sgn * gd * 0.45, z_top + gh * 0.88), 0.036, 0.036, mat="steel_galv")
                mb.add_cyl_between((gx, by - sgn * 0.12, z_top + 0.08), (gx, by + sgn * gd * 0.45, z_top + 0.08), 0.036, 0.036, mat="steel_galv")
            mb.add_box((0, by - sgn * 0.12, z_top + gh), (gw + 0.08, 0.09, 0.09), mat="court_line")
            mb.add_box((0, by + sgn * gd * 0.42, z_top + gh * 0.45), (gw, 0.035, gh * 0.88), mat="net_dark")

            # Basketball stanchion centered above the goal
            mb.add_box((0, by + sgn * 0.42, z_top + 1.90), (0.14, 0.14, 3.80), mat="anthracite")
            mb.add_box((0, by - sgn * 0.06, z_top + 3.45), (0.12, 0.96, 0.12), mat="anthracite")
            # Backboard
            bb_y = by - sgn * 0.54
            mb.add_box((0, bb_y, z_top + 3.45), (1.58, 0.06, 1.05), mat="court_line")
            mb.add_box((0, bb_y - sgn * 0.036, z_top + 3.22), (0.58, 0.02, 0.44), mat="swiss_red")
            # Hoop ring
            ry = bb_y - sgn * 0.36
            rz = z_top + 3.05
            for i in range(10):
                a0 = i * (2.0 * math.pi / 10)
                a1 = (i + 1) * (2.0 * math.pi / 10)
                hx = 0.24 * 0.5 * (math.cos(a0) + math.cos(a1))
                hy = ry + 0.24 * 0.5 * (math.sin(a0) + math.sin(a1))
                ang = math.degrees(0.5 * (a0 + a1) + math.pi * 0.5)
                mb.add_box((hx, hy, rz), (0.17, 0.035, 0.035), rot_deg=(0, 0, ang), mat="hoop_orange")

        # Low corner bollards
        for sx_p in (-sx * 0.5 + 0.22, sx * 0.5 - 0.22):
            for sy_p in (-sy * 0.5 + 0.22, sy * 0.5 - 0.22):
                mb.add_cyl((sx_p, sy_p, z_top + 0.45), 0.06, 0.055, 0.90, segs=8, mat="anthracite")

        mb.finalize_and_export(out_path, recalc_normals=True)

    # -----------------------------------------------------------------------
    # Prop 3: Swiss School Play Structure (tower, slide, twin swings, -1.0 m skirt)
    # -----------------------------------------------------------------------
    def build_play_structure(mats, out_path: pathlib.Path):
        mb = MeshBuilder("swiss_school_play_structure", mats)
        sx, sy = 6.8, 5.2
        z_top = 0.12
        z_bot = -1.00
        # Timber-edged woodchip pit with buried skirt
        mb.add_box((0, 0, 0.5 * (z_top + z_bot)), (sx, sy, z_top - z_bot), mat="larch_dark", uv_scale=0.45)
        mb.add_box((0, 0, z_top + 0.015), (sx - 0.36, sy - 0.36, 0.03), mat="woodchip", uv_scale=0.55)
        # Raised timber border curbs
        for py in (-sy * 0.5 + 0.10, sy * 0.5 - 0.10):
            mb.add_box((0, py, z_top + 0.10), (sx, 0.20, 0.20), mat="larch")
        for px in (-sx * 0.5 + 0.10, sx * 0.5 - 0.10):
            mb.add_box((px, 0, z_top + 0.10), (0.20, sy - 0.38, 0.20), mat="larch")

        # Climbing tower on left side (-1.75, 0.0)
        tx, ty = -1.75, 0.0
        tw = 1.65
        deck_z = z_top + 1.45
        for dx in (-tw * 0.5, tw * 0.5):
            for dy in (-tw * 0.5, tw * 0.5):
                mb.add_box((tx + dx, ty + dy, z_top + 1.62), (0.14, 0.14, 3.24), mat="larch")
        mb.add_box((tx, ty, deck_z), (tw + 0.16, tw + 0.16, 0.12), mat="larch_dark")
        # Balustrade rails
        for sgn in (-1.0, 1.0):
            mb.add_box((tx, ty + sgn * tw * 0.5, deck_z + 0.72), (tw, 0.08, 0.09), mat="slide_red")
            mb.add_box((tx, ty + sgn * tw * 0.5, deck_z + 0.40), (tw, 0.07, 0.08), mat="larch")
        # Pitched cedar-shingle gable roof
        for sgn in (-1.0, 1.0):
            mb.add_box((tx, ty + sgn * 0.62, deck_z + 2.02), (tw + 0.62, 1.38, 0.11),
                       rot_deg=(sgn * -28.0, 0, 0), mat="slate", uv_scale=0.65)
        mb.add_box((tx, ty, deck_z + 2.34), (tw + 0.68, 0.16, 0.12), mat="larch_dark")

        # Stainless steel slide exiting toward front (-Y)
        mb.add_box((tx, ty - 1.68, z_top + 0.78), (0.68, 2.05, 0.08), rot_deg=(36.0, 0, 0), mat="steel_galv")
        for sx_p in (tx - 0.36, tx + 0.36):
            mb.add_box((sx_p, ty - 1.68, z_top + 0.88), (0.07, 2.05, 0.18), rot_deg=(36.0, 0, 0), mat="slide_red")

        # Climbing ladder on back (+Y)
        for dx in (-0.36, 0.36):
            mb.add_cyl_between((tx + dx, ty + tw * 0.5 + 0.75, z_top + 0.04), (tx + dx, ty + tw * 0.5 + 0.04, deck_z), 0.045, 0.045, mat="larch")
        for k in range(5):
            t = (k + 1) / 6.0
            ry = ty + tw * 0.5 + 0.75 * (1.0 - t)
            rz = z_top + 0.04 + t * (deck_z - z_top)
            mb.add_box((tx, ry, rz), (0.76, 0.06, 0.05), mat="steel_galv")

        # Twin-bay swing A-frame on right side (+0.95..+2.85)
        sx0, sx1 = -0.35, 2.85
        beam_z = z_top + 2.38
        mb.add_box((0.5 * (sx0 + sx1), 0.0, beam_z), (sx1 - sx0 + 0.25, 0.16, 0.16), mat="larch")
        for px in (sx0, sx1):
            for sy_s in (-1.0, 1.0):
                mb.add_cyl_between((px, sy_s * 1.18, z_top + 0.02), (px, 0.0, beam_z), 0.065, 0.058, mat="larch")
        # Two swings with steel chains & rubber seats
        for cx in (0.70, 1.85):
            for dx in (-0.24, 0.24):
                mb.add_cyl_between((cx + dx, 0.0, beam_z - 0.08), (cx + dx, 0.0, z_top + 0.58), 0.014, 0.014, mat="steel_galv")
            mb.add_box((cx, 0.0, z_top + 0.56), (0.54, 0.24, 0.05), mat="rubber_black")

        mb.finalize_and_export(out_path, recalc_normals=True)

    # -----------------------------------------------------------------------
    # Prop 4: Valais Schrebergarten Allotment Shed & Raised Beds (-1.0 m skirt)
    # -----------------------------------------------------------------------
    def build_allotment_shed_garden(mats, out_path: pathlib.Path):
        mb = MeshBuilder("suburban_allotment_shed_garden", mats)
        sx, sy = 5.6, 4.8
        z_top = 0.12
        z_bot = -1.00
        mb.add_box((0, 0, 0.5 * (z_top + z_bot)), (sx, sy, z_top - z_bot), mat="concrete", uv_scale=0.35)
        mb.add_box((0, 0, z_top + 0.012), (sx - 0.28, sy - 0.28, 0.024), mat="soil", uv_scale=0.55)

        # Timber garden chalet-shed in back-left quadrant
        shx, shy = -1.10, 0.85
        sw, sd, sh = 2.65, 2.20, 2.15
        mb.add_box((shx, shy, z_top + sh * 0.5), (sw, sd, sh), mat="larch", uv_scale=0.55)
        # Gable roof with generous alpine eaves
        for sgn in (-1.0, 1.0):
            mb.add_box((shx, shy + sgn * 0.72, z_top + sh + 0.40), (sw + 0.56, 1.56, 0.10),
                       rot_deg=(sgn * -26.0, 0, 0), mat="slate", uv_scale=0.65)
        mb.add_box((shx, shy, z_top + sh + 0.74), (sw + 0.62, 0.15, 0.11), mat="larch_dark")

        # Timber door on front (-Y) face
        mb.add_box((shx - 0.55, shy - sd * 0.5 - 0.03, z_top + 0.92), (0.78, 0.06, 1.82), mat="larch_dark")
        mb.add_box((shx - 0.28, shy - sd * 0.5 - 0.08, z_top + 0.92), (0.06, 0.08, 0.12), mat="steel_galv")

        # Shuttered window with untextured translucent "window_glass" (alphaMode: BLEND)
        wx, wy, wz = shx + 0.62, shy - sd * 0.5 - 0.02, z_top + 1.25
        mb.add_box((wx, wy, wz), (0.68, 0.03, 0.68), mat="window_glass")
        mb.add_box((wx, wy - 0.02, wz + 0.34), (0.74, 0.06, 0.06), mat="larch_dark")
        mb.add_box((wx, wy - 0.02, wz - 0.34), (0.78, 0.09, 0.06), mat="larch_dark")
        for sgn in (-1.0, 1.0):
            mb.add_box((wx + sgn * 0.48, wy - 0.03, wz), (0.24, 0.05, 0.70), mat="shutter_green")

        # Blue rain barrel beside shed corner
        mb.add_cyl((shx + sw * 0.5 + 0.42, shy + 0.55, z_top + 0.48), 0.30, 0.32, 0.96, segs=12, mat="barrel_blue")
        mb.add_cyl((shx + sw * 0.5 + 0.14, shy + 0.55, z_top + 1.55), 0.035, 0.035, 1.20, segs=8, mat="steel_galv")

        # Two raised timber vegetable beds with leafy crops & bean trellises
        for idx, (bx, by) in enumerate(((1.45, -0.75), (-0.75, -1.25))):
            bw, bd, bh = 1.95, 1.15, 0.36
            mb.add_box((bx, by, z_top + bh * 0.5), (bw, bd, bh), mat="larch_dark")
            mb.add_box((bx, by, z_top + bh + 0.01), (bw - 0.14, bd - 0.14, 0.04), mat="soil")
            for k in range(4):
                cx = bx - 0.60 + k * 0.40
                mb.add_foliage_blob((cx, by - 0.22, z_top + bh + 0.16), 0.16, 0.15, 0.14, subdiv=1, seed=200 + idx * 10 + k, mat="crop_leaf")
                mb.add_foliage_blob((cx, by + 0.22, z_top + bh + 0.18), 0.15, 0.14, 0.16, subdiv=1, seed=300 + idx * 10 + k, mat="crop_leaf")
                if k % 2 == 0:
                    mb.add_cyl((cx, by + 0.22, z_top + bh + 0.24), 0.045, 0.038, 0.07, segs=6, mat="crop_tomato")
            if idx == 0:
                # Bean trellis frame on back bed
                for px in (bx - 0.80, bx + 0.80):
                    mb.add_cyl((px, by + 0.42, z_top + bh + 0.65), 0.025, 0.022, 1.30, segs=6, mat="larch")
                for rz in (0.45, 0.85, 1.20):
                    mb.add_box((bx, by + 0.42, z_top + bh + rz), (1.65, 0.03, 0.03), mat="larch")

        # Low wooden corner fence posts
        for px in (-sx * 0.5 + 0.12, sx * 0.5 - 0.12):
            for py in (-sy * 0.5 + 0.12, sy * 0.5 - 0.12):
                mb.add_box((px, py, z_top + 0.42), (0.09, 0.09, 0.84), mat="larch")

        mb.finalize_and_export(out_path, recalc_normals=True)

    # -----------------------------------------------------------------------
    # Prop 5: Swiss Municipal Écopoint / Molok Recycling Cluster (-1.0 m skirt)
    # -----------------------------------------------------------------------
    def build_ecopoint_recycling(mats, out_path: pathlib.Path):
        mb = MeshBuilder("swiss_ecopoint_recycling", mats)
        sx, sy = 5.2, 2.6
        z_top = 0.12
        z_bot = -1.00
        mb.add_box((0, 0, 0.5 * (z_top + z_bot)), (sx, sy, z_top - z_bot), mat="concrete", uv_scale=0.40)

        # 3 Molok semi-underground brushed-steel/forest-green containers
        specs = [
            (-1.55, "sign_verre", "fence_green"),
            (0.00,  "sign_alu",   "anthracite"),
            (1.55,  "sign_pet",   "fence_green"),
        ]
        for cx, sign_mat, lid_mat in specs:
            mb.add_cyl((cx, 0.10, z_top + 0.56), 0.58, 0.58, 1.12, segs=16, mat="steel_galv")
            mb.add_cyl((cx, 0.10, z_top + 1.18), 0.62, 0.54, 0.18, segs=16, mat=lid_mat)
            mb.add_cyl((cx, 0.10, z_top + 1.32), 0.54, 0.28, 0.16, segs=14, mat="anthracite")
            # Deposit chute slot collar facing front (-Y)
            mb.add_box((cx, -0.44, z_top + 1.02), (0.36, 0.16, 0.22), mat="anthracite")
            # Outward single-sided signage plaques (front -Y and back +Y with flipped U)
            mb.add_box((cx, -0.53, z_top + 0.72), (0.64, 0.04, 0.34), mat="anthracite")
            mb.add_outward_sign_quad((cx, -0.555, z_top + 0.72), 0.58, 0.29, facing="front", mat=sign_mat)
            mb.add_box((cx, 0.70, z_top + 0.72), (0.64, 0.04, 0.34), mat="anthracite")
            mb.add_outward_sign_quad((cx, 0.725, z_top + 0.72), 0.58, 0.29, facing="back", mat=sign_mat)

        # Header information board behind center container
        mb.add_cyl((-0.90, 0.96, z_top + 0.98), 0.045, 0.045, 1.96, segs=8, mat="anthracite")
        mb.add_cyl((0.90, 0.96, z_top + 0.98), 0.045, 0.045, 1.96, segs=8, mat="anthracite")
        mb.add_box((0.0, 0.96, z_top + 1.82), (2.06, 0.07, 0.54), mat="anthracite")
        mb.add_outward_sign_quad((0.0, 0.922, z_top + 1.82), 1.96, 0.46, facing="front", mat="sign_ecopoint")
        mb.add_outward_sign_quad((0.0, 0.998, z_top + 1.82), 1.96, 0.46, facing="back", mat="sign_ecopoint")

        # Low concrete/steel bumper bollards on front corners
        for bx in (-sx * 0.5 + 0.24, sx * 0.5 - 0.24):
            mb.add_cyl((bx, -sy * 0.5 + 0.24, z_top + 0.38), 0.065, 0.060, 0.76, segs=8, mat="anthracite")

        # CRITICAL: recalc_normals=False so open outward sign quads keep exact verified normals!
        mb.finalize_and_export(out_path, recalc_normals=False)

    # -----------------------------------------------------------------------
    # Prop 6: Suburban Pergola, Laurel Hedge & LA POSTE Mailbox Cluster (-1.0 m skirt)
    # -----------------------------------------------------------------------
    def build_pergola_mailbox_cluster(mats, out_path: pathlib.Path):
        mb = MeshBuilder("suburban_pergola_mailbox_cluster", mats)
        sx, sy = 5.4, 3.2
        z_top = 0.12
        z_bot = -1.00
        mb.add_box((0, 0, 0.5 * (z_top + z_bot)), (sx, sy, z_top - z_bot), mat="concrete", uv_scale=0.40)

        # Clipped laurel hedgerow along back edge (+Y)
        for i in range(6):
            hx = -2.15 + i * 0.86
            mb.add_box((hx, 1.18, z_top + 0.62), (0.88, 0.56, 1.24), mat="hedge_laurel", uv_scale=0.75)
            mb.add_foliage_blob((hx, 1.18, z_top + 1.18), 0.46, 0.34, 0.26, subdiv=1, seed=500 + i, mat="hedge_laurel")

        # Weathered timber garden pergola on left/center (-0.75, -0.05)
        px0, px1 = -2.30, 0.80
        py0, py1 = -0.95, 0.85
        ph = 2.42
        for px in (px0, px1):
            for py in (py0, py1):
                mb.add_box((px, py, z_top + ph * 0.5), (0.14, 0.14, ph), mat="larch")
        for py in (py0, py1):
            mb.add_box((0.5 * (px0 + px1), py, z_top + ph + 0.08), (px1 - px0 + 0.48, 0.14, 0.16), mat="larch_dark")
        for k in range(7):
            rx = px0 - 0.10 + k * ((px1 - px0 + 0.20) / 6.0)
            mb.add_box((rx, 0.5 * (py0 + py1), z_top + ph + 0.21), (0.08, py1 - py0 + 0.48, 0.11), mat="larch")

        # Slatted timber bench beneath pergola
        mb.add_box((-0.75, 0.15, z_top + 0.46), (1.85, 0.46, 0.06), mat="larch")
        mb.add_box((-0.75, 0.34, z_top + 0.78), (1.85, 0.06, 0.42), mat="larch")
        for bx in (-1.52, 0.02):
            mb.add_box((bx, 0.15, z_top + 0.23), (0.08, 0.44, 0.46), mat="anthracite")

        # Swiss LA POSTE yellow/anthracite residential letterbox stand on right (+1.85)
        mx, my = 1.85, -0.10
        mb.add_cyl((mx - 0.42, my, z_top + 0.78), 0.042, 0.042, 1.56, segs=8, mat="anthracite")
        mb.add_cyl((mx + 0.42, my, z_top + 0.78), 0.042, 0.042, 1.56, segs=8, mat="anthracite")
        mb.add_box((mx, my, z_top + 1.08), (1.10, 0.38, 0.76), mat="poste_yellow")
        mb.add_box((mx, my, z_top + 1.49), (1.18, 0.44, 0.06), mat="anthracite")
        # Individual anthracite letter slots (3 columns x 2 rows)
        for col in (-0.34, 0.0, 0.34):
            for row in (0.94, 1.24):
                mb.add_box((mx + col, my - 0.20, z_top + row), (0.28, 0.03, 0.05), mat="anthracite")
        # Outward-facing LA POSTE signage plaques (front -Y and back +Y)
        mb.add_box((mx, my, z_top + 1.66), (0.94, 0.06, 0.28), mat="anthracite")
        mb.add_outward_sign_quad((mx, my - 0.035, z_top + 1.66), 0.88, 0.24, facing="front", mat="sign_poste")
        mb.add_outward_sign_quad((mx, my + 0.035, z_top + 1.66), 0.88, 0.24, facing="back", mat="sign_poste")

        mb.finalize_and_export(out_path, recalc_normals=False)

    # -----------------------------------------------------------------------
    # Render Beauty Inspection Sheet (all 6 GLBs laid out on a neutral studio floor)
    # -----------------------------------------------------------------------
    def render_beauty_sheet(glb_dir: pathlib.Path, out_png: pathlib.Path) -> None:
        bpy.ops.wm.read_factory_settings(use_empty=True)
        sc = bpy.context.scene
        sc.render.engine = "BLENDER_WORKBENCH"
        sc.render.resolution_x = 1920
        sc.render.resolution_y = 1080
        sc.render.resolution_percentage = 100
        sc.render.image_settings.file_format = "PNG"
        sc.display.shading.light = "STUDIO"
        sc.display.shading.color_type = "TEXTURE"
        sc.display.shading.show_shadows = True
        sc.display.shading.show_cavity = True

        # Ground reference grid plane at Z=0
        bpy.ops.mesh.primitive_plane_add(size=80.0, location=(0, 0, 0))
        g_obj = bpy.context.active_object
        gm = bpy.data.materials.new("StudioFloor")
        gm.use_nodes = True
        gm.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.36, 0.42, 0.34, 1.0)
        g_obj.data.materials.append(gm)

        # Layout 3x2 grid
        positions = [
            (-11.0,  6.5, 0.0),
            (  1.5,  6.5, 0.0),
            ( 13.5,  6.5, 0.0),
            (-10.0, -7.5, 0.0),
            ( -0.5, -7.5, 0.0),
            (  8.5, -7.5, 0.0),
        ]
        for name, (px, py, pz) in zip(PROP_NAMES, positions):
            before = set(bpy.data.objects)
            bpy.ops.import_scene.gltf(filepath=str(glb_dir / f"{name}.glb"))
            added = [o for o in bpy.data.objects if o not in before]
            for o in added:
                if o.parent is None:
                    o.location = (o.location.x + px, o.location.y + py, o.location.z + pz)

        # Three-quarter angled camera
        cam_data = bpy.data.cameras.new("Cam")
        cam_data.lens = 36.0
        cam_obj = bpy.data.objects.new("Cam", cam_data)
        sc.collection.objects.link(cam_obj)
        cam_obj.location = (1.5, -31.0, 22.0)
        direction = Vector((1.0, 0.0, 1.0)) - cam_obj.location
        cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
        sc.camera = cam_obj

        sc.render.filepath = str(out_png)
        bpy.ops.render.render(write_still=True)

    # Execute texture bake + 6 GLB builds + audit + beauty sheet
    with tempfile.TemporaryDirectory(prefix="w11b_tex_") as td:
        tex_dir = pathlib.Path(td)
        tex = generate_textures(tex_dir)
        mats = make_shared_mats(tex)

        builders = [
            ("swiss_clay_tennis_court", build_clay_tennis_court),
            ("schoolyard_multisport_court", build_multisport_court),
            ("swiss_school_play_structure", build_play_structure),
            ("suburban_allotment_shed_garden", build_allotment_shed_garden),
            ("swiss_ecopoint_recycling", build_ecopoint_recycling),
            ("suburban_pergola_mailbox_cluster", build_pergola_mailbox_cluster),
        ]
        total_bytes = 0
        print("=== W11-B GLB Build & Audit ===")
        for name, fn in builders:
            gp = out_dir / f"{name}.glb"
            fn(mats, gp)
            st = audit_glb(gp)
            total_bytes += st["bytes"]
            print(f"  {st['name']}.glb: {st['bytes']:,} bytes ({st['bytes']/1024:.1f} KiB), "
                  f"{st['tris']} tris, {st['materials']} mats, {st['images']} imgs, mimes={st['mimes']}")
        print(f"  TOTAL: {total_bytes:,} bytes ({total_bytes / (1024*1024):.3f} MiB) "
              f"[budget <= {MAX_TOTAL_GLB_BYTES / (1024*1024):.2f} MiB]")
        if total_bytes > MAX_TOTAL_GLB_BYTES:
            raise RuntimeError(f"Pack exceeds 1.35 MiB budget: {total_bytes:,} > {MAX_TOTAL_GLB_BYTES:,}")

    if preview_dir is not None:
        sheet = preview_dir / "w11b_beauty_sheet.png"
        render_beauty_sheet(out_dir, sheet)
        print(f"  Beauty sheet rendered: {sheet}")


# ===========================================================================
# PART 2: GROUNDED OUTER SION PLACEMENT GENERATOR (runs in sion-venv Python)
# ===========================================================================

def _place_in_venv(out_dir: pathlib.Path) -> None:
    import numpy as np
    import imagecodecs

    sys.path.insert(0, str(REPO_ROOT / "tools" / "maps" / "sion" / "kits"))
    import place_curated_props as pcp

    # 1) Audit every GLB file & read exact GLB XZ/Y bounds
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
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.35 MiB budget!")

    # 2) Decode exact heightmap_05m.u16z matching SionMapLoader.SampleBaseDemBilinear bit-for-bit!
    raw = (SION_MAP_DIR / "heightmap_05m.u16z").read_bytes()
    magic, ver, gr, min_y, scale, _ = struct.unpack_from("<4sIIffI", raw, 0)
    if magic != b"RDHM" or ver != 2:
        raise RuntimeError(f"Unexpected heightmap_05m.u16z format: {magic} v{ver}")
    zz = np.frombuffer(zlib.decompress(raw[24:]), dtype="<u2").reshape(gr, gr)
    diff = ((zz.astype(np.int32) >> 1) ^ -(zz.astype(np.int32) & 1)).astype(np.int64)
    col0 = np.cumsum(diff[:, 0]) & 0xFFFF
    q = np.empty((gr, gr), dtype=np.int64)
    q[:, 0] = col0
    q[:, 1:] = (col0[:, None] + np.cumsum(diff[:, 1:], axis=1)) & 0xFFFF
    hm = (min_y + q.astype(np.float32) * scale).astype(np.float32)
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
        return (x + lx * c + lz * s, z - lx * s + lz * c)

    def sample_key_pts(x: float, z: float, yaw_deg: float,
                       xmin: float, xmax: float, zmin: float, zmax: float) -> list[tuple[float, float]]:
        xm, zm = 0.5 * (xmin + xmax), 0.5 * (zmin + zmax)
        return [_local_to_world(x, z, yaw_deg, lx, lz)
                for lx in (xmin, xm, xmax) for lz in (zmin, zm, zmax)]

    def sample_dense_grid_pts(x: float, z: float, yaw_deg: float,
                              xmin: float, xmax: float, zmin: float, zmax: float,
                              grid_step: float = 0.5) -> list[tuple[float, float]]:
        nx = max(2, int(math.ceil((xmax - xmin) / grid_step)))
        nz = max(2, int(math.ceil((zmax - zmin) / grid_step)))
        xs = np.linspace(xmin, xmax, nx + 1)
        zs = np.linspace(zmin, zmax, nz + 1)
        return [_local_to_world(x, z, yaw_deg, float(lx), float(lz)) for lx in xs for lz in zs]

    # 3) Surface mask (water alpha pixels!)
    smask = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface_mask.png"))
    mh, mw = smask.shape[:2]

    def water_alpha_radius(x: float, z: float, rad: float = 5.0) -> bool:
        if smask.shape[2] < 4:
            return False
        step = 3072.0 / mw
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

    # 4) Spatial indexes: buildings_cga.bin, streets_sion.rstr, tracks_sion.rdtk, crossings_sion.json, trees_sion.bin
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

    # ALL props_sion.rdpr entries (including k == 0 vineyard trellis rows!)
    rdpr_raw = (SION_MAP_DIR / "props_sion.rdpr").read_bytes()
    rp_magic, rp_ver, _rp_kinds, rp_cnt, rp_cbytes, _rp_crc = struct.unpack_from("<4sIIIII", rdpr_raw, 0)
    if rp_magic != b"RDPR" or rp_ver != 1:
        raise RuntimeError(f"Unsupported props_sion.rdpr header: {rp_magic} v{rp_ver}")
    rp_unp = zlib.decompress(rdpr_raw[24:24 + rp_cbytes])
    rdpr_grid: dict[tuple[int, int], list[tuple[float, float, int]]] = {}
    rdpr_trellis_cnt = 0
    for i in range(rp_cnt):
        rk, _rtx, _rtz, _rvf, rx, _ry, rz, _ryaw, _rsc = struct.unpack_from("<4B5f", rp_unp, i * 24)
        if rk == 0:
            rdpr_trellis_cnt += 1
        rdpr_grid.setdefault((int(math.floor(rx / 20.0)), int(math.floor(rz / 20.0))), []).append((rx, rz, rk))
    print(f"  Loaded props_sion.rdpr: {rp_cnt:,} entries ({rdpr_trellis_cnt:,} vineyard trellis k==0)")

    def _pt_to_cand_obb_dist(wx: float, wz: float, cx: float, cz: float, yaw_deg: float,
                             xmin: float, xmax: float, zmin: float, zmax: float) -> float:
        yr = math.radians(yaw_deg)
        c, s = math.cos(yr), math.sin(yr)
        dx, dz = wx - cx, wz - cz
        lx = dx * c - dz * s
        lz = dx * s + dz * c
        return math.hypot(max(0.0, xmin - lx, lx - xmax), max(0.0, zmin - lz, lz - zmax))

    def min_rdpr_obb_dist(cx: float, cz: float, yaw_deg: float,
                          xmin: float, xmax: float, zmin: float, zmax: float,
                          rad: float, pad: float = 4.0) -> float:
        reach = rad + pad
        gx0 = int(math.floor((cx - reach) / 20.0))
        gx1 = int(math.floor((cx + reach) / 20.0))
        gz0 = int(math.floor((cz - reach) / 20.0))
        gz1 = int(math.floor((cz + reach) / 20.0))
        best = 999.0
        for gx in range(gx0, gx1 + 1):
            for gz in range(gz0, gz1 + 1):
                for rx, rz, _rk in rdpr_grid.get((gx, gz), ()):
                    d = _pt_to_cand_obb_dist(rx, rz, cx, cz, yaw_deg, xmin, xmax, zmin, zmax)
                    if d < best:
                        best = d
        return best

    # ALL prior curated manifests (props + landmarks + sion_curated_placements.json)
    _WIDE_PROP_TOKENS = ("turboprop", "heli", "carport", "glider", "crane", "hangar", "helipad")
    exist_grid: dict[tuple[int, int], list[tuple[float, float, float, str]]] = {}
    exist_manifests = 0
    exist_count = 0
    for p in sorted(KITS_DIR.rglob("placements.json")) + [KITS_DIR / "sion_curated_placements.json"]:
        if p.parent == out_dir or not p.exists():
            continue
        exist_manifests += 1
        data = json.loads(p.read_text(encoding="utf-8"))
        items = data if isinstance(data, list) else data.get("placements", [])
        for it in items:
            if "x" in it and "z" in it:
                ex, ez = float(it["x"]), float(it["z"])
                aname = str(it.get("asset", "")).lower()
                min_clr = 6.5 if any(tok in aname for tok in _WIDE_PROP_TOKENS) else 4.5
                exist_grid.setdefault((int(math.floor(ex / 20.0)), int(math.floor(ez / 20.0))), []).append((ex, ez, min_clr, aname))
                exist_count += 1
    print(f"  Loaded {exist_manifests} prior curated manifests ({exist_count:,} placements)")

    def check_existing_obb(cx: float, cz: float, yaw_deg: float,
                           xmin: float, xmax: float, zmin: float, zmax: float,
                           rad: float) -> tuple[bool, float]:
        reach = rad + 8.0
        gx0 = int(math.floor((cx - reach) / 20.0))
        gx1 = int(math.floor((cx + reach) / 20.0))
        gz0 = int(math.floor((cz - reach) / 20.0))
        gz1 = int(math.floor((cz + reach) / 20.0))
        worst_margin = 999.0
        for gx in range(gx0, gx1 + 1):
            for gz in range(gz0, gz1 + 1):
                for ex, ez, req, _aname in exist_grid.get((gx, gz), ()):
                    d = _pt_to_cand_obb_dist(ex, ez, cx, cz, yaw_deg, xmin, xmax, zmin, zmax)
                    margin = d - req
                    if margin < worst_margin:
                        worst_margin = margin
                    if margin < 0.0:
                        return False, worst_margin
        return True, worst_margin

    # 5) Candidate evaluator with ALL hard Soul contracts
    placed: list[dict[str, Any]] = []
    placed_bounds: list[tuple[float, float, float]] = []

    def try_eval(asset: str, x: float, z: float, yaw_deg: float, sc: float = 1.0) -> dict[str, Any] | None:
        # Outer Sion rule: |x| > 320 or |z| > 280
        if not (abs(x) > 320.0 or abs(z) > 280.0):
            return None
        if abs(x) > 1350.0 or abs(z) > 1150.0:
            return None
        if math.hypot(x - STADE_CENTER_XZ[0], z - STADE_CENTER_XZ[1]) < STADE_EXCL_RADIUS:
            return None

        sp = PROP_SPECS[asset]
        bxmin, bxmax, bzmin, bzmax, bymin = glb_bounds[asset]
        xmin, xmax = bxmin * sc, bxmax * sc
        zmin, zmax = bzmin * sc, bzmax * sc
        pad_top = sp["pad_top"] * sc
        skirt = (-bymin) * sc
        rad = max(math.hypot(xmin, zmin), math.hypot(xmin, zmax),
                  math.hypot(xmax, zmin), math.hypot(xmax, zmax))

        # Pairwise clearance against already placed W11-B props
        for px, pz, prad in placed_bounds:
            if math.hypot(x - px, z - pz) < (rad + prad + 2.2):
                return None

        # Strict rotated-OBB clearance vs ALL prior curated manifests & props_sion.rdpr (incl. k==0 trellises)
        ok_exist, _ = check_existing_obb(x, z, yaw_deg, xmin, xmax, zmin, zmax, rad)
        if not ok_exist:
            return None
        if min_rdpr_obb_dist(x, z, yaw_deg, xmin, xmax, zmin, zmax, rad, pad=3.0) < 2.5:
            return None

        key_pts = sample_key_pts(x, z, yaw_deg, xmin, xmax, zmin, zmax)
        for px, pz in key_pts:
            if rstr.sample(px, pz) is not None:
                return None
            if min_bldg_dist(px, pz) < 4.5:
                return None
            if min_tree_dist(px, pz) < 3.5:
                return None
            if water_alpha_radius(px, pz, 5.0):
                return None
            if min_graded_cut_dist(px, pz) < 10.0:
                return None

        dense_pts = sample_dense_grid_pts(x, z, yaw_deg, xmin, xmax, zmin, zmax, grid_step=0.5)
        for px, pz in dense_pts[::2]:
            if rstr.sample(px, pz) is not None:
                return None
        ys = sample_hm_batch(dense_pts)
        cy = sample_hm(x, z)
        min_y, max_y = float(ys.min()), float(ys.max())
        slope_span = max_y - min_y
        if slope_span > sp["max_slope"]:
            return None

        # pad_top + yOffset >= max_dense_y + 0.045 m
        y_off = max(0.0, max_y - cy + 0.050 - pad_top)
        deck_y = cy + y_off + pad_top
        deck_margin = deck_y - max_y
        skirt_bot = cy + y_off - skirt
        skirt_margin = min_y - skirt_bot
        if deck_margin < 0.045 or skirt_margin <= 0.25:
            return None

        return {
            "kit": "props/suburban_sports_grounds",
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
            "slopeSpanM": round(slope_span, 3),
            "deckMarginM": round(deck_margin, 3),
            "skirtMarginM": round(skirt_margin, 3),
            "_rad": rad,
        }

    # 6) Outer Sion district zones (Vissigen, Platta, Châteauneuf, Champsec, Gravelone lower slopes)
    # Format: (zone_name, x0, x1, z0, z1, desired_assets, base_yaw)
    zones = [
        ("vissigen_west", -980, -480, 290, 680, [
            "swiss_clay_tennis_court", "swiss_clay_tennis_court",
            "schoolyard_multisport_court", "schoolyard_multisport_court",
            "swiss_school_play_structure", "swiss_school_play_structure",
            "suburban_allotment_shed_garden", "suburban_allotment_shed_garden", "suburban_allotment_shed_garden",
            "swiss_ecopoint_recycling", "swiss_ecopoint_recycling", "swiss_ecopoint_recycling",
            "suburban_pergola_mailbox_cluster", "suburban_pergola_mailbox_cluster", "suburban_pergola_mailbox_cluster",
            "swiss_school_play_structure", "suburban_allotment_shed_garden", "swiss_ecopoint_recycling",
        ], 12.0),
        ("chateauneuf_southwest", -1250, -680, -180, 320, [
            "swiss_clay_tennis_court", "schoolyard_multisport_court", "schoolyard_multisport_court",
            "swiss_school_play_structure", "swiss_school_play_structure",
            "suburban_allotment_shed_garden", "suburban_allotment_shed_garden", "suburban_allotment_shed_garden",
            "swiss_ecopoint_recycling", "swiss_ecopoint_recycling",
            "suburban_pergola_mailbox_cluster", "suburban_pergola_mailbox_cluster", "suburban_pergola_mailbox_cluster",
            "swiss_clay_tennis_court", "suburban_allotment_shed_garden", "swiss_ecopoint_recycling",
        ], -8.0),
        ("platta_north", -480, 420, -680, -295, [
            "swiss_clay_tennis_court", "schoolyard_multisport_court",
            "swiss_school_play_structure", "swiss_school_play_structure",
            "suburban_allotment_shed_garden", "suburban_allotment_shed_garden",
            "swiss_ecopoint_recycling", "swiss_ecopoint_recycling",
            "suburban_pergola_mailbox_cluster", "suburban_pergola_mailbox_cluster", "suburban_pergola_mailbox_cluster",
            "swiss_school_play_structure", "suburban_allotment_shed_garden",
        ], 6.0),
        ("champsec_east", 420, 1180, 140, 620, [
            "swiss_clay_tennis_court", "swiss_clay_tennis_court",
            "schoolyard_multisport_court", "schoolyard_multisport_court",
            "swiss_school_play_structure", "swiss_school_play_structure", "swiss_school_play_structure",
            "suburban_allotment_shed_garden", "suburban_allotment_shed_garden", "suburban_allotment_shed_garden",
            "swiss_ecopoint_recycling", "swiss_ecopoint_recycling", "swiss_ecopoint_recycling",
            "suburban_pergola_mailbox_cluster", "suburban_pergola_mailbox_cluster", "suburban_pergola_mailbox_cluster",
            "swiss_clay_tennis_court", "schoolyard_multisport_court",
        ], -14.0),
        ("gravelone_lower_nw", -1050, -360, -660, -285, [
            "swiss_clay_tennis_court", "schoolyard_multisport_court",
            "swiss_school_play_structure", "swiss_school_play_structure",
            "suburban_allotment_shed_garden", "suburban_allotment_shed_garden",
            "swiss_ecopoint_recycling", "swiss_ecopoint_recycling",
            "suburban_pergola_mailbox_cluster", "suburban_pergola_mailbox_cluster",
            "suburban_allotment_shed_garden", "suburban_pergola_mailbox_cluster",
        ], 18.0),
        ("ronquoz_south_outer", -460, 460, 320, 740, [
            "swiss_clay_tennis_court", "schoolyard_multisport_court",
            "swiss_school_play_structure", "swiss_school_play_structure",
            "suburban_allotment_shed_garden", "suburban_allotment_shed_garden",
            "swiss_ecopoint_recycling", "swiss_ecopoint_recycling", "swiss_ecopoint_recycling",
            "suburban_pergola_mailbox_cluster", "suburban_pergola_mailbox_cluster",
        ], 2.0),
    ]

    rng = random.Random(11022026)
    zone_counts: dict[str, int] = {}
    TARGET_MAX = 88

    for zname, x0, x1, z0, z1, assets, base_yaw in zones:
        zc = 0
        # Sort larger courts first so they claim clean flat lots before smaller pads
        ordered = sorted(assets, key=lambda a: (0 if PROP_SPECS[a]["is_court"] else 1, a))
        for asset in ordered:
            if len(placed) >= TARGET_MAX:
                break
            best = None
            for attempt in range(420):
                cx = rng.uniform(x0, x1)
                cz = rng.uniform(z0, z1)
                yaw = base_yaw + rng.choice([0.0, 90.0, -90.0, 180.0]) + rng.uniform(-12.0, 12.0)
                cand = try_eval(asset, cx, cz, yaw, 1.0)
                if cand is not None:
                    # Prefer flatter lots (lower slope span)
                    if best is None or cand["slopeSpanM"] < best["slopeSpanM"]:
                        best = cand
                    if best["slopeSpanM"] <= 0.14:
                        break
            if best is not None:
                rad = best.pop("_rad")
                best["zone"] = zname
                placed.append(best)
                placed_bounds.append((best["x"], best["z"], rad))
                zc += 1
        zone_counts[zname] = zc

    if not (70 <= len(placed) <= 90):
        print(f"WARNING: placed {len(placed)} (target 70..90); zone_counts={zone_counts}")

    # 7) Independent final dense audit across EVERY placement
    worst_deck = 999.0
    worst_skirt = 999.0
    worst_court_slope = 0.0
    worst_pad_slope = 0.0
    min_bdist = 999.0
    min_tdist = 999.0
    min_gdist = 999.0
    min_edist_margin = 999.0
    min_rdpr_dist = 999.0
    min_stade = 999.0
    road_hits = 0
    water_hits = 0
    inner_hits = 0

    for p in placed:
        if not (abs(p["x"]) > 320.0 or abs(p["z"]) > 280.0):
            inner_hits += 1
        sp = PROP_SPECS[p["asset"]]
        sc = p["scale"]
        bxmin, bxmax, bzmin, bzmax, bymin = glb_bounds[p["asset"]]
        xmin, xmax, zmin, zmax = bxmin * sc, bxmax * sc, bzmin * sc, bzmax * sc
        rad = max(math.hypot(xmin, zmin), math.hypot(xmin, zmax),
                  math.hypot(xmax, zmin), math.hypot(xmax, zmax))
        pad_top = sp["pad_top"] * sc
        skirt = (-bymin) * sc
        cy = sample_hm(p["x"], p["z"])
        min_stade = min(min_stade, math.hypot(p["x"] - STADE_CENTER_XZ[0], p["z"] - STADE_CENTER_XZ[1]))

        ok_e, e_margin = check_existing_obb(p["x"], p["z"], p["yawDeg"], xmin, xmax, zmin, zmax, rad)
        assert ok_e, f"Prior prop OBB overlap at {p['asset']} ({p['x']}, {p['z']}): margin={e_margin:.2f} m"
        min_edist_margin = min(min_edist_margin, e_margin)
        min_rdpr_dist = min(min_rdpr_dist, min_rdpr_obb_dist(p["x"], p["z"], p["yawDeg"], xmin, xmax, zmin, zmax, rad, pad=4.0))

        for px, pz in sample_key_pts(p["x"], p["z"], p["yawDeg"], xmin, xmax, zmin, zmax):
            if rstr.sample(px, pz) is not None:
                road_hits += 1
            if water_alpha_radius(px, pz, 5.0):
                water_hits += 1
            min_bdist = min(min_bdist, min_bldg_dist(px, pz))
            min_tdist = min(min_tdist, min_tree_dist(px, pz))
            min_gdist = min(min_gdist, min_graded_cut_dist(px, pz))

        dense_pts = sample_dense_grid_pts(p["x"], p["z"], p["yawDeg"], xmin, xmax, zmin, zmax, grid_step=0.5)
        for px, pz in dense_pts:
            if rstr.sample(px, pz) is not None:
                road_hits += 1
        ys = sample_hm_batch(dense_pts)
        dmin, dmax = float(ys.min()), float(ys.max())
        sl = dmax - dmin
        if sp["is_court"]:
            worst_court_slope = max(worst_court_slope, sl)
        else:
            worst_pad_slope = max(worst_pad_slope, sl)
        worst_deck = min(worst_deck, (cy + p["yOffset"] + pad_top) - dmax)
        worst_skirt = min(worst_skirt, dmin - (cy + p["yOffset"] - skirt))

    assert inner_hits == 0, f"Found {inner_hits} placements inside core (|x|<=320 and |z|<=280)!"
    assert road_hits == 0, f"Found {road_hits} RSTR road hits!"
    assert water_hits == 0, f"Found {water_hits} water alpha hits!"
    assert worst_deck >= 0.045, f"worst_dense_deck_margin {worst_deck:.3f} < 0.045 m!"
    assert worst_skirt > 0.25, f"worst_skirt_margin {worst_skirt:.3f} <= 0.25 m!"
    assert worst_court_slope <= 0.85, f"worst_court_slope {worst_court_slope:.3f} > 0.85 m!"
    assert worst_pad_slope <= 1.10, f"worst_pad_slope {worst_pad_slope:.3f} > 1.10 m!"
    assert min_bdist >= 4.5, f"min_bldg_dist {min_bdist:.2f} < 4.5 m!"
    assert min_tdist >= 3.5, f"min_tree_dist {min_tdist:.2f} < 3.5 m!"
    assert min_gdist >= 10.0, f"min_graded_cut_dist {min_gdist:.2f} < 10.0 m!"
    assert min_edist_margin >= 0.0, f"min_existing_prop_obb_margin {min_edist_margin:.2f} < 0.0 m!"
    assert min_rdpr_dist >= 2.5, f"min_rdpr_obb_dist {min_rdpr_dist:.2f} < 2.5 m!"
    assert min_stade >= STADE_EXCL_RADIUS, f"min_stade_dist {min_stade:.1f} < {STADE_EXCL_RADIUS} m!"

    counts = Counter(p["asset"] for p in placed)
    manifest = {
        "version": 1,
        "zone": "suburban_sports_grounds",
        "notes": "Wave 11-B: Sion Outer Suburban & School/Sports Grounds Pack. Courts: -1.2 m skirt, slope <= 0.85 m. Pads: -1.0 m skirt, slope <= 1.10 m. Verified with exact SionMapLoader.SampleBaseDemBilinear, 0.5 m dense interior grid, all merged origin/main curated manifests (>=4.5 m OBB, >=6.5 m wide props), and props_sion.rdpr (>=2.5 m OBB incl. k==0 vineyard trellises). Auto-loaded by SionCuratedPropsRenderer; zero C# edits.",
        "total_bytes": total_bytes,
        "count": len(placed),
        "zone_counts": zone_counts,
        "asset_counts": dict(sorted(counts.items())),
        "worst_dense_deck_margin_m": round(worst_deck, 3),
        "worst_skirt_margin_m": round(worst_skirt, 3),
        "worst_court_slope_m": round(worst_court_slope, 3),
        "worst_pad_slope_m": round(worst_pad_slope, 3),
        "min_bldg_dist_m": round(min_bdist, 2),
        "min_tree_dist_m": round(min_tdist, 2),
        "min_graded_cut_dist_m": round(min_gdist, 2),
        "min_existing_prop_obb_margin_m": round(min_edist_margin, 2),
        "min_rdpr_obb_dist_m": round(min_rdpr_dist, 2),
        "min_stade_dist_m": round(min_stade, 1),
        "prior_manifests_checked": exist_manifests,
        "road_hits": road_hits,
        "water_hits": water_hits,
        "placements": placed,
    }
    manifest_path = out_dir / "placements.json"
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    print("=== W11-B Placement Audit PASSED ===")
    print(f"  Manifest: {manifest_path}")
    print(f"  Total GLB bytes: {total_bytes:,} ({total_bytes/(1024*1024):.3f} MiB <= 1.35 MiB)")
    print(f"  Total placements: {len(placed)}")
    for k, v in sorted(counts.items()):
        print(f"    - {k}: {v}")
    print(f"  Zones: {zone_counts}")
    print(f"  worst_dense_deck_margin: {worst_deck:.3f} m (>= 0.045 m)")
    print(f"  worst_skirt_margin:      {worst_skirt:.3f} m (> 0.250 m)")
    print(f"  worst_court_slope:       {worst_court_slope:.3f} m (<= 0.850 m)")
    print(f"  worst_pad_slope:         {worst_pad_slope:.3f} m (<= 1.100 m)")
    print(f"  min_bldg_dist:           {min_bdist:.2f} m (>= 4.5 m)")
    print(f"  min_tree_dist:           {min_tdist:.2f} m (>= 3.5 m)")
    print(f"  min_graded_cut_dist:     {min_gdist:.2f} m (>= 10.0 m)")
    print(f"  min_existing_obb_margin: {min_edist_margin:.2f} m (>= 0.0 m above 4.5/6.5 m req, {exist_manifests} manifests)")
    print(f"  min_rdpr_obb_dist:       {min_rdpr_dist:.2f} m (>= 2.5 m incl. k==0 vineyard trellises)")
    print(f"  min_stade_dist:          {min_stade:.1f} m (>= {STADE_EXCL_RADIUS:.0f} m)")


def main() -> None:
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else sys.argv[1:]
    ap = argparse.ArgumentParser()
    ap.add_argument("--out-dir", type=pathlib.Path, default=DEFAULT_OUT_DIR)
    ap.add_argument("--preview-dir", type=pathlib.Path, default=None)
    ap.add_argument("--place-only", action="store_true")
    args = ap.parse_args(argv)

    if args.place_only:
        _place_in_venv(args.out_dir)
    else:
        _build_in_blender(args.out_dir, args.preview_dir)


if __name__ == "__main__":
    main()
