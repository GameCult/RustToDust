#!/usr/bin/env python3
"""Blender 5.3.1 generator & grounded placement builder for Place de la Planta
Grand Civic Esplanade & Valais Cantonal Plaza (`place_de_la_planta`).

Outputs (strictly inside owned paths):
  - assets/kits/sion/props/place_de_la_planta/planta_monument_obelisk.glb
  - assets/kits/sion/props/place_de_la_planta/planta_parking_glass_pavilion.glb
  - assets/kits/sion/props/place_de_la_planta/planta_water_mirror_basin.glb
  - assets/kits/sion/props/place_de_la_planta/planta_cantonal_flagpole_trio.glb
  - assets/kits/sion/props/place_de_la_planta/planta_market_pavilion_kiosk.glb
  - assets/kits/sion/props/place_de_la_planta/planta_granite_bench_planter_bay.glb
  - assets/kits/sion/props/place_de_la_planta/placements.json

Hard Contracts:
  - Uncompressed GLB v2 only (NO Draco, NO meshopt, NO KTX2, doubleSided=false, zero *_lod1.glb).
  - Embedded JPEG textures only (except untextured translucent "window_glass" with alphaMode: "BLEND").
  - Total GLB footprint strictly <= 1.35 MiB (1,415,577 bytes).
  - Single-sided outward graphic quads: NO recalc_face_normals(); explicit CCW winding; flip u on -Z; dot > 0.99.
  - Auto-loaded by client/SionCuratedPropsRenderer.cs (zero C# edits).
  - Dense 0.5 m interior grounding matching SionMapLoader.SampleBaseDemBilinear:
      pad_top + yOffset >= max_dense_y + 0.045 m, worst_skirt_margin > 0.25 m.
  - Dense 0.5 m interior RSTR check: surfaceClass == 1 and flags == 0 (never carriageway/curb/markings/straddling).
  - Zero overlap with RCGA buildings, tracks_sion.rdtk, crossings_sion.json, trees_sion.bin, water,
    and ALL prior curated manifests under assets/kits/sion/props/** & landmarks/**.

Usage:
  1) Build GLBs + beauty renders (Blender 5.3.1):
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/build_place_de_la_planta.py -- \\
       --preview-dir <scratch/artist-w12a>

  2) Place & audit placements.json (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_place_de_la_planta.py --place-only \\
       --preview-dir <scratch/artist-w12a>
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
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "place_de_la_planta"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.35 * 1024 * 1024)  # 1,415,577 bytes hard ceiling

PROP_NAMES = [
    "planta_monument_obelisk",
    "planta_parking_glass_pavilion",
    "planta_water_mirror_basin",
    "planta_cantonal_flagpole_trio",
    "planta_market_pavilion_kiosk",
    "planta_granite_bench_planter_bay",
]

# Top pad heights above local Y=0 (skirt depth enforced directly in geometry & audited from GLB)
PROP_SPECS: dict[str, dict[str, float]] = {
    "planta_monument_obelisk":          {"pad_top": 0.22, "skirt": 1.20, "cull": 760.0},
    "planta_parking_glass_pavilion":    {"pad_top": 0.16, "skirt": 1.20, "cull": 680.0},
    "planta_water_mirror_basin":        {"pad_top": 0.18, "skirt": 1.00, "cull": 640.0},
    "planta_cantonal_flagpole_trio":    {"pad_top": 0.20, "skirt": 1.00, "cull": 800.0},
    "planta_market_pavilion_kiosk":     {"pad_top": 0.16, "skirt": 1.00, "cull": 620.0},
    "planta_granite_bench_planter_bay": {"pad_top": 0.12, "skirt": 0.90, "cull": 540.0},
}

# Clean 5x7 bitmap font with French accents for Swiss civic signage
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
    "R": ("####.", "#...#", "#...#", "####.", "#.#..", "#..#.", "#...#"),
    "S": (".####", "#....", "#....", ".###.", "....#", "....#", "####."),
    "T": ("#####", "..#..", "..#..", "..#..", "..#..", "..#..", "..#.."),
    "U": ("#...#", "#...#", "#...#", "#...#", "#...#", "#...#", ".###."),
    "V": ("#...#", "#...#", "#...#", "#...#", "#...#", ".#.#.", "..#.."),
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
    "·": (".....", ".....", ".....", "..#..", ".....", ".....", "....."),
    " ": (".....", ".....", ".....", ".....", ".....", ".....", "....."),
    "É": ("...#.", "..#..", "#####", "#....", "####.", "#....", "#####"),
    "À": (".#...", "..#..", ".###.", "#...#", "#####", "#...#", "#...#"),
}


# ---------------------------------------------------------------------------
# Pure-Python PNG writer, bitmap text, and strict GLB v2 auditor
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


def _draw_star(canvas, cx: float, cy: float, r_outer: float, r_inner: float, color: tuple[int, int, int]) -> None:
    """Draw a crisp 5-pointed star onto an RGB uint8 numpy canvas."""
    import numpy as np
    h, w = canvas.shape[:2]
    x0, x1 = max(0, int(cx - r_outer - 1)), min(w, int(cx + r_outer + 2))
    y0, y1 = max(0, int(cy - r_outer - 1)), min(h, int(cy + r_outer + 2))
    pts = []
    for k in range(10):
        ang = -math.pi * 0.5 + k * math.pi / 5.0
        r = r_outer if k % 2 == 0 else r_inner
        pts.append((cx + math.cos(ang) * r, cy + math.sin(ang) * r))
    for py in range(y0, y1):
        for px in range(x0, x1):
            inside = False
            x, y = px + 0.5, py + 0.5
            j = 9
            for i in range(10):
                xi, yi = pts[i]
                xj, yj = pts[j]
                if ((yi > y) != (yj > y)) and (x < (xj - xi) * (y - yi) / (yj - yi + 1e-9) + xi):
                    inside = not inside
                j = i
            if inside:
                canvas[py, px] = color


def audit_glb(glb_path: pathlib.Path, require_window_glass: bool = False) -> dict[str, Any]:
    """Validate GLB v2 header, extensions, JPEG MIME, doubleSided=false, and window_glass contract."""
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

    mats = gltf.get("materials", [])
    bad_ds = [mat.get("name", f"#{i}") for i, mat in enumerate(mats) if mat.get("doubleSided", False)]
    if bad_ds:
        raise RuntimeError(f"doubleSided=true materials in {glb_path.name}: {bad_ds}")

    found_wg = False
    for mat in mats:
        if mat.get("name") == "window_glass":
            found_wg = True
            if mat.get("alphaMode") != "BLEND":
                raise RuntimeError(f"window_glass in {glb_path.name} has alphaMode={mat.get('alphaMode')!r}, expected 'BLEND'")
            pbr = mat.get("pbrMetallicRoughness", {})
            if "baseColorTexture" in pbr:
                raise RuntimeError(f"window_glass in {glb_path.name} MUST be untextured!")
    if require_window_glass and not found_wg:
        raise RuntimeError(f"Expected untextured 'window_glass' BLEND material in {glb_path.name}")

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
        "materials": len(mats),
        "images": len(gltf.get("images", [])),
        "mimes": mimes,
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

    # -----------------------------------------------------------------------
    # Compact procedural tileable JPEG PBR texture baking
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

        def make_ashlar(seed: int, base_rgb, mortar_rgb, n_rows: int = 8, q_a: int = 72, q_n: int = 64):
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
                edge = np.minimum(np.clip(np.minimum(u, 1.0 - u) / 0.05, 0.0, 1.0),
                                  np.clip(np.minimum(v, 1.0 - v) / 0.08, 0.0, 1.0))
                t_lut = rng.uniform(0.86, 1.12, n_st).astype(np.float32)
                tone[m] = t_lut[sid]
                h[m] = (0.35 + 0.65 * edge)[m]
                mortar[m] = (1.0 - edge)[m]
            grain = _tileable_fbm(res, [(8, 0.35), (24, 0.35), (64, 0.30)], seed + 11)
            h = np.clip(h * 0.8 + grain * 0.2, 0.0, 1.0)
            alb = np.zeros((res, res, 3), dtype=np.float32)
            for c in range(3):
                stone_c = base_rgb[c] * tone * (0.88 + 0.24 * grain)
                alb[..., c] = stone_c * (1.0 - mortar * 0.72) + mortar_rgb[c] * (mortar * 0.72)
            return np.clip(alb * 255.0, 0, 255).astype(np.uint8), _height_to_normal(h, 4.0), q_a, q_n

        # 1) Dark dressed Valais granite (basin, plinth, bollards, curb)
        alb_dg, nrm_dg, qa, qn = make_ashlar(1201, (0.28, 0.29, 0.31), (0.15, 0.16, 0.17), n_rows=8)
        out["granite_dark"] = {
            "albedo": _save_jpeg(tex_dir, "granite_dark_alb", alb_dg, qa),
            "normal": _save_jpeg(tex_dir, "granite_dark_nrm", nrm_dg, qn),
        }

        # 2) Pale Valais granite / Sion civic limestone (obelisk, steps, benches)
        alb_lg, nrm_lg, qa, qn = make_ashlar(1202, (0.72, 0.70, 0.64), (0.48, 0.46, 0.42), n_rows=8)
        out["granite_light"] = {
            "albedo": _save_jpeg(tex_dir, "granite_light_alb", alb_lg, qa),
            "normal": _save_jpeg(tex_dir, "granite_light_nrm", nrm_lg, qn),
        }

        # 3) Standing-seam patinated zinc roof (market kiosk)
        yy = np.arange(res, dtype=np.float32)[:, None] / res
        xx = np.arange(res, dtype=np.float32)[None, :] / res
        sx = xx * 14.0
        su = sx - np.floor(sx)
        rib = np.exp(-((np.minimum(su, 1.0 - su)) / 0.055) ** 2)
        pat = _tileable_fbm(res, [(6, 0.45), (18, 0.35), (48, 0.20)], 1203)
        alb_zinc = np.stack([
            0.31 + 0.09 * pat - 0.05 * rib,
            0.34 + 0.09 * pat - 0.05 * rib,
            0.37 + 0.10 * pat - 0.05 * rib,
        ], axis=-1)
        out["zinc_seam"] = {
            "albedo": _save_jpeg(tex_dir, "zinc_seam_alb", np.clip(alb_zinc * 255.0, 0, 255).astype(np.uint8), 70),
            "normal": _save_jpeg(tex_dir, "zinc_seam_nrm", _height_to_normal(0.75 * rib + 0.25 * pat, 4.4), 64),
        }

        # 4) Warm Swiss hardwood / Alpine larch slats (benches, kiosk)
        n_planks = 8
        py = yy * n_planks
        pid = np.floor(py).astype(np.int32)
        pv = py - pid
        seam = np.clip(np.minimum(pv, 1.0 - pv) / 0.06, 0.0, 1.0)
        rng = np.random.default_rng(1204)
        p_tone = rng.uniform(0.84, 1.12, n_planks).astype(np.float32)[pid[:, 0]][:, None]
        gu = _tileable_fbm(res, [(4, 0.3), (16, 0.4), (64, 0.3)], 1205)
        streak = 0.5 + 0.5 * np.sin((yy * 50.0 + gu * 4.2) * math.pi)
        wval = p_tone * (0.76 + 0.24 * streak) * (0.42 + 0.58 * seam)
        alb_wood = np.stack([0.58 * wval, 0.36 * wval, 0.20 * wval], axis=-1)
        out["hardwood"] = {
            "albedo": _save_jpeg(tex_dir, "hardwood_alb", np.clip(alb_wood * 255.0, 0, 255).astype(np.uint8), 72),
            "normal": _save_jpeg(tex_dir, "hardwood_nrm", _height_to_normal(0.65 * seam + 0.35 * streak, 3.6), 62),
        }

        # 5) Weathered Corten steel (planter curbs)
        cn = _tileable_fbm(res, [(6, 0.4), (18, 0.35), (48, 0.25)], 1206)
        alb_corten = np.stack([
            0.46 + 0.16 * (cn - 0.5),
            0.22 + 0.10 * (cn - 0.5),
            0.12 + 0.06 * (cn - 0.5),
        ], axis=-1)
        out["corten"] = {
            "albedo": _save_jpeg(tex_dir, "corten_alb", np.clip(alb_corten * 255.0, 0, 255).astype(np.uint8), 70),
        }

        # 6) Dark garden soil for lime-tree planter
        sn = _tileable_fbm(res, [(8, 0.35), (24, 0.35), (64, 0.30)], 1207)
        alb_soil = np.stack([0.20 + 0.10 * sn, 0.15 + 0.07 * sn, 0.10 + 0.05 * sn], axis=-1)
        out["soil"] = {
            "albedo": _save_jpeg(tex_dir, "soil_alb", np.clip(alb_soil * 255.0, 0, 255).astype(np.uint8), 66),
        }

        # 7) Swiss Blue illuminated Parking Sign: "P / PARKING DE LA PLANTA" (256x384 crisp!)
        ps = np.zeros((384, 256, 3), dtype=np.uint8)
        ps[:, :] = (16, 68, 148)  # authentic Swiss road-sign blue
        # Crisp white border
        ps[10:18, 10:246] = (242, 245, 250)
        ps[366:374, 10:246] = (242, 245, 250)
        ps[10:374, 10:18] = (242, 245, 250)
        ps[10:374, 238:246] = (242, 245, 250)
        # Big white P emblem box
        ps[38:192, 50:206] = (244, 246, 250)
        ps[48:182, 60:196] = (16, 68, 148)
        tw_p = _text_width("P", 14, 1)
        _draw_text(ps, "P", (256 - tw_p) // 2, 66, 14, (248, 250, 255), gap=1)
        # Crisp title lines
        tw1 = _text_width("PARKING", 4, 1)
        _draw_text(ps, "PARKING", (256 - tw1) // 2, 222, 4, (246, 248, 252), gap=1)
        tw2 = _text_width("DE LA", 3, 1)
        _draw_text(ps, "DE LA", (256 - tw2) // 2, 266, 3, (224, 236, 250), gap=1)
        tw3 = _text_width("PLANTA", 4, 1)
        _draw_text(ps, "PLANTA", (256 - tw3) // 2, 304, 4, (246, 248, 252), gap=1)
        # Subtle red Valais underline bar
        ps[344:354, 42:214] = (210, 38, 38)
        out["sign_parking"] = {
            "albedo": _save_jpeg(tex_dir, "sign_parking", ps, 84),
        }

        # 8) Market Pavilion chalkboard sign: "MARCHÉ DE SION" (512x160 crisp!)
        ms = np.zeros((160, 512, 3), dtype=np.uint8)
        ms[:, :] = (28, 36, 32)  # dark slate chalkboard
        ms[6:13, 6:506] = (214, 194, 152)
        ms[147:154, 6:506] = (214, 194, 152)
        ms[6:154, 6:13] = (214, 194, 152)
        ms[6:154, 499:506] = (214, 194, 152)
        # Valais red/white heraldic corner bars
        ms[13:147, 13:29] = (196, 32, 32)
        ms[13:147, 483:499] = (242, 240, 234)
        tw_m1 = _text_width("MARCHÉ DE SION", 5, 1)
        _draw_text(ms, "MARCHÉ DE SION", (512 - tw_m1) // 2, 42, 5, (248, 244, 228), gap=1)
        tw_m2 = _text_width("VENDREDI · VALAIS", 3, 1)
        _draw_text(ms, "VENDREDI · VALAIS", (512 - tw_m2) // 2, 102, 3, (226, 206, 150), gap=1)
        out["sign_market"] = {
            "albedo": _save_jpeg(tex_dir, "sign_market", ms, 84),
        }

        # 9) Bronze relief plaque with Valais 13-star crest for obelisk (256x256)
        pl = np.zeros((256, 256, 3), dtype=np.uint8)
        pl[:, :] = (82, 58, 30)  # patinated dark bronze
        pl[10:20, 10:246] = (168, 128, 62)
        pl[236:246, 10:246] = (168, 128, 62)
        pl[10:246, 10:20] = (168, 128, 62)
        pl[10:246, 236:246] = (168, 128, 62)
        # Central shield outline
        pl[34:146, 78:178] = (176, 136, 68)
        pl[40:140, 84:128] = (196, 158, 86)   # left half (white heraldic field in bronze)
        pl[40:140, 128:172] = (118, 42, 34)   # right half (red heraldic field in bronze)
        # 13 stars (4 left, 4 right, 5 along center seam)
        for sy in (56, 78, 100, 122):
            _draw_star(pl, 106, sy, 7.0, 3.0, (112, 38, 30))
            _draw_star(pl, 150, sy, 7.0, 3.0, (218, 186, 108))
        for sy in (48, 68, 90, 112, 132):
            _draw_star(pl, 128, sy, 6.2, 2.7, (230, 198, 116))
        tw_o1 = _text_width("SION", 4, 1)
        _draw_text(pl, "SION", (256 - tw_o1) // 2, 162, 4, (218, 182, 106), gap=1)
        tw_o2 = _text_width("VALAIS · 1815", 2, 1)
        _draw_text(pl, "VALAIS · 1815", (256 - tw_o2) // 2, 206, 2, (198, 164, 94), gap=1)
        out["plaque_valais"] = {
            "albedo": _save_jpeg(tex_dir, "plaque_valais", pl, 84),
        }

        # 10) Heraldic Flags (256x192 each, crisp!)
        # 10a) Switzerland (white cross on red)
        fc = np.zeros((192, 256, 3), dtype=np.uint8)
        fc[:, :] = (212, 26, 26)
        fc[76:116, 68:188] = (248, 248, 248)
        fc[36:156, 108:148] = (248, 248, 248)
        out["flag_swiss"] = {"albedo": _save_jpeg(tex_dir, "flag_swiss", fc, 82)}

        # 10b) Valais (vertical white | red with 13 alternating stars)
        fv = np.zeros((192, 256, 3), dtype=np.uint8)
        fv[:, :128] = (248, 246, 242)
        fv[:, 128:] = (212, 26, 26)
        for sy in (34, 74, 118, 158):
            _draw_star(fv, 62, sy, 15.0, 6.2, (212, 26, 26))
            _draw_star(fv, 194, sy, 15.0, 6.2, (248, 246, 242))
        for sy in (24, 60, 96, 132, 168):
            _draw_star(fv, 128, sy, 13.5, 5.6, (212, 26, 26))
            # Right half of center stars in white
            sub_mask = np.zeros((192, 128), dtype=bool)
            tmp = np.zeros((192, 256, 3), dtype=np.uint8)
            _draw_star(tmp, 128, sy, 13.5, 5.6, (255, 255, 255))
            m = (tmp[:, 128:, 0] > 128)
            fv[:, 128:][m] = (248, 246, 242)
        out["flag_valais"] = {"albedo": _save_jpeg(tex_dir, "flag_valais", fv, 84)}

        # 10c) Sion (authentic horizontal white/red with 2 heraldic 6/5-pt stars in upper red)
        fs = np.zeros((192, 256, 3), dtype=np.uint8)
        fs[:96, :] = (212, 26, 26)
        fs[96:, :] = (248, 246, 242)
        _draw_star(fs, 82, 48, 22.0, 9.2, (248, 246, 242))
        _draw_star(fs, 174, 48, 22.0, 9.2, (248, 246, 242))
        out["flag_sion"] = {"albedo": _save_jpeg(tex_dir, "flag_sion", fs, 82)}

        return out

    def _make_pbr_mat(name: str, tex_entry: dict[str, pathlib.Path] | None,
                      base_col=(0.5, 0.5, 0.5, 1.0), roughness: float = 0.78,
                      metallic: float = 0.0, alpha: float = 1.0,
                      emission=None, emission_strength: float = 0.0):
        mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        nt = mat.node_tree
        nt.nodes.clear()
        out_n = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        bsdf.inputs["Roughness"].default_value = roughness
        bsdf.inputs["Metallic"].default_value = metallic
        if alpha < 1.0:
            bsdf.inputs["Alpha"].default_value = alpha
            mat.blend_method = "BLEND" if hasattr(mat, "blend_method") else "OPAQUE"
            mat.use_backface_culling = True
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
        # Note: window_glass MUST be untextured and named exactly "window_glass" with BLEND alpha!
        return {
            "granite_dark": _make_pbr_mat("ValaisGraniteDark", tex["granite_dark"], roughness=0.72),
            "granite_light": _make_pbr_mat("ValaisGraniteLight", tex["granite_light"], roughness=0.80),
            "granite_wet": _make_pbr_mat("ValaisGraniteWet", tex["granite_dark"], roughness=0.22),
            "zinc_seam": _make_pbr_mat("StandingSeamZinc", tex["zinc_seam"], roughness=0.42, metallic=0.68),
            "hardwood": _make_pbr_mat("SwissHardwood", tex["hardwood"], roughness=0.74),
            "corten": _make_pbr_mat("CortenSteel", tex["corten"], roughness=0.78, metallic=0.35),
            "soil": _make_pbr_mat("PlanterSoil", tex["soil"], roughness=0.96),
            "dark_steel": _make_pbr_mat("BrushedDarkSteel", None, base_col=(0.045, 0.050, 0.056, 1.0), roughness=0.36, metallic=0.88),
            "stainless": _make_pbr_mat("StainlessSteel", None, base_col=(0.76, 0.79, 0.82, 1.0), roughness=0.18, metallic=0.96),
            "bronze": _make_pbr_mat("MonumentBronze", None, base_col=(0.56, 0.40, 0.16, 1.0), roughness=0.34, metallic=0.88),
            "gold": _make_pbr_mat("GildedBronze", None, base_col=(0.88, 0.68, 0.22, 1.0), roughness=0.22, metallic=0.95),
            "water_mirror": _make_pbr_mat("PlantaWaterMirror", None, base_col=(0.03, 0.18, 0.22, 1.0), roughness=0.06, metallic=0.22),
            "water_plume": _make_pbr_mat("WaterJetPlume", None, base_col=(0.86, 0.94, 0.98, 1.0), roughness=0.24, alpha=0.58),
            "window_glass": _make_pbr_mat("window_glass", None, base_col=(0.46, 0.62, 0.72, 1.0), roughness=0.08, metallic=0.05, alpha=0.34),
            "opal_glass": _make_pbr_mat("LanternOpalGlass", None, base_col=(0.98, 0.92, 0.76, 1.0), roughness=0.22,
                                        emission=(1.0, 0.86, 0.56, 1.0), emission_strength=1.6),
            "bark_lime": _make_pbr_mat("LimeBark", None, base_col=(0.18, 0.15, 0.12, 1.0), roughness=0.92),
            "lime_leaf_a": _make_pbr_mat("LimeLeafDark", None, base_col=(0.055, 0.18, 0.036, 1.0), roughness=0.78),
            "lime_leaf_b": _make_pbr_mat("LimeLeafBright", None, base_col=(0.12, 0.28, 0.048, 1.0), roughness=0.76),
            "sign_parking": _make_pbr_mat("SignParkingPlanta", tex["sign_parking"], roughness=0.28,
                                          emission=(0.08, 0.22, 0.42, 1.0), emission_strength=0.45),
            "sign_market": _make_pbr_mat("SignMarcheSion", tex["sign_market"], roughness=0.76),
            "plaque_valais": _make_pbr_mat("PlaqueValaisCrest", tex["plaque_valais"], roughness=0.38, metallic=0.68),
            "flag_swiss": _make_pbr_mat("FlagSwitzerland", tex["flag_swiss"], roughness=0.84),
            "flag_valais": _make_pbr_mat("FlagValais", tex["flag_valais"], roughness=0.84),
            "flag_sion": _make_pbr_mat("FlagSion", tex["flag_sion"], roughness=0.84),
            "crate_wood": _make_pbr_mat("MarketCrate", None, base_col=(0.48, 0.34, 0.19, 1.0), roughness=0.86),
            "produce_red": _make_pbr_mat("ProduceAppleRed", None, base_col=(0.58, 0.04, 0.04, 1.0), roughness=0.52),
            "produce_gold": _make_pbr_mat("ProduceApricot", None, base_col=(0.76, 0.38, 0.04, 1.0), roughness=0.56),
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
            self.quad_checks: list[tuple[Any, Any]] = []  # (face, expected_normal_Vector)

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

        def add_box(self, center, size, rot_deg=(0, 0, 0), mat="granite_dark", uv_scale: float = 0.55):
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
                    rot_deg=(0, 0, 0), mat="granite_dark", uv_scale: float = 0.55):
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
                       scale=(1.0, 1.0, 1.0), mat="lime_leaf_a"):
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
            """Create an explicit single-sided outward-facing graphic quad WITHOUT recalc_face_normals!"""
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
            if f.normal.dot(en) < 0.0:
                raise RuntimeError(f"Quad winding error in {self.name}: normal {f.normal} vs expected {en}")
            self.quad_checks.append((f, en))
            return f

        def add_fluttering_flag(self, pole_x: float, pole_y: float, z_bot: float,
                                width: float, height: float, mat: str, seed_phase: float = 0.0):
            """Build a solid thin double-surfaced gently waving flag so doubleSided=false looks crisp from all angles."""
            nx, nz = 8, 4
            thick = 0.018
            front_grid = []
            back_grid = []
            for ix in range(nx + 1):
                u = ix / nx
                row_f = []
                row_b = []
                for iz in range(nz + 1):
                    v = iz / nz
                    fx = pole_x + 0.045 + u * width
                    fz = z_bot + v * height - 0.06 * u * u
                    wave = (0.05 + 0.14 * u) * math.sin(u * 4.4 + seed_phase + v * 0.6)
                    row_f.append(self.bm.verts.new(Vector((fx, pole_y + wave + thick * 0.5, fz))))
                    row_b.append(self.bm.verts.new(Vector((fx, pole_y + wave - thick * 0.5, fz))))
                front_grid.append(row_f)
                back_grid.append(row_b)
            mi = self._mid(mat)
            for ix in range(nx):
                u0, u1 = ix / nx, (ix + 1) / nx
                for iz in range(nz):
                    v0, v1 = iz / nz, (iz + 1) / nz
                    # Front face (+Y outward)
                    ff = self.bm.faces.new([
                        front_grid[ix][iz], front_grid[ix][iz + 1],
                        front_grid[ix + 1][iz + 1], front_grid[ix + 1][iz],
                    ])
                    ff.material_index = mi
                    for lp, uv in zip(ff.loops, [(u0, v0), (u0, v1), (u1, v1), (u1, v0)]):
                        lp[self.uv_layer].uv = uv
                    # Back face (-Y outward; keep hoist at ix=0 -> u=0 so white hoist stays at flagpole on BOTH sides!)
                    fb = self.bm.faces.new([
                        back_grid[ix + 1][iz], back_grid[ix + 1][iz + 1],
                        back_grid[ix][iz + 1], back_grid[ix][iz],
                    ])
                    fb.material_index = mi
                    for lp, uv in zip(fb.loops, [(u1, v0), (u1, v1), (u0, v1), (u0, v0)]):
                        lp[self.uv_layer].uv = uv

        def finish(self):
            self.bm.normal_update()
            # Assert EVERY registered outward graphic quad kept dot > 0.99!
            for f, en in self.quad_checks:
                d = f.normal.dot(en)
                if d <= 0.99:
                    raise RuntimeError(f"Outward graphic quad normal failed in {self.name}: dot={d:.4f} <= 0.99")
            mesh = bpy.data.meshes.new(self.name)
            self.bm.to_mesh(mesh)
            self.bm.free()
            for key in self.mat_order:
                mesh.materials.append(self.mats[key])
            obj = bpy.data.objects.new(self.name, mesh)
            bpy.context.scene.collection.objects.link(obj)
            return obj

    # -----------------------------------------------------------------------
    # 6 High-Craft Valais Civic Props (Blender Z-up, glTF Y-up)
    # -----------------------------------------------------------------------

    def build_monument_obelisk(mats):
        mb = MeshBuilder("planta_monument_obelisk", mats)
        # -1.20 m buried dark-granite foundation skirt
        mb.add_box((0, 0, -0.60), (3.10, 3.10, 1.20), mat="granite_dark", uv_scale=0.45)
        # 3-tier stepped civic plinth (pad_top = +0.22 m)
        mb.add_box((0, 0, 0.11), (3.20, 3.20, 0.22), mat="granite_dark", uv_scale=0.50)
        mb.add_box((0, 0, 0.34), (2.45, 2.45, 0.24), mat="granite_dark", uv_scale=0.55)
        mb.add_box((0, 0, 0.56), (1.85, 1.85, 0.20), mat="granite_light", uv_scale=0.60)
        # Molded pedestal block
        mb.add_box((0, 0, 1.18), (1.36, 1.36, 1.06), mat="granite_light", uv_scale=0.55)
        mb.add_box((0, 0, 1.77), (1.54, 1.54, 0.14), mat="granite_dark", uv_scale=0.60)
        # Tapered limestone obelisk shaft + crisp pyramidion + gilded bronze finial
        mb.add_cyl((0, 0, 3.84), 0.58, 0.36, 4.0, segs=4, rot_deg=(0, 0, 45), mat="granite_light", uv_scale=0.48)
        mb.add_cyl((0, 0, 6.14), 0.36, 0.02, 0.62, segs=4, rot_deg=(0, 0, 45), mat="bronze", uv_scale=0.80)
        mb.add_sphere((0, 0, 6.50), 0.09, segs=10, rings=6, mat="gold")
        # 4 corner bronze-capped granite bollards around the plinth
        for sx in (-1.38, 1.38):
            for sy in (-1.38, 1.38):
                mb.add_cyl((sx, sy, 0.48), 0.11, 0.095, 0.62, segs=10, mat="granite_dark")
                mb.add_sphere((sx, sy, 0.80), 0.10, segs=10, rings=6, mat="bronze")
        # Outward-facing bronze relief plaques with Valais 13-star crest on all 4 sides
        pw, pz0, pz1, d = 0.42, 0.78, 1.56, 0.692
        mb.add_outward_quad((-pw, -d, pz0), (pw, -d, pz0), (pw, -d, pz1), (-pw, -d, pz1), (0, -1, 0), "plaque_valais")
        mb.add_outward_quad((pw, d, pz0), (-pw, d, pz0), (-pw, d, pz1), (pw, d, pz1), (0, 1, 0), "plaque_valais")
        mb.add_outward_quad((d, -pw, pz0), (d, pw, pz0), (d, pw, pz1), (d, -pw, pz1), (1, 0, 0), "plaque_valais")
        mb.add_outward_quad((-d, pw, pz0), (-d, -pw, pz0), (-d, -pw, pz1), (-d, pw, pz1), (-1, 0, 0), "plaque_valais")
        return mb.finish()

    def build_parking_glass_pavilion(mats):
        mb = MeshBuilder("planta_parking_glass_pavilion", mats)
        # -1.20 m buried dark-granite stairwell foundation skirt
        mb.add_box((0, 0, -0.60), (5.20, 3.00, 1.20), mat="granite_dark", uv_scale=0.45)
        # Ground-level plinth pad (pad_top = +0.16 m)
        mb.add_box((0, 0, 0.08), (5.32, 3.12, 0.16), mat="granite_dark", uv_scale=0.50)
        # Granite stairwell parapet (open entry on +X end)
        mb.add_box((-0.20, -1.32, 0.46), (4.60, 0.24, 0.60), mat="granite_dark", uv_scale=0.55)
        mb.add_box((-0.20, 1.32, 0.46), (4.60, 0.24, 0.60), mat="granite_dark", uv_scale=0.55)
        mb.add_box((-2.40, 0.0, 0.46), (0.24, 2.88, 0.60), mat="granite_dark", uv_scale=0.55)
        # Wet beveled coping caps
        mb.add_box((-0.20, -1.32, 0.79), (4.70, 0.30, 0.06), mat="granite_wet")
        mb.add_box((-0.20, 1.32, 0.79), (4.70, 0.30, 0.06), mat="granite_wet")
        mb.add_box((-2.40, 0.0, 0.79), (0.30, 2.94, 0.06), mat="granite_wet")
        # Visible descending interior granite steps + stainless handrail
        for s in range(6):
            mb.add_box((1.40 - s * 0.56, 0.0, 0.14 - s * 0.12), (0.58, 2.30, 0.16), mat="granite_light")
        mb.add_cyl_between((1.65, -0.95, 0.96), (-1.40, -0.95, 0.24), 0.03, 0.03, segs=8, mat="stainless")
        mb.add_cyl_between((1.65, 0.95, 0.96), (-1.40, 0.95, 0.24), 0.03, 0.03, segs=8, mat="stainless")
        # Brushed dark-steel structural frame & cantilevered canopy roof
        for px in (-2.34, -0.20, 1.98):
            for py in (-1.26, 1.26):
                z_mid = 1.90 if px < 1.5 else 1.56
                z_h = 2.16 if px < 1.5 else 2.84
                mb.add_box((px, py, z_mid), (0.14, 0.14, z_h), mat="dark_steel")
        mb.add_box((-0.05, 0.0, 3.04), (5.50, 3.30, 0.18), mat="dark_steel", uv_scale=0.45)
        mb.add_box((-0.05, 0.0, 3.15), (5.36, 3.16, 0.06), mat="zinc_seam", uv_scale=0.55)
        # Translucent untextured "window_glass" stairwell enclosure panels (alphaMode: "BLEND")
        # Back, left & right glass walls (slightly inset from steel frame)
        mb.add_box((-0.20, -1.28, 1.88), (4.40, 0.03, 2.08), mat="window_glass")
        mb.add_box((-0.20, 1.28, 1.88), (4.40, 0.03, 2.08), mat="window_glass")
        mb.add_box((-2.36, 0.0, 1.88), (0.03, 2.52, 2.08), mat="window_glass")
        # Illuminated Swiss Blue "P / PARKING DE LA PLANTA" totem beside entry (+X, -Y corner)
        mb.add_box((2.32, -1.16, 1.62), (0.18, 0.72, 2.94), mat="dark_steel")
        mb.add_box((2.32, -1.16, 2.28), (0.20, 0.66, 0.98), mat="dark_steel")
        # Front (+X) & back (-X) single-sided outward graphic quads (dot > 0.99 asserted!)
        mb.add_outward_quad(
            (2.425, -1.46, 1.82), (2.425, -0.86, 1.82), (2.425, -0.86, 2.74), (2.425, -1.46, 2.74),
            (1, 0, 0), "sign_parking",
        )
        mb.add_outward_quad(
            (2.215, -0.86, 1.82), (2.215, -1.46, 1.82), (2.215, -1.46, 2.74), (2.215, -0.86, 2.74),
            (-1, 0, 0), "sign_parking",
        )
        return mb.finish()

    def build_water_mirror_basin(mats):
        mb = MeshBuilder("planta_water_mirror_basin", mats)
        # -1.00 m buried dark-granite foundation skirt
        mb.add_box((0, 0, -0.50), (5.00, 2.60, 1.00), mat="granite_dark", uv_scale=0.45)
        # Base apron slab (pad_top = +0.18 m)
        mb.add_box((0, 0, 0.09), (5.20, 2.80, 0.18), mat="granite_dark", uv_scale=0.50)
        # Wet beveled stone coping rim
        mb.add_box((0, -1.24, 0.34), (5.24, 0.34, 0.34), mat="granite_wet", uv_scale=0.55)
        mb.add_box((0, 1.24, 0.34), (5.24, 0.34, 0.34), mat="granite_wet", uv_scale=0.55)
        mb.add_box((-2.44, 0, 0.34), (0.34, 2.18, 0.34), mat="granite_wet", uv_scale=0.55)
        mb.add_box((2.44, 0, 0.34), (0.34, 2.18, 0.34), mat="granite_wet", uv_scale=0.55)
        # Shallow reflective water-mirror surface
        mb.add_box((0, 0, 0.38), (4.54, 2.14, 0.06), mat="water_mirror")
        # 5 stainless jet nozzles + crisp vertical water-plume cones
        for jx in (-1.6, -0.8, 0.0, 0.8, 1.6):
            mb.add_cyl((jx, 0, 0.44), 0.055, 0.032, 0.14, segs=10, mat="stainless")
            h_pl = 0.85 if jx == 0.0 else (0.68 if abs(jx) < 1.0 else 0.54)
            mb.add_cyl((jx, 0, 0.51 + h_pl * 0.5), 0.025, 0.095, h_pl, segs=8, mat="water_plume")
        return mb.finish()

    def build_cantonal_flagpole_trio(mats):
        mb = MeshBuilder("planta_cantonal_flagpole_trio", mats)
        # -1.00 m buried granite skirt
        mb.add_box((0, 0, -0.50), (4.30, 1.30, 1.00), mat="granite_dark", uv_scale=0.45)
        # Stepped granite ceremonial plinth (pad_top = +0.20 m)
        mb.add_box((0, 0, 0.10), (4.44, 1.44, 0.20), mat="granite_dark", uv_scale=0.50)
        mb.add_box((0, 0, 0.30), (4.00, 1.02, 0.20), mat="granite_light", uv_scale=0.55)
        # 3 tapered stainless masts: Left=Valais, Center=Switzerland (tallest), Right=Sion
        specs = [
            (-1.45, 6.20, "flag_valais", 0.0),
            (0.00, 6.90, "flag_swiss", 1.1),
            (1.45, 6.20, "flag_sion", 2.2),
        ]
        for px, h, fmat, phase in specs:
            mb.add_cyl((px, 0, 0.52), 0.14, 0.11, 0.24, segs=10, mat="dark_steel")
            mb.add_cyl((px, 0, 0.64 + h * 0.5), 0.068, 0.036, h, segs=10, mat="stainless")
            mb.add_sphere((px, 0, 0.64 + h + 0.08), 0.085, segs=10, rings=6, mat="gold")
            mb.add_fluttering_flag(px, 0.0, 0.64 + h - 1.02, 1.26, 0.88, fmat, seed_phase=phase)
        return mb.finish()

    def build_market_pavilion_kiosk(mats):
        mb = MeshBuilder("planta_market_pavilion_kiosk", mats)
        # -1.00 m buried granite skirt
        mb.add_box((0, 0, -0.50), (4.10, 2.50, 1.00), mat="granite_dark", uv_scale=0.45)
        # Base pad (pad_top = +0.16 m)
        mb.add_box((0, 0, 0.08), (4.24, 2.64, 0.16), mat="granite_dark", uv_scale=0.50)
        # Dark steel corner posts
        for px in (-1.92, 1.92):
            for py in (-1.12, 1.12):
                mb.add_box((px, py, 1.46), (0.11, 0.11, 2.60), mat="dark_steel")
        # Timber kiosk body (back wall + sides + front counter apron)
        mb.add_box((0, 1.06, 1.40), (3.84, 0.14, 2.48), mat="hardwood", uv_scale=0.55)
        mb.add_box((-1.90, 0.0, 1.40), (0.12, 2.18, 2.48), mat="hardwood", uv_scale=0.55)
        mb.add_box((1.90, 0.0, 1.40), (0.12, 2.18, 2.48), mat="hardwood", uv_scale=0.55)
        mb.add_box((0, -1.02, 0.62), (3.84, 0.16, 0.92), mat="hardwood", uv_scale=0.55)
        # Service counter granite ledge
        mb.add_box((0, -1.08, 1.11), (3.92, 0.44, 0.07), mat="granite_light", uv_scale=0.55)
        # Propped open awning shutter flap angled gently downward-forward (leaves fascia sign fully clear!)
        mb.add_box((0, -1.52, 2.02), (3.76, 0.94, 0.055), rot_deg=(18, 0, 0), mat="dark_steel")
        mb.add_cyl_between((-1.70, -1.08, 1.14), (-1.70, -1.86, 1.86), 0.02, 0.02, segs=6, mat="dark_steel")
        mb.add_cyl_between((1.70, -1.08, 1.14), (1.70, -1.86, 1.86), 0.02, 0.02, segs=6, mat="dark_steel")
        # Standing-seam zinc gable roof
        mb.add_box((0, -0.78, 3.12), (4.60, 1.88, 0.10), rot_deg=(24, 0, 0), mat="zinc_seam", uv_scale=0.50)
        mb.add_box((0, 0.78, 3.12), (4.60, 1.88, 0.10), rot_deg=(-24, 0, 0), mat="zinc_seam", uv_scale=0.50)
        mb.add_box((0, 0, 3.50), (4.64, 0.18, 0.12), mat="dark_steel")
        # Hanging chalkboard "MARCHÉ DE SION" fascia sign (high, crisp & unobstructed front -Y and back +Y)
        mb.add_box((0, -1.32, 2.58), (2.78, 0.08, 0.64), mat="dark_steel")
        mb.add_outward_quad(
            (-1.34, -1.37, 2.29), (1.34, -1.37, 2.29), (1.34, -1.37, 2.87), (-1.34, -1.37, 2.87),
            (0, -1, 0), "sign_market",
        )
        mb.add_box((0, 1.24, 2.58), (2.78, 0.08, 0.64), mat="dark_steel")
        mb.add_outward_quad(
            (1.34, 1.29, 2.29), (-1.34, 1.29, 2.29), (-1.34, 1.29, 2.87), (1.34, 1.29, 2.87),
            (0, 1, 0), "sign_market",
        )
        # Small Friday-market wooden produce crates on counter ledge
        mb.add_box((-1.05, -1.04, 1.28), (0.58, 0.36, 0.24), mat="crate_wood")
        mb.add_sphere((-1.15, -1.04, 1.42), 0.09, segs=8, rings=5, mat="produce_red")
        mb.add_sphere((-0.94, -1.04, 1.42), 0.09, segs=8, rings=5, mat="produce_red")
        mb.add_box((0.95, -1.04, 1.28), (0.58, 0.36, 0.24), mat="crate_wood")
        mb.add_sphere((0.86, -1.04, 1.42), 0.085, segs=8, rings=5, mat="produce_gold")
        mb.add_sphere((1.05, -1.04, 1.42), 0.085, segs=8, rings=5, mat="produce_gold")
        return mb.finish()

    def build_granite_bench_planter_bay(mats):
        mb = MeshBuilder("planta_granite_bench_planter_bay", mats)
        # -0.90 m buried granite skirt
        mb.add_box((0, 0, -0.45), (3.56, 1.72, 0.90), mat="granite_dark", uv_scale=0.45)
        # Ground-level granite seating apron (pad_top = +0.12 m)
        mb.add_box((0, 0, 0.06), (3.68, 1.84, 0.12), mat="granite_light", uv_scale=0.50)
        # Raised Corten-steel & granite lime-tree planter curb on -X side
        mb.add_box((-1.06, 0.0, 0.38), (1.32, 1.32, 0.52), mat="corten", uv_scale=0.55)
        mb.add_box((-1.06, 0.0, 0.65), (1.38, 1.38, 0.06), mat="granite_dark", uv_scale=0.55)
        mb.add_box((-1.06, 0.0, 0.58), (1.16, 1.16, 0.08), mat="soil", uv_scale=0.70)
        # Sculpted young Swiss lime tree (tilleul) inside planter
        mb.add_cyl((-1.06, 0.0, 1.68), 0.10, 0.06, 2.16, segs=8, mat="bark_lime")
        mb.add_sphere((-1.06, 0.0, 3.10), 0.88, segs=12, rings=7, scale=(1.05, 1.0, 0.92), mat="lime_leaf_a")
        mb.add_sphere((-0.62, 0.24, 2.95), 0.56, segs=10, rings=6, mat="lime_leaf_b")
        mb.add_sphere((-1.42, -0.22, 3.25), 0.54, segs=10, rings=6, mat="lime_leaf_b")
        mb.add_sphere((-0.96, -0.18, 3.68), 0.50, segs=10, rings=6, mat="lime_leaf_a")
        # Architectural granite & hardwood slatted bench spanning center -> +X
        mb.add_box((-0.10, 0.0, 0.32), (0.28, 0.66, 0.40), mat="granite_dark")
        mb.add_box((1.10, 0.0, 0.32), (0.28, 0.66, 0.40), mat="granite_dark")
        for sy in (-0.22, -0.07, 0.08, 0.23):
            mb.add_box((0.50, sy, 0.55), (1.62, 0.12, 0.05), mat="hardwood", uv_scale=0.75)
        # Low backrest rail slats on steel brackets
        for bx in (-0.02, 1.02):
            mb.add_box((bx, 0.28, 0.78), (0.06, 0.06, 0.42), mat="dark_steel")
        mb.add_box((0.50, 0.26, 0.88), (1.58, 0.06, 0.12), mat="hardwood", uv_scale=0.75)
        # Historic Valais cast-iron lantern bollard on +X edge
        mb.add_cyl((1.56, 0.0, 0.24), 0.14, 0.11, 0.24, segs=10, mat="dark_steel")
        mb.add_cyl((1.56, 0.0, 0.74), 0.085, 0.065, 0.76, segs=10, mat="dark_steel")
        mb.add_cyl((1.56, 0.0, 1.24), 0.10, 0.12, 0.26, segs=8, mat="opal_glass")
        mb.add_cyl((1.56, 0.0, 1.42), 0.15, 0.02, 0.14, segs=8, mat="dark_steel")
        return mb.finish()

    builders = [
        build_monument_obelisk,
        build_parking_glass_pavilion,
        build_water_mirror_basin,
        build_cantonal_flagpole_trio,
        build_market_pavilion_kiosk,
        build_granite_bench_planter_bay,
    ]

    with tempfile.TemporaryDirectory(prefix="planta_tex_") as td:
        tex_dir = pathlib.Path(td)
        tex = generate_textures(tex_dir)
        # Clean scene before building each prop
        bpy.ops.wm.read_factory_settings(use_empty=True)
        mats = make_shared_mats(tex)

        results = []
        total_bytes = 0
        for bfn in builders:
            # Hide all previous objects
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
                export_jpeg_quality=76,
            )
            req_wg = (obj.name == "planta_parking_glass_pavilion")
            stat = audit_glb(glb_path, require_window_glass=req_wg)
            results.append(stat)
            total_bytes += stat["bytes"]
            print(f"  [GLB] {stat['name']:34s}: {stat['bytes']:7,d} B | {stat['tris']:5d} tris | "
                  f"mats={stat['materials']} imgs={stat['images']} wg={stat['has_window_glass']}", flush=True)

        # Ensure zero *_lod1.glb
        lod1 = list(out_dir.glob("*_lod1.glb"))
        if lod1:
            raise RuntimeError(f"Forbidden *_lod1.glb files found: {lod1}")
        if total_bytes > MAX_TOTAL_GLB_BYTES:
            raise RuntimeError(f"Total GLB size {total_bytes:,} B exceeds 1.35 MiB ceiling ({MAX_TOTAL_GLB_BYTES:,} B)!")
        print(f"  [GLB TOTAL] {total_bytes:,} bytes ({total_bytes / (1024 * 1024):.3f} MiB <= 1.350 MiB)", flush=True)

        # Render crisp Blender beauty/inspection sheet of all 6 props!
        if preview_dir is not None:
            sc = bpy.context.scene
            sc.render.engine = "BLENDER_WORKBENCH" if False else "CYCLES"
            sc.cycles.device = "CPU"
            sc.cycles.samples = 24
            sc.cycles.use_denoising = False
            sc.render.resolution_x = 1280
            sc.render.resolution_y = 720
            sc.render.image_settings.file_format = "PNG"

            # Re-instantiate all 6 props in a clean lineup on a neutral granite ground plane
            for o in list(sc.objects):
                bpy.data.objects.remove(o, do_unlink=True)
            # World light
            world = bpy.data.worlds.new("PreviewWorld")
            sc.world = world
            world.use_nodes = True
            bg = world.node_tree.nodes.get("Background")
            if bg:
                bg.inputs["Color"].default_value = (0.72, 0.80, 0.90, 1.0)
                bg.inputs["Strength"].default_value = 0.75

            # Sun key light
            sun_data = bpy.data.lights.new("SunKey", type="SUN")
            sun_data.energy = 3.2
            sun_obj = bpy.data.objects.new("SunKey", sun_data)
            sun_obj.rotation_euler = (math.radians(52), math.radians(10), math.radians(32))
            sc.collection.objects.link(sun_obj)

            # Ground plane
            bpy.ops.mesh.primitive_plane_add(size=40.0, location=(0.0, 0.0, 0.0))
            gnd = bpy.context.active_object
            gnd.data.materials.append(mats["granite_light"])

            positions = [
                (-9.0, -3.2),
                (-1.2, -3.2),
                (6.8, -3.2),
                (-8.5, 4.2),
                (0.2, 4.2),
                (7.4, 4.2),
            ]
            for bfn, (px, py) in zip(builders, positions):
                o = bfn(mats)
                o.location = (px, py, 0.0)

            cam_data = bpy.data.cameras.new("Cam")
            cam_data.lens = 28
            cam_obj = bpy.data.objects.new("Cam", cam_data)
            cam_obj.location = (0.2, -21.5, 8.8)
            direction = Vector((-0.2, 0.8, 3.1)) - cam_obj.location
            cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
            sc.collection.objects.link(cam_obj)
            sc.camera = cam_obj

            sheet_path = preview_dir / "planta_beauty_sheet.png"
            sc.render.filepath = str(sheet_path)
            bpy.ops.render.render(write_still=True)
            print(f"  [RENDER] Wrote {sheet_path}", flush=True)

            # Close-up of market kiosk + parking pavilion sign
            cam_data.lens = 35
            cam_obj.location = (2.6, -8.8, 2.4)
            direction = Vector((-0.6, -3.2, 1.75)) - cam_obj.location
            cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
            sc.render.resolution_x = 1024
            sc.render.resolution_y = 640
            cu_path = preview_dir / "planta_pavilion_closeup.png"
            sc.render.filepath = str(cu_path)
            bpy.ops.render.render(write_still=True)
            print(f"  [RENDER] Wrote {cu_path}", flush=True)

            # Front close-up of MARCHE DE SION market kiosk
            cam_obj.location = (0.4, -2.0, 2.0)
            direction = Vector((0.2, 4.2, 1.95)) - cam_obj.location
            cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
            mk_path = preview_dir / "planta_market_closeup.png"
            sc.render.filepath = str(mk_path)
            bpy.ops.render.render(write_still=True)
            print(f"  [RENDER] Wrote {mk_path}", flush=True)


# ===========================================================================
# PART 2: GROUNDED PLACEMENT & FULL SOUL-GRADE AUDIT (VENV)
# ===========================================================================

def _place_in_venv(out_dir: pathlib.Path, preview_dir: pathlib.Path | None) -> None:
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
        stat = audit_glb(glb_path, require_window_glass=(name == "planta_parking_glass_pavilion"))
        total_bytes += stat["bytes"]
        glb_bounds[name] = read_glb_bounds(glb_path)
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.35 MiB ceiling!")
    print(f"[PLANTA] Audited 6 GLBs: {total_bytes:,} bytes ({total_bytes/(1024*1024):.3f} MiB)", flush=True)

    # 2) Load exact heightmap_05m.u16z matching SionMapLoader.SampleBaseDemBilinear!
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
        return (x + lx * c + lz * s, z - lx * s + lz * c)

    def sample_dense_grid_pts(x: float, z: float, yaw_deg: float,
                              xmin: float, xmax: float, zmin: float, zmax: float,
                              grid_step: float = 0.5) -> list[tuple[float, float]]:
        nx = max(2, int(math.ceil((xmax - xmin) / grid_step)))
        nz = max(2, int(math.ceil((zmax - zmin) / grid_step)))
        xs = np.linspace(xmin, xmax, nx + 1)
        zs = np.linspace(zmin, zmax, nz + 1)
        return [_local_to_world(x, z, yaw_deg, float(lx), float(lz)) for lx in xs for lz in zs]

    # 3) Load water mask, RSTR, real RCGA building triangles, tracks, crossings, trees, existing manifests
    smask = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface_mask.png"))
    mh, mw = smask.shape[:2]

    def water_alpha_radius(x: float, z: float, rad: float = 4.0) -> bool:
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

    print("[PLANTA] Loading RSTR & RCGA indexes...", flush=True)
    rstr = pcp.RstrIndex(SION_MAP_DIR / "streets_sion.rstr")
    # Build O(1) spatial hash over real RSTR triangles covering Place de la Planta (exact bit-for-bit math!)
    rstr_grid: dict[tuple[int, int], list[Any]] = {}
    rstr_tiles_seen: set[tuple[int, int]] = set()
    for tx in range(int(math.floor((-475 + pcp.ARENA_HALF) / pcp.TILE_SIZE)), int(math.floor((-255 + pcp.ARENA_HALF) / pcp.TILE_SIZE)) + 1):
        for tz in range(int(math.floor((-195 + pcp.ARENA_HALF) / pcp.TILE_SIZE)), int(math.floor((-5 + pcp.ARENA_HALF) / pcp.TILE_SIZE)) + 1):
            rstr_tiles_seen.add((tx, tz))
            for tri in rstr.load_tile(tx, tz):
                minx, maxx, minz, maxz = tri[0], tri[1], tri[2], tri[3]
                if maxx < -480 or minx > -250 or maxz < -200 or minz > 0:
                    continue
                gx0, gx1 = int(math.floor(minx / 8.0)), int(math.floor(maxx / 8.0))
                gz0, gz1 = int(math.floor(minz / 8.0)), int(math.floor(maxz / 8.0))
                for gx in range(gx0, gx1 + 1):
                    for gz in range(gz0, gz1 + 1):
                        rstr_grid.setdefault((gx, gz), []).append(tri)

    def rstr_sample_fast(x: float, z: float):
        tris = rstr_grid.get((int(math.floor(x / 8.0)), int(math.floor(z / 8.0))))
        if not tris:
            return None
        best = None
        for minx, maxx, minz, maxz, v0, v1, v2 in tris:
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

    print(f"[PLANTA] Indexed {len(rstr_tiles_seen)} RSTR tiles into {len(rstr_grid)} 8m cells", flush=True)
    rcga = pcp.RcgaIndex(SION_MAP_DIR / "tiles")
    # Build O(1) spatial hash over real RCGA building triangles covering Place de la Planta!
    rcga_grid: dict[tuple[int, int], list[tuple[float, float, float, float]]] = {}
    rcga_tiles_seen: set[tuple[int, int]] = set()
    for tx, tz in rcga._tiles_near(-365.0, -95.0, 180.0):
        rcga_tiles_seen.add((tx, tz))
        all_tris, _ = rcga.load_tile(tx, tz)
        for minx, maxx, minz, maxz, _a, _b, _c, _bid in all_tris:
            if maxx < -520 or minx > -180 or maxz < -260 or minz > 40:
                continue
            gx0, gx1 = int(math.floor(minx / 8.0)), int(math.floor(maxx / 8.0))
            gz0, gz1 = int(math.floor(minz / 8.0)), int(math.floor(maxz / 8.0))
            for gx in range(gx0, gx1 + 1):
                for gz in range(gz0, gz1 + 1):
                    rcga_grid.setdefault((gx, gz), []).append((minx, maxx, minz, maxz))
    print(f"[PLANTA] Indexed {len(rcga_tiles_seen)} RCGA tiles into {len(rcga_grid)} 8m cells", flush=True)

    def bldg_hit_fast(x: float, z: float, rad: float = 1.0) -> bool:
        gx0, gx1 = int(math.floor((x - rad) / 8.0)), int(math.floor((x + rad) / 8.0))
        gz0, gz1 = int(math.floor((z - rad) / 8.0)), int(math.floor((z + rad) / 8.0))
        for gx in range(gx0, gx1 + 1):
            for gz in range(gz0, gz1 + 1):
                for minx, maxx, minz, maxz in rcga_grid.get((gx, gz), ()):
                    if minx - rad <= x <= maxx + rad and minz - rad <= z <= maxz + rad:
                        return True
        return False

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

    # Filter tracks & ramps to wider Planta bbox + spatial grid (O(1)!)
    tracks_near = [t for t in tracks if -600 <= t[0] <= -100 and -340 <= t[1] <= 140]
    ramps_near = [r for r in ramps if -600 <= r[0] <= -100 and -340 <= r[1] <= 140]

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

    traw = (SION_MAP_DIR / "trees_sion.bin").read_bytes()
    _, _, tcnt, _ = struct.unpack_from("<4sIII", traw, 0)
    trees = []
    tree_grid: dict[tuple[int, int], list[tuple[float, float]]] = {}
    for i in range(tcnt):
        _tid, _tx, _tz, tx, _ty, tz, _yaw, _hm, _cr = struct.unpack_from("<HBBffffff", traw, 16 + i * 30)
        if -520 <= tx <= -160 and -260 <= tz <= 60:
            trees.append((tx, tz))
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

    exist_all: list[tuple[float, float, str]] = []
    exist_grid: dict[tuple[int, int], list[tuple[float, float]]] = {}
    for p in sorted(KITS_DIR.rglob("placements.json")) + [KITS_DIR / "sion_curated_placements.json"]:
        if p.parent == out_dir or not p.exists():
            continue
        data = json.loads(p.read_text(encoding="utf-8"))
        items = data if isinstance(data, list) else data.get("placements", [])
        kname = p.parent.name if p.name == "placements.json" else p.stem
        for it in items:
            if "x" in it and "z" in it:
                ex, ez = float(it["x"]), float(it["z"])
                if -520 <= ex <= -160 and -260 <= ez <= 60:
                    exist_all.append((ex, ez, kname))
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

    print(f"[PLANTA] Spatial indexes ready: tracks_near={len(tracks_near)}, ramps_near={len(ramps_near)}, trees={len(trees)}, exist={len(exist_all)}", flush=True)

    # 4) Candidate evaluator enforcing EVERY hard contract!
    placed: list[dict[str, Any]] = []
    placed_bounds: list[tuple[float, float, float, str]] = []

    def try_eval(asset: str, x: float, z: float, yaw_deg: float, sc: float,
                 min_exist_gap: float = 3.2, min_self_gap: float = 1.6,
                 min_tree_gap: float = 2.6, max_dy: float = 0.28, max_yoff: float = 0.14) -> dict[str, Any] | None:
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

        # Pairwise clearance vs already placed props in this pack
        for px, pz, prad, _ in placed_bounds:
            if math.hypot(x - px, z - pz) < (rad + prad + min_self_gap):
                return None

        # Fast-fail gate: center + 4 corners + 4 mid-edges before full dense 0.5 m grid!
        xmid, zmid = 0.5 * (xmin + xmax), 0.5 * (zmin + zmax)
        fast_pts = [
            _local_to_world(x, z, yaw_deg, lx, lz)
            for lx in (xmin, xmid, xmax)
            for lz in (zmin, zmid, zmax)
        ]
        for px, pz in fast_pts:
            s = rstr_sample_fast(px, pz)
            if s is None or s[1] != 1 or s[2] != 0:
                return None
            if min_existing_dist(px, pz) < min_exist_gap:
                return None
            if min_tree_dist(px, pz) < min_tree_gap:
                return None
            if bldg_hit_fast(px, pz, 1.0):
                return None
            if water_alpha_radius(px, pz, 4.0):
                return None
            if min_graded_cut_dist(px, pz) < 6.0:
                return None

        # Full dense 0.5 m interior RSTR deck + RCGA + clearance verification (grounding="street" uses real RSTR deck Y!)
        center_s = rstr_sample_fast(x, z)
        if center_s is None or center_s[1] != 1 or center_s[2] != 0:
            return None
        cy = float(center_s[0])

        dense_pts = sample_dense_grid_pts(x, z, yaw_deg, xmin, xmax, zmin, zmax, grid_step=0.5)
        rstr_ys: list[float] = []
        for px, pz in dense_pts:
            s = rstr_sample_fast(px, pz)
            if s is None or s[1] != 1 or s[2] != 0:
                return None
            if bldg_hit_fast(px, pz, 1.0):
                return None
            if min_existing_dist(px, pz) < min_exist_gap:
                return None
            if min_tree_dist(px, pz) < min_tree_gap:
                return None
            if water_alpha_radius(px, pz, 4.0):
                return None
            if min_graded_cut_dist(px, pz) < 6.0:
                return None
            rstr_ys.append(float(s[0]))

        min_y, max_y = min(rstr_ys), max(rstr_ys)
        max_rstr_dy = max_y - min_y
        if max_rstr_dy > max_dy:
            return None

        y_off = max(0.0, math.ceil((max_y - cy + 0.048 - pad_top) * 1000.0) / 1000.0)
        if y_off > max_yoff:
            return None
        deck_y = cy + y_off + pad_top
        deck_margin = deck_y - max_y
        skirt_bot = cy + y_off - skirt
        worst_skirt_margin = min_y - skirt_bot
        if deck_margin < 0.045 or worst_skirt_margin <= 0.25:
            return None

        return {
            "kit": "props/place_de_la_planta",
            "asset": asset,
            "x": round(x, 3),
            "z": round(z, 3),
            "yOffset": round(y_off, 3),
            "yawDeg": round(yaw_deg, 2),
            "scale": round(sc, 3),
            "alignToSlope": False,
            "cullDistM": sp["cull"],
            "shadow": True,
            "grounding": "street",
            "rstrDeckY": round(cy, 3),
            "maxRstrDyM": round(max_rstr_dy, 3),
            "deckMarginM": round(deck_margin, 3),
            "skirtMarginM": round(worst_skirt_margin, 3),
            "_rad": rad,
        }

    # 5) Architecturally composed civic zones across Place de la Planta & adjacent promenades!
    # Main Place de la Planta axis is tilted ~15 deg CCW (yaw = 15.0 / 105.0 / -75.0 / -165.0)
    rng = random.Random(202612212)
    zones = [
        # Core Place de la Planta esplanade (hero focal pieces + benches + water mirrors)
        ("planta_core_esplanade", -422, -338, -158, -68, [
            "planta_monument_obelisk",
            "planta_cantonal_flagpole_trio",
            "planta_parking_glass_pavilion",
            "planta_parking_glass_pavilion",
            "planta_water_mirror_basin",
            "planta_water_mirror_basin",
            "planta_water_mirror_basin",
            "planta_market_pavilion_kiosk",
            "planta_market_pavilion_kiosk",
            "planta_market_pavilion_kiosk",
            "planta_market_pavilion_kiosk",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
        ], 15.0, 2.5),
        # Palais du Gouvernement north forecourt & upper esplanade edge
        ("palais_gouvernement_forecourt", -425, -340, -172, -142, [
            "planta_cantonal_flagpole_trio",
            "planta_monument_obelisk",
            "planta_water_mirror_basin",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_market_pavilion_kiosk",
        ], 15.0, 2.5),
        # Avenue de la Planta south promenade & forecourt apron
        ("avenue_de_la_planta_apron", -432, -330, -82, -26, [
            "planta_parking_glass_pavilion",
            "planta_water_mirror_basin",
            "planta_market_pavilion_kiosk",
            "planta_market_pavilion_kiosk",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_cantonal_flagpole_trio",
            "planta_granite_bench_planter_bay",
        ], 15.0, 2.5),
        # West promenade edging planta_west_park
        ("planta_west_promenade", -446, -408, -148, -42, [
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_market_pavilion_kiosk",
            "planta_water_mirror_basin",
            "planta_parking_glass_pavilion",
        ], 105.0, 2.5),
        # East edge facing Old Town & Rue de Conthey civic apron
        ("rue_de_conthey_apron", -358, -295, -142, -52, [
            "planta_monument_obelisk",
            "planta_cantonal_flagpole_trio",
            "planta_water_mirror_basin",
            "planta_market_pavilion_kiosk",
            "planta_market_pavilion_kiosk",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
        ], 15.0, 2.5),
        # Wider adjacent civic aprons (south-east Avenue du Midi / Rue de la Planta east)
        ("place_planta_southeast_walk", -395, -270, -68, -14, [
            "planta_market_pavilion_kiosk",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
            "planta_granite_bench_planter_bay",
        ], 15.0, 2.5),
    ]

    for zname, x0, x1, z0, z1, asset_list, yaw_base, step_m in zones:
        # Pre-filter seeds strictly on class 1, flags 0
        seeds = []
        fx = float(x0)
        while fx <= x1:
            fz = float(z0)
            while fz <= z1:
                s = rstr_sample_fast(fx, fz)
                if s is not None and s[1] == 1 and s[2] == 0:
                    seeds.append((fx, fz))
                fz += step_m
            fx += step_m
        rng.shuffle(seeds)

        z_placed = 0
        for asset in asset_list:
            best = None
            tried = 0
            for sx, sz in seeds:
                if tried > 120 and best is not None:
                    break
                yaw = yaw_base + rng.choice((0.0, 90.0, -90.0, 180.0))
                if asset in ("planta_cantonal_flagpole_trio", "planta_parking_glass_pavilion", "planta_market_pavilion_kiosk"):
                    yaw = yaw_base + rng.choice((0.0, 180.0))
                sc = 1.0 if asset in ("planta_parking_glass_pavilion", "planta_monument_obelisk", "planta_cantonal_flagpole_trio") else rng.uniform(0.96, 1.04)
                cand = try_eval(asset, sx, sz, yaw, sc)
                tried += 1
                if cand is None:
                    continue
                same_d = min((math.hypot(sx - px, sz - pz) for px, pz, _, pa in placed_bounds if pa == asset), default=99.0)
                score = min(same_d, 26.0) - cand["maxRstrDyM"] * 18.0
                if best is None or score > best[0]:
                    best = (score, cand)
            if best is not None:
                c = best[1]
                rad = c.pop("_rad")
                c["zone"] = zname
                placed.append(c)
                placed_bounds.append((c["x"], c["z"], rad, c["asset"]))
                z_placed += 1
        print(f"  zone {zname:30s}: {z_placed:2d} / {len(asset_list):2d} placed", flush=True)

    # 6) If under 60, fill additional benches/kiosks cleanly in open granite plaza bays
    if len(placed) < 60:
        fill_assets = ["planta_granite_bench_planter_bay", "planta_market_pavilion_kiosk", "planta_water_mirror_basin"]
        extra_seeds = []
        for x in np.arange(-446.0, -280.0, 2.5):
            for z in np.arange(-175.0, -18.0, 2.5):
                s = rstr_sample_fast(float(x), float(z))
                if s is not None and s[1] == 1 and s[2] == 0:
                    extra_seeds.append((float(x), float(z)))
        rng.shuffle(extra_seeds)
        for sx, sz in extra_seeds:
            if len(placed) >= 72:
                break
            asset = fill_assets[len(placed) % len(fill_assets)]
            yaw = 15.0 + rng.choice((0.0, 90.0, -90.0, 180.0))
            cand = try_eval(asset, sx, sz, yaw, 1.0, min_exist_gap=2.8, min_self_gap=1.3, min_tree_gap=2.4)
            if cand is not None:
                rad = cand.pop("_rad")
                cand["zone"] = "planta_civic_fill"
                placed.append(cand)
                placed_bounds.append((cand["x"], cand["z"], rad, cand["asset"]))

    # 7) Independent HARD CONTRACT AUDIT on every placed instance!
    assert 60 <= len(placed) <= 85, f"Placement count {len(placed)} outside target 60..85!"
    min_yoff = min(p["yOffset"] for p in placed)
    max_yoff = max(p["yOffset"] for p in placed)
    worst_deck = 999.0
    worst_skirt = 999.0
    worst_dy = 0.0
    min_gdist = 999.0
    min_edist = 999.0
    min_tdist = 999.0
    rstr_bad = 0
    bldg_bad = 0
    water_bad = 0

    for p in placed:
        sp = PROP_SPECS[p["asset"]]
        sc = p["scale"]
        bxmin, bxmax, bymin, _bymax, bzmin, bzmax = glb_bounds[p["asset"]]
        xmin, xmax, zmin, zmax = bxmin * sc, bxmax * sc, bzmin * sc, bzmax * sc
        pad_top = sp["pad_top"] * sc
        skirt = (-bymin) * sc
        assert p["grounding"] == "street", f"Expected grounding='street', got {p['grounding']!r}"
        center_s = rstr_sample_fast(p["x"], p["z"])
        if center_s is None or center_s[1] != 1 or center_s[2] != 0:
            rstr_bad += 1
            continue
        cy = float(center_s[0])

        dense_pts = sample_dense_grid_pts(p["x"], p["z"], p["yawDeg"], xmin, xmax, zmin, zmax, grid_step=0.5)
        rstr_ys: list[float] = []
        for px, pz in dense_pts:
            s = rstr_sample_fast(px, pz)
            if s is None or s[1] != 1 or s[2] != 0:
                rstr_bad += 1
            else:
                rstr_ys.append(float(s[0]))
            if bldg_hit_fast(px, pz, 0.8):
                bldg_bad += 1
            if water_alpha_radius(px, pz, 4.0):
                water_bad += 1
            min_gdist = min(min_gdist, min_graded_cut_dist(px, pz))
            min_edist = min(min_edist, min_existing_dist(px, pz))
            min_tdist = min(min_tdist, min_tree_dist(px, pz))

        d_min, d_max = min(rstr_ys), max(rstr_ys)
        worst_dy = max(worst_dy, d_max - d_min)
        worst_deck = min(worst_deck, (cy + p["yOffset"] + pad_top) - d_max)
        worst_skirt = min(worst_skirt, d_min - (cy + p["yOffset"] - skirt))

    assert worst_skirt > 0.25, f"worst_skirt_margin {worst_skirt:.3f} <= 0.25 m!"
    assert worst_deck >= 0.045, f"worst_dense_deck_margin {worst_deck:.3f} < 0.045 m!"
    assert rstr_bad == 0, f"rstr non-plaza/straddle hits = {rstr_bad}"
    assert bldg_bad == 0, f"RCGA building hits = {bldg_bad}"
    assert water_bad == 0, f"water hits = {water_bad}"
    assert min_edist >= 3.0, f"existing prop dist {min_edist:.2f} < 3.0 m"
    assert min_gdist >= 6.0, f"graded cut dist {min_gdist:.2f} < 6.0 m"

    counts = Counter(p["asset"] for p in placed)
    zone_counts = Counter(p["zone"] for p in placed)
    manifest = {
        "version": 1,
        "zone": "place_de_la_planta",
        "notes": "Place de la Planta Grand Civic Esplanade & Valais Cantonal Plaza (-0.90..-1.20 m skirts, pads >= +0.12 m). Grounded via grounding='street' and audited against actual streets_sion.rstr deck triangle Y on a 0.5 m dense interior grid across actual rotated GLB bounds + RSTR class==1/flags==0 pedestrian plaza check. Zero C# edits; auto-loaded by SionCuratedPropsRenderer.",
        "total_bytes": total_bytes,
        "count": len(placed),
        "y_offset_range": [min_yoff, max_yoff],
        "worst_dense_deck_margin_m": round(worst_deck, 3),
        "worst_skirt_margin_m": round(worst_skirt, 3),
        "max_dense_rstr_dy_m": round(worst_dy, 3),
        "min_graded_cut_dist_m": round(min_gdist, 2),
        "min_existing_prop_dist_m": round(min_edist, 2),
        "min_tree_dist_m": round(min_tdist, 2),
        "rstr_bad_hits": rstr_bad,
        "rcga_bldg_hits": bldg_bad,
        "water_hits": water_bad,
        "counts_by_asset": dict(counts),
        "counts_by_zone": dict(zone_counts),
        "placements": placed,
    }
    manifest_path = out_dir / "placements.json"
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    print(f"\n[PLANTA] Wrote {len(placed)} placements to {manifest_path}")
    for k, v in sorted(counts.items()):
        print(f"  - {k:34s}: {v}")
    print(f"  yOffset range: [{min_yoff:+.3f}, {max_yoff:+.3f}] m")
    print(f"  worst_dense_deck_margin: {worst_deck:.3f} m (contract >= 0.045 m)")
    print(f"  worst_skirt_margin:      {worst_skirt:.3f} m (contract > 0.250 m)")
    print(f"  max_dense_dem_dy:        {worst_dy:.3f} m")
    print(f"  min_graded_cut_dist:     {min_gdist:.2f} m")
    print(f"  min_existing_prop_dist:  {min_edist:.2f} m")
    print(f"  min_tree_dist:           {min_tdist:.2f} m")
    print(f"  rstr_bad={rstr_bad} | bldg_bad={bldg_bad} | water_bad={water_bad}")
    print(f"  Total GLB footprint: {total_bytes:,} bytes ({total_bytes/(1024*1024):.3f} MiB <= 1.350 MiB)")

    if preview_dir is not None:
        preview_dir.mkdir(parents=True, exist_ok=True)
        x0, x1, z0, z1 = -460, -275, -190, -10
        cw, ch = 740, 720
        img = np.full((ch, cw, 3), 38, dtype=np.uint8)

        def w2p(x: float, z: float) -> tuple[int, int]:
            return int((x - x0) / (x1 - x0) * (cw - 1)), int((z - z0) / (z1 - z0) * (ch - 1))

        for sx in range(x0, x1, 2):
            for sz in range(z0, z1, 2):
                s = rstr_sample_fast(float(sx), float(sz))
                if s is not None:
                    col = (195, 190, 175) if (s[1] == 1 and s[2] == 0) else ((60, 62, 68) if s[1] == 0 else (235, 175, 45))
                    px, pz = w2p(sx, sz)
                    img[max(0, pz-3):min(ch, pz+4), max(0, px-3):min(cw, px+4)] = col

        for ex, ez, _ in exist_all:
            if x0 <= ex <= x1 and z0 <= ez <= z1:
                px, pz = w2p(ex, ez)
                img[max(0, pz-3):min(ch, pz+4), max(0, px-3):min(cw, px+4)] = (255, 60, 220)

        palette = {
            "planta_monument_obelisk":          (255, 220, 40),
            "planta_parking_glass_pavilion":    (40, 180, 255),
            "planta_water_mirror_basin":        (30, 240, 210),
            "planta_cantonal_flagpole_trio":    (255, 60, 60),
            "planta_market_pavilion_kiosk":     (255, 140, 40),
            "planta_granite_bench_planter_bay": (60, 235, 80),
        }
        for p in placed:
            px, pz = w2p(p["x"], p["z"])
            img[max(0, pz-5):min(ch, pz+6), max(0, px-5):min(cw, px+6)] = palette[p["asset"]]

        audit_map = preview_dir / "planta_placements_audit.png"
        write_png_u8(audit_map, img)
        print(f"[PLANTA] Wrote placement audit map: {audit_map}")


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
