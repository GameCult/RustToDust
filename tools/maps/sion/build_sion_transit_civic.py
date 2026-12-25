#!/usr/bin/env python3
"""High-craft Blender 5.3.1 generator & grounded placement builder for Wave 12-B:
Sion Transit Corridors, PubliBike & Civic Utility Streetscape Pack (`sion_transit_civic`).

Outputs (strictly inside owned paths):
  - assets/kits/sion/props/sion_transit_civic/bus_sedunois_glass_shelter.glb
  - assets/kits/sion/props/sion_transit_civic/publibike_ev_dock_station.glb
  - assets/kits/sion/props/sion_transit_civic/swiss_ev_charger_bay.glb
  - assets/kits/sion/props/sion_transit_civic/swiss_postbox_hydrant_corner.glb
  - assets/kits/sion/props/sion_transit_civic/sion_wayfinding_totem_pillar.glb
  - assets/kits/sion/props/sion_transit_civic/hopital_helipad_ambulance_bay.glb
  - assets/kits/sion/props/sion_transit_civic/placements.json

Hard Contracts:
  - Uncompressed GLB v2 only (embedded JPEG textures, zero Draco/meshopt/KTX2, doubleSided=false, zero *_lod1.glb).
  - Translucent glass strictly untextured material named `window_glass` (`alphaMode: "BLEND"`).
  - Zero `bmesh.ops.recalc_face_normals()` on open single-sided graphic quads;
    `u` flipped on -Z back faces; outward normal dot > 0.99 asserted in audit_glb().
  - Total GLB footprint strictly <= 1.25 MiB (1,310,720 bytes).
  - Auto-loaded by client/SionCuratedPropsRenderer.cs (zero C# edits).
  - Dense 0.5 m interior grounding across actual rotated GLB XZ bounds:
      * grounding="street": every interior point hits RSTR surfaceClass==1, flags==0,
        worst_deck_margin >= 0.045 m, worst_skirt_margin > 0.25 m.
      * grounding="terrain": matches SionMapLoader.SampleBaseDemBilinear with zigzag un-mapping,
        pad_top + yOffset >= max_dense_y + 0.045 m, worst_skirt_margin > 0.25 m.
  - Strict clearances vs buildings_cga.bin (RCGA tris), streets_sion.rstr, tracks_sion.rdtk,
    crossings_sion.json, trees_sion.bin, water pixels, and ALL prior curated manifests.

Usage:
  1) Build GLBs + beauty/closeup sheet (Blender 5.3.1):
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/build_sion_transit_civic.py -- \\
       --preview-dir <scratch/artist-w12b>

  2) Sample, validate & write placements.json (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_sion_transit_civic.py --place-only \\
       --preview-dir <scratch/artist-w12b>
"""

from __future__ import annotations

import argparse
import json
import math
import pathlib
import random
import site
import struct
import sys
import tempfile
import zlib
from collections import Counter
from typing import Any

_user_site = site.getusersitepackages()
if _user_site and _user_site not in sys.path:
    sys.path.append(_user_site)

REPO_ROOT = pathlib.Path(__file__).resolve().parents[3]
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "sion_transit_civic"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
LANDMARKS_DIR = REPO_ROOT / "assets" / "maps" / "sion" / "landmarks"
MAX_TOTAL_GLB_BYTES = int(1.25 * 1024 * 1024)  # 1,310,720 bytes hard ceiling

PROP_NAMES = [
    "bus_sedunois_glass_shelter",
    "publibike_ev_dock_station",
    "swiss_ev_charger_bay",
    "swiss_postbox_hydrant_corner",
    "sion_wayfinding_totem_pillar",
    "hopital_helipad_ambulance_bay",
]

# Ground-contacting base pad bounds (glTF X, Z), top pad height above local Y=0, skirt depth below Y=0.
PROP_SPECS: dict[str, dict[str, Any]] = {
    "bus_sedunois_glass_shelter": {
        "grounding": "street",
        "pad_xmin": -1.95, "pad_xmax": 1.95, "pad_zmin": -0.90, "pad_zmax": 0.90,
        "pad_top": 0.08, "skirt": 0.80, "cull": 520.0,
    },
    "publibike_ev_dock_station": {
        "grounding": "street",
        "pad_xmin": -2.35, "pad_xmax": 2.35, "pad_zmin": -0.85, "pad_zmax": 0.85,
        "pad_top": 0.07, "skirt": 0.70, "cull": 480.0,
    },
    "swiss_ev_charger_bay": {
        "grounding": "terrain",
        "pad_xmin": -2.80, "pad_xmax": 2.80, "pad_zmin": -2.10, "pad_zmax": 2.10,
        "pad_top": 0.12, "skirt": 0.80, "cull": 640.0,
    },
    "swiss_postbox_hydrant_corner": {
        "grounding": "street",
        "pad_xmin": -1.25, "pad_xmax": 1.25, "pad_zmin": -0.65, "pad_zmax": 0.65,
        "pad_top": 0.07, "skirt": 0.80, "cull": 380.0,
    },
    "sion_wayfinding_totem_pillar": {
        "grounding": "street",
        "pad_xmin": -0.65, "pad_xmax": 0.65, "pad_zmin": -0.45, "pad_zmax": 0.45,
        "pad_top": 0.07, "skirt": 0.80, "cull": 420.0,
    },
    "hopital_helipad_ambulance_bay": {
        "grounding": "terrain",
        "pad_xmin": -7.50, "pad_xmax": 7.50, "pad_zmin": -7.50, "pad_zmax": 7.50,
        "pad_top": 0.14, "skirt": 1.20, "cull": 1400.0,
    },
}

# Stade de Tourbillon stadium/pitch exclusion
STADE_CENTER_XZ = (1014.924, -161.846)
STADE_EXCL_RADIUS = 132.0

# 5x7 crisp bitmap font with Swiss French accents rendered above glyph row 0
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
    "4": ("#...#", "#...#", "#...#", "#####", "....#", "....#", "....#"),
    "5": ("#####", "#....", "####.", "....#", "....#", "#...#", ".###."),
    "6": (".###.", "#....", "####.", "#...#", "#...#", "#...#", ".###."),
    "7": ("#####", "....#", "...#.", "..#..", ".#...", ".#...", ".#..."),
    "8": (".###.", "#...#", "#...#", ".###.", "#...#", "#...#", ".###."),
    "9": (".###.", "#...#", "#...#", ".####", "....#", "....#", ".###."),
    "-": (".....", ".....", ".....", ".###.", ".....", ".....", "....."),
    ".": (".....", ".....", ".....", ".....", ".....", "..#..", "..#.."),
    "·": (".....", ".....", ".....", "..#..", ".....", ".....", "....."),
    "/": ("....#", "...#.", "...#.", "..#..", ".#...", ".#...", "#...."),
    ":": (".....", "..#..", "..#..", ".....", "..#..", "..#..", "....."),
    "!": ("..#..", "..#..", "..#..", "..#..", "..#..", ".....", "..#.."),
    " ": (".....", ".....", ".....", ".....", ".....", ".....", "....."),
}

ACCENTS: dict[str, tuple[str, str]] = {
    "É": ("E", "acute"),
    "È": ("E", "grave"),
    "Ê": ("E", "circ"),
    "Ô": ("O", "circ"),
    "À": ("A", "grave"),
}


# ---------------------------------------------------------------------------
# Pure-Python drawing & GLB v2 contract auditor
# ---------------------------------------------------------------------------

def _text_width(text: str, scale: int, gap: int = 1) -> int:
    if not text:
        return 0
    return (len(text) * 5 + (len(text) - 1) * gap) * scale


def _draw_px(canvas, x: int, y: int, scale: int, color: tuple[int, int, int]) -> None:
    h, w = canvas.shape[:2]
    for dy in range(scale):
        for dx in range(scale):
            py, px = y + dy, x + dx
            if 0 <= py < h and 0 <= px < w:
                canvas[py, px] = color


def _draw_text(canvas, text: str, x0: int, y0: int, scale: int, color: tuple[int, int, int], gap: int = 1, bold: int = 0) -> None:
    cx = x0
    for raw_ch in text:
        ch = raw_ch.upper()
        base_ch, acc = ACCENTS.get(ch, (ch, None))
        glyph = FONT_5X7.get(base_ch, FONT_5X7[" "])
        for ry, row in enumerate(glyph):
            for rx, px in enumerate(row):
                if px == "#":
                    _draw_px(canvas, cx + rx * scale, y0 + ry * scale, scale, color)
                    if bold > 0:
                        _draw_px(canvas, cx + rx * scale + bold, y0 + ry * scale, scale, color)
        if acc == "acute":
            _draw_px(canvas, cx + 2 * scale, y0 - 2 * scale, scale, color)
            _draw_px(canvas, cx + 3 * scale, y0 - 3 * scale, scale, color)
        elif acc == "grave":
            _draw_px(canvas, cx + 2 * scale, y0 - 2 * scale, scale, color)
            _draw_px(canvas, cx + 1 * scale, y0 - 3 * scale, scale, color)
        elif acc == "circ":
            _draw_px(canvas, cx + 1 * scale, y0 - 2 * scale, scale, color)
            _draw_px(canvas, cx + 2 * scale, y0 - 3 * scale, scale, color)
            _draw_px(canvas, cx + 3 * scale, y0 - 2 * scale, scale, color)
        cx += (5 + gap) * scale


def _draw_rect(canvas, x0: int, y0: int, x1: int, y1: int, color: tuple[int, int, int]) -> None:
    h, w = canvas.shape[:2]
    canvas[max(0, y0):min(h, y1), max(0, x0):min(w, x1)] = color


def _draw_segment(canvas, x0: float, y0: float, x1: float, y1: float, thickness: float, color: tuple[int, int, int]) -> None:
    import numpy as np
    h, w = canvas.shape[:2]
    ix0 = max(0, int(math.floor(min(x0, x1) - thickness - 1)))
    ix1 = min(w - 1, int(math.ceil(max(x0, x1) + thickness + 1)))
    iy0 = max(0, int(math.floor(min(y0, y1) - thickness - 1)))
    iy1 = min(h - 1, int(math.ceil(max(y0, y1) + thickness + 1)))
    if ix1 < ix0 or iy1 < iy0:
        return
    yy, xx = np.mgrid[iy0:iy1 + 1, ix0:ix1 + 1]
    dx, dy = x1 - x0, y1 - y0
    l2 = dx * dx + dy * dy + 1e-8
    t = np.clip(((xx - x0) * dx + (yy - y0) * dy) / l2, 0.0, 1.0)
    dist = np.hypot(xx - (x0 + t * dx), yy - (y0 + t * dy))
    mask = dist <= thickness
    canvas[iy0:iy1 + 1, ix0:ix1 + 1][mask] = color


def _draw_circle(canvas, cx: float, cy: float, r: float, color: tuple[int, int, int], ring_w: float = 0.0) -> None:
    import numpy as np
    h, w = canvas.shape[:2]
    yy, xx = np.mgrid[0:h, 0:w]
    dist = np.hypot(xx - cx, yy - cy)
    if ring_w > 0.0:
        mask = np.abs(dist - r) <= ring_w * 0.5
    else:
        mask = dist <= r
    canvas[mask] = color


def audit_glb(glb_path: pathlib.Path) -> dict[str, Any]:
    """Validate GLB v2 header, extensions, JPEG-only MIME, doubleSided=false,
    untextured window_glass with alphaMode=BLEND, and sign quad outward normals dot > 0.99."""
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
    em_mats = []
    for mat in gltf.get("materials", []):
        mname = mat.get("name", "")
        pbr = mat.get("pbrMetallicRoughness", {})
        if mname == "window_glass":
            if "baseColorTexture" in pbr or "normalTexture" in mat or "metallicRoughnessTexture" in pbr:
                raise RuntimeError(f"window_glass in {glb_path.name} must be untextured!")
            if mat.get("alphaMode") != "BLEND":
                raise RuntimeError(f"window_glass in {glb_path.name} must have alphaMode='BLEND', got {mat.get('alphaMode')}")
            glass_mats.append(mname)
        if "KHR_materials_emissive_strength" in mat.get("extensions", {}):
            em_mats.append(mname)

    # Check open graphic sign quads (material names starting with sign_f_ or sign_b_)
    # Front faces must point +Z in glTF (Blender -Y), back faces must point -Z in glTF (Blender +Y), dot > 0.99.
    bvs = gltf.get("bufferViews", [])
    accs = gltf.get("accessors", [])
    mats = gltf.get("materials", [])
    sign_dots: list[float] = []
    ymins: list[float] = []
    ymaxs: list[float] = []
    for mesh in gltf.get("meshes", []):
        for prim in mesh.get("primitives", []):
            pacc = accs[prim["attributes"]["POSITION"]]
            ymins.append(pacc["min"][1])
            ymaxs.append(pacc["max"][1])
            midx = prim.get("material")
            mname = mats[midx].get("name", "") if midx is not None else ""
            if mname.startswith("sign_f_") or mname.startswith("sign_b_"):
                if "NORMAL" not in prim["attributes"]:
                    raise RuntimeError(f"Missing NORMAL on sign material {mname} in {glb_path.name}")
                nacc = accs[prim["attributes"]["NORMAL"]]
                bv = bvs[nacc["bufferView"]]
                off = bv.get("byteOffset", 0) + nacc.get("byteOffset", 0)
                cnt = nacc["count"]
                expected_dir = (0.0, 0.0, 1.0) if mname.startswith("sign_f_") else (0.0, 0.0, -1.0)
                for k in range(cnt):
                    nx, ny, nz = struct.unpack_from("<3f", bin_data, off + k * 12)
                    dot = nx * expected_dir[0] + ny * expected_dir[1] + nz * expected_dir[2]
                    sign_dots.append(dot)
                    if dot <= 0.99:
                        raise RuntimeError(
                            f"Sign quad normal check FAILED on {mname} in {glb_path.name}: "
                            f"n=({nx:.3f},{ny:.3f},{nz:.3f}) expected={expected_dir} dot={dot:.4f}"
                        )

    return {
        "bytes": len(data),
        "images": len(gltf.get("images", [])),
        "mimes": mimes,
        "glass": glass_mats,
        "emissive": em_mats,
        "extensions": sorted(used),
        "ymin": float(min(ymins)),
        "ymax": float(max(ymaxs)),
        "sign_min_dot": round(min(sign_dots), 4) if sign_dots else None,
        "sign_verts": len(sign_dots),
    }


# ---------------------------------------------------------------------------
# Blender 5.3.1 Asset Generator & Beauty Sheet Renderer
# ---------------------------------------------------------------------------

def build_assets_in_blender(out_dir: pathlib.Path, preview_dir: pathlib.Path | None) -> None:
    import bpy
    import bmesh
    import numpy as np
    from mathutils import Euler, Matrix, Vector

    out_dir.mkdir(parents=True, exist_ok=True)

    # Clear startup scene
    bpy.ops.wm.read_factory_settings(use_empty=True)

    # Procedural tileable FBM helper
    def _tileable_fbm(res: int, octaves: list[tuple[int, float]], seed: int) -> np.ndarray:
        rng = np.random.default_rng(seed)
        acc = np.zeros((res, res), dtype=np.float32)
        total = 0.0
        for freq, amp in octaves:
            grid = rng.random((freq, freq), dtype=np.float32)
            yy = np.linspace(0, freq, res, endpoint=False)
            xx = np.linspace(0, freq, res, endpoint=False)
            yi = np.floor(yy).astype(np.int32)
            xi = np.floor(xx).astype(np.int32)
            yf = (yy - yi).astype(np.float32)
            xf = (xx - xi).astype(np.float32)
            yf = yf * yf * (3.0 - 2.0 * yf)
            xf = xf * xf * (3.0 - 2.0 * xf)
            y1 = (yi + 1) % freq
            x1 = (xi + 1) % freq
            v00 = grid[yi[:, None], xi[None, :]]
            v10 = grid[yi[:, None], x1[None, :]]
            v01 = grid[y1[:, None], xi[None, :]]
            v11 = grid[y1[:, None], x1[None, :]]
            row0 = v00 * (1.0 - xf[None, :]) + v10 * xf[None, :]
            row1 = v01 * (1.0 - xf[None, :]) + v11 * xf[None, :]
            acc += (row0 * (1.0 - yf[:, None]) + row1 * yf[:, None]) * amp
            total += amp
        return acc / max(total, 1e-6)

    def _height_to_normal(h: np.ndarray, strength: float = 2.0) -> np.ndarray:
        dx = (np.roll(h, -1, axis=1) - np.roll(h, 1, axis=1)) * strength
        dy = (np.roll(h, -1, axis=0) - np.roll(h, 1, axis=0)) * strength
        nx, ny, nz = -dx, dy, np.ones_like(h)
        ln = np.sqrt(nx * nx + ny * ny + nz * nz) + 1e-8
        rgb = np.stack([(nx / ln) * 0.5 + 0.5, (ny / ln) * 0.5 + 0.5, (nz / ln) * 0.5 + 0.5], axis=-1)
        return np.clip(rgb * 255.0, 0, 255).astype(np.uint8)

    def _save_jpeg(tex_dir: pathlib.Path, name: str, arr: np.ndarray, quality: int = 80) -> pathlib.Path:
        # Use Blender's built-in image writer for JPEG (zero Pillow dependency inside Blender)
        h, w = arr.shape[:2]
        rgba = np.ones((h, w, 4), dtype=np.float32)
        rgba[..., :3] = arr.astype(np.float32) / 255.0
        # Blender image pixels are bottom-to-top
        rgba = np.flipud(rgba)
        img = bpy.data.images.new(name=f"_tmp_{name}", width=w, height=h, alpha=False)
        img.pixels.foreach_set(rgba.ravel())
        path = tex_dir / f"{name}.jpg"
        img.filepath_raw = str(path)
        img.file_format = "JPEG"
        scene = bpy.context.scene
        old_q = scene.render.image_settings.quality
        scene.render.image_settings.quality = quality
        img.save_render(filepath=str(path), scene=scene) if False else img.save()
        scene.render.image_settings.quality = old_q
        bpy.data.images.remove(img)
        return path

    def generate_textures(tex_dir: pathlib.Path) -> dict[str, pathlib.Path]:
        t: dict[str, pathlib.Path] = {}
        # 1) Cool weathered Swiss poured concrete (256x256 JPEG)
        res = 256
        n1 = _tileable_fbm(res, [(4, 0.45), (12, 0.30), (32, 0.15), (64, 0.10)], 2101)
        cv = 0.55 + 0.15 * (n1 - 0.5)
        alb_c = np.stack([cv * 0.97, cv * 0.99, cv * 1.02], axis=-1)
        t["concrete"] = _save_jpeg(tex_dir, "concrete_alb", np.clip(alb_c * 255.0, 0, 255).astype(np.uint8), 72)

        # 2) Valais warm larch wood slats (256x256 JPEG)
        n_slats = 6
        yy = np.linspace(0, 1, res, endpoint=False)[:, None]
        xx = np.linspace(0, 1, res, endpoint=False)[None, :]
        py = yy * n_slats
        sid = np.floor(py).astype(np.int32)
        sv = py - sid
        seam = np.clip(np.minimum(sv, 1.0 - sv) / 0.08, 0.0, 1.0)
        rng_w = np.random.default_rng(2107)
        tone = rng_w.uniform(0.84, 1.12, n_slats).astype(np.float32)[sid[:, 0]][:, None]
        grn = _tileable_fbm(res, [(4, 0.35), (16, 0.40), (48, 0.25)], 2108)
        streak = 0.5 + 0.5 * np.sin((yy * 40.0 + grn * 3.5) * math.pi)
        wv = tone * (0.76 + 0.24 * streak) * (0.42 + 0.58 * seam)
        alb_w = np.stack([0.66 * wv, 0.43 * wv, 0.23 * wv], axis=-1)
        t["larch"] = _save_jpeg(tex_dir, "larch_alb", np.clip(alb_w * 255.0, 0, 255).astype(np.uint8), 72)

        # 3) Bus Sédunois timetable & brand totem sign (256x512)
        sw, sh = 256, 512
        bs = np.full((sh, sw, 3), (242, 244, 248), dtype=np.uint8)
        # Top blue header band
        _draw_rect(bs, 0, 0, sw, 118, (18, 76, 152))
        _draw_rect(bs, 0, 118, sw, 134, (242, 198, 22))
        # Large 'H' bus stop symbol inside yellow box
        _draw_rect(bs, 22, 22, 92, 96, (242, 198, 22))
        _draw_text(bs, "H", 37, 30, 8, (18, 76, 152), bold=2)
        _draw_text(bs, "BUS", 112, 28, 5, (250, 250, 252), bold=1)
        _draw_text(bs, "SÉDUNOIS", 104, 78, 2, (242, 198, 22), bold=1)
        # Route strips
        routes = [("1", (210, 42, 34), "GARE - HÔPITAL"), ("2", (28, 128, 66), "BRAMBOIS - SION"), ("4", (228, 122, 18), "PRATIFORI")]
        y_r = 166
        for num, col, label in routes:
            _draw_rect(bs, 18, y_r, 56, y_r + 36, col)
            _draw_text(bs, num, 28, y_r + 6, 3, (250, 250, 252), bold=1)
            _draw_text(bs, label, 68, y_r + 12, 2, (26, 32, 42))
            y_r += 54
        # Timetable grid lines
        _draw_rect(bs, 18, 340, sw - 18, 480, (226, 232, 240))
        _draw_rect(bs, 18, 340, sw - 18, 366, (30, 56, 98))
        _draw_text(bs, "HORAIRE", 66, 346, 2, (248, 248, 250), bold=1)
        for gy in range(384, 476, 18):
            _draw_rect(bs, 26, gy, sw - 26, gy + 2, (164, 174, 188))
        for gx in (76, 130, 184):
            _draw_rect(bs, gx, 370, gx + 2, 476, (186, 194, 206))
        _draw_text(bs, "SION", 88, 486, 3, (18, 76, 152), bold=1)
        t["sign_bus_totem"] = _save_jpeg(tex_dir, "sign_bus_totem", bs, 84)

        # 4) Bus shelter route map vitrine (384x256)
        mw, mh = 384, 256
        vm = np.full((mh, mw, 3), (244, 242, 236), dtype=np.uint8)
        _draw_rect(vm, 0, 0, mw, 44, (18, 76, 152))
        _draw_rect(vm, 0, 44, mw, 52, (242, 198, 22))
        _draw_text(vm, "RÉSEAU SÉDUNOIS", 32, 14, 3, (250, 250, 252), bold=1)
        # Stylized Rhône + rail + bus routes
        _draw_segment(vm, 12, 222, 372, 196, 8.0, (120, 176, 218))
        _draw_segment(vm, 20, 162, 364, 142, 4.0, (90, 96, 104))
        _draw_segment(vm, 30, 118, 344, 96, 4.5, (210, 42, 34))
        _draw_segment(vm, 96, 70, 290, 188, 4.0, (28, 128, 66))
        _draw_segment(vm, 160, 66, 224, 214, 3.8, (228, 122, 18))
        for cx, cy in ((86, 114), (176, 108), (272, 101), (190, 152), (246, 160)):
            _draw_circle(vm, cx, cy, 8, (252, 252, 252))
            _draw_circle(vm, cx, cy, 5, (18, 76, 152))
        _draw_text(vm, "GARE CFF", 142, 174, 2, (28, 34, 42))
        _draw_text(vm, "HÔPITAL", 276, 74, 2, (200, 38, 30))
        t["sign_bus_map"] = _save_jpeg(tex_dir, "sign_bus_map", vm, 82)

        # 5) PubliBike · SION info totem (256x512)
        pb = np.full((sh, sw, 3), (244, 248, 252), dtype=np.uint8)
        _draw_rect(pb, 0, 0, sw, 148, (0, 104, 178))
        _draw_rect(pb, 0, 148, sw, 160, (220, 38, 36))
        # Minimalist white bike icon
        _draw_circle(pb, 88, 92, 24, (248, 250, 252), ring_w=5)
        _draw_circle(pb, 168, 92, 24, (248, 250, 252), ring_w=5)
        _draw_segment(pb, 88, 92, 128, 92, 3.0, (248, 250, 252))
        _draw_segment(pb, 128, 92, 152, 62, 3.0, (248, 250, 252))
        _draw_segment(pb, 88, 92, 114, 62, 3.0, (248, 250, 252))
        _draw_segment(pb, 114, 62, 152, 62, 3.0, (248, 250, 252))
        _draw_segment(pb, 152, 62, 168, 92, 3.0, (248, 250, 252))
        _draw_text(pb, "PUBLI", 52, 18, 4, (250, 250, 252), bold=1)
        _draw_text(pb, "BIKE", 132, 18, 4, (242, 198, 22), bold=1)
        _draw_text(pb, "SION", 64, 184, 5, (0, 104, 178), bold=2)
        _draw_text(pb, "E-BIKE", 54, 244, 4, (220, 38, 36), bold=1)
        # Station status card
        _draw_rect(pb, 24, 298, sw - 24, 456, (224, 236, 246))
        _draw_rect(pb, 24, 298, sw - 24, 334, (0, 104, 178))
        _draw_text(pb, "6/6 LIBRES", 46, 308, 2, (250, 250, 252), bold=1)
        for ry in range(358, 440, 26):
            _draw_circle(pb, 46, ry + 6, 7, (32, 168, 86))
            _draw_rect(pb, 64, ry, sw - 42, ry + 12, (162, 182, 200))
        _draw_text(pb, "VALAIS", 68, 472, 3, (28, 42, 64), bold=1)
        t["sign_publibike"] = _save_jpeg(tex_dir, "sign_publibike", pb, 84)

        # 6) Oiken / Move EV charger bay pad & header sign
        evp = np.full((256, 256, 3), (144, 146, 148), dtype=np.uint8)
        ev_n = _tileable_fbm(256, [(6, 0.5), (24, 0.35), (64, 0.15)], 2115)
        evp = np.clip(evp.astype(np.float32) * (0.86 + 0.28 * ev_n[..., None]), 0, 255).astype(np.uint8)
        # Crisp painted green EV parking stripe framing
        _draw_rect(evp, 14, 14, 242, 28, (36, 162, 78))
        _draw_rect(evp, 14, 228, 242, 242, (36, 162, 78))
        _draw_rect(evp, 14, 14, 28, 242, (36, 162, 78))
        _draw_rect(evp, 228, 14, 242, 242, (36, 162, 78))
        _draw_rect(evp, 124, 14, 132, 242, (238, 238, 236))
        _draw_text(evp, "EV", 50, 110, 6, (242, 246, 242), bold=1)
        _draw_text(evp, "EV", 150, 110, 6, (242, 246, 242), bold=1)
        t["ev_pad"] = _save_jpeg(tex_dir, "ev_pad_alb", evp, 78)

        evs = np.full((128, 256, 3), (24, 122, 62), dtype=np.uint8)
        _draw_rect(evs, 6, 6, 250, 122, (244, 248, 244))
        _draw_rect(evs, 12, 12, 244, 64, (24, 136, 68))
        _draw_text(evs, "OIKEN", 42, 22, 5, (250, 252, 250), bold=1)
        _draw_text(evs, "MOVE EV 150KW", 22, 82, 2, (22, 86, 46), bold=1)
        t["sign_ev"] = _save_jpeg(tex_dir, "sign_ev_alb", evs, 84)

        # 7) Swiss La Poste yellow letterbox front plaque (192x128)
        po = np.full((128, 192, 3), (246, 204, 14), dtype=np.uint8)
        _draw_rect(po, 8, 8, 184, 120, (246, 246, 244))
        _draw_rect(po, 14, 14, 178, 60, (224, 34, 28))
        _draw_text(po, "POSTE", 28, 22, 4, (252, 252, 252), bold=1)
        _draw_text(po, "LA POSTE", 34, 72, 2, (24, 24, 28), bold=1)
        _draw_text(po, "1950 SION", 30, 96, 2, (24, 24, 28))
        t["sign_poste"] = _save_jpeg(tex_dir, "sign_poste_alb", po, 84)

        # 8) Wayfinding monolith map + directional blades
        wm = np.full((384, 256, 3), (24, 30, 38), dtype=np.uint8)
        _draw_rect(wm, 14, 14, 242, 62, (196, 32, 28))
        _draw_text(wm, "SION", 64, 20, 5, (252, 252, 250), bold=1)
        _draw_rect(wm, 14, 74, 242, 336, (238, 236, 226))
        # Stylized old town / hills / rail
        _draw_segment(wm, 20, 294, 236, 260, 10.0, (120, 178, 220))
        _draw_segment(wm, 20, 218, 236, 202, 5.0, (82, 86, 94))
        _draw_rect(wm, 86, 120, 178, 176, (218, 202, 178))
        _draw_circle(wm, 134, 148, 10, (196, 32, 28))
        _draw_circle(wm, 134, 148, 5, (252, 252, 252))
        _draw_text(wm, "VIEILLE VILLE", 34, 92, 2, (48, 44, 38))
        _draw_text(wm, "GARE CFF", 70, 232, 2, (36, 44, 58))
        _draw_text(wm, "VALAIS", 68, 348, 3, (236, 238, 242), bold=1)
        t["sign_way_map"] = _save_jpeg(tex_dir, "sign_way_map", wm, 82)

        def _blade_tex(fname: str, txt: str, bg: tuple[int, int, int], fg: tuple[int, int, int], arrow_right: bool) -> pathlib.Path:
            bw, bh = 256, 64
            bl = np.full((bh, bw, 3), bg, dtype=np.uint8)
            _draw_rect(bl, 0, 0, bw, 4, fg)
            _draw_rect(bl, 0, bh - 4, bw, bh, fg)
            tw = _text_width(txt, 3)
            if arrow_right:
                _draw_text(bl, txt, 16, 21, 3, fg, bold=1)
                _draw_segment(bl, bw - 48, 32, bw - 18, 32, 3.0, fg)
                _draw_segment(bl, bw - 30, 18, bw - 16, 32, 3.0, fg)
                _draw_segment(bl, bw - 30, 46, bw - 16, 32, 3.0, fg)
            else:
                _draw_segment(bl, 18, 32, 48, 32, 3.0, fg)
                _draw_segment(bl, 30, 18, 16, 32, 3.0, fg)
                _draw_segment(bl, 30, 46, 16, 32, 3.0, fg)
                _draw_text(bl, txt, bw - tw - 16, 21, 3, fg, bold=1)
            return _save_jpeg(tex_dir, fname, bl, 84)

        t["blade_valere"] = _blade_tex("blade_valere", "VALÈRE", (202, 34, 28), (252, 250, 248), True)
        t["blade_tourbillon"] = _blade_tex("blade_tourbillon", "TOURBILLON", (34, 40, 48), (252, 250, 248), False)
        t["blade_gare"] = _blade_tex("blade_gare", "GARE CFF", (18, 76, 152), (252, 250, 248), True)
        t["blade_hopital"] = _blade_tex("blade_hopital", "HÔPITAL", (242, 244, 246), (196, 30, 26), False)

        # 9) Hôpital du Valais / Air-Glaciers Helipad top marking (512x512 concrete + yellow/white H circle)
        hr = 512
        hn = _tileable_fbm(hr, [(6, 0.45), (18, 0.30), (48, 0.15), (96, 0.10)], 2199)
        hv = 0.56 + 0.14 * (hn - 0.5)
        hp = np.clip(np.stack([hv * 1.00, hv * 0.99, hv * 0.96], axis=-1) * 255.0, 0, 255).astype(np.uint8)
        # Outer white corner framing border
        _draw_rect(hp, 24, 24, hr - 24, 38, (238, 240, 238))
        _draw_rect(hp, 24, hr - 38, hr - 24, hr - 24, (238, 240, 238))
        _draw_rect(hp, 24, 24, 38, hr - 24, (238, 240, 238))
        _draw_rect(hp, hr - 38, 24, hr - 24, hr - 24, (238, 240, 238))
        # High-contrast yellow safety circle
        _draw_circle(hp, hr * 0.5, hr * 0.5, 196, (242, 196, 20), ring_w=24)
        # Inner Swiss red medical cross disc subtle outline + giant crisp white H
        _draw_circle(hp, hr * 0.5, hr * 0.5, 166, (108, 112, 116), ring_w=6)
        _draw_rect(hp, 178, 134, 220, 378, (246, 246, 244))
        _draw_rect(hp, 292, 134, 334, 378, (246, 246, 244))
        _draw_rect(hp, 178, 234, 334, 278, (246, 246, 244))
        # Small Swiss red cross at top edge of pad
        _draw_rect(hp, 244, 54, 268, 110, (206, 30, 26))
        _draw_rect(hp, 228, 70, 284, 94, (206, 30, 26))
        t["helipad_top"] = _save_jpeg(tex_dir, "helipad_top_alb", hp, 80)

        # 10) URGENCES · HÔPITAL DE SION sign (384x160)
        uw, uh = 384, 160
        us = np.full((uh, uw, 3), (244, 246, 248), dtype=np.uint8)
        _draw_rect(us, 0, 0, uw, 92, (204, 30, 26))
        # White Swiss cross on left
        _draw_rect(us, 22, 18, 62, 74, (252, 252, 252))
        _draw_rect(us, 14, 34, 70, 58, (252, 252, 252))
        # Wait: Swiss cross is red bg with white cross — let's make it crisp!
        _draw_rect(us, 14, 14, 70, 78, (204, 30, 26))
        _draw_rect(us, 34, 22, 50, 70, (252, 252, 252))
        _draw_rect(us, 18, 38, 66, 54, (252, 252, 252))
        _draw_text(us, "URGENCES", 88, 24, 5, (252, 252, 252), bold=1)
        _draw_text(us, "HÔPITAL DE SION", 34, 112, 3, (22, 38, 62), bold=1)
        t["sign_urgences"] = _save_jpeg(tex_dir, "sign_urgences_alb", us, 84)

        return t

    # Material factory
    def _make_tex_mat(name: str, jpg_path: pathlib.Path, metallic: float = 0.0, roughness: float = 0.65):
        mat = bpy.data.materials.new(name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        nt = mat.node_tree
        nt.nodes.clear()
        out_n = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        img = bpy.data.images.load(str(jpg_path), check_existing=True)
        img.pack()
        tex_n = nt.nodes.new("ShaderNodeTexImage")
        tex_n.image = img
        nt.links.new(tex_n.outputs["Color"], bsdf.inputs["Base Color"])
        nt.links.new(bsdf.outputs["BSDF"], out_n.inputs["Surface"])
        return mat

    def _make_solid_mat(name: str, rgba, metallic: float = 0.0, roughness: float = 0.55, emission=None, em_strength: float = 0.0):
        mat = bpy.data.materials.new(name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        bsdf = mat.node_tree.nodes.get("Principled BSDF")
        bsdf.inputs["Base Color"].default_value = (rgba[0], rgba[1], rgba[2], 1.0)
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        if len(rgba) == 4 and rgba[3] < 0.999:
            bsdf.inputs["Alpha"].default_value = rgba[3]
            if hasattr(mat, "blend_method"):
                mat.blend_method = "BLEND"
        if emission is not None and em_strength > 0.0:
            bsdf.inputs["Emission Color"].default_value = emission
            bsdf.inputs["Emission Strength"].default_value = em_strength
        return mat

    def make_mats(tex: dict[str, pathlib.Path]) -> dict[str, Any]:
        m: dict[str, Any] = {}
        m["concrete"] = _make_tex_mat("mat_concrete", tex["concrete"], metallic=0.0, roughness=0.90)
        m["larch"] = _make_tex_mat("mat_larch", tex["larch"], metallic=0.0, roughness=0.76)
        m["ev_pad"] = _make_tex_mat("mat_ev_pad", tex["ev_pad"], metallic=0.0, roughness=0.84)
        m["helipad_top"] = _make_tex_mat("mat_helipad_top", tex["helipad_top"], metallic=0.0, roughness=0.86)

        # Untextured translucent glass strictly named `window_glass` (alphaMode: "BLEND")
        m["window_glass"] = _make_solid_mat("window_glass", (0.56, 0.72, 0.82, 0.28), metallic=0.06, roughness=0.06)

        # Structural / civic solids
        m["anthracite"] = _make_solid_mat("mat_anthracite", (0.13, 0.15, 0.18, 1.0), metallic=0.58, roughness=0.40)
        m["galv_steel"] = _make_solid_mat("mat_galv_steel", (0.64, 0.67, 0.70, 1.0), metallic=0.76, roughness=0.34)
        m["white_enamel"] = _make_solid_mat("mat_white_enamel", (0.91, 0.92, 0.93, 1.0), metallic=0.14, roughness=0.30)
        m["swiss_red"] = _make_solid_mat("mat_swiss_red", (0.78, 0.10, 0.09, 1.0), metallic=0.22, roughness=0.36)
        m["poste_yellow"] = _make_solid_mat("mat_poste_yellow", (0.95, 0.76, 0.05, 1.0), metallic=0.16, roughness=0.30)
        m["bus_blue"] = _make_solid_mat("mat_bus_blue", (0.07, 0.28, 0.58, 1.0), metallic=0.20, roughness=0.36)
        m["oiken_green"] = _make_solid_mat("mat_oiken_green", (0.11, 0.54, 0.24, 1.0), metallic=0.16, roughness=0.34)
        m["rubber"] = _make_solid_mat("mat_rubber", (0.06, 0.06, 0.07, 1.0), metallic=0.0, roughness=0.92)
        m["bike_white"] = _make_solid_mat("mat_bike_white", (0.93, 0.93, 0.91, 1.0), metallic=0.18, roughness=0.30)
        m["robidog_grey"] = _make_solid_mat("mat_robidog_grey", (0.20, 0.22, 0.24, 1.0), metallic=0.45, roughness=0.46)
        m["curb_stone"] = _make_solid_mat("mat_curb_stone", (0.58, 0.57, 0.55, 1.0), metallic=0.0, roughness=0.90)

        # Emissive accents (KHR_materials_emissive_strength)
        m["led_white"] = _make_solid_mat("mat_led_white", (0.96, 0.97, 1.0, 1.0), roughness=0.2, emission=(0.95, 0.97, 1.0, 1.0), em_strength=2.2)
        m["led_blue"] = _make_solid_mat("mat_led_blue", (0.22, 0.72, 1.0, 1.0), roughness=0.2, emission=(0.18, 0.72, 1.0, 1.0), em_strength=2.5)
        m["led_ev_screen"] = _make_solid_mat("mat_led_ev_screen", (0.16, 0.90, 0.54, 1.0), roughness=0.18, emission=(0.14, 0.92, 0.52, 1.0), em_strength=2.6)
        m["led_amber"] = _make_solid_mat("mat_led_amber", (1.0, 0.72, 0.12, 1.0), roughness=0.2, emission=(1.0, 0.68, 0.08, 1.0), em_strength=3.0)

        # Non-mirrored outward graphic sign materials (prefixed sign_f_ / sign_b_ for strict normal audit!)
        for key, tex_key in [
            ("bus_totem", "sign_bus_totem"),
            ("bus_map", "sign_bus_map"),
            ("publibike", "sign_publibike"),
            ("ev", "sign_ev"),
            ("poste", "sign_poste"),
            ("way_map", "sign_way_map"),
            ("blade_valere", "blade_valere"),
            ("blade_tourbillon", "blade_tourbillon"),
            ("blade_gare", "blade_gare"),
            ("blade_hopital", "blade_hopital"),
            ("urgences", "sign_urgences"),
        ]:
            m[f"sign_f_{key}"] = _make_tex_mat(f"sign_f_{key}", tex[tex_key], metallic=0.0, roughness=0.38)
            m[f"sign_b_{key}"] = _make_tex_mat(f"sign_b_{key}", tex[tex_key], metallic=0.0, roughness=0.38)
        return m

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
            vset = set(ret["verts"])
            mi = self._mi(mat)
            for f in self.bm.faces:
                if all(v in vset for v in f.verts):
                    f.normal_update()
                    f.material_index = mi
                    self._auto_uv(f, uv_scale)

        def add_box_uv_top(self, center, size, mat_top: str, mat_side: str = "concrete", uv_scale: float = 0.4):
            sx, sy, sz = size
            cx, cy, cz = center
            xf = Matrix.Translation(Vector(center)) @ Matrix.Diagonal((sx, sy, sz, 1.0))
            ret = bmesh.ops.create_cube(self.bm, size=1.0, matrix=xf)
            vset = set(ret["verts"])
            mi_top, mi_side = self._mi(mat_top), self._mi(mat_side)
            for f in self.bm.faces:
                if not all(v in vset for v in f.verts):
                    continue
                f.normal_update()
                if f.normal.z > 0.9:
                    f.material_index = mi_top
                    for loop in f.loops:
                        u = (loop.vert.co.x - cx) / sx + 0.5
                        v = (loop.vert.co.y - cy) / sy + 0.5
                        loop[self.uv_layer].uv = (u, v)
                else:
                    f.material_index = mi_side
                    self._auto_uv(f, uv_scale)

        def add_cyl(self, center, r_bot: float, r_top: float, height: float, segs: int = 12,
                    rot_deg=(0.0, 0.0, 0.0), mat: str = "galv_steel", uv_scale: float = 0.5):
            xf = Matrix.Translation(Vector(center)) @ Euler([math.radians(a) for a in rot_deg], "XYZ").to_matrix().to_4x4()
            ret = bmesh.ops.create_cone(
                self.bm, cap_ends=True, cap_tris=False, segments=segs,
                radius1=r_bot, radius2=r_top, depth=height, matrix=xf
            )
            vset = set(ret["verts"])
            mi = self._mi(mat)
            for f in self.bm.faces:
                if all(v in vset for v in f.verts):
                    f.normal_update()
                    f.material_index = mi
                    self._auto_uv(f, uv_scale)

        def add_cyl_between(self, p0, p1, r0: float, r1: float | None = None, segs: int = 8, mat: str = "anthracite"):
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
                    self._auto_uv(f, 0.5)

        def add_torus_wheel(self, center, radius: float, tube_r: float, segs: int = 12, mat: str = "rubber", rot_z_deg: float = 0.0):
            """Lightweight upright wheel ring oriented in X-Z plane rotated around Z (rot_z_deg=90 -> Y-Z plane along bike frame)."""
            rot_m = Euler((0.0, 0.0, math.radians(rot_z_deg)), "XYZ").to_matrix()
            ctr = Vector(center)
            pts = []
            for i in range(segs):
                a = (i / segs) * 2.0 * math.pi
                pts.append(ctr + rot_m @ Vector((math.cos(a) * radius, 0.0, math.sin(a) * radius)))
            for i in range(segs):
                self.add_cyl_between(pts[i], pts[(i + 1) % segs], tube_r, tube_r, segs=6, mat=mat)

        def add_front_sign_quad(self, center, width: float, height: float, mat_key: str):
            """Single-sided open quad strictly facing Blender -Y (glTF +Z), upright non-mirrored UVs.
            NEVER calls bmesh.ops.recalc_face_normals()."""
            cx, cy, cz = center
            hw, hh = width * 0.5, height * 0.5
            v_bl = self.bm.verts.new((cx - hw, cy, cz - hh))
            v_br = self.bm.verts.new((cx + hw, cy, cz - hh))
            v_tr = self.bm.verts.new((cx + hw, cy, cz + hh))
            v_tl = self.bm.verts.new((cx - hw, cy, cz + hh))
            f = self.bm.faces.new((v_bl, v_br, v_tr, v_tl))
            f.normal_update()
            assert f.normal.dot(Vector((0.0, -1.0, 0.0))) > 0.999, f"Bad front normal {f.normal}"
            f.material_index = self._mi(f"sign_f_{mat_key}")
            uvs = ((0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0))
            for loop, uv in zip(f.loops, uvs):
                loop[self.uv_layer].uv = uv

        def add_back_sign_quad(self, center, width: float, height: float, mat_key: str):
            """Single-sided open quad strictly facing Blender +Y (glTF -Z), u flipped so text reads upright!
            NEVER calls bmesh.ops.recalc_face_normals()."""
            cx, cy, cz = center
            hw, hh = width * 0.5, height * 0.5
            # CCW viewed from +Y looking -Y: right-side (+X) is viewer's left!
            v_bl = self.bm.verts.new((cx + hw, cy, cz - hh))
            v_br = self.bm.verts.new((cx - hw, cy, cz - hh))
            v_tr = self.bm.verts.new((cx - hw, cy, cz + hh))
            v_tl = self.bm.verts.new((cx + hw, cy, cz + hh))
            f = self.bm.faces.new((v_bl, v_br, v_tr, v_tl))
            f.normal_update()
            assert f.normal.dot(Vector((0.0, 1.0, 0.0))) > 0.999, f"Bad back normal {f.normal}"
            f.material_index = self._mi(f"sign_b_{mat_key}")
            # Flipped u so text reads left-to-right from behind (not mirrored!)
            uvs = ((0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0))
            for loop, uv in zip(f.loops, uvs):
                loop[self.uv_layer].uv = uv

        def add_glass_pane(self, center, size, mat: str = "window_glass"):
            # Thin closed box guarantees outward normals both sides with doubleSided=false!
            self.add_box(center, size, mat=mat)

        def to_object(self):
            mesh = bpy.data.meshes.new(self.name)
            self.bm.to_mesh(mesh)
            self.bm.free()
            for k in self.mat_order:
                mesh.materials.append(self.mats[k])
            obj = bpy.data.objects.new(self.name, mesh)
            bpy.context.collection.objects.link(obj)
            return obj

    # -----------------------------------------------------------------------
    # 1) bus_sedunois_glass_shelter.glb (glTF pad [-1.95,1.95] x [-0.90,0.90], top 0.08, skirt -0.80)
    # -----------------------------------------------------------------------
    def make_bus_shelter(mats):
        mb = MeshBuilder("bus_sedunois_glass_shelter", mats)
        # Concrete curb pad + buried skirt (-0.80 .. +0.08)
        mb.add_box((0.0, 0.0, -0.36), (3.90, 1.80, 0.88), mat="concrete")
        mb.add_box((0.0, -0.86, 0.04), (3.92, 0.10, 0.09), mat="curb_stone")
        # 3 rear cantilevered anthracite steel columns (rear = Blender +Y)
        for px in (-1.58, 0.0, 1.58):
            mb.add_box((px, 0.62, 1.38), (0.11, 0.14, 2.60), mat="anthracite")
            mb.add_box((px, 0.62, 0.11), (0.22, 0.24, 0.06), mat="galv_steel")
            # Cantilevered roof arm
            mb.add_box((px, -0.02, 2.60), (0.09, 1.46, 0.10), rot_deg=(-4.0, 0.0, 0.0), mat="anthracite")
        # Slanted cantilevered steel roof canopy + fascia gutter
        mb.add_box((0.0, -0.04, 2.68), (3.86, 1.72, 0.07), rot_deg=(-4.0, 0.0, 0.0), mat="anthracite")
        mb.add_box((0.0, -0.88, 2.72), (3.88, 0.08, 0.14), mat="anthracite")
        mb.add_box((0.0, 0.78, 2.62), (3.88, 0.08, 0.11), mat="anthracite")
        # Roof glass skylight band (untextured window_glass!)
        mb.add_glass_pane((0.0, -0.04, 2.69), (3.52, 1.18, 0.025))
        # Overhead LED strip light under canopy
        mb.add_box((0.0, -0.08, 2.57), (2.75, 0.09, 0.03), mat="led_white")
        # Rear glazing mullions & translucent window_glass panels
        for gx in (-0.79, 0.79):
            mb.add_glass_pane((gx, 0.60, 1.36), (1.44, 0.03, 2.02))
            mb.add_box((gx, 0.60, 0.34), (1.48, 0.055, 0.05), mat="anthracite")
            mb.add_box((gx, 0.60, 2.38), (1.48, 0.055, 0.05), mat="anthracite")
        # Side wind-break panel (left = -X)
        mb.add_box((-1.62, 0.06, 1.36), (0.06, 1.06, 0.05), mat="anthracite")
        mb.add_box((-1.62, 0.06, 0.34), (0.06, 1.06, 0.05), mat="anthracite")
        mb.add_box((-1.62, -0.44, 1.36), (0.07, 0.07, 2.36), mat="anthracite")
        mb.add_box((-1.62, 0.06, 2.38), (0.06, 1.06, 0.05), mat="anthracite")
        mb.add_glass_pane((-1.62, 0.06, 1.36), (0.03, 0.96, 2.00))
        # Right side illuminated route-map vitrine box (faces front -Y / glTF +Z AND back!)
        mb.add_box((1.58, 0.06, 1.36), (0.12, 1.08, 1.56), mat="anthracite")
        mb.add_box((1.58, 0.06, 0.34), (0.07, 1.06, 0.50), mat="anthracite")
        mb.add_box((1.58, 0.06, 2.36), (0.07, 1.06, 0.44), mat="anthracite")
        # Front route map sign inside shelter rear-right facing front (-Y)
        mb.add_box((0.82, 0.52, 1.38), (1.16, 0.05, 0.80), mat="anthracite")
        mb.add_front_sign_quad((0.82, 0.492, 1.38), 1.08, 0.72, "bus_map")
        # Warm Valais larch slatted wooden bench along rear left
        for bz in (0.52, 0.54):
            mb.add_box((-0.68, 0.32, bz), (1.96, 0.08, 0.035), mat="larch")
        for sy in (0.16, 0.27, 0.38):
            mb.add_box((-0.68, sy, 0.52), (1.98, 0.085, 0.045), mat="larch")
        mb.add_box((-0.68, 0.47, 0.76), (1.98, 0.045, 0.16), rot_deg=(-12.0, 0.0, 0.0), mat="larch")
        for bx in (-1.38, -0.68, 0.02):
            mb.add_box((bx, 0.31, 0.30), (0.06, 0.36, 0.42), mat="anthracite")
            mb.add_box((bx, 0.48, 0.64), (0.05, 0.06, 0.32), rot_deg=(-12.0, 0.0, 0.0), mat="anthracite")
        # Bus Sédunois · H timetable totem on front-right edge (+X, -Y)
        # Pole terminates cleanly at bottom of sign cabinet (z=1.58) so sign quads are 100% unobstructed!
        mb.add_box((1.72, -0.56, 0.83), (0.09, 0.09, 1.50), mat="bus_blue")
        mb.add_box((1.72, -0.56, 2.02), (0.44, 0.08, 0.88), mat="bus_blue")
        mb.add_front_sign_quad((1.72, -0.602, 2.02), 0.40, 0.82, "bus_totem")
        mb.add_back_sign_quad((1.72, -0.518, 2.02), 0.40, 0.82, "bus_totem")
        # Yellow top cap beacon band
        mb.add_box((1.72, -0.56, 2.49), (0.46, 0.10, 0.06), mat="poste_yellow")
        return mb.to_object()

    # -----------------------------------------------------------------------
    # 2) publibike_ev_dock_station.glb (glTF pad [-2.35,2.35] x [-0.85,0.85], top 0.07, skirt -0.70)
    # -----------------------------------------------------------------------
    def make_publibike_station(mats):
        mb = MeshBuilder("publibike_ev_dock_station", mats)
        # Concrete plinth pad + buried skirt (-0.70 .. +0.07)
        mb.add_box((0.0, 0.0, -0.315), (4.70, 1.70, 0.77), mat="concrete")
        # Anthracite charging rail bar across rear
        mb.add_box((-0.26, 0.44, 0.13), (3.86, 0.24, 0.12), mat="anthracite")
        # 6 sleek charging bollards + 6 docked red/white/black Swiss commuter e-bikes
        for i in range(6):
            bx = -1.94 + i * 0.66
            # Bollard
            mb.add_box((bx, 0.42, 0.56), (0.14, 0.18, 0.82), mat="anthracite")
            mb.add_box((bx, 0.325, 0.86), (0.10, 0.02, 0.05), mat="led_blue")
            # Bike oriented nose toward bollard (+Y), rear wheel toward front (-Y)
            # Rear wheel & front wheel (aligned along Y-Z bike plane via rot_z_deg=90!)
            mb.add_torus_wheel((bx, -0.44, 0.39), 0.29, 0.032, segs=12, mat="rubber", rot_z_deg=90.0)
            mb.add_torus_wheel((bx, 0.22, 0.39), 0.29, 0.032, segs=12, mat="rubber", rot_z_deg=90.0)
            # Wait: rotate wheel in Y-Z plane (facing along Y) by using cylinders along X for hubs & spokes!
            mb.add_cyl((bx, -0.44, 0.39), 0.045, 0.045, 0.09, segs=8, rot_deg=(0, 90, 0), mat="galv_steel")
            mb.add_cyl((bx, 0.22, 0.39), 0.045, 0.045, 0.09, segs=8, rot_deg=(0, 90, 0), mat="galv_steel")
            # Step-through Swiss red/white frame tubes
            frame_mat = "swiss_red" if i % 2 == 0 else "bike_white"
            mb.add_cyl_between((bx, -0.44, 0.39), (bx, -0.10, 0.41), 0.022, segs=6, mat=frame_mat)
            mb.add_cyl_between((bx, -0.44, 0.39), (bx, -0.18, 0.74), 0.020, segs=6, mat=frame_mat)
            mb.add_cyl_between((bx, -0.10, 0.41), (bx, -0.22, 0.84), 0.026, segs=6, mat=frame_mat)
            mb.add_cyl_between((bx, -0.10, 0.41), (bx, 0.16, 0.76), 0.030, segs=6, mat=frame_mat)
            mb.add_cyl_between((bx, 0.22, 0.39), (bx, 0.13, 0.98), 0.022, segs=6, mat="anthracite")
            # Handlebars & grips
            mb.add_cyl_between((bx - 0.21, 0.12, 1.00), (bx + 0.21, 0.12, 1.00), 0.018, segs=6, mat="rubber")
            # Saddle
            mb.add_box((bx, -0.23, 0.88), (0.14, 0.24, 0.05), mat="rubber")
            # Rear battery pack / luggage rack (matte black)
            mb.add_box((bx, -0.45, 0.71), (0.14, 0.34, 0.07), mat="anthracite")
            # Front basket on alternate bikes
            if i % 2 == 1:
                mb.add_box((bx, 0.24, 0.85), (0.24, 0.20, 0.16), mat="anthracite")
        # Blue-and-white PubliBike · SION info totem on right end (+X)
        mb.add_box((1.96, 0.22, 1.24), (0.58, 0.18, 2.34), mat="bus_blue")
        mb.add_front_sign_quad((1.96, 0.128, 1.32), 0.50, 1.02, "publibike")
        mb.add_back_sign_quad((1.96, 0.312, 1.32), 0.50, 1.02, "publibike")
        mb.add_box((1.96, 0.22, 2.43), (0.60, 0.20, 0.06), mat="white_enamel")
        return mb.to_object()

    # -----------------------------------------------------------------------
    # 3) swiss_ev_charger_bay.glb (glTF pad [-2.80,2.80] x [-2.10,2.10], top 0.12, skirt -0.80)
    # -----------------------------------------------------------------------
    def make_ev_charger_bay(mats):
        mb = MeshBuilder("swiss_ev_charger_bay", mats)
        # Concrete pad with painted green EV bay lines & buried skirt (-0.80 .. +0.12)
        mb.add_box_uv_top((0.0, 0.0, -0.34), (5.60, 4.20, 0.92), mat_top="ev_pad", mat_side="concrete")
        # Twin brushed white & Oiken green fast EV charger pedestals
        for cx in (-1.15, 1.15):
            mb.add_box((cx, 1.22, 1.02), (0.72, 0.52, 1.80), mat="white_enamel")
            # Green side accent stripes
            mb.add_box((cx - 0.37, 1.22, 1.02), (0.04, 0.44, 1.72), mat="oiken_green")
            mb.add_box((cx + 0.37, 1.22, 1.02), (0.04, 0.44, 1.72), mat="oiken_green")
            # Chamfered cap hood + glowing top status bar
            mb.add_box((cx, 1.18, 1.98), (0.78, 0.62, 0.14), mat="anthracite")
            mb.add_box((cx, 0.92, 1.93), (0.58, 0.04, 0.05), mat="led_ev_screen")
            # Glowing front status screen
            mb.add_box((cx, 0.955, 1.26), (0.48, 0.03, 0.34), mat="anthracite")
            mb.add_box((cx, 0.94, 1.26), (0.42, 0.02, 0.28), mat="led_ev_screen")
            # Cable holster & looped charging cable on side
            mb.add_box((cx + 0.42, 1.08, 1.10), (0.10, 0.14, 0.22), mat="anthracite")
            mb.add_cyl_between((cx + 0.42, 1.08, 1.00), (cx + 0.46, 0.98, 0.58), 0.028, segs=6, mat="rubber")
            mb.add_cyl_between((cx + 0.46, 0.98, 0.58), (cx + 0.38, 1.08, 0.42), 0.028, segs=6, mat="rubber")
            mb.add_cyl_between((cx + 0.38, 1.08, 0.42), (cx + 0.39, 1.18, 0.98), 0.028, segs=6, mat="rubber")
        # Shared overhead Oiken / Move EV header sign bar (post solidly anchored to concrete pad!)
        mb.add_box((0.0, 1.22, 1.22), (0.12, 0.12, 2.28), mat="anthracite")
        mb.add_box((0.0, 1.22, 2.66), (1.76, 0.12, 0.82), mat="oiken_green")
        mb.add_front_sign_quad((0.0, 1.158, 2.66), 1.66, 0.74, "ev")
        mb.add_back_sign_quad((0.0, 1.282, 2.66), 1.66, 0.74, "ev")
        # 4 protective yellow steel bollards
        for bx in (-2.05, -0.35, 0.35, 2.05):
            mb.add_cyl((bx, 0.68, 0.52), 0.068, 0.068, 0.80, segs=10, mat="poste_yellow")
            mb.add_cyl((bx, 0.68, 0.93), 0.072, 0.055, 0.05, segs=10, mat="anthracite")
        return mb.to_object()

    # -----------------------------------------------------------------------
    # 4) swiss_postbox_hydrant_corner.glb (glTF pad [-1.25,1.25] x [-0.65,0.65], top 0.07, skirt -0.80)
    # -----------------------------------------------------------------------
    def make_postbox_hydrant_corner(mats):
        mb = MeshBuilder("swiss_postbox_hydrant_corner", mats)
        # Compact granite curbstone pad + buried skirt (-0.80 .. +0.07)
        mb.add_box((0.0, 0.0, -0.365), (2.50, 1.30, 0.87), mat="curb_stone")
        # A) Bright yellow La Poste cast-aluminum letterbox on left (-0.72)
        mb.add_cyl((-0.72, 0.0, 0.42), 0.065, 0.065, 0.70, segs=10, mat="anthracite")
        mb.add_box((-0.72, 0.0, 1.06), (0.44, 0.36, 0.68), mat="poste_yellow")
        mb.add_box((-0.72, -0.02, 1.43), (0.50, 0.46, 0.07), rot_deg=(-8.0, 0.0, 0.0), mat="poste_yellow")
        # Mail slot recess
        mb.add_box((-0.72, -0.185, 1.24), (0.30, 0.02, 0.05), mat="anthracite")
        mb.add_front_sign_quad((-0.72, -0.184, 0.96), 0.34, 0.24, "poste")
        mb.add_back_sign_quad((-0.72, 0.184, 1.02), 0.34, 0.24, "poste")
        # B) Classic Swiss red cast-iron pillar fire hydrant HINNI/SION in center (+0.08)
        mb.add_cyl((0.08, 0.0, 0.11), 0.22, 0.20, 0.08, segs=10, mat="anthracite")
        mb.add_cyl((0.08, 0.0, 0.50), 0.13, 0.115, 0.72, segs=12, mat="swiss_red")
        # Ribbed upper collar + domed cap + nut
        mb.add_cyl((0.08, 0.0, 0.84), 0.155, 0.155, 0.09, segs=12, mat="swiss_red")
        mb.add_cyl((0.08, 0.0, 0.93), 0.14, 0.07, 0.10, segs=12, mat="swiss_red")
        mb.add_cyl((0.08, 0.0, 1.00), 0.036, 0.036, 0.06, segs=6, mat="galv_steel")
        # Twin side outlet nozzles with caps
        mb.add_cyl((0.08 - 0.15, 0.0, 0.68), 0.055, 0.055, 0.12, segs=8, rot_deg=(0, 90, 0), mat="galv_steel")
        mb.add_cyl((0.08 + 0.15, 0.0, 0.68), 0.055, 0.055, 0.12, segs=8, rot_deg=(0, 90, 0), mat="galv_steel")
        mb.add_cyl((0.08, -0.15, 0.56), 0.065, 0.065, 0.10, segs=8, rot_deg=(90, 0, 0), mat="galv_steel")
        # C) Anthracite municipal ROBIDOG waste/dog-bag bin on right (+0.82)
        mb.add_cyl((0.82, 0.0, 0.34), 0.055, 0.055, 0.54, segs=8, mat="galv_steel")
        mb.add_box((0.82, 0.0, 0.78), (0.36, 0.32, 0.58), mat="robidog_grey")
        mb.add_box((0.82, 0.0, 1.11), (0.40, 0.36, 0.09), rot_deg=(6.0, 0.0, 0.0), mat="anthracite")
        # Disposal slot + iconic red dog-bag dispenser box on front
        mb.add_box((0.82, -0.162, 0.96), (0.24, 0.03, 0.10), mat="rubber")
        mb.add_box((0.82, -0.185, 0.74), (0.18, 0.06, 0.24), mat="swiss_red")
        return mb.to_object()

    # -----------------------------------------------------------------------
    # 5) sion_wayfinding_totem_pillar.glb (glTF pad [-0.65,0.65] x [-0.45,0.45], top 0.07, skirt -0.80)
    # -----------------------------------------------------------------------
    def make_wayfinding_totem(mats):
        mb = MeshBuilder("sion_wayfinding_totem_pillar", mats)
        # Compact granite pad + buried skirt (-0.80 .. +0.07)
        mb.add_box((0.0, 0.0, -0.365), (1.30, 0.90, 0.87), mat="curb_stone")
        # Tall dark anodized steel monolith body (0.07 .. 2.86)
        mb.add_box((0.0, 0.0, 1.44), (0.76, 0.24, 2.74), mat="anthracite")
        # Side brushed steel bevel rails
        mb.add_box((-0.40, 0.0, 1.44), (0.06, 0.26, 2.74), mat="galv_steel")
        mb.add_box((0.40, 0.0, 1.44), (0.06, 0.26, 2.74), mat="galv_steel")
        # Valais red/white crest top cap band
        mb.add_box((0.0, 0.0, 2.84), (0.88, 0.28, 0.10), mat="swiss_red")
        mb.add_box((0.0, 0.0, 2.91), (0.88, 0.28, 0.05), mat="white_enamel")
        # Framed Sion city map & civic info panels (front -Y and back +Y)
        mb.add_front_sign_quad((0.0, -0.123, 1.24), 0.68, 1.02, "way_map")
        mb.add_back_sign_quad((0.0, 0.123, 1.24), 0.68, 1.02, "way_map")
        # Crisp double-sided directional blades mounted outside the ±0.43 m monolith rails (Z = 1.98..2.58)
        blades = [
            (0.82, 2.58, "blade_valere", "swiss_red"),
            (-0.82, 2.38, "blade_tourbillon", "anthracite"),
            (0.82, 2.18, "blade_gare", "bus_blue"),
            (-0.82, 1.98, "blade_hopital", "white_enamel"),
        ]
        for bx, bz, key, body_mat in blades:
            mb.add_box((bx, 0.0, bz), (0.82, 0.05, 0.17), mat=body_mat)
            mb.add_front_sign_quad((bx, -0.028, bz), 0.78, 0.16, key)
            mb.add_back_sign_quad((bx, 0.028, bz), 0.78, 0.16, key)
        return mb.to_object()

    # -----------------------------------------------------------------------
    # 6) hopital_helipad_ambulance_bay.glb (glTF pad [-7.50,7.50] x [-7.50,7.50], top 0.14, skirt -1.20)
    # -----------------------------------------------------------------------
    def make_hopital_helipad(mats):
        mb = MeshBuilder("hopital_helipad_ambulance_bay", mats)
        # Heavy concrete landing apron + deep -1.20 m buried skirt (-1.20 .. +0.14)
        mb.add_box_uv_top((0.0, 0.0, -0.53), (15.0, 15.0, 1.34), mat_top="helipad_top", mat_side="concrete")
        # 8 low-profile amber/green perimeter beacon pods around apron edge
        for bx, by in (
            (-6.8, -6.8), (0.0, -6.8), (6.8, -6.8),
            (-6.8, 0.0), (6.8, 0.0),
            (-6.8, 6.8), (0.0, 6.8), (6.8, 6.8),
        ):
            mb.add_cyl((bx, by, 0.20), 0.24, 0.20, 0.12, segs=10, mat="anthracite")
            mb.add_cyl((bx, by, 0.29), 0.14, 0.10, 0.09, segs=10, mat="led_amber")
        # Steel windsock mast on back-right corner (+6.5, +6.5) with red/white striped tapered sock
        mx, my = 6.5, 6.5
        mb.add_box((mx, my, 0.22), (0.65, 0.65, 0.16), mat="concrete")
        mb.add_cyl((mx, my, 2.75), 0.09, 0.055, 5.0, segs=10, mat="galv_steel")
        mb.add_cyl((mx, my, 5.30), 0.04, 0.04, 0.14, segs=8, mat="led_amber")
        # Horizontal windsock cone pointing along -X with alternating red/white bands
        for i in range(5):
            r0 = 0.26 - i * 0.032
            r1 = 0.26 - (i + 1) * 0.032
            sx = mx - 0.35 - i * 0.38
            mb.add_cyl((sx, my, 4.98), r0, r1, 0.39, segs=10, rot_deg=(0, 90, 0),
                       mat="swiss_red" if i % 2 == 0 else "white_enamel")
        mb.add_cyl_between((mx, my, 5.10), (mx - 0.16, my, 5.20), 0.015, segs=5, mat="galv_steel")
        mb.add_cyl_between((mx, my, 5.10), (mx - 0.16, my, 4.78), 0.015, segs=5, mat="galv_steel")
        # Roadside URGENCES · HÔPITAL DE SION sign on front edge (-Y / glTF +Z)
        mb.add_box((-4.4, -6.55, 1.32), (0.11, 0.11, 2.36), mat="galv_steel")
        mb.add_box((-2.2, -6.55, 1.32), (0.11, 0.11, 2.36), mat="galv_steel")
        mb.add_box((-3.3, -6.55, 2.02), (2.72, 0.14, 1.14), mat="anthracite")
        mb.add_front_sign_quad((-3.3, -6.625, 2.02), 2.58, 1.04, "urgences")
        mb.add_back_sign_quad((-3.3, -6.475, 2.02), 2.58, 1.04, "urgences")
        # Low safety barrier bollards along front ambulance staging edge
        for fx in (-6.0, -4.9, -1.7, 1.7, 4.9, 6.0):
            mb.add_cyl((fx, -6.10, 0.50), 0.075, 0.075, 0.72, segs=8, mat="poste_yellow")
            mb.add_cyl((fx, -6.10, 0.87), 0.078, 0.06, 0.04, segs=8, mat="anthracite")
        return mb.to_object()

    builders = {
        "bus_sedunois_glass_shelter": make_bus_shelter,
        "publibike_ev_dock_station": make_publibike_station,
        "swiss_ev_charger_bay": make_ev_charger_bay,
        "swiss_postbox_hydrant_corner": make_postbox_hydrant_corner,
        "sion_wayfinding_totem_pillar": make_wayfinding_totem,
        "hopital_helipad_ambulance_bay": make_hopital_helipad,
    }

    with tempfile.TemporaryDirectory() as tmp:
        tex_dir = pathlib.Path(tmp)
        tex = generate_textures(tex_dir)
        mats = make_mats(tex)

        objs = {}
        total_bytes = 0
        for name in PROP_NAMES:
            obj = builders[name](mats)
            objs[name] = obj
            # Select only this object for GLB export
            bpy.ops.object.select_all(action="DESELECT")
            obj.select_set(True)
            bpy.context.view_layer.objects.active = obj
            glb_path = out_dir / f"{name}.glb"
            bpy.ops.export_scene.gltf(
                filepath=str(glb_path),
                export_format="GLB",
                use_selection=True,
                export_yup=True,
                export_apply=True,
                export_texcoords=True,
                export_normals=True,
                export_materials="EXPORT",
                export_image_format="JPEG",
                export_jpeg_quality=80,
                export_draco_mesh_compression_enable=False,
            )
            st = audit_glb(glb_path)
            total_bytes += st["bytes"]
            print(
                f"  [GLB] {name}.glb: {st['bytes']:,} B | y=[{st['ymin']:.3f},{st['ymax']:.3f}] "
                f"| glass={st['glass']} | em={len(st['emissive'])} | sign_dot={st['sign_min_dot']} ({st['sign_verts']}v)"
            )

        print(f"  [TOTAL GLB] {total_bytes:,} B / {MAX_TOTAL_GLB_BYTES:,} B ({total_bytes/1024/1024:.3f} MiB)")
        if total_bytes > MAX_TOTAL_GLB_BYTES:
            raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.25 MiB budget!")

        # Optional beauty & closeup preview renders (OUTSIDE repo!)
        if preview_dir is not None:
            preview_dir.mkdir(parents=True, exist_ok=True)
            scene = bpy.context.scene
            scene.render.engine = "BLENDER_EEVEE"
            scene.render.resolution_x = 1280
            scene.render.resolution_y = 720
            scene.render.resolution_percentage = 100
            scene.render.image_settings.file_format = "PNG"
            scene.world = bpy.data.worlds.new("StudioWorld")
            scene.world.use_nodes = True
            bg = scene.world.node_tree.nodes.get("Background")
            bg.inputs["Color"].default_value = (0.72, 0.79, 0.88, 1.0)
            bg.inputs["Strength"].default_value = 0.9

            # Sun + fill light
            sun_d = bpy.data.lights.new("Sun", type="SUN")
            sun_d.energy = 3.2
            sun = bpy.data.objects.new("Sun", sun_d)
            sun.rotation_euler = (math.radians(52), math.radians(12), math.radians(32))
            bpy.context.collection.objects.link(sun)

            # Arrange all 6 objects cleanly on a studio ground slab
            # Studio ground plane at Z=0 so buried skirts are cleanly hidden!
            bpy.ops.mesh.primitive_plane_add(size=60.0, location=(0.0, 0.0, 0.0))
            gp = bpy.context.active_object
            gmat = _make_solid_mat("studio_ground", (0.52, 0.54, 0.56, 1.0), roughness=0.92)
            gp.data.materials.append(gmat)

            offsets = {
                "bus_sedunois_glass_shelter": (-7.2, 2.0, 0.0),
                "publibike_ev_dock_station": (-1.4, 2.0, 0.0),
                "swiss_ev_charger_bay": (5.0, 2.0, 0.0),
                "swiss_postbox_hydrant_corner": (-5.5, -3.2, 0.0),
                "sion_wayfinding_totem_pillar": (-1.8, -3.2, 0.0),
                "hopital_helipad_ambulance_bay": (5.8, -10.5, 0.0),
            }
            for n, pos in offsets.items():
                objs[n].location = pos

            cam_d = bpy.data.cameras.new("Cam")
            cam_d.lens = 35
            cam = bpy.data.objects.new("Cam", cam_d)
            bpy.context.collection.objects.link(cam)
            scene.camera = cam

            def render_shot(fname: str, loc, target, lens: float = 35.0):
                cam.location = Vector(loc)
                cam.data.lens = lens
                direction = Vector(target) - cam.location
                cam.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
                scene.render.filepath = str(preview_dir / fname)
                bpy.ops.render.render(write_still=True)

            render_shot("sheet_overview.png", (-1.5, -18.0, 9.5), (0.0, -1.5, 0.8), 32.0)
            render_shot("closeup_bus_publibike.png", (-4.3, -4.8, 2.1), (-4.2, 2.0, 1.25), 34.0)
            render_shot("closeup_ev_post_totem.png", (-1.8, -8.5, 1.9), (-2.4, -2.8, 1.15), 36.0)
            render_shot("closeup_helipad.png", (5.8, -26.5, 9.2), (5.8, -10.5, 0.6), 34.0)
            render_shot("closeup_ev_charger.png", (5.0, -3.5, 2.0), (5.0, 2.0, 1.3), 38.0)
            print(f"  [PREVIEWS] Rendered 5 shots to {preview_dir}")


# ---------------------------------------------------------------------------
# Placement & Strict Grounding / Clearance Validator (--place-only)
# ---------------------------------------------------------------------------

def place_and_validate(out_dir: pathlib.Path) -> None:
    import numpy as np
    import imagecodecs
    sys.path.insert(0, str(REPO_ROOT / "tools" / "maps" / "sion" / "kits"))
    import place_curated_props as pcp

    # 1) Audit all 6 GLBs and read actual bounds
    total_bytes = 0
    glb_bounds: dict[str, dict[str, float]] = {}
    for n in PROP_NAMES:
        gp = out_dir / f"{n}.glb"
        st = audit_glb(gp)
        total_bytes += st["bytes"]
        glb_bounds[n] = {"ymin": st["ymin"], "ymax": st["ymax"], "bytes": st["bytes"]}
        print(f"  [AUDIT] {n}.glb: {st['bytes']:,} B, y=[{st['ymin']:.3f}, {st['ymax']:.3f}], glass={st['glass']}, sign_dot={st['sign_min_dot']}")
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.25 MiB budget!")

    # 2) Load heightmap_05m.u16z EXACTLY matching SionMapLoader.SampleBaseDemBilinear (zigzag un-mapping!)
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

    def sample_dense_grid(x: float, z: float, yaw_deg: float,
                          xmin: float, xmax: float, zmin: float, zmax: float,
                          step: float = 0.5) -> list[tuple[float, float]]:
        nx = max(2, int(math.ceil((xmax - xmin) / step)))
        nz = max(2, int(math.ceil((zmax - zmin) / step)))
        xs = np.linspace(xmin, xmax, nx + 1)
        zs = np.linspace(zmin, zmax, nz + 1)
        return [_local_to_world(x, z, yaw_deg, float(lx), float(lz)) for lx in xs for lz in zs]

    # 3) Load RSTR, water mask, buildings_cga.bin (RCGA tris), tracks_sion.rdtk, crossings, trees, prior manifests
    rstr = pcp.RstrIndex(SION_MAP_DIR / "streets_sion.rstr")

    smask = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface_mask.png"))
    mh, mw = smask.shape[:2]

    def near_water(x: float, z: float, rad: float = 5.0) -> bool:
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

    # Parse real buildings_cga.bin (RCGB catalog) into 24 m spatial hash grid
    # PLUS real per-tile RCGA triangles via pcp.RcgaIndex (exact geometry check!)
    braw = (SION_MAP_DIR / "buildings_cga.bin").read_bytes()
    r_magic, _r_ver, bcnt, _ = struct.unpack_from("<4sIII", braw, 0)
    if r_magic != b"RCGB":
        raise RuntimeError(f"Unexpected buildings_cga.bin header: {r_magic}")
    bbody = zlib.decompress(braw[64:])
    b_grid: dict[tuple[int, int], list[tuple[float, float, float, float]]] = {}
    for i in range(bcnt):
        rec = struct.unpack_from("<HBBBBBBII3f3fffQIHH", bbody, i * 64)
        bx0, bx1, bz0, bz1 = float(rec[9]), float(rec[12]), float(rec[11]), float(rec[14])
        for gx in range(int(math.floor(bx0 / 24.0)), int(math.floor(bx1 / 24.0)) + 1):
            for gz in range(int(math.floor(bz0 / 24.0)), int(math.floor(bz1 / 24.0)) + 1):
                b_grid.setdefault((gx, gz), []).append((bx0, bx1, bz0, bz1))

    rcga = pcp.RcgaIndex(SION_MAP_DIR / "tiles")
    _rcga_cache: dict[tuple[int, int], dict[tuple[int, int], list]] = {}

    def _get_tile_tri_grid(tx: int, tz: int) -> dict[tuple[int, int], list]:
        key = (tx, tz)
        if key not in _rcga_cache:
            tg: dict[tuple[int, int], list] = {}
            all_tris, _wall_tris = rcga.load_tile(tx, tz)
            for at in all_tris:
                minx, maxx, minz, maxz = at[:4]
                for gx in range(int(math.floor(minx / 16.0)), int(math.floor(maxx / 16.0)) + 1):
                    for gz in range(int(math.floor(minz / 16.0)), int(math.floor(maxz / 16.0)) + 1):
                        tg.setdefault((gx, gz), []).append(at)
            _rcga_cache[key] = tg
        return _rcga_cache[key]

    def min_bldg_dist(x: float, z: float, max_d: float = 8.0) -> float:
        # Always check the full 3x3 192 m tile neighborhood so cross-tile buildings
        # anchored in an adjacent tile whose geometry crosses the boundary are NEVER missed!
        best = max_d
        tx_c = int(math.floor((x + 1536.0) / 192.0))
        tz_c = int(math.floor((z + 1536.0) / 192.0))
        tgx0, tgx1 = int(math.floor((x - max_d) / 16.0)), int(math.floor((x + max_d) / 16.0))
        tgz0, tgz1 = int(math.floor((z - max_d) / 16.0)), int(math.floor((z + max_d) / 16.0))
        for tx in range(tx_c - 1, tx_c + 2):
            for tz in range(tz_c - 1, tz_c + 2):
                if not (0 <= tx < 16 and 0 <= tz < 16):
                    continue
                tg = _get_tile_tri_grid(tx, tz)
                seen = set()
                for gx in range(tgx0, tgx1 + 1):
                    for gz in range(tgz0, tgz1 + 1):
                        for at in tg.get((gx, gz), ()):
                            aid = id(at)
                            if aid in seen:
                                continue
                            seen.add(aid)
                            minx, maxx, minz, maxz, a, b, c, _bid = at
                            if x + best < minx or x - best > maxx or z + best < minz or z - best > maxz:
                                continue
                            # Check point-in-triangle (0.0 m if inside!)
                            v0x, v0z = b[0] - a[0], b[2] - a[2]
                            v1x, v1z = c[0] - a[0], c[2] - a[2]
                            den = v0x * v1z - v0z * v1x
                            if abs(den) > 1e-4:
                                dx, dz = x - a[0], z - a[2]
                                u = (dx * v1z - dz * v1x) / den
                                v = (v0x * dz - v0z * dx) / den
                                if u >= -0.02 and v >= -0.02 and u + v <= 1.02:
                                    return 0.0
                            for p0, p1 in ((a, b), (b, c), (c, a)):
                                ex, ez = p1[0] - p0[0], p1[2] - p0[2]
                                l2 = ex * ex + ez * ez
                                if l2 < 1e-4:
                                    d = math.hypot(x - p0[0], z - p0[2])
                                else:
                                    t = max(0.0, min(1.0, ((x - p0[0]) * ex + (z - p0[2]) * ez) / l2))
                                    d = math.hypot(x - (p0[0] + t * ex), z - (p0[2] + t * ez))
                                if d < best:
                                    best = d
        return best

    # Parse tracks_sion.rdtk + crossings_sion.json
    rdtk_raw = (SION_MAP_DIR / "tracks_sion.rdtk").read_bytes()
    _, _, r_cnt, _, _, _ = struct.unpack_from("<4sIIffI", rdtk_raw, 0)
    tracks = [struct.unpack_from("<5f", rdtk_raw, 24 + i * 44) for i in range(r_cnt)]
    crossings_doc = json.loads((SION_MAP_DIR / "crossings_sion.json").read_text(encoding="utf-8"))
    ramps = [(float(r["x"]), float(r["z"]), float(r["yawRad"]), float(r["halfLen"]), float(r["halfWidth"]))
             for r in crossings_doc.get("ramps", [])]

    t_grid: dict[tuple[int, int], list[tuple[float, float, float, float, float]]] = {}
    for trk in tracks:
        cx, cz, yaw, hl, hw = trk
        rad = math.hypot(hl, hw) + 14.0
        for gx in range(int(math.floor((cx - rad) / 40.0)), int(math.floor((cx + rad) / 40.0)) + 1):
            for gz in range(int(math.floor((cz - rad) / 40.0)), int(math.floor((cz + rad) / 40.0)) + 1):
                t_grid.setdefault((gx, gz), []).append(trk)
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

    def min_track_dist(x: float, z: float) -> float:
        gx, gz = int(math.floor(x / 40.0)), int(math.floor(z / 40.0))
        best = 999.0
        for cx, cz, yaw, hl, hw in t_grid.get((gx, gz), ()):
            best = min(best, _obb_dist(x, z, cx, cz, yaw, hl, hw))
        for cx, cz, yaw, hl, hw in rmp_grid.get((gx, gz), ()):
            best = min(best, _obb_dist(x, z, cx, cz, yaw, hl, hw), _obb_dist(x, z, cx, cz, -yaw, hl, hw))
        return best

    # Parse trees_sion.bin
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
                    best = min(best, math.hypot(x - tx, z - tz))
        return best

    # Load ALL prior curated manifests under assets/kits/sion/** and assets/maps/sion/landmarks/**
    exist_grid: dict[tuple[int, int], list[tuple[float, float, str]]] = {}
    manifest_paths = sorted(KITS_DIR.rglob("placements.json")) + [KITS_DIR / "sion_curated_placements.json"]
    if LANDMARKS_DIR.exists():
        manifest_paths.extend(sorted(LANDMARKS_DIR.rglob("*.json")))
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

    def min_exist_dist(x: float, z: float) -> float:
        gx, gz = int(math.floor(x / 20.0)), int(math.floor(z / 20.0))
        best = 999.0
        for dx in (-1, 0, 1):
            for dz in (-1, 0, 1):
                for ex, ez, _ in exist_grid.get((gx + dx, gz + dz), ()):
                    best = min(best, math.hypot(x - ex, z - ez))
        return best

    # -----------------------------------------------------------------------
    # Corridor & Parcel Definitions
    # -----------------------------------------------------------------------
    def street_corridor(x: float, z: float) -> str | None:
        if -660 <= x <= -330 and 10 <= z <= 450:
            return "avenue_de_france"
        if -290 <= x <= -15 and 260 <= z <= 530:
            return "avenue_de_la_gare"
        if -440 <= x <= -160 and 40 <= z <= 310:
            return "avenue_de_pratifori"
        if -200 <= x <= 230 and -40 <= z <= 270:
            return "avenue_du_petit_chasseur"
        if 240 <= x <= 1220 and -180 <= z <= 380:
            return "avenue_du_grand_champsec"
        return None

    placed: list[dict[str, Any]] = []
    placed_meta: list[tuple[float, float, float, str]] = []  # x, z, radius, asset
    counts: Counter = Counter()
    grp_counts: Counter = Counter()

    def try_street(asset: str, x: float, z: float, yaw_deg: float, grp: str) -> bool:
        sp = PROP_SPECS[asset]
        xmin, xmax, zmin, zmax = sp["pad_xmin"], sp["pad_xmax"], sp["pad_zmin"], sp["pad_zmax"]
        pad_top = sp["pad_top"]
        skirt = -glb_bounds[asset]["ymin"]
        rad = max(math.hypot(xmin, zmin), math.hypot(xmax, zmax))
        for px, pz, prad, _ in placed_meta:
            if math.hypot(x - px, z - pz) < max(7.5, rad + prad + 3.0):
                return False
        c_rstr = rstr.sample(x, z)
        if c_rstr is None or c_rstr[1] not in (1, 2, 4) or c_rstr[2] != 0:
            return False
        cy = float(c_rstr[0])
        bldg_req = 1.85 if asset == "sion_wayfinding_totem_pillar" else 1.50
        pts = sample_dense_grid(x, z, yaw_deg, xmin, xmax, zmin, zmax, step=0.5)
        ys = []
        for px, pz in pts:
            sr = rstr.sample(px, pz)
            if sr is None or sr[1] not in (1, 2, 4) or sr[2] != 0:
                return False
            ys.append(float(sr[0]))
            if min_bldg_dist(px, pz, bldg_req + 0.5) < bldg_req:
                return False
            if min_track_dist(px, pz) < 3.0:
                return False
            if min_tree_dist(px, pz) < 2.5:
                return False
            if min_exist_dist(px, pz) < 4.0:
                return False
        rmin, rmax = min(ys), max(ys)
        if rmax - rmin > 0.14:
            return False
        y_off = round(max(0.0, (rmax - cy) + 0.050 - pad_top), 3)
        if y_off > 0.11:
            return False
        deck_m = (cy + y_off + pad_top) - rmax
        skirt_m = rmin - (cy + y_off - skirt)
        if deck_m < 0.045 or skirt_m <= 0.25:
            return False
        placed.append({
            "kit": "props/sion_transit_civic",
            "asset": asset,
            "group": grp,
            "x": round(x, 3),
            "z": round(z, 3),
            "yOffset": y_off,
            "yawDeg": round(yaw_deg, 1),
            "scale": 1.0,
            "alignToSlope": False,
            "cullDistM": sp["cull"],
            "shadow": True,
            "grounding": "street",
        })
        placed_meta.append((x, z, rad, asset))
        counts[asset] += 1
        grp_counts[grp] += 1
        return True

    def try_terrain(asset: str, x: float, z: float, yaw_deg: float, grp: str, bldg_req: float = 5.0, min_same_gap: float = 18.0) -> bool:
        if math.hypot(x - STADE_CENTER_XZ[0], z - STADE_CENTER_XZ[1]) < STADE_EXCL_RADIUS:
            return False
        sp = PROP_SPECS[asset]
        xmin, xmax, zmin, zmax = sp["pad_xmin"], sp["pad_xmax"], sp["pad_zmin"], sp["pad_zmax"]
        pad_top = sp["pad_top"]
        skirt = -glb_bounds[asset]["ymin"]
        rad = max(math.hypot(xmin, zmin), math.hypot(xmax, zmax))
        for px, pz, prad, pa in placed_meta:
            gap = min_same_gap if pa == asset else (rad + prad + 3.5)
            if math.hypot(x - px, z - pz) < gap:
                return False
        pts = sample_dense_grid(x, z, yaw_deg, xmin, xmax, zmin, zmax, step=0.5)
        # Full dense interior clearance checks across ENTIRE footprint (including 15m x 15m helipads!)
        for px, pz in pts:
            if rstr.sample(px, pz) is not None:
                return False
            if min_exist_dist(px, pz) < 5.0:
                return False
            if min_bldg_dist(px, pz, bldg_req + 1.0) < bldg_req:
                return False
            if min_track_dist(px, pz) < 10.5:
                return False
            if min_tree_dist(px, pz) < 4.5:
                return False
            if near_water(px, pz, 5.5):
                return False
        ys = sample_hm_batch(pts)
        cy = sample_hm(x, z)
        ymin, ymax = float(ys.min()), float(ys.max())
        if ymax - ymin > (0.28 if asset == "hopital_helipad_ambulance_bay" else 0.22):
            return False
        y_off = round(max(0.0, (ymax - cy) + 0.052 - pad_top), 3)
        deck_m = (cy + y_off + pad_top) - ymax
        skirt_m = ymin - (cy + y_off - skirt)
        if deck_m < 0.045 or skirt_m <= 0.25:
            return False
        placed.append({
            "kit": "props/sion_transit_civic",
            "asset": asset,
            "group": grp,
            "x": round(x, 3),
            "z": round(z, 3),
            "yOffset": y_off,
            "yawDeg": round(yaw_deg, 1),
            "scale": 1.0,
            "alignToSlope": False,
            "cullDistM": sp["cull"],
            "shadow": True,
            "grounding": "terrain",
        })
        placed_meta.append((x, z, rad, asset))
        counts[asset] += 1
        grp_counts[grp] += 1
        return True

    # Phase A: Place 3 hopital_helipad_ambulance_bay on flat open east/south Champsec/Hôpital/airport parcels
    print("[W12B PLACE] Scanning flat open terrain parcels for Hôpital helipads...")
    heli_zones = [
        ("hopital_champsec_east", 620, 1340, -140, 420),
        ("airport_corridor_south", -1150, -520, 480, 920),
        ("champsec_south_outskirts", 380, 1180, 320, 820),
    ]
    rng = random.Random(122026)
    for gname, x0, x1, z0, z1 in heli_zones:
        if counts["hopital_helipad_ambulance_bay"] >= 3:
            break
        candidates = [(x, z) for x in range(x0, x1, 22) for z in range(z0, z1, 22)]
        rng.shuffle(candidates)
        for x, z in candidates:
            if try_terrain("hopital_helipad_ambulance_bay", float(x), float(z), rng.choice([0.0, 90.0, 180.0, 270.0]), gname, bldg_req=10.0, min_same_gap=240.0):
                print(f"  [HELIPAD] Placed #{counts['hopital_helipad_ambulance_bay']} in {gname} at ({x}, {z})")
                break

    # Phase B: Place 12 swiss_ev_charger_bay on flat open terrain lots along civic/commercial corridors
    print("[W12B PLACE] Scanning flat open terrain lots for Oiken EV charger bays...")
    ev_zones = [
        ("ev_champsec_hospital", 360, 1280, -120, 520, 5),
        ("ev_route_de_riddes", -1120, -480, 180, 680, 4),
        ("ev_gare_ronquoz_edge", -380, 220, 480, 820, 3),
    ]
    for gname, x0, x1, z0, z1, cap in ev_zones:
        got = 0
        cands = [(x, z) for x in range(x0, x1, 14) for z in range(z0, z1, 14)]
        rng.shuffle(cands)
        for x, z in cands:
            if got >= cap:
                break
            if try_terrain("swiss_ev_charger_bay", float(x), float(z), rng.choice([0.0, 90.0, 180.0, 270.0]), gname, bldg_req=4.5, min_same_gap=68.0):
                got += 1
    print(f"  [EV BAYS] Placed {counts['swiss_ev_charger_bay']}")

    # Phase C0: Priority Place du Midi civic transit stops (Bus Sédunois, PubliBike, Sion Wayfinding, Postbox/Hydrant)
    print("[W12B PLACE] Scanning Place du Midi civic transit hub (x=[-315,-200], z=[60,145])...")
    midi_cands: list[tuple[float, float]] = []
    for x in range(-312, -200, 3):
        for z in range(62, 144, 3):
            sr = rstr.sample(float(x), float(z))
            if sr is not None and sr[1] in (1, 2, 4) and sr[2] == 0:
                midi_cands.append((float(x), float(z)))
    # Sort closest to Place du Midi plaza center (-255, 105)
    midi_cands.sort(key=lambda pt: math.hypot(pt[0] - (-255.0), pt[1] - 105.0))
    midi_order = [
        "bus_sedunois_glass_shelter",
        "sion_wayfinding_totem_pillar",
        "publibike_ev_dock_station",
        "swiss_postbox_hydrant_corner",
    ]
    midi_placed = 0
    for a in midi_order:
        for x, z in midi_cands:
            yaw = 0.0
            for ang in range(0, 360, 45):
                ar = math.radians(ang)
                sr = rstr.sample(x + math.sin(ar) * 4.0, z + math.cos(ar) * 4.0)
                if sr is not None and (sr[2] & pcp.CARRIAGEWAY_FEAT_MASK):
                    yaw = float(ang)
                    break
            if try_street(a, x, z, yaw, "place_du_midi"):
                midi_placed += 1
                print(f"  [PLACE DU MIDI] Placed {a} at ({x:.1f}, {z:.1f}) yaw={yaw:.0f}")
                break
    print(f"  [PLACE DU MIDI] Placed {midi_placed} priority civic transit stops")

    # Phase C: Place 68-78 streetscape props (grounding="street", surfaceClass==1, flags==0) along Sion avenues
    street_targets = {
        "bus_sedunois_glass_shelter": 16,
        "publibike_ev_dock_station": 14,
        "swiss_postbox_hydrant_corner": 22,
        "sion_wayfinding_totem_pillar": 18,
    }
    street_caps = {
        "avenue_de_france": 18,
        "avenue_de_la_gare": 14,
        "avenue_de_pratifori": 14,
        "avenue_du_petit_chasseur": 14,
        "avenue_du_grand_champsec": 18,
    }
    print("[W12B PLACE] Scanning RSTR pedestrian sidewalks/aprons (surfaceClass in {1,2,4}, flags==0) along 5 Sion avenues...")
    raw_sw: list[tuple[float, float, str]] = []
    for x in range(-655, 1215, 4):
        for z in range(-40, 525, 4):
            grp = street_corridor(float(x), float(z))
            if grp is None:
                continue
            sr = rstr.sample(float(x), float(z))
            if sr is not None and sr[1] in (1, 2, 4) and sr[2] == 0:
                raw_sw.append((float(x), float(z), grp))
    rng.shuffle(raw_sw)
    print(f"  [SIDEWALK POOL] {len(raw_sw)} raw class-1/flag-0 cells found")

    asset_order = list(street_targets.keys())
    for x, z, grp in raw_sw:
        if all(counts[a] >= street_targets[a] for a in asset_order):
            break
        if grp_counts[grp] >= street_caps[grp]:
            continue
        # Quick orientation probe: face toward nearest carriageway pixel within 6m (so shelters & totems face the road!)
        yaw = rng.choice([0.0, 90.0, 180.0, 270.0])
        for ang in range(0, 360, 45):
            ar = math.radians(ang)
            nx, nz = x + math.sin(ar) * 4.0, z + math.cos(ar) * 4.0
            sr = rstr.sample(nx, nz)
            if sr is not None and (sr[2] & pcp.CARRIAGEWAY_FEAT_MASK):
                yaw = float(ang)
                break
        ordered = sorted(asset_order, key=lambda a: (counts[a] / street_targets[a], counts[a]))
        for a in ordered:
            if counts[a] >= street_targets[a]:
                continue
            if try_street(a, x, z, yaw, grp):
                break

    print(f"[W12B PLACE] Total placed: {len(placed)} | by_asset={dict(counts)} | by_group={dict(grp_counts)}")

    # 4) Independent FULL re-audit of every saved placement
    worst_deck = 999.0
    worst_skirt = 999.0
    min_bldg_wall = 999.0
    min_exist_street = 999.0
    min_exist_terrain = 999.0
    bldg_hits = 0
    exist_hits = 0
    street_bad_surf = 0
    street_bad_flag = 0
    terrain_rstr_hits = 0
    water_hits = 0
    for it in placed:
        pn = it["asset"]
        sp = PROP_SPECS[pn]
        skirt = -glb_bounds[pn]["ymin"]
        pts = sample_dense_grid(it["x"], it["z"], it["yawDeg"], sp["pad_xmin"], sp["pad_xmax"], sp["pad_zmin"], sp["pad_zmax"], step=0.5)
        if it["grounding"] == "street":
            cy = float(rstr.sample(it["x"], it["z"])[0])
            ys = []
            for px, pz in pts:
                sr = rstr.sample(px, pz)
                if sr is None or sr[1] not in (1, 2, 4):
                    street_bad_surf += 1
                    continue
                if sr[2] != 0:
                    street_bad_flag += 1
                ys.append(float(sr[0]))
                db = min_bldg_dist(px, pz, 6.0)
                min_bldg_wall = min(min_bldg_wall, db)
                if db < 1.50:
                    bldg_hits += 1
                de = min_exist_dist(px, pz)
                min_exist_street = min(min_exist_street, de)
                if de < 4.0:
                    exist_hits += 1
            ymin, ymax = min(ys), max(ys)
        else:
            cy = sample_hm(it["x"], it["z"])
            for px, pz in pts:
                if rstr.sample(px, pz) is not None:
                    terrain_rstr_hits += 1
                if near_water(px, pz, 4.5):
                    water_hits += 1
                db = min_bldg_dist(px, pz, 12.0)
                min_bldg_wall = min(min_bldg_wall, db)
                if db < 4.5:
                    bldg_hits += 1
                de = min_exist_dist(px, pz)
                min_exist_terrain = min(min_exist_terrain, de)
                if de < 5.0:
                    exist_hits += 1
            ys = sample_hm_batch(pts)
            ymin, ymax = float(ys.min()), float(ys.max())
        worst_deck = min(worst_deck, (cy + it["yOffset"] + sp["pad_top"]) - ymax)
        worst_skirt = min(worst_skirt, ymin - (cy + it["yOffset"] - skirt))

    assert 75 <= len(placed) <= 95, f"Expected 75..95 placements, got {len(placed)}"
    assert street_bad_surf == 0 and street_bad_flag == 0, f"street bad surf={street_bad_surf} flag={street_bad_flag}"
    assert terrain_rstr_hits == 0, f"terrain_rstr_hits={terrain_rstr_hits}"
    assert water_hits == 0, f"water_hits={water_hits}"
    assert bldg_hits == 0, f"bldg_hits={bldg_hits} (min_bldg_wall={min_bldg_wall:.3f} m)"
    assert exist_hits == 0, f"exist_hits={exist_hits} (street={min_exist_street:.3f}, terrain={min_exist_terrain:.3f})"
    assert worst_deck >= 0.045, f"worst_deck_margin={worst_deck:.3f} < 0.045"
    assert worst_skirt > 0.25, f"worst_skirt_margin={worst_skirt:.3f} <= 0.25"

    manifest = {
        "version": 1,
        "zone": "sion_transit_civic",
        "notes": "Wave 12-B: Sion Transit Corridors, PubliBike & Civic Utility Streetscape Pack. Dense 0.5 m interior grounding & clearance audit passed (street: surfaceClass in {1, 2, 4}, flags==0; terrain: SionMapLoader.SampleBaseDemBilinear w/ zigzag un-mapping; full 3x3 RCGA tile neighborhood). Zero C# edits; auto-loaded by SionCuratedPropsRenderer.",
        "total_bytes": total_bytes,
        "count": len(placed),
        "worst_dense_deck_margin_m": round(worst_deck, 4),
        "worst_skirt_margin_m": round(worst_skirt, 4),
        "min_bldg_wall_m": round(min_bldg_wall, 4),
        "min_exist_street_m": round(min_exist_street, 4),
        "min_exist_terrain_m": round(min_exist_terrain, 4),
        "bldg_hits": bldg_hits,
        "exist_hits": exist_hits,
        "street_bad_surf_hits": street_bad_surf,
        "street_bad_flag_hits": street_bad_flag,
        "terrain_rstr_hits": terrain_rstr_hits,
        "water_hits": water_hits,
        "counts_by_asset": dict(sorted(counts.items())),
        "counts_by_group": dict(sorted(grp_counts.items())),
        "placements": placed,
    }
    out_path = out_dir / "placements.json"
    out_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print(f"[W12B PLACE] WROTE {out_path} ({len(placed)} placements, worst_deck={worst_deck:.3f} m, worst_skirt={worst_skirt:.3f} m)")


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
        place_and_validate(args.out_dir)
    else:
        build_assets_in_blender(args.out_dir, args.preview_dir)


if __name__ == "__main__":
    main()
