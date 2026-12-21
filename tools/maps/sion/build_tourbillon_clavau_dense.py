#!/usr/bin/env python3
"""High-craft Blender 5.3.1 generator & grounded placement builder for Wave 8-A:
  1) Dense Lower Clavau Terraced Vineyard Trellis Parcels (X in [180, 620], Z in [-560, -370])
  2) Château de Tourbillon Courtyard Medieval Valais Stone Craft (282..356, -532..-485)

Outputs (strictly inside owned paths):
  - assets/kits/sion/props/tourbillon_clavau_dense/clavau_vine_parcel_3x6m.glb
  - assets/kits/sion/props/tourbillon_clavau_dense/tourbillon_courtyard_well.glb
  - assets/kits/sion/props/tourbillon_clavau_dense/tourbillon_ruin_archway.glb
  - assets/kits/sion/props/tourbillon_clavau_dense/tourbillon_courtyard_bench_rack.glb
  - assets/kits/sion/props/tourbillon_clavau_dense/tourbillon_banner_flagstaff.glb
  - assets/kits/sion/props/tourbillon_clavau_dense/tourbillon_cobble_courtyard_pad.glb
  - assets/kits/sion/props/tourbillon_clavau_dense/placements.json

Hard Contracts:
  - Embedded JPEG PBR textures only (zero Draco / meshopt / KTX2, doubleSided=false).
  - Total GLB footprint strictly <= 1.4 MiB (1,468,006 bytes).
  - Auto-loaded by client/SionCuratedPropsRenderer.cs (zero C# edits).
  - Do NOT sink top pads underground: yOffset strictly in [-0.04, +0.06], relying on
    -1.2 m (courtyard) / -1.5 m (steep vine parcel) buried skirts so worst_skirt_margin > 0.25 m.
  - Clearances: >= 14 m from tracks_sion.rdtk / crossings_sion.json graded cuts,
    0 building/road/tree/water overlaps, >= 3.0 m from ALL existing curated props,
    and 0 collisions with Tourbillon castle walls, towers, chapel, cistern, or raised decks.

Usage:
  1) Build GLBs + contact sheet + hillside vineyard & courtyard previews (Blender 5.3.1):
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/build_tourbillon_clavau_dense.py -- \\
       --preview-dir <scratch/artist-w8-tourbillon>

  2) Sample, validate & write placements.json (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_tourbillon_clavau_dense.py --place-only \\
       --preview-dir <scratch/artist-w8-tourbillon>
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
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "tourbillon_clavau_dense"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.4 * 1024 * 1024)  # 1,468,006 bytes hard ceiling

PROP_NAMES = [
    "clavau_vine_parcel_3x6m",
    "tourbillon_courtyard_well",
    "tourbillon_ruin_archway",
    "tourbillon_courtyard_bench_rack",
    "tourbillon_banner_flagstaff",
    "tourbillon_cobble_courtyard_pad",
]

# Known skirt depth below local Y=0 (glTF up) and footprint half-extents (X, Z) in meters
PROP_SPECS: dict[str, dict[str, float]] = {
    "clavau_vine_parcel_3x6m":        {"hx": 3.00, "hz": 1.50, "skirt": 1.50},
    "tourbillon_courtyard_well":      {"hx": 1.55, "hz": 1.55, "skirt": 1.20},
    "tourbillon_ruin_archway":        {"hx": 2.15, "hz": 0.72, "skirt": 1.20},
    "tourbillon_courtyard_bench_rack":{"hx": 1.75, "hz": 0.85, "skirt": 1.20},
    "tourbillon_banner_flagstaff":    {"hx": 0.60, "hz": 0.60, "skirt": 1.20},
    "tourbillon_cobble_courtyard_pad":{"hx": 3.55, "hz": 2.65, "skirt": 1.20},
}

TOURBILLON_REPLACED_BIDS = {1236, 1370}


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
    png += chunk(b"IDAT", zlib.compress(raw, level=7))
    png += chunk(b"IEND", b"")
    path.write_bytes(png)


def audit_glb(glb_path: pathlib.Path) -> dict[str, Any]:
    """Validate GLB v2 binary header, extensions, image MIME types, and doubleSided=false."""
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
    # Deterministic procedural noise & PBR texture baking (tileable JPEG)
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
        nx = -dhdx
        ny = dhdy
        nz = np.ones_like(height)
        inv = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
        rgb = np.stack([nx * inv * 0.5 + 0.5, ny * inv * 0.5 + 0.5, nz * inv * 0.5 + 0.5], axis=-1)
        return np.clip(rgb * 255.0 + 0.5, 0, 255).astype(np.uint8)

    def _save_jpeg(tmp_dir: pathlib.Path, name: str, arr_u8: np.ndarray, quality: int = 76) -> pathlib.Path:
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

        # 1) Valais dry-stone schist (terrace toes, well base, arch rubble)
        def make_schist(res: int, seed: int, q_alb: int = 74, q_nrm: int = 68, lichen_amt: float = 0.42):
            rng = np.random.default_rng(seed)
            n_rows = 10
            yy = np.arange(res, dtype=np.float32)[:, None] / res
            xx = np.arange(res, dtype=np.float32)[None, :] / res
            h = np.zeros((res, res), dtype=np.float32)
            tone = np.zeros((res, res), dtype=np.float32)
            warm = np.zeros((res, res), dtype=np.float32)
            crevice = np.zeros((res, res), dtype=np.float32)
            for r in range(n_rows):
                r0, r1 = r / n_rows, (r + 1) / n_rows
                m = ((yy >= r0) & (yy < r1))[:, 0]
                n_st = int(rng.integers(4, 7))
                shift = float(rng.random())
                px = (xx + shift) % 1.0 * n_st
                sid = np.floor(px).astype(np.int32) % n_st
                u = px - np.floor(px)
                v = (yy - r0) / (r1 - r0)
                edge = np.minimum(np.clip(np.minimum(u, 1.0 - u) / 0.09, 0.0, 1.0),
                                  np.clip(np.minimum(v, 1.0 - v) / 0.13, 0.0, 1.0))
                t_lut = rng.uniform(0.38, 0.92, n_st).astype(np.float32)
                w_lut = rng.uniform(0.0, 1.0, n_st).astype(np.float32)
                p_lut = rng.uniform(0.62, 1.0, n_st).astype(np.float32)
                h[m] = (np.power(edge, 0.45) * p_lut[sid])[m]
                tone[m] = t_lut[sid][0][None, :][0]
                warm[m] = w_lut[sid][0][None, :][0]
                crevice[m] = (1.0 - np.clip(edge / 0.65, 0.0, 1.0))[m]
            grain = _tileable_fbm(res, [(8, 0.35), (16, 0.30), (32, 0.22), (64, 0.13)], seed + 1)
            h = np.clip(h * 0.78 + grain * 0.22, 0.0, 1.0)
            cool = np.array([0.46, 0.45, 0.42], dtype=np.float32)
            wcol = np.array([0.62, 0.52, 0.39], dtype=np.float32)
            alb = (cool * (1.0 - warm[..., None]) + wcol * warm[..., None]) * (0.58 + 0.50 * tone[..., None])
            alb *= (0.78 + 0.34 * grain[..., None])
            alb = alb * (1.0 - 0.72 * crevice[..., None]) + np.array([0.08, 0.072, 0.06], dtype=np.float32) * (0.72 * crevice[..., None])
            ln = _tileable_fbm(res, [(6, 0.6), (16, 0.4)], seed + 3)
            lm = np.clip((ln - 0.72) * 4.5, 0.0, lichen_amt) * (1.0 - crevice)
            alb = alb * (1.0 - lm[..., None]) + np.array([0.46, 0.49, 0.27], dtype=np.float32) * lm[..., None]
            return {
                "albedo": _save_jpeg(tex_dir, f"schist_{seed}_alb", np.clip(alb * 255, 0, 255).astype(np.uint8), q_alb),
                "normal": _save_jpeg(tex_dir, f"schist_{seed}_nrm", _height_to_normal(h, 8.5), q_nrm),
            }

        out["schist"] = make_schist(384, seed=107, q_alb=78, q_nrm=72, lichen_amt=0.45)

        # 2) Dressed warm Tourbillon limestone ashlar (well curb, archway voussoirs, plinths)
        def make_limestone(res: int, seed: int):
            rng = np.random.default_rng(seed)
            n_rows = 6
            yy = np.arange(res, dtype=np.float32)[:, None] / res
            xx = np.arange(res, dtype=np.float32)[None, :] / res
            h = np.zeros((res, res), dtype=np.float32)
            tone = np.zeros((res, res), dtype=np.float32)
            joint = np.zeros((res, res), dtype=np.float32)
            for r in range(n_rows):
                r0, r1 = r / n_rows, (r + 1) / n_rows
                m = ((yy >= r0) & (yy < r1))[:, 0]
                n_st = 4
                px = (xx + (0.5 if r % 2 else 0.0)) % 1.0 * n_st
                sid = np.floor(px).astype(np.int32) % n_st
                u = px - np.floor(px)
                v = (yy - r0) / (r1 - r0)
                edge = np.minimum(np.clip(np.minimum(u, 1.0 - u) / 0.055, 0.0, 1.0),
                                  np.clip(np.minimum(v, 1.0 - v) / 0.085, 0.0, 1.0))
                t_lut = rng.uniform(0.76, 1.12, n_st).astype(np.float32)
                h[m] = np.power(edge, 0.40)[m]
                tone[m] = t_lut[sid][0][None, :][0]
                joint[m] = (1.0 - np.clip(edge / 0.72, 0.0, 1.0))[m]
            grain = _tileable_fbm(res, [(8, 0.40), (16, 0.30), (32, 0.20), (64, 0.10)], seed + 5)
            h = np.clip(h * 0.80 + grain * 0.20, 0.0, 1.0)
            base = np.array([0.69, 0.63, 0.52], dtype=np.float32)
            alb = base * tone[..., None] * (0.86 + 0.28 * grain[..., None])
            mortar = np.array([0.42, 0.38, 0.31], dtype=np.float32)
            alb = alb * (1.0 - 0.58 * joint[..., None]) + mortar * (0.58 * joint[..., None])
            return {
                "albedo": _save_jpeg(tex_dir, "limestone_alb", np.clip(alb * 255, 0, 255).astype(np.uint8), 75),
                "normal": _save_jpeg(tex_dir, "limestone_nrm", _height_to_normal(h, 6.2), 68),
            }

        out["limestone"] = make_limestone(384, seed=211)

        # 3) Sun-weathered chestnut/oak timber (vineyard posts, well windlass, benches, weapon rack)
        def make_timber(res: int, seed: int, name: str, dark_rgb, warm_rgb, silver_amt: float = 0.28):
            rng = np.random.default_rng(seed)
            n_planks = 6
            yy = np.arange(res, dtype=np.float32)[:, None] / res
            pos = yy * n_planks
            lid = np.floor(pos).astype(np.int32) % n_planks
            in_l = pos - np.floor(pos)
            g = _tileable_fbm(res, [(6, 0.35), (14, 0.35), (32, 0.20), (64, 0.10)], seed + 1)
            rings = 0.5 + 0.5 * np.sin((yy * 120.0 + g * 5.2) * 2.0 * math.pi * 0.35)
            streak = _tileable_fbm(res, [(4, 0.55), (12, 0.30), (24, 0.15)], seed + 2)
            seam = np.power(np.clip(np.minimum(in_l, 1.0 - in_l) / 0.06, 0.0, 1.0), 0.55)
            lut = rng.uniform(0.76, 1.20, n_planks).astype(np.float32)
            blend = np.clip(rings * 0.5 + streak * 0.5, 0.0, 1.0)
            alb = (np.array(dark_rgb, dtype=np.float32) * (1.0 - blend[..., None])
                   + np.array(warm_rgb, dtype=np.float32) * blend[..., None]) * lut[lid][..., None]
            silv = np.clip((streak - 0.56) * 1.5, 0.0, silver_amt)
            alb = alb * (1.0 - silv[..., None]) + np.array([0.40, 0.36, 0.32], dtype=np.float32) * silv[..., None]
            alb *= (0.38 + 0.62 * seam[..., None])
            h = np.clip(seam * 0.68 + rings * 0.20 + g * 0.12, 0.0, 1.0)
            return {
                "albedo": _save_jpeg(tex_dir, f"{name}_alb", np.clip(alb * 255, 0, 255).astype(np.uint8), 72),
                "normal": _save_jpeg(tex_dir, f"{name}_nrm", _height_to_normal(h, 5.2), 65),
            }

        out["oak"] = make_timber(384, 307, "oak", (0.18, 0.11, 0.065), (0.39, 0.25, 0.14), silver_amt=0.32)
        out["bark"] = make_timber(192, 319, "bark", (0.13, 0.085, 0.055), (0.28, 0.19, 0.12), silver_amt=0.22)

        # 4) Valais lauze stone-slate roof (well canopy)
        def make_lauze(res: int, seed: int):
            rng = np.random.default_rng(seed)
            n_rows = 8
            yy = np.arange(res, dtype=np.float32)[:, None] / res
            xx = np.arange(res, dtype=np.float32)[None, :] / res
            rpos = yy * n_rows
            rid = np.floor(rpos).astype(np.int32) % n_rows
            in_r = rpos - np.floor(rpos)
            h = np.zeros((res, res), dtype=np.float32)
            tone = np.zeros((res, res), dtype=np.float32)
            ao = np.ones((res, res), dtype=np.float32)
            for r in range(n_rows):
                m = rid == r
                ns = int(rng.integers(5, 8))
                px = (xx + float(rng.random())) % 1.0 * ns
                sid = np.floor(px).astype(np.int32) % ns
                u = px - np.floor(px)
                tl = rng.uniform(0.62, 1.16, ns).astype(np.float32)
                edge_u = np.clip(np.minimum(u, 1.0 - u) / 0.07, 0.0, 1.0)
                m1 = m[:, 0]
                h[m1] = (0.3 + 0.55 * (1.0 - in_r) + 0.15 * edge_u)[m1]
                tone[m1] = tl[sid][0]
                ao[m1] = (0.48 + 0.52 * np.clip(in_r / 0.18, 0.0, 1.0) * (0.68 + 0.32 * edge_u))[m1]
            grain = _tileable_fbm(res, [(8, 0.4), (24, 0.4), (48, 0.2)], seed + 1)
            slate = np.array([0.23, 0.24, 0.27], dtype=np.float32)
            alb = slate * tone[..., None] * (0.80 + 0.35 * grain[..., None]) * ao[..., None]
            return {
                "albedo": _save_jpeg(tex_dir, "lauze_alb", np.clip(alb * 255, 0, 255).astype(np.uint8), 72),
                "normal": _save_jpeg(tex_dir, "lauze_nrm", _height_to_normal(np.clip(h * 0.78 + grain * 0.22, 0, 1), 7.0), 66),
            }

        out["lauze"] = make_lauze(384, 401)

        # 5) Rich Valais grapevine foliage (multi-tone sunlit emerald / olive / warm vine leaves)
        def make_foliage(res: int, seed: int):
            rng = np.random.default_rng(seed)
            n1 = _tileable_fbm(res, [(6, 0.35), (14, 0.35), (28, 0.20), (56, 0.10)], seed)
            n2 = _tileable_fbm(res, [(10, 0.45), (24, 0.35), (48, 0.20)], seed + 7)
            # Layered leaf-blob height for crisp aerial specular micro-shading
            h = np.zeros((res, res), dtype=np.float32)
            yy = np.arange(res, dtype=np.float32)[:, None] / res
            xx = np.arange(res, dtype=np.float32)[None, :] / res
            alb = np.zeros((res, res, 3), dtype=np.float32)
            deep = np.array([0.09, 0.21, 0.06], dtype=np.float32)
            mid = np.array([0.20, 0.38, 0.09], dtype=np.float32)
            sun = np.array([0.36, 0.50, 0.14], dtype=np.float32)
            gold = np.array([0.48, 0.46, 0.16], dtype=np.float32)
            alb = deep * (1.0 - n1[..., None]) + mid * n1[..., None]
            sun_m = np.clip((n2 - 0.48) * 2.4, 0.0, 1.0)[..., None]
            alb = alb * (1.0 - sun_m * 0.72) + sun * (sun_m * 0.72)
            gold_m = np.clip((n1 * n2 - 0.44) * 3.8, 0.0, 0.45)[..., None]
            alb = alb * (1.0 - gold_m) + gold * gold_m
            # Sprinkle tiny dark leaf shadows for rich depth from Hornet distance
            for _ in range(180):
                cx = float(rng.random())
                cy = float(rng.random())
                r = float(rng.uniform(0.025, 0.065))
                dx = np.minimum(np.abs(xx - cx), 1.0 - np.abs(xx - cx))
                dy = np.minimum(np.abs(yy - cy), 1.0 - np.abs(yy - cy))
                d = np.sqrt(dx * dx + dy * dy)
                leaf = np.clip(1.0 - d / r, 0.0, 1.0)
                shd = float(rng.uniform(0.55, 1.28))
                mask = (leaf > 0.15)
                h[mask] = np.maximum(h[mask], leaf[mask] * float(rng.uniform(0.6, 1.0)))
                col_l = alb[mask] * shd + np.array([0.02, 0.04, 0.01], dtype=np.float32) * (shd - 0.8)
                alb[mask] = alb[mask] * 0.45 + np.clip(col_l, 0.03, 0.85) * 0.55
            h = np.clip(h * 0.65 + n2 * 0.35, 0.0, 1.0)
            return {
                "albedo": _save_jpeg(tex_dir, "vine_leaf_alb", np.clip(alb * 255, 0, 255).astype(np.uint8), 76),
                "normal": _save_jpeg(tex_dir, "vine_leaf_nrm", _height_to_normal(h, 6.8), 66),
            }

        out["vine_leaf"] = make_foliage(384, 503)

        # 6) Vineyard stony loam terrace earth (parcel bed & skirt)
        def make_soil(res: int, seed: int):
            g1 = _tileable_fbm(res, [(6, 0.35), (14, 0.35), (32, 0.20), (64, 0.10)], seed)
            g2 = _tileable_fbm(res, [(12, 0.5), (32, 0.3), (64, 0.2)], seed + 9)
            dark = np.array([0.21, 0.17, 0.12], dtype=np.float32)
            warm = np.array([0.39, 0.32, 0.22], dtype=np.float32)
            alb = dark * (1.0 - g1[..., None]) + warm * g1[..., None]
            pebble = np.clip((g2 - 0.72) * 4.5, 0.0, 0.65)[..., None]
            alb = alb * (1.0 - pebble) + np.array([0.56, 0.52, 0.45], dtype=np.float32) * pebble
            return {
                "albedo": _save_jpeg(tex_dir, "soil_alb", np.clip(alb * 255, 0, 255).astype(np.uint8), 70),
                "normal": _save_jpeg(tex_dir, "soil_nrm", _height_to_normal(np.clip(g1 * 0.5 + g2 * 0.5, 0, 1), 6.0), 62),
            }

        out["soil"] = make_soil(192, 607)

        # 7) Medieval Valais porphyry & limestone cobblestone paving (courtyard pad)
        def make_cobble(res: int, seed: int):
            rng = np.random.default_rng(seed)
            n_rows = 10
            yy = np.arange(res, dtype=np.float32)[:, None] / res
            xx = np.arange(res, dtype=np.float32)[None, :] / res
            h = np.zeros((res, res), dtype=np.float32)
            alb = np.zeros((res, res, 3), dtype=np.float32)
            moss_m = np.zeros((res, res), dtype=np.float32)
            # Subtle arched Roman/medieval fan wave per row
            wave = np.sin(xx * 2.0 * math.pi * 2.0) * 0.018
            yy_w = (yy + wave) % 1.0
            for r in range(n_rows):
                r0, r1 = r / n_rows, (r + 1) / n_rows
                m = (yy_w >= r0) & (yy_w < r1)
                n_st = 9
                px = (xx + (0.5 / n_st if r % 2 else 0.0)) % 1.0 * n_st
                sid = np.floor(px).astype(np.int32) % n_st
                u = (px - np.floor(px)) * 2.0 - 1.0
                v = ((yy_w - r0) / (r1 - r0)) * 2.0 - 1.0
                # Rounded cobble dome!
                dist = np.sqrt((u * 0.96) ** 2 + (v * 0.96) ** 2)
                dome = np.clip(1.0 - dist, 0.0, 1.0)
                dome = np.power(dome, 0.42)
                # Mix of cool Valais granite, warm limestone & muted rose porphyry cobbles
                palette = np.array([
                    [0.54, 0.51, 0.45],
                    [0.44, 0.43, 0.40],
                    [0.59, 0.54, 0.46],
                    [0.49, 0.42, 0.39],
                    [0.62, 0.58, 0.50],
                ], dtype=np.float32)
                idx_lut = rng.integers(0, len(palette), size=n_st)
                tone_lut = rng.uniform(0.76, 1.15, size=n_st).astype(np.float32)
                scol = np.broadcast_to(palette[idx_lut[sid]] * tone_lut[sid][..., None], (res, res, 3))
                h[m] = dome[m]
                alb[m] = scol[m]
                moss_m[m] = np.clip(1.0 - dome[m] * 1.45, 0.0, 1.0)
            g = _tileable_fbm(res, [(8, 0.4), (24, 0.35), (48, 0.25)], seed + 3)
            mn = _tileable_fbm(res, [(6, 0.6), (18, 0.4)], seed + 5)
            alb *= (0.82 + 0.34 * g[..., None])
            # Sandy/mossy cobblestone crevices
            crev_col = np.array([0.23, 0.21, 0.16], dtype=np.float32) * (1.0 - 0.4 * mn[..., None]) \
                + np.array([0.20, 0.28, 0.13], dtype=np.float32) * (0.4 * mn[..., None])
            alb = alb * (1.0 - 0.78 * moss_m[..., None]) + crev_col * (0.78 * moss_m[..., None])
            return {
                "albedo": _save_jpeg(tex_dir, "cobble_alb", np.clip(alb * 255, 0, 255).astype(np.uint8), 76),
                "normal": _save_jpeg(tex_dir, "cobble_nrm", _height_to_normal(np.clip(h * 0.8 + g * 0.2, 0, 1), 8.2), 70),
            }

        out["cobble"] = make_cobble(384, 709)

        # 8) Authentic Valais 13-star woven linen banner (vertical white/red split, 4+5+4 stars!)
        def make_valais_banner(w: int = 256, h: int = 256):
            yy, xx = np.mgrid[0:h, 0:w].astype(np.float32)
            u = xx / (w - 1.0)
            v = yy / (h - 1.0)  # row 0 = top
            white = np.array([0.92, 0.89, 0.82], dtype=np.float32)
            red = np.array([0.74, 0.11, 0.12], dtype=np.float32)
            img = np.where(u[..., None] < 0.5, white, red)

            def star_mask(cx: float, cy: float, r_out: float) -> np.ndarray:
                r_in = r_out * 0.39
                pts = []
                for k in range(10):
                    a = -math.pi * 0.5 + k * (math.pi / 5.0)
                    r = r_out if (k % 2 == 0) else r_in
                    pts.append((cx + r * math.cos(a), cy + r * math.sin(a)))
                inside = np.zeros_like(u, dtype=bool)
                n_p = len(pts)
                j = n_p - 1
                for i in range(n_p):
                    xi, yi = pts[i]
                    xj, yj = pts[j]
                    cond = ((yi > v) != (yj > v)) & (u < (xj - xi) * (v - yi) / (yj - yi + 1e-12) + xi)
                    inside ^= cond
                    j = i
                return inside

            # 13 Valais stars: 4 left (red on white), 5 center (counterchanged), 4 right (white on red)
            r_st = 0.076
            for k in range(4):
                cy = 0.16 + k * 0.226
                img[star_mask(0.22, cy, r_st)] = red
                img[star_mask(0.78, cy, r_st)] = white
            for k in range(5):
                cy = 0.115 + k * 0.192
                m = star_mask(0.50, cy, r_st)
                left_m = m & (u < 0.5)
                right_m = m & (u >= 0.5)
                img[left_m] = red
                img[right_m] = white

            # Subtle woven linen grain & gentle antique banner shading near hoist/hem
            weave = 0.94 + 0.06 * (np.sin(xx * 1.6) * np.cos(yy * 1.6))
            wear = _tileable_fbm(w, [(6, 0.5), (16, 0.3), (32, 0.2)], 811)
            shade = (0.90 + 0.16 * wear) * weave
            # Dark stitched hoist hem edge
            img *= shade[..., None]
            alb_u8 = np.clip(img * 255, 0, 255).astype(np.uint8)
            return {
                "albedo": _save_jpeg(tex_dir, "valais_banner_alb", alb_u8, 86),
            }

        out["valais_banner"] = make_valais_banner(384, 384)
        return out

    # -----------------------------------------------------------------------
    # Material & BMesh helpers (strictly doubleSided=False!)
    # -----------------------------------------------------------------------

    def _make_pbr_mat(name: str, tex_entry: dict[str, pathlib.Path] | None = None,
                      base_col=(0.5, 0.5, 0.5, 1.0), roughness=0.82, metallic=0.0,
                      uv_scale=(1.0, 1.0)):
        mat = bpy.data.materials.new(name)
        mat.use_nodes = True
        mat.use_backface_culling = True  # glTF doubleSided = false!
        nt = mat.node_tree
        bsdf = nt.nodes.get("Principled BSDF")
        bsdf.inputs["Base Color"].default_value = base_col
        bsdf.inputs["Roughness"].default_value = roughness
        bsdf.inputs["Metallic"].default_value = metallic
        if tex_entry:
            if "albedo" in tex_entry:
                img_a = bpy.data.images.load(str(tex_entry["albedo"]), check_existing=True)
                img_a.colorspace_settings.name = "sRGB"
                tn_a = nt.nodes.new("ShaderNodeTexImage")
                tn_a.image = img_a
                nt.links.new(tn_a.outputs["Color"], bsdf.inputs["Base Color"])
            if "normal" in tex_entry:
                img_n = bpy.data.images.load(str(tex_entry["normal"]), check_existing=True)
                img_n.colorspace_settings.name = "Non-Color"
                tn_n = nt.nodes.new("ShaderNodeTexImage")
                tn_n.image = img_n
                nmap = nt.nodes.new("ShaderNodeNormalMap")
                nmap.inputs["Strength"].default_value = 0.85
                nt.links.new(tn_n.outputs["Color"], nmap.inputs["Color"])
                nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])
        return mat

    class MeshBuilder:
        """Simple manifold box/cylinder/prism builder with box-projected UVs (no double-sided!)."""

        def __init__(self, name: str, mats: dict[str, Any]):
            self.name = name
            self.mats = mats
            self.mat_order: list[str] = []
            self.mat_idx: dict[str, int] = {}
            self.bm = bmesh.new()
            self.uv_layer = self.bm.loops.layers.uv.verify()

        def _mid(self, mname: str) -> int:
            if mname not in self.mat_idx:
                self.mat_idx[mname] = len(self.mat_order)
                self.mat_order.append(mname)
            return self.mat_idx[mname]

        def _box_uv_face(self, face, uv_scale: float = 0.5):
            n = face.normal
            ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
            for lp in face.loops:
                c = lp.vert.co
                if az >= ax and az >= ay:
                    u, v = c.x * uv_scale, c.y * uv_scale
                elif ax >= ay:
                    u, v = c.y * uv_scale, c.z * uv_scale
                else:
                    u, v = c.x * uv_scale, c.z * uv_scale
                lp[self.uv_layer].uv = (u, v)

        def add_box(self, size, center=(0, 0, 0), rot_deg=(0, 0, 0), mat="limestone",
                    uv_scale: float = 0.45, bevel: float = 0.0):
            sx, sy, sz = size
            xf = (Matrix.Translation(Vector(center))
                  @ Euler(tuple(math.radians(a) for a in rot_deg), "XYZ").to_matrix().to_4x4()
                  @ Matrix.Diagonal((sx, sy, sz, 1.0)))
            before_faces = set(self.bm.faces)
            res = bmesh.ops.create_cube(self.bm, size=1.0, matrix=xf)
            if bevel > 0.0:
                edges = list({e for v in res["verts"] for e in v.link_edges})
                bmesh.ops.bevel(self.bm, geom=edges, offset=bevel, segments=1,
                                affect="EDGES", clamp_overlap=True)
            mi = self._mid(mat)
            self.bm.normal_update()
            for f in self.bm.faces:
                if f not in before_faces:
                    f.material_index = mi
                    self._box_uv_face(f, uv_scale=uv_scale)

        def add_cyl(self, r_bot: float, r_top: float, height: float, center=(0, 0, 0),
                    rot_deg=(0, 0, 0), segs: int = 10, mat="oak", uv_scale: float = 0.65):
            xf = (Matrix.Translation(Vector(center))
                  @ Euler(tuple(math.radians(a) for a in rot_deg), "XYZ").to_matrix().to_4x4())
            res = bmesh.ops.create_cone(
                self.bm, cap_ends=True, cap_tris=False, segments=segs,
                radius1=r_bot, radius2=r_top, depth=height, matrix=xf,
            )
            verts = res["verts"]
            faces = list({f for v in verts for f in v.link_faces})
            mi = self._mid(mat)
            self.bm.normal_update()
            for f in faces:
                if f.is_valid:
                    f.material_index = mi
                    self._box_uv_face(f, uv_scale=uv_scale)

        def add_hollow_ring(self, r_in: float, r_out: float, z_bot: float, z_top: float,
                            segs: int = 12, mat: str = "limestone", mat_top: str | None = None,
                            uv_scale: float = 0.55):
            mi = self._mid(mat)
            mi_t = self._mid(mat_top or mat)
            ib, it, ob, ot = [], [], [], []
            for i in range(segs):
                a = 2.0 * math.pi * i / segs
                ca, sa = math.cos(a), math.sin(a)
                ib.append(self.bm.verts.new((r_in * ca, r_in * sa, z_bot)))
                it.append(self.bm.verts.new((r_in * ca, r_in * sa, z_top)))
                ob.append(self.bm.verts.new((r_out * ca, r_out * sa, z_bot)))
                ot.append(self.bm.verts.new((r_out * ca, r_out * sa, z_top)))
            for i in range(segs):
                j = (i + 1) % segs
                f_o = self.bm.faces.new((ob[i], ob[j], ot[j], ot[i]))
                f_o.material_index = mi
                f_i = self.bm.faces.new((ib[j], ib[i], it[i], it[j]))
                f_i.material_index = mi
                f_t = self.bm.faces.new((it[i], ot[i], ot[j], it[j]))
                f_t.material_index = mi_t
                f_b = self.bm.faces.new((ob[i], ib[i], ib[j], ob[j]))
                f_b.material_index = mi
            self.bm.normal_update()
            for f in self.bm.faces:
                if f.material_index in (mi, mi_t):
                    self._box_uv_face(f, uv_scale=uv_scale)

        def add_poly_prism(self, pts_xy, z_bot: float, z_top: float, mat="cobble",
                           mat_side: str | None = None, uv_scale: float = 0.45):
            mi_top = self._mid(mat)
            mi_side = self._mid(mat_side or mat)
            vb = [self.bm.verts.new((x, y, z_bot)) for x, y in pts_xy]
            vt = [self.bm.verts.new((x, y, z_top)) for x, y in pts_xy]
            f_top = self.bm.faces.new(vt)
            f_top.material_index = mi_top
            f_bot = self.bm.faces.new(list(reversed(vb)))
            f_bot.material_index = mi_side
            n = len(pts_xy)
            sides = []
            for i in range(n):
                j = (i + 1) % n
                fs = self.bm.faces.new((vb[i], vb[j], vt[j], vt[i]))
                fs.material_index = mi_side
                sides.append(fs)
            self.bm.normal_update()
            self._box_uv_face(f_top, uv_scale=uv_scale)
            self._box_uv_face(f_bot, uv_scale=uv_scale)
            for fs in sides:
                self._box_uv_face(fs, uv_scale=uv_scale)

        def add_leaf_cluster(self, center, rx: float, ry: float, rz: float,
                             rot_deg=(0, 0, 0), mat="vine_leaf", seed: int = 0):
            """Closed manifold lumpy organic bough cluster (zero doubleSided planes!)."""
            rng = random.Random(seed)
            xf = (Matrix.Translation(Vector(center))
                  @ Euler(tuple(math.radians(a) for a in rot_deg), "XYZ").to_matrix().to_4x4())
            res = bmesh.ops.create_icosphere(self.bm, subdivisions=1, radius=1.0)
            verts = res["verts"]
            for v in verts:
                jitter = rng.uniform(0.80, 1.22)
                v.co = xf @ Vector((v.co.x * rx * jitter, v.co.y * ry * jitter, v.co.z * rz * jitter))
            faces = list({f for v in verts for f in v.link_faces})
            mi = self._mid(mat)
            self.bm.normal_update()
            for f in faces:
                if f.is_valid:
                    f.material_index = mi
                    self._box_uv_face(f, uv_scale=0.85)

        def add_quad_uv(self, p0, p1, p2, p3, uvs, mat="valais_banner"):
            """Add explicit quad preserving exact winding & non-mirrored UVs (never recalc!)."""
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

    def make_shared_mats(tex):
        return {
            "schist": _make_pbr_mat("SchistDryStone", tex["schist"], roughness=0.92),
            "limestone": _make_pbr_mat("TourbillonLimestone", tex["limestone"], roughness=0.84),
            "oak": _make_pbr_mat("WeatheredOak", tex["oak"], roughness=0.86),
            "bark": _make_pbr_mat("VineBark", tex["bark"], roughness=0.94),
            "lauze": _make_pbr_mat("ValaisLauze", tex["lauze"], roughness=0.82),
            "vine_leaf": _make_pbr_mat("GrapevineLeaf", tex["vine_leaf"], roughness=0.78),
            "soil": _make_pbr_mat("TerraceLoam", tex["soil"], roughness=0.96),
            "cobble": _make_pbr_mat("ValaisCobble", tex["cobble"], roughness=0.84),
            "iron": _make_pbr_mat("ForgedIron", None, base_col=(0.14, 0.14, 0.15, 1.0), roughness=0.52, metallic=0.88),
            "wire": _make_pbr_mat("GalvWire", None, base_col=(0.24, 0.25, 0.26, 1.0), roughness=0.48, metallic=0.82),
            "grape_red": _make_pbr_mat("PinotGrapes", None, base_col=(0.16, 0.05, 0.14, 1.0), roughness=0.44),
            "grape_gold": _make_pbr_mat("ChasselasGrapes", None, base_col=(0.48, 0.52, 0.16, 1.0), roughness=0.42),
            "rope": _make_pbr_mat("HempRope", None, base_col=(0.48, 0.39, 0.24, 1.0), roughness=0.94),
            "well_water": _make_pbr_mat("WellWater", None, base_col=(0.04, 0.09, 0.11, 1.0), roughness=0.14, metallic=0.05),
            "valais_red": _make_pbr_mat("ValaisRed", None, base_col=(0.68, 0.10, 0.11, 1.0), roughness=0.78),
            "valais_white": _make_pbr_mat("ValaisWhite", None, base_col=(0.88, 0.85, 0.78, 1.0), roughness=0.80),
            "valais_banner": _make_pbr_mat("ValaisBanner13", tex["valais_banner"], roughness=0.86),
        }

    # -----------------------------------------------------------------------
    # 6 High-Craft Valais Props (Blender Z-up, -Y = downhill/south glTF +Z)
    # -----------------------------------------------------------------------

    def build_vine_parcel_3x6m(mats, out_path: pathlib.Path):
        """3x6 m stepped Valais terraced vineyard parcel (3 contour vine rows + -1.5 m dry-stone skirt!)."""
        mb = MeshBuilder("clavau_vine_parcel_3x6m", mats)
        rng = random.Random(20260801)

        # 1) Deep buried terrace base skirt (-1.52 m bottom!) so even 35° Clavau slopes show zero floating!
        #    3 stepped earth shelves descending slightly toward -Y (downhill = glTF +Z)
        #    Top earth heights: back (north) +0.34, mid +0.10, front (south) -0.10 (with stone toe lip!)
        mb.add_box((6.00, 1.08, 1.86), (0.0, 0.96, -0.59), mat="soil", uv_scale=0.35)      # back shelf (-1.52..+0.34)
        mb.add_box((6.00, 1.04, 1.62), (0.0, 0.00, -0.71), mat="soil", uv_scale=0.35)      # mid shelf  (-1.52..+0.10)
        mb.add_box((6.00, 1.02, 1.44), (0.0, -0.96, -0.80), mat="soil", uv_scale=0.35)     # front shelf(-1.52..-0.08)

        # 2) Dry-stone schist retaining curb skirt along downhill face (-Y) + low side cheek returns!
        mb.add_box((6.06, 0.24, 1.60), (0.0, -1.46, -0.72), mat="schist", uv_scale=0.45, bevel=0.02)
        # Subtle dry-stone capping lip along front terrace crest
        mb.add_box((6.08, 0.30, 0.11), (0.0, -1.45, 0.08), mat="schist", uv_scale=0.50, bevel=0.015)
        # Stepped mini dry-stone risers between internal rows
        mb.add_box((6.00, 0.14, 0.26), (0.0, -0.47, 0.05), mat="schist", uv_scale=0.52)
        mb.add_box((6.00, 0.14, 0.26), (0.0, 0.45, 0.26), mat="schist", uv_scale=0.52)
        # Side skirt schist edging so parcels read cleanly from oblique aerial angles
        for sx in (-2.96, 2.96):
            mb.add_box((0.14, 2.98, 1.54), (sx, 0.0, -0.75), mat="schist", uv_scale=0.48)

        # 3) 3 lush contour-aligned vine trellis rows!
        row_specs = [
            # (y_center, ground_z, row_seed)
            (-0.92, -0.04, 101),
            (0.00,   0.12, 202),
            (0.92,   0.32, 303),
        ]
        post_xs = [-2.68, -0.90, 0.90, 2.68]
        for r_idx, (ry, gz, rseed) in enumerate(row_specs):
            rr = random.Random(rseed)
            # Weathered split chestnut posts + angled end-braces
            for p_i, px in enumerate(post_xs):
                lean_x = rr.uniform(-2.2, 2.2)
                lean_y = rr.uniform(-2.0, 2.0)
                ph = 1.56 + rr.uniform(-0.04, 0.05)
                mb.add_cyl(0.048, 0.039, ph, (px, ry, gz + ph * 0.5 - 0.18),
                           rot_deg=(lean_x, lean_y, 0.0), segs=6, mat="oak", uv_scale=1.1)
            # Tensioned horizontal fruiting & upper canopy trellis wires
            for wz_off in (0.48, 0.88, 1.24):
                mb.add_box((5.42, 0.022, 0.022), (0.0, ry, gz + wz_off), mat="wire", uv_scale=1.0)
            # 5 gnarled grapevine trunks + rich layered manifold foliage canopies + grape bunches!
            for vx in (-2.22, -1.14, -0.02, 1.12, 2.20):
                # Twisted trunk rising from soil mound
                mb.add_cyl(0.055, 0.036, 0.62, (vx, ry + rr.uniform(-0.03, 0.03), gz + 0.25),
                           rot_deg=(rr.uniform(-9, 9), rr.uniform(-12, 12), rr.uniform(0, 180)),
                           segs=5, mat="bark", uv_scale=1.2)
                # Horizontal cordon arms along wire
                mb.add_box((0.92, 0.055, 0.052), (vx, ry, gz + 0.52),
                           rot_deg=(rr.uniform(-3, 3), rr.uniform(-4, 4), rr.uniform(-4, 4)),
                           mat="bark", uv_scale=1.2)
                # Lush multi-blob grapevine canopy (slightly varied width & height for natural silhouette!)
                for b_i in range(2):
                    bx = vx + (b_i - 0.5) * 0.44 + rr.uniform(-0.06, 0.06)
                    by = ry + rr.uniform(-0.08, 0.08)
                    bz = gz + 0.88 + rr.uniform(-0.08, 0.18)
                    mb.add_leaf_cluster(
                        (bx, by, bz),
                        rx=rr.uniform(0.32, 0.44),
                        ry=rr.uniform(0.24, 0.34),
                        rz=rr.uniform(0.26, 0.38),
                        rot_deg=(rr.uniform(-12, 12), rr.uniform(-14, 14), rr.uniform(0, 180)),
                        mat="vine_leaf",
                        seed=rseed * 31 + b_i * 7 + int((vx + 3) * 10),
                    )
                # Crisp grape bunch peeking beneath the canopy (alternate Pinot/Chasselas rows!)
                g_mat = "grape_gold" if r_idx == 1 else "grape_red"
                mb.add_cyl(0.015, 0.068, 0.18, (vx + rr.uniform(-0.18, 0.18), ry - 0.14, gz + 0.58),
                           rot_deg=(10.0, rr.uniform(-8, 8), 0.0), segs=5, mat=g_mat, uv_scale=1.0)

        mb.finalize_and_export(out_path)

    def build_tourbillon_well(mats, out_path: pathlib.Path):
        """Medieval Valais stone castle well & pitched lauze-slate timber windlass canopy (-1.2 m skirt)."""
        mb = MeshBuilder("tourbillon_courtyard_well", mats)

        # 1) Octagonal dressed limestone plinth pad (top +0.08 m, buried skirt -1.20 m!)
        oct_pts = [(1.58 * math.cos(math.pi / 8 + i * math.pi / 4),
                    1.58 * math.sin(math.pi / 8 + i * math.pi / 4)) for i in range(8)]
        mb.add_poly_prism(oct_pts, -1.20, 0.08, mat="cobble", mat_side="schist", uv_scale=0.52)

        # 2) Hollow coursed ashlar well curb ring + chamfered coping lip + recessed water shaft
        mb.add_hollow_ring(0.70, 1.06, -0.05, 0.88, segs=12, mat="limestone", mat_top="limestone", uv_scale=0.60)
        mb.add_hollow_ring(0.66, 1.13, 0.86, 0.99, segs=12, mat="limestone", mat_top="limestone", uv_scale=0.60)
        # Dark recessed water surface inside curb
        mb.add_cyl(0.68, 0.68, 0.06, (0.0, 0.0, 0.34), segs=12, mat="well_water")

        # 3) Heavy mortised oak canopy posts + stone shoe blocks + diagonal knee braces
        for sx in (-1.02, 1.02):
            mb.add_box((0.22, 0.24, 0.36), (sx, 0.0, 0.98), mat="limestone", uv_scale=0.7, bevel=0.015)
            mb.add_box((0.16, 0.16, 2.08), (sx, 0.0, 2.00), mat="oak", uv_scale=0.7, bevel=0.01)
            # Knee brace outward/upward
            mb.add_box((0.12, 0.56, 0.11), (sx, 0.0, 2.52),
                       rot_deg=(0.0, 0.0, 0.0), mat="oak", uv_scale=0.8)
            dir_s = -1.0 if sx > 0 else 1.0
            mb.add_box((0.68, 0.10, 0.11), (sx + dir_s * 0.28, 0.0, 2.66),
                       rot_deg=(0.0, dir_s * 42.0, 0.0), mat="oak", uv_scale=0.8)
            # Forged iron collar strap around post base
            mb.add_box((0.19, 0.19, 0.07), (sx, 0.0, 1.24), mat="iron")

        # 4) Turned oak windlass drum + rope coils + iron crank + suspended wooden bucket!
        mb.add_cyl(0.11, 0.11, 1.88, (0.0, 0.0, 1.56), rot_deg=(0.0, 90.0, 0.0), segs=10, mat="oak")
        # Rope wrap coils centered on axle
        for rx in (-0.18, -0.10, -0.02, 0.06, 0.14):
            mb.add_cyl(0.135, 0.135, 0.055, (rx, 0.0, 1.56), rot_deg=(0.0, 90.0, 0.0), segs=10, mat="rope")
        # Crank handle on +X post
        mb.add_box((0.06, 0.05, 0.34), (1.16, 0.0, 1.70), mat="iron")
        mb.add_box((0.26, 0.05, 0.05), (1.28, 0.0, 1.85), mat="iron")
        # Vertical rope dropping to bucket
        mb.add_cyl(0.018, 0.018, 0.56, (0.0, 0.0, 1.22), segs=6, mat="rope")
        # Iron-hooped oak water bucket resting just above well opening!
        mb.add_cyl(0.15, 0.19, 0.32, (0.0, 0.0, 0.88), segs=10, mat="oak")
        mb.add_cyl(0.196, 0.196, 0.035, (0.0, 0.0, 0.96), segs=10, mat="iron")
        mb.add_cyl(0.165, 0.165, 0.035, (0.0, 0.0, 0.78), segs=10, mat="iron")
        mb.add_box((0.36, 0.03, 0.03), (0.0, 0.0, 1.09), mat="iron")

        # 5) Timber tie beam & steep pitched Valais lauze/slate gable roof!
        mb.add_box((2.46, 0.18, 0.16), (0.0, 0.0, 2.94), mat="oak", bevel=0.01)
        mb.add_box((2.64, 0.14, 0.14), (0.0, 0.0, 3.86), mat="oak")  # ridge beam
        for rx in (-1.04, -0.35, 0.35, 1.04):
            for side in (-1.0, 1.0):
                mb.add_box((0.10, 1.56, 0.10), (rx, side * 0.58, 3.36),
                           rot_deg=(-side * 37.0, 0.0, 0.0), mat="oak")
        # Closed pitched slate roof slabs + ridge cap
        for side in (-1.0, 1.0):
            mb.add_box((2.76, 1.66, 0.11), (0.0, side * 0.62, 3.44),
                       rot_deg=(-side * 37.0, 0.0, 0.0), mat="lauze", uv_scale=0.58, bevel=0.01)
        mb.add_box((2.82, 0.24, 0.13), (0.0, 0.0, 3.96), mat="limestone", bevel=0.02)

        mb.finalize_and_export(out_path)

    def build_ruin_archway(mats, out_path: pathlib.Path):
        """Weathered medieval Valais stone ruin archway with radial voussoirs & -1.2 m skirt."""
        mb = MeshBuilder("tourbillon_ruin_archway", mats)

        # 1) Battered mossy schist pier foundations dropping to -1.20 m!
        for sx in (-1.52, 1.52):
            mb.add_box((1.22, 1.38, 1.32), (sx, 0.0, -0.54), mat="schist", uv_scale=0.45, bevel=0.02)
            # Lower plinth threshold apron
            mb.add_box((1.06, 1.08, 0.26), (sx, 0.0, 0.20), mat="limestone", uv_scale=0.52, bevel=0.015)
            # Main stone pier body
            mb.add_box((0.92, 0.88, 2.08), (sx, 0.0, 1.34), mat="limestone", uv_scale=0.50, bevel=0.015)
            # Alternating projecting dressed quoins
            for q_i in range(4):
                qz = 0.56 + q_i * 0.48
                w_q = 1.02 if q_i % 2 == 0 else 0.90
                mb.add_box((w_q, 0.94, 0.26), (sx, 0.0, qz), mat="limestone", uv_scale=0.55)
            # Springing impost cornice block
            mb.add_box((1.08, 1.04, 0.20), (sx, 0.0, 2.38), mat="limestone", uv_scale=0.55, bevel=0.015)

        # Low cobble threshold stepping stone slab between piers (top +0.06 m, skirt -1.2 m)
        mb.add_box((2.16, 1.20, 1.26), (0.0, 0.0, -0.57), mat="cobble", uv_scale=0.52)

        # 2) Authentic radial Romanesque voussoir arch blocks (11 segments + proud keystone!)
        r_mid = 1.32
        z_spring = 2.48
        segs = 11
        for i in range(segs):
            a = math.pi * (i + 0.5) / segs
            is_key = (i == segs // 2)
            vx = r_mid * math.cos(a)
            vz = z_spring + r_mid * math.sin(a)
            deg_y = math.degrees(a - math.pi * 0.5)
            rad_h = 0.56 if is_key else 0.46
            depth_y = 0.98 if is_key else 0.90
            mb.add_box((0.40, depth_y, rad_h), (vx, 0.0, vz),
                       rot_deg=(0.0, deg_y, 0.0), mat="limestone", uv_scale=0.55, bevel=0.015)

        # 3) Authentic stepped ruined masonry spandrel shoulders (asymmetric medieval silhouette!)
        ruin_blocks = [
            (-1.62, 0.0, 2.98, 0.84, 0.82, 0.98, "schist"),
            (-1.58, 0.0, 3.68, 0.68, 0.76, 0.54, "schist"),
            (-1.14, 0.0, 3.46, 0.56, 0.76, 0.62, "limestone"),
            (1.62,  0.0, 2.92, 0.84, 0.82, 0.86, "schist"),
            (1.52,  0.0, 3.52, 0.62, 0.76, 0.42, "limestone"),
            (1.12,  0.0, 3.38, 0.52, 0.74, 0.52, "schist"),
            (-0.62, 0.0, 3.92, 0.58, 0.74, 0.36, "schist"),
        ]
        for bx, by, bz, sx, sy, sz, m in ruin_blocks:
            mb.add_box((sx, sy, sz), (bx, by, bz), mat=m, uv_scale=0.52, bevel=0.015)

        mb.finalize_and_export(out_path)

    def build_bench_rack(mats, out_path: pathlib.Path):
        """Weathered oak courtyard bench + medieval halberd/spear weapon rack & Valais shield (-1.2 m skirt)."""
        mb = MeshBuilder("tourbillon_courtyard_bench_rack", mats)

        # 1) Grounded cobble pad strip (top +0.06 m, skirt -1.20 m!)
        mb.add_box((3.48, 1.66, 1.26), (0.0, 0.0, -0.57), mat="cobble", uv_scale=0.55, bevel=0.02)
        mb.add_box((3.54, 1.72, 0.14), (0.0, 0.0, -0.02), mat="schist", uv_scale=0.52)

        # 2) Heavy medieval oak courtyard bench (left side X=-0.58)
        bx = -0.58
        for lx in (bx - 0.82, bx + 0.82):
            mb.add_box((0.18, 0.48, 0.42), (lx, -0.06, 0.27), mat="limestone", uv_scale=0.7, bevel=0.015)
        mb.add_box((2.06, 0.46, 0.09), (bx, -0.06, 0.51), mat="oak", uv_scale=0.65, bevel=0.012)
        mb.add_box((1.58, 0.10, 0.10), (bx, -0.06, 0.28), mat="oak", uv_scale=0.8)
        # Iron corner brackets/bolts
        for lx in (bx - 0.82, bx + 0.82):
            mb.add_box((0.06, 0.36, 0.03), (lx, -0.06, 0.56), mat="iron")

        # 3) Timber A-frame medieval weapon rack (right side X=+1.06)
        rx = 1.06
        for dx in (-0.48, 0.48):
            mb.add_box((0.10, 0.58, 0.10), (rx + dx, 0.10, 0.11), mat="oak")
            mb.add_box((0.09, 0.09, 1.26), (rx + dx, 0.20, 0.72), rot_deg=(-8.0, 0.0, 0.0), mat="oak")
            mb.add_box((0.08, 0.08, 1.24), (rx + dx, -0.02, 0.72), rot_deg=(12.0, 0.0, 0.0), mat="oak")
        # Crossbars holding weapons
        mb.add_box((1.12, 0.07, 0.08), (rx, 0.16, 0.44), mat="oak")
        mb.add_box((1.12, 0.07, 0.08), (rx, 0.10, 1.08), mat="oak")
        # 4 upright spears & halberds
        for i, sx_off in enumerate((-0.34, -0.11, 0.12, 0.35)):
            wx = rx + sx_off
            mb.add_cyl(0.022, 0.018, 2.08, (wx, 0.05, 1.12), rot_deg=(-4.0, 0.0, 0.0), segs=6, mat="oak")
            if i % 2 == 0:
                # Halberd axe blade + spike
                mb.add_box((0.18, 0.025, 0.22), (wx + 0.08, 0.00, 2.00), mat="iron")
                mb.add_box((0.04, 0.025, 0.34), (wx, 0.00, 2.26), mat="iron")
            else:
                # Leaf spearhead
                mb.add_cyl(0.045, 0.006, 0.30, (wx, -0.01, 2.22), segs=4, mat="iron")

        # 4) Leaning painted Valais red-and-white heater shield resting beside the rack (seamlessly joined!)
        shx, shy, shz = rx + 0.56, -0.18, 0.48
        sh_yaw = math.radians(-20.0)
        sh_rx, sh_ry = math.cos(sh_yaw), math.sin(sh_yaw)
        sh_nx, sh_ny = -math.sin(sh_yaw), math.cos(sh_yaw)
        mb.add_box((0.25, 0.052, 0.66), (shx - sh_rx * 0.125, shy - sh_ry * 0.125, shz),
                   rot_deg=(12.0, 0.0, -20.0), mat="valais_white", bevel=0.005)
        mb.add_box((0.25, 0.052, 0.66), (shx + sh_rx * 0.125, shy + sh_ry * 0.125, shz),
                   rot_deg=(12.0, 0.0, -20.0), mat="valais_red", bevel=0.005)
        # Iron backing frame & center boss
        mb.add_box((0.53, 0.036, 0.69), (shx + sh_nx * 0.02, shy + sh_ny * 0.02, shz),
                   rot_deg=(12.0, 0.0, -20.0), mat="iron")
        mb.add_cyl(0.085, 0.052, 0.06, (shx - sh_nx * 0.025, shy - sh_ny * 0.025, shz + 0.05),
                   rot_deg=(78.0, 0.0, -20.0), segs=8, mat="iron")

        mb.finalize_and_export(out_path)

    def build_banner_flagstaff(mats, out_path: pathlib.Path):
        """Medieval Valais courtyard flagstaff with rippling 13-star red/white banner (-1.2 m skirt)."""
        mb = MeshBuilder("tourbillon_banner_flagstaff", mats)

        # 1) Stepped limestone socket plinth (top +0.08 m, buried skirt -1.20 m!)
        mb.add_box((1.18, 1.18, 1.28), (0.0, 0.0, -0.56), mat="schist", uv_scale=0.55, bevel=0.02)
        mb.add_box((0.76, 0.76, 0.34), (0.0, 0.0, 0.25), mat="limestone", uv_scale=0.60, bevel=0.02)
        mb.add_cyl(0.24, 0.16, 0.24, (0.0, 0.0, 0.52), segs=8, mat="iron")

        # 2) Tapered larch flagstaff mast (6.4 m tall) + iron rings + forged spear finial + crossbar!
        mb.add_cyl(0.085, 0.048, 6.20, (0.0, 0.0, 3.52), segs=8, mat="oak", uv_scale=0.6)
        for rz in (1.45, 3.10, 4.90, 6.18):
            mb.add_cyl(0.092 - (rz * 0.006), 0.092 - (rz * 0.006), 0.07, (0.0, 0.0, rz), segs=8, mat="iron")
        # Spear finial
        mb.add_cyl(0.07, 0.008, 0.38, (0.0, 0.0, 6.76), segs=6, mat="iron")
        # Crossbar boom hanging vertical medieval gonfanon banner
        mb.add_cyl(0.032, 0.028, 1.48, (0.74, 0.0, 6.12), rot_deg=(0.0, 90.0, 0.0), segs=6, mat="iron")

        # 3) Rippling closed thin Valais 13-star banner with explicit non-mirrored front/back UVs!
        n_seg = 6
        x0, x1 = 0.14, 1.40
        z_top, z_bot = 6.08, 3.22
        thick = 0.038
        for k in range(n_seg):
            t0, t1 = k / n_seg, (k + 1) / n_seg
            zz0 = z_top - (z_top - z_bot) * t0
            zz1 = z_top - (z_top - z_bot) * t1
            wy0 = 0.14 * math.sin(t0 * math.pi * 1.55)
            wy1 = 0.14 * math.sin(t1 * math.pi * 1.55)
            # v = 1 at top (z_top), 0 at bottom (z_bot) in Blender UV
            v0, v1 = 1.0 - t0, 1.0 - t1
            ht = thick * 0.5
            # Front (-Y facing downhill/south): left-to-right u=0..1!
            mb.add_quad_uv(
                (x0, wy1 - ht, zz1), (x1, wy1 - ht, zz1), (x1, wy0 - ht, zz0), (x0, wy0 - ht, zz0),
                ((0.0, v1), (1.0, v1), (1.0, v0), (0.0, v0)),
                mat="valais_banner",
            )
            # Back (+Y facing uphill/north): left-to-right u=0..1 when viewed from +Y (NOT mirrored!)
            mb.add_quad_uv(
                (x1, wy1 + ht, zz1), (x0, wy1 + ht, zz1), (x0, wy0 + ht, zz0), (x1, wy0 + ht, zz0),
                ((0.0, v1), (1.0, v1), (1.0, v0), (0.0, v0)),
                mat="valais_banner",
            )
            # Closed cloth edges (left, right, top/bottom) so doubleSided=false never leaks!
            mb.add_quad_uv(
                (x0, wy1 + ht, zz1), (x0, wy1 - ht, zz1), (x0, wy0 - ht, zz0), (x0, wy0 + ht, zz0),
                ((0.0, v1), (0.02, v1), (0.02, v0), (0.0, v0)),
                mat="valais_white",
            )
            mb.add_quad_uv(
                (x1, wy1 - ht, zz1), (x1, wy1 + ht, zz1), (x1, wy0 + ht, zz0), (x1, wy0 - ht, zz0),
                ((0.98, v1), (1.0, v1), (1.0, v0), (0.98, v0)),
                mat="valais_red",
            )
        # Cap top and bottom edges of banner slab
        wy_e = 0.14 * math.sin(math.pi * 1.55)
        mb.add_quad_uv(
            (x0, -thick * 0.5, z_top), (x1, -thick * 0.5, z_top), (x1, thick * 0.5, z_top), (x0, thick * 0.5, z_top),
            ((0, 0), (1, 0), (1, 0.05), (0, 0.05)), mat="valais_white",
        )
        mb.add_quad_uv(
            (x1, wy_e - thick * 0.5, z_bot), (x0, wy_e - thick * 0.5, z_bot),
            (x0, wy_e + thick * 0.5, z_bot), (x1, wy_e + thick * 0.5, z_bot),
            ((0, 0), (1, 0), (1, 0.05), (0, 0.05)), mat="valais_red",
        )

        # Keep explicit banner UVs & winding!
        mb.finalize_and_export(out_path, recalc_normals=False)

    def build_cobble_pad(mats, out_path: pathlib.Path):
        """Chamfered medieval Valais cobblestone courtyard paving island (top +0.10 m, skirt -1.20 m)."""
        mb = MeshBuilder("tourbillon_cobble_courtyard_pad", mats)

        # Irregular organic chamfered 12-gon island (7.1 x 5.3 m) so it blends naturally into Tourbillon court
        pts_outer = []
        pts_inner = []
        hx, hy = 3.55, 2.65
        for i in range(12):
            a = 2.0 * math.pi * i / 12.0
            # Soft squircle-octagon contour
            rx = math.copysign(abs(math.cos(a)) ** 0.72, math.cos(a))
            ry = math.copysign(abs(math.sin(a)) ** 0.72, math.sin(a))
            pts_outer.append((rx * hx, ry * hy))
            pts_inner.append((rx * (hx - 0.24), ry * (hy - 0.24)))

        # Buried dry-stone kerb skirt (-1.20 m..+0.08 m)
        mb.add_poly_prism(pts_outer, -1.20, 0.08, mat="schist", mat_side="schist", uv_scale=0.45)
        # Raised worn porphyry/limestone cobblestone paving deck (+0.07..+0.10 m!)
        mb.add_poly_prism(pts_inner, 0.02, 0.10, mat="cobble", mat_side="limestone", uv_scale=0.46)

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Build all 6 GLBs & enforce hard <= 1.4 MiB budget + GLB contract audit
    # -----------------------------------------------------------------------
    with tempfile.TemporaryDirectory(prefix="w8_tourb_tex_") as td:
        tex = generate_textures(pathlib.Path(td))
        mats = make_shared_mats(tex)
        build_vine_parcel_3x6m(mats, out_dir / "clavau_vine_parcel_3x6m.glb")
        build_tourbillon_well(mats, out_dir / "tourbillon_courtyard_well.glb")
        build_ruin_archway(mats, out_dir / "tourbillon_ruin_archway.glb")
        build_bench_rack(mats, out_dir / "tourbillon_courtyard_bench_rack.glb")
        build_banner_flagstaff(mats, out_dir / "tourbillon_banner_flagstaff.glb")
        build_cobble_pad(mats, out_dir / "tourbillon_cobble_courtyard_pad.glb")

    total_bytes = 0
    print(f"[W8 BUILD] Exported {len(PROP_NAMES)} GLBs:")
    for n in PROP_NAMES:
        st = audit_glb(out_dir / f"{n}.glb")
        total_bytes += st["bytes"]
        print(f"  - {n}.glb: {st['bytes']:,} B ({st['bytes']/1024:.1f} KiB) | tris={st['tris']} mats={st['materials']} imgs={st['images']} {st['mimes']}")
    print(f"  TOTAL: {total_bytes:,} bytes ({total_bytes/(1024*1024):.3f} MiB) / budget 1.400 MiB ({MAX_TOTAL_GLB_BYTES:,} B)")
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.4 MiB ceiling!")

    if preview_dir is not None:
        _render_previews(out_dir, preview_dir)


def _render_previews(out_dir: pathlib.Path, preview_dir: pathlib.Path) -> None:
    import bpy
    import numpy as np
    from mathutils import Vector

    def setup_lighting(scene, sun_energy: float = 4.2, sky_col=(0.50, 0.66, 0.88, 1.0)):
        scene.render.engine = "BLENDER_EEVEE"
        scene.eevee.taa_render_samples = 24
        scene.view_settings.view_transform = "AgX"
        scene.view_settings.exposure = -0.10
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
        sun_obj.rotation_euler = (math.radians(46), math.radians(12), math.radians(-38))
        scene.collection.objects.link(sun_obj)
        fill = bpy.data.lights.new("SkyFill", type="AREA")
        fill.energy = 75.0
        fill.color = (0.72, 0.83, 1.0)
        fill.size = 10.0
        fill_obj = bpy.data.objects.new("SkyFill", fill)
        fill_obj.location = (-6.0, 6.0, 6.0)
        fill_obj.rotation_euler = (math.radians(52), 0.0, math.radians(-140))
        scene.collection.objects.link(fill_obj)

    def aim_camera(cam_obj, loc: Vector, target: Vector, lens: float = 36.0):
        cam_obj.location = loc
        cam_obj.rotation_euler = (target - loc).normalized().to_track_quat("-Z", "Y").to_euler()
        cam_obj.data.lens = lens

    def place_glb(scene, name: str, x: float, y: float, z: float, yaw_deg: float = 0.0):
        before = set(scene.objects)
        bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{name}.glb"))
        for o in (o for o in scene.objects if o not in before and o.parent is None):
            o.location = (x, y, z)
            o.rotation_euler = (0.0, 0.0, math.radians(yaw_deg))

    # 1) 3x2 Studio Contact Sheet (1920x960)
    cell_specs = [
        ("clavau_vine_parcel_3x6m",         Vector((4.8, -6.2, 3.3)),  Vector((0.0, 0.0, 0.6)), 36.0),
        ("tourbillon_courtyard_well",       Vector((3.6, -4.4, 2.8)),  Vector((0.0, 0.0, 1.55)), 38.0),
        ("tourbillon_ruin_archway",         Vector((3.6, -5.8, 2.6)),  Vector((0.0, 0.0, 1.85)), 36.0),
        ("tourbillon_courtyard_bench_rack", Vector((2.6, -4.2, 2.2)),  Vector((0.2, 0.0, 0.85)), 38.0),
        ("tourbillon_banner_flagstaff",     Vector((3.2, -7.8, 4.4)),  Vector((0.55, 0.0, 3.55)), 38.0),
        ("tourbillon_cobble_courtyard_pad", Vector((4.8, -6.8, 4.8)),  Vector((0.0, 0.0, 0.05)), 36.0),
    ]
    cw, ch = 640, 480
    sheet = np.zeros((ch * 2, cw * 3, 4), dtype=np.uint8)
    with tempfile.TemporaryDirectory(prefix="w8_cells_") as td:
        for idx, (pname, cam_loc, cam_tgt, lens) in enumerate(cell_specs):
            bpy.ops.wm.read_factory_settings(use_empty=True)
            sc = bpy.context.scene
            setup_lighting(sc, sun_energy=4.0, sky_col=(0.56, 0.68, 0.82, 1.0))
            bpy.ops.import_scene.gltf(filepath=str(out_dir / f"{pname}.glb"))
            bpy.ops.mesh.primitive_plane_add(size=40.0, location=(0.0, 0.0, 0.0))
            g = bpy.context.active_object
            gmat = bpy.data.materials.new("Ground")
            gmat.use_nodes = True
            bsdf = gmat.node_tree.nodes.get("Principled BSDF")
            bsdf.inputs["Base Color"].default_value = (0.31, 0.28, 0.21, 1.0)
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
            cp = pathlib.Path(td) / f"{pname}.png"
            sc.render.filepath = str(cp)
            bpy.ops.render.render(write_still=True)

            img = bpy.data.images.load(str(cp), check_existing=False)
            px = np.array(img.pixels[:], dtype=np.float32).reshape(ch, cw, 4)
            px_u8 = np.clip(px[::-1] * 255.0 + 0.5, 0, 255).astype(np.uint8)
            bpy.data.images.remove(img)
            r, c = divmod(idx, 3)
            sheet[r * ch:(r + 1) * ch, c * cw:(c + 1) * cw] = px_u8

    sheet_path = preview_dir / "w8_contact_sheet.png"
    write_png_u8(sheet_path, sheet)
    print(f"[W8 PREVIEW] Wrote {sheet_path}")

    # 2) Steep Clavau Hillside Dense Vineyard Preview (24° south-facing slope!)
    bpy.ops.wm.read_factory_settings(use_empty=True)
    sc = bpy.context.scene
    setup_lighting(sc, sun_energy=4.8, sky_col=(0.40, 0.60, 0.92, 1.0))
    slope_tan = math.tan(math.radians(24.0))
    bpy.ops.mesh.primitive_grid_add(x_subdivisions=24, y_subdivisions=24, size=56.0, location=(0.0, 2.0, 0.0))
    terr = bpy.context.active_object
    for v in terr.data.vertices:
        v.co.z = 2.0 + v.co.y * slope_tan + math.sin(v.co.x * 0.18) * 0.18
    tmat = bpy.data.materials.new("ClavauSlope")
    tmat.use_nodes = True
    bsdf = tmat.node_tree.nodes.get("Principled BSDF")
    bsdf.inputs["Base Color"].default_value = (0.24, 0.28, 0.14, 1.0)
    bsdf.inputs["Roughness"].default_value = 0.96
    terr.data.materials.append(tmat)
    for row_i, ry in enumerate((-5.2, -1.6, 2.0, 5.6)):
        for col_i, rx in enumerate((-6.8, -0.4, 6.0)):
            rz = 2.0 + ry * slope_tan + math.sin(rx * 0.18) * 0.18
            place_glb(sc, "clavau_vine_parcel_3x6m", rx + (row_i % 2) * 0.8, ry, rz, yaw_deg=(row_i - 1.5) * 2.5)
    cam_data = bpy.data.cameras.new("HillCam")
    cam_obj = bpy.data.objects.new("HillCam", cam_data)
    sc.collection.objects.link(cam_obj)
    sc.camera = cam_obj
    aim_camera(cam_obj, Vector((14.0, -17.5, 9.6)), Vector((0.0, 0.5, 2.5)), lens=30.0)
    sc.render.resolution_x = 1280
    sc.render.resolution_y = 720
    sc.render.image_settings.file_format = "PNG"
    hp = preview_dir / "clavau_dense_hillside_preview.png"
    sc.render.filepath = str(hp)
    bpy.ops.render.render(write_still=True)
    print(f"[W8 PREVIEW] Wrote {hp}")

    # 3) Tourbillon Courtyard Ensemble Preview (diorama of all 5 courtyard pieces together!)
    bpy.ops.wm.read_factory_settings(use_empty=True)
    sc = bpy.context.scene
    setup_lighting(sc, sun_energy=4.6, sky_col=(0.44, 0.62, 0.88, 1.0))
    bpy.ops.mesh.primitive_plane_add(size=40.0, location=(0.0, 0.0, 0.0))
    g = bpy.context.active_object
    gmat = bpy.data.materials.new("CourtDirt")
    gmat.use_nodes = True
    bsdf = gmat.node_tree.nodes.get("Principled BSDF")
    bsdf.inputs["Base Color"].default_value = (0.39, 0.34, 0.25, 1.0)
    bsdf.inputs["Roughness"].default_value = 0.95
    g.data.materials.append(gmat)
    place_glb(sc, "tourbillon_cobble_courtyard_pad", 0.0, 0.0, 0.0, 8.0)
    place_glb(sc, "tourbillon_cobble_courtyard_pad", 4.8, 3.8, 0.0, -6.0)
    place_glb(sc, "tourbillon_courtyard_well", -1.4, -0.4, 0.06, 12.0)
    place_glb(sc, "tourbillon_ruin_archway", 0.2, 4.4, 0.0, -14.0)
    place_glb(sc, "tourbillon_courtyard_bench_rack", 3.6, -1.6, 0.0, 22.0)
    place_glb(sc, "tourbillon_banner_flagstaff", 4.6, 1.2, 0.0, 18.0)
    place_glb(sc, "tourbillon_banner_flagstaff", -3.8, 3.2, 0.0, 24.0)
    cam_data = bpy.data.cameras.new("CourtCam")
    cam_obj = bpy.data.objects.new("CourtCam", cam_data)
    sc.collection.objects.link(cam_obj)
    sc.camera = cam_obj
    aim_camera(cam_obj, Vector((8.2, -12.6, 7.2)), Vector((0.8, 1.2, 1.4)), lens=30.0)
    sc.render.resolution_x = 1280
    sc.render.resolution_y = 720
    sc.render.image_settings.file_format = "PNG"
    cp_out = preview_dir / "tourbillon_courtyard_preview.png"
    sc.render.filepath = str(cp_out)
    bpy.ops.render.render(write_still=True)
    print(f"[W8 PREVIEW] Wrote {cp_out}")


# ===========================================================================
# PART 2: DTM CONTOUR & COURTYARD PLACEMENT + HARD CONTRACT VALIDATION
# ===========================================================================

def _point_in_poly(x: float, z: float, poly: list[tuple[float, float]]) -> bool:
    inside = False
    n = len(poly)
    j = n - 1
    for i in range(n):
        xi, zi = poly[i]
        xj, zj = poly[j]
        if ((zi > z) != (zj > z)) and (x < (xj - xi) * (z - zi) / (zj - zi + 1e-12) + xi):
            inside = not inside
        j = i
    return inside


def _dist_to_seg(x: float, z: float, p0: tuple[float, float], p1: tuple[float, float]) -> float:
    vx, vz = p1[0] - p0[0], p1[1] - p0[1]
    l2 = vx * vx + vz * vz
    if l2 < 1e-9:
        return math.hypot(x - p0[0], z - p0[1])
    t = max(0.0, min(1.0, ((x - p0[0]) * vx + (z - p0[1]) * vz) / l2))
    return math.hypot(x - (p0[0] + t * vx), z - (p0[1] + t * vz))


def _place_in_venv(out_dir: pathlib.Path, preview_dir: pathlib.Path | None) -> None:
    import numpy as np
    import imagecodecs

    sys.path.insert(0, str(REPO_ROOT / "tools" / "maps" / "sion" / "kits"))
    import place_curated_props as pcp

    # 1) Audit every GLB file against budget, extensions, JPEG-only, doubleSided=false
    total_bytes = 0
    for n in PROP_NAMES:
        st = audit_glb(out_dir / f"{n}.glb")
        total_bytes += st["bytes"]
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.4 MiB budget!")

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
        return gx, gz, math.degrees(math.atan(math.hypot(gx, gz)))

    def footprint_skirt_margin(x: float, z: float, yaw_deg: float, asset: str, sc: float, y_off: float) -> tuple[float, float]:
        """Returns (worst_skirt_margin_m, max_corner_drop_m) across 9 footprint samples."""
        sp = PROP_SPECS[asset]
        hx, hz, skirt = sp["hx"] * sc, sp["hz"] * sc, sp["skirt"] * sc
        cy = sample_hm(x, z)
        yr = math.radians(yaw_deg)
        fx, fz = math.sin(yr), math.cos(yr)
        rx, rz = math.cos(yr), -math.sin(yr)
        worst_margin = 999.0
        max_drop = 0.0
        for sx in (-hx, 0.0, hx):
            for sz in (-hz, 0.0, hz):
                py = sample_hm(x + sx * rx + sz * fx, z + sx * rz + sz * fz)
                drop = max(0.0, cy - py)
                max_drop = max(max_drop, drop)
                skirt_bot = (cy + y_off) - skirt
                margin = py - skirt_bot
                worst_margin = min(worst_margin, margin)
        return worst_margin, max_drop

    # 3) Load surface mask (green vine terraces + alpha water channel!)
    smask = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface_mask.png"))
    mh, mw = smask.shape[:2]

    def is_green_vineyard(x: float, z: float) -> bool:
        mx = int(np.clip((x + 1536.0) / 3072.0 * mw, 0, mw - 1))
        mz = int(np.clip((z + 1536.0) / 3072.0 * mh, 0, mh - 1))
        r, g, b = int(smask[mz, mx, 0]), int(smask[mz, mx, 1]), int(smask[mz, mx, 2])
        a = int(smask[mz, mx, 3]) if smask.shape[2] >= 4 else 0
        return a == 0 and g >= 128 and r <= 135 and b <= 35

    def water_alpha(x: float, z: float) -> int:
        if smask.shape[2] < 4:
            return 0
        mx = int(np.clip((x + 1536.0) / 3072.0 * mw, 0, mw - 1))
        mz = int(np.clip((z + 1536.0) / 3072.0 * mh, 0, mh - 1))
        return int(smask[mz, mx, 3])

    # 4) Load buildings_cga.bin footprints
    braw = (SION_MAP_DIR / "buildings_cga.bin").read_bytes()
    _, _, bcnt, _ = struct.unpack_from("<4sIII", braw, 0)
    bbody = zlib.decompress(braw[64:])
    bldgs: list[tuple[int, float, float, float, float]] = []
    for i in range(bcnt):
        rec = struct.unpack_from("<HBBBBBBII3f3fffQIHH", bbody, i * 64)
        bid = int(rec[0])
        bmin, bmax = rec[9:12], rec[12:15]
        if bmax[0] >= 160 and bmin[0] <= 640 and bmax[2] >= -580 and bmin[2] <= -350:
            bldgs.append((bid, float(bmin[0]), float(bmax[0]), float(bmin[2]), float(bmax[2])))

    # 5) Load streets_sion.rstr
    rstr = pcp.RstrIndex(SION_MAP_DIR / "streets_sion.rstr")

    # 6) Load tracks_sion.rdtk & crossings_sion.json graded cuts
    rdtk_raw = (SION_MAP_DIR / "tracks_sion.rdtk").read_bytes()
    r_magic, r_ver, r_cnt, _, _, _ = struct.unpack_from("<4sIIffI", rdtk_raw, 0)
    if r_magic != b"RDTK" or r_ver != 1:
        raise RuntimeError(f"Unsupported tracks_sion.rdtk header: {r_magic} v{r_ver}")
    graded_tracks = [
        struct.unpack_from("<5f", rdtk_raw, 24 + i * 44)
        for i in range(r_cnt)
    ]
    graded_tracks = [t for t in graded_tracks if 110.0 <= t[0] <= 690.0 and -640.0 <= t[1] <= -300.0]

    crossings_doc = json.loads((SION_MAP_DIR / "crossings_sion.json").read_text(encoding="utf-8"))
    graded_ramps = [
        (float(r["x"]), float(r["z"]), float(r["yawRad"]), float(r["halfLen"]), float(r["halfWidth"]))
        for r in crossings_doc.get("ramps", [])
        if 110.0 <= float(r["x"]) <= 690.0 and -640.0 <= float(r["z"]) <= -300.0
    ]

    def _obb_dist(x: float, z: float, cx: float, cz: float, yaw: float, hl: float, hw: float) -> float:
        c, s = math.cos(yaw), math.sin(yaw)
        dx, dz = x - cx, z - cz
        return math.hypot(max(0.0, abs(dx * c + dz * s) - hl), max(0.0, abs(-dx * s + dz * c) - hw))

    def min_graded_cut_dist(x: float, z: float) -> float:
        d_trk = min((_obb_dist(x, z, cx, cz, yaw, hl, hw) for cx, cz, yaw, hl, hw in graded_tracks), default=999.0)
        d_rmp = min(
            (min(_obb_dist(x, z, cx, cz, yaw, hl, hw), _obb_dist(x, z, cx, cz, -yaw, hl, hw))
             for cx, cz, yaw, hl, hw in graded_ramps),
            default=999.0,
        )
        return min(d_trk, d_rmp)

    # 7) Load trees_sion.bin (RDTR v1)
    traw = (SION_MAP_DIR / "trees_sion.bin").read_bytes()
    _, _, tcnt, _ = struct.unpack_from("<4sIII", traw, 0)
    trees: list[tuple[float, float, float]] = []  # (x, z, crown_r)
    for i in range(tcnt):
        _tid, _tx, _tz, tx, _ty, tz, _yaw, _hm, cr = struct.unpack_from("<HBBffffff", traw, 16 + i * 30)
        if 160.0 <= tx <= 640.0 and -580.0 <= tz <= -350.0:
            trees.append((tx, tz, max(1.8, float(cr) * 0.55)))

    def min_tree_dist(x: float, z: float) -> float:
        return min((math.hypot(x - tx, z - tz) for tx, tz, _ in trees), default=999.0)

    # 8) Load ALL existing curated placements (props + landmarks!)
    existing_pts: list[tuple[float, float, str]] = []
    for p in sorted(KITS_DIR.rglob("placements.json")) + [KITS_DIR / "sion_curated_placements.json"]:
        if p.parent == out_dir or not p.exists():
            continue
        data = json.loads(p.read_text(encoding="utf-8"))
        items = data if isinstance(data, list) else data.get("placements", [])
        for it in items:
            if "x" in it and "z" in it:
                ex, ez = float(it["x"]), float(it["z"])
                if 150.0 <= ex <= 650.0 and -590.0 <= ez <= -340.0:
                    existing_pts.append((ex, ez, p.parent.name))

    def min_existing_dist(x: float, z: float) -> float:
        return min((math.hypot(x - ex, z - ez) for ex, ez, _ in existing_pts), default=999.0)

    def min_bldg_dist(x: float, z: float, skip_bids: set[int] | None = None) -> float:
        best = 999.0
        for bid, bx0, bx1, bz0, bz1 in bldgs:
            if skip_bids and bid in skip_bids:
                continue
            dx = max(0.0, bx0 - x, x - bx1)
            dz = max(0.0, bz0 - z, z - bz1)
            d = math.hypot(dx, dz)
            if d < best:
                best = d
        return best

    GRADED_CUT_PAD_M = 14.0
    EXISTING_PAD_M = 3.0

    # Tourbillon Castle solid obstacles (from build_tourbillon.py) so courtyard props stay 100% in open ground!
    tourb_polys = [
        [(271.2, -515.8), (275.2, -506.4), (280.8, -505.5), (284.4, -504.2), (287.5, -511.3), (281.9, -519.4)],  # bastion
        [(285.5, -505.0), (305.0, -493.5), (314.5, -491.5), (313.0, -496.5), (294.0, -507.0)],                    # SW deck y=174
        [(341.2, -486.8), (354.6, -486.2), (355.4, -496.5), (341.4, -497.0)],                                     # keep
        [(334.6, -488.8), (341.4, -488.6), (341.6, -497.2), (334.8, -497.4)],                                     # shoulder tower
        [(323.6, -509.0), (336.0, -509.0), (336.0, -518.6), (323.6, -518.6)],                                     # palace y=173.4
        [(313.7, -530.9), (324.2, -533.0), (326.8, -522.0), (315.4, -520.8)],                                     # north keep
    ]
    tourb_segs = [
        ((284.4, -504.2), (305.0, -492.3), 1.4),
        ((305.0, -492.3), (315.4, -490.0), 1.4),
        ((314.0, -487.5), (321.5, -487.5), 4.0),  # gatehouse footprint clearance
        ((320.2, -488.6), (328.4, -484.2), 1.5),
        ((328.4, -484.2), (336.5, -485.8), 1.5),
        ((336.5, -485.8), (341.8, -486.9), 1.5),
        ((323.2, -508.6), (335.8, -508.8), 1.3),
        ((323.2, -508.6), (323.3, -519.2), 1.3),
        ((336.0, -508.6), (336.0, -497.2), 1.2),
    ]
    cistern_xz = (330.8, -501.5)

    def tourb_courtyard_clear(x: float, z: float, r_pad: float) -> bool:
        # Must be inside main courtyard envelope
        if not (313.0 <= x <= 333.5 and -507.5 <= z <= -493.0):
            return False
        if math.hypot(x - cistern_xz[0], z - cistern_xz[1]) < (1.95 + r_pad):
            return False
        for poly in tourb_polys:
            if _point_in_poly(x, z, poly):
                return False
            for i in range(len(poly)):
                if _dist_to_seg(x, z, poly[i], poly[(i + 1) % len(poly)]) < r_pad * 0.65:
                    return False
        for p0, p1, half_t in tourb_segs:
            if _dist_to_seg(x, z, p0, p1) < (half_t + r_pad * 0.60):
                return False
        return True

    placed: list[dict[str, Any]] = []
    occupied_vine: list[tuple[float, float, float]] = []

    # -----------------------------------------------------------------------
    # A) Dense Lower Clavau Terraced Vineyard Trellis Rows (target: 70–82 rows!)
    # -----------------------------------------------------------------------
    rng = random.Random(202612218)

    def vine_candidate_ok(x: float, z: float, yaw_deg: float, sc: float) -> tuple[bool, float, float]:
        if not (184.0 <= x <= 616.0 and -556.0 <= z <= -373.0):
            return False, 0.0, 0.0
        # Keep clear of Tourbillon castle hilltop plateau
        if 268.0 <= x <= 362.0 and -538.0 <= z <= -480.0:
            return False, 0.0, 0.0
        if not is_green_vineyard(x, z):
            return False, 0.0, 0.0
        if min_graded_cut_dist(x, z) < GRADED_CUT_PAD_M:
            return False, 0.0, 0.0
        if min_existing_dist(x, z) < EXISTING_PAD_M + 1.2:
            return False, 0.0, 0.0
        if min_bldg_dist(x, z) < 5.5:
            return False, 0.0, 0.0
        if min_tree_dist(x, z) < 4.2:
            return False, 0.0, 0.0
        if rstr.sample(x, z) is not None:
            return False, 0.0, 0.0
        # Check footprint corners against surface mask, roads, graded cuts, trees, and skirt margin!
        yr = math.radians(yaw_deg)
        fx, fz = math.sin(yr), math.cos(yr)
        rx, rz = math.cos(yr), -math.sin(yr)
        hx, hz = 3.00 * sc, 1.50 * sc
        for sx in (-hx, 0.0, hx):
            for sz in (-hz, 0.0, hz):
                px, pz = x + sx * rx + sz * fx, z + sx * rz + sz * fz
                if water_alpha(px, pz) > 0:
                    return False, 0.0, 0.0
                if not is_green_vineyard(px, pz):
                    return False, 0.0, 0.0
                if rstr.sample(px, pz) is not None:
                    return False, 0.0, 0.0
                if min_graded_cut_dist(px, pz) < GRADED_CUT_PAD_M:
                    return False, 0.0, 0.0
                if min_bldg_dist(px, pz) < 4.2:
                    return False, 0.0, 0.0
                if min_tree_dist(px, pz) < 3.0:
                    return False, 0.0, 0.0
                if min_existing_dist(px, pz) < EXISTING_PAD_M:
                    return False, 0.0, 0.0
        # Check steepness & -1.5 m buried skirt margin (strictly > 0.25 m!)
        _gx, _gz, sl = sample_grad(x, z, eps=2.0)
        if not (6.0 <= sl <= 36.0):
            return False, 0.0, 0.0
        y_off = 0.02
        margin, _drop = footprint_skirt_margin(x, z, yaw_deg, "clavau_vine_parcel_3x6m", sc, y_off)
        if margin < 0.30:
            return False, 0.0, 0.0
        # Check spacing against already placed vine parcels (allow neat tight 6.4m along-contour / 4.2m row spacing!)
        for ox, oz, orad in occupied_vine:
            dx, dz = x - ox, z - oz
            dist = math.hypot(dx, dz)
            if dist < 4.4:
                return False, 0.0, 0.0
            # Along-contour overlap check using local axes
            along = abs(dx * rx + dz * rz)
            across = abs(dx * fx + dz * fz)
            if along < (hx + orad * 0.96) and across < (hz + 1.60):
                return False, 0.0, 0.0
        return True, y_off, margin

    # Multi-tier priority zones: first saturate the big bare lower Clavau terraces (Z in [-440, -370]),
    # then fill open sunny shoulders west, central, and east (Z in [-556, -440])!
    # Sweeping grid along contour lines produces rich parallel striped rows from aerial Hornet view!
    vine_bands = [
        ("clavau_lower_west",    (186, 330), (-436, -374), 6.8, 5.2, 26),
        ("clavau_lower_central", (330, 490), (-438, -374), 6.8, 5.2, 24),
        ("clavau_lower_east",    (490, 614), (-442, -374), 6.8, 5.2, 16),
        ("clavau_mid_west",      (188, 295), (-500, -440), 7.2, 5.4, 8),
        ("clavau_mid_east",      (395, 560), (-554, -446), 7.2, 5.4, 10),
    ]
    vine_placed = 0
    TARGET_VINES = 78
    for grp, (xmin, xmax), (zmin, zmax), x_step, z_step, cap in vine_bands:
        grp_cnt = 0
        z_cur = float(zmin + 2.5)
        row_parity = 0
        while z_cur <= zmax - 2.0 and grp_cnt < cap and vine_placed < TARGET_VINES:
            x_cur = float(xmin + 3.5 + (row_parity % 2) * 1.8)
            while x_cur <= xmax - 3.5 and grp_cnt < cap and vine_placed < TARGET_VINES:
                gx, gz, sl = sample_grad(x_cur, z_cur, eps=2.8)
                yaw = math.degrees(math.atan2(-gx, -gz))
                sc = round(rng.uniform(0.96, 1.04), 3)
                ok, y_off, margin = vine_candidate_ok(x_cur, z_cur, yaw, sc)
                if ok:
                    dem_y = sample_hm(x_cur, z_cur)
                    placed.append({
                        "kit": "props/tourbillon_clavau_dense",
                        "asset": "clavau_vine_parcel_3x6m",
                        "group": grp,
                        "x": round(x_cur, 3),
                        "z": round(z_cur, 3),
                        "yOffset": round(y_off, 3),
                        "yawDeg": round(yaw, 2),
                        "scale": sc,
                        "alignToSlope": False,
                        "cullDistM": 950.0,
                        "shadow": True,
                        "grounding": "terrain",
                        "demY": round(dem_y, 3),
                        "slopeDeg": round(sl, 1),
                        "skirtMarginM": round(margin, 3),
                    })
                    occupied_vine.append((x_cur, z_cur, 3.00 * sc))
                    grp_cnt += 1
                    vine_placed += 1
                    x_cur += x_step
                else:
                    x_cur += 3.4
            row_parity += 1
            z_cur += z_step

    # -----------------------------------------------------------------------
    # B) Château de Tourbillon Courtyard Craft Ensemble (8 high-craft props!)
    # -----------------------------------------------------------------------
    courtyard_candidates: list[tuple[str, float, float, float, float, float]] = [
        # (asset, x, z, yaw_deg, scale, yOffset)
        ("tourbillon_cobble_courtyard_pad",  322.2, -497.4,  10.0, 1.00, 0.00),
        ("tourbillon_cobble_courtyard_pad",  325.6, -502.6,  -6.0, 0.78, 0.00),
        ("tourbillon_courtyard_well",        320.2, -497.6,  15.0, 1.00, 0.05),
        ("tourbillon_ruin_archway",          320.4, -504.4,  -8.0, 1.00, 0.04),
        ("tourbillon_courtyard_bench_rack",  325.8, -496.2,  20.0, 1.00, 0.04),
        ("tourbillon_courtyard_bench_rack",  315.4, -499.6, -72.0, 1.00, 0.04),
        ("tourbillon_banner_flagstaff",      327.0, -497.6,  16.0, 1.00, 0.03),
        ("tourbillon_banner_flagstaff",      316.2, -503.4,  22.0, 1.00, 0.03),
    ]

    court_placed = 0
    for asset, cx, cz, yaw, sc, y_off in courtyard_candidates:
        sp = PROP_SPECS[asset]
        r_pad = max(sp["hx"], sp["hz"]) * sc
        # Gently nudge within +/- 2.0 m if needed to optimize skirt margin & wall clearance
        best = None
        for dx, dz in [(0, 0), (0.8, 0), (-0.8, 0), (0, 0.8), (0, -0.8), (1.2, 0.8), (-1.2, -0.8), (0.8, -1.2), (-0.8, 1.2), (1.6, 0), (0, -1.8), (2.2, -0.8)]:
            tx, tz = cx + dx, cz + dz
            if not tourb_courtyard_clear(tx, tz, r_pad if "pad" not in asset else 0.8):
                continue
            if min_existing_dist(tx, tz) < EXISTING_PAD_M:
                continue
            if min_bldg_dist(tx, tz, skip_bids=TOURBILLON_REPLACED_BIDS) < 3.0:
                continue
            if min_tree_dist(tx, tz) < 3.0:
                continue
            if rstr.sample(tx, tz) is not None:
                continue
            if min_graded_cut_dist(tx, tz) < GRADED_CUT_PAD_M:
                continue
            if water_alpha(tx, tz) > 0:
                continue
            margin, drop = footprint_skirt_margin(tx, tz, yaw, asset, sc, y_off)
            if margin < 0.28:
                continue
            # Prefer minimum slope / max skirt margin near target!
            score = margin - math.hypot(dx, dz) * 0.22
            if best is None or score > best[0]:
                best = (score, tx, tz, margin, drop)
        if best is None:
            print(f"[WARN] Could not place courtyard {asset} near ({cx:.1f}, {cz:.1f}) cleanly!")
            continue
        _, tx, tz, margin, _drop = best
        dem_y = sample_hm(tx, tz)
        _gx, _gz, sl = sample_grad(tx, tz, eps=1.8)
        placed.append({
            "kit": "props/tourbillon_clavau_dense",
            "asset": asset,
            "group": "tourbillon_courtyard",
            "x": round(tx, 3),
            "z": round(tz, 3),
            "yOffset": round(y_off, 3),
            "yawDeg": round(yaw, 2),
            "scale": round(sc, 3),
            "alignToSlope": False,
            "cullDistM": 720.0 if "pad" in asset else 880.0,
            "shadow": True,
            "grounding": "terrain",
            "demY": round(dem_y, 3),
            "slopeDeg": round(sl, 1),
            "skirtMarginM": round(margin, 3),
        })
        court_placed += 1

    # -----------------------------------------------------------------------
    # HARD CONTRACT VERIFICATION (MUST PASS 100% BEFORE WRITING MANIFEST!)
    # -----------------------------------------------------------------------
    min_yoff = min(p["yOffset"] for p in placed)
    max_yoff = max(p["yOffset"] for p in placed)
    worst_skirt = min(p["skirtMarginM"] for p in placed)
    min_gdist = min(min_graded_cut_dist(p["x"], p["z"]) for p in placed)
    min_edist = min(min_existing_dist(p["x"], p["z"]) for p in placed)
    min_tdist = min(min_tree_dist(p["x"], p["z"]) for p in placed)
    min_bdist_vine = min(
        (min_bldg_dist(p["x"], p["z"]) for p in placed if p["group"] != "tourbillon_courtyard"),
        default=999.0,
    )
    water_hits = sum(1 for p in placed if water_alpha(p["x"], p["z"]) > 0)
    road_hits = sum(1 for p in placed if rstr.sample(p["x"], p["z"]) is not None)

    assert -0.04 <= min_yoff and max_yoff <= 0.06, f"yOffset out of [-0.04,+0.06]: [{min_yoff}, {max_yoff}]"
    assert worst_skirt > 0.25, f"worst_skirt_margin {worst_skirt:.3f} <= 0.25 m!"
    assert min_gdist >= 14.0, f"graded cut clearance {min_gdist:.2f} < 14.0 m!"
    assert min_edist >= 3.0, f"existing prop clearance {min_edist:.2f} < 3.0 m!"
    assert min_bdist_vine >= 4.0, f"vine building clearance {min_bdist_vine:.2f} < 4.0 m!"
    assert water_hits == 0, f"water overlaps = {water_hits}"
    assert road_hits == 0, f"road overlaps = {road_hits}"
    assert 65 <= vine_placed <= 85, f"Expected 65..85 vine parcels, got {vine_placed}"
    assert court_placed >= 6, f"Expected >= 6 courtyard props, got {court_placed}"

    counts = Counter(p["asset"] for p in placed)
    manifest = {
        "version": 1,
        "zone": "tourbillon_clavau_dense",
        "bounds": {"wx": [180, 620], "wz": [-560, -370]},
        "notes": "Wave 8-A: Dense contour-aligned Lower Clavau terraced vineyard parcels (-1.5 m skirts) + Château de Tourbillon medieval courtyard craft (-1.2 m skirts). Zero C# edits; auto-loaded by SionCuratedPropsRenderer.",
        "total_bytes": total_bytes,
        "count": len(placed),
        "vine_parcel_count": vine_placed,
        "courtyard_prop_count": court_placed,
        "min_graded_cut_dist_m": round(min_gdist, 2),
        "min_existing_prop_dist_m": round(min_edist, 2),
        "min_tree_dist_m": round(min_tdist, 2),
        "min_vine_bldg_dist_m": round(min_bdist_vine, 2),
        "worst_skirt_margin_m": round(worst_skirt, 3),
        "y_offset_range": [min_yoff, max_yoff],
        "counts_by_asset": dict(counts),
        "placements": placed,
    }
    manifest_path = out_dir / "placements.json"
    manifest_path.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    print(f"[W8 PLACE] Wrote {len(placed)} placements to {manifest_path}")
    for k, v in sorted(counts.items()):
        print(f"  - {k}: {v}")
    print(f"  Vine parcels: {vine_placed} | Courtyard props: {court_placed}")
    print(f"  yOffset range: [{min_yoff:+.3f}, {max_yoff:+.3f}] m (contract [-0.04, +0.06])")
    print(f"  worst_skirt_margin: {worst_skirt:.3f} m (contract > 0.250 m)")
    print(f"  min_graded_cut_dist: {min_gdist:.2f} m (contract >= 14.0 m)")
    print(f"  min_existing_prop_dist: {min_edist:.2f} m (contract >= 3.0 m)")
    print(f"  min_tree_dist: {min_tdist:.2f} m | min_vine_bldg_dist: {min_bdist_vine:.2f} m")
    print(f"  water_hits={water_hits} | road_hits={road_hits}")
    print(f"  Total GLB footprint: {total_bytes:,} bytes ({total_bytes/(1024*1024):.3f} MiB)")

    if preview_dir is not None:
        preview_dir.mkdir(parents=True, exist_ok=True)
        srgb = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface.png"))
        sh, sw = srgb.shape[:2]
        x0, x1, z0, z1 = 180, 620, -560, -370
        px0, pz0 = int((x0 + 1536) / 3072 * sw), int((z0 + 1536) / 3072 * sh)
        px1, pz1 = int((x1 + 1536) / 3072 * sw), int((z1 + 1536) / 3072 * sh)
        img = np.repeat(np.repeat(srgb[pz0:pz1, px0:px1, :3].copy(), 2, axis=0), 2, axis=1)
        ch, cw = img.shape[:2]

        def w2p(x: float, z: float) -> tuple[int, int]:
            return int((x - x0) / (x1 - x0) * cw), int((z - z0) / (z1 - z0) * ch)

        def dot(x: float, z: float, col, rad: int = 3):
            cx, cz = w2p(x, z)
            for dy in range(-rad, rad + 1):
                for dx in range(-rad, rad + 1):
                    if dx * dx + dy * dy <= rad * rad and 0 <= cx + dx < cw and 0 <= cz + dy < ch:
                        img[cz + dy, cx + dx] = col

        for bid, bx0, bx1, bz0, bz1 in bldgs:
            ax0, az0 = w2p(bx0, bz0)
            ax1, az1 = w2p(bx1, bz1)
            ax0, ax1 = max(0, ax0), min(cw, ax1)
            az0, az1 = max(0, az0), min(ch, az1)
            if ax1 > ax0 and az1 > az0:
                img[az0:az1, ax0:ax1] = (img[az0:az1, ax0:ax1] * 0.45 + np.array([210, 45, 45]) * 0.55).astype(np.uint8)
        for ex, ez, kit in existing_pts:
            if x0 <= ex <= x1 and z0 <= ez <= z1:
                dot(ex, ez, (255, 220, 45) if "clavau" in kit else (255, 110, 255), 3)
        for p in placed:
            if p["asset"] == "clavau_vine_parcel_3x6m":
                dot(p["x"], p["z"], (55, 245, 180), 4)
            else:
                dot(p["x"], p["z"], (255, 120, 30), 4)

        map_out = preview_dir / "w8_placements_audit_map.png"
        write_png_u8(map_out, img)
        print(f"[W8 PLACE] Wrote placement audit map {map_out}")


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
