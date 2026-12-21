#!/usr/bin/env python3
"""High-craft Blender 5.3.1 generator & grounded placement builder for Wave 13-A:
Aéroport de Sion (LSGS) / Air-Glaciers Alpine Aviation Apron & Southwest Corridor.

Outputs (strictly inside owned paths, zero C# edits):
  - assets/kits/sion/props/sion_airfield_aviation/air_glaciers_rescue_heli.glb
  - assets/kits/sion/props/sion_airfield_aviation/swiss_alpine_turboprop.glb
  - assets/kits/sion/props/sion_airfield_aviation/lsgs_atc_radar_windsock.glb
  - assets/kits/sion/props/sion_airfield_aviation/airfield_jet_fuel_bowser.glb
  - assets/kits/sion/props/sion_airfield_aviation/lsgs_apron_floodlight_sign.glb
  - assets/kits/sion/props/sion_airfield_aviation/alpine_glider_trailer_stand.glb
  - assets/kits/sion/props/sion_airfield_aviation/placements.json

Hard Contracts:
  - Uncompressed GLB v2 only (embedded JPEG textures; zero Draco / meshopt / KTX2,
    doubleSided=false, zero *_lod1.glb).
  - Total GLB footprint strictly <= 1.35 MiB (1,415,577 bytes).
  - Translucent glass strictly untextured material named `window_glass` (alphaMode="BLEND").
  - Outward graphic quads (AIR-GLACIERS, HB-ZVS, JET A-1, AEROPORT DE SION LSGS):
    explicit normals, never recalc_face_normals on open quads; dot > 0.99 asserted.
  - Zero wheel-well/tire clipping on turboprop, bowser, and glider trailer.
  - Grounding matches SionMapLoader.SampleBaseDemBilinear (step = 3072.0 / (gr - 1),
    with zigzag un-mapping on heightmap_05m.u16z).
  - Dense 0.5 m interior grounding grid across actual rotated GLB XZ bounds:
      * Aircraft/vehicles strictly on ultra-flat parcels (slope_span <= 0.25 m).
      * Padded props: pad_top + yOffset >= max_dense_y + 0.045 m, worst_skirt_margin > 0.25 m.
  - Clearances:
      * >= 10.5 m from buildings_cga.bin for aircraft (>= 5.0 m for apron support props).
      * 0 RSTR road/marking/track hits (streets_sion.rstr).
      * >= 10.0 m from tracks_sion.rdtk / crossings_sion.json.
      * >= 5.0 m from trees_sion.bin.
      * 0 water mask hits (terrain_surface_mask.png alpha == 0 within 6.0 m).
      * >= 5.0 m from ALL prior curated manifests under assets/kits/sion/props/**,
        sion_curated_placements.json, and assets/maps/sion/landmarks/**.

Usage:
  1) Build GLBs + beauty/livery/wheel-well verification renders (Blender 5.3.1):
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/build_sion_airfield_aviation.py -- \\
       --preview-dir <scratch/artist-w13a>

  2) Sample, validate & write placements.json (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_sion_airfield_aviation.py --place-only \\
       --preview-dir <scratch/artist-w13a>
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
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "sion_airfield_aviation"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.35 * 1024 * 1024)  # 1,415,577 bytes hard ceiling

PROP_NAMES = [
    "air_glaciers_rescue_heli",
    "swiss_alpine_turboprop",
    "lsgs_atc_radar_windsock",
    "airfield_jet_fuel_bowser",
    "lsgs_apron_floodlight_sign",
    "alpine_glider_trailer_stand",
]

# Grounding / footprint specs in glTF coordinates (Y up, Blender -Y -> glTF +Z).
# Aircraft/vehicles rest directly at min_y = 0.0 on ultra-flat parcels (slope_span <= 0.25 m).
# Padded props (windsock, floodlight, glider_trailer_stand) carry concrete/tarmac skirts below Y=0.
PROP_SPECS: dict[str, dict[str, Any]] = {
    "air_glaciers_rescue_heli": {
        "kind": "aircraft",
        "xmin": -5.40, "xmax": 5.40, "zmin": -6.30, "zmax": 5.40,
        "pad_xmin": -1.55, "pad_xmax": 1.55, "pad_zmin": -2.10, "pad_zmax": 2.20,
        "pad_top": 0.0, "skirt": 0.0, "cull": 1600.0, "bldg_clear": 11.5,
        "pair_rad": 6.40, "max_slope": 0.20,
    },
    "swiss_alpine_turboprop": {
        "kind": "aircraft",
        "xmin": -6.90, "xmax": 6.90, "zmin": -6.20, "zmax": 6.00,
        "pad_xmin": -2.60, "pad_xmax": 2.60, "pad_zmin": -2.20, "pad_zmax": 4.20,
        "pad_top": 0.0, "skirt": 0.0, "cull": 1800.0, "bldg_clear": 12.5,
        "pair_rad": 7.60, "max_slope": 0.20,
    },
    "lsgs_atc_radar_windsock": {
        "kind": "padded",
        "xmin": -1.50, "xmax": 2.60, "zmin": -1.50, "zmax": 1.50,
        "pad_xmin": -1.40, "pad_xmax": 1.40, "pad_zmin": -1.40, "pad_zmax": 1.40,
        "pad_top": 0.16, "skirt": 1.00, "cull": 1500.0, "bldg_clear": 6.0,
        "pair_rad": 3.40, "max_slope": 0.22,
    },
    "airfield_jet_fuel_bowser": {
        "kind": "vehicle",
        "xmin": -1.65, "xmax": 2.05, "zmin": -3.30, "zmax": 3.30,
        "pad_xmin": -1.25, "pad_xmax": 1.25, "pad_zmin": -2.90, "pad_zmax": 2.90,
        "pad_top": 0.0, "skirt": 0.0, "cull": 1200.0, "bldg_clear": 5.5,
        "pair_rad": 4.20, "max_slope": 0.18,
    },
    "lsgs_apron_floodlight_sign": {
        "kind": "padded",
        "xmin": -1.90, "xmax": 1.90, "zmin": -0.75, "zmax": 0.75,
        "pad_xmin": -1.80, "pad_xmax": 1.80, "pad_zmin": -0.60, "pad_zmax": 0.60,
        "pad_top": 0.14, "skirt": 0.90, "cull": 1600.0, "bldg_clear": 5.2,
        "pair_rad": 3.20, "max_slope": 0.22,
    },
    "alpine_glider_trailer_stand": {
        "kind": "padded",
        "xmin": -1.85, "xmax": 1.95, "zmin": -4.25, "zmax": 4.25,
        "pad_xmin": -1.75, "pad_xmax": 1.75, "pad_zmin": -4.15, "pad_zmax": 4.15,
        "pad_top": 0.12, "skirt": 0.55, "cull": 1200.0, "bldg_clear": 5.8,
        "pair_rad": 4.80, "max_slope": 0.22,
    },
}

# 5x7 crisp bitmap font for Swiss alpine aviation liveries & LSGS signage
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
    "-": (".....", ".....", ".....", "#####", ".....", ".....", "....."),
    ".": (".....", ".....", ".....", ".....", ".....", ".##..", ".##.."),
    "·": (".....", ".....", "..#..", ".###.", "..#..", ".....", "....."),
    " ": (".....", ".....", ".....", ".....", ".....", ".....", "....."),
}


def _draw_text(canvas, text: str, x0: int, y0: int, scale: int, color: tuple[int, int, int], gap: int = 1) -> None:
    h, w = canvas.shape[:2]
    cx = x0
    for ch in text:
        glyph = FONT_5X7.get(ch.upper(), FONT_5X7[" "])
        for gy, row in enumerate(glyph):
            for gx, bit in enumerate(row):
                if bit == "#":
                    px0 = max(0, cx + gx * scale)
                    py0 = max(0, y0 + gy * scale)
                    px1 = min(w, cx + (gx + 1) * scale)
                    py1 = min(h, y0 + (gy + 1) * scale)
                    if px1 > px0 and py1 > py0:
                        canvas[py0:py1, px0:px1] = color
        cx += (5 + gap) * scale


def _text_width(text: str, scale: int, gap: int = 1) -> int:
    if not text:
        return 0
    return len(text) * (5 + gap) * scale - gap * scale


def _draw_swiss_cross(canvas, cx: int, cy: int, size: int, bg=(204, 24, 28), fg=(248, 248, 250)) -> None:
    h, w = canvas.shape[:2]
    hs = size // 2
    x0, x1 = max(0, cx - hs), min(w, cx + hs)
    y0, y1 = max(0, cy - hs), min(h, cy + hs)
    if bg is not None:
        canvas[y0:y1, x0:x1] = bg
    arm_l = int(size * 0.31)
    arm_w = int(size * 0.105)
    canvas[max(0, cy - arm_w):min(h, cy + arm_w), max(0, cx - arm_l):min(w, cx + arm_l)] = fg
    canvas[max(0, cy - arm_l):min(h, cy + arm_l), max(0, cx - arm_w):min(w, cx + arm_w)] = fg


def _draw_centered_text(canvas, text: str, y0: int, scale: int, color: tuple[int, int, int], gap: int = 1) -> None:
    tw = _text_width(text, scale, gap)
    _draw_text(canvas, text, (canvas.shape[1] - tw) // 2, y0, scale, color, gap)


def write_png_u8(path: pathlib.Path, arr) -> None:
    h, w, c = arr.shape
    ctype = 2 if c == 3 else 6
    raw = b"".join(b"\x00" + arr[y].tobytes() for y in range(h))

    def chunk(tag: bytes, data: bytes) -> bytes:
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

    ihdr = struct.pack(">IIBBBBB", w, h, 8, ctype, 0, 0, 0)
    path.write_bytes(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) + chunk(b"IDAT", zlib.compress(raw, 6)) + chunk(b"IEND", b""))


def audit_glb(glb_path: pathlib.Path) -> dict[str, Any]:
    """Validate GLB v2 contracts: uncompressed, JPEG-only, doubleSided=false, untextured window_glass, outward sign normals."""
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

    glass_mats = []
    for mat in gltf.get("materials", []):
        mname = mat.get("name", "")
        if mname == "window_glass":
            pbr = mat.get("pbrMetallicRoughness", {})
            if "baseColorTexture" in pbr or "normalTexture" in mat or "metallicRoughnessTexture" in pbr:
                raise RuntimeError(f"window_glass in {glb_path.name} must be untextured!")
            if mat.get("alphaMode") != "BLEND":
                raise RuntimeError(f"window_glass in {glb_path.name} must have alphaMode=BLEND!")
            glass_mats.append(mname)

    # Verify outward normals for explicit graphic quads (front +Z, side +X, side -X in glTF!)
    bvs = gltf.get("bufferViews", [])
    accs = gltf.get("accessors", [])
    mats = gltf.get("materials", [])
    sign_dots: list[float] = []
    for mesh in gltf.get("meshes", []):
        for prim in mesh.get("primitives", []):
            midx = prim.get("material")
            mname = mats[midx].get("name", "") if midx is not None else ""
            if mname.startswith("sign_front_"):
                target = (0.0, 0.0, 1.0)
            elif mname.startswith("livery_px_"):
                target = (1.0, 0.0, 0.0)
            elif mname.startswith("livery_nx_"):
                target = (-1.0, 0.0, 0.0)
            else:
                continue
            n_acc = accs[prim["attributes"]["NORMAL"]]
            bv = bvs[n_acc["bufferView"]]
            off = bv.get("byteOffset", 0) + n_acc.get("byteOffset", 0)
            for i in range(n_acc["count"]):
                nx, ny, nz = struct.unpack_from("<fff", bin_data, off + i * 12)
                dot = nx * target[0] + ny * target[1] + nz * target[2]
                sign_dots.append(dot)
                if dot <= 0.99:
                    raise RuntimeError(
                        f"Graphic quad {mname} in {glb_path.name} normal=({nx:.3f},{ny:.3f},{nz:.3f}) dot={dot:.4f} <= 0.99!"
                    )

    emissive_mats = [
        mat.get("name", "")
        for mat in mats
        if "KHR_materials_emissive_strength" in mat.get("extensions", {})
    ]

    tri_count = 0
    ymins, ymaxs = [], []
    for mesh in gltf.get("meshes", []):
        for prim in mesh.get("primitives", []):
            p_acc = accs[prim["attributes"]["POSITION"]]
            ymins.append(p_acc["min"][1])
            ymaxs.append(p_acc["max"][1])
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
        "emissive": emissive_mats,
        "sign_min_dot": round(min(sign_dots), 4) if sign_dots else None,
        "ymin": round(min(ymins), 4),
        "ymax": round(max(ymaxs), 4),
    }


# ===========================================================================
# PART 1: BLENDER 5.3.1 ASSET & PBR TEXTURE GENERATOR
# ===========================================================================

def _build_in_blender(out_dir: pathlib.Path, preview_dir: pathlib.Path | None,
                      only: set[str] | None = None) -> None:
    import bpy
    import bmesh
    import numpy as np
    from mathutils import Matrix, Vector, Euler

    out_dir.mkdir(parents=True, exist_ok=True)
    if preview_dir is not None:
        preview_dir.mkdir(parents=True, exist_ok=True)

    def _tileable_fbm(res: int, octaves: list[tuple[int, float]], seed: int) -> np.ndarray:
        rng = np.random.default_rng(seed)
        acc = np.zeros((res, res), dtype=np.float32)
        tw = 0.0
        yy = np.arange(res, dtype=np.float32)
        xx = np.arange(res, dtype=np.float32)
        for freq, amp in octaves:
            grid = rng.random((freq, freq), dtype=np.float32)
            fy = (yy / res) * freq
            fx = (xx / res) * freq
            y0 = np.floor(fy).astype(np.int32) % freq
            x0 = np.floor(fx).astype(np.int32) % freq
            y1, x1 = (y0 + 1) % freq, (x0 + 1) % freq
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
            tw += amp
        return np.clip(acc / max(tw, 1e-6), 0.0, 1.0)

    def _save_jpeg(tex_dir: pathlib.Path, stem: str, arr_u8: np.ndarray, quality: int = 76) -> pathlib.Path:
        h, w = arr_u8.shape[:2]
        img = bpy.data.images.new(name=stem, width=w, height=h, alpha=False)
        rgba = np.ones((h, w, 4), dtype=np.float32)
        rgba[..., :3] = arr_u8[::-1].astype(np.float32) / 255.0
        img.pixels.foreach_set(rgba.ravel())
        out_p = tex_dir / f"{stem}.jpg"
        img.filepath_raw = str(out_p)
        img.file_format = "JPEG"
        old_q = bpy.context.scene.render.image_settings.quality
        bpy.context.scene.render.image_settings.quality = quality
        img.save()
        bpy.context.scene.render.image_settings.quality = old_q
        bpy.data.images.remove(img)
        return out_p

    def generate_textures(tex_dir: pathlib.Path) -> dict[str, dict[str, pathlib.Path]]:
        out: dict[str, dict[str, pathlib.Path]] = {}
        res = 128
        yy = np.linspace(0.0, 1.0, res, endpoint=False, dtype=np.float32)[:, None]
        xx = np.linspace(0.0, 1.0, res, endpoint=False, dtype=np.float32)[None, :]

        # 1) Weathered tarmac / concrete apron pad
        fbm_c = _tileable_fbm(res, [(6, 0.4), (16, 0.35), (48, 0.25)], 2001)
        cv = 0.56 + 0.14 * (fbm_c - 0.5)
        alb_c = np.stack([cv * 1.01, cv * 1.00, cv * 0.97], axis=-1)
        out["concrete"] = {"albedo": _save_jpeg(tex_dir, "conc_alb", np.clip(alb_c * 255, 0, 255).astype(np.uint8), 72)}

        # 2) Brushed aviation aluminum / galvanized steel
        fbm_m = _tileable_fbm(res, [(8, 0.4), (32, 0.6)], 2002)
        mv = 0.72 + 0.12 * (fbm_m - 0.5)
        alb_m = np.stack([mv * 0.97, mv * 0.99, mv * 1.03], axis=-1)
        out["galv_steel"] = {"albedo": _save_jpeg(tex_dir, "galv_alb", np.clip(alb_m * 255, 0, 255).astype(np.uint8), 72)}

        # 3) Air-Glaciers / Swiss Aviation crisp red enamel (subtle variation)
        fbm_r = _tileable_fbm(res, [(6, 0.5), (24, 0.5)], 2003)
        alb_r = np.stack([
            0.80 + 0.06 * (fbm_r - 0.5),
            0.09 + 0.02 * (fbm_r - 0.5),
            0.10 + 0.02 * (fbm_r - 0.5),
        ], axis=-1)
        out["ag_red"] = {"albedo": _save_jpeg(tex_dir, "agred_alb", np.clip(alb_r * 255, 0, 255).astype(np.uint8), 78)}

        # 4) Airfield safety yellow (bowser cab, chocks, GPU cart, jersey barrier)
        fbm_y = _tileable_fbm(res, [(6, 0.5), (24, 0.5)], 2004)
        alb_y = np.stack([
            0.94 + 0.04 * (fbm_y - 0.5),
            0.73 + 0.05 * (fbm_y - 0.5),
            0.08 + 0.02 * (fbm_y - 0.5),
        ], axis=-1)
        out["airfield_yellow"] = {"albedo": _save_jpeg(tex_dir, "ayel_alb", np.clip(alb_y * 255, 0, 255).astype(np.uint8), 78)}

        # 5) Clean alpine fuselage white (slight satin variation)
        fbm_w = _tileable_fbm(res, [(6, 0.6), (24, 0.4)], 2005)
        wv = 0.93 + 0.04 * (fbm_w - 0.5)
        alb_w = np.stack([wv * 0.99, wv * 0.99, wv * 1.00], axis=-1)
        out["aero_white"] = {"albedo": _save_jpeg(tex_dir, "awht_alb", np.clip(alb_w * 255, 0, 255).astype(np.uint8), 78)}

        # 6) Yellow/black diagonal hazard chevron stripe (jersey barrier!)
        sw, sh = 256, 64
        chev = np.full((sh, sw, 3), (240, 190, 20), dtype=np.uint8)
        yy_i, xx_i = np.mgrid[0:sh, 0:sw]
        stripe = ((xx_i + yy_i) // 24) % 2 == 0
        chev[stripe] = (24, 24, 28)
        out["hazard_chevron"] = {"albedo": _save_jpeg(tex_dir, "chev_alb", chev, 76)}

        # 7) Solar PV panel (windsock weather mast)
        ux = (xx * 4.0) % 1.0
        uy = (yy * 3.0) % 1.0
        gap = (ux < 0.06) | (ux > 0.94) | (uy < 0.07) | (uy > 0.93)
        pv = np.zeros((res, res, 3), dtype=np.float32)
        pv[..., 0], pv[..., 1], pv[..., 2] = 0.06, 0.14, 0.36
        pv[gap] = (0.76, 0.80, 0.85)
        out["solar_pv"] = {"albedo": _save_jpeg(tex_dir, "pv_alb", np.clip(pv * 255, 0, 255).astype(np.uint8), 76)}

        # 8) LIVERY: Air-Glaciers helicopter side placard (384x96)
        lw, lh = 384, 96
        ag = np.full((lh, lw, 3), (246, 246, 248), dtype=np.uint8)
        ag[:8, :] = (205, 22, 26)
        ag[-16:, :] = (205, 22, 26)
        _draw_swiss_cross(ag, 40, 44, 54, bg=(205, 22, 26), fg=(250, 250, 252))
        _draw_text(ag, "AIR-GLACIERS", 82, 18, 4, (195, 20, 24), gap=1)
        _draw_text(ag, "HB-ZVS", 84, 54, 3, (26, 28, 34), gap=1)
        out["liv_air_glaciers"] = {"albedo": _save_jpeg(tex_dir, "liv_ag", ag, 80)}

        # 9) LIVERY: Swiss Alpine Turboprop side placard (384x96)
        pc = np.full((lh, lw, 3), (246, 246, 248), dtype=np.uint8)
        pc[66:80, :] = (205, 22, 26)
        pc[82:88, :] = (24, 32, 48)
        _draw_swiss_cross(pc, 40, 38, 48, bg=(205, 22, 26), fg=(250, 250, 252))
        _draw_text(pc, "HB-FVS", 82, 22, 4, (24, 28, 36), gap=1)
        _draw_text(pc, "SION LSGS", 242, 30, 2, (195, 20, 24), gap=1)
        out["liv_pc12"] = {"albedo": _save_jpeg(tex_dir, "liv_pc12", pc, 80)}

        # 10) LIVERY: Jet A-1 fuel bowser tank placard (384x112)
        fw, fh = 384, 112
        jf = np.full((fh, fw, 3), (246, 246, 248), dtype=np.uint8)
        jf[:10, :] = (240, 188, 18)
        jf[-10:, :] = (204, 24, 28)
        jf[:, :8] = (24, 24, 28)
        jf[:, -8:] = (24, 24, 28)
        _draw_centered_text(jf, "JET A-1", 20, 5, (20, 22, 26), gap=1)
        _draw_centered_text(jf, "LSGS · AVGAS", 68, 3, (196, 24, 28), gap=1)
        out["liv_jeta1"] = {"albedo": _save_jpeg(tex_dir, "liv_jeta1", jf, 80)}

        # 11) SIGN: AÉROPORT DE SION · LSGS · ZONE RÉSERVÉE (384x144)
        sw2, sh2 = 384, 144
        sg = np.full((sh2, sw2, 3), (22, 48, 92), dtype=np.uint8)
        sg[:8, :] = (246, 246, 248)
        sg[-8:, :] = (246, 246, 248)
        sg[:, :8] = (246, 246, 248)
        sg[:, -8:] = (246, 246, 248)
        _draw_swiss_cross(sg, 44, 54, 48, bg=(204, 24, 28), fg=(250, 250, 252))
        _draw_text(sg, "AEROPORT", 84, 22, 4, (248, 248, 250), gap=1)
        _draw_text(sg, "DE SION · LSGS", 84, 60, 3, (248, 212, 52), gap=1)
        sg[98:132, 12:-12] = (204, 24, 28)
        _draw_centered_text(sg, "ZONE RESERVEE", 106, 3, (250, 250, 252), gap=1)
        out["sign_lsgs"] = {"albedo": _save_jpeg(tex_dir, "sign_lsgs", sg, 82)}

        # 12) LIVERY: Glider trailer side stripe (384x72)
        gw, gh = 384, 72
        gt = np.full((gh, gw, 3), (246, 246, 248), dtype=np.uint8)
        gt[50:62, :] = (204, 24, 28)
        _draw_swiss_cross(gt, 34, 30, 36, bg=(204, 24, 28), fg=(250, 250, 252))
        _draw_text(gt, "GLIDER · LSGS", 68, 18, 3, (26, 30, 38), gap=1)
        out["liv_glider"] = {"albedo": _save_jpeg(tex_dir, "liv_glider", gt, 78)}

        return out

    def _load_img(path: pathlib.Path, colorspace: str = "sRGB"):
        img = bpy.data.images.load(str(path), check_existing=True)
        img.colorspace_settings.name = colorspace
        return img

    def _make_tex_mat(name: str, alb_path: pathlib.Path, roughness: float = 0.45, metallic: float = 0.0):
        m = bpy.data.materials.new(name=name)
        m.use_nodes = True
        m.use_backface_culling = True
        nt = m.node_tree
        nt.nodes.clear()
        out_n = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        bsdf.inputs["Roughness"].default_value = roughness
        bsdf.inputs["Metallic"].default_value = metallic
        tx = nt.nodes.new("ShaderNodeTexImage")
        tx.image = _load_img(alb_path, "sRGB")
        nt.links.new(tx.outputs["Color"], bsdf.inputs["Base Color"])
        nt.links.new(bsdf.outputs["BSDF"], out_n.inputs["Surface"])
        return m

    def _make_solid_mat(name: str, rgb: tuple[float, float, float], roughness: float = 0.5, metallic: float = 0.0,
                        emissive: tuple[float, float, float] | None = None, emissive_strength: float = 1.0):
        m = bpy.data.materials.new(name=name)
        m.use_nodes = True
        m.use_backface_culling = True
        bsdf = m.node_tree.nodes.get("Principled BSDF")
        bsdf.inputs["Base Color"].default_value = (*rgb, 1.0)
        bsdf.inputs["Roughness"].default_value = roughness
        bsdf.inputs["Metallic"].default_value = metallic
        if emissive is not None:
            bsdf.inputs["Emission Color"].default_value = (*emissive, 1.0)
            bsdf.inputs["Emission Strength"].default_value = emissive_strength
        return m

    def _make_glass_mat(name: str = "window_glass"):
        """CRITICAL: untextured window_glass with alphaMode=BLEND."""
        m = bpy.data.materials.new(name=name)
        m.use_nodes = True
        m.use_backface_culling = True
        if hasattr(m, "blend_method"):
            m.blend_method = "BLEND"
        bsdf = m.node_tree.nodes.get("Principled BSDF")
        bsdf.inputs["Base Color"].default_value = (0.16, 0.28, 0.36, 1.0)
        bsdf.inputs["Roughness"].default_value = 0.08
        bsdf.inputs["Metallic"].default_value = 0.05
        bsdf.inputs["Alpha"].default_value = 0.42
        return m

    def make_shared_mats(tex: dict[str, dict[str, pathlib.Path]]) -> dict[str, Any]:
        mats = {
            "concrete": _make_tex_mat("concrete", tex["concrete"]["albedo"], roughness=0.86, metallic=0.0),
            "galv_steel": _make_tex_mat("galv_steel", tex["galv_steel"]["albedo"], roughness=0.38, metallic=0.72),
            "dark_steel": _make_solid_mat("dark_steel", (0.14, 0.15, 0.17), roughness=0.52, metallic=0.55),
            "rubber": _make_solid_mat("rubber", (0.055, 0.058, 0.062), roughness=0.86, metallic=0.0),
            "ag_red": _make_tex_mat("ag_red", tex["ag_red"]["albedo"], roughness=0.28, metallic=0.12),
            "aero_white": _make_tex_mat("aero_white", tex["aero_white"]["albedo"], roughness=0.26, metallic=0.08),
            "airfield_yellow": _make_tex_mat("airfield_yellow", tex["airfield_yellow"]["albedo"], roughness=0.34, metallic=0.10),
            "windsock_orange": _make_solid_mat("windsock_orange", (0.94, 0.32, 0.05), roughness=0.68, metallic=0.0),
            "hazard_chevron": _make_tex_mat("hazard_chevron", tex["hazard_chevron"]["albedo"], roughness=0.62, metallic=0.0),
            "solar_pv": _make_tex_mat("solar_pv", tex["solar_pv"]["albedo"], roughness=0.22, metallic=0.25),
            "interior_dark": _make_solid_mat("interior_dark", (0.09, 0.10, 0.12), roughness=0.82, metallic=0.0),
            "blade_dark": _make_solid_mat("blade_dark", (0.11, 0.12, 0.14), roughness=0.40, metallic=0.25),
            "nav_green": _make_solid_mat("nav_green", (0.10, 0.90, 0.20), roughness=0.20, emissive=(0.15, 1.0, 0.25), emissive_strength=3.5),
            "beacon_red": _make_solid_mat("beacon_red", (0.96, 0.10, 0.10), roughness=0.18, emissive=(1.0, 0.12, 0.10), emissive_strength=4.5),
            "beacon_amber": _make_solid_mat("beacon_amber", (0.98, 0.62, 0.06), roughness=0.18, emissive=(1.0, 0.64, 0.08), emissive_strength=4.0),
            "flood_led": _make_solid_mat("flood_led", (0.96, 0.98, 1.0), roughness=0.12, emissive=(0.94, 0.97, 1.0), emissive_strength=5.0),
            "window_glass": _make_glass_mat("window_glass"),
            # Explicit graphic quads (prefixed for strict audit_glb normal verification!)
            "livery_px_ag": _make_tex_mat("livery_px_ag", tex["liv_air_glaciers"]["albedo"], roughness=0.30, metallic=0.05),
            "livery_nx_ag": _make_tex_mat("livery_nx_ag", tex["liv_air_glaciers"]["albedo"], roughness=0.30, metallic=0.05),
            "livery_px_pc12": _make_tex_mat("livery_px_pc12", tex["liv_pc12"]["albedo"], roughness=0.28, metallic=0.05),
            "livery_nx_pc12": _make_tex_mat("livery_nx_pc12", tex["liv_pc12"]["albedo"], roughness=0.28, metallic=0.05),
            "livery_px_jeta1": _make_tex_mat("livery_px_jeta1", tex["liv_jeta1"]["albedo"], roughness=0.32, metallic=0.04),
            "livery_nx_jeta1": _make_tex_mat("livery_nx_jeta1", tex["liv_jeta1"]["albedo"], roughness=0.32, metallic=0.04),
            "livery_px_glider": _make_tex_mat("livery_px_glider", tex["liv_glider"]["albedo"], roughness=0.30, metallic=0.04),
            "livery_nx_glider": _make_tex_mat("livery_nx_glider", tex["liv_glider"]["albedo"], roughness=0.30, metallic=0.04),
            "sign_front_lsgs": _make_tex_mat("sign_front_lsgs", tex["sign_lsgs"]["albedo"], roughness=0.34, metallic=0.04),
        }
        return mats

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

        def _auto_uv(self, face, scale: float = 0.5):
            n = face.normal
            ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
            for loop in face.loops:
                co = loop.vert.co
                if az >= ax and az >= ay:
                    loop[self.uv_layer].uv = (co.x * scale, co.y * scale)
                elif ax >= ay:
                    loop[self.uv_layer].uv = (co.y * scale, co.z * scale)
                else:
                    loop[self.uv_layer].uv = (co.x * scale, co.z * scale)

        def add_box(self, center, size, rot_deg=(0.0, 0.0, 0.0), mat: str = "aero_white", uv_scale: float = 0.5):
            sx, sy, sz = size
            rot_m = Euler([math.radians(a) for a in rot_deg], "XYZ").to_matrix().to_4x4()
            xf = Matrix.Translation(Vector(center)) @ rot_m @ Matrix.Diagonal((sx, sy, sz, 1.0))
            ret = bmesh.ops.create_cube(self.bm, size=1.0, matrix=xf)
            vset = set(ret["verts"])
            mi = self._mi(mat)
            for f in self.bm.faces:
                if all(v in vset for v in f.verts):
                    f.normal_update()
                    f.material_index = mi
                    self._auto_uv(f, uv_scale)

        def add_cyl(self, center, r_bot: float, r_top: float, height: float, segs: int = 12,
                    rot_deg=(0.0, 0.0, 0.0), mat: str = "galv_steel", uv_scale: float = 0.5):
            rot_m = Euler([math.radians(a) for a in rot_deg], "XYZ").to_matrix().to_4x4()
            xf = Matrix.Translation(Vector(center)) @ rot_m
            ret = bmesh.ops.create_cone(
                self.bm, cap_ends=True, cap_tris=False, segments=segs,
                radius1=r_bot, radius2=r_top, depth=height, matrix=xf,
            )
            vset = set(ret["verts"])
            mi = self._mi(mat)
            for f in self.bm.faces:
                if all(v in vset for v in f.verts):
                    f.normal_update()
                    f.material_index = mi
                    self._auto_uv(f, uv_scale)

        def add_cyl_between(self, p0, p1, r0: float, r1: float | None = None, segs: int = 10, mat: str = "galv_steel"):
            v0, v1 = Vector(p0), Vector(p1)
            d = v1 - v0
            length = d.length
            if length < 1e-4:
                return
            mid = (v0 + v1) * 0.5
            q = Vector((0, 0, 1)).rotation_difference(d.normalized())
            xf = Matrix.Translation(mid) @ q.to_matrix().to_4x4()
            ret = bmesh.ops.create_cone(
                self.bm, cap_ends=True, cap_tris=False, segments=segs,
                radius1=r0, radius2=(r0 if r1 is None else r1), depth=length, matrix=xf,
            )
            vset = set(ret["verts"])
            mi = self._mi(mat)
            for f in self.bm.faces:
                if all(v in vset for v in f.verts):
                    f.normal_update()
                    f.material_index = mi
                    self._auto_uv(f, 0.5)

        def add_beam_between(self, p0, p1, wx: float, wy: float, mat: str = "galv_steel"):
            v0, v1 = Vector(p0), Vector(p1)
            d = v1 - v0
            length = d.length
            if length < 1e-4:
                return
            mid = (v0 + v1) * 0.5
            q = Vector((0, 0, 1)).rotation_difference(d.normalized())
            xf = Matrix.Translation(mid) @ q.to_matrix().to_4x4() @ Matrix.Diagonal((wx, wy, length, 1.0))
            ret = bmesh.ops.create_cube(self.bm, size=1.0, matrix=xf)
            vset = set(ret["verts"])
            mi = self._mi(mat)
            for f in self.bm.faces:
                if all(v in vset for v in f.verts):
                    f.normal_update()
                    f.material_index = mi
                    self._auto_uv(f, 0.5)

        def add_wheel_x(self, center, radius: float, width: float, segs: int = 16,
                        tire_mat: str = "rubber", rim_mat: str = "galv_steel"):
            """Wheel whose rolling axis is X (tire sits cleanly upright in YZ plane)."""
            cx, cy, cz = center
            self.add_cyl((cx, cy, cz), radius, radius, width, segs=segs, rot_deg=(0.0, 90.0, 0.0), mat=tire_mat)
            self.add_cyl((cx, cy, cz), radius * 0.56, radius * 0.56, width + 0.025, segs=segs, rot_deg=(0.0, 90.0, 0.0), mat=rim_mat)
            self.add_cyl((cx, cy, cz), radius * 0.22, radius * 0.22, width + 0.055, segs=10, rot_deg=(0.0, 90.0, 0.0), mat="dark_steel")

        def add_loft_y(self, sections: list[tuple[float, float, float, float]], segs: int = 14,
                       mat: str = "aero_white", cap_front: bool = True, cap_rear: bool = True,
                       ox: float = 0.0):
            """Loft elliptical cross-sections along Blender Y axis: (y, z_center, rx, rz), offset by ox."""
            mi = self._mi(mat)
            rings = []
            for y, zc, rx, rz in sections:
                rv = []
                for si in range(segs):
                    th = (si / segs) * 2.0 * math.pi
                    # Counter-clockwise viewed from +Y looking -Y so outward normals point away from centerline
                    rv.append(self.bm.verts.new((ox + rx * math.cos(th), y, zc + rz * math.sin(th))))
                rings.append(rv)
            for ri in range(len(rings) - 1):
                r0, r1 = rings[ri], rings[ri + 1]
                for si in range(segs):
                    s2 = (si + 1) % segs
                    f = self.bm.faces.new((r0[si], r0[s2], r1[s2], r1[si]))
                    f.normal_update()
                    f.material_index = mi
                    self._auto_uv(f, 0.25)
            # Check orientation of first ring face relative to radial outward vector
            y0, z0, _, _ = sections[0]
            y1, z1, _, _ = sections[1]
            c_mid = Vector((ox, 0.5 * (y0 + y1), 0.5 * (z0 + z1)))
            if cap_front:
                fc = self.bm.faces.new(rings[0][::-1])
                fc.normal_update()
                if fc.normal.dot(Vector((0.0, -1.0, 0.0))) < 0:
                    fc.normal_flip()
                fc.material_index = mi
                self._auto_uv(fc, 0.25)
            if cap_rear:
                fc = self.bm.faces.new(rings[-1])
                fc.normal_update()
                if fc.normal.dot(Vector((0.0, 1.0, 0.0))) < 0:
                    fc.normal_flip()
                fc.material_index = mi
                self._auto_uv(fc, 0.25)
            # Guarantee outward winding on side quads (never use recalc_face_normals on whole mesh!)
            for f in self.bm.faces:
                if f.material_index == mi and len(f.verts) == 4:
                    f_mid = f.calc_center_median()
                    if abs(f.normal.x) + abs(f.normal.z) > 0.2:
                        radial = Vector((f_mid.x - ox, 0.0, f_mid.z - c_mid.z))
                        if f.normal.dot(radial) < 0:
                            f.normal_flip()

        def add_front_sign_quad(self, center, width: float, height: float, mat: str):
            """Open graphic quad strictly facing -Y (glTF +Z) with exact upright non-mirrored UVs."""
            cx, cy, cz = center
            hw, hh = width * 0.5, height * 0.5
            v0 = self.bm.verts.new((cx - hw, cy, cz - hh))
            v1 = self.bm.verts.new((cx + hw, cy, cz - hh))
            v2 = self.bm.verts.new((cx + hw, cy, cz + hh))
            v3 = self.bm.verts.new((cx - hw, cy, cz + hh))
            f = self.bm.faces.new((v0, v1, v2, v3))
            f.normal_update()
            assert f.normal.dot(Vector((0.0, -1.0, 0.0))) > 0.999
            f.material_index = self._mi(mat)
            for loop, uv in zip(f.loops, ((0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0))):
                loop[self.uv_layer].uv = uv

        def add_side_livery_quad_px(self, center, length_y: float, height_z: float, mat: str):
            """Open graphic quad strictly facing +X (right side looking forward toward -Y)."""
            cx, cy, cz = center
            hy, hz = length_y * 0.5, height_z * 0.5
            # CCW from +X looking -X: (-hy,-hz)->(+hy,-hz)->(+hy,+hz)->(-hy,+hz)
            v0 = self.bm.verts.new((cx, cy - hy, cz - hz))
            v1 = self.bm.verts.new((cx, cy + hy, cz - hz))
            v2 = self.bm.verts.new((cx, cy + hy, cz + hz))
            v3 = self.bm.verts.new((cx, cy - hy, cz + hz))
            f = self.bm.faces.new((v0, v1, v2, v3))
            f.normal_update()
            assert f.normal.dot(Vector((1.0, 0.0, 0.0))) > 0.999
            f.material_index = self._mi(mat)
            for loop, uv in zip(f.loops, ((0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0))):
                loop[self.uv_layer].uv = uv

        def add_side_livery_quad_nx(self, center, length_y: float, height_z: float, mat: str):
            """Open graphic quad strictly facing -X (left side looking forward toward -Y)."""
            cx, cy, cz = center
            hy, hz = length_y * 0.5, height_z * 0.5
            # CCW from -X looking +X: (+hy,-hz)->(-hy,-hz)->(-hy,+hz)->(+hy,+hz)
            v0 = self.bm.verts.new((cx, cy + hy, cz - hz))
            v1 = self.bm.verts.new((cx, cy - hy, cz - hz))
            v2 = self.bm.verts.new((cx, cy - hy, cz + hz))
            v3 = self.bm.verts.new((cx, cy + hy, cz + hz))
            f = self.bm.faces.new((v0, v1, v2, v3))
            f.normal_update()
            assert f.normal.dot(Vector((-1.0, 0.0, 0.0))) > 0.999
            f.material_index = self._mi(mat)
            for loop, uv in zip(f.loops, ((0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0))):
                loop[self.uv_layer].uv = uv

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
                export_jpeg_quality=76,
                export_draco_mesh_compression_enable=False,
            )

    # -----------------------------------------------------------------------
    # 1) Air-Glaciers AS350 / H125 Alpine Rescue Helicopter (min_y = 0.0)
    # -----------------------------------------------------------------------
    def build_air_glaciers_heli(mats, out_path: pathlib.Path):
        mb = MeshBuilder("air_glaciers_rescue_heli", mats)

        # Twin alpine landing skids strictly flush at Z=0.0 (glTF Y=0.0) with snow bearpaws
        skid_x = 1.18
        for sx in (-skid_x, skid_x):
            mb.add_cyl_between((sx, -1.78, 0.045), (sx, 2.02, 0.045), 0.045, 0.045, segs=10, mat="dark_steel")
            # Curved upturned front skid toe
            mb.add_cyl_between((sx, -1.78, 0.045), (sx, -2.18, 0.28), 0.045, 0.042, segs=10, mat="dark_steel")
            # Broad flat alpine snow-bearpaw pad sitting flush at Z=0.0..0.032
            mb.add_box((sx, 1.38, 0.016), (0.38, 0.72, 0.032), mat="dark_steel")
            # Red safety step strip along outer skid
            mb.add_box((sx + (0.09 if sx > 0 else -0.09), -0.35, 0.09), (0.12, 1.28, 0.03), mat="ag_red")
        # Arched cross-tubes connecting skids to fuselage belly
        for ty in (-0.88, 1.02):
            mb.add_cyl_between((-skid_x, ty, 0.055), (-0.72, ty, 0.74), 0.042, 0.042, segs=10, mat="dark_steel")
            mb.add_cyl_between((skid_x, ty, 0.055), (0.72, ty, 0.74), 0.042, 0.042, segs=10, mat="dark_steel")
            mb.add_cyl_between((-0.72, ty, 0.74), (0.72, ty, 0.74), 0.045, 0.045, segs=10, mat="dark_steel")

        # Main Air-Glaciers cabin & belly (red lower half, white upper crown)
        mb.add_loft_y([
            (-2.65, 1.18, 0.42, 0.34),
            (-2.05, 1.22, 0.80, 0.62),
            (-1.10, 1.34, 0.96, 0.78),
            (0.45, 1.36, 0.96, 0.80),
            (1.55, 1.44, 0.76, 0.66),
            (2.25, 1.56, 0.46, 0.42),
        ], segs=16, mat="ag_red")

        # Upper white cabin roof crown & rear engine deck
        mb.add_box((0.0, -0.15, 2.02), (1.38, 2.38, 0.36), mat="aero_white")
        mb.add_box((0.0, 0.72, 2.30), (0.98, 2.15, 0.44), mat="aero_white")
        mb.add_box((0.0, 1.15, 2.28), (1.04, 1.18, 0.38), mat="ag_red")
        # Twin side turbine intakes & dark exhaust stub
        for sx in (-0.54, 0.54):
            mb.add_cyl((sx, 0.05, 2.28), 0.16, 0.19, 0.55, segs=12, rot_deg=(90, 0, 0), mat="dark_steel")
        mb.add_cyl((0.0, 1.88, 2.32), 0.17, 0.15, 0.52, segs=12, rot_deg=(90, 0, 0), mat="dark_steel")

        # Dark cabin interior & pilot seat backs visible through translucent window_glass
        mb.add_box((0.0, -0.65, 1.34), (1.28, 1.48, 0.56), mat="interior_dark")
        for sx in (-0.32, 0.32):
            mb.add_box((sx, -0.85, 1.52), (0.34, 0.14, 0.46), mat="dark_steel")

        # Panoramic translucent bubble cockpit (untextured window_glass!)
        mb.add_loft_y([
            (-2.38, 1.42, 0.52, 0.32),
            (-1.82, 1.56, 0.86, 0.52),
            (-1.02, 1.62, 0.99, 0.52),
            (-0.18, 1.62, 0.99, 0.50),
        ], segs=14, mat="window_glass", cap_front=True, cap_rear=False)
        # Crisp window frame mullions around cockpit bubble
        for sx in (-0.98, 0.98):
            mb.add_beam_between((sx * 0.92, -1.62, 1.24), (sx * 0.84, -1.18, 1.98), 0.055, 0.055, mat="ag_red")
            mb.add_beam_between((sx, -0.85, 1.18), (sx * 0.95, -0.85, 2.02), 0.05, 0.05, mat="aero_white")
        mb.add_beam_between((0.0, -2.18, 1.32), (0.0, -1.32, 2.02), 0.055, 0.055, mat="dark_steel")

        # Swept white-and-red tapered tailboom
        mb.add_loft_y([
            (1.90, 1.66, 0.44, 0.38),
            (3.40, 1.72, 0.30, 0.27),
            (5.15, 1.78, 0.19, 0.18),
            (5.95, 1.82, 0.14, 0.14),
        ], segs=12, mat="aero_white")
        # Signature red Air-Glaciers stripe band on mid tailboom
        mb.add_cyl_between((0.0, 2.75, 1.70), (0.0, 4.15, 1.75), 0.35, 0.26, segs=12, mat="ag_red")
        # Horizontal stabilizer + twin endplate fins
        mb.add_box((0.0, 4.18, 1.72), (1.92, 0.42, 0.06), mat="ag_red")
        for sx in (-0.96, 0.96):
            mb.add_box((sx, 4.18, 1.78), (0.05, 0.46, 0.44), mat="aero_white")
        # Vertical tail fin (swept red/white with obstruction light)
        mb.add_box((0.0, 5.72, 2.18), (0.09, 0.68, 1.18), rot_deg=(18.0, 0.0, 0.0), mat="ag_red")
        mb.add_box((0.0, 5.78, 1.38), (0.08, 0.48, 0.56), rot_deg=(-14.0, 0.0, 0.0), mat="aero_white")
        mb.add_cyl((0.0, 5.88, 2.78), 0.075, 0.065, 0.14, segs=10, mat="beacon_red")

        # 2-blade tail rotor on left side (-X)
        mb.add_cyl((-0.24, 5.85, 1.84), 0.10, 0.10, 0.22, segs=10, rot_deg=(0, 90, 0), mat="dark_steel")
        for ang in (25.0, 205.0):
            r = math.radians(ang)
            dy, dz = math.cos(r) * 0.88, math.sin(r) * 0.88
            mb.add_beam_between((-0.34, 5.85, 1.84), (-0.34, 5.85 + dy, 1.84 + dz), 0.028, 0.11, mat="blade_dark")
            mb.add_beam_between((-0.34, 5.85 + dy * 0.82, 1.84 + dz * 0.82), (-0.34, 5.85 + dy, 1.84 + dz), 0.032, 0.11, mat="ag_red")

        # Main rotor mast, swashplate, hub & 3 sleek tapered rotor blades (r = 5.30 m)
        mb.add_cyl((0.0, 0.0, 2.76), 0.14, 0.12, 0.72, segs=12, mat="dark_steel")
        mb.add_cyl((0.0, 0.0, 2.98), 0.34, 0.28, 0.20, segs=12, mat="galv_steel")
        for bi in range(3):
            ang = math.radians(bi * 120.0 + 18.0)
            ux, uy = math.cos(ang), math.sin(ang)
            mb.add_beam_between((ux * 0.22, uy * 0.22, 3.04), (ux * 4.75, uy * 4.75, 3.04), 0.24, 0.045, mat="blade_dark")
            mb.add_beam_between((ux * 4.75, uy * 4.75, 3.04), (ux * 5.28, uy * 5.28, 3.04), 0.23, 0.048, mat="ag_red")
            mb.add_beam_between((ux * 4.45, uy * 4.45, 3.04), (ux * 4.75, uy * 4.75, 3.04), 0.24, 0.047, mat="aero_white")

        # Crisp side AIR-GLACIERS · HB-ZVS livery placards (both sides, outward normal dot > 0.99!)
        for sx, fn, mk in ((0.975, mb.add_side_livery_quad_px, "livery_px_ag"), (-0.975, mb.add_side_livery_quad_nx, "livery_nx_ag")):
            mb.add_box((sx - (0.012 if sx > 0 else -0.012), 0.28, 1.38), (0.025, 1.88, 0.49), mat="aero_white")
            fn((sx + (0.004 if sx > 0 else -0.004), 0.28, 1.38), 1.84, 0.46, mat=mk)

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # 2) Swiss Pilatus PC-12 Alpine Turboprop (min_y = 0.0, zero wheel clipping!)
    # -----------------------------------------------------------------------
    def build_swiss_turboprop(mats, out_path: pathlib.Path):
        mb = MeshBuilder("swiss_alpine_turboprop", mats)

        # Tricycle landing gear — ALL 3 tires strictly flush at Z=0.0 (glTF Y=0.0)
        # Main gear: r = 0.36 m, w = 0.26 m, x = +-2.08 m, y = +0.18 m
        mr, mw, mx, my = 0.36, 0.26, 2.08, 0.18
        for sx in (-mx, mx):
            mb.add_wheel_x((sx, my, mr), mr, mw, segs=16)
            # Inboard strut mounts strictly clear of inner tire sidewall (|x_strut| = mx - mw/2 - 0.11)
            st_x = sx - (mw * 0.5 + 0.11) if sx > 0 else sx + (mw * 0.5 + 0.11)
            mb.add_cyl_between((st_x, my, mr), (sx, my, mr), 0.048, 0.048, segs=10, mat="galv_steel")
            mb.add_cyl_between((st_x, my, mr), (st_x, my, 1.38), 0.068, 0.082, segs=10, mat="galv_steel")
            mb.add_cyl_between((st_x, my, 0.92), (st_x * 0.72, my + 0.22, 1.38), 0.042, 0.042, segs=8, mat="dark_steel")
            # Yellow tarmac wheel chocks fore & aft of tire
            mb.add_box((sx, my - mr - 0.05, 0.06), (mw + 0.08, 0.14, 0.12), mat="airfield_yellow")
            mb.add_box((sx, my + mr + 0.05, 0.06), (mw + 0.08, 0.14, 0.12), mat="airfield_yellow")

        # Nose gear: r = 0.26 m, w = 0.20 m, x = 0.0, y = -3.65 m
        nr, nw, ny = 0.26, 0.20, -3.65
        mb.add_wheel_x((0.0, ny, nr), nr, nw, segs=14)
        # Fork arms sit strictly outside nose tire sidewalls (+-0.15 m vs tire +-0.10 m)
        for sx in (-0.155, 0.155):
            mb.add_cyl_between((sx, ny, nr), (sx, ny, nr + 0.34), 0.032, 0.032, segs=8, mat="galv_steel")
        mb.add_cyl_between((-0.155, ny, nr + 0.34), (0.155, ny, nr + 0.34), 0.035, 0.035, segs=8, mat="galv_steel")
        mb.add_cyl_between((0.0, ny, nr + 0.34), (0.0, ny + 0.18, 1.56), 0.058, 0.066, segs=10, mat="galv_steel")
        mb.add_box((0.0, ny - nr - 0.05, 0.05), (nw + 0.08, 0.12, 0.10), mat="airfield_yellow")

        # Sleek PC-12 fuselage (white w/ red cheatline, strictly above wheels)
        mb.add_loft_y([
            (-5.45, 1.88, 0.24, 0.22),
            (-4.65, 1.88, 0.56, 0.50),
            (-3.20, 1.94, 0.78, 0.70),
            (-1.95, 2.02, 0.88, 0.82),
            (1.65, 2.02, 0.88, 0.82),
            (3.45, 2.06, 0.62, 0.62),
            (5.15, 2.12, 0.28, 0.32),
        ], segs=16, mat="aero_white")
        # Red alpine cheatline along lower fuselage flanks
        for sx in (-0.86, 0.86):
            mb.add_box((sx, 0.0, 1.66), (0.06, 6.20, 0.16), mat="ag_red")

        # Turboprop spinner & 4-blade nose propeller (tapered tip pointing forward -Y!)
        mb.add_cyl((0.0, -5.82, 1.88), 0.26, 0.04, 0.76, segs=14, rot_deg=(90, 0, 0), mat="ag_red")
        for bi in range(4):
            ang = math.radians(bi * 90.0 + 25.0)
            ux, uz = math.cos(ang), math.sin(ang)
            mb.add_beam_between((ux * 0.14, -5.58, 1.88 + uz * 0.14), (ux * 1.18, -5.58, 1.88 + uz * 1.18), 0.16, 0.04, mat="blade_dark")
            mb.add_beam_between((ux * 1.12, -5.58, 1.88 + uz * 1.12), (ux * 1.32, -5.58, 1.88 + uz * 1.32), 0.15, 0.042, mat="airfield_yellow")
        # Twin side exhaust stubs
        for sx in (-0.64, 0.64):
            mb.add_cyl((sx, -4.15, 1.82), 0.09, 0.09, 0.42, segs=10, rot_deg=(90, 0, 18), mat="dark_steel")

        # Translucent wrap-around cockpit windshield & oval passenger windows (untextured window_glass!)
        mb.add_box((0.0, -2.18, 2.38), (1.36, 0.92, 0.46), rot_deg=(-28.0, 0.0, 0.0), mat="window_glass")
        for wy in (-0.95, -0.10, 0.75, 1.60):
            for sx in (-0.885, 0.885):
                mb.add_box((sx, wy, 2.18), (0.04, 0.42, 0.28), mat="window_glass")

        # Low tapered wings (span 13.6 m, wing bottom cleanly at z=1.34 m >> tire top 0.72 m!)
        for sgn in (-1.0, 1.0):
            mb.add_box((sgn * 3.65, 0.18, 1.44), (6.40, 1.96, 0.18), rot_deg=(0.0, -sgn * 2.2, sgn * 3.5), mat="aero_white")
            # Winglet
            mb.add_box((sgn * 6.80, 0.44, 1.98), (0.10, 0.68, 0.88), rot_deg=(12.0, -sgn * 14.0, 0.0), mat="ag_red")
            # Wingtip navigation light
            mb.add_cyl((sgn * 6.82, 0.20, 1.56), 0.07, 0.07, 0.12, segs=8, mat=("nav_green" if sgn > 0 else "beacon_red"))

        # Swept red Swiss cross vertical tailfin & T-tail horizontal stabilizer
        mb.add_box((0.0, 4.92, 3.38), (0.14, 1.72, 2.48), rot_deg=(24.0, 0.0, 0.0), mat="ag_red")
        # Raised white Swiss cross centered on BOTH sides of vertical tailfin
        for sx in (-0.08, 0.08):
            mb.add_box((sx, 4.98, 3.45), (0.03, 0.76, 0.24), mat="aero_white")
            mb.add_box((sx, 4.98, 3.45), (0.03, 0.24, 0.76), mat="aero_white")
        # T-tail horizontal stabilizer
        mb.add_box((0.0, 5.42, 4.48), (4.60, 0.96, 0.14), mat="aero_white")
        mb.add_cyl((0.0, 5.42, 4.62), 0.08, 0.07, 0.14, segs=8, mat="beacon_red")

        # Crisp HB-FVS · SION LSGS side livery placards (both sides, dot > 0.99!)
        for sx, fn, mk in ((0.895, mb.add_side_livery_quad_px, "livery_px_pc12"), (-0.895, mb.add_side_livery_quad_nx, "livery_nx_pc12")):
            mb.add_box((sx - (0.012 if sx > 0 else -0.012), 2.35, 2.02), (0.025, 1.76, 0.46), mat="aero_white")
            fn((sx + (0.004 if sx > 0 else -0.004), 2.35, 2.02), 1.72, 0.43, mat=mk)

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # 3) LSGS ATC Checkered Windsock & Rotating-Dome Beacon Mast (-1.0 m skirt)
    # -----------------------------------------------------------------------
    def build_windsock_mast(mats, out_path: pathlib.Path):
        mb = MeshBuilder("lsgs_atc_radar_windsock", mats)

        # Concrete foundation pad (2.8 x 2.8 m, top +0.16 m, buried skirt -1.00 m)
        mb.add_box((0.0, 0.0, -0.42), (2.80, 2.80, 1.16), mat="concrete", uv_scale=0.35)
        # Corner yellow bollards on pad
        for sx in (-1.05, 1.05):
            for sy in (-1.05, 1.05):
                mb.add_cyl((sx, sy, 0.54), 0.08, 0.075, 0.78, segs=10, mat="airfield_yellow")
                mb.add_cyl((sx, sy, 0.88), 0.084, 0.082, 0.14, segs=10, mat="ag_red")

        # Steel anchor baseplate & gussets
        mb.add_box((0.0, 0.0, 0.22), (0.92, 0.92, 0.12), mat="dark_steel")
        for ang in (0, 90, 180, 270):
            r = math.radians(ang)
            mb.add_beam_between((math.cos(r) * 0.40, math.sin(r) * 0.40, 0.24),
                                (math.cos(r) * 0.16, math.sin(r) * 0.16, 0.98), 0.05, 0.08, mat="galv_steel")

        # Checkered red-and-white tubular mast (z = 0.26 .. 7.10 m)
        n_seg = 8
        seg_h = (7.10 - 0.26) / n_seg
        for i in range(n_seg):
            z0 = 0.26 + i * seg_h
            r0 = 0.18 - i * 0.012
            r1 = 0.18 - (i + 1) * 0.012
            mb.add_cyl((0.0, 0.0, z0 + seg_h * 0.5), r0, r1, seg_h, segs=12, mat=("ag_red" if i % 2 == 0 else "aero_white"))

        # Weatherproof solar/anemometer instrument cabinet + tilted PV panel
        mb.add_box((0.0, -0.34, 1.85), (0.72, 0.36, 0.86), mat="galv_steel")
        mb.add_box((0.0, -0.53, 1.85), (0.64, 0.03, 0.76), mat="aero_white")
        # Tilted solar panel bracket on side
        mb.add_beam_between((0.0, 0.0, 3.25), (0.0, -0.62, 3.25), 0.08, 0.08, mat="dark_steel")
        mb.add_box((0.0, -0.68, 3.38), (0.98, 0.68, 0.05), rot_deg=(36.0, 0.0, 0.0), mat="solar_pv")

        # Windsock swivel ring & 5-band orange/white billowing fabric cone along +X
        mb.add_cyl((0.0, 0.0, 6.25), 0.18, 0.18, 0.22, segs=12, mat="dark_steel")
        mb.add_cyl_between((0.0, 0.0, 6.25), (0.58, 0.0, 6.25), 0.038, 0.032, segs=8, mat="galv_steel")
        # Rigid entry hoop
        mb.add_cyl((0.58, 0.0, 6.25), 0.34, 0.34, 0.07, segs=12, rot_deg=(0, 90, 0), mat="galv_steel")
        band_len = 0.42
        for bi in range(5):
            x0 = 0.58 + bi * band_len
            x1 = x0 + band_len
            r0 = 0.34 - bi * 0.044
            r1 = 0.34 - (bi + 1) * 0.044
            z0 = 6.25 - bi * 0.045
            z1 = 6.25 - (bi + 1) * 0.045
            mb.add_cyl_between((x0, 0.0, z0), (x1, 0.0, z1), r0, r1, segs=12,
                               mat=("windsock_orange" if bi % 2 == 0 else "aero_white"))

        # Top airfield radar/beacon rotating dome + glowing red obstruction light
        mb.add_cyl((0.0, 0.0, 7.18), 0.38, 0.38, 0.14, segs=14, mat="dark_steel")
        mb.add_cyl((0.0, 0.0, 7.46), 0.34, 0.28, 0.42, segs=14, mat="aero_white")
        mb.add_cyl((0.0, 0.0, 7.78), 0.12, 0.10, 0.24, segs=12, mat="beacon_red")

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # 4) Yellow/White JET A-1 Aviation Refueling Bowser (min_y=0.0, zero clipping!)
    # -----------------------------------------------------------------------
    def build_fuel_bowser(mats, out_path: pathlib.Path):
        mb = MeshBuilder("airfield_jet_fuel_bowser", mats)

        # 6 wheels strictly flush at Z=0.0 (glTF Y=0.0). r=0.46 m, w=0.28 m, x=+-1.02 m
        wr, ww, wx = 0.46, 0.28, 1.02
        ys_wheels = (-1.92, 0.88, 1.98)
        for wy in ys_wheels:
            for sx in (-wx, wx):
                mb.add_wheel_x((sx, wy, wr), wr, ww, segs=16)
            # Axle tube strictly between inner wheel faces
            mb.add_cyl_between((-wx + ww * 0.5, wy, wr), (wx - ww * 0.5, wy, wr), 0.075, 0.075, segs=10, mat="dark_steel")

        # Main ladder chassis rails strictly INBOARD of inner wheel faces (|x|=0.56 << 1.02-0.14=0.88!)
        for sx in (-0.56, 0.56):
            mb.add_box((sx, 0.12, 0.72), (0.14, 5.75, 0.22), mat="dark_steel")
        # Flatbed deck sits cleanly ABOVE tire tops (z_bot = 1.04 m >> 2*0.46 = 0.92 m!)
        mb.add_box((0.0, 0.95, 1.12), (2.28, 4.10, 0.16), mat="dark_steel")

        # Yellow airport forward cab (y = -2.92 .. -1.15, lower nose sits strictly clear above front tires!)
        mb.add_box((0.0, -2.04, 1.56), (2.20, 1.72, 1.04), mat="airfield_yellow")
        mb.add_box((0.0, -2.04, 2.38), (2.12, 1.56, 0.66), mat="airfield_yellow")
        # Front bumper strictly clear ahead of front tires (y = -2.96 << -1.92 - 0.46 = -2.38!)
        mb.add_box((0.0, -2.96, 0.68), (2.26, 0.24, 0.34), mat="dark_steel")
        for sx in (-0.78, 0.78):
            mb.add_box((sx, -3.09, 0.68), (0.28, 0.04, 0.16), mat="flood_led")
        # Cab dark interior backing + untextured translucent window_glass windshield & side windows
        mb.add_box((0.0, -2.04, 2.36), (2.06, 1.48, 0.56), mat="interior_dark")
        mb.add_box((0.0, -2.83, 2.36), (1.88, 0.04, 0.52), mat="window_glass")
        mb.add_box((0.0, -2.87, 1.56), (1.42, 0.05, 0.44), mat="dark_steel")
        for sx in (-1.07, 1.07):
            mb.add_box((sx, -2.02, 2.36), (0.04, 1.08, 0.48), mat="window_glass")
        # Rotating amber roof beacon (KHR_materials_emissive_strength)
        mb.add_cyl((0.0, -2.05, 2.84), 0.14, 0.12, 0.22, segs=12, mat="beacon_amber")

        # Elliptical white Jet A-1 aviation fuel tank (y = -0.88 .. +2.78 m)
        mb.add_loft_y([
            (-0.92, 1.98, 0.94, 0.76),
            (-0.62, 1.98, 1.04, 0.84),
            (2.42, 1.98, 1.04, 0.84),
            (2.74, 1.98, 0.94, 0.76),
        ], segs=18, mat="aero_white")
        # Red hazard end-rings around tank caps
        for ty in (-0.72, 2.52):
            mb.add_cyl((0.0, ty, 1.98), 1.05, 1.05, 0.16, segs=18, rot_deg=(90, 0, 0), mat="ag_red")
        # Top catwalk & safety guardrail + fill hatches
        mb.add_box((0.0, 0.92, 2.86), (0.68, 2.90, 0.05), mat="galv_steel")
        for hy in (-0.05, 1.85):
            mb.add_cyl((0.0, hy, 2.95), 0.22, 0.22, 0.12, segs=12, mat="dark_steel")
        for sx in (-0.32, 0.32):
            mb.add_cyl_between((sx, -0.45, 3.16), (sx, 2.30, 3.16), 0.025, 0.025, segs=8, mat="airfield_yellow")
            for py in (-0.45, 0.92, 2.30):
                mb.add_cyl_between((sx, py, 2.86), (sx, py, 3.16), 0.025, 0.025, segs=8, mat="airfield_yellow")

        # Rear pumping manifold cabinet & coiled grounding reel on +X side
        mb.add_box((0.0, 2.86, 1.48), (1.76, 0.38, 0.76), mat="galv_steel")
        mb.add_cyl((1.16, -0.35, 1.38), 0.26, 0.26, 0.18, segs=12, rot_deg=(0, 90, 0), mat="dark_steel")
        mb.add_cyl((1.16, -0.35, 1.38), 0.12, 0.12, 0.22, segs=10, rot_deg=(0, 90, 0), mat="airfield_yellow")

        # Red wheeled fire extinguisher cart parked cleanly flush on tarmac on +X side
        # Axle widened to fx +- 0.22 (inner tire face fx +- 0.185) and cylinder lifted onto cradle (z_bot=0.22)
        # so there is >= 0.035 m lateral AND >= 0.08 m vertical clearance between cylinder and both cart wheels!
        fx, fy = 1.68, 1.45
        mb.add_wheel_x((fx - 0.22, fy + 0.14, 0.14), 0.14, 0.07, segs=12)
        mb.add_wheel_x((fx + 0.22, fy + 0.14, 0.14), 0.14, 0.07, segs=12)
        mb.add_cyl_between((fx - 0.185, fy + 0.14, 0.14), (fx + 0.185, fy + 0.14, 0.14), 0.018, 0.018, segs=8, mat="dark_steel")
        mb.add_box((fx, fy + 0.02, 0.20), (0.30, 0.30, 0.04), mat="dark_steel")
        mb.add_cyl((fx, fy, 0.68), 0.15, 0.15, 0.92, segs=12, mat="ag_red")
        mb.add_cyl((fx, fy, 1.18), 0.08, 0.06, 0.14, segs=10, mat="galv_steel")
        mb.add_beam_between((fx - 0.18, fy + 0.20, 0.20), (fx - 0.18, fy + 0.36, 1.12), 0.025, 0.025, mat="dark_steel")
        mb.add_beam_between((fx + 0.18, fy + 0.20, 0.20), (fx + 0.18, fy + 0.36, 1.12), 0.025, 0.025, mat="dark_steel")
        mb.add_beam_between((fx - 0.18, fy + 0.36, 1.12), (fx + 0.18, fy + 0.36, 1.12), 0.028, 0.028, mat="dark_steel")

        # Crisp non-mirrored JET A-1 · LSGS side placards on BOTH flanks of tank
        for sx, fn, mk in ((1.06, mb.add_side_livery_quad_px, "livery_px_jeta1"), (-1.06, mb.add_side_livery_quad_nx, "livery_nx_jeta1")):
            mb.add_box((sx - (0.014 if sx > 0 else -0.014), 0.90, 1.98), (0.028, 2.24, 0.68), mat="dark_steel")
            fn((sx + (0.004 if sx > 0 else -0.004), 0.90, 1.98), 2.18, 0.63, mat=mk)

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # 5) LSGS Apron Twin-LED Floodlight Mast & Security Sign (-0.9 m skirt)
    # -----------------------------------------------------------------------
    def build_floodlight_sign(mats, out_path: pathlib.Path):
        mb = MeshBuilder("lsgs_apron_floodlight_sign", mats)

        # Concrete foundation base pad (3.6 x 1.2 m, top +0.14 m, buried skirt -0.90 m)
        mb.add_box((0.0, 0.0, -0.38), (3.60, 1.20, 1.04), mat="concrete", uv_scale=0.4)
        # Yellow/black chevron-striped jersey barrier sitting on pad
        mb.add_box((0.0, 0.0, 0.42), (3.32, 0.62, 0.56), mat="hazard_chevron", uv_scale=0.35)
        mb.add_box((0.0, 0.0, 0.88), (3.26, 0.36, 0.38), mat="concrete", uv_scale=0.45)

        # Tall tapered galvanized apron floodlight mast (z = 1.05 .. 8.35 m)
        mb.add_cyl((0.0, 0.0, 4.70), 0.16, 0.09, 7.30, segs=12, mat="galv_steel")
        mb.add_box((0.0, 0.0, 1.08), (0.58, 0.58, 0.10), mat="dark_steel")
        # T-crossarm with twin LED floodlight fixtures facing -Y (apron)
        mb.add_beam_between((-1.32, 0.0, 8.20), (1.32, 0.0, 8.20), 0.11, 0.11, mat="dark_steel")
        for sx in (-0.92, 0.92):
            mb.add_box((sx, -0.18, 8.38), (0.76, 0.36, 0.32), rot_deg=(28.0, 0.0, 0.0), mat="dark_steel")
            # Emissive cool-white LED lens facing down/out toward -Y
            mb.add_box((sx, -0.34, 8.28), (0.66, 0.06, 0.24), rot_deg=(28.0, 0.0, 0.0), mat="flood_led")
        # Top red aviation obstruction light
        mb.add_cyl((0.0, 0.0, 8.58), 0.09, 0.08, 0.20, segs=10, mat="beacon_red")

        # Twin galvanized sign posts & crisp front-facing LSGS perimeter sign (-Y -> glTF +Z)
        for sx in (-1.08, 1.08):
            mb.add_cyl((sx, -0.26, 1.72), 0.042, 0.042, 1.65, segs=8, mat="galv_steel")
        mb.add_box((0.0, -0.30, 2.08), (2.72, 0.07, 1.06), mat="dark_steel")
        mb.add_front_sign_quad((0.0, -0.34, 2.08), 2.64, 0.99, mat="sign_front_lsgs")

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # 6) Valais Fiberglass Sailplane Trailer & GPU Cart Cluster (-0.55 m pad)
    # -----------------------------------------------------------------------
    def build_glider_trailer(mats, out_path: pathlib.Path):
        mb = MeshBuilder("alpine_glider_trailer_stand", mats)

        # Grounded tarmac tie-down apron pad (3.5 x 8.3 m, top +0.12 m, buried skirt -0.55 m)
        mb.add_box((0.0, 0.0, -0.215), (3.50, 8.30, 0.67), mat="concrete", uv_scale=0.3)

        # Sailplane trailer offset slightly left (x = -0.38 m); GPU cart sits on right (+1.08 m)
        tx = -0.38
        pad_top = 0.12
        # Tandem axle wheels strictly flush on pad_top (r = 0.30 m, w = 0.20 m, z_center = 0.42 m)
        wr, ww = 0.30, 0.20
        for wy in (-0.15, 0.65):
            for sx in (tx - 0.88, tx + 0.88):
                mb.add_wheel_x((sx, wy, pad_top + wr), wr, ww, segs=14)
            mb.add_cyl_between((tx - 0.78, wy, pad_top + wr), (tx + 0.78, wy, pad_top + wr), 0.048, 0.048, segs=8, mat="dark_steel")
        # Galvanized fenders arching cleanly ABOVE tire tops (z_top = pad_top + 2*wr + 0.09 = 0.81 m)
        for sx in (tx - 0.88, tx + 0.88):
            mb.add_box((sx, 0.25, pad_top + 2 * wr + 0.09), (0.28, 1.56, 0.04), mat="galv_steel")

        # Trailer main steel deck strictly ABOVE tire tops (z_bot = 0.82 m > 0.72 m!)
        mb.add_box((tx, 0.35, 0.88), (1.38, 6.20, 0.12), mat="dark_steel")
        # Tow A-frame tongue & jockey wheel fork straddling tire cleanly (zero tread intrusion!)
        mb.add_beam_between((tx - 0.56, -2.72, 0.78), (tx, -3.72, 0.62), 0.07, 0.08, mat="galv_steel")
        mb.add_beam_between((tx + 0.56, -2.72, 0.78), (tx, -3.72, 0.62), 0.07, 0.08, mat="galv_steel")
        mb.add_cyl((tx, -3.55, 0.51), 0.032, 0.032, 0.30, segs=8, mat="galv_steel")  # z=[0.36, 0.66], strictly above tire top 0.34
        mb.add_box((tx, -3.55, 0.365), (0.14, 0.065, 0.025), mat="galv_steel")
        for sx_f in (-0.055, 0.055):  # strictly outside w=0.07 tire (+-0.035)
            mb.add_box((tx + sx_f, -3.55, 0.295), (0.016, 0.055, 0.15), mat="galv_steel")
        mb.add_cyl_between((tx - 0.065, -3.55, pad_top + 0.11), (tx + 0.065, -3.55, pad_top + 0.11), 0.014, 0.014, segs=8, mat="dark_steel")
        mb.add_wheel_x((tx, -3.55, pad_top + 0.11), 0.11, 0.07, segs=10)

        # Sleek white aerodynamic fiberglass sailplane clamshell box aligned at ox=tx (X=[-1.060, +0.300])
        mb.add_loft_y([
            (-2.85, 1.48, 0.42, 0.42),
            (-2.20, 1.62, 0.68, 0.68),
            (3.15, 1.62, 0.68, 0.68),
            (3.62, 1.56, 0.60, 0.60),
        ], segs=14, mat="aero_white", ox=tx)
        # Rear clamshell seam band & red reflector markers
        mb.add_box((tx, 3.63, 1.56), (0.98, 0.03, 0.08), mat="ag_red")
        for sx in (tx - 0.48, tx + 0.48):
            mb.add_box((sx, 3.64, 1.12), (0.14, 0.03, 0.08), mat="beacon_red")

        # Crisp non-mirrored GLIDER · LSGS side livery on BOTH flanks
        for sx, fn, mk in ((tx + 0.695, mb.add_side_livery_quad_px, "livery_px_glider"), (tx - 0.695, mb.add_side_livery_quad_nx, "livery_nx_glider")):
            fn((sx, 0.45, 1.64), 2.38, 0.44, mat=mk)

        # Portable yellow Ground Power Unit (GPU) cart parked cleanly on pad (+X side)
        gx, gy = 1.06, -1.78
        for dx in (-0.34, 0.34):
            mb.add_wheel_x((gx + dx, gy + 0.30, pad_top + 0.15), 0.15, 0.07, segs=12)
            mb.add_wheel_x((gx + dx, gy - 0.30, pad_top + 0.15), 0.15, 0.07, segs=12)
        mb.add_box((gx, gy, pad_top + 0.34), (0.64, 0.92, 0.08), mat="dark_steel")
        mb.add_box((gx, gy, pad_top + 0.72), (0.58, 0.84, 0.68), mat="airfield_yellow")
        mb.add_box((gx, gy - 0.43, pad_top + 0.72), (0.44, 0.04, 0.44), mat="dark_steel")
        mb.add_beam_between((gx - 0.24, gy - 0.46, pad_top + 0.36), (gx - 0.24, gy - 0.68, pad_top + 1.02), 0.03, 0.03, mat="dark_steel")
        mb.add_beam_between((gx + 0.24, gy - 0.46, pad_top + 0.36), (gx + 0.24, gy - 0.68, pad_top + 1.02), 0.03, 0.03, mat="dark_steel")
        mb.add_beam_between((gx - 0.24, gy - 0.68, pad_top + 1.02), (gx + 0.24, gy - 0.68, pad_top + 1.02), 0.032, 0.032, mat="dark_steel")
        # Tarmac tie-down chocks pair beside GPU
        mb.add_box((1.08, 0.55, pad_top + 0.06), (0.44, 0.16, 0.12), mat="airfield_yellow")
        mb.add_box((1.08, 0.92, pad_top + 0.06), (0.44, 0.16, 0.12), mat="airfield_yellow")

        mb.finalize_and_export(out_path)

    with tempfile.TemporaryDirectory(prefix="w13a_lsgs_tex_") as td:
        tex = generate_textures(pathlib.Path(td))
        mats = make_shared_mats(tex)
        builders = {
            "air_glaciers_rescue_heli": build_air_glaciers_heli,
            "swiss_alpine_turboprop": build_swiss_turboprop,
            "lsgs_atc_radar_windsock": build_windsock_mast,
            "airfield_jet_fuel_bowser": build_fuel_bowser,
            "lsgs_apron_floodlight_sign": build_floodlight_sign,
            "alpine_glider_trailer_stand": build_glider_trailer,
        }
        for name, fn in builders.items():
            if only is None or name in only:
                fn(mats, out_dir / f"{name}.glb")

    total_bytes = 0
    print(f"[W13-A BUILD] Exported {len(PROP_NAMES)} GLBs:")
    for n in PROP_NAMES:
        st = audit_glb(out_dir / f"{n}.glb")
        total_bytes += st["bytes"]
        extra = ""
        if st["glass"]:
            extra += f" glass={st['glass']}"
        if st["emissive"]:
            extra += f" em={len(st['emissive'])}"
        if st["sign_min_dot"] is not None:
            extra += f" sign_dot={st['sign_min_dot']:.4f}"
        print(f"  - {n}.glb: {st['bytes']:,} B ({st['bytes']/1024:.1f} KiB) | tris={st['tris']} mats={st['materials']} imgs={st['images']} y=[{st['ymin']:.3f},{st['ymax']:.3f}]{extra}")
    print(f"  TOTAL: {total_bytes:,} bytes ({total_bytes/(1024*1024):.3f} MiB) / ceiling 1.350 MiB ({MAX_TOTAL_GLB_BYTES:,} B)")
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.35 MiB ceiling!")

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
        sc.view_settings.view_transform = "Standard"
        w = bpy.data.worlds.new("Studio")
        sc.world = w
        w.use_nodes = True
        bg = w.node_tree.nodes.get("Background")
        bg.inputs["Color"].default_value = (0.64, 0.72, 0.84, 1.0)
        bg.inputs["Strength"].default_value = 0.95
        sun_d = bpy.data.lights.new("KeySun", "SUN")
        sun_d.energy = sun_energy
        sun = bpy.data.objects.new("KeySun", sun_d)
        sc.collection.objects.link(sun)
        sun.rotation_euler = (math.radians(48), math.radians(18), math.radians(-38))
        return sc

    def add_ground(sc, size=80.0, col=(0.30, 0.31, 0.33, 1.0)):
        bpy.ops.mesh.primitive_plane_add(size=size, location=(0, 0, -0.002))
        g = bpy.context.active_object
        m = bpy.data.materials.new("Ground")
        m.use_nodes = True
        m.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = col
        m.node_tree.nodes["Principled BSDF"].inputs["Roughness"].default_value = 0.88
        g.data.materials.append(m)

    def aim_cam(sc, loc, target, lens=38.0):
        cd = bpy.data.cameras.new("Cam")
        cd.lens = lens
        cam = bpy.data.objects.new("Cam", cd)
        sc.collection.objects.link(cam)
        cam.location = Vector(loc)
        d = Vector(target) - cam.location
        cam.rotation_euler = d.to_track_quat("-Z", "Y").to_euler()
        sc.camera = cam

    def import_glb_at(path: pathlib.Path, loc, yaw_deg=0.0):
        before = set(bpy.data.objects)
        bpy.ops.import_scene.gltf(filepath=str(path))
        new_objs = [o for o in bpy.data.objects if o not in before]
        root = bpy.data.objects.new(path.stem + "_root", None)
        bpy.context.scene.collection.objects.link(root)
        for o in new_objs:
            if o.parent is None:
                o.parent = root
        root.location = Vector(loc)
        root.rotation_euler = (0.0, 0.0, math.radians(yaw_deg))
        return root

    # 1) Beauty 3/4 overview sheet of all 6 props on an apron tarmac plane
    sc = setup_scene((1600, 960), sun_energy=4.4)
    add_ground(sc, 100.0)
    layout = [
        ("air_glaciers_rescue_heli", (-8.0, 2.0, 0.0), -35.0),
        ("swiss_alpine_turboprop", (7.0, 3.0, 0.0), 32.0),
        ("airfield_jet_fuel_bowser", (-5.5, -8.0, 0.0), -25.0),
        ("alpine_glider_trailer_stand", (2.5, -8.2, 0.0), 18.0),
        ("lsgs_atc_radar_windsock", (11.0, -7.2, 0.0), -10.0),
        ("lsgs_apron_floodlight_sign", (-12.5, -6.5, 0.0), 12.0),
    ]
    for name, loc, yaw in layout:
        import_glb_at(out_dir / f"{name}.glb", loc, yaw)
    aim_cam(sc, (-14.0, -25.0, 11.5), (-0.5, -1.5, 2.0), lens=32.0)
    sc.render.filepath = str(preview_dir / "w13a_beauty_lineup.png")
    bpy.ops.render.render(write_still=True)

    # 2) Close-up livery check (Heli AIR-GLACIERS + Bowser JET A-1 + Sign AEROPORT DE SION LSGS)
    sc = setup_scene((1600, 680), sun_energy=4.2)
    add_ground(sc, 80.0)
    import_glb_at(out_dir / "air_glaciers_rescue_heli.glb", (-8.8, 0.0, 0.0), -90.0)
    import_glb_at(out_dir / "airfield_jet_fuel_bowser.glb", (0.2, 0.0, 0.0), -90.0)
    import_glb_at(out_dir / "lsgs_apron_floodlight_sign.glb", (6.8, -0.2, 0.0), 0.0)
    aim_cam(sc, (-0.5, -16.5, 2.5), (-0.5, 0.0, 1.75), lens=34.0)
    sc.render.filepath = str(preview_dir / "w13a_livery_closeup.png")
    bpy.ops.render.render(write_still=True)

    # 3) Side-profile wheel-well / skid clearance check (Turboprop, Bowser, Glider Trailer)
    sc = setup_scene((1600, 620), sun_energy=4.0)
    add_ground(sc, 80.0)
    import_glb_at(out_dir / "swiss_alpine_turboprop.glb", (-10.8, 0.0, 0.0), 90.0)
    import_glb_at(out_dir / "airfield_jet_fuel_bowser.glb", (0.6, 0.0, 0.0), 90.0)
    import_glb_at(out_dir / "alpine_glider_trailer_stand.glb", (10.2, 0.0, 0.0), 90.0)
    aim_cam(sc, (-0.4, -22.5, 1.55), (-0.4, 0.0, 1.25), lens=36.0)
    sc.render.filepath = str(preview_dir / "w13a_wheelwell_check.png")
    bpy.ops.render.render(write_still=True)
    print(f"[W13-A PREVIEW] Saved 3 sheets to {preview_dir}")


# ===========================================================================
# PART 2: STRICTLY GROUNDED SOUTHWEST SION AIRFIELD PLACEMENTS
# ===========================================================================

def _place_in_venv(out_dir: pathlib.Path, preview_dir: pathlib.Path | None) -> None:
    import numpy as np
    import imagecodecs

    sys.path.insert(0, str(REPO_ROOT / "tools" / "maps" / "sion" / "kits"))
    import place_curated_props as pcp

    # 1) Audit every GLB & read actual GLB Y-min (skirt depth)
    total_bytes = 0
    glb_skirts: dict[str, float] = {}
    for n in PROP_NAMES:
        gp = out_dir / f"{n}.glb"
        st = audit_glb(gp)
        total_bytes += st["bytes"]
        glb_skirts[n] = -st["ymin"]
        print(f"  [AUDIT] {n}.glb: {st['bytes']:,} B, y=[{st['ymin']:.3f},{st['ymax']:.3f}] m, glass={st['glass']}, sign_dot={st['sign_min_dot']}")
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.35 MiB ceiling!")

    # 2) Exact heightmap_05m.u16z loader matching SionMapLoader.SampleBaseDemBilinear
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
        x1, z1 = min(ix + 1, gr - 1), min(iz + 1, gr - 1)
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

    def sample_dense_grid_pts(x: float, z: float, yaw_deg: float,
                              xmin: float, xmax: float, zmin: float, zmax: float,
                              grid_step: float = 0.5) -> list[tuple[float, float]]:
        nx = max(2, int(math.ceil((xmax - xmin) / grid_step)))
        nz = max(2, int(math.ceil((zmax - zmin) / grid_step)))
        xs = np.linspace(xmin, xmax, nx + 1)
        zs = np.linspace(zmin, zmax, nz + 1)
        return [_local_to_world(x, z, yaw_deg, float(lx), float(lz)) for lx in xs for lz in zs]

    # 3) Water alpha mask
    smask = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface_mask.png"))
    mh, mw = smask.shape[:2]

    def water_alpha_radius(x: float, z: float, rad: float = 6.0) -> bool:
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

    # 4) Spatial hash indexes: buildings, RSTR, tracks/ramps, trees, ALL prior manifests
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

    exist_grid: dict[tuple[int, int], list[tuple[float, float, str]]] = {}
    manifest_paths = (
        sorted(KITS_DIR.rglob("placements.json"))
        + sorted((SION_MAP_DIR / "landmarks").rglob("*.json"))
        + [KITS_DIR / "sion_curated_placements.json"]
    )
    for p in manifest_paths:
        if p.parent == out_dir or not p.exists():
            continue
        try:
            data = json.loads(p.read_text(encoding="utf-8"))
        except Exception:
            continue
        items = data if isinstance(data, list) else data.get("placements", [])
        if not isinstance(items, list):
            continue
        kname = p.parent.name if p.name == "placements.json" else p.stem
        for it in items:
            if isinstance(it, dict) and "x" in it and "z" in it:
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
    placed_bounds: list[tuple[float, float, float, str]] = []

    def try_eval_candidate(asset: str, x: float, z: float, yaw_deg: float, zone: str) -> dict[str, Any] | None:
        sp = PROP_SPECS[asset]
        pair_rad = sp["pair_rad"]
        for px, pz, pr, _pa in placed_bounds:
            if math.hypot(x - px, z - pz) < (pair_rad + pr + 1.2):
                return None
        if min_bldg_dist(x, z, 2) < sp["bldg_clear"]:
            return None
        if min_tree_dist(x, z) < 5.0:
            return None
        if min_graded_cut_dist(x, z) < 10.0:
            return None
        if min_existing_dist(x, z) < (pair_rad + 2.5):
            return None
        if water_alpha_radius(x, z, 6.0):
            return None

        # Fast center + 4-corner RSTR & slope pre-filter before dense 0.5 m grid!
        if rstr.sample(x, z) is not None:
            return None
        corners = [
            _local_to_world(x, z, yaw_deg, lx, lz)
            for lx in (sp["xmin"], sp["xmax"])
            for lz in (sp["zmin"], sp["zmax"])
        ]
        for qx, qz in corners:
            if rstr.sample(qx, qz) is not None:
                return None

        # Dense 0.5 m interior DEM grid over full rotated footprint
        pts_full = sample_dense_grid_pts(x, z, yaw_deg, sp["xmin"], sp["xmax"], sp["zmin"], sp["zmax"], 0.5)
        pts_pad = sample_dense_grid_pts(x, z, yaw_deg, sp["pad_xmin"], sp["pad_xmax"], sp["pad_zmin"], sp["pad_zmax"], 0.5)

        dem_y = sample_hm(x, z)
        ys_pad = sample_hm_batch(pts_pad)
        max_pad_y = float(np.max(ys_pad))
        min_pad_y = float(np.min(ys_pad))
        slope_span = max_pad_y - min_pad_y
        if slope_span > sp["max_slope"]:
            return None

        # Strict zero-RSTR check on every dense footprint point (rstr_hits == 0!)
        for qx, qz in pts_full:
            if rstr.sample(qx, qz) is not None:
                return None

        y_off = 0.0
        deck_margin = None
        skirt_margin = None
        if sp["kind"] == "padded":
            # pad_top + yOffset >= max_dense_y + 0.045 m
            needed = (max_pad_y - dem_y) + 0.048 - sp["pad_top"]
            if needed > 0.0:
                y_off = round(needed, 3)
            deck_margin = (sp["pad_top"] + y_off) - (max_pad_y - dem_y)
            skirt_margin = (glb_skirts[asset] - y_off) - (dem_y - min_pad_y)
            if deck_margin < 0.045 or skirt_margin <= 0.25:
                return None
        else:
            # Aircraft & vehicles: keep strictly grounded on ultra-flat parcels (slope_span <= 0.20 m)
            # Small seat y_off so lowest wheel/skid never sinks into minor micro-undulation
            y_off = round(max(0.0, (max_pad_y - dem_y) - 0.02), 3)

        rec: dict[str, Any] = {
            "kit": "props/sion_airfield_aviation",
            "asset": asset,
            "x": round(x, 3),
            "z": round(z, 3),
            "yOffset": y_off,
            "yawDeg": round(yaw_deg % 360.0, 2),
            "scale": 1.0,
            "alignToSlope": False,
            "cullDistM": sp["cull"],
            "shadow": True,
            "grounding": "terrain",
            "demY": round(dem_y, 3),
            "maxDemDyM": round(slope_span, 3),
            "zone": zone,
        }
        if deck_margin is not None:
            rec["deckMarginM"] = round(deck_margin, 3)
            rec["skirtMarginM"] = round(skirt_margin, 3)
        return rec

    def _zone_for(x: float, z: float) -> str:
        if x < -1180 and z >= 820:
            return "lsgs_west_apron"
        if x < -980 and z < 650:
            return "route_aeroport_north"
        if z >= 820:
            return "air_glaciers_south_ramp"
        if x >= -780:
            return "chateauneuf_hangar_east"
        return "ronquoz_aviation_belt"

    # Build a rich shuffled candidate grid in southwest Sion (x in [-1490, -560], z in [210, 1460])
    rng = random.Random(20261221)
    targets = {
        "air_glaciers_rescue_heli": 11,
        "swiss_alpine_turboprop": 10,
        "airfield_jet_fuel_bowser": 9,
        "alpine_glider_trailer_stand": 11,
        "lsgs_atc_radar_windsock": 10,
        "lsgs_apron_floodlight_sign": 14,
    }  # Total target: 65 (in 55..75 range!)

    # Place largest aircraft first, then trailers/bowsers, then masts/signs flanking aprons
    order = [
        "swiss_alpine_turboprop",
        "air_glaciers_rescue_heli",
        "alpine_glider_trailer_stand",
        "airfield_jet_fuel_bowser",
        "lsgs_atc_radar_windsock",
        "lsgs_apron_floodlight_sign",
    ]

    # Pre-collect flat open anchor points
    grid_pts: list[tuple[float, float]] = []
    for gx in range(-1480, -560, 14):
        for gz in range(210, 1460, 14):
            jx = gx + rng.uniform(-4.5, 4.5)
            jz = gz + rng.uniform(-4.5, 4.5)
            if math.hypot(jx, jz) > 1520.0:
                continue
            grid_pts.append((jx, jz))
    rng.shuffle(grid_pts)

    counts: Counter[str] = Counter()
    for asset in order:
        want = targets[asset]
        for x, z in grid_pts:
            if counts[asset] >= want:
                break
            zone = _zone_for(x, z)
            yaw = rng.choice((12.0, 28.0, 102.0, 195.0, 282.0, 342.0)) + rng.uniform(-12.0, 12.0)
            # Bias aircraft slightly toward the prime SW airfield apron quadrants
            if asset in ("air_glaciers_rescue_heli", "swiss_alpine_turboprop") and x > -760 and z < 650:
                if counts[asset] < want - 2:
                    continue
            rec = try_eval_candidate(asset, x, z, yaw, zone)
            if rec is not None:
                placed.append(rec)
                placed_bounds.append((x, z, PROP_SPECS[asset]["pair_rad"], asset))
                counts[asset] += 1

    if len(placed) < 55:
        raise RuntimeError(f"Only placed {len(placed)} instances (expected 55..75)!")

    # Compute summary telemetry
    y_offs = [p["yOffset"] for p in placed]
    padded = [p for p in placed if "deckMarginM" in p]
    worst_deck = min(p["deckMarginM"] for p in padded) if padded else None
    worst_skirt = min(p["skirtMarginM"] for p in padded) if padded else None
    max_dy = max(p["maxDemDyM"] for p in placed)
    min_bldg_ac = min(
        min_bldg_dist(p["x"], p["z"], 2)
        for p in placed
        if PROP_SPECS[p["asset"]]["kind"] == "aircraft"
    )
    min_bldg_sup = min(
        min_bldg_dist(p["x"], p["z"], 2)
        for p in placed
        if PROP_SPECS[p["asset"]]["kind"] != "aircraft"
    )
    min_tree = min(min_tree_dist(p["x"], p["z"]) for p in placed)
    min_ex = min(min_existing_dist(p["x"], p["z"]) for p in placed)
    min_cut = min(min_graded_cut_dist(p["x"], p["z"]) for p in placed)
    zone_counts = Counter(p["zone"] for p in placed)

    doc = {
        "version": 1,
        "zone": "sion_airfield_aviation",
        "notes": (
            "Wave 13-A: Aéroport de Sion (LSGS) / Air-Glaciers Alpine Aviation Apron & Southwest Corridor. "
            "Verified with exact SionMapLoader.SampleBaseDemBilinear (zigzag un-mapped heightmap_05m.u16z), "
            "dense 0.5 m interior DEM grid, zero RSTR hits, wide aircraft building clearances, and zero prior-manifest overlap."
        ),
        "total_bytes": total_bytes,
        "count": len(placed),
        "y_offset_range": [round(min(y_offs), 3), round(max(y_offs), 3)],
        "worst_dense_deck_margin_m": round(worst_deck, 3) if worst_deck is not None else None,
        "worst_skirt_margin_m": round(worst_skirt, 3) if worst_skirt is not None else None,
        "max_dense_dem_dy_m": round(max_dy, 3),
        "min_bldg_dist_aircraft_m": round(min_bldg_ac, 2),
        "min_bldg_dist_support_m": round(min_bldg_sup, 2),
        "min_tree_dist_m": round(min_tree, 2),
        "min_existing_prop_dist_m": round(min_ex, 2),
        "min_graded_cut_dist_m": round(min_cut, 2),
        "water_hits": 0,
        "road_rstr_dense_hits": 0,
        "asset_counts": dict(sorted(counts.items())),
        "zone_counts": dict(sorted(zone_counts.items())),
        "placements": placed,
    }
    out_json = out_dir / "placements.json"
    out_json.write_text(json.dumps(doc, indent=2) + "\n", encoding="utf-8")
    print(f"[W13-A PLACE] Wrote {len(placed)} placements to {out_json}")
    print(f"  asset_counts: {dict(sorted(counts.items()))}")
    print(f"  zone_counts:  {dict(sorted(zone_counts.items()))}")
    print(
        f"  max_dy={max_dy:.3f}m | worst_deck={worst_deck} | worst_skirt={worst_skirt} | "
        f"bldg_ac={min_bldg_ac:.2f}m | bldg_sup={min_bldg_sup:.2f}m | "
        f"tree={min_tree:.2f}m | exist={min_ex:.2f}m | cut={min_cut:.2f}m | rstr=0 | water=0"
    )


def main() -> None:
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else sys.argv[1:]
    parser = argparse.ArgumentParser(description="Build & place Aéroport de Sion (LSGS) aviation pack")
    parser.add_argument("--out-dir", type=pathlib.Path, default=DEFAULT_OUT_DIR)
    parser.add_argument("--preview-dir", type=pathlib.Path, default=None)
    parser.add_argument("--place-only", action="store_true")
    parser.add_argument("--only", type=str, default=None, help="Comma-separated subset of PROP_NAMES to rebuild")
    args = parser.parse_args(argv)
    only_set = {s.strip() for s in args.only.split(",") if s.strip()} if args.only else None

    if args.place_only:
        _place_in_venv(args.out_dir, args.preview_dir)
    else:
        _build_in_blender(args.out_dir, args.preview_dir, only=only_set)


if __name__ == "__main__":
    main()
