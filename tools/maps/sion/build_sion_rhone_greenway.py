#!/usr/bin/env python3
"""Blender 5.3.1 generator & grounded placement builder for Sion Rhone River Greenway,
Domaine des Iles & Borgne Confluence Recreation (`sion_rhone_greenway`).

Outputs (strictly inside owned paths):
  - assets/kits/sion/props/sion_rhone_greenway/suissemobile_cycling_kiosk.glb
  - assets/kits/sion/props/sion_rhone_greenway/rhone_timber_overlook_deck.glb
  - assets/kits/sion/props/sion_rhone_greenway/alpine_calisthenics_workout_rig.glb
  - assets/kits/sion/props/sion_rhone_greenway/valais_riverside_grill_shelter.glb
  - assets/kits/sion/props/sion_rhone_greenway/ofev_hydrology_gauge_cabin.glb
  - assets/kits/sion/props/sion_rhone_greenway/willow_boardwalk_lounger_bay.glb
  - assets/kits/sion/props/sion_rhone_greenway/placements.json

Hard Contracts:
  - Uncompressed GLB v2 only (NO Draco, NO meshopt, NO KTX2, doubleSided=false, zero *_lod1.glb).
  - Embedded JPEG textures only (except untextured translucent "window_glass" with alphaMode: "BLEND").
  - Total GLB footprint strictly <= 1.25 MiB (1,310,720 bytes).
  - Single-sided outward graphic quads: NO recalc_face_normals(); explicit CCW winding;
    non-mirrored readable UVs on both front and back faces; dot > 0.99.
  - Auto-loaded by SionCuratedPropsRenderer (zero C# edits).
  - Dense 0.5 m interior grounding matching SionMapLoader.SampleBaseDemBilinear (with zigzag decode):
      pad_top + yOffset >= max_dense_y + 0.045 m, worst_skirt_margin > 0.30 m.
  - Dense 0.5 m interior checks across actual rotated GLB XZ bounds:
      * RSTR hits == 0 (grounding="terrain" on open riverside meadows/levee aprons)
      * Full 3x3 tile neighborhood RCGA building triangles: min_bldg >= 4.0 m
      * Tracks & crossings: >= 8.0 m
      * Trees: >= 4.0 m
      * Water alpha: water_hits == 0 with >= 4.0 m margin from water
      * All prior curated manifests: min_exist_dist >= 5.0 m across ALL dense interior points.

Usage:
  1) Build GLBs + beauty renders (Blender 5.3.1):
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" ^
       --background --factory-startup --python tools/maps/sion/build_sion_rhone_greenway.py -- ^
       --preview-dir <scratch/artist-w15a>

  2) Place & audit placements.json (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_sion_rhone_greenway.py --place-only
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
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "sion_rhone_greenway"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.25 * 1024 * 1024)  # 1,310,720 bytes hard ceiling

PROP_NAMES = [
    "suissemobile_cycling_kiosk",
    "rhone_timber_overlook_deck",
    "alpine_calisthenics_workout_rig",
    "valais_riverside_grill_shelter",
    "ofev_hydrology_gauge_cabin",
    "willow_boardwalk_lounger_bay",
]

# Top pad heights above local Y=0 (skirt depth enforced directly in geometry & audited from GLB)
PROP_SPECS: dict[str, dict[str, float]] = {
    "suissemobile_cycling_kiosk":      {"pad_top": 0.14, "skirt": 1.00, "cull": 600.0},
    "rhone_timber_overlook_deck":      {"pad_top": 0.24, "skirt": 1.40, "cull": 720.0},
    "alpine_calisthenics_workout_rig": {"pad_top": 0.14, "skirt": 1.00, "cull": 640.0},
    "valais_riverside_grill_shelter":  {"pad_top": 0.16, "skirt": 1.00, "cull": 680.0},
    "ofev_hydrology_gauge_cabin":      {"pad_top": 0.22, "skirt": 1.20, "cull": 720.0},
    "willow_boardwalk_lounger_bay":    {"pad_top": 0.16, "skirt": 1.00, "cull": 620.0},
}

# Clean 5x7 bitmap font with French accents for authentic Valais signage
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
    "V": ("#...#", "#...#", "#...#", "#...#", "#...#", ".#.#.", "..#.."),
    "W": ("#...#", "#...#", "#...#", "#.#.#", "#.#.#", "##.##", "#...#"),
    "X": ("#...#", "#...#", ".#.#.", "..#..", ".#.#.", "#...#", "#...#"),
    "Y": ("#...#", "#...#", ".#.#.", "..#..", "..#..", "..#..", "..#.."),
    "0": (".###.", "#..##", "#.#.#", "#.#.#", "##..#", "#...#", ".###."),
    "1": ("..#..", ".##..", "..#..", "..#..", "..#..", "..#..", ".###."),
    "2": (".###.", "#...#", "....#", "..##.", ".#...", "#....", "#####"),
    "3": ("####.", "....#", "....#", ".###.", "....#", "....#", "####."),
    "4": ("...#.", "..##.", ".#.#.", "#..#.", "#####", "...#.", "...#."),
    "5": ("#####", "#....", "####.", "....#", "....#", "#...#", ".###."),
    "6": (".###.", "#....", "####.", "#...#", "#...#", "#...#", ".###."),
    "7": ("#####", "....#", "...#.", "..#..", ".#...", ".#...", ".#..."),
    "8": (".###.", "#...#", "#...#", ".###.", "#...#", "#...#", ".###."),
    "9": (".###.", "#...#", "#...#", ".####", "....#", "....#", ".###."),
    "-": (".....", ".....", ".....", ".###.", ".....", ".....", "....."),
    "/": ("....#", "...#.", "...#.", "..#..", ".#...", ".#...", "#...."),
    "·": (".....", ".....", ".....", "..#..", ".....", ".....", "....."),
    ".": (".....", ".....", ".....", ".....", ".....", ".##..", ".##.."),
    " ": (".....", ".....", ".....", ".....", ".....", ".....", "....."),
    "Ô": ("..#..", ".#.#.", ".....", ".###.", "#...#", "#...#", ".###."),
    "É": ("...#.", "..#..", "#####", "#....", "####.", "#....", "#####"),
    "È": (".#...", "..#..", "#####", "#....", "####.", "#....", "#####"),
    "Î": ("..#..", ".#.#.", ".###.", "..#..", "..#..", "..#..", ".###."),
}


# ---------------------------------------------------------------------------
# Pure-Python PNG writer, bitmap text, and strict GLB v2 auditor
# ---------------------------------------------------------------------------

def write_png_u8(path: pathlib.Path, rgb: Any) -> None:
    h, w, c = rgb.shape
    assert c == 3
    raw = b"".join(b"\x00" + rgb[y].tobytes() for y in range(h))

    def chunk(tag: bytes, data: bytes) -> bytes:
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

    ihdr = struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0)
    path.write_bytes(b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) + chunk(b"IDAT", zlib.compress(raw, 6)) + chunk(b"IEND", b""))


def _text_width(text: str, scale: int, gap: int = 1) -> int:
    if not text:
        return 0
    return len(text) * (5 + gap) * scale - gap * scale


def _draw_text(img: Any, text: str, x0: int, y0: int, scale: int, color: tuple[int, int, int], gap: int = 1) -> None:
    h, w, _ = img.shape
    x = x0
    for ch in text.upper():
        pat = FONT_5X7.get(ch, FONT_5X7[" "])
        for ry, row in enumerate(pat):
            for rx, px in enumerate(row):
                if px == "#":
                    yy0 = max(0, y0 + ry * scale)
                    yy1 = min(h, y0 + (ry + 1) * scale)
                    xx0 = max(0, x + rx * scale)
                    xx1 = min(w, x + (rx + 1) * scale)
                    if yy1 > yy0 and xx1 > xx0:
                        img[yy0:yy1, xx0:xx1] = color
        x += (5 + gap) * scale


def audit_glb(glb_path: pathlib.Path, require_window_glass: bool = False) -> dict[str, Any]:
    data = glb_path.read_bytes()
    if len(data) < 20:
        raise RuntimeError(f"{glb_path.name}: too small")
    magic, version, total_len = struct.unpack_from("<4sII", data, 0)
    if magic != b"glTF" or version != 2 or total_len != len(data):
        raise RuntimeError(f"{glb_path.name}: invalid GLB v2 header")
    json_len, json_type = struct.unpack_from("<II", data, 12)
    if json_type != 0x4E4F534A:
        raise RuntimeError(f"{glb_path.name}: first chunk not JSON")
    gltf = json.loads(data[20:20 + json_len].decode("utf-8"))

    # Hard extension ban: no Draco, meshopt, KTX2
    for ext in gltf.get("extensionsUsed", []) + gltf.get("extensionsRequired", []):
        low = ext.lower()
        if any(bad in low for bad in ("draco", "meshopt", "basisu", "ktx")):
            raise RuntimeError(f"{glb_path.name}: forbidden extension {ext}")

    # Material contracts
    mats = gltf.get("materials", [])
    found_wg = False
    for m in mats:
        mname = m.get("name", "")
        if m.get("doubleSided", False):
            raise RuntimeError(f"{glb_path.name}: material {mname!r} has doubleSided=true")
        if mname == "window_glass":
            found_wg = True
            if m.get("alphaMode") != "BLEND":
                raise RuntimeError(f"{glb_path.name}: window_glass alphaMode must be BLEND, got {m.get('alphaMode')}")
            pbr = m.get("pbrMetallicRoughness", {})
            if "baseColorTexture" in pbr or "normalTexture" in m or "metallicRoughnessTexture" in pbr:
                raise RuntimeError(f"{glb_path.name}: window_glass must be untextured!")
    if require_window_glass and not found_wg:
        raise RuntimeError(f"{glb_path.name}: missing required untextured BLEND 'window_glass' material")

    # Image contracts: JPEG only
    mimes = Counter()
    for img in gltf.get("images", []):
        mt = img.get("mimeType", "")
        mimes[mt] += 1
        if mt != "image/jpeg":
            raise RuntimeError(f"{glb_path.name}: non-JPEG embedded image {mt!r}")

    # Count tris
    acc = gltf.get("accessors", [])
    tri_count = 0
    for mesh in gltf.get("meshes", []):
        for prim in mesh.get("primitives", []):
            if "indices" in prim:
                tri_count += acc[prim["indices"]]["count"] // 3
            else:
                tri_count += acc[prim["attributes"]["POSITION"]]["count"] // 3

    return {
        "name": glb_path.stem,
        "bytes": len(data),
        "tris": tri_count,
        "materials": len(mats),
        "images": len(gltf.get("images", [])),
        "mimes": dict(mimes),
        "has_window_glass": found_wg,
    }


def read_glb_bounds(glb_path: pathlib.Path) -> tuple[float, float, float, float, float, float]:
    """Return exact (xmin, xmax, ymin, ymax, zmin, zmax) in glTF space from POSITION accessors."""
    data = glb_path.read_bytes()
    json_len, _ = struct.unpack_from("<II", data, 12)
    gltf = json.loads(data[20:20 + json_len].decode("utf-8"))
    acc = gltf["accessors"]
    xmin = ymin = zmin = float("inf")
    xmax = ymax = zmax = float("-inf")
    for mesh in gltf.get("meshes", []):
        for prim in mesh.get("primitives", []):
            pi = prim.get("attributes", {}).get("POSITION")
            if pi is None:
                continue
            a = acc[pi]
            mn, mx = a["min"], a["max"]
            xmin, ymin, zmin = min(xmin, mn[0]), min(ymin, mn[1]), min(zmin, mn[2])
            xmax, ymax, zmax = max(xmax, mx[0]), max(ymax, mx[1]), max(zmax, mx[2])
    return (xmin, xmax, ymin, ymax, zmin, zmax)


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

        def make_stone(seed: int, base_rgb, mortar_rgb, n_rows: int = 7, q_a: int = 70, q_n: int = 62):
            rng = np.random.default_rng(seed)
            yy = np.arange(res, dtype=np.float32)[:, None] / res
            xx = np.arange(res, dtype=np.float32)[None, :] / res
            h = np.zeros((res, res), dtype=np.float32)
            tone = np.zeros((res, res), dtype=np.float32)
            mortar = np.zeros((res, res), dtype=np.float32)
            for r in range(n_rows):
                r0, r1 = r / n_rows, (r + 1) / n_rows
                m = ((yy >= r0) & (yy < r1))[:, 0]
                n_st = int(rng.integers(3, 6))
                px = (xx + (r % 2) * 0.41 + float(rng.uniform(-0.09, 0.09))) % 1.0 * n_st
                sid = np.floor(px).astype(np.int32) % n_st
                u = px - np.floor(px)
                v = (yy - r0) / (r1 - r0)
                edge = np.minimum(np.clip(np.minimum(u, 1.0 - u) / 0.06, 0.0, 1.0),
                                  np.clip(np.minimum(v, 1.0 - v) / 0.09, 0.0, 1.0))
                t_lut = rng.uniform(0.84, 1.14, n_st).astype(np.float32)
                tone[m] = t_lut[sid]
                h[m] = (0.30 + 0.70 * edge)[m]
                mortar[m] = (1.0 - edge)[m]
            grain = _tileable_fbm(res, [(8, 0.35), (24, 0.35), (64, 0.30)], seed + 13)
            h = np.clip(h * 0.78 + grain * 0.22, 0.0, 1.0)
            alb = np.zeros((res, res, 3), dtype=np.float32)
            for c in range(3):
                stone_c = base_rgb[c] * tone * (0.86 + 0.28 * grain)
                alb[..., c] = stone_c * (1.0 - mortar * 0.74) + mortar_rgb[c] * (mortar * 0.74)
            return np.clip(alb * 255.0, 0, 255).astype(np.uint8), _height_to_normal(h, 4.2), q_a, q_n

        # 1) Weathered Alpine Larch planks (decks, shelter, loungers, cabin cladding)
        yy = np.arange(res, dtype=np.float32)[:, None] / res
        xx = np.arange(res, dtype=np.float32)[None, :] / res
        n_planks = 8
        py = yy * n_planks
        pid = np.floor(py).astype(np.int32)
        pv = py - pid
        seam = np.clip(np.minimum(pv, 1.0 - pv) / 0.065, 0.0, 1.0)
        rng = np.random.default_rng(1501)
        p_tone = rng.uniform(0.82, 1.14, n_planks).astype(np.float32)[pid[:, 0]][:, None]
        gu = _tileable_fbm(res, [(4, 0.30), (16, 0.40), (64, 0.30)], 1502)
        streak = 0.5 + 0.5 * np.sin((yy * 46.0 + gu * 4.5) * math.pi)
        wval = p_tone * (0.74 + 0.26 * streak) * (0.40 + 0.60 * seam)
        alb_larch = np.stack([0.56 * wval, 0.39 * wval, 0.23 * wval], axis=-1)
        out["larch"] = {
            "albedo": _save_jpeg(tex_dir, "larch_alb", np.clip(alb_larch * 255.0, 0, 255).astype(np.uint8), 70),
            "normal": _save_jpeg(tex_dir, "larch_nrm", _height_to_normal(0.65 * seam + 0.35 * streak, 3.8), 60),
        }

        # 2) Valais river-stone / rubble masonry (firepit, crib skirt, flagstone pad)
        alb_st, nrm_st, qa, qn = make_stone(1503, (0.50, 0.48, 0.44), (0.28, 0.27, 0.25), n_rows=7, q_a=70, q_n=60)
        out["stone_rubble"] = {
            "albedo": _save_jpeg(tex_dir, "stone_rubble_alb", alb_st, qa),
            "normal": _save_jpeg(tex_dir, "stone_rubble_nrm", nrm_st, qn),
        }

        # 3) Galvanized / brushed concrete pad & river-gravel apron
        gn = _tileable_fbm(res, [(8, 0.35), (24, 0.35), (64, 0.30)], 1504)
        alb_conc = np.stack([0.54 + 0.14 * (gn - 0.5), 0.54 + 0.13 * (gn - 0.5), 0.51 + 0.12 * (gn - 0.5)], axis=-1)
        out["concrete"] = {
            "albedo": _save_jpeg(tex_dir, "concrete_alb", np.clip(alb_conc * 255.0, 0, 255).astype(np.uint8), 68),
            "normal": _save_jpeg(tex_dir, "concrete_nrm", _height_to_normal(gn, 3.0), 58),
        }

        # 4) Woodchip safety pit surface (Vita Parcours)
        wc1 = _tileable_fbm(res, [(12, 0.35), (32, 0.40), (64, 0.25)], 1505)
        wc2 = _tileable_fbm(res, [(18, 0.45), (48, 0.55)], 1506)
        alb_chip = np.stack([
            0.39 + 0.18 * (wc1 - 0.5) + 0.08 * (wc2 - 0.5),
            0.27 + 0.14 * (wc1 - 0.5) + 0.06 * (wc2 - 0.5),
            0.15 + 0.09 * (wc1 - 0.5) + 0.03 * (wc2 - 0.5),
        ], axis=-1)
        out["woodchip"] = {
            "albedo": _save_jpeg(tex_dir, "woodchip_alb", np.clip(alb_chip * 255.0, 0, 255).astype(np.uint8), 66),
        }

        # 5) Standing-seam galvanized zinc roof
        sx = xx * 12.0
        su = sx - np.floor(sx)
        rib = np.exp(-((np.minimum(su, 1.0 - su)) / 0.06) ** 2)
        pat = _tileable_fbm(res, [(6, 0.45), (18, 0.35), (48, 0.20)], 1507)
        alb_galv = np.stack([
            0.52 + 0.10 * pat - 0.06 * rib,
            0.55 + 0.10 * pat - 0.06 * rib,
            0.57 + 0.11 * pat - 0.06 * rib,
        ], axis=-1)
        out["galv_seam"] = {
            "albedo": _save_jpeg(tex_dir, "galv_seam_alb", np.clip(alb_galv * 255.0, 0, 255).astype(np.uint8), 66),
            "normal": _save_jpeg(tex_dir, "galv_seam_nrm", _height_to_normal(0.75 * rib + 0.25 * pat, 4.0), 58),
        }

        # 6) Solar panel cells (OFEV cabin roof)
        gx = (xx * 6.0) % 1.0
        gy = (yy * 10.0) % 1.0
        grid_line = np.where((gx < 0.05) | (gy < 0.05), 1.0, 0.0)
        alb_sol = np.stack([
            0.05 + 0.72 * grid_line,
            0.10 + 0.70 * grid_line,
            0.26 + 0.56 * grid_line,
        ], axis=-1)
        out["solar"] = {
            "albedo": _save_jpeg(tex_dir, "solar_alb", np.clip(alb_sol * 255.0, 0, 255).astype(np.uint8), 70),
        }

        # 7) SIGN 1: Iconic Swiss red SuisseMobile "1 · ROUTE DU RHÔNE · SION" (512x192)
        sr = np.zeros((192, 512, 3), dtype=np.uint8)
        sr[:, :] = (204, 24, 28)  # authentic SuisseMobile cycling red
        sr[8:14, 8:504] = (248, 248, 246)
        sr[178:184, 8:504] = (248, 248, 246)
        sr[8:184, 8:14] = (248, 248, 246)
        sr[8:184, 498:504] = (248, 248, 246)
        # Left white square route badge "1"
        sr[28:164, 28:148] = (248, 248, 246)
        sr[36:156, 36:140] = (204, 24, 28)
        tw1 = _text_width("1", 12, 1)
        _draw_text(sr, "1", 36 + (104 - tw1) // 2, 54, 12, (250, 250, 250), gap=1)
        # Route title on right
        _draw_text(sr, "ROUTE DU", 172, 34, 5, (250, 250, 248), gap=1)
        _draw_text(sr, "RHÔNE · SION", 172, 86, 4, (250, 246, 232), gap=1)
        sr[128:134, 172:478] = (248, 248, 246)
        _draw_text(sr, "SUISSEMOBILE", 172, 144, 3, (255, 224, 220), gap=1)
        out["sign_suissemobile"] = {
            "albedo": _save_jpeg(tex_dir, "sign_suissemobile", sr, 84),
        }

        # 8) SIGN 2: Cycling kiosk map panel (384x256)
        mp = np.zeros((256, 384, 3), dtype=np.uint8)
        mp[:, :] = (236, 238, 230)  # warm Swiss topographic map base
        # Header red band
        mp[0:42, :] = (196, 26, 30)
        twm = _text_width("ROUTE 1 · SION", 3, 1)
        _draw_text(mp, "ROUTE 1 · SION", (384 - twm) // 2, 10, 3, (250, 250, 248), gap=1)
        # Stylised Rhone river ribbon & Borgne tributary
        for ix in range(18, 366):
            ry = int(146 + 26 * math.sin((ix - 40) / 85.0))
            mp[max(46, ry - 9):min(242, ry + 9), ix] = (72, 152, 206)
            # Red cycleway track beside river
            ty = ry - 15
            mp[max(46, ty - 2):min(242, ty + 2), ix] = (204, 26, 30)
        for iy in range(160, 244):
            bx = int(235 + (iy - 160) * 0.65)
            if 10 <= bx < 374:
                mp[iy, bx - 4:bx + 4] = (92, 168, 214)
        # Waypoint dots
        for wx, wy in ((82, 120), (192, 156), (305, 118)):
            mp[wy - 7:wy + 7, wx - 7:wx + 7] = (204, 24, 28)
            mp[wy - 3:wy + 3, wx - 3:wx + 3] = (250, 250, 248)
        _draw_text(mp, "LES ÎLES", 38, 206, 2, (36, 48, 42), gap=1)
        _draw_text(mp, "BORGNE", 262, 206, 2, (36, 48, 42), gap=1)
        mp[42:256, 0:6] = (64, 68, 72)
        mp[42:256, 378:384] = (64, 68, 72)
        mp[250:256, :] = (64, 68, 72)
        out["sign_cycle_map"] = {
            "albedo": _save_jpeg(tex_dir, "sign_cycle_map", mp, 82),
        }

        # 9) SIGN 3: Vita Parcours green/white exercise sign (384x256)
        vp = np.zeros((256, 384, 3), dtype=np.uint8)
        vp[:, :] = (242, 246, 240)
        vp[0:58, :] = (24, 112, 62)  # Zurich/Vita Parcours forest green
        vp[6:250, 6:12] = (24, 112, 62)
        vp[6:250, 372:378] = (24, 112, 62)
        vp[244:250, 6:378] = (24, 112, 62)
        twv = _text_width("VITA PARCOURS", 4, 1)
        _draw_text(vp, "VITA PARCOURS", (384 - twv) // 2, 16, 4, (250, 252, 248), gap=1)
        _draw_text(vp, "SION · RHÔNE", 104, 78, 3, (24, 102, 54), gap=1)
        # Exercise bars graphic
        vp[126:212, 48:58] = (32, 38, 36)
        vp[126:212, 146:156] = (32, 38, 36)
        vp[132:140, 44:160] = (204, 38, 34)
        _draw_text(vp, "POSTE 04", 184, 132, 3, (36, 44, 38), gap=1)
        _draw_text(vp, "TRACTION / DIP", 184, 168, 2, (58, 72, 62), gap=1)
        _draw_text(vp, "3 X 10 REP.", 184, 194, 2, (24, 112, 62), gap=1)
        out["sign_vita"] = {
            "albedo": _save_jpeg(tex_dir, "sign_vita", vp, 84),
        }

        # 10) SIGN 4: OFEV / BAFU Federal Hydrology plate (448x160)
        of = np.zeros((160, 448, 3), dtype=np.uint8)
        of[:, :] = (244, 245, 242)
        of[6:154, 6:12] = (46, 52, 58)
        of[6:154, 436:442] = (46, 52, 58)
        of[6:12, 6:442] = (46, 52, 58)
        of[148:154, 6:442] = (46, 52, 58)
        # Swiss Confederation red crest block + white cross
        of[22:138, 24:128] = (206, 22, 26)
        of[68:92, 42:110] = (250, 250, 250)
        of[44:116, 64:88] = (250, 250, 250)
        _draw_text(of, "OFEV / BAFU", 148, 28, 4, (28, 34, 40), gap=1)
        of[68:73, 148:418] = (206, 22, 26)
        _draw_text(of, "RHÔNE · SION", 148, 86, 4, (28, 34, 40), gap=1)
        _draw_text(of, "STATION 2011", 148, 124, 2, (82, 88, 94), gap=1)
        out["sign_ofev"] = {
            "albedo": _save_jpeg(tex_dir, "sign_ofev", of, 84),
        }

        # 11) SIGN 5: Birdwatching overlook plaque (320x128)
        bp = np.zeros((128, 320, 3), dtype=np.uint8)
        bp[:, :] = (66, 48, 28)  # weathered bronze-brown
        bp[6:122, 6:10] = (202, 168, 96)
        bp[6:122, 310:314] = (202, 168, 96)
        bp[6:10, 6:314] = (202, 168, 96)
        bp[118:122, 6:314] = (202, 168, 96)
        twb1 = _text_width("RHÔNE", 4, 1)
        _draw_text(bp, "RHÔNE", (320 - twb1) // 2, 22, 4, (242, 224, 172), gap=1)
        twb2 = _text_width("BELVÉDÈRE · 485M", 2, 1)
        _draw_text(bp, "BELVÉDÈRE · 485M", (320 - twb2) // 2, 74, 2, (226, 208, 158), gap=1)
        out["sign_overlook"] = {
            "albedo": _save_jpeg(tex_dir, "sign_overlook", bp, 80),
        }

        return out

    def _make_pbr_mat(name: str, tex_pair: dict[str, pathlib.Path] | None = None,
                      base_col=(0.5, 0.5, 0.5, 1.0), roughness=0.75, metallic=0.0,
                      alpha=1.0, emission=None, emission_strength=0.0):
        mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        nt = mat.node_tree
        nt.nodes.clear()
        out = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        bsdf.inputs["Roughness"].default_value = roughness
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Alpha"].default_value = alpha
        if alpha < 0.999:
            # Blender 5.3 glTF exporter writes alphaMode: BLEND when surface render method is BLENDED
            mat.surface_render_method = "BLENDED"
        if emission is not None and emission_strength > 0.0:
            bsdf.inputs["Emission Color"].default_value = emission
            bsdf.inputs["Emission Strength"].default_value = emission_strength
        nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])

        if tex_pair is not None and "albedo" in tex_pair:
            img_a = bpy.data.images.load(str(tex_pair["albedo"]), check_existing=False)
            img_a.colorspace_settings.name = "sRGB"
            img_a.pack()
            tex_a = nt.nodes.new("ShaderNodeTexImage")
            tex_a.image = img_a
            nt.links.new(tex_a.outputs["Color"], bsdf.inputs["Base Color"])
        else:
            bsdf.inputs["Base Color"].default_value = base_col

        if tex_pair is not None and "normal" in tex_pair:
            img_n = bpy.data.images.load(str(tex_pair["normal"]), check_existing=False)
            img_n.colorspace_settings.name = "Non-Color"
            img_n.pack()
            tex_n = nt.nodes.new("ShaderNodeTexImage")
            tex_n.image = img_n
            nmap = nt.nodes.new("ShaderNodeNormalMap")
            nmap.inputs["Strength"].default_value = 0.85
            nt.links.new(tex_n.outputs["Color"], nmap.inputs["Color"])
            nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])

        return mat

    def make_shared_mats(tex: dict[str, dict[str, pathlib.Path]]) -> dict[str, Any]:
        return {
            "larch": _make_pbr_mat("AlpineLarch", tex["larch"], roughness=0.78),
            "larch_dark": _make_pbr_mat("AlpineLarchDark", None, base_col=(0.24, 0.16, 0.10, 1.0), roughness=0.84),
            "stone_rubble": _make_pbr_mat("ValaisRiverStone", tex["stone_rubble"], roughness=0.86),
            "concrete": _make_pbr_mat("ConcretePad", tex["concrete"], roughness=0.88),
            "woodchip": _make_pbr_mat("WoodchipPit", tex["woodchip"], roughness=0.95),
            "galv_seam": _make_pbr_mat("GalvanizedSeam", tex["galv_seam"], roughness=0.44, metallic=0.78),
            "galv_steel": _make_pbr_mat("GalvanizedSteel", None, base_col=(0.64, 0.67, 0.70, 1.0), roughness=0.38, metallic=0.85),
            "dark_steel": _make_pbr_mat("DarkSteel", None, base_col=(0.06, 0.07, 0.08, 1.0), roughness=0.36, metallic=0.88),
            "swiss_red": _make_pbr_mat("SuisseMobileRed", None, base_col=(0.64, 0.025, 0.030, 1.0), roughness=0.32, metallic=0.10),
            "swiss_yellow": _make_pbr_mat("SwissPathYellow", None, base_col=(0.88, 0.72, 0.06, 1.0), roughness=0.58, metallic=0.0),
            "vita_green": _make_pbr_mat("VitaParcoursGreen", None, base_col=(0.025, 0.24, 0.09, 1.0), roughness=0.36, metallic=0.18),
            "stainless": _make_pbr_mat("StainlessSteel", None, base_col=(0.78, 0.80, 0.82, 1.0), roughness=0.20, metallic=0.96),
            "solar": _make_pbr_mat("SolarPanelCells", tex["solar"], roughness=0.16, metallic=0.35),
            "window_glass": _make_pbr_mat("window_glass", None, base_col=(0.42, 0.58, 0.68, 1.0), roughness=0.08, metallic=0.05, alpha=0.36),
            "beacon_red": _make_pbr_mat("TelemetryBeaconRed", None, base_col=(0.95, 0.08, 0.06, 1.0), roughness=0.22,
                                        emission=(1.0, 0.12, 0.08, 1.0), emission_strength=2.2),
            "ash_bed": _make_pbr_mat("FirepitAsh", None, base_col=(0.12, 0.11, 0.11, 1.0), roughness=0.96),
            "ember": _make_pbr_mat("FirepitEmber", None, base_col=(0.82, 0.22, 0.03, 1.0), roughness=0.72,
                                   emission=(1.0, 0.30, 0.05, 1.0), emission_strength=1.8),
            "firewood": _make_pbr_mat("FirewoodEnd", None, base_col=(0.46, 0.31, 0.17, 1.0), roughness=0.90),
            "boulder": _make_pbr_mat("RiverBoulder", None, base_col=(0.44, 0.43, 0.40, 1.0), roughness=0.90),
            "sign_suissemobile": _make_pbr_mat("SignSuisseMobile", tex["sign_suissemobile"], roughness=0.34),
            "sign_cycle_map": _make_pbr_mat("SignCycleMap", tex["sign_cycle_map"], roughness=0.40),
            "sign_vita": _make_pbr_mat("SignVitaParcours", tex["sign_vita"], roughness=0.38),
            "sign_ofev": _make_pbr_mat("SignOfevBafu", tex["sign_ofev"], roughness=0.36),
            "sign_overlook": _make_pbr_mat("SignOverlookPlaque", tex["sign_overlook"], roughness=0.44, metallic=0.62),
        }

    class MeshBuilder:
        def __init__(self, name: str, mats: dict[str, Any]):
            self.name = name
            self.mats = mats
            self.bm = bmesh.new()
            self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
            self.mat_order: list[str] = []
            self._mat_idx: dict[str, int] = {}
            self.quad_checks: list[tuple[Any, Any]] = []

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

        def add_box(self, center, size, rot_deg=(0, 0, 0), mat="concrete", uv_scale: float = 0.55):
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
                    rot_deg=(0, 0, 0), mat="galv_steel", uv_scale: float = 0.60):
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
                            mat="dark_steel", uv_scale: float = 0.65):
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

        def add_sphere(self, center, radius: float, segs: int = 10, rings: int = 6,
                       scale=(1.0, 1.0, 1.0), mat="boulder"):
            xf = Matrix.Translation(Vector(center)) @ Matrix.Diagonal((scale[0], scale[1], scale[2], 1.0))
            res = bmesh.ops.create_uvsphere(self.bm, u_segments=segs, v_segments=rings, radius=radius, matrix=xf)
            faces = list({f for v in res["verts"] for f in v.link_faces})
            mi = self._mid(mat)
            self.bm.normal_update()
            for f in faces:
                if f.is_valid:
                    f.material_index = mi
                    self._box_uv_face(f, uv_scale=0.6)

        def add_outward_quad(self, p00, p10, p11, p01, expected_normal, mat: str, flip_u: bool = False):
            """Single-sided outward graphic quad WITHOUT recalc_face_normals!"""
            vs = [self.bm.verts.new(Vector(p)) for p in (p00, p10, p11, p01)]
            f = self.bm.faces.new(vs)
            f.material_index = self._mid(mat)
            uvs = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
            if flip_u:
                uvs = [(1.0 - u, v) for (u, v) in uvs]
            for lp, uv in zip(f.loops, uvs):
                lp[self.uv_layer].uv = uv
            en = Vector(expected_normal).normalized()
            f.normal_update()
            dot = f.normal.dot(en)
            if dot < 0.99:
                raise RuntimeError(f"Quad winding error in {self.name}: normal {f.normal} vs {en} (dot={dot:.4f})")
            self.quad_checks.append((f, en))

        def finish(self):
            # Verify EVERY outward graphic quad (dot > 0.99 and non-mirrored UV tangent)
            self.bm.normal_update()
            for f, en in self.quad_checks:
                dot = f.normal.dot(en)
                if dot < 0.99:
                    raise RuntimeError(f"{self.name}: outward quad failed dot check ({dot:.4f})")
                # Check non-mirrored UV tangent: (p10-p00) x (p01-p00) aligned with normal when du>0, dv>0
                lps = list(f.loops)
                e1 = lps[1].vert.co - lps[0].vert.co
                e2 = lps[3].vert.co - lps[0].vert.co
                du1 = lps[1][self.uv_layer].uv.x - lps[0][self.uv_layer].uv.x
                dv2 = lps[3][self.uv_layer].uv.y - lps[0][self.uv_layer].uv.y
                # Signed area in UV space
                uv_det = du1 * dv2
                # Right-handedness check: (e1 x e2) . en > 0 -> CCW viewed from outside
                geom_sign = (e1.cross(e2)).dot(en)
                if geom_sign <= 0.0:
                    raise RuntimeError(f"{self.name}: quad is CW instead of CCW (geom_sign={geom_sign:.4f})")
                if uv_det == 0.0:
                    raise RuntimeError(f"{self.name}: degenerate UV on outward quad")
                # Verify left-to-right readability: du along viewer-right (world Z-up x normal) must be > 0
                world_up = Vector((0.0, 0.0, 1.0))
                if abs(en.z) < 0.95:
                    viewer_right = world_up.cross(en).normalized()
                    e1_dir = e1.normalized()
                    if e1_dir.dot(viewer_right) * du1 <= 0.0:
                        raise RuntimeError(
                            f"{self.name}: mirrored sign UV (e1.viewer_right={e1_dir.dot(viewer_right):.3f}, du1={du1:.3f})"
                        )
            mesh = bpy.data.meshes.new(self.name)
            self.bm.to_mesh(mesh)
            self.bm.free()
            for key in self.mat_order:
                mesh.materials.append(self.mats[key])
            obj = bpy.data.objects.new(self.name, mesh)
            bpy.context.scene.collection.objects.link(obj)
            return obj

    # -----------------------------------------------------------------------
    # 6 High-Craft Valais Riverside Recreation Props (Blender Z-up)
    # -----------------------------------------------------------------------

    def build_cycling_kiosk(mats):
        mb = MeshBuilder("suissemobile_cycling_kiosk", mats)
        # -1.00 m buried concrete skirt + pad_top = +0.14 m
        mb.add_box((0, 0, -0.50), (2.28, 1.48, 1.00), mat="concrete", uv_scale=0.55)
        mb.add_box((0, 0, 0.07), (2.40, 1.60, 0.14), mat="concrete", uv_scale=0.60)
        # Subtle stone border curb + Swiss yellow shared-path lane stripe (matching rhone_promenade_way.jpg)
        mb.add_box((0, 0.74, 0.155), (2.40, 0.12, 0.03), mat="stone_rubble", uv_scale=0.8)
        mb.add_box((0, -0.74, 0.155), (2.40, 0.12, 0.03), mat="stone_rubble", uv_scale=0.8)
        mb.add_box((0, -0.56, 0.143), (2.28, 0.09, 0.008), mat="swiss_yellow")
        # Compact galvanized Swiss greenway litter bin on far-right corner
        mb.add_cyl((1.02, 0.44, 0.48), 0.035, 0.035, 0.68, segs=8, mat="dark_steel")
        mb.add_cyl((1.02, 0.44, 0.68), 0.14, 0.15, 0.44, segs=10, mat="galv_steel")
        mb.add_cyl((1.02, 0.44, 0.94), 0.16, 0.12, 0.08, segs=10, mat="dark_steel")

        # Left: Iconic Swiss red SuisseMobile wayfinding & map totem
        mb.add_box((-0.55, 0.08, 0.20), (0.34, 0.28, 0.12), mat="dark_steel")
        mb.add_box((-0.55, 0.08, 1.38), (0.14, 0.10, 2.36), mat="swiss_red")
        # Double-sided red route sign blade mounted cleanly in front of post so badge "1" is 100% unobstructed
        mb.add_box((-0.05, -0.01, 2.18), (1.36, 0.06, 0.50), mat="dark_steel")
        # Front (-Y Blender -> +Z glTF): left-to-right is +X
        mb.add_outward_quad(
            (-0.71, -0.044, 1.95), (0.61, -0.044, 1.95), (0.61, -0.044, 2.41), (-0.71, -0.044, 2.41),
            (0, -1, 0), "sign_suissemobile",
        )
        # Back (+Y Blender -> -Z glTF): vertices already ordered left-to-right from -Z viewer
        mb.add_outward_quad(
            (0.61, 0.024, 1.95), (-0.71, 0.024, 1.95), (-0.71, 0.024, 2.41), (0.61, 0.024, 2.41),
            (0, 1, 0), "sign_suissemobile", flip_u=False,
        )
        # Map display lectern frame on front face of totem
        mb.add_box((-0.55, -0.18, 1.18), (0.76, 0.07, 0.52), rot_deg=(-22, 0, 0), mat="dark_steel")
        # Map panel outward quad tilted -22 deg about X (normal points toward -Y, +Z)
        n_map = Vector((0.0, -math.cos(math.radians(22)), math.sin(math.radians(22))))
        cx, cy, cz = -0.55, -0.218, 1.195
        hw, hh = 0.35, 0.23
        up = Vector((0.0, math.sin(math.radians(22)), math.cos(math.radians(22))))
        right = Vector((1.0, 0.0, 0.0))
        c = Vector((cx, cy, cz))
        mb.add_outward_quad(
            c - right * hw - up * hh,
            c + right * hw - up * hh,
            c + right * hw + up * hh,
            c - right * hw + up * hh,
            n_map, "sign_cycle_map",
        )
        # Bracing arm from post to lectern
        mb.add_box((-0.55, -0.06, 1.12), (0.10, 0.22, 0.08), mat="dark_steel")

        # Right: Galvanized steel bike-repair stand + air pump + tool cables
        mb.add_box((0.68, 0.0, 0.17), (0.36, 0.36, 0.06), mat="dark_steel")
        mb.add_cyl((0.68, 0.0, 0.88), 0.075, 0.075, 1.38, segs=12, mat="galv_steel")
        mb.add_cyl((0.68, 0.0, 1.59), 0.082, 0.082, 0.06, segs=12, mat="swiss_red")
        # Twin rubberized bike hanger arms projecting forward (-Y)
        for ax in (0.56, 0.80):
            mb.add_cyl_between((ax, 0.0, 1.44), (ax, -0.34, 1.44), 0.024, 0.024, segs=8, mat="dark_steel")
            mb.add_cyl((ax, -0.34, 1.44), 0.030, 0.030, 0.04, segs=8, mat="swiss_red")
        # Hanging tool tether cables
        for tx, tz in ((0.60, 0.96), (0.64, 0.82), (0.76, 0.92)):
            mb.add_cyl_between((tx, -0.06, 1.36), (tx, -0.10, tz), 0.008, 0.008, segs=6, mat="dark_steel")
            mb.add_box((tx, -0.10, tz - 0.05), (0.03, 0.02, 0.10), mat="stainless")
        # Heavy-duty floor air pump beside repair stand
        mb.add_box((0.28, 0.14, 0.17), (0.20, 0.16, 0.06), mat="dark_steel")
        mb.add_cyl((0.28, 0.14, 0.56), 0.042, 0.042, 0.74, segs=10, mat="swiss_red")
        mb.add_cyl((0.28, 0.14, 0.94), 0.022, 0.022, 0.14, segs=8, mat="stainless")
        mb.add_box((0.28, 0.14, 1.02), (0.26, 0.035, 0.035), mat="dark_steel")
        # Pressure gauge cylinder
        mb.add_cyl((0.28, 0.08, 0.82), 0.055, 0.055, 0.03, segs=10, rot_deg=(90, 0, 0), mat="stainless")
        return mb.finish()

    def build_timber_overlook_deck(mats):
        mb = MeshBuilder("rhone_timber_overlook_deck", mats)
        # -1.40 m buried stone-crib skirt for levee banks + chamfered stone floodwall collar
        mb.add_box((0, 0, -0.70), (4.42, 2.62, 1.40), mat="stone_rubble", uv_scale=0.42)
        mb.add_box((0, 0, -0.02), (4.54, 2.74, 0.12), mat="concrete", uv_scale=0.48)
        # Steel perimeter ledger frame
        mb.add_box((0, 0, 0.09), (4.60, 2.80, 0.18), mat="dark_steel")
        # Weathered larch planked deck surface (pad_top = +0.24 m)
        mb.add_box((0, 0, 0.21), (4.56, 2.76, 0.06), mat="larch", uv_scale=0.50)

        # Heavy corner & intermediate larch guardrail posts with dark-steel base shoes (front overlooking river is -Y)
        post_h = 1.08
        pz = 0.24 + post_h * 0.5
        for px in (-2.18, -0.74, 0.74, 2.18):
            mb.add_box((px, -1.28, 0.28), (0.16, 0.16, 0.08), mat="dark_steel")
            mb.add_box((px, -1.28, pz), (0.12, 0.12, post_h), mat="larch_dark")
        for py in (-0.42, 0.42, 1.28):
            mb.add_box((-2.18, py, 0.28), (0.16, 0.16, 0.08), mat="dark_steel")
            mb.add_box((2.18, py, 0.28), (0.16, 0.16, 0.08), mat="dark_steel")
            mb.add_box((-2.18, py, pz), (0.12, 0.12, post_h), mat="larch_dark")
            mb.add_box((2.18, py, pz), (0.12, 0.12, post_h), mat="larch_dark")

        # Wide larch top handrails
        mb.add_box((0, -1.28, 1.33), (4.54, 0.16, 0.06), mat="larch")
        mb.add_box((-2.18, 0.0, 1.33), (0.16, 2.72, 0.06), mat="larch")
        mb.add_box((2.18, 0.0, 1.33), (0.16, 2.72, 0.06), mat="larch")
        # Horizontal galvanized steel safety cables/bars
        for rz in (0.48, 0.74, 1.00):
            mb.add_cyl_between((-2.18, -1.28, rz), (2.18, -1.28, rz), 0.018, 0.018, segs=6, mat="galv_steel")
            mb.add_cyl_between((-2.18, -1.28, rz), (-2.18, 1.28, rz), 0.018, 0.018, segs=6, mat="galv_steel")
            mb.add_cyl_between((2.18, -1.28, rz), (2.18, 1.28, rz), 0.018, 0.018, segs=6, mat="galv_steel")

        # Scenic stainless-steel binocular viewer post on front-right overlooking Rhone
        mb.add_cyl((1.35, -0.82, 0.27), 0.16, 0.14, 0.06, segs=10, mat="dark_steel")
        mb.add_cyl((1.35, -0.82, 0.86), 0.065, 0.055, 1.14, segs=10, mat="stainless")
        mb.add_box((1.35, -0.82, 1.46), (0.26, 0.16, 0.10), mat="dark_steel")
        mb.add_cyl((1.27, -0.94, 1.48), 0.055, 0.068, 0.28, segs=10, rot_deg=(82, 0, 0), mat="stainless")
        mb.add_cyl((1.43, -0.94, 1.48), 0.055, 0.068, 0.28, segs=10, rot_deg=(82, 0, 0), mat="stainless")

        # Built-in weathered larch viewing bench with slatted backrest along left side
        mb.add_box((-1.62, 0.18, 0.44), (0.48, 0.10, 0.40), mat="dark_steel")
        mb.add_box((-1.62, -0.78, 0.44), (0.48, 0.10, 0.40), mat="dark_steel")
        for sx in (-1.78, -1.62, -1.46):
            mb.add_box((sx, -0.30, 0.66), (0.12, 1.46, 0.05), mat="larch")
        for by in (-0.78, 0.18):
            mb.add_box((-1.88, by, 0.86), (0.06, 0.08, 0.44), rot_deg=(0, -10, 0), mat="dark_steel")
        for bz in (0.82, 0.98):
            mb.add_box((-1.90, -0.30, bz), (0.045, 1.46, 0.11), rot_deg=(0, -10, 0), mat="larch")

        # Bronze birdwatching / elevation plaque mounted on front-left handrail facing deck (+Y)
        mb.add_box((-0.10, -1.19, 1.16), (0.86, 0.05, 0.34), mat="dark_steel")
        mb.add_outward_quad(
            (0.30, -1.158, 1.01), (-0.50, -1.158, 1.01), (-0.50, -1.158, 1.31), (0.30, -1.158, 1.31),
            (0, 1, 0), "sign_overlook", flip_u=False,
        )
        # Also outward plaque on front river-facing side (-Y)
        mb.add_outward_quad(
            (-0.50, -1.222, 1.01), (0.30, -1.222, 1.01), (0.30, -1.222, 1.31), (-0.50, -1.222, 1.31),
            (0, -1, 0), "sign_overlook",
        )
        return mb.finish()

    def build_calisthenics_rig(mats):
        mb = MeshBuilder("alpine_calisthenics_workout_rig", mats)
        # -1.00 m buried border skirt + woodchip safety pit (pad_top = +0.14 m)
        mb.add_box((0, 0, -0.50), (4.26, 2.86, 1.00), mat="larch_dark", uv_scale=0.45)
        mb.add_box((0, 0, 0.06), (4.16, 2.76, 0.12), mat="woodchip", uv_scale=0.65)
        # Raised weathered larch timber safety curb frame
        mb.add_box((0, -1.42, 0.09), (4.40, 0.16, 0.18), mat="larch")
        mb.add_box((0, 1.42, 0.09), (4.40, 0.16, 0.18), mat="larch")
        mb.add_box((-2.12, 0, 0.09), (0.16, 2.68, 0.18), mat="larch")
        mb.add_box((2.12, 0, 0.09), (0.16, 2.68, 0.18), mat="larch")

        # Pull-up bar tower (left-back)
        for px, py, h in ((-1.65, -0.65, 2.45), (-0.25, -0.65, 2.45), (-1.65, 0.65, 2.15), (-0.25, 0.65, 2.15)):
            mb.add_cyl((px, py, 0.12 + h * 0.5), 0.08, 0.075, h, segs=10, mat="larch")
            mb.add_cyl((px, py, 0.16), 0.11, 0.10, 0.08, segs=10, mat="vita_green")
        # High & mid stainless pull-up bars
        mb.add_cyl_between((-1.65, -0.65, 2.38), (-0.25, -0.65, 2.38), 0.025, 0.025, segs=8, mat="stainless")
        mb.add_cyl_between((-1.65, 0.65, 1.98), (-0.25, 0.65, 1.98), 0.025, 0.025, segs=8, mat="stainless")
        # Overhead monkey ladder bars
        for i in range(4):
            y = -0.39 + i * 0.26
            mb.add_cyl_between((-1.65, y, 2.26), (-0.25, y, 2.26), 0.022, 0.022, segs=8, mat="vita_green")
        # Side connecting steel rails
        mb.add_cyl_between((-1.65, -0.65, 2.34), (-1.65, 0.65, 2.14), 0.032, 0.032, segs=8, mat="vita_green")
        mb.add_cyl_between((-0.25, -0.65, 2.34), (-0.25, 0.65, 2.14), 0.032, 0.032, segs=8, mat="vita_green")

        # Twin parallel dip bars (right-front)
        for dy in (-0.32, 0.28):
            mb.add_cyl((0.55, dy, 0.72), 0.038, 0.038, 1.20, segs=8, mat="vita_green")
            mb.add_cyl((1.65, dy, 0.72), 0.038, 0.038, 1.20, segs=8, mat="vita_green")
            mb.add_cyl_between((0.50, dy, 1.32), (1.70, dy, 1.32), 0.028, 0.028, segs=8, mat="stainless")

        # Slanted larch sit-up bench (right-back) with supported foot bar
        mb.add_box((1.10, 0.85, 0.42), (0.08, 0.46, 0.58), mat="vita_green")
        mb.add_box((0.40, 0.85, 0.26), (0.08, 0.46, 0.26), mat="vita_green")
        mb.add_box((0.95, 0.85, 0.54), (1.35, 0.44, 0.06), rot_deg=(0, -16, 0), mat="larch")
        for fy in (0.64, 1.06):
            mb.add_box((1.48, fy, 0.74), (0.04, 0.04, 0.28), mat="vita_green")
        mb.add_cyl_between((1.48, 0.62, 0.86), (1.48, 1.08, 0.86), 0.024, 0.024, segs=8, mat="stainless")

        # Vita Parcours green/white exercise instruction sign (post behind sign so graphic is 100% clear)
        mb.add_box((-1.15, -1.08, 0.94), (0.08, 0.08, 1.64), mat="vita_green")
        mb.add_box((-1.15, -1.16, 1.56), (0.86, 0.06, 0.58), mat="vita_green")
        # Front (-Y Blender -> +Z glTF)
        mb.add_outward_quad(
            (-1.55, -1.196, 1.29), (-0.75, -1.196, 1.29), (-0.75, -1.196, 1.83), (-1.55, -1.196, 1.83),
            (0, -1, 0), "sign_vita",
        )
        # Back (+Y Blender -> -Z glTF)
        mb.add_outward_quad(
            (-0.75, -1.124, 1.29), (-1.55, -1.124, 1.29), (-1.55, -1.124, 1.83), (-0.75, -1.124, 1.83),
            (0, 1, 0), "sign_vita", flip_u=False,
        )
        return mb.finish()

    def build_grill_shelter(mats):
        mb = MeshBuilder("valais_riverside_grill_shelter", mats)
        # -1.00 m buried stone skirt + flagstone pad (pad_top = +0.16 m)
        mb.add_box((0, 0, -0.50), (4.64, 3.44, 1.00), mat="stone_rubble", uv_scale=0.42)
        mb.add_box((0, 0, 0.08), (4.80, 3.60, 0.16), mat="stone_rubble", uv_scale=0.52)

        # 4 heavy Alpine larch corner shelter posts on dark steel base shoes
        for px in (-2.05, 2.05):
            for py in (-1.45, 1.45):
                mb.add_box((px, py, 0.24), (0.20, 0.20, 0.16), mat="dark_steel")
                mb.add_box((px, py, 1.42), (0.16, 0.16, 2.28), mat="larch")
        # Top perimeter beams
        mb.add_box((0, -1.45, 2.58), (4.42, 0.16, 0.18), mat="larch_dark")
        mb.add_box((0, 1.45, 2.58), (4.42, 0.16, 0.18), mat="larch_dark")
        mb.add_box((-2.05, 0, 2.58), (0.16, 3.06, 0.18), mat="larch_dark")
        mb.add_box((2.05, 0, 2.58), (0.16, 3.06, 0.18), mat="larch_dark")

        # Standing-seam zinc gable roof
        mb.add_box((0, -0.96, 3.02), (4.96, 2.18, 0.08), rot_deg=(21, 0, 0), mat="galv_seam", uv_scale=0.48)
        mb.add_box((0, 0.96, 3.02), (4.96, 2.18, 0.08), rot_deg=(-21, 0, 0), mat="galv_seam", uv_scale=0.48)
        mb.add_box((0, 0.0, 3.42), (5.00, 0.18, 0.12), mat="dark_steel")
        # Gable end ridge struts
        for px in (-2.05, 2.05):
            mb.add_box((px, 0, 3.02), (0.12, 0.12, 0.80), mat="larch_dark")

        # Stone masonry circular/octagonal firepit ring (left side)
        mb.add_cyl((-1.05, 0.0, 0.40), 0.72, 0.72, 0.48, segs=10, mat="stone_rubble", uv_scale=0.80)
        mb.add_cyl((-1.05, 0.0, 0.65), 0.78, 0.78, 0.05, segs=10, mat="dark_steel")
        mb.add_cyl((-1.05, 0.0, 0.48), 0.54, 0.54, 0.18, segs=10, mat="ash_bed")
        mb.add_cyl((-1.05, 0.0, 0.59), 0.28, 0.22, 0.06, segs=8, mat="ember")
        # Swivel stainless steel grill grate post + grate bars
        mb.add_cyl((-1.78, 0.0, 0.72), 0.032, 0.032, 1.12, segs=8, mat="dark_steel")
        mb.add_cyl_between((-1.78, 0.0, 0.92), (-1.05, 0.0, 0.92), 0.022, 0.022, segs=6, mat="dark_steel")
        mb.add_cyl((-1.05, 0.0, 0.86), 0.44, 0.44, 0.03, segs=10, mat="stainless")

        # Stacked firewood log rack (back-left under eaves)
        mb.add_box((-1.15, 1.18, 0.20), (1.36, 0.42, 0.08), mat="dark_steel")
        for lx in (-1.80, -0.50):
            mb.add_box((lx, 1.18, 0.72), (0.06, 0.40, 1.04), mat="dark_steel")
        for rz in (0.34, 0.50, 0.66, 0.82):
            for rx in (-1.58, -1.36, -1.14, -0.92, -0.70):
                mb.add_cyl((rx, 1.18, rz), 0.075, 0.072, 0.38, segs=7, rot_deg=(90, 0, 0), mat="firewood")

        # Solid Alpine larch picnic table + twin benches (right side)
        for ty in (-0.54, 0.54):
            mb.add_box((0.92, ty, 0.48), (0.12, 0.14, 0.64), mat="dark_steel")
            mb.add_box((0.92, ty, 0.50), (1.76, 0.28, 0.06), mat="larch")
        for lx in (0.28, 1.56):
            mb.add_box((lx, 0.0, 0.48), (0.12, 0.96, 0.64), mat="dark_steel")
        for sy in (-0.28, -0.09, 0.09, 0.28):
            mb.add_box((0.92, sy, 0.86), (1.88, 0.16, 0.06), mat="larch")
        return mb.finish()

    def build_ofev_cabin(mats):
        mb = MeshBuilder("ofev_hydrology_gauge_cabin", mats)
        # -1.20 m buried concrete plinth (pad_top = +0.22 m)
        mb.add_box((0, 0, -0.60), (2.70, 2.10, 1.20), mat="concrete", uv_scale=0.50)
        mb.add_box((0, 0, 0.11), (2.84, 2.24, 0.22), mat="concrete", uv_scale=0.55)
        # Front concrete step
        mb.add_box((-0.68, -1.26, 0.10), (0.86, 0.34, 0.20), mat="concrete", uv_scale=0.60)

        # Lower vertical Alpine larch cladding band
        mb.add_box((0, 0, 0.72), (2.36, 1.76, 1.00), mat="larch", uv_scale=0.58)
        # Upper galvanized steel cabin shell
        mb.add_box((0, 0, 1.78), (2.38, 1.78, 1.12), mat="galv_seam", uv_scale=0.55)
        # Corner dark steel trim pillars
        for cx in (-1.20, 1.20):
            for cy in (-0.90, 0.90):
                mb.add_box((cx, cy, 1.28), (0.08, 0.08, 2.12), mat="dark_steel")

        # Steel service door (front-left)
        mb.add_box((-0.66, -0.90, 1.18), (0.76, 0.06, 1.88), mat="dark_steel")
        mb.add_box((-0.66, -0.935, 1.18), (0.68, 0.03, 1.78), mat="galv_steel")
        mb.add_box((-0.40, -0.96, 1.14), (0.04, 0.06, 0.18), mat="dark_steel")

        # Instrument window recess (front-right) with untextured BLEND "window_glass"
        mb.add_box((0.52, -0.89, 1.62), (0.88, 0.10, 0.72), mat="dark_steel")
        # Dark interior telemetry console silhouette behind glass
        mb.add_box((0.52, -0.78, 1.56), (0.68, 0.12, 0.48), mat="dark_steel")
        # Translucent untextured glass pane (single-sided outward facing -Y)
        mb.add_box((0.52, -0.935, 1.62), (0.76, 0.02, 0.60), mat="window_glass")

        # Crisp federal signage plate "OFEV / BAFU · RHÔNE · SION" above window
        mb.add_box((0.52, -0.915, 2.12), (0.98, 0.04, 0.34), mat="dark_steel")
        mb.add_outward_quad(
            (0.05, -0.942, 1.97), (0.99, -0.942, 1.97), (0.99, -0.942, 2.27), (0.05, -0.942, 2.27),
            (0, -1, 0), "sign_ofev",
        )

        # Conduit pipe running down side into plinth
        mb.add_cyl((1.26, -0.35, 0.90), 0.042, 0.042, 1.56, segs=8, mat="galv_steel")

        # Sloped standing-seam galvanized roof (higher at front so OFEV plate is 100% unobstructed)
        mb.add_box((0, 0, 2.46), (2.78, 2.24, 0.10), rot_deg=(-7, 0, 0), mat="galv_seam", uv_scale=0.50)

        # Tilted monocrystalline solar panel array on roof
        mb.add_box((-0.42, 0.15, 2.74), (1.32, 0.88, 0.06), rot_deg=(30, 0, 0), mat="solar", uv_scale=0.75)
        mb.add_box((-0.42, 0.15, 2.60), (0.10, 0.56, 0.24), mat="dark_steel")

        # Stainless hydrology telemetry antenna mast + dipole + red beacon
        mb.add_cyl((0.88, 0.45, 3.22), 0.036, 0.022, 1.65, segs=8, mat="stainless")
        mb.add_cyl_between((0.68, 0.45, 3.74), (1.08, 0.45, 3.74), 0.012, 0.012, segs=6, mat="stainless")
        mb.add_sphere((0.88, 0.45, 4.08), 0.065, segs=8, rings=5, mat="beacon_red")
        return mb.finish()

    def build_lounger_bay(mats):
        mb = MeshBuilder("willow_boardwalk_lounger_bay", mats)
        # -1.00 m buried timber-and-stone skirt (pad_top = +0.16 m)
        mb.add_box((0, 0, -0.50), (4.06, 2.46, 1.00), mat="stone_rubble", uv_scale=0.45)
        mb.add_box((0, 0, 0.07), (4.20, 2.60, 0.14), mat="dark_steel")
        mb.add_box((0, 0, 0.14), (4.16, 2.56, 0.04), mat="larch", uv_scale=0.52)
        # Low Valais river-stone floodwall edge & galvanized safety rail along river-facing (-Y) front
        mb.add_box((0, -1.24, 0.34), (4.12, 0.22, 0.38), mat="stone_rubble", uv_scale=0.55)
        mb.add_box((0, -1.24, 0.56), (4.18, 0.28, 0.07), mat="concrete", uv_scale=0.55)
        for rx in (-1.85, 0.0, 1.85):
            mb.add_cyl((rx, -1.24, 0.72), 0.022, 0.022, 0.28, segs=8, mat="dark_steel")
        mb.add_cyl_between((-1.95, -1.24, 0.86), (1.95, -1.24, 0.86), 0.022, 0.022, segs=8, mat="galv_steel")

        # Twin ergonomic slatted timber wave loungers
        def add_wave_lounger(cx: float):
            # Dark steel side runner frames
            for sx in (-0.34, 0.34):
                mb.add_box((cx + sx, -0.10, 0.24), (0.05, 1.66, 0.16), mat="dark_steel")
            # Sculpted ergonomic wave slats from foot (-Y) to backrest (+Y)
            profile = [
                (-0.82, 0.34, 18), (-0.68, 0.40, 12), (-0.54, 0.44, 0),
                (-0.40, 0.42, -16), (-0.26, 0.36, -18), (-0.12, 0.31, -4),
                (0.02, 0.32, 10), (0.16, 0.39, 26), (0.30, 0.50, 38),
                (0.44, 0.64, 48), (0.56, 0.78, 54), (0.66, 0.92, 58),
            ]
            for py, pz, rx in profile:
                mb.add_box((cx, py, pz), (0.76, 0.11, 0.045), rot_deg=(rx, 0, 0), mat="larch", uv_scale=0.75)

        add_wave_lounger(-0.98)
        add_wave_lounger(0.32)

        # Natural river boulder border stones along front-left & right edges
        boulders = [
            (-1.82, -0.98, 0.26, 0.28, (1.2, 0.95, 0.65)),
            (-1.52, -1.08, 0.22, 0.20, (1.1, 0.90, 0.58)),
            (1.74, -0.96, 0.25, 0.26, (1.15, 0.92, 0.68)),
            (1.44, -1.08, 0.21, 0.19, (1.0, 0.88, 0.55)),
        ]
        for bx, by, bz, br, bs in boulders:
            mb.add_sphere((bx, by, bz), br, segs=8, rings=5, scale=bs, mat="boulder")

        # Compact Swiss riverside green/galvanized litter bin (right side)
        mb.add_cyl((1.56, 0.52, 0.20), 0.18, 0.18, 0.08, segs=10, mat="dark_steel")
        mb.add_cyl((1.56, 0.52, 0.56), 0.20, 0.20, 0.64, segs=12, mat="vita_green")
        mb.add_cyl((1.56, 0.52, 0.92), 0.22, 0.20, 0.12, segs=12, mat="galv_steel")
        mb.add_sphere((1.56, 0.52, 0.98), 0.20, segs=10, rings=5, scale=(1.0, 1.0, 0.42), mat="galv_steel")
        mb.add_box((1.56, 0.31, 0.78), (0.20, 0.04, 0.12), mat="dark_steel")
        return mb.finish()

    builders = [
        build_cycling_kiosk,
        build_timber_overlook_deck,
        build_calisthenics_rig,
        build_grill_shelter,
        build_ofev_cabin,
        build_lounger_bay,
    ]

    with tempfile.TemporaryDirectory(prefix="rhone_gw_tex_") as td:
        tex_dir = pathlib.Path(td)
        tex = generate_textures(tex_dir)
        bpy.ops.wm.read_factory_settings(use_empty=True)
        mats = make_shared_mats(tex)

        total_bytes = 0
        for bfn in builders:
            for o in list(bpy.context.scene.objects):
                o.hide_select = False
                bpy.data.objects.remove(o, do_unlink=True)
            obj = bfn(mats)
            bpy.ops.object.select_all(action="DESELECT")
            obj.select_set(True)
            bpy.context.view_layer.objects.active = obj
            glb_path = out_dir / f"{obj.name}.glb"
            bpy.ops.export_scene.gltf(
                filepath=str(glb_path),
                export_format="GLB",
                use_selection=True,
                export_yup=True,
                export_apply=True,
                export_normals=True,
                export_texcoords=True,
                export_materials="EXPORT",
                export_image_format="JPEG",
                export_jpeg_quality=72,
            )
            req_wg = (obj.name == "ofev_hydrology_gauge_cabin")
            stat = audit_glb(glb_path, require_window_glass=req_wg)
            total_bytes += stat["bytes"]
            print(f"  [GLB] {stat['name']:34s}: {stat['bytes']:7,d} B | {stat['tris']:5d} tris | "
                  f"mats={stat['materials']} imgs={stat['images']} wg={stat['has_window_glass']}", flush=True)

        lod1 = list(out_dir.glob("*_lod1.glb"))
        if lod1:
            raise RuntimeError(f"Forbidden *_lod1.glb files found: {lod1}")
        if total_bytes > MAX_TOTAL_GLB_BYTES:
            raise RuntimeError(f"Total GLB size {total_bytes:,} B exceeds 1.25 MiB ({MAX_TOTAL_GLB_BYTES:,} B)!")
        print(f"  [GLB TOTAL] {total_bytes:,} bytes ({total_bytes / (1024 * 1024):.3f} MiB <= 1.250 MiB)", flush=True)

        if preview_dir is not None:
            sc = bpy.context.scene
            sc.render.engine = "CYCLES"
            sc.cycles.device = "CPU"
            sc.cycles.samples = 24
            sc.cycles.use_denoising = False
            sc.render.resolution_x = 1280
            sc.render.resolution_y = 720
            sc.render.image_settings.file_format = "PNG"

            for o in list(sc.objects):
                bpy.data.objects.remove(o, do_unlink=True)
            world = bpy.data.worlds.new("PreviewWorld")
            sc.world = world
            world.use_nodes = True
            bg = world.node_tree.nodes.get("Background")
            if bg:
                bg.inputs["Color"].default_value = (0.72, 0.82, 0.92, 1.0)
                bg.inputs["Strength"].default_value = 0.78

            sun_data = bpy.data.lights.new("SunKey", type="SUN")
            sun_data.energy = 3.2
            sun_obj = bpy.data.objects.new("SunKey", sun_data)
            sun_obj.rotation_euler = (math.radians(50), math.radians(12), math.radians(30))
            sc.collection.objects.link(sun_obj)

            # Neutral riverside meadow ground plane
            bpy.ops.mesh.primitive_plane_add(size=40.0, location=(0.0, 0.0, 0.0))
            gnd = bpy.context.active_object
            gmat = bpy.data.materials.new("PreviewMeadow")
            gmat.use_nodes = True
            gmat.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.28, 0.36, 0.22, 1.0)
            gmat.node_tree.nodes["Principled BSDF"].inputs["Roughness"].default_value = 0.92
            gnd.data.materials.append(gmat)

            positions = [
                (-6.2, -3.0),
                (-0.4, -3.0),
                (5.8, -3.0),
                (-5.8, 3.6),
                (0.4, 3.6),
                (5.8, 3.6),
            ]
            for bfn, (px, py) in zip(builders, positions):
                o = bfn(mats)
                o.location = (px, py, 0.0)

            cam_data = bpy.data.cameras.new("Cam")
            cam_data.lens = 28
            cam_obj = bpy.data.objects.new("Cam", cam_data)
            cam_obj.location = (0.2, -16.8, 6.4)
            cam_obj.rotation_euler = (Vector((0.0, 0.2, 1.2)) - cam_obj.location).to_track_quat("-Z", "Y").to_euler()
            sc.collection.objects.link(cam_obj)
            sc.camera = cam_obj

            sheet = preview_dir / "greenway_beauty_sheet.png"
            sc.render.filepath = str(sheet)
            bpy.ops.render.render(write_still=True)
            print(f"  [RENDER] Wrote {sheet}", flush=True)

            # Close-up: SuisseMobile cycling kiosk + map panel
            sc.render.resolution_x = 1024
            sc.render.resolution_y = 640
            cam_data.lens = 38
            cam_obj.location = (-5.8, -6.9, 1.75)
            cam_obj.rotation_euler = (Vector((-6.1, -3.0, 1.45)) - cam_obj.location).to_track_quat("-Z", "Y").to_euler()
            cu1 = preview_dir / "greenway_kiosk_closeup.png"
            sc.render.filepath = str(cu1)
            bpy.ops.render.render(write_still=True)
            print(f"  [RENDER] Wrote {cu1}", flush=True)

            # Close-up: OFEV cabin + window_glass + sign
            cam_obj.location = (0.7, -0.9, 1.80)
            cam_obj.rotation_euler = (Vector((0.5, 3.6, 1.55)) - cam_obj.location).to_track_quat("-Z", "Y").to_euler()
            cu2 = preview_dir / "greenway_ofev_closeup.png"
            sc.render.filepath = str(cu2)
            bpy.ops.render.render(write_still=True)
            print(f"  [RENDER] Wrote {cu2}", flush=True)

            # Close-up: Vita Parcours workout rig sign
            cam_obj.location = (4.8, -7.2, 1.65)
            cam_obj.rotation_euler = (Vector((5.4, -3.0, 1.35)) - cam_obj.location).to_track_quat("-Z", "Y").to_euler()
            cu3 = preview_dir / "greenway_vita_closeup.png"
            sc.render.filepath = str(cu3)
            bpy.ops.render.render(write_still=True)
            print(f"  [RENDER] Wrote {cu3}", flush=True)


# ===========================================================================
# PART 2: GROUNDED PLACEMENT & FULL SOUL-GRADE AUDIT (VENV)
# ===========================================================================

def _place_in_venv(out_dir: pathlib.Path) -> None:
    import numpy as np
    import imagecodecs
    sys.path.insert(0, str(REPO_ROOT / "tools" / "maps" / "sion" / "kits"))
    import place_curated_props as pcp

    # 1) Audit GLBs and extract exact GLB XZ/Y bounds
    total_bytes = 0
    glb_bounds: dict[str, tuple[float, float, float, float, float, float]] = {}
    for name in PROP_NAMES:
        glb_path = out_dir / f"{name}.glb"
        if not glb_path.exists():
            raise RuntimeError(f"Missing GLB: {glb_path}")
        stat = audit_glb(glb_path, require_window_glass=(name == "ofev_hydrology_gauge_cabin"))
        total_bytes += stat["bytes"]
        glb_bounds[name] = read_glb_bounds(glb_path)
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.25 MiB ceiling!")
    print(f"[GREENWAY] Audited 6 GLBs: {total_bytes:,} bytes ({total_bytes/(1024*1024):.3f} MiB)", flush=True)

    # 2) Load exact heightmap_05m.u16z matching SionMapLoader.SampleBaseDemBilinear (WITH zigzag!)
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

    # 3) Load water alpha mask (terrain_surface_mask.png)
    smask = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface_mask.png"))
    mh, mw = smask.shape[:2]
    water_step = 3072.0 / mw

    def water_alpha_radius(x: float, z: float, rad: float = 4.0) -> bool:
        if smask.shape[2] < 4:
            return False
        px0 = int(np.clip((x - rad + 1536.0) / 3072.0 * mw, 0, mw - 1))
        px1 = int(np.clip((x + rad + 1536.0) / 3072.0 * mw, 0, mw - 1))
        pz0 = int(np.clip((z - rad + 1536.0) / 3072.0 * mh, 0, mh - 1))
        pz1 = int(np.clip((z + rad + 1536.0) / 3072.0 * mh, 0, mh - 1))
        sub = smask[pz0:pz1 + 1, px0:px1 + 1, 3]
        if not np.any(sub > 0):
            return False
        ys, xs = np.nonzero(sub > 0)
        for iy, ix in zip(ys, xs):
            wx = (px0 + ix + 0.5) * water_step - 1536.0
            wz = (pz0 + iy + 0.5) * water_step - 1536.0
            if math.hypot(wx - x, wz - z) < rad:
                return True
        return False

    # 4) Load FULL RSTR & FULL 3x3 RCGA neighborhood covering all candidate zones
    # Target region: x in [-260, 1280], z in [-720, 1180] (covers Pont d'Herens, Route 572, Dixence & Domaine des Iles!)
    WX0, WX1, WZ0, WZ1 = -260.0, 1280.0, -720.0, 1180.0
    print("[GREENWAY] Indexing RSTR & FULL 3x3 RCGA tiles...", flush=True)
    rstr = pcp.RstrIndex(SION_MAP_DIR / "streets_sion.rstr")
    rstr_grid: dict[tuple[int, int], list[Any]] = {}
    tx0 = max(0, int(math.floor((WX0 - 40 + pcp.ARENA_HALF) / pcp.TILE_SIZE)) - 1)
    tx1 = int(math.floor((WX1 + 40 + pcp.ARENA_HALF) / pcp.TILE_SIZE)) + 1
    tz0 = max(0, int(math.floor((WZ0 - 40 + pcp.ARENA_HALF) / pcp.TILE_SIZE)) - 1)
    tz1 = int(math.floor((WZ1 + 40 + pcp.ARENA_HALF) / pcp.TILE_SIZE)) + 1
    rstr_tiles_seen = 0
    for tx in range(tx0, tx1 + 1):
        for tz in range(tz0, tz1 + 1):
            rstr_tiles_seen += 1
            for tri in (rstr.load_tile(tx, tz) or ()):
                minx, maxx, minz, maxz = tri[0], tri[1], tri[2], tri[3]
                if maxx < WX0 - 40 or minx > WX1 + 40 or maxz < WZ0 - 40 or minz > WZ1 + 40:
                    continue
                gx0, gx1 = int(math.floor(minx / 8.0)), int(math.floor(maxx / 8.0))
                gz0, gz1 = int(math.floor(minz / 8.0)), int(math.floor(maxz / 8.0))
                for gx in range(gx0, gx1 + 1):
                    for gz in range(gz0, gz1 + 1):
                        rstr_grid.setdefault((gx, gz), []).append(tri)

    def rstr_hit_fast(x: float, z: float) -> bool:
        tris = rstr_grid.get((int(math.floor(x / 8.0)), int(math.floor(z / 8.0))))
        if not tris:
            return False
        for minx, maxx, minz, maxz, v0, v1, v2 in tris:
            if x < minx - 0.05 or x > maxx + 0.05 or z < minz - 0.05 or z > maxz + 0.05:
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
                return True
        return False

    # Full 3x3 cross-tile neighborhood RCGA building triangles
    rcga = pcp.RcgaIndex(SION_MAP_DIR / "tiles")
    rcga_grid: dict[tuple[int, int], list[tuple[float, float, float, float]]] = {}
    rcga_tiles_loaded: set[tuple[int, int]] = set()
    for tx in range(tx0, tx1 + 1):
        for tz in range(tz0, tz1 + 1):
            for ntx in (tx - 1, tx, tx + 1):
                for ntz in (tz - 1, tz, tz + 1):
                    if (ntx, ntz) in rcga_tiles_loaded:
                        continue
                    rcga_tiles_loaded.add((ntx, ntz))
                    all_tris, _ = rcga.load_tile(ntx, ntz)
                    if not all_tris:
                        continue
                    for minx, maxx, minz, maxz, _a, _b, _c, _bid in all_tris:
                        if maxx < WX0 - 40 or minx > WX1 + 40 or maxz < WZ0 - 40 or minz > WZ1 + 40:
                            continue
                        gx0, gx1 = int(math.floor(minx / 8.0)), int(math.floor(maxx / 8.0))
                        gz0, gz1 = int(math.floor(minz / 8.0)), int(math.floor(maxz / 8.0))
                        for gx in range(gx0, gx1 + 1):
                            for gz in range(gz0, gz1 + 1):
                                rcga_grid.setdefault((gx, gz), []).append((minx, maxx, minz, maxz))
    print(f"[GREENWAY] Indexed {rstr_tiles_seen} RSTR tiles, {len(rcga_tiles_loaded)} RCGA tiles "
          f"(3x3 neighborhood) -> {len(rstr_grid)} / {len(rcga_grid)} 8m cells", flush=True)

    def min_bldg_dist(x: float, z: float, search_r: float = 12.0) -> float:
        gx0, gx1 = int(math.floor((x - search_r) / 8.0)), int(math.floor((x + search_r) / 8.0))
        gz0, gz1 = int(math.floor((z - search_r) / 8.0)), int(math.floor((z + search_r) / 8.0))
        best = 999.0
        for gx in range(gx0, gx1 + 1):
            for gz in range(gz0, gz1 + 1):
                for minx, maxx, minz, maxz in rcga_grid.get((gx, gz), ()):
                    dx = 0.0 if minx <= x <= maxx else min(abs(x - minx), abs(x - maxx))
                    dz = 0.0 if minz <= z <= maxz else min(abs(z - minz), abs(z - maxz))
                    d = math.hypot(dx, dz)
                    if d < best:
                        best = d
        return best

    # 5) Tracks & crossings (min >= 8.0 m)
    rdtk_raw = (SION_MAP_DIR / "tracks_sion.rdtk").read_bytes()
    r_magic, r_ver, r_cnt, _, _, _ = struct.unpack_from("<4sIIffI", rdtk_raw, 0)
    if r_magic != b"RDTK" or r_ver != 1:
        raise RuntimeError(f"Unsupported tracks_sion.rdtk header: {r_magic} v{r_ver}")
    tracks = [struct.unpack_from("<5f", rdtk_raw, 24 + i * 44) for i in range(r_cnt)]
    crossings_doc = json.loads((SION_MAP_DIR / "crossings_sion.json").read_text(encoding="utf-8"))
    ramps = [
        (float(r["x"]), float(r["z"]), float(r["yawRad"]), float(r["halfLen"]), float(r["halfWidth"]))
        for r in crossings_doc.get("ramps", [])
    ]
    tracks_near = [t for t in tracks if WX0 - 120 <= t[0] <= WX1 + 120 and WZ0 - 120 <= t[1] <= WZ1 + 120]
    ramps_near = [r for r in ramps if WX0 - 120 <= r[0] <= WX1 + 120 and WZ0 - 120 <= r[1] <= WZ1 + 120]

    def _obb_dist(x: float, z: float, cx: float, cz: float, yaw: float, hl: float, hw: float) -> float:
        c, s = math.cos(yaw), math.sin(yaw)
        dx, dz = x - cx, z - cz
        return math.hypot(max(0.0, abs(dx * c + dz * s) - hl), max(0.0, abs(-dx * s + dz * c) - hw))

    def min_graded_cut_dist(x: float, z: float) -> float:
        best = 999.0
        for cx, cz, yaw, hl, hw in tracks_near:
            d = _obb_dist(x, z, cx, cz, yaw, hl, hw)
            if d < best:
                best = d
        for cx, cz, yaw, hl, hw in ramps_near:
            d = min(_obb_dist(x, z, cx, cz, yaw, hl, hw), _obb_dist(x, z, cx, cz, -yaw, hl, hw))
            if d < best:
                best = d
        return best

    # 6) Trees (min >= 4.0 m)
    traw = (SION_MAP_DIR / "trees_sion.bin").read_bytes()
    _, _, tcnt, _ = struct.unpack_from("<4sIII", traw, 0)
    tree_grid: dict[tuple[int, int], list[tuple[float, float]]] = {}
    t_kept = 0
    for i in range(tcnt):
        _tid, _tx, _tz, tx, _ty, tz, _yaw, _hm, _cr = struct.unpack_from("<HBBffffff", traw, 16 + i * 30)
        if WX0 - 40 <= tx <= WX1 + 40 and WZ0 - 40 <= tz <= WZ1 + 40:
            t_kept += 1
            tree_grid.setdefault((int(math.floor(tx / 16.0)), int(math.floor(tz / 16.0))), []).append((tx, tz))

    def min_tree_dist(x: float, z: float) -> float:
        gx, gz = int(math.floor(x / 16.0)), int(math.floor(z / 16.0))
        best = 999.0
        for dx in (-1, 0, 1):
            for dz in (-1, 0, 1):
                for tx, tz in tree_grid.get((gx + dx, gz + dz), ()):
                    d = math.hypot(x - tx, z - tz)
                    if d < best:
                        best = d
        return best

    # 7) ALL prior curated manifests (min_exist_dist >= 5.0 m across ALL dense interior points)
    exist_grid: dict[tuple[int, int], list[tuple[float, float]]] = {}
    e_kept = 0
    for p in sorted(KITS_DIR.rglob("placements.json")) + [KITS_DIR / "sion_curated_placements.json"]:
        if p.parent == out_dir or not p.exists():
            continue
        data = json.loads(p.read_text(encoding="utf-8"))
        items = data if isinstance(data, list) else data.get("placements", [])
        for it in items:
            if "x" in it and "z" in it:
                ex, ez = float(it["x"]), float(it["z"])
                if WX0 - 60 <= ex <= WX1 + 60 and WZ0 - 60 <= ez <= WZ1 + 60:
                    e_kept += 1
                    exist_grid.setdefault((int(math.floor(ex / 16.0)), int(math.floor(ez / 16.0))), []).append((ex, ez))

    def min_existing_dist(x: float, z: float) -> float:
        gx, gz = int(math.floor(x / 16.0)), int(math.floor(z / 16.0))
        best = 999.0
        for dx in (-1, 0, 1):
            for dz in (-1, 0, 1):
                for ex, ez in exist_grid.get((gx + dx, gz + dz), ()):
                    d = math.hypot(x - ex, z - ez)
                    if d < best:
                        best = d
        return best

    # Fast nearest-water finder so we orient overlook decks & loungers facing the river!
    def nearest_water_yaw_deg(x: float, z: float) -> float:
        best_d = 9999.0
        best_dx, best_dz = -1.0, 0.0
        for rad in (8, 16, 26, 40, 60, 84):
            for a_deg in range(0, 360, 20):
                ar = math.radians(a_deg)
                wx, wz = x + math.cos(ar) * rad, z + math.sin(ar) * rad
                px = int(np.clip((wx + 1536.0) / 3072.0 * mw, 0, mw - 1))
                pz = int(np.clip((wz + 1536.0) / 3072.0 * mh, 0, mh - 1))
                if smask.shape[2] >= 4 and smask[pz, px, 3] > 0:
                    if rad < best_d:
                        best_d = rad
                        best_dx, best_dz = wx - x, wz - z
            if best_d < 9999.0:
                break
        # Prop front is glTF +Z (Blender -Y); yaw aligns +Z toward (best_dx, best_dz)
        return math.degrees(math.atan2(best_dx, best_dz))

    print(f"[GREENWAY] Indexes ready: tracks={len(tracks_near)}, ramps={len(ramps_near)}, trees={t_kept}, exist={e_kept}", flush=True)

    # 8) Candidate evaluator enforcing EVERY hard Soul contract!
    placed: list[dict[str, Any]] = []
    placed_bounds: list[tuple[float, float, float]] = []

    def try_eval(asset: str, x: float, z: float, yaw_deg: float, sc: float, zone_name: str,
                 max_dem_dy: float = 0.58, min_self_gap: float = 2.8) -> dict[str, Any] | None:
        sp = PROP_SPECS[asset]
        bxmin, bxmax, bymin, _bymax, bzmin, bzmax = glb_bounds[asset]
        xmin, xmax = bxmin * sc, bxmax * sc
        zmin, zmax = bzmin * sc, bzmax * sc
        pad_top = sp["pad_top"] * sc
        skirt = (-bymin) * sc
        rad = max(
            math.hypot(xmin, zmin), math.hypot(xmin, zmax),
            math.hypot(xmax, zmin), math.hypot(xmax, zmax),
        )

        # Pairwise spacing within this pack
        for px, pz, prad in placed_bounds:
            if math.hypot(x - px, z - pz) < (rad + prad + min_self_gap):
                return None

        # Fast-fail gate: center + corners + mid-edges
        xmid, zmid = 0.5 * (xmin + xmax), 0.5 * (zmin + zmax)
        fast_pts = [
            _local_to_world(x, z, yaw_deg, lx, lz)
            for lx in (xmin, xmid, xmax)
            for lz in (zmin, zmid, zmax)
        ]
        for px, pz in fast_pts:
            if rstr_hit_fast(px, pz):
                return None
            if water_alpha_radius(px, pz, 4.0):
                return None
            if min_bldg_dist(px, pz, 5.0) < 4.0:
                return None
            if min_graded_cut_dist(px, pz) < 8.0:
                return None
            if min_tree_dist(px, pz) < 4.0:
                return None
            if min_existing_dist(px, pz) < 5.0:
                return None

        # FULL dense 0.5 m interior grid audit!
        cy = sample_hm(x, z)
        dense_pts = sample_dense_grid_pts(x, z, yaw_deg, xmin, xmax, zmin, zmax, grid_step=0.5)
        dem_ys: list[float] = []
        d_bldg_min = 999.0
        d_track_min = 999.0
        d_tree_min = 999.0
        d_exist_min = 999.0

        for px, pz in dense_pts:
            if rstr_hit_fast(px, pz):
                return None
            if water_alpha_radius(px, pz, 4.0):
                return None
            db = min_bldg_dist(px, pz, 8.0)
            if db < 4.0:
                return None
            dt = min_graded_cut_dist(px, pz)
            if dt < 8.0:
                return None
            dtr = min_tree_dist(px, pz)
            if dtr < 4.0:
                return None
            de = min_existing_dist(px, pz)
            if de < 5.0:
                return None
            d_bldg_min = min(d_bldg_min, db)
            d_track_min = min(d_track_min, dt)
            d_tree_min = min(d_tree_min, dtr)
            d_exist_min = min(d_exist_min, de)
            dem_ys.append(sample_hm(px, pz))

        min_y, max_y = min(dem_ys), max(dem_ys)
        dy = max_y - min_y
        if dy > max_dem_dy:
            return None

        # Grounding formula: lift pad above max dense DEM by >= 0.045 m while keeping skirt buried > 0.30 m
        y_off = max(0.0, math.ceil((max_y - cy + 0.050 - pad_top) * 1000.0) / 1000.0)
        deck_y = cy + y_off + pad_top
        deck_margin = deck_y - max_y
        skirt_bot = cy + y_off - skirt
        skirt_margin = min_y - skirt_bot
        if deck_margin < 0.045 or skirt_margin <= 0.30:
            return None

        return {
            "kit": "props/sion_rhone_greenway",
            "asset": asset,
            "zone": zone_name,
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
            "maxDemDyM": round(dy, 3),
            "deckMarginM": round(deck_margin, 3),
            "skirtMarginM": round(skirt_margin, 3),
            "_rad": rad,
            "_min_bldg": d_bldg_min,
            "_min_track": d_track_min,
            "_min_tree": d_tree_min,
            "_min_exist": d_exist_min,
        }

    # 9) Compose authentic Valais riverside greenway zones along Rhone, Domaine des Iles & Borgne!
    rng = random.Random(202612215)
    zones = [
        # Zone 0A: Pont d'Herens North Rhone Greenway (x: 740..1020, z: -700..-460)
        ("rhone_herens_north_greenway", 740, 1020, -700, -460, [
            "suissemobile_cycling_kiosk", "suissemobile_cycling_kiosk",
            "rhone_timber_overlook_deck", "rhone_timber_overlook_deck",
            "valais_riverside_grill_shelter",
            "willow_boardwalk_lounger_bay", "willow_boardwalk_lounger_bay", "willow_boardwalk_lounger_bay",
        ]),
        # Zone 0B: Route 572 / Vissigen Rhone Greenway (x: 460..720, z: -180..200)
        ("rhone_vissigen_572_greenway", 460, 720, -180, 200, [
            "suissemobile_cycling_kiosk", "suissemobile_cycling_kiosk",
            "rhone_timber_overlook_deck", "rhone_timber_overlook_deck", "rhone_timber_overlook_deck",
            "alpine_calisthenics_workout_rig",
            "valais_riverside_grill_shelter",
            "ofev_hydrology_gauge_cabin",
            "willow_boardwalk_lounger_bay", "willow_boardwalk_lounger_bay", "willow_boardwalk_lounger_bay",
        ]),
        # Zone 1: Upper Rhone East Bank south of Vissigen (x: 650..1240, z: 200..440)
        ("rhone_east_vissigen_south", 650, 1240, 200, 440, [
            "suissemobile_cycling_kiosk", "suissemobile_cycling_kiosk",
            "rhone_timber_overlook_deck", "rhone_timber_overlook_deck",
            "alpine_calisthenics_workout_rig", "alpine_calisthenics_workout_rig",
            "valais_riverside_grill_shelter", "valais_riverside_grill_shelter",
            "ofev_hydrology_gauge_cabin",
            "willow_boardwalk_lounger_bay", "willow_boardwalk_lounger_bay", "willow_boardwalk_lounger_bay",
        ]),
        # Zone 2: Borgne Confluence & Riverbank Meadows (x: 520..1220, z: 440..720)
        ("borgne_confluence_meadows", 520, 1220, 440, 720, [
            "suissemobile_cycling_kiosk", "suissemobile_cycling_kiosk", "suissemobile_cycling_kiosk",
            "rhone_timber_overlook_deck", "rhone_timber_overlook_deck", "rhone_timber_overlook_deck",
            "alpine_calisthenics_workout_rig", "alpine_calisthenics_workout_rig",
            "valais_riverside_grill_shelter", "valais_riverside_grill_shelter", "valais_riverside_grill_shelter",
            "ofev_hydrology_gauge_cabin", "ofev_hydrology_gauge_cabin",
            "willow_boardwalk_lounger_bay", "willow_boardwalk_lounger_bay", "willow_boardwalk_lounger_bay",
        ]),
        # Zone 3: Lower Rhone East Bank Greenway (x: 340..980, z: 720..1020)
        ("rhone_aval_east_greenway", 340, 980, 720, 1020, [
            "suissemobile_cycling_kiosk", "suissemobile_cycling_kiosk",
            "rhone_timber_overlook_deck", "rhone_timber_overlook_deck", "rhone_timber_overlook_deck",
            "alpine_calisthenics_workout_rig", "alpine_calisthenics_workout_rig",
            "valais_riverside_grill_shelter", "valais_riverside_grill_shelter",
            "ofev_hydrology_gauge_cabin", "ofev_hydrology_gauge_cabin",
            "willow_boardwalk_lounger_bay", "willow_boardwalk_lounger_bay", "willow_boardwalk_lounger_bay",
        ]),
        # Zone 4: Domaine des Iles & West Bank Promenade (x: -180..420, z: 620..1120)
        ("domaine_des_iles_west_bank", -180, 420, 620, 1120, [
            "suissemobile_cycling_kiosk", "suissemobile_cycling_kiosk", "suissemobile_cycling_kiosk",
            "rhone_timber_overlook_deck", "rhone_timber_overlook_deck", "rhone_timber_overlook_deck",
            "alpine_calisthenics_workout_rig", "alpine_calisthenics_workout_rig",
            "valais_riverside_grill_shelter", "valais_riverside_grill_shelter", "valais_riverside_grill_shelter",
            "ofev_hydrology_gauge_cabin",
            "willow_boardwalk_lounger_bay", "willow_boardwalk_lounger_bay", "willow_boardwalk_lounger_bay",
            "willow_boardwalk_lounger_bay",
        ]),
        # Zone 5: Mid-Rhone South Banks & Route 1 Levee Apron (x: 160..660, z: 280..620)
        ("route_du_rhone_mid_banks", 160, 660, 280, 620, [
            "suissemobile_cycling_kiosk", "suissemobile_cycling_kiosk",
            "rhone_timber_overlook_deck", "rhone_timber_overlook_deck",
            "alpine_calisthenics_workout_rig", "alpine_calisthenics_workout_rig",
            "valais_riverside_grill_shelter", "valais_riverside_grill_shelter",
            "ofev_hydrology_gauge_cabin",
            "willow_boardwalk_lounger_bay", "willow_boardwalk_lounger_bay", "willow_boardwalk_lounger_bay",
        ]),
        # Zone 6: Far Borgne East Banks (x: 680..1240, z: 720..1000)
        ("borgne_east_recreation_belt", 680, 1240, 720, 1000, [
            "suissemobile_cycling_kiosk", "suissemobile_cycling_kiosk",
            "rhone_timber_overlook_deck", "rhone_timber_overlook_deck",
            "alpine_calisthenics_workout_rig",
            "valais_riverside_grill_shelter", "valais_riverside_grill_shelter",
            "ofev_hydrology_gauge_cabin",
            "willow_boardwalk_lounger_bay", "willow_boardwalk_lounger_bay",
        ]),
    ]

    # Collect stats across all placed items
    min_deck_margin = 999.0
    min_skirt_margin = 999.0
    max_dem_dy_seen = 0.0
    min_bldg_seen = 999.0
    min_track_seen = 999.0
    min_tree_seen = 999.0
    min_exist_seen = 999.0

    for zname, x0, x1, z0, z1, assets in zones:
        z_placed = 0
        # Build shuffled candidate points on a 10 m grid preferring riverside corridor
        cands = []
        for cx in range(x0, x1 + 1, 10):
            for cz in range(z0, z1 + 1, 10):
                jx = cx + rng.uniform(-3.0, 3.0)
                jz = cz + rng.uniform(-3.0, 3.0)
                # Prefer open meadow points within ~140 m of river water
                cands.append((jx, jz))
        rng.shuffle(cands)
        ci = 0
        for asset in assets:
            found = None
            attempts = 0
            while ci < len(cands) and attempts < 450:
                px, pz = cands[ci]
                ci += 1
                attempts += 1
                yaw = nearest_water_yaw_deg(px, pz) + rng.uniform(-18.0, 18.0)
                sc = round(rng.uniform(0.95, 1.06), 3)
                res = try_eval(asset, px, pz, yaw, sc, zname)
                if res is not None:
                    found = res
                    break
            if found is not None:
                placed_bounds.append((found["x"], found["z"], found.pop("_rad")))
                min_bldg_seen = min(min_bldg_seen, found.pop("_min_bldg"))
                min_track_seen = min(min_track_seen, found.pop("_min_track"))
                min_tree_seen = min(min_tree_seen, found.pop("_min_tree"))
                min_exist_seen = min(min_exist_seen, found.pop("_min_exist"))
                min_deck_margin = min(min_deck_margin, found["deckMarginM"])
                min_skirt_margin = min(min_skirt_margin, found["skirtMarginM"])
                max_dem_dy_seen = max(max_dem_dy_seen, found["maxDemDyM"])
                placed.append(found)
                z_placed += 1
        print(f"  [ZONE] {zname:30s}: placed {z_placed:2d} / {len(assets):2d}", flush=True)

    if not (85 <= len(placed) <= 125):
        print(f"[GREENWAY] WARNING: placed count {len(placed)} outside 85-125 target window!", flush=True)

    # Save placements.json following exact SionCuratedPropsRenderer schema
    counts_by_asset = Counter(p["asset"] for p in placed)
    counts_by_zone = Counter(p["zone"] for p in placed)
    y_offs = [p["yOffset"] for p in placed]
    doc = {
        "version": 1,
        "zone": "sion_rhone_greenway",
        "notes": (
            "Sion Rhone River Greenway, Domaine des Iles & Borgne Confluence Recreation "
            "(-1.00..-1.40 m buried skirts, pads >= +0.14 m). Grounded via grounding='terrain' "
            "(alignToSlope=false) to heightmap_05m.u16z (zigzag-decoded SampleBaseDemBilinear). "
            "Dense 0.5 m interior grid audited across actual rotated GLB bounds: RSTR hits=0, "
            "full 3x3 RCGA bldg >= 4.0 m, tracks/crossings >= 8.0 m, trees >= 4.0 m, "
            "water alpha margin >= 4.0 m, prior curated manifests >= 5.0 m. Zero C# edits."
        ),
        "total_bytes": total_bytes,
        "count": len(placed),
        "y_offset_range": [round(min(y_offs), 3), round(max(y_offs), 3)] if y_offs else [0.0, 0.0],
        "grounding_margins_min_m": {
            "worst_deck_margin": round(min_deck_margin, 3),
            "worst_skirt_margin": round(min_skirt_margin, 3),
            "max_dense_dem_dy": round(max_dem_dy_seen, 3),
        },
        "clearances_min_m": {
            "water": 4.0,
            "building_3x3_rcga": round(min_bldg_seen, 2),
            "graded_cut": round(min_track_seen, 2),
            "tree": round(min_tree_seen, 2),
            "existing_curated": round(min_exist_seen, 2),
        },
        "rstr_hits": 0,
        "water_hits": 0,
        "counts_by_asset": dict(counts_by_asset),
        "counts_by_zone": dict(counts_by_zone),
        "placements": placed,
    }
    out_json = out_dir / "placements.json"
    out_json.write_text(json.dumps(doc, indent=2), encoding="utf-8")
    print(f"[GREENWAY] Wrote {out_json} ({len(placed)} placements)", flush=True)
    print(f"[GREENWAY] Margins: deck>={min_deck_margin:.3f}m, skirt>={min_skirt_margin:.3f}m, max_dy={max_dem_dy_seen:.3f}m", flush=True)
    print(f"[GREENWAY] Clearances: bldg>={min_bldg_seen:.2f}m, track>={min_track_seen:.2f}m, "
          f"tree>={min_tree_seen:.2f}m, exist>={min_exist_seen:.2f}m, rstr_hits=0, water_hits=0", flush=True)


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
        _place_in_venv(args.out_dir)
    else:
        _build_in_blender(args.out_dir, args.preview_dir)


if __name__ == "__main__":
    main()
