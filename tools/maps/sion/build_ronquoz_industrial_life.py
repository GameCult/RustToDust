#!/usr/bin/env python3
"""High-craft Blender 5.3.1 generator & grounded placement builder for Wave 10-B:
Sion Ronquoz & Industrial Logistics, Cranes & Solar Carports Pack.

Outputs (strictly inside owned paths):
  - assets/kits/sion/props/ronquoz_industrial_life/industrial_yellow_tower_crane.glb
  - assets/kits/sion/props/ronquoz_industrial_life/industrial_solar_carport_bay.glb
  - assets/kits/sion/props/ronquoz_industrial_life/industrial_substation_cage.glb
  - assets/kits/sion/props/ronquoz_industrial_life/industrial_lumber_pipe_rack.glb
  - assets/kits/sion/props/ronquoz_industrial_life/industrial_forklift_pallet_dock.glb
  - assets/kits/sion/props/ronquoz_industrial_life/industrial_fuel_storage_tank.glb
  - assets/kits/sion/props/ronquoz_industrial_life/placements.json

Hard Contracts:
  - Embedded JPEG PBR textures only (zero Draco / meshopt / KTX2, doubleSided=false).
  - Translucent glass strictly untextured material named `window_glass`.
  - Zero `recalc_face_normals` on open graphic quads; non-mirrored `DANGER HAUTE TENSION`
    signage (outward normal dot > 0.99, doubleSided=false).
  - Total GLB footprint strictly <= 1.4 MiB (1,468,006 bytes).
  - Auto-loaded by client/SionCuratedPropsRenderer.cs (zero C# edits).
  - Grounding matches SionMapLoader.SampleBaseDemBilinear (step = 3072.0 / (gr - 1)).
  - Dense 0.5 m interior grounding check across actual GLB base pad bounds:
    0 RSTR hits (off-carriageway / off-marking / off-track),
    pad_top + yOffset >= max_dense_y + 0.045 m, worst_skirt_margin > 0.25 m,
    max_dense_dem_dy <= 0.20 m.
  - Clearances:
    >= 4.0 m from buildings_cga.bin (>= 18.0 m for tower cranes so jibs never clip roofs!),
    >= 10.0 m from tracks_sion.rdtk / crossings_sion.json,
    >= 4.0 m from trees_sion.bin,
    0 water hits (terrain_surface_mask.png alpha == 0 within 5.0 m),
    >= 4.5 m from ALL prior curated manifests (incl. ronquoz_yard, stade_tourbillon,
    gare_forecourt, sion_civic_parks, sion_curated_placements).

Usage:
  1) Build GLBs + contact sheet + industrial yard diorama (Blender 5.3.1):
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/build_ronquoz_industrial_life.py -- \\
       --preview-dir <scratch/artist-w10-industrial>

  2) Sample, validate & write placements.json (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_ronquoz_industrial_life.py --place-only \\
       --preview-dir <scratch/artist-w10-industrial>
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
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "ronquoz_industrial_life"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.4 * 1024 * 1024)  # 1,468,006 bytes hard ceiling

PROP_NAMES = [
    "industrial_yellow_tower_crane",
    "industrial_solar_carport_bay",
    "industrial_substation_cage",
    "industrial_lumber_pipe_rack",
    "industrial_forklift_pallet_dock",
    "industrial_fuel_storage_tank",
]

# Ground-contacting base pad bounds (glTF X, Z), top pad height above local Y=0, skirt depth below Y=0.
# Tower crane base pad is [-2.35, 2.35] x [-2.35, 2.35]; airborne 18 m jib is cleared via bldg_clear=19.5 m!
PROP_SPECS: dict[str, dict[str, float]] = {
    "industrial_yellow_tower_crane": {
        "pad_xmin": -2.35, "pad_xmax": 2.35, "pad_zmin": -2.35, "pad_zmax": 2.35,
        "pad_top": 0.16, "skirt": 0.80, "cull": 1800.0, "bldg_clear": 19.5,
    },
    "industrial_solar_carport_bay": {
        "pad_xmin": -6.00, "pad_xmax": 6.00, "pad_zmin": -2.75, "pad_zmax": 2.75,
        "pad_top": 0.12, "skirt": 0.60, "cull": 850.0, "bldg_clear": 4.2,
    },
    "industrial_substation_cage": {
        "pad_xmin": -2.60, "pad_xmax": 2.60, "pad_zmin": -2.20, "pad_zmax": 2.20,
        "pad_top": 0.12, "skirt": 0.60, "cull": 760.0, "bldg_clear": 4.2,
    },
    "industrial_lumber_pipe_rack": {
        "pad_xmin": -3.20, "pad_xmax": 3.20, "pad_zmin": -1.40, "pad_zmax": 1.40,
        "pad_top": 0.12, "skirt": 0.60, "cull": 720.0, "bldg_clear": 4.2,
    },
    "industrial_forklift_pallet_dock": {
        "pad_xmin": -2.70, "pad_xmax": 2.70, "pad_zmin": -2.00, "pad_zmax": 2.00,
        "pad_top": 0.12, "skirt": 0.60, "cull": 700.0, "bldg_clear": 4.2,
    },
    "industrial_fuel_storage_tank": {
        "pad_xmin": -3.10, "pad_xmax": 3.10, "pad_zmin": -1.70, "pad_zmax": 1.70,
        "pad_top": 0.12, "skirt": 0.60, "cull": 780.0, "bldg_clear": 4.2,
    },
}

# Stade de Tourbillon stadium/pitch exclusion center & radius
STADE_CENTER_XZ = (1014.924, -161.846)
STADE_EXCL_RADIUS = 132.0

# 5x7 crisp bitmap font for Swiss industrial signage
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
    "V": ("#...#", "#...#", "#...#", "#...#", ".#.#.", ".#.#.", "..#.."),
    "W": ("#...#", "#...#", "#...#", "#...#", "#.#.#", "##.##", "#...#"),
    "0": (".###.", "#..##", "#.#.#", "#.#.#", "##..#", "#...#", ".###."),
    "1": ("..#..", ".##..", "..#..", "..#..", "..#..", "..#..", ".###."),
    "2": (".###.", "#...#", "....#", "..##.", ".#...", "#....", "#####"),
    "3": ("####.", "....#", "....#", ".###.", "....#", "....#", "####."),
    "4": ("#...#", "#...#", "#...#", "#####", "....#", "....#", "....#"),
    "5": ("#####", "#....", "####.", "....#", "....#", "#...#", ".###."),
    "6": (".###.", "#....", "####.", "#...#", "#...#", "#...#", ".###."),
    "8": (".###.", "#...#", "#...#", ".###.", "#...#", "#...#", ".###."),
    "-": (".....", ".....", ".....", ".###.", ".....", ".....", "....."),
    "!": ("..#..", "..#..", "..#..", "..#..", "..#..", ".....", "..#.."),
    " ": (".....", ".....", ".....", ".....", ".....", ".....", "....."),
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


def _draw_segment(canvas, x0: float, y0: float, x1: float, y1: float, thickness: float, color: tuple[int, int, int]) -> None:
    h, w = canvas.shape[:2]
    ix0 = max(0, int(math.floor(min(x0, x1) - thickness - 1)))
    ix1 = min(w - 1, int(math.ceil(max(x0, x1) + thickness + 1)))
    iy0 = max(0, int(math.floor(min(y0, y1) - thickness - 1)))
    iy1 = min(h - 1, int(math.ceil(max(y0, y1) + thickness + 1)))
    dx, dy = x1 - x0, y1 - y0
    l2 = dx * dx + dy * dy + 1e-8
    for y in range(iy0, iy1 + 1):
        for x in range(ix0, ix1 + 1):
            t = max(0.0, min(1.0, ((x - x0) * dx + (y - y0) * dy) / l2))
            px, py = x0 + t * dx, y0 + t * dy
            if math.hypot(x - px, y - py) <= thickness:
                canvas[y, x] = color


def audit_glb(glb_path: pathlib.Path) -> dict[str, Any]:
    """Validate GLB v2 binary header, extensions, JPEG-only MIME, doubleSided=false, window_glass untextured."""
    data = glb_path.read_bytes()
    magic, ver, total_len = struct.unpack_from("<4sII", data, 0)
    if magic != b"glTF" or ver != 2 or total_len != len(data):
        raise RuntimeError(f"Invalid GLB header in {glb_path.name}")
    json_len, json_type = struct.unpack_from("<II", data, 12)
    if json_type != 0x4E4F534A:
        raise RuntimeError(f"First chunk not JSON in {glb_path.name}")
    gltf = json.loads(data[20:20 + json_len].decode("utf-8"))
    bin_off = 20 + json_len + 8
    bin_len, bin_type = struct.unpack_from("<II", data, 20 + json_len)
    if bin_type != 0x004E4942:
        raise RuntimeError(f"Second chunk not BIN in {glb_path.name}")
    bin_data = data[bin_off:bin_off + bin_len]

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

    # Verify any window_glass material is untextured so SionCuratedPropsRenderer hits BuildWeatheredMaterial
    glass_mats = []
    for mat in gltf.get("materials", []):
        mname = mat.get("name", "")
        if mname == "window_glass":
            pbr = mat.get("pbrMetallicRoughness", {})
            if "baseColorTexture" in pbr or "normalTexture" in mat or "metallicRoughnessTexture" in pbr:
                raise RuntimeError(f"window_glass in {glb_path.name} must be untextured!")
            glass_mats.append(mname)

    # Verify open graphic sign quads (if present) point outward (+Z in glTF for Blender -Y front!) with dot > 0.99
    sign_dots: list[float] = []
    bvs = gltf.get("bufferViews", [])
    accs = gltf.get("accessors", [])
    mats = gltf.get("materials", [])
    for mesh in gltf.get("meshes", []):
        for prim in mesh.get("primitives", []):
            midx = prim.get("material")
            mname = mats[midx].get("name", "") if midx is not None else ""
            if mname.startswith("sign_"):
                n_acc = accs[prim["attributes"]["NORMAL"]]
                bv = bvs[n_acc["bufferView"]]
                off = bv.get("byteOffset", 0) + n_acc.get("byteOffset", 0)
                cnt = n_acc["count"]
                for i in range(cnt):
                    nx, ny, nz = struct.unpack_from("<fff", bin_data, off + i * 12)
                    # Intended front sign faces +Z in glTF (Blender -Y)
                    dot = nz
                    sign_dots.append(dot)
                    if dot <= 0.99:
                        raise RuntimeError(
                            f"Sign quad {mname} in {glb_path.name} normal=({nx:.3f},{ny:.3f},{nz:.3f}) dot={dot:.4f} <= 0.99!"
                        )

    tri_count = 0
    for mesh in gltf.get("meshes", []):
        for prim in mesh.get("primitives", []):
            idx = prim.get("indices")
            if idx is not None:
                tri_count += accs[idx]["count"] // 3
    return {
        "name": glb_path.stem,
        "bytes": len(data),
        "tris": tri_count,
        "materials": len(mats),
        "images": len(gltf.get("images", [])),
        "mimes": mimes,
        "glass": glass_mats,
        "sign_min_dot": round(min(sign_dots), 4) if sign_dots else None,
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

    def _save_jpeg(tmp_dir: pathlib.Path, name: str, arr_u8: np.ndarray, quality: int = 72) -> pathlib.Path:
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
        yy = np.arange(res, dtype=np.float32)[:, None] / res
        xx = np.arange(res, dtype=np.float32)[None, :] / res

        # 1) Poured Swiss industrial concrete (subtle formwork seams + weathered mottling)
        fbm_c = _tileable_fbm(res, [(6, 0.35), (16, 0.35), (48, 0.30)], 1011)
        speck = _tileable_fbm(res, [(64, 0.5), (128, 0.5)], 1012)
        seam_x = np.clip(np.minimum((xx * 2) % 1.0, 1.0 - (xx * 2) % 1.0) / 0.025, 0.0, 1.0)
        seam_y = np.clip(np.minimum((yy * 2) % 1.0, 1.0 - (yy * 2) % 1.0) / 0.025, 0.0, 1.0)
        seam = np.minimum(seam_x, seam_y)
        val_c = (0.58 + 0.14 * (fbm_c - 0.5) + 0.08 * (speck - 0.5)) * (0.86 + 0.14 * seam)
        alb_c = np.stack([val_c * 1.01, val_c * 1.00, val_c * 0.96], axis=-1)
        out["concrete"] = {
            "albedo": _save_jpeg(tex_dir, "conc_alb", np.clip(alb_c * 255.0, 0, 255).astype(np.uint8), 70),
            "normal": _save_jpeg(tex_dir, "conc_nrm", _height_to_normal(0.55 * fbm_c + 0.25 * speck + 0.20 * seam, 3.8), 64),
        }

        # 2) Iconic Swiss construction crane yellow painted steel (subtle grime + panel edge wear)
        fbm_y = _tileable_fbm(res, [(8, 0.4), (24, 0.35), (64, 0.25)], 1021)
        alb_y = np.stack([
            0.93 * (0.88 + 0.18 * fbm_y),
            0.70 * (0.86 + 0.18 * fbm_y),
            0.09 * (0.80 + 0.25 * fbm_y),
        ], axis=-1)
        out["crane_yellow"] = {
            "albedo": _save_jpeg(tex_dir, "cyel_alb", np.clip(alb_y * 255.0, 0, 255).astype(np.uint8), 72),
            "normal": _save_jpeg(tex_dir, "cyel_nrm", _height_to_normal(fbm_y, 2.2), 62),
        }

        # 3) Galvanized industrial steel (subtle spangle + brushed texture)
        spangle = _tileable_fbm(res, [(12, 0.35), (32, 0.40), (96, 0.25)], 1031)
        brush = _tileable_fbm(res, [(4, 0.3), (48, 0.7)], 1032)
        gv = 0.64 + 0.16 * (spangle - 0.5) + 0.08 * (brush - 0.5)
        alb_gv = np.stack([gv * 0.97, gv * 1.00, gv * 1.04], axis=-1)
        out["galv_steel"] = {
            "albedo": _save_jpeg(tex_dir, "galv_alb", np.clip(alb_gv * 255.0, 0, 255).astype(np.uint8), 70),
            "normal": _save_jpeg(tex_dir, "galv_nrm", _height_to_normal(0.6 * spangle + 0.4 * brush, 2.8), 62),
        }

        # 4) Dark anthracite powder-coated structural steel
        da = 0.19 + 0.06 * (spangle - 0.5)
        alb_da = np.stack([da * 0.98, da * 1.00, da * 1.05], axis=-1)
        out["dark_steel"] = {
            "albedo": _save_jpeg(tex_dir, "dstl_alb", np.clip(alb_da * 255.0, 0, 255).astype(np.uint8), 68),
        }

        # 5) Monocrystalline blue silicon solar PV panel grid (crisp cells + silver busbars + aluminum border!)
        cells_x, cells_y = 6, 4
        ux = (xx * cells_x) % 1.0
        uy = (yy * cells_y) % 1.0
        cell_gap = (ux < 0.055) | (ux > 0.945) | (uy < 0.065) | (uy > 0.935)
        sub_bus = (np.abs(ux - 0.25) < 0.014) | (np.abs(ux - 0.75) < 0.014) | (np.abs(ux - 0.50) < 0.016)
        fine_bus = np.broadcast_to(((uy * 10.0) % 1.0) < 0.08, (res, res))
        shimmer = _tileable_fbm(res, [(8, 0.5), (32, 0.5)], 1041)
        alb_pv = np.zeros((res, res, 3), dtype=np.float32)
        alb_pv[..., 0] = 0.05 + 0.04 * shimmer
        alb_pv[..., 1] = 0.11 + 0.07 * shimmer
        alb_pv[..., 2] = 0.30 + 0.12 * shimmer
        alb_pv[fine_bus] = alb_pv[fine_bus] * 0.78 + np.array([0.55, 0.62, 0.74]) * 0.22
        alb_pv[np.broadcast_to(sub_bus, (res, res))] = (0.64, 0.70, 0.78)
        alb_pv[cell_gap] = (0.76, 0.80, 0.84)
        h_pv = np.where(cell_gap, 0.85, 0.30 + 0.08 * shimmer)
        out["solar_pv"] = {
            "albedo": _save_jpeg(tex_dir, "solar_alb", np.clip(alb_pv * 255.0, 0, 255).astype(np.uint8), 76),
            "normal": _save_jpeg(tex_dir, "solar_nrm", _height_to_normal(h_pv, 3.0), 62),
        }

        # 6) Valais alpine larch lumber planks (warm honey-amber grain + stacked bundle lines!)
        n_pl = 8
        py = yy * n_pl
        pid = np.floor(py).astype(np.int32)
        pv = py - pid
        p_seam = np.clip(np.minimum(pv, 1.0 - pv) / 0.07, 0.0, 1.0)
        rng_l = np.random.default_rng(1051)
        p_tone = rng_l.uniform(0.82, 1.14, n_pl).astype(np.float32)[pid[:, 0]][:, None]
        grain_u = _tileable_fbm(res, [(4, 0.35), (16, 0.40), (64, 0.25)], 1052)
        streak = 0.5 + 0.5 * np.sin((yy * 48.0 + grain_u * 4.2) * math.pi)
        wv = p_tone * (0.74 + 0.26 * streak) * (0.45 + 0.55 * p_seam)
        alb_lw = np.stack([0.70 * wv, 0.47 * wv, 0.25 * wv], axis=-1)
        out["larch"] = {
            "albedo": _save_jpeg(tex_dir, "larch_alb", np.clip(alb_lw * 255.0, 0, 255).astype(np.uint8), 72),
            "normal": _save_jpeg(tex_dir, "larch_nrm", _height_to_normal(0.65 * p_seam + 0.35 * streak, 3.6), 64),
        }

        # 7) White/silver tank enamel (slight vertical rain-streak weathering!)
        rain = _tileable_fbm(res, [(8, 0.45), (32, 0.55)], 1061)
        tk_v = 0.84 + 0.10 * (rain - 0.5) - 0.06 * (1.0 - yy)
        alb_tk = np.stack([tk_v * 0.99, tk_v * 1.00, tk_v * 1.02], axis=-1)
        out["tank_white"] = {
            "albedo": _save_jpeg(tex_dir, "tank_alb", np.clip(alb_tk * 255.0, 0, 255).astype(np.uint8), 72),
        }

        # 8) Corrugated cardboard shipping box (warm kraft + tape seam!)
        kb = _tileable_fbm(res, [(8, 0.4), (32, 0.35), (96, 0.25)], 1071)
        alb_kb = np.stack([
            0.66 + 0.11 * (kb - 0.5),
            0.50 + 0.09 * (kb - 0.5),
            0.31 + 0.07 * (kb - 0.5),
        ], axis=-1)
        tape = np.broadcast_to(np.abs(xx - 0.5) < 0.055, (res, res))
        alb_kb[tape] = (0.76, 0.65, 0.46)
        out["cardboard"] = {
            "albedo": _save_jpeg(tex_dir, "kbrd_alb", np.clip(alb_kb * 255.0, 0, 255).astype(np.uint8), 68),
        }

        # 9) Swiss substation warning sign: crisp non-mirrored DANGER HAUTE TENSION (256x192)
        sw, sh = 256, 192
        sign = np.full((sh, sw, 3), (242, 196, 22), dtype=np.uint8)
        # Thick black border
        sign[:8, :] = (20, 20, 22)
        sign[-8:, :] = (20, 20, 22)
        sign[:, :8] = (20, 20, 22)
        sign[:, -8:] = (20, 20, 22)
        # Warning triangle at top center
        cx, top_y, bot_y, half_w = sw // 2, 20, 88, 42
        _draw_segment(sign, cx, top_y, cx - half_w, bot_y, 3.8, (18, 18, 20))
        _draw_segment(sign, cx, top_y, cx + half_w, bot_y, 3.8, (18, 18, 20))
        _draw_segment(sign, cx - half_w, bot_y, cx + half_w, bot_y, 3.8, (18, 18, 20))
        # Crisp lightning bolt inside triangle
        _draw_segment(sign, cx + 4, top_y + 18, cx - 7, top_y + 40, 2.8, (18, 18, 20))
        _draw_segment(sign, cx - 7, top_y + 40, cx + 6, top_y + 39, 2.8, (18, 18, 20))
        _draw_segment(sign, cx + 6, top_y + 39, cx - 5, top_y + 62, 2.8, (18, 18, 20))
        # Text lines centered cleanly (slightly bolder scale for distant legibility!)
        t1, s1 = "DANGER", 4
        _draw_text(sign, t1, (sw - _text_width(t1, s1)) // 2, 97, s1, (16, 16, 18))
        t2, s2 = "HAUTE TENSION", 2
        _draw_text(sign, t2, (sw - _text_width(t2, s2)) // 2, 138, s2, (16, 16, 18))
        _draw_text(sign, t2, (sw - _text_width(t2, s2)) // 2 + 1, 138, s2, (16, 16, 18))
        out["sign_hv"] = {
            "albedo": _save_jpeg(tex_dir, "sign_hv_alb", sign, 84),
        }

        # 10) Fuel tank placard: crisp non-mirrored DIESEL / INFLAMMABLE warning (256x128)
        fw, fh = 256, 128
        fsign = np.full((fh, fw, 3), (242, 240, 234), dtype=np.uint8)
        fsign[:6, :] = (204, 38, 28)
        fsign[-6:, :] = (204, 38, 28)
        fsign[:, :6] = (204, 38, 28)
        fsign[:, -6:] = (204, 38, 28)
        fsign[6:44, 6:-6] = (204, 38, 28)
        ft1, fs1 = "DIESEL", 3
        _draw_text(fsign, ft1, (fw - _text_width(ft1, fs1)) // 2, 14, fs1, (248, 246, 240))
        ft2, fs2 = "INFLAMMABLE", 2
        _draw_text(fsign, ft2, (fw - _text_width(ft2, fs2)) // 2, 62, fs2, (24, 24, 28))
        ft3, fs3 = "NO FLAME", 2
        _draw_text(fsign, ft3, (fw - _text_width(ft3, fs3)) // 2, 92, fs3, (190, 32, 24))
        out["sign_fuel"] = {
            "albedo": _save_jpeg(tex_dir, "sign_fuel_alb", fsign, 82),
        }

        # 11) Yellow/black diagonal hazard stripe texture (for crane hook block & corner curbs)
        stripe = np.sin((xx + yy) * 4.0 * 2.0 * math.pi) > 0.0
        alb_hz = np.where(stripe[..., None], np.array([0.92, 0.72, 0.08]), np.array([0.11, 0.11, 0.12]))
        out["hazard"] = {
            "albedo": _save_jpeg(tex_dir, "hazard_alb", np.clip(alb_hz * 255.0, 0, 255).astype(np.uint8), 76),
        }

        return out

    # -----------------------------------------------------------------------
    # Shared Material Factory (doubleSided=false; window_glass untextured!)
    # -----------------------------------------------------------------------
    def _make_tex_mat(name: str, entry: dict[str, pathlib.Path], metallic: float = 0.0, roughness: float = 0.75, nrm_strength: float = 0.9):
        mat = bpy.data.materials.new(name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        nt = mat.node_tree
        nt.nodes.clear()
        out_n = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        nt.links.new(bsdf.outputs["BSDF"], out_n.inputs["Surface"])

        img_a = bpy.data.images.load(str(entry["albedo"]), check_existing=True)
        img_a.pack()
        tex_a = nt.nodes.new("ShaderNodeTexImage")
        tex_a.image = img_a
        nt.links.new(tex_a.outputs["Color"], bsdf.inputs["Base Color"])

        if "normal" in entry:
            img_n = bpy.data.images.load(str(entry["normal"]), check_existing=True)
            img_n.colorspace_settings.name = "Non-Color"
            img_n.pack()
            tex_n = nt.nodes.new("ShaderNodeTexImage")
            tex_n.image = img_n
            nrm_n = nt.nodes.new("ShaderNodeNormalMap")
            nrm_n.inputs["Strength"].default_value = nrm_strength
            nt.links.new(tex_n.outputs["Color"], nrm_n.inputs["Color"])
            nt.links.new(nrm_n.outputs["Normal"], bsdf.inputs["Normal"])
        return mat

    def _make_solid_mat(name: str, rgba, metallic: float = 0.0, roughness: float = 0.65, emission=None, em_strength: float = 0.0):
        mat = bpy.data.materials.new(name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        bsdf = mat.node_tree.nodes.get("Principled BSDF")
        bsdf.inputs["Base Color"].default_value = rgba
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        if emission is not None and em_strength > 0.0:
            if "Emission Color" in bsdf.inputs:
                bsdf.inputs["Emission Color"].default_value = emission
            if "Emission Strength" in bsdf.inputs:
                bsdf.inputs["Emission Strength"].default_value = em_strength
        return mat

    def make_shared_mats(tex: dict[str, dict[str, pathlib.Path]]):
        m: dict[str, Any] = {}
        m["concrete"] = _make_tex_mat("mat_concrete", tex["concrete"], metallic=0.0, roughness=0.90, nrm_strength=0.95)
        m["crane_yellow"] = _make_tex_mat("mat_crane_yellow", tex["crane_yellow"], metallic=0.22, roughness=0.42, nrm_strength=0.65)
        m["galv_steel"] = _make_tex_mat("mat_galv_steel", tex["galv_steel"], metallic=0.72, roughness=0.38, nrm_strength=0.70)
        m["dark_steel"] = _make_tex_mat("mat_dark_steel", tex["dark_steel"], metallic=0.62, roughness=0.48)
        m["solar_pv"] = _make_tex_mat("mat_solar_pv", tex["solar_pv"], metallic=0.28, roughness=0.22, nrm_strength=0.80)
        m["larch"] = _make_tex_mat("mat_larch", tex["larch"], metallic=0.0, roughness=0.78, nrm_strength=0.85)
        m["tank_white"] = _make_tex_mat("mat_tank_white", tex["tank_white"], metallic=0.25, roughness=0.36)
        m["cardboard"] = _make_tex_mat("mat_cardboard", tex["cardboard"], metallic=0.0, roughness=0.88)
        m["hazard"] = _make_tex_mat("mat_hazard", tex["hazard"], metallic=0.08, roughness=0.52)
        m["sign_hv"] = _make_tex_mat("sign_danger_hv", tex["sign_hv"], metallic=0.0, roughness=0.42)
        m["sign_fuel"] = _make_tex_mat("sign_fuel_diesel", tex["sign_fuel"], metallic=0.0, roughness=0.42)

        # Untextured translucent glass strictly named `window_glass` (SionCuratedPropsRenderer BuildWeatheredMaterial!)
        m["window_glass"] = _make_solid_mat("window_glass", (0.52, 0.68, 0.78, 0.34), metallic=0.08, roughness=0.08)
        # Solid semantic accent materials (zero extra JPEG bytes!)
        m["safety_red"] = _make_solid_mat("mat_safety_red", (0.76, 0.11, 0.09, 1.0), metallic=0.18, roughness=0.40)
        m["av_beacon"] = _make_solid_mat("mat_av_beacon", (0.95, 0.16, 0.10, 1.0), metallic=0.0, roughness=0.25,
                                         emission=(1.0, 0.18, 0.10, 1.0), em_strength=1.8)
        m["safety_white"] = _make_solid_mat("mat_safety_white", (0.90, 0.89, 0.86, 1.0), metallic=0.05, roughness=0.48)
        m["rack_blue"] = _make_solid_mat("mat_rack_blue", (0.09, 0.28, 0.62, 1.0), metallic=0.28, roughness=0.44)
        m["dumpster_blue"] = _make_solid_mat("mat_dumpster_blue", (0.11, 0.31, 0.56, 1.0), metallic=0.30, roughness=0.55)
        m["forklift_orange"] = _make_solid_mat("mat_forklift_orange", (0.92, 0.21, 0.02, 1.0), metallic=0.18, roughness=0.36)
        m["rubber"] = _make_solid_mat("mat_rubber", (0.07, 0.07, 0.08, 1.0), metallic=0.0, roughness=0.92)
        m["xfmr_olive"] = _make_solid_mat("mat_xfmr_olive", (0.29, 0.34, 0.31, 1.0), metallic=0.42, roughness=0.52)
        m["porcelain"] = _make_solid_mat("mat_porcelain", (0.40, 0.20, 0.12, 1.0), metallic=0.05, roughness=0.18)
        m["copper"] = _make_solid_mat("mat_copper", (0.76, 0.41, 0.20, 1.0), metallic=0.90, roughness=0.30)
        m["ev_green"] = _make_solid_mat("mat_ev_green", (0.16, 0.62, 0.28, 1.0), metallic=0.10, roughness=0.36)
        m["drum_blue"] = _make_solid_mat("mat_drum_blue", (0.09, 0.29, 0.66, 1.0), metallic=0.36, roughness=0.42)
        m["cable_black"] = _make_solid_mat("mat_cable_black", (0.08, 0.09, 0.10, 1.0), metallic=0.45, roughness=0.55)
        m["scrap_dark"] = _make_solid_mat("mat_scrap_dark", (0.26, 0.24, 0.22, 1.0), metallic=0.15, roughness=0.86)
        m["pipe_inner"] = _make_solid_mat("mat_pipe_inner", (0.09, 0.10, 0.11, 1.0), metallic=0.1, roughness=0.9)
        m["wood_end"] = _make_solid_mat("mat_wood_end", (0.62, 0.42, 0.23, 1.0), metallic=0.0, roughness=0.86)
        m["yellow_paint"] = _make_solid_mat("mat_yellow_paint", (0.90, 0.72, 0.08, 1.0), metallic=0.15, roughness=0.44)
        return m

    # -----------------------------------------------------------------------
    # Geometry Builder (explicit outward normals, clean UVs, NO recalc on quads!)
    # -----------------------------------------------------------------------
    class MeshBuilder:
        def __init__(self, name: str, mats: dict[str, Any]):
            self.name = name
            self.mats = mats
            self.bm = bmesh.new()
            self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
            self.mat_order: list[str] = []
            self.mat_idx: dict[str, int] = {}

        def _mi(self, key: str) -> int:
            if key not in self.mat_idx:
                self.mat_idx[key] = len(self.mat_order)
                self.mat_order.append(key)
            return self.mat_idx[key]

        def _auto_uv(self, face, uv_scale: float = 0.5) -> None:
            n = face.normal
            ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
            for loop in face.loops:
                co = loop.vert.co
                if az >= ax and az >= ay:
                    u, v = co.x * uv_scale, co.y * uv_scale
                elif ax >= ay:
                    u, v = co.y * uv_scale, co.z * uv_scale
                else:
                    u, v = co.x * uv_scale, co.z * uv_scale
                loop[self.uv_layer].uv = (u, v)

        def add_box(self, center, size, rot_deg=(0.0, 0.0, 0.0), mat: str = "concrete", uv_scale: float = 0.45):
            sx, sy, sz = size
            xf = (
                Matrix.Translation(Vector(center))
                @ Euler([math.radians(a) for a in rot_deg], "XYZ").to_matrix().to_4x4()
                @ Matrix.Diagonal((sx, sy, sz, 1.0))
            )
            ret = bmesh.ops.create_cube(self.bm, size=1.0, matrix=xf)
            verts = ret["verts"]
            vset = set(verts)
            mi = self._mi(mat)
            faces = [f for f in self.bm.faces if all(v in vset for v in f.verts)]
            # Closed cube from create_cube already has outward normals
            for f in faces:
                f.normal_update()
                f.material_index = mi
                self._auto_uv(f, uv_scale)
            return faces

        def add_box_uv_top(self, center, size, rot_deg=(0.0, 0.0, 0.0), mat_top: str = "solar_pv", mat_side: str = "galv_steel", uv_scale: float = 0.6):
            """Box where the +Z local face receives exact [0,1]x[0,1] UVs (ideal for solar panels!)."""
            sx, sy, sz = size
            rot_m = Euler([math.radians(a) for a in rot_deg], "XYZ").to_matrix().to_4x4()
            xf = Matrix.Translation(Vector(center)) @ rot_m @ Matrix.Diagonal((sx, sy, sz, 1.0))
            local_up = (rot_m @ Vector((0, 0, 1))).normalized()
            local_x = (rot_m @ Vector((1, 0, 0))).normalized()
            local_y = (rot_m @ Vector((0, 1, 0))).normalized()
            ctr = Vector(center)
            ret = bmesh.ops.create_cube(self.bm, size=1.0, matrix=xf)
            vset = set(ret["verts"])
            mi_top, mi_side = self._mi(mat_top), self._mi(mat_side)
            for f in self.bm.faces:
                if not all(v in vset for v in f.verts):
                    continue
                f.normal_update()
                if f.normal.dot(local_up) > 0.9:
                    f.material_index = mi_top
                    for loop in f.loops:
                        d = loop.vert.co - ctr
                        u = (d.dot(local_x) / sx) + 0.5
                        v = (d.dot(local_y) / sy) + 0.5
                        loop[self.uv_layer].uv = (u, v)
                else:
                    f.material_index = mi_side
                    self._auto_uv(f, uv_scale)

        def add_cyl(self, center, r_bot: float, r_top: float, height: float, segs: int = 12,
                    rot_deg=(0.0, 0.0, 0.0), mat: str = "galv_steel", uv_scale: float = 0.5, cap_mat: str | None = None):
            xf = (
                Matrix.Translation(Vector(center))
                @ Euler([math.radians(a) for a in rot_deg], "XYZ").to_matrix().to_4x4()
            )
            ret = bmesh.ops.create_cone(
                self.bm, cap_ends=True, cap_tris=False, segments=segs,
                radius1=r_bot, radius2=r_top, depth=height, matrix=xf
            )
            vset = set(ret["verts"])
            mi = self._mi(mat)
            mi_cap = self._mi(cap_mat) if cap_mat else mi
            up = (Euler([math.radians(a) for a in rot_deg], "XYZ").to_matrix() @ Vector((0, 0, 1))).normalized()
            for f in self.bm.faces:
                if all(v in vset for v in f.verts):
                    f.normal_update()
                    f.material_index = mi_cap if (cap_mat and abs(f.normal.dot(up)) > 0.92) else mi
                    self._auto_uv(f, uv_scale)

        def add_cyl_between(self, p0, p1, r0: float, r1: float | None = None, segs: int = 6,
                            mat: str = "crane_yellow", uv_scale: float = 0.6):
            if r1 is None:
                r1 = r0
            v0, v1 = Vector(p0), Vector(p1)
            dv = v1 - v0
            length = dv.length
            if length < 1e-4:
                return
            mid = (v0 + v1) * 0.5
            quat = Vector((0, 0, 1)).rotation_difference(dv.normalized())
            xf = Matrix.Translation(mid) @ quat.to_matrix().to_4x4()
            ret = bmesh.ops.create_cone(
                self.bm, cap_ends=True, cap_tris=False, segments=segs,
                radius1=r0, radius2=r1, depth=length, matrix=xf
            )
            vset = set(ret["verts"])
            mi = self._mi(mat)
            for f in self.bm.faces:
                if all(v in vset for v in f.verts):
                    f.normal_update()
                    f.material_index = mi
                    self._auto_uv(f, uv_scale)

        def add_beam_between(self, p0, p1, wx: float, wy: float, mat: str = "crane_yellow", uv_scale: float = 0.5):
            v0, v1 = Vector(p0), Vector(p1)
            dv = v1 - v0
            length = dv.length
            if length < 1e-4:
                return
            mid = (v0 + v1) * 0.5
            quat = Vector((0, 0, 1)).rotation_difference(dv.normalized())
            xf = Matrix.Translation(mid) @ quat.to_matrix().to_4x4() @ Matrix.Diagonal((wx, wy, length, 1.0))
            ret = bmesh.ops.create_cube(self.bm, size=1.0, matrix=xf)
            vset = set(ret["verts"])
            mi = self._mi(mat)
            for f in self.bm.faces:
                if all(v in vset for v in f.verts):
                    f.normal_update()
                    f.material_index = mi
                    self._auto_uv(f, uv_scale)

        def add_dome_cap(self, center, radius: float, depth: float, rot_deg=(0.0, 0.0, 0.0),
                         segs: int = 16, mat: str = "tank_white"):
            """Outward-facing hemispherical end cap oriented along local +Z."""
            rot_m = Euler([math.radians(a) for a in rot_deg], "XYZ").to_matrix().to_4x4()
            xf = Matrix.Translation(Vector(center)) @ rot_m
            mi = self._mi(mat)
            rings = 3
            ring_verts = []
            for ri in range(rings):
                phi = (ri / rings) * (math.pi * 0.48)
                rr = radius * math.cos(phi)
                zz = depth * math.sin(phi)
                rv = []
                for si in range(segs):
                    th = (si / segs) * 2.0 * math.pi
                    rv.append(self.bm.verts.new(xf @ Vector((rr * math.cos(th), rr * math.sin(th), zz))))
                ring_verts.append(rv)
            apex = self.bm.verts.new(xf @ Vector((0, 0, depth)))
            for ri in range(rings - 1):
                for si in range(segs):
                    s2 = (si + 1) % segs
                    f = self.bm.faces.new((ring_verts[ri][si], ring_verts[ri][s2], ring_verts[ri + 1][s2], ring_verts[ri + 1][si]))
                    f.normal_update()
                    f.material_index = mi
                    self._auto_uv(f, 0.4)
            top_r = ring_verts[-1]
            for si in range(segs):
                s2 = (si + 1) % segs
                f = self.bm.faces.new((top_r[si], top_r[s2], apex))
                f.normal_update()
                f.material_index = mi
                self._auto_uv(f, 0.4)

        def add_front_sign_quad(self, center, width: float, height: float, mat: str):
            """Open graphic quad strictly facing -Y (glTF +Z) with exact upright non-mirrored UVs!
            Never calls recalc_face_normals."""
            cx, cy, cz = center
            hw, hh = width * 0.5, height * 0.5
            # CCW winding viewed from -Y looking +Y: BL -> BR -> TR -> TL
            v_bl = self.bm.verts.new((cx - hw, cy, cz - hh))
            v_br = self.bm.verts.new((cx + hw, cy, cz - hh))
            v_tr = self.bm.verts.new((cx + hw, cy, cz + hh))
            v_tl = self.bm.verts.new((cx - hw, cy, cz + hh))
            f = self.bm.faces.new((v_bl, v_br, v_tr, v_tl))
            f.normal_update()
            assert f.normal.dot(Vector((0.0, -1.0, 0.0))) > 0.999, f"Bad sign normal: {f.normal}"
            f.material_index = self._mi(mat)
            uvs = ((0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0))
            for loop, uv in zip(f.loops, uvs):
                loop[self.uv_layer].uv = uv
            return f

        def finalize_and_export(self, out_path: pathlib.Path) -> None:
            for o in list(bpy.data.objects):
                bpy.data.objects.remove(o, do_unlink=True)
            for m in list(bpy.data.meshes):
                bpy.data.meshes.remove(m)
            mesh = bpy.data.meshes.new(self.name)
            self.bm.to_mesh(mesh)
            self.bm.free()
            for key in self.mat_order:
                mesh.materials.append(self.mats[key])
            mesh.update()
            obj = bpy.data.objects.new(self.name, mesh)
            bpy.context.scene.collection.objects.link(obj)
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
                export_jpeg_quality=72,
                export_draco_mesh_compression_enable=False,
            )

    # -----------------------------------------------------------------------
    # Prop 1: Iconic Swiss Yellow Lattice-Steel Construction Tower Crane
    # (24 m mast + 18 m counterweighted jib + operator cab w/ window_glass + -0.8 m ballast base)
    # -----------------------------------------------------------------------
    def build_tower_crane(mats, out_path: pathlib.Path):
        mb = MeshBuilder("industrial_yellow_tower_crane", mats)

        # Heavy concrete ballast base pad (4.6 x 4.6 m, top +0.16 m, skirt -0.80 m)
        mb.add_box((0.0, 0.0, -0.32), (4.60, 4.60, 0.96), mat="concrete", uv_scale=0.35)
        # 4 stacked precast concrete ballast blocks on cross-frame beams
        mb.add_box((0.0, 0.0, 0.36), (4.10, 0.65, 0.42), mat="dark_steel")
        mb.add_box((0.0, 0.0, 0.36), (0.65, 4.10, 0.42), mat="dark_steel")
        for sx in (-1.35, 1.35):
            for sy in (-1.35, 1.35):
                mb.add_box((sx, sy, 0.62), (1.28, 1.28, 0.72), mat="concrete", uv_scale=0.55)
        # Steel anchor base plate & 4 diagonal corner buttress struts into mast
        mb.add_box((0.0, 0.0, 0.64), (1.92, 1.92, 0.16), mat="crane_yellow")
        hs = 0.72  # mast half-width (1.44 m square truss)
        for sx in (-1, 1):
            for sy in (-1, 1):
                mb.add_beam_between((sx * 1.65, sy * 1.65, 0.52), (sx * hs, sy * hs, 2.35), 0.14, 0.14, mat="crane_yellow")

        # 24 m tall open lattice mast (12 bays x 2.0 m, z = 0.65 .. 24.65 m)
        z_bot, z_top, n_bays = 0.65, 24.65, 12
        bay_h = (z_top - z_bot) / n_bays
        corners = [(-hs, -hs), (hs, -hs), (hs, hs), (-hs, hs)]
        # 4 continuous vertical corner chords
        for cx, cy in corners:
            mb.add_beam_between((cx, cy, z_bot), (cx, cy, z_top), 0.13, 0.13, mat="crane_yellow")
        # Horizontal frames & alternating diagonal X-bracing per bay
        for bi in range(n_bays + 1):
            bz = z_bot + bi * bay_h
            bmat = "safety_red" if bi in (10,) else ("safety_white" if bi in (11,) else "crane_yellow")
            for fi in range(4):
                p0 = corners[fi]
                p1 = corners[(fi + 1) % 4]
                mb.add_beam_between((p0[0], p0[1], bz), (p1[0], p1[1], bz), 0.08, 0.08, mat=bmat)
            if bi < n_bays:
                bz1 = bz + bay_h
                dmat = "safety_red" if bi == 10 else ("safety_white" if bi == 11 else "crane_yellow")
                for fi in range(4):
                    p0 = corners[fi]
                    p1 = corners[(fi + 1) % 4]
                    if (bi + fi) % 2 == 0:
                        mb.add_beam_between((p0[0], p0[1], bz), (p1[0], p1[1], bz1), 0.065, 0.065, mat=dmat)
                    else:
                        mb.add_beam_between((p1[0], p1[1], bz), (p0[0], p0[1], bz1), 0.065, 0.065, mat=dmat)
        # Internal vertical access ladder shaft
        for lz in range(1, n_bays, 2):
            mb.add_box((0.0, 0.35, z_bot + lz * bay_h), (0.68, 0.68, 0.05), mat="galv_steel")
        mb.add_beam_between((-0.22, 0.12, z_bot + 0.5), (-0.22, 0.12, z_top), 0.035, 0.035, mat="galv_steel")
        mb.add_beam_between((0.22, 0.12, z_bot + 0.5), (0.22, 0.12, z_top), 0.035, 0.035, mat="galv_steel")

        # Slewing ring turntable platform at top of mast (z = 24.65 .. 25.35 m)
        mb.add_cyl((0.0, 0.0, 24.92), 1.05, 1.05, 0.55, segs=12, mat="dark_steel")
        mb.add_box((0.0, 0.0, 25.28), (2.10, 1.95, 0.22), mat="crane_yellow")

        # Side-mounted operator cab with panoramic untextured `window_glass`!
        cab_x, cab_y, cab_z = 0.55, -1.52, 24.10
        mb.add_box((cab_x, cab_y + 0.42, cab_z - 0.72), (1.35, 1.25, 0.12), mat="dark_steel")
        # Back & roof solid steel shell
        mb.add_box((cab_x, cab_y + 0.48, cab_z + 0.10), (1.28, 0.16, 1.72), mat="crane_yellow")
        mb.add_box((cab_x, cab_y - 0.02, cab_z + 0.94), (1.32, 1.28, 0.12), mat="crane_yellow")
        # Lower apron skirt
        mb.add_box((cab_x, cab_y - 0.02, cab_z - 0.52), (1.28, 1.18, 0.42), mat="crane_yellow")
        # Corner mullions
        for sx in (-0.60, 0.60):
            mb.add_beam_between((cab_x + sx, cab_y - 0.56, cab_z - 0.32), (cab_x + sx, cab_y - 0.56, cab_z + 0.88), 0.08, 0.08, mat="dark_steel")
            mb.add_beam_between((cab_x + sx, cab_y + 0.44, cab_z - 0.32), (cab_x + sx, cab_y + 0.44, cab_z + 0.88), 0.08, 0.08, mat="dark_steel")
        # Panoramic translucent `window_glass` cab panes (front, left, right)
        mb.add_box((cab_x, cab_y - 0.58, cab_z + 0.28), (1.16, 0.04, 1.16), mat="window_glass")
        mb.add_box((cab_x - 0.61, cab_y - 0.06, cab_z + 0.28), (0.04, 0.98, 1.16), mat="window_glass")
        mb.add_box((cab_x + 0.61, cab_y - 0.06, cab_z + 0.28), (0.04, 0.98, 1.16), mat="window_glass")
        # Operator cab walkway catwalk railing
        mb.add_box((cab_x + 0.10, cab_y + 0.42, cab_z - 0.62), (1.95, 0.32, 0.06), mat="galv_steel")

        # 4.5 m cathead A-frame tower peak (z = 25.38 .. 29.85 m)
        peak = (0.0, 0.0, 29.85)
        for sx, sy in [(-0.78, -0.78), (0.78, -0.78), (0.78, 0.78), (-0.78, 0.78)]:
            mb.add_beam_between((sx, sy, 25.35), (0.0, 0.0, 29.65), 0.11, 0.11, mat="crane_yellow")
        mb.add_box((0.0, 0.0, 29.75), (0.58, 0.58, 0.34), mat="safety_red")
        # Glowing red aviation obstruction beacon at peak
        mb.add_cyl((0.0, 0.0, 30.12), 0.12, 0.10, 0.38, segs=8, mat="av_beacon")

        # 18.0 m forward triangular lattice jib (+X: x = 0.0 .. +18.0 m, z = 25.45 .. 26.85 m)
        jib_len = 18.0
        jib_bays = 10
        jdx = jib_len / jib_bays
        jw = 0.62  # half-width of bottom chords
        zb, zt = 25.45, 26.82
        mb.add_beam_between((0.0, -jw, zb), (jib_len, -jw, zb), 0.10, 0.10, mat="crane_yellow")
        mb.add_beam_between((0.0, jw, zb), (jib_len, jw, zb), 0.10, 0.10, mat="crane_yellow")
        mb.add_beam_between((0.0, 0.0, zt), (jib_len, 0.0, zt), 0.11, 0.11, mat="crane_yellow")
        for bi in range(jib_bays + 1):
            x = bi * jdx
            bm = "safety_red" if bi in (9,) else ("safety_white" if bi in (8,) else "crane_yellow")
            mb.add_beam_between((x, -jw, zb), (x, jw, zb), 0.06, 0.06, mat=bm)
            mb.add_beam_between((x, -jw, zb), (x, 0.0, zt), 0.06, 0.06, mat=bm)
            mb.add_beam_between((x, jw, zb), (x, 0.0, zt), 0.06, 0.06, mat=bm)
            if bi < jib_bays:
                x1 = x + jdx
                if bi % 2 == 0:
                    mb.add_beam_between((x, -jw, zb), (x1, 0.0, zt), 0.055, 0.055, mat=bm)
                    mb.add_beam_between((x, jw, zb), (x1, 0.0, zt), 0.055, 0.055, mat=bm)
                else:
                    mb.add_beam_between((x1, -jw, zb), (x, 0.0, zt), 0.055, 0.055, mat=bm)
                    mb.add_beam_between((x1, jw, zb), (x, 0.0, zt), 0.055, 0.055, mat=bm)
        # Red jib tip cap & small aviation tip light
        mb.add_box((jib_len + 0.25, 0.0, zb + 0.50), (0.50, 0.90, 0.65), mat="safety_red")
        mb.add_cyl((jib_len + 0.25, 0.0, zb + 1.00), 0.09, 0.08, 0.26, segs=6, mat="av_beacon")

        # 6.8 m rear counter-jib (-X: x = 0.0 .. -6.8 m) with heavy precast concrete counterweight slabs
        cj_len = -6.8
        for sy in (-0.72, 0.72):
            mb.add_beam_between((0.0, sy, 25.55), (cj_len, sy, 25.55), 0.16, 0.24, mat="crane_yellow")
            mb.add_beam_between((0.0, sy, 26.35), (cj_len, sy, 26.35), 0.05, 0.05, mat="galv_steel")
        for cx in (-1.8, -3.4, -5.0, -6.5):
            mb.add_beam_between((cx, -0.72, 25.55), (cx, 0.72, 25.55), 0.12, 0.14, mat="crane_yellow")
            mb.add_beam_between((cx, -0.72, 25.55), (cx, -0.72, 26.35), 0.045, 0.045, mat="galv_steel")
            mb.add_beam_between((cx, 0.72, 25.55), (cx, 0.72, 26.35), 0.045, 0.045, mat="galv_steel")
        # Hoist winch housing & 4 concrete counterweight slabs
        mb.add_box((-2.25, 0.0, 26.10), (1.75, 1.32, 0.95), mat="dark_steel")
        for wi in range(4):
            mb.add_box((-4.55 - wi * 0.56, 0.0, 26.05), (0.46, 1.56, 1.48), mat="concrete", uv_scale=0.55)

        # Diagonal steel pendant tension stays from cathead peak to jib & counter-jib!
        mb.add_cyl_between(peak, (10.8, 0.0, zt + 0.05), 0.048, 0.048, segs=6, mat="dark_steel")
        mb.add_cyl_between(peak, (16.2, 0.0, zt + 0.05), 0.042, 0.042, segs=6, mat="dark_steel")
        mb.add_cyl_between(peak, (-6.2, -0.68, 25.70), 0.052, 0.052, segs=6, mat="dark_steel")
        mb.add_cyl_between(peak, (-6.2, 0.68, 25.70), 0.052, 0.052, segs=6, mat="dark_steel")

        # Trolley carriage riding at x = 11.4 m + dual steel hoist cables + hazard hook block!
        tx = 11.4
        mb.add_box((tx, 0.0, zb - 0.14), (1.15, 1.36, 0.24), mat="dark_steel")
        mb.add_cyl_between((tx, -0.24, zb - 0.24), (tx, -0.24, 15.80), 0.024, 0.024, segs=5, mat="cable_black")
        mb.add_cyl_between((tx, 0.24, zb - 0.24), (tx, 0.24, 15.80), 0.024, 0.024, segs=5, mat="cable_black")
        # Hazard-striped sheave hook block + forged dark-steel hook
        mb.add_box((tx, 0.0, 15.42), (0.64, 0.56, 0.78), mat="hazard", uv_scale=1.1)
        mb.add_cyl((tx, 0.0, 14.88), 0.08, 0.12, 0.34, segs=8, mat="dark_steel")
        mb.add_cyl_between((tx, 0.0, 14.72), (tx + 0.22, 0.0, 14.48), 0.065, 0.055, segs=6, mat="dark_steel")
        mb.add_cyl_between((tx + 0.22, 0.0, 14.48), (tx - 0.08, 0.0, 14.34), 0.055, 0.042, segs=6, mat="dark_steel")

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Prop 2: Modern Swiss Photovoltaic Solar Carport Bay (12 m x 5.5 m)
    # -----------------------------------------------------------------------
    def build_solar_carport(mats, out_path: pathlib.Path):
        mb = MeshBuilder("industrial_solar_carport_bay", mats)

        # Concrete parking bay foundation slab (12.0 x 5.5 m, top +0.12 m, skirt -0.60 m)
        mb.add_box((0.0, 0.0, -0.24), (12.00, 5.50, 0.72), mat="concrete", uv_scale=0.35)
        # Subtle white stall divider lines & concrete wheel stops (4 bays across 12 m!)
        for bx in (-3.0, 0.0, 3.0):
            mb.add_box((bx, -0.20, 0.132), (0.11, 4.65, 0.025), mat="safety_white")
        for sx in (-4.5, -1.5, 1.5, 4.5):
            mb.add_box((sx, 1.65, 0.18), (1.75, 0.22, 0.12), mat="safety_white")

        # 4 heavy steel cantilever columns along back row (y = +1.95 m) with concrete plinths & yellow bollards
        col_xs = (-4.5, -1.5, 1.5, 4.5)
        tilt_deg = 11.5  # slopes down toward -Y (south)
        for cx in col_xs:
            # Concrete column plinth & steel base plate
            mb.add_cyl((cx, 1.95, 0.30), 0.32, 0.28, 0.36, segs=8, mat="concrete")
            mb.add_box((cx, 1.95, 0.50), (0.50, 0.50, 0.06), mat="dark_steel")
            # Heavy H-beam upright column rising to tilted roof underside
            mb.add_box((cx, 1.95, 1.96), (0.24, 0.30, 2.92), mat="dark_steel")
            # Angled cantilever steel roof rafter spanning y = -2.65 .. +2.55 m
            mb.add_box((cx, -0.05, 3.06), (0.18, 5.45, 0.22), rot_deg=(tilt_deg, 0.0, 0.0), mat="dark_steel")
            # Diagonal steel knee brace supporting front cantilever overhang
            mb.add_beam_between((cx, 1.85, 1.92), (cx, 0.20, 3.05), 0.12, 0.12, mat="galv_steel")
            # Rear shorter counterweight strut
            mb.add_beam_between((cx, 1.98, 2.38), (cx, 2.48, 3.48), 0.09, 0.09, mat="galv_steel")
            # Yellow steel impact-guard bollard flanking column base
            mb.add_cyl((cx - 0.36, 1.55, 0.52), 0.075, 0.075, 0.80, segs=8, mat="yellow_paint")

        # EV charging wall-box mounted on inner columns (-1.5 and +1.5)
        for cx in (-1.5, 1.5):
            mb.add_box((cx, 1.72, 1.32), (0.34, 0.20, 0.62), mat="safety_white")
            mb.add_box((cx, 1.615, 1.44), (0.24, 0.025, 0.20), mat="ev_green")
            mb.add_box((cx, 1.615, 1.18), (0.18, 0.03, 0.18), mat="dark_steel")

        # 3 longitudinal steel purlins tying rafters together
        for py in (-1.95, -0.05, 1.85):
            pz = 3.22 + (py + 0.05) * math.tan(math.radians(tilt_deg))
            mb.add_box((0.0, py, pz), (11.75, 0.12, 0.12), rot_deg=(tilt_deg, 0.0, 0.0), mat="galv_steel")

        # Continuous perimeter aluminum solar frame fascia & 6 crisp monocrystalline PV module banks!
        mb.add_box((0.0, -0.05, 3.29), (12.10, 5.58, 0.08), rot_deg=(tilt_deg, 0.0, 0.0), mat="galv_steel")
        for mi in range(6):
            mx = -4.92 + mi * 1.968
            for mj, my in enumerate((-1.42, 1.32)):
                mz = 3.36 + (my + 0.05) * math.tan(math.radians(tilt_deg))
                mb.add_box_uv_top(
                    (mx, my, mz), (1.88, 2.60, 0.06),
                    rot_deg=(tilt_deg, 0.0, 0.0),
                    mat_top="solar_pv", mat_side="galv_steel",
                )
        # Gutter drip channel along lower (-Y) edge
        mb.add_box((0.0, -2.76, 2.74), (12.12, 0.12, 0.14), mat="dark_steel")

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Prop 3: Fenced Swiss Electrical Transformer Substation Cage
    # (radiator fins, HV porcelain bushings, non-mirrored DANGER HAUTE TENSION sign!)
    # -----------------------------------------------------------------------
    def build_substation_cage(mats, out_path: pathlib.Path):
        mb = MeshBuilder("industrial_substation_cage", mats)

        # Concrete containment pad (5.2 x 4.4 m, top +0.12 m, skirt -0.60 m)
        mb.add_box((0.0, 0.0, -0.24), (5.20, 4.40, 0.72), mat="concrete", uv_scale=0.4)
        # Raised oil-bund retaining curb under transformer
        mb.add_box((0.0, 0.25, 0.18), (3.10, 2.30, 0.16), mat="concrete", uv_scale=0.5)

        # Main Swiss olive-grey oil-cooled transformer tank body
        mb.add_box((0.0, 0.25, 1.18), (2.25, 1.38, 1.88), mat="xfmr_olive", uv_scale=0.6)
        mb.add_box((0.0, 0.25, 2.15), (2.42, 1.54, 0.12), mat="dark_steel")
        # Galvanized cooling radiator fin banks on both left/right & front/back flanks
        for side_s in (-1, 1):
            for fi in range(6):
                fy = -0.28 + fi * 0.21
                mb.add_box((side_s * 1.38, fy, 1.16), (0.48, 0.055, 1.48), mat="galv_steel")
            # Top/bottom header manifolds linking fins to tank
            mb.add_cyl_between((side_s * 1.12, -0.32, 1.78), (side_s * 1.55, 0.78, 1.78), 0.06, 0.06, segs=6, mat="galv_steel")
            mb.add_cyl_between((side_s * 1.12, -0.32, 0.56), (side_s * 1.55, 0.78, 0.56), 0.06, 0.06, segs=6, mat="galv_steel")
        # Overhead cylindrical oil conservator expansion drum on angled support struts
        mb.add_cyl((-0.45, 0.65, 2.74), 0.28, 0.28, 1.45, segs=12, rot_deg=(0.0, 90.0, 0.0), mat="xfmr_olive")
        mb.add_beam_between((-0.85, 0.65, 2.18), (-0.85, 0.65, 2.55), 0.08, 0.08, mat="dark_steel")
        mb.add_beam_between((-0.05, 0.65, 2.18), (-0.05, 0.65, 2.55), 0.08, 0.08, mat="dark_steel")
        # Control marshalling cabinet mounted on right-front corner
        mb.add_box((0.92, -0.56, 1.02), (0.58, 0.28, 0.92), mat="galv_steel")

        # 3 tiered brown-glazed porcelain HV insulator bushings + copper busbars!
        for bx in (-0.65, 0.0, 0.65):
            mb.add_cyl((bx, -0.02, 2.34), 0.14, 0.11, 0.30, segs=8, mat="dark_steel")
            for ri in range(4):
                rz = 2.52 + ri * 0.16
                mb.add_cyl((bx, -0.02, rz), 0.145, 0.075, 0.09, segs=10, mat="porcelain")
                mb.add_cyl((bx, -0.02, rz + 0.08), 0.065, 0.065, 0.09, segs=8, mat="porcelain")
            # Copper top terminal cap & overhead busbar stub
            mb.add_cyl((bx, -0.02, 3.22), 0.055, 0.055, 0.14, segs=8, mat="copper")
            mb.add_cyl_between((bx, -0.02, 3.26), (bx, 0.85, 3.38), 0.022, 0.022, segs=5, mat="copper")

        # Perimeter galvanized steel fence cage (x = +-2.48, y = +-2.08, height 2.35 m)
        fx, fy, fh = 2.48, 2.08, 2.35
        # Corner & intermediate steel posts
        post_pts = [
            (-fx, -fy), (-0.82, -fy), (0.82, -fy), (fx, -fy),
            (fx, 0.0), (fx, fy), (0.0, fy), (-fx, fy), (-fx, 0.0),
        ]
        for px, py in post_pts:
            mb.add_box((px, py, 0.12 + fh * 0.5), (0.09, 0.09, fh), mat="galv_steel")
            mb.add_box((px, py, 0.16), (0.18, 0.18, 0.08), mat="dark_steel")
        # Top, mid, bottom perimeter rails + vertical steel security bars (zero alpha artifacts!)
        def add_fence_run(p0, p1, bar_step: float = 0.28):
            v0, v1 = Vector((p0[0], p0[1], 0.0)), Vector((p1[0], p1[1], 0.0))
            ln = (v1 - v0).length
            for rz in (0.28, 1.28, 2.32):
                mb.add_beam_between((p0[0], p0[1], rz), (p1[0], p1[1], rz), 0.05, 0.05, mat="galv_steel")
            n_bars = max(2, int(ln / bar_step))
            for bi in range(1, n_bars):
                t = bi / n_bars
                bx = p0[0] + (p1[0] - p0[0]) * t
                by = p0[1] + (p1[1] - p0[1]) * t
                mb.add_beam_between((bx, by, 0.24), (bx, by, 2.42), 0.026, 0.026, mat="galv_steel")

        # Back, left, right, and front flanking gate panels
        add_fence_run((-fx, fy), (fx, fy))
        add_fence_run((-fx, -fy), (-fx, fy))
        add_fence_run((fx, -fy), (fx, fy))
        add_fence_run((-fx, -fy), (-0.82, -fy))
        add_fence_run((0.82, -fy), (fx, -fy))
        # Double front service gate frame (y = -fy, x in [-0.82, +0.82])
        add_fence_run((-0.82, -fy), (0.82, -fy), bar_step=0.22)
        mb.add_beam_between((0.0, -fy, 0.24), (0.0, -fy, 2.42), 0.055, 0.055, mat="dark_steel")
        # Three barbed security outrigger rails along top edge
        for ox, oy in [(-fx, -fy), (fx, -fy), (fx, fy), (-fx, fy)]:
            mb.add_beam_between((ox, oy, 2.42), (ox * 1.07, oy * 1.07, 2.68), 0.038, 0.038, mat="galv_steel")

        # Yellow metal backing plate + crisp non-mirrored `DANGER HAUTE TENSION` sign quad facing -Y!
        mb.add_box((0.0, -fy - 0.055, 1.54), (0.96, 0.035, 0.72), mat="yellow_paint")
        mb.add_front_sign_quad((0.0, -fy - 0.078, 1.54), 0.90, 0.66, mat="sign_hv")

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Prop 4: Heavy Blue-Steel Cantilever Lumber & Galvanized Pipe Storage Rack
    # -----------------------------------------------------------------------
    def build_lumber_pipe_rack(mats, out_path: pathlib.Path):
        mb = MeshBuilder("industrial_lumber_pipe_rack", mats)

        # Concrete yard pad (6.4 x 2.8 m, top +0.12 m, skirt -0.60 m)
        mb.add_box((0.0, 0.0, -0.24), (6.40, 2.80, 0.72), mat="concrete", uv_scale=0.38)
        # Yellow corner hazard bump curbs
        for sx in (-1, 1):
            mb.add_box((sx * 2.92, -1.24, 0.19), (0.48, 0.16, 0.14), mat="hazard", uv_scale=1.2)

        # 4 heavy royal-blue H-section cantilever upright columns (spine at y = +0.55 m)
        col_xs = (-2.25, -0.75, 0.75, 2.25)
        arm_zs = (0.42, 1.52, 2.62)
        for cx in col_xs:
            # Long forward base foot beam + column upright
            mb.add_box((cx, -0.18, 0.22), (0.20, 1.85, 0.18), mat="rack_blue")
            mb.add_box((cx, 0.55, 1.98), (0.22, 0.24, 3.64), mat="rack_blue")
            mb.add_box((cx, 0.55, 3.82), (0.26, 0.28, 0.08), mat="rack_blue")
            # Cantilever storage arms projecting toward -Y (front) with front lip stops
            for az in arm_zs:
                mb.add_box((cx, -0.20, az), (0.14, 1.48, 0.12), mat="rack_blue")
                mb.add_box((cx, -0.92, az + 0.11), (0.14, 0.06, 0.14), mat="yellow_paint")

        # Rear diagonal steel X-bracing between upright pairs
        for i in range(3):
            x0, x1 = col_xs[i], col_xs[i + 1]
            mb.add_beam_between((x0, 0.62, 0.55), (x1, 0.62, 2.55), 0.055, 0.055, mat="galv_steel")
            mb.add_beam_between((x1, 0.62, 0.55), (x0, 0.62, 2.55), 0.055, 0.055, mat="galv_steel")
            mb.add_beam_between((x0, 0.62, 1.65), (x1, 0.62, 3.55), 0.055, 0.055, mat="galv_steel")

        # TIER 1 (lower): Bundled galvanized steel pipes (hex stack of 6 heavy tubes with black straps!)
        pipe_r = 0.135
        pipe_layout = [
            (-0.56, 0.48 + pipe_r), (-0.28, 0.48 + pipe_r), (0.00, 0.48 + pipe_r),
            (-0.42, 0.48 + pipe_r * 2.75), (-0.14, 0.48 + pipe_r * 2.75),
            (-0.28, 0.48 + pipe_r * 4.45),
        ]
        for py, pz in pipe_layout:
            mb.add_cyl((0.0, py, pz), pipe_r, pipe_r, 5.45, segs=10, rot_deg=(0.0, 90.0, 0.0),
                       mat="galv_steel", cap_mat="pipe_inner")
        for sx in (-1.65, 0.0, 1.65):
            mb.add_box((sx, -0.28, 0.80), (0.06, 0.90, 0.68), mat="dark_steel")

        # TIER 2 (middle): Strapped Valais alpine larch plank bundles
        mb.add_box((0.0, -0.26, 1.80), (5.55, 1.12, 0.44), mat="larch", uv_scale=0.55)
        mb.add_box((2.78, -0.26, 1.80), (0.04, 1.10, 0.42), mat="wood_end")
        mb.add_box((-2.78, -0.26, 1.80), (0.04, 1.10, 0.42), mat="wood_end")
        for sx in (-1.85, -0.35, 1.15, 2.15):
            mb.add_box((sx, -0.26, 1.80), (0.045, 1.15, 0.47), mat="dark_steel")

        # TIER 3 (top): Dual narrower squared construction timber stacks + dunnage sleepers
        for bx in (-1.45, 1.35):
            mb.add_box((bx, -0.22, 2.86), (2.45, 0.98, 0.36), mat="larch", uv_scale=0.6)
            for sx in (-0.8, 0.8):
                mb.add_box((bx + sx, -0.22, 2.86), (0.045, 1.02, 0.39), mat="dark_steel")
            # Timber pallet spacers
            mb.add_box((bx - 0.6, -0.22, 3.09), (0.12, 0.96, 0.10), mat="wood_end")
            mb.add_box((bx + 0.6, -0.22, 3.09), (0.12, 0.96, 0.10), mat="wood_end")
        # Extra half-stack of copper/steel rods on right-top
        for py in (-0.42, -0.18, 0.06):
            mb.add_cyl((1.35, py, 3.22), 0.085, 0.085, 2.52, segs=8, rot_deg=(0.0, 90.0, 0.0),
                       mat="galv_steel", cap_mat="pipe_inner")

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Prop 5: Parked Orange Swiss Electric Forklift + Stacked Euro-Pallets + Blue Dumpster
    # -----------------------------------------------------------------------
    def build_forklift_pallet_dock(mats, out_path: pathlib.Path):
        mb = MeshBuilder("industrial_forklift_pallet_dock", mats)

        # Concrete loading yard pad (5.4 x 4.0 m, top +0.12 m, skirt -0.60 m)
        mb.add_box((0.0, 0.0, -0.24), (5.40, 4.00, 0.72), mat="concrete", uv_scale=0.40)

        # --- Parked Orange Swiss Electric Counterbalance Forklift (left side, x=-1.18, facing -Y!) ---
        fx, fy = -1.18, -0.15
        # 4 rubber tires on steel hubs
        for wx, wy, wr, ww in [
            (fx - 0.56, fy - 0.62, 0.32, 0.22),
            (fx + 0.56, fy - 0.62, 0.32, 0.22),
            (fx - 0.50, fy + 0.72, 0.25, 0.18),
            (fx + 0.50, fy + 0.72, 0.25, 0.18),
        ]:
            mb.add_cyl((wx, wy, 0.12 + wr), wr, wr, ww, segs=12, rot_deg=(0.0, 90.0, 0.0), mat="rubber")
            mb.add_cyl((wx, wy, 0.12 + wr), wr * 0.52, wr * 0.52, ww + 0.025, segs=8, rot_deg=(0.0, 90.0, 0.0), mat="galv_steel")
        # Orange steel lower chassis tub & heavy rounded rear counterweight
        mb.add_box((fx, fy + 0.02, 0.52), (1.06, 1.88, 0.44), mat="forklift_orange")
        mb.add_box((fx, fy + 0.78, 0.88), (1.08, 0.62, 0.72), mat="forklift_orange")
        mb.add_box((fx, fy + 1.10, 0.90), (0.82, 0.05, 0.34), mat="dark_steel")  # rear vent grille
        # Red rear taillights
        for tx in (-0.42, 0.42):
            mb.add_box((fx + tx, fy + 1.10, 1.12), (0.14, 0.05, 0.08), mat="safety_red")
        # Seat & steering column
        mb.add_box((fx, fy + 0.26, 0.96), (0.48, 0.46, 0.16), mat="rubber")
        mb.add_box((fx, fy + 0.46, 1.24), (0.46, 0.12, 0.46), mat="rubber")
        mb.add_beam_between((fx, fy - 0.38, 0.74), (fx, fy - 0.18, 1.28), 0.09, 0.09, mat="dark_steel")
        mb.add_cyl((fx, fy - 0.18, 1.30), 0.18, 0.18, 0.045, segs=10, rot_deg=(28.0, 0.0, 0.0), mat="rubber")
        # 4-post dark steel overhead safety guard cage + untextured `window_glass` windshield & roof pane!
        for sx in (-0.46, 0.46):
            mb.add_beam_between((fx + sx, fy - 0.66, 0.72), (fx + sx, fy - 0.38, 2.08), 0.065, 0.065, mat="dark_steel")
            mb.add_beam_between((fx + sx, fy + 0.72, 1.22), (fx + sx, fy + 0.56, 2.08), 0.065, 0.065, mat="dark_steel")
        mb.add_box((fx, fy + 0.09, 2.10), (1.02, 1.04, 0.08), mat="dark_steel")
        mb.add_box((fx, fy - 0.54, 1.56), (0.86, 0.04, 0.88), rot_deg=(-12.0, 0.0, 0.0), mat="window_glass")
        mb.add_box((fx, fy + 0.09, 2.05), (0.86, 0.88, 0.03), mat="window_glass")
        # Amber strobe beacon on overhead guard
        mb.add_cyl((fx, fy + 0.42, 2.24), 0.065, 0.055, 0.18, segs=8, mat="yellow_paint")
        # Dual-stage upright steel mast + hydraulic cylinder + backrest + twin tapered steel forks!
        for sx in (-0.34, 0.34):
            mb.add_box((fx + sx, fy - 0.94, 1.44), (0.11, 0.16, 2.34), mat="dark_steel")
        mb.add_cyl((fx, fy - 0.96, 1.34), 0.055, 0.055, 1.82, segs=8, mat="galv_steel")
        mb.add_box((fx, fy - 1.08, 0.60), (0.98, 0.08, 0.64), mat="dark_steel")
        for sx in (-0.28, 0.28):
            mb.add_box((fx + sx, fy - 1.46, 0.18), (0.11, 0.98, 0.05), mat="galv_steel")
            mb.add_box((fx + sx, fy - 1.06, 0.42), (0.11, 0.07, 0.48), mat="dark_steel")

        # --- Stacked Euro-Pallet Freight (front-right, x=+1.18, y=-0.78) ---
        px, py = 1.18, -0.78
        mb.add_box((px, py, 0.19), (1.20, 0.82, 0.14), mat="larch", uv_scale=0.8)
        mb.add_box((px - 0.26, py, 0.54), (0.62, 0.72, 0.56), mat="cardboard", uv_scale=0.9)
        mb.add_box((px + 0.30, py, 0.49), (0.48, 0.66, 0.46), mat="cardboard", uv_scale=1.0)
        mb.add_box((px - 0.18, py, 1.02), (0.72, 0.58, 0.40), mat="cardboard", uv_scale=1.0)
        # Adjacent pallet carrying 2 ribbed blue chemical steel drums (x=+1.68, y=+0.15)
        mb.add_box((1.72, 0.18, 0.19), (1.22, 0.86, 0.14), mat="larch", uv_scale=0.8)
        for dx in (1.42, 2.00):
            mb.add_cyl((dx, 0.18, 0.70), 0.26, 0.26, 0.88, segs=12, mat="drum_blue")
            for rz in (0.46, 0.70, 0.94):
                mb.add_cyl((dx, 0.18, rz), 0.275, 0.275, 0.045, segs=12, mat="galv_steel")

        # --- Heavy Blue Industrial Roll-Off Skip Dumpster (rear-right, x=+1.08, y=+1.12) ---
        dx, dy = 1.08, 1.12
        mb.add_box((dx, dy, 0.68), (2.35, 1.32, 1.12), mat="dumpster_blue", uv_scale=0.55)
        # Reinforced top rim collar & vertical side ribs
        mb.add_box((dx, dy, 1.24), (2.46, 1.44, 0.10), mat="dark_steel")
        for rx in (-0.82, 0.0, 0.82):
            mb.add_box((dx + rx, dy - 0.68, 0.68), (0.09, 0.07, 1.08), mat="dumpster_blue")
            mb.add_box((dx + rx, dy + 0.68, 0.68), (0.09, 0.07, 1.08), mat="dumpster_blue")
        # Dark recessed scrap cavity + timber/scrap mound inside
        mb.add_box((dx, dy, 1.27), (2.18, 1.16, 0.06), mat="scrap_dark")
        mb.add_box((dx - 0.45, dy + 0.10, 1.34), (0.95, 0.42, 0.12), rot_deg=(8.0, 14.0, 22.0), mat="larch")
        mb.add_cyl((dx + 1.26, dy, 0.62), 0.09, 0.09, 0.20, segs=8, rot_deg=(0.0, 90.0, 0.0), mat="dark_steel")
        mb.add_cyl((dx - 1.26, dy, 0.62), 0.09, 0.09, 0.20, segs=8, rot_deg=(0.0, 90.0, 0.0), mat="dark_steel")

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Prop 6: Horizontal Silver-White Fuel/Water Tank in Concrete Containment Bund
    # -----------------------------------------------------------------------
    def build_fuel_storage_tank(mats, out_path: pathlib.Path):
        mb = MeshBuilder("industrial_fuel_storage_tank", mats)

        # Concrete containment bund base pad (6.2 x 3.4 m, top +0.12 m, skirt -0.60 m)
        mb.add_box((0.0, 0.0, -0.24), (6.20, 3.40, 0.72), mat="concrete", uv_scale=0.36)
        # Raised poured-concrete containment bund perimeter walls (top +0.58 m)
        wt, wh, wz = 0.24, 0.46, 0.35
        mb.add_box((0.0, -1.58, wz), (6.20, wt, wh), mat="concrete", uv_scale=0.5)
        mb.add_box((0.0, 1.58, wz), (6.20, wt, wh), mat="concrete", uv_scale=0.5)
        mb.add_box((-2.98, 0.0, wz), (wt, 2.94, wh), mat="concrete", uv_scale=0.5)
        mb.add_box((2.98, 0.0, wz), (wt, 2.94, wh), mat="concrete", uv_scale=0.5)
        # Yellow safety corner guard bollards flanking bund entrance corners
        for bx in (-2.95, 2.95):
            mb.add_cyl((bx, -1.58, 0.90), 0.075, 0.075, 0.65, segs=8, mat="yellow_paint")

        # Two heavy dark-steel saddle cradles on concrete plinths
        for sx in (-1.45, 1.45):
            mb.add_box((sx, 0.0, 0.36), (0.68, 1.72, 0.48), mat="concrete", uv_scale=0.6)
            mb.add_box((sx, 0.0, 0.86), (0.48, 1.56, 0.56), mat="dark_steel")

        # Horizontal silver-white cylindrical tank (4.4 m straight shell, r = 0.82 m, center z = 1.62 m!)
        tk_z, tk_r, tk_len = 1.62, 0.82, 4.30
        mb.add_cyl((0.0, 0.0, tk_z), tk_r, tk_r, tk_len, segs=18, rot_deg=(0.0, 90.0, 0.0), mat="tank_white", uv_scale=0.45)
        # Domed dished end caps
        mb.add_dome_cap((tk_len * 0.5, 0.0, tk_z), tk_r, 0.44, rot_deg=(0.0, 90.0, 0.0), segs=18, mat="tank_white")
        mb.add_dome_cap((-tk_len * 0.5, 0.0, tk_z), tk_r, 0.44, rot_deg=(0.0, -90.0, 0.0), segs=18, mat="tank_white")
        # Circumferential galvanized stiffening seam rings
        for rx in (-1.45, 0.0, 1.45):
            mb.add_cyl((rx, 0.0, tk_z), tk_r + 0.032, tk_r + 0.032, 0.09, segs=18, rot_deg=(0.0, 90.0, 0.0), mat="galv_steel")

        # Top manway hatch dome, vent stack & safety catwalk railing
        mb.add_cyl((-0.55, 0.0, tk_z + tk_r + 0.08), 0.34, 0.34, 0.22, segs=12, mat="galv_steel")
        mb.add_cyl((-0.55, 0.0, tk_z + tk_r + 0.20), 0.38, 0.38, 0.06, segs=12, mat="dark_steel")
        mb.add_cyl((1.35, 0.0, tk_z + tk_r + 0.42), 0.065, 0.065, 0.88, segs=8, mat="galv_steel")
        mb.add_cyl((1.35, 0.0, tk_z + tk_r + 0.88), 0.14, 0.05, 0.10, segs=8, mat="safety_red")
        # Top service walkway grating & yellow guardrail posts
        mb.add_box((0.25, 0.0, tk_z + tk_r + 0.06), (2.85, 0.62, 0.05), mat="galv_steel")
        for gx in (-1.10, 0.25, 1.60):
            mb.add_beam_between((gx, -0.32, tk_z + tk_r + 0.06), (gx, -0.32, tk_z + tk_r + 0.78), 0.035, 0.035, mat="yellow_paint")
        mb.add_beam_between((-1.10, -0.32, tk_z + tk_r + 0.78), (1.60, -0.32, tk_z + tk_r + 0.78), 0.035, 0.035, mat="yellow_paint")

        # Side galvanized steel access ladder (front-left)
        lx, ly = -1.95, -0.96
        for dx in (-0.22, 0.22):
            mb.add_beam_between((lx + dx, ly, 0.12), (lx + dx, ly + 0.12, tk_z + tk_r + 0.32), 0.038, 0.038, mat="galv_steel")
        for ri in range(8):
            rz = 0.38 + ri * 0.30
            mb.add_beam_between((lx - 0.22, ly + 0.02, rz), (lx + 0.22, ly + 0.02, rz), 0.028, 0.028, mat="galv_steel")

        # Piping manifold + red handwheel gate valves (right end)
        mb.add_cyl_between((2.38, -0.42, 0.92), (2.38, -0.42, 1.62), 0.055, 0.055, segs=8, mat="galv_steel")
        mb.add_cyl_between((2.05, -0.42, 1.62), (2.38, -0.42, 1.62), 0.055, 0.055, segs=8, mat="galv_steel")
        mb.add_cyl((2.38, -0.58, 1.08), 0.14, 0.14, 0.045, segs=10, rot_deg=(90.0, 0.0, 0.0), mat="safety_red")
        mb.add_box((2.42, -0.82, 0.72), (0.42, 0.28, 0.62), mat="galv_steel")

        # Crisp non-mirrored DIESEL / INFLAMMABLE warning placard on front tank wall (-Y / glTF +Z!)
        mb.add_box((0.0, -tk_r - 0.03, tk_z + 0.02), (1.38, 0.04, 0.70), mat="dark_steel")
        mb.add_front_sign_quad((0.0, -tk_r - 0.055, tk_z + 0.02), 1.32, 0.65, mat="sign_fuel")

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Build all 6 GLBs & verify strict <= 1.4 MiB budget + GLB contract audit
    # -----------------------------------------------------------------------
    with tempfile.TemporaryDirectory(prefix="w10_ind_tex_") as td:
        tex = generate_textures(pathlib.Path(td))
        mats = make_shared_mats(tex)
        build_tower_crane(mats, out_dir / "industrial_yellow_tower_crane.glb")
        build_solar_carport(mats, out_dir / "industrial_solar_carport_bay.glb")
        build_substation_cage(mats, out_dir / "industrial_substation_cage.glb")
        build_lumber_pipe_rack(mats, out_dir / "industrial_lumber_pipe_rack.glb")
        build_forklift_pallet_dock(mats, out_dir / "industrial_forklift_pallet_dock.glb")
        build_fuel_storage_tank(mats, out_dir / "industrial_fuel_storage_tank.glb")

    total_bytes = 0
    print(f"[W10-B BUILD] Exported {len(PROP_NAMES)} GLBs:")
    for n in PROP_NAMES:
        st = audit_glb(out_dir / f"{n}.glb")
        total_bytes += st["bytes"]
        extra = ""
        if st["glass"]:
            extra += f" glass={st['glass']}"
        if st["sign_min_dot"] is not None:
            extra += f" sign_dot={st['sign_min_dot']:.4f}"
        print(f"  - {n}.glb: {st['bytes']:,} B ({st['bytes']/1024:.1f} KiB) | tris={st['tris']} mats={st['materials']} imgs={st['images']} {st['mimes']}{extra}")
    print(f"  TOTAL: {total_bytes:,} bytes ({total_bytes/(1024*1024):.3f} MiB) / budget 1.400 MiB ({MAX_TOTAL_GLB_BYTES:,} B)")
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.4 MiB ceiling!")

    if preview_dir is not None:
        _render_previews(out_dir, preview_dir)


def _render_previews(out_dir: pathlib.Path, preview_dir: pathlib.Path) -> None:
    import bpy
    from mathutils import Vector

    def setup_scene(res=(1440, 900), sun_energy: float = 4.2):
        bpy.ops.wm.read_factory_settings(use_empty=True)
        sc = bpy.context.scene
        sc.render.engine = "BLENDER_EEVEE"
        sc.render.resolution_x, sc.render.resolution_y = res
        sc.render.resolution_percentage = 100
        sc.render.image_settings.file_format = "PNG"
        sc.view_settings.view_transform = "AgX" if "AgX" in [i.identifier for i in sc.view_settings.bl_rna.properties["view_transform"].enum_items] else "Filmic"
        sc.view_settings.look = "None"
        sc.view_settings.exposure = 0.0

        world = bpy.data.worlds.new("IndWorld")
        sc.world = world
        world.use_nodes = True
        bg = world.node_tree.nodes.get("Background")
        if bg:
            bg.inputs[0].default_value = (0.52, 0.68, 0.88, 1.0)
            bg.inputs[1].default_value = 0.88

        sun_data = bpy.data.lights.new("Sun", type="SUN")
        sun_data.energy = sun_energy
        sun_data.angle = math.radians(1.8)
        sun_obj = bpy.data.objects.new("Sun", sun_data)
        sc.collection.objects.link(sun_obj)
        sun_obj.rotation_euler = (math.radians(50), math.radians(14), math.radians(-35))

        fill_data = bpy.data.lights.new("Fill", type="SUN")
        fill_data.energy = 1.15
        fill_obj = bpy.data.objects.new("Fill", fill_data)
        sc.collection.objects.link(fill_obj)
        fill_obj.rotation_euler = (math.radians(64), 0.0, math.radians(142))
        return sc

    def add_ground_plane(sx: float, sy: float, col=(0.30, 0.31, 0.32, 1.0)):
        bpy.ops.mesh.primitive_plane_add(size=1.0, location=(0, 0, 0))
        gp = bpy.context.active_object
        gp.scale = (sx, sy, 1.0)
        mat = bpy.data.materials.new("YardAsphalt")
        mat.use_nodes = True
        bsdf = mat.node_tree.nodes.get("Principled BSDF")
        bsdf.inputs["Base Color"].default_value = col
        bsdf.inputs["Roughness"].default_value = 0.92
        gp.data.materials.append(mat)

    def aim_cam(pos, target, lens: float = 32.0):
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

    # 1) Contact sheet: 5 ground-level props + tower crane framing cleanly!
    sc = setup_scene(res=(1500, 920))
    add_ground_plane(64.0, 48.0, col=(0.31, 0.32, 0.33, 1.0))
    import_glb(out_dir / "industrial_solar_carport_bay.glb", loc=(-8.2, 5.8, 0.0), rot_z_deg=0.0)
    import_glb(out_dir / "industrial_lumber_pipe_rack.glb", loc=(3.2, 5.8, 0.0), rot_z_deg=0.0)
    import_glb(out_dir / "industrial_fuel_storage_tank.glb", loc=(12.2, 5.8, 0.0), rot_z_deg=0.0)
    import_glb(out_dir / "industrial_substation_cage.glb", loc=(-8.2, -4.6, 0.0), rot_z_deg=0.0)
    import_glb(out_dir / "industrial_forklift_pallet_dock.glb", loc=(1.8, -4.6, 0.0), rot_z_deg=0.0)
    import_glb(out_dir / "industrial_yellow_tower_crane.glb", loc=(11.2, -4.8, 0.0), rot_z_deg=-155.0)
    aim_cam((0.5, -28.0, 12.2), (1.8, 0.8, 3.2), lens=26.0)
    cs_path = preview_dir / "w10_contact_sheet.png"
    sc.render.filepath = str(cs_path)
    bpy.ops.render.render(write_still=True)

    # 2) Hero Ronquoz Industrial Yard Diorama (full 30 m tower crane + beacon inside frame!)
    sc = setup_scene(res=(1500, 920))
    add_ground_plane(100.0, 80.0, col=(0.28, 0.29, 0.30, 1.0))
    import_glb(out_dir / "industrial_yellow_tower_crane.glb", loc=(-6.5, 14.0, 0.0), rot_z_deg=-25.0)
    import_glb(out_dir / "industrial_solar_carport_bay.glb", loc=(8.5, 6.2, 0.0), rot_z_deg=0.0)
    import_glb(out_dir / "industrial_lumber_pipe_rack.glb", loc=(-7.8, 1.5, 0.0), rot_z_deg=12.0)
    import_glb(out_dir / "industrial_fuel_storage_tank.glb", loc=(11.2, -4.0, 0.0), rot_z_deg=-10.0)
    import_glb(out_dir / "industrial_substation_cage.glb", loc=(-1.2, -5.2, 0.0), rot_z_deg=0.0)
    import_glb(out_dir / "industrial_forklift_pallet_dock.glb", loc=(-9.4, -5.8, 0.0), rot_z_deg=15.0)
    aim_cam((18.5, -42.0, 15.8), (0.0, 4.0, 11.2), lens=21.0)
    dio_path = preview_dir / "w10_industrial_yard_diorama.png"
    sc.render.filepath = str(dio_path)
    bpy.ops.render.render(write_still=True)

    # 3) Close-up Sign & Detail Verification (DANGER HAUTE TENSION + forklift glass + unobstructed fuel placard!)
    sc = setup_scene(res=(1440, 760))
    add_ground_plane(36.0, 24.0, col=(0.30, 0.31, 0.32, 1.0))
    import_glb(out_dir / "industrial_substation_cage.glb", loc=(-4.6, 0.0, 0.0), rot_z_deg=0.0)
    import_glb(out_dir / "industrial_forklift_pallet_dock.glb", loc=(4.2, 0.0, 0.0), rot_z_deg=-8.0)
    import_glb(out_dir / "industrial_fuel_storage_tank.glb", loc=(0.4, 5.8, 0.0), rot_z_deg=0.0)
    aim_cam((-0.8, -9.2, 2.15), (0.2, 0.8, 1.48), lens=28.0)
    det_path = preview_dir / "w10_sign_and_glass_detail.png"
    sc.render.filepath = str(det_path)
    bpy.ops.render.render(write_still=True)

    print(f"[W10-B PREVIEW] Rendered {cs_path}, {dio_path}, {det_path}")


# ===========================================================================
# PART 2: PLACEMENT GENERATOR & HARD-CONTRACT AUDITOR (sion-venv)
# ===========================================================================

def _place_in_venv(out_dir: pathlib.Path, preview_dir: pathlib.Path | None) -> None:
    import numpy as np
    import imagecodecs

    sys.path.insert(0, str(REPO_ROOT / "tools" / "maps" / "sion" / "kits"))
    import place_curated_props as pcp

    # 1) Audit every GLB file before placing & read actual GLB Y-min (skirt depth)
    def read_glb_y_range(glb_path: pathlib.Path) -> tuple[float, float]:
        d = glb_path.read_bytes()
        jl, _ = struct.unpack_from("<II", d, 12)
        g = json.loads(d[20:20 + jl].decode("utf-8"))
        accs = g["accessors"]
        ymins, ymaxs = [], []
        for m in g["meshes"]:
            for pr in m["primitives"]:
                a = accs[pr["attributes"]["POSITION"]]
                ymins.append(a["min"][1])
                ymaxs.append(a["max"][1])
        return float(min(ymins)), float(max(ymaxs))

    total_bytes = 0
    glb_skirts: dict[str, float] = {}
    for n in PROP_NAMES:
        gp = out_dir / f"{n}.glb"
        st = audit_glb(gp)
        total_bytes += st["bytes"]
        ymin, ymax = read_glb_y_range(gp)
        glb_skirts[n] = -ymin
        print(f"  [AUDIT] {n}.glb: {st['bytes']:,} B, y=[{ymin:.3f}, {ymax:.3f}] m, glass={st['glass']}, sign_dot={st['sign_min_dot']}")
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.4 MiB budget!")

    # 2) Load exact heightmap_05m.u16z matching SionMapLoader.SampleBaseDemBilinear bit-for-bit!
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

    def sample_dense_grid_pts(x: float, z: float, yaw_deg: float,
                              xmin: float, xmax: float, zmin: float, zmax: float,
                              grid_step: float = 0.5) -> list[tuple[float, float]]:
        nx = max(2, int(math.ceil((xmax - xmin) / grid_step)))
        nz = max(2, int(math.ceil((zmax - zmin) / grid_step)))
        xs = np.linspace(xmin, xmax, nx + 1)
        zs = np.linspace(zmin, zmax, nz + 1)
        return [_local_to_world(x, z, yaw_deg, float(lx), float(lz)) for lx in xs for lz in zs]

    def sample_key_pts(x: float, z: float, yaw_deg: float,
                       xmin: float, xmax: float, zmin: float, zmax: float) -> list[tuple[float, float]]:
        xm, zm = 0.5 * (xmin + xmax), 0.5 * (zmin + zmax)
        return [_local_to_world(x, z, yaw_deg, lx, lz) for lx in (xmin, xm, xmax) for lz in (zmin, zm, zmax)]

    # 3) Load surface mask (water alpha channel!)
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

    # 4) Spatial hash indexes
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

    def min_bldg_dist(x: float, z: float, search_cells: int = 2) -> float:
        gx, gz = int(math.floor(x / 24.0)), int(math.floor(z / 24.0))
        best = 999.0
        for dx in range(-search_cells, search_cells + 1):
            for dz in range(-search_cells, search_cells + 1):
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
        rad = math.hypot(hl, hw) + 14.0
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
        rad = math.hypot(hl, hw) + 14.0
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

    # 5) Evaluate candidate against ALL hard contracts!
    placed: list[dict[str, Any]] = []
    placed_bounds: list[tuple[float, float, float, str]] = []  # (x, z, circumradius, asset)

    def try_eval_candidate(asset: str, x: float, z: float, yaw_deg: float, sc: float) -> dict[str, Any] | None:
        if math.hypot(x - STADE_CENTER_XZ[0], z - STADE_CENTER_XZ[1]) < STADE_EXCL_RADIUS:
            return None
        sp = PROP_SPECS[asset]
        xmin, xmax = sp["pad_xmin"] * sc, sp["pad_xmax"] * sc
        zmin, zmax = sp["pad_zmin"] * sc, sp["pad_zmax"] * sc
        pad_top = sp["pad_top"] * sc
        skirt = glb_skirts[asset] * sc
        bldg_req = sp["bldg_clear"]
        rad = max(
            math.hypot(xmin, zmin), math.hypot(xmin, zmax),
            math.hypot(xmax, zmin), math.hypot(xmax, zmax),
        )

        # Pairwise clearance vs our own placed props (extra spacing between cranes!)
        for px, pz, prad, pa in placed_bounds:
            min_gap = 65.0 if (asset == "industrial_yellow_tower_crane" and pa == asset) else (rad + prad + 1.8)
            if math.hypot(x - px, z - pz) < min_gap:
                return None

        # Crane airborne jib building clearance check around center
        if asset == "industrial_yellow_tower_crane":
            if min_bldg_dist(x, z, search_cells=2) < bldg_req:
                return None

        key_pts = sample_key_pts(x, z, yaw_deg, xmin, xmax, zmin, zmax)
        for px, pz in key_pts:
            if min_existing_dist(px, pz) < 4.5:
                return None
            if min_bldg_dist(px, pz, search_cells=1) < (bldg_req if asset == "industrial_yellow_tower_crane" else 4.2):
                return None
            if min_tree_dist(px, pz) < 4.0:
                return None
            if water_alpha_radius(px, pz, 5.0):
                return None
            if min_graded_cut_dist(px, pz) < 10.5:
                return None
            if rstr.sample(px, pz) is not None:
                return None

        # Dense 0.5 m interior grounding check across ENTIRE base pad footprint!
        dense_pts = sample_dense_grid_pts(x, z, yaw_deg, xmin, xmax, zmin, zmax, grid_step=0.5)
        ys = sample_hm_batch(dense_pts)
        cy = sample_hm(x, z)
        min_y, max_y = float(ys.min()), float(ys.max())
        max_dem_dy = max_y - min_y
        if max_dem_dy > 0.20:
            return None

        y_off = max(0.0, max_y - cy + 0.046 - pad_top)
        if y_off > 0.08:
            return None
        deck_margin = (cy + y_off + pad_top) - max_y
        skirt_margin = min_y - (cy + y_off - skirt)
        if deck_margin < 0.045 or skirt_margin <= 0.25:
            return None

        # Check ALL dense interior points off RSTR (0 carriageway / marking / track!)
        for px, pz in dense_pts:
            if rstr.sample(px, pz) is not None:
                return None

        return {
            "kit": "props/ronquoz_industrial_life",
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
            "skirtMarginM": round(skirt_margin, 3),
            "_rad": rad,
        }

    # 6) Deliberate curated Industrial Zones matching Critic 3!
    # South of SBB rail yard (Ronquoz West/Central/East, Potences), outer commercial lots north/west of Stade, & East Industrial
    zones = [
        ("ronquoz_west_logistics", -860, -470, 505, 860, [
            "industrial_yellow_tower_crane",
            "industrial_solar_carport_bay",
            "industrial_solar_carport_bay",
            "industrial_lumber_pipe_rack",
            "industrial_lumber_pipe_rack",
            "industrial_forklift_pallet_dock",
            "industrial_forklift_pallet_dock",
            "industrial_substation_cage",
            "industrial_fuel_storage_tank",
            "industrial_fuel_storage_tank",
            "industrial_substation_cage",
            "industrial_solar_carport_bay",
            "industrial_forklift_pallet_dock",
        ], 8.0),
        ("ronquoz_central_yard", -470, 95, 520, 880, [
            "industrial_yellow_tower_crane",
            "industrial_solar_carport_bay",
            "industrial_solar_carport_bay",
            "industrial_lumber_pipe_rack",
            "industrial_lumber_pipe_rack",
            "industrial_forklift_pallet_dock",
            "industrial_forklift_pallet_dock",
            "industrial_substation_cage",
            "industrial_substation_cage",
            "industrial_fuel_storage_tank",
            "industrial_fuel_storage_tank",
            "industrial_lumber_pipe_rack",
            "industrial_solar_carport_bay",
        ], 4.0),
        ("ronquoz_east_depot", 95, 510, 525, 860, [
            "industrial_yellow_tower_crane",
            "industrial_solar_carport_bay",
            "industrial_lumber_pipe_rack",
            "industrial_forklift_pallet_dock",
            "industrial_substation_cage",
            "industrial_fuel_storage_tank",
            "industrial_forklift_pallet_dock",
        ], -6.0),
        ("potences_industrial_west", -1240, -860, 410, 860, [
            "industrial_yellow_tower_crane",
            "industrial_solar_carport_bay",
            "industrial_solar_carport_bay",
            "industrial_lumber_pipe_rack",
            "industrial_lumber_pipe_rack",
            "industrial_forklift_pallet_dock",
            "industrial_forklift_pallet_dock",
            "industrial_substation_cage",
            "industrial_substation_cage",
            "industrial_fuel_storage_tank",
            "industrial_fuel_storage_tank",
            "industrial_solar_carport_bay",
        ], 10.0),
        ("stade_north_commercial", 740, 1210, -520, -295, [
            "industrial_yellow_tower_crane",
            "industrial_solar_carport_bay",
            "industrial_solar_carport_bay",
            "industrial_lumber_pipe_rack",
            "industrial_forklift_pallet_dock",
            "industrial_forklift_pallet_dock",
            "industrial_substation_cage",
            "industrial_fuel_storage_tank",
            "industrial_lumber_pipe_rack",
        ], -12.0),
        ("east_industrial_vissigen", 840, 1260, 95, 495, [
            "industrial_yellow_tower_crane",
            "industrial_solar_carport_bay",
            "industrial_solar_carport_bay",
            "industrial_lumber_pipe_rack",
            "industrial_lumber_pipe_rack",
            "industrial_forklift_pallet_dock",
            "industrial_forklift_pallet_dock",
            "industrial_substation_cage",
            "industrial_substation_cage",
            "industrial_fuel_storage_tank",
            "industrial_fuel_storage_tank",
        ], -8.0),
        ("vissigen_south_commercial", 420, 830, 505, 860, [
            "industrial_solar_carport_bay",
            "industrial_lumber_pipe_rack",
            "industrial_forklift_pallet_dock",
            "industrial_substation_cage",
            "industrial_fuel_storage_tank",
        ], 6.0),
    ]

    rng = random.Random(2026122110)
    for zname, x0, x1, z0, z1, asset_list, yaw_base in zones:
        valid_seeds = []
        for x in range(x0, x1 + 1, 8):
            for z in range(z0, z1 + 1, 8):
                if rstr.sample(float(x), float(z)) is None:
                    valid_seeds.append((float(x), float(z)))
        rng.shuffle(valid_seeds)

        z_placed = 0
        for asset in asset_list:
            best = None
            tried = 0
            for sx, sz in valid_seeds:
                if tried > 360 and best is not None:
                    break
                tx = sx + rng.uniform(-2.0, 2.0)
                tz = sz + rng.uniform(-2.0, 2.0)
                yaw = yaw_base + rng.choice((0.0, 90.0, -90.0, 180.0)) + rng.uniform(-10.0, 10.0)
                sc = 1.0 if asset == "industrial_yellow_tower_crane" else rng.uniform(0.96, 1.04)
                cand = try_eval_candidate(asset, tx, tz, yaw, sc)
                tried += 1
                if cand is None:
                    continue
                same_d = min((math.hypot(tx - px, tz - pz) for px, pz, _, pa in placed_bounds if pa == asset), default=99.0)
                score = min(same_d, 40.0) - cand["maxDemDyM"] * 28.0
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

    # 7) INDEPENDENT FULL HARD-CONTRACT AUDIT (MUST PASS 100%!)
    assert 55 <= len(placed) <= 75, f"Placement count {len(placed)} outside target 55..75!"
    min_yoff = min(p["yOffset"] for p in placed)
    max_yoff = max(p["yOffset"] for p in placed)
    min_gdist = 999.0
    min_edist = 999.0
    min_tdist = 999.0
    min_bdist_std = 999.0
    min_bdist_crane = 999.0
    min_stade = 999.0
    worst_skirt = 999.0
    worst_deck = 999.0
    worst_dy = 0.0
    water_hits = 0
    road_hits = 0

    for p in placed:
        sp = PROP_SPECS[p["asset"]]
        sc = p["scale"]
        xmin, xmax = sp["pad_xmin"] * sc, sp["pad_xmax"] * sc
        zmin, zmax = sp["pad_zmin"] * sc, sp["pad_zmax"] * sc
        pad_top = sp["pad_top"] * sc
        skirt = glb_skirts[p["asset"]] * sc
        cy = sample_hm(p["x"], p["z"])
        min_stade = min(min_stade, math.hypot(p["x"] - STADE_CENTER_XZ[0], p["z"] - STADE_CENTER_XZ[1]))

        if p["asset"] == "industrial_yellow_tower_crane":
            min_bdist_crane = min(min_bdist_crane, min_bldg_dist(p["x"], p["z"], search_cells=2))

        key_pts = sample_key_pts(p["x"], p["z"], p["yawDeg"], xmin, xmax, zmin, zmax)
        for px, pz in key_pts:
            if water_alpha_radius(px, pz, 5.0):
                water_hits += 1
            min_gdist = min(min_gdist, min_graded_cut_dist(px, pz))
            min_edist = min(min_edist, min_existing_dist(px, pz))
            min_tdist = min(min_tdist, min_tree_dist(px, pz))
            bd = min_bldg_dist(px, pz, search_cells=1)
            if p["asset"] != "industrial_yellow_tower_crane":
                min_bdist_std = min(min_bdist_std, bd)

        dense_pts = sample_dense_grid_pts(p["x"], p["z"], p["yawDeg"], xmin, xmax, zmin, zmax, grid_step=0.5)
        ys = sample_hm_batch(dense_pts)
        for px, pz in dense_pts:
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
    assert worst_deck >= 0.045, f"worst_dense_deck_margin {worst_deck:.3f} < 0.045 m!"
    assert worst_dy <= 0.20, f"max_dense_dem_dy {worst_dy:.3f} > 0.20 m!"
    assert min_gdist >= 10.0, f"graded cut clearance {min_gdist:.2f} < 10.0 m!"
    assert min_edist >= 4.5, f"existing prop corner clearance {min_edist:.2f} < 4.5 m!"
    assert min_tdist >= 4.0, f"tree clearance {min_tdist:.2f} < 4.0 m!"
    assert min_bdist_std >= 4.0, f"building clearance {min_bdist_std:.2f} < 4.0 m!"
    assert min_bdist_crane >= 18.0, f"crane jib building clearance {min_bdist_crane:.2f} < 18.0 m!"
    assert min_stade >= STADE_EXCL_RADIUS, f"stade pitch clearance {min_stade:.1f} < {STADE_EXCL_RADIUS} m!"
    assert water_hits == 0, f"water hits = {water_hits}"
    assert road_hits == 0, f"road/RSTR dense interior hits = {road_hits}"

    counts = Counter(p["asset"] for p in placed)
    zone_counts = Counter(p["zone"] for p in placed)
    manifest = {
        "version": 1,
        "zone": "ronquoz_industrial_life",
        "notes": "Wave 10-B: Sion Ronquoz & Industrial Logistics, Cranes & Solar Carports Pack (-0.60..-0.80 m skirts, pads >= +0.12 m). Verified with exact SionMapLoader.SampleBaseDemBilinear and full 0.5 m dense interior grid across base pad footprints. Zero C# edits; auto-loaded by SionCuratedPropsRenderer.",
        "total_bytes": total_bytes,
        "count": len(placed),
        "y_offset_range": [min_yoff, max_yoff],
        "worst_dense_deck_margin_m": round(worst_deck, 3),
        "worst_skirt_margin_m": round(worst_skirt, 3),
        "max_dense_dem_dy_m": round(worst_dy, 3),
        "min_graded_cut_dist_m": round(min_gdist, 2),
        "min_existing_prop_corner_dist_m": round(min_edist, 2),
        "min_tree_dist_m": round(min_tdist, 2),
        "min_bldg_dist_std_m": round(min_bdist_std, 2),
        "min_bldg_dist_crane_m": round(min_bdist_crane, 2),
        "min_stade_dist_m": round(min_stade, 1),
        "water_hits": water_hits,
        "road_rstr_dense_hits": road_hits,
        "asset_counts": dict(sorted(counts.items())),
        "zone_counts": dict(sorted(zone_counts.items())),
        "placements": placed,
    }
    manifest_path = out_dir / "placements.json"
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    print(f"\n[W10-B PLACE] SUCCESS! Wrote {len(placed)} placements -> {manifest_path}")
    for k, v in sorted(counts.items()):
        print(f"  - {k}: {v}")
    print(f"  yOffset range: [{min_yoff:+.3f}, {max_yoff:+.3f}] m (contract [0.0, +0.08])")
    print(f"  worst_dense_deck_margin: {worst_deck:.3f} m (contract >= 0.045 m)")
    print(f"  worst_skirt_margin: {worst_skirt:.3f} m (contract > 0.250 m)")
    print(f"  max_dense_dem_dy: {worst_dy:.3f} m (contract <= 0.200 m)")
    print(f"  min_graded_cut_dist: {min_gdist:.2f} m (contract >= 10.0 m)")
    print(f"  min_existing_prop_corner_dist: {min_edist:.2f} m (contract >= 4.5 m)")
    print(f"  min_tree_dist: {min_tdist:.2f} m (contract >= 4.0 m)")
    print(f"  min_bldg_dist_std: {min_bdist_std:.2f} m (contract >= 4.0 m)")
    print(f"  min_bldg_dist_crane: {min_bdist_crane:.2f} m (contract >= 18.0 m)")
    print(f"  min_stade_dist: {min_stade:.1f} m (contract >= {STADE_EXCL_RADIUS:.0f} m)")
    print(f"  water_hits: {water_hits} | road_rstr_dense_hits: {road_hits}")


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
