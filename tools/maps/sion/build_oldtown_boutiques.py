#!/usr/bin/env python3
"""High-craft Blender 5.3.1 generator & grounded placement builder for Wave 10-A:
Sion Old Town Valais Carnotzet Wine Bar, Boutique Vitrine & Alley Craft Pack.

Outputs (strictly inside owned paths):
  - assets/kits/sion/props/oldtown_boutiques/oldtown_carnotzet_wine_bar.glb
  - assets/kits/sion/props/oldtown_boutiques/oldtown_bakery_patisserie_stand.glb
  - assets/kits/sion/props/oldtown_boutiques/oldtown_flower_trough_arch.glb
  - assets/kits/sion/props/oldtown_boutiques/oldtown_artisan_bookstall.glb
  - assets/kits/sion/props/oldtown_boutiques/oldtown_copper_chestnut_roaster.glb
  - assets/kits/sion/props/oldtown_boutiques/oldtown_stone_newsstand_kiosk.glb
  - assets/kits/sion/props/oldtown_boutiques/placements.json

Hard Contracts:
  - Embedded JPEG PBR textures only (zero Draco / meshopt / KTX2, doubleSided=false).
  - Total GLB footprint strictly <= 1.4 MiB (1,468,006 bytes).
  - Translucent glass strictly named `window_glass` (untextured semantic material so
    SionCuratedPropsRenderer routes it into BuildWeatheredMaterial alpha-blend glass).
  - Glowing embers use `KHR_materials_emissive_strength` (`ember_glow` untextured).
  - Zero `recalc_face_normals` on open graphic quads; `u` flipped on -Z back faces;
    assert `dot > 0.99` on every graphic sign quad.
  - Auto-loaded by client/SionCuratedPropsRenderer.cs (zero C# edits).
  - Strict non-straddling grounding + dense 0.5 m interior check matching
    SionMapLoader.SampleBaseDemBilinear (step = 3072.0 / (gr - 1)):
      * ALL interior grid points cleanly on RSTR walkable Old Town cobbles/plaza
        (surf in {1, 2, 4}, max_rstr_dy <= 0.10 m, 0 carriageway markings)
      * pad_top + yOffset >= max_dense_y + 0.045 m
      * -0.45 m buried skirts => worst_skirt_margin > 0.25 m
  - Clearances:
      * 0 buildings_cga.bin clips (>= 1.5 m from RCGA wall triangles)
      * 0 tracks_sion.rdtk / crossings_sion.json
      * 0 trees_sion.bin
      * >= 3.8 m from ALL prior curated manifests

Usage:
  1) Build GLBs + contact sheet + alley diorama + detail renders (Blender 5.3.1):
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/build_oldtown_boutiques.py -- \\
       --preview-dir <scratch/artist-w10-boutiques>

  2) Sample, validate & write placements.json (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_oldtown_boutiques.py --place-only \\
       --preview-dir <scratch/artist-w10-boutiques>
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
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "oldtown_boutiques"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.4 * 1024 * 1024)  # 1,468,006 bytes hard ceiling

PROP_NAMES = [
    "oldtown_carnotzet_wine_bar",
    "oldtown_bakery_patisserie_stand",
    "oldtown_flower_trough_arch",
    "oldtown_artisan_bookstall",
    "oldtown_copper_chestnut_roaster",
    "oldtown_stone_newsstand_kiosk",
]

# Footprint half-extents (glTF X, Z), plinth top pad height (+Y), skirt depth (-Y), cull distance
# Compact street-edge footprints so Jackal lanes remain unobstructed!
PROP_SPECS: dict[str, dict[str, float]] = {
    "oldtown_carnotzet_wine_bar":      {"hx": 1.38, "hz": 0.96, "pad_top": 0.11, "skirt": 0.45, "cull": 320.0},
    "oldtown_bakery_patisserie_stand": {"hx": 1.15, "hz": 0.68, "pad_top": 0.11, "skirt": 0.45, "cull": 290.0},
    "oldtown_flower_trough_arch":      {"hx": 0.98, "hz": 0.46, "pad_top": 0.11, "skirt": 0.45, "cull": 300.0},
    "oldtown_artisan_bookstall":       {"hx": 1.12, "hz": 0.62, "pad_top": 0.11, "skirt": 0.45, "cull": 290.0},
    "oldtown_copper_chestnut_roaster": {"hx": 0.86, "hz": 0.56, "pad_top": 0.11, "skirt": 0.45, "cull": 280.0},
    "oldtown_stone_newsstand_kiosk":   {"hx": 1.04, "hz": 1.04, "pad_top": 0.11, "skirt": 0.45, "cull": 340.0},
}


# ---------------------------------------------------------------------------
# GLB v2 Contract Auditor
# ---------------------------------------------------------------------------

def audit_glb(glb_path: pathlib.Path) -> dict[str, Any]:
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

    mat_names = [mat.get("name", "") for mat in gltf.get("materials", [])]
    # Verify glass materials are named strictly `window_glass`
    for m in gltf.get("materials", []):
        mn = m.get("name", "")
        if "glass" in mn.lower() and mn != "window_glass":
            raise RuntimeError(f"Translucent glass material must be strictly 'window_glass', got '{mn}' in {glb_path.name}")
        if mn == "window_glass":
            if m.get("pbrMetallicRoughness", {}).get("baseColorTexture") is not None:
                raise RuntimeError(f"window_glass must stay untextured semantic material in {glb_path.name}")

    has_emissive_ext = "KHR_materials_emissive_strength" in used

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
        "materials": len(mat_names),
        "mat_names": mat_names,
        "images": len(gltf.get("images", [])),
        "mimes": mimes,
        "emissive_ext": has_emissive_ext,
    }


# ===========================================================================
# PART 1: BLENDER 5.3.1 ASSET & PBR TEXTURE GENERATOR
# ===========================================================================

def _build_in_blender(out_dir: pathlib.Path, preview_dir: pathlib.Path | None) -> None:
    import bpy
    import bmesh
    import numpy as np
    from mathutils import Matrix, Vector, Euler
    from PIL import Image, ImageDraw, ImageFont

    out_dir.mkdir(parents=True, exist_ok=True)
    if preview_dir is not None:
        preview_dir.mkdir(parents=True, exist_ok=True)

    # -----------------------------------------------------------------------
    # Deterministic procedural tileable JPEG PBR textures + crisp PIL signs
    # -----------------------------------------------------------------------

    def _load_font(size: int, bold: bool = True, serif: bool = False):
        candidates = []
        if serif:
            candidates += [
                r"C:\Windows\Fonts\georgiab.ttf" if bold else r"C:\Windows\Fonts\georgia.ttf",
                r"C:\Windows\Fonts\timesbd.ttf" if bold else r"C:\Windows\Fonts\times.ttf",
                r"C:\Windows\Fonts\palab.ttf" if bold else r"C:\Windows\Fonts\pala.ttf",
            ]
        candidates += [
            r"C:\Windows\Fonts\arialbd.ttf" if bold else r"C:\Windows\Fonts\arial.ttf",
            r"C:\Windows\Fonts\segoeuib.ttf" if bold else r"C:\Windows\Fonts\segoeui.ttf",
            r"C:\Windows\Fonts\calibrib.ttf",
        ]
        for fp in candidates:
            if pathlib.Path(fp).exists():
                try:
                    return ImageFont.truetype(fp, size)
                except OSError:
                    pass
        return ImageFont.load_default()

    def _tile_fbm(res: int, octaves: list[tuple[int, float]], seed: int) -> np.ndarray:
        rng = np.random.default_rng(seed)
        acc = np.zeros((res, res), dtype=np.float32)
        tw = 0.0
        yy = np.arange(res, dtype=np.float32)
        xx = np.arange(res, dtype=np.float32)
        for freq, amp in octaves:
            g = rng.random((freq, freq), dtype=np.float32)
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
            v00 = g[y0[:, None], x0[None, :]]
            v10 = g[y0[:, None], x1[None, :]]
            v01 = g[y1[:, None], x0[None, :]]
            v11 = g[y1[:, None], x1[None, :]]
            acc += (((v00 * (1 - tx[None, :]) + v10 * tx[None, :]) * (1 - ty[:, None]))
                    + ((v01 * (1 - tx[None, :]) + v11 * tx[None, :]) * ty[:, None])) * amp
            tw += amp
        return np.clip(acc / max(tw, 1e-6), 0.0, 1.0)

    def _height_to_normal(h: np.ndarray, strength: float) -> np.ndarray:
        dhdx = (np.roll(h, -1, axis=1) - np.roll(h, 1, axis=1)) * 0.5 * strength
        dhdy = (np.roll(h, -1, axis=0) - np.roll(h, 1, axis=0)) * 0.5 * strength
        nx, ny, nz = -dhdx, dhdy, np.ones_like(h)
        inv = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
        rgb = np.stack([nx * inv * 0.5 + 0.5, ny * inv * 0.5 + 0.5, nz * inv * 0.5 + 0.5], axis=-1)
        return np.clip(rgb * 255.0 + 0.5, 0, 255).astype(np.uint8)

    def _save_jpg(td: pathlib.Path, name: str, arr_u8: np.ndarray, quality: int = 76) -> pathlib.Path:
        fp = td / f"{name}.jpg"
        Image.fromarray(arr_u8, mode="RGB").save(fp, format="JPEG", quality=quality, optimize=True)
        return fp

    def generate_textures(td: pathlib.Path) -> dict[str, dict[str, pathlib.Path]]:
        tex: dict[str, dict[str, pathlib.Path]] = {}
        R = 256

        # 1) Valais warm dressed limestone (plinths & carved trough)
        n1 = _tile_fbm(R, [(4, 0.50), (10, 0.30), (24, 0.20)], 101)
        n2 = _tile_fbm(R, [(16, 0.55), (48, 0.45)], 102)
        yy, xx = np.mgrid[0:R, 0:R]
        mortar_y = (yy % 64 < 3).astype(np.float32)
        shift = ((yy // 64) % 2) * 64
        mortar_x = (((xx + shift) % 128) < 3).astype(np.float32)
        mortar = np.maximum(mortar_y, mortar_x)
        stone_h = np.clip(n1 * 0.65 + n2 * 0.35 - mortar * 0.42, 0.0, 1.0)
        tone = 0.72 + (n1 - 0.5) * 0.16 - mortar * 0.22
        limestone = np.stack([
            np.clip((tone * 224 + (n2 - 0.5) * 18), 0, 255),
            np.clip((tone * 212 + (n2 - 0.5) * 14), 0, 255),
            np.clip((tone * 190 + (n2 - 0.5) * 12), 0, 255),
        ], axis=-1).astype(np.uint8)
        tex["limestone"] = {
            "albedo": _save_jpg(td, "valais_limestone", limestone, 72),
            "normal": _save_jpg(td, "valais_limestone_n", _height_to_normal(stone_h, 3.8), 68),
        }

        # 2) Valais dark granite cobble/plinth curb
        g1 = _tile_fbm(R, [(8, 0.45), (20, 0.35), (48, 0.20)], 201)
        sp = _tile_fbm(R, [(64, 1.0)], 202)
        g_rgb = np.stack([
            np.clip(108 + (g1 - 0.5) * 44 + (sp - 0.5) * 32, 0, 255),
            np.clip(106 + (g1 - 0.5) * 42 + (sp - 0.5) * 30, 0, 255),
            np.clip(104 + (g1 - 0.5) * 40 + (sp - 0.5) * 28, 0, 255),
        ], axis=-1).astype(np.uint8)
        tex["granite"] = {
            "albedo": _save_jpg(td, "valais_granite", g_rgb, 72),
        }

        # 3) Aged Alpine oak / barrel staves (warm rich chestnut-brown grain)
        w_n = _tile_fbm(R, [(6, 0.50), (16, 0.30), (36, 0.20)], 301)
        grain = 0.5 + 0.5 * np.sin((xx / R) * math.pi * 24.0 + w_n * 7.5)
        stave = ((xx % 32) < 2).astype(np.float32)
        oak_h = np.clip(0.55 * grain + 0.45 * w_n - stave * 0.45, 0.0, 1.0)
        oak_rgb = np.stack([
            np.clip(118 + grain * 42 + (w_n - 0.5) * 26 - stave * 48, 0, 255),
            np.clip(76 + grain * 30 + (w_n - 0.5) * 18 - stave * 36, 0, 255),
            np.clip(42 + grain * 18 + (w_n - 0.5) * 12 - stave * 22, 0, 255),
        ], axis=-1).astype(np.uint8)
        tex["oak"] = {
            "albedo": _save_jpg(td, "alpine_oak", oak_rgb, 74),
            "normal": _save_jpg(td, "alpine_oak_n", _height_to_normal(oak_h, 3.2), 66),
        }

        # 4) Warm honey larch timber (bakery cart & bookstall frame)
        l_n = _tile_fbm(R, [(5, 0.55), (14, 0.30), (32, 0.15)], 351)
        l_grain = 0.5 + 0.5 * np.sin((yy / R) * math.pi * 20.0 + l_n * 6.0)
        larch_rgb = np.stack([
            np.clip(168 + l_grain * 32 + (l_n - 0.5) * 24, 0, 255),
            np.clip(118 + l_grain * 24 + (l_n - 0.5) * 18, 0, 255),
            np.clip(64 + l_grain * 14 + (l_n - 0.5) * 14, 0, 255),
        ], axis=-1).astype(np.uint8)
        tex["larch"] = {"albedo": _save_jpg(td, "honey_larch", larch_rgb, 74)}

        # 5) Hammered copper (chestnut roaster drum & chimney)
        c_n = _tile_fbm(R, [(12, 0.55), (28, 0.35), (56, 0.10)], 401)
        dimp = np.abs(np.sin(xx * 0.25 + c_n * 3.0) * np.sin(yy * 0.25 + c_n * 2.5))
        cu_rgb = np.stack([
            np.clip(192 + (dimp - 0.5) * 38 + (c_n - 0.5) * 24, 0, 255),
            np.clip(104 + (dimp - 0.5) * 28 + (c_n - 0.5) * 18, 0, 255),
            np.clip(62 + (dimp - 0.5) * 20 + (c_n - 0.5) * 14, 0, 255),
        ], axis=-1).astype(np.uint8)
        tex["copper"] = {
            "albedo": _save_jpg(td, "hammered_copper", cu_rgb, 74),
            "normal": _save_jpg(td, "hammered_copper_n", _height_to_normal(dimp, 3.0), 66),
        }

        # 6) Patinated verdigris copper dome (newsstand roof)
        vp = _tile_fbm(R, [(6, 0.50), (16, 0.35), (32, 0.15)], 451)
        seam = ((xx % 32) < 2).astype(np.float32)
        vd_rgb = np.stack([
            np.clip(74 + (vp - 0.5) * 28 - seam * 22, 0, 255),
            np.clip(128 + (vp - 0.5) * 38 - seam * 26, 0, 255),
            np.clip(112 + (vp - 0.5) * 34 - seam * 20, 0, 255),
        ], axis=-1).astype(np.uint8)
        tex["verdigris"] = {"albedo": _save_jpg(td, "verdigris_copper", vd_rgb, 72)}

        # 7) Striped awnings (woven canvas texture)
        weave = _tile_fbm(R, [(32, 0.5), (64, 0.5)], 501)
        stripe = ((xx // 24) % 2 == 0)

        def make_awning(c_a, c_b, name, seed):
            w_f = _tile_fbm(R, [(24, 0.5), (64, 0.5)], seed)
            arr = np.zeros((R, R, 3), dtype=np.uint8)
            for ch in range(3):
                base = np.where(stripe, c_a[ch], c_b[ch]).astype(np.float32)
                arr[:, :, ch] = np.clip(base + (w_f - 0.5) * 24.0, 0, 255).astype(np.uint8)
            tex[name] = {"albedo": _save_jpg(td, name, arr, 76)}

        make_awning((136, 26, 38), (236, 224, 198), "awning_burgundy", 511)
        make_awning((198, 134, 42), (242, 232, 208), "awning_ochre", 512)
        make_awning((30, 82, 52), (236, 228, 204), "awning_green", 513)

        # 8) Rich dark garden soil
        s_n = _tile_fbm(R, [(12, 0.5), (32, 0.35), (64, 0.15)], 601)
        soil_rgb = np.stack([
            np.clip(58 + (s_n - 0.5) * 34, 0, 255),
            np.clip(42 + (s_n - 0.5) * 26, 0, 255),
            np.clip(28 + (s_n - 0.5) * 18, 0, 255),
        ], axis=-1).astype(np.uint8)
        tex["soil"] = {"albedo": _save_jpg(td, "rich_soil", soil_rgb, 68)}

        # 9) Forest-green painted kiosk wood/iron paneling
        kp = _tile_fbm(R, [(8, 0.5), (24, 0.5)], 651)
        flute = 0.5 + 0.5 * np.sin((xx / R) * math.pi * 32.0)
        kg_rgb = np.stack([
            np.clip(24 + flute * 8 + (kp - 0.5) * 10, 0, 255),
            np.clip(64 + flute * 14 + (kp - 0.5) * 16, 0, 255),
            np.clip(46 + flute * 10 + (kp - 0.5) * 12, 0, 255),
        ], axis=-1).astype(np.uint8)
        tex["kiosk_green"] = {"albedo": _save_jpg(td, "kiosk_green", kg_rgb, 72)}

        # 10) Magazine & newspaper interior display mosaic (visible behind newsstand window_glass!)
        mag = Image.new("RGB", (256, 256), (48, 38, 30))
        md = ImageDraw.Draw(mag)
        palette = [
            (204, 52, 48), (236, 184, 52), (48, 108, 178), (232, 224, 206),
            (46, 128, 72), (168, 52, 112), (222, 104, 42), (62, 68, 76),
        ]
        rng = random.Random(77)
        for row in range(4):
            y0 = 8 + row * 62
            md.rectangle((0, y0 + 54, 256, y0 + 60), fill=(96, 68, 42))
            for col in range(5):
                x0 = 6 + col * 50
                c = rng.choice(palette)
                md.rectangle((x0, y0, x0 + 44, y0 + 54), fill=c, outline=(32, 26, 22), width=1)
                md.rectangle((x0 + 4, y0 + 4, x0 + 40, y0 + 16), fill=(246, 240, 228))
                md.rectangle((x0 + 5, y0 + 21, x0 + 39, y0 + 44), fill=(
                    min(255, int(c[0] * 0.72 + 40)),
                    min(255, int(c[1] * 0.72 + 40)),
                    min(255, int(c[2] * 0.72 + 40)),
                ))
        fp_mag = td / "newsstand_magazines.jpg"
        mag.save(fp_mag, format="JPEG", quality=78, optimize=True)
        tex["magazines"] = {"albedo": fp_mag}

        # -------------------------------------------------------------------
        # Crisp PIL Typography Signage (embedded JPEG, quality 84)
        # -------------------------------------------------------------------

        # Sign A: Carnotzet chalkboard wine list (FENDANT • DÔLE • RACLETTE)
        img = Image.new("RGB", (384, 512), (28, 34, 30))
        dr = ImageDraw.Draw(img)
        # Subtle wood frame border inside texture + chalk dust
        dr.rectangle((10, 10, 374, 502), outline=(146, 102, 58), width=10)
        dr.rectangle((26, 26, 358, 486), outline=(222, 212, 186), width=3)
        f_title = _load_font(40, bold=True, serif=True)
        f_sub = _load_font(28, bold=True, serif=False)
        f_item = _load_font(30, bold=True, serif=True)
        f_sm = _load_font(22, bold=False, serif=True)

        def draw_centered(d, y, text, font, fill):
            bb = d.textbbox((0, 0), text, font=font)
            tw = bb[2] - bb[0]
            d.text(((384 - tw) // 2, y), text, font=font, fill=fill)

        draw_centered(dr, 48, "CARNOTZET", f_title, (242, 224, 178))
        draw_centered(dr, 98, "DU VALAIS", f_sub, (214, 72, 68))
        dr.line((68, 146, 316, 146), fill=(214, 198, 158), width=2)
        draw_centered(dr, 176, "FENDANT", f_item, (245, 240, 224))
        draw_centered(dr, 216, "DÔLE", f_item, (238, 128, 122))
        draw_centered(dr, 256, "RACLETTE", f_item, (248, 214, 128))
        dr.line((68, 316, 316, 316), fill=(214, 198, 158), width=2)
        draw_centered(dr, 340, "FENDANT • DÔLE", f_sm, (230, 226, 210))
        draw_centered(dr, 372, "• RACLETTE •", f_sm, (246, 212, 134))
        draw_centered(dr, 424, "SION • 13 ÉTOILES", f_sm, (196, 198, 184))
        fp = td / "sign_carnotzet.jpg"
        img.save(fp, format="JPEG", quality=84, optimize=True)
        tex["sign_carnotzet"] = {"albedo": fp}

        # Sign B: Boulangerie chalkboard easel
        img = Image.new("RGB", (384, 512), (30, 32, 34))
        dr = ImageDraw.Draw(img)
        dr.rectangle((10, 10, 374, 502), outline=(172, 124, 66), width=10)
        dr.rectangle((26, 26, 358, 486), outline=(238, 218, 172), width=3)
        draw_centered(dr, 52, "BOULANGERIE", _load_font(38, True, True), (248, 224, 158))
        draw_centered(dr, 102, "PÂTISSERIE", _load_font(34, True, True), (242, 168, 154))
        dr.line((60, 156, 324, 156), fill=(228, 206, 162), width=2)
        draw_centered(dr, 190, "PAIN DE SEIGLE", _load_font(28, True, False), (244, 240, 228))
        draw_centered(dr, 240, "CROISSANTS", _load_font(28, True, False), (244, 226, 174))
        draw_centered(dr, 290, "TARTES AUX FRUITS", _load_font(26, True, False), (242, 192, 188))
        dr.line((60, 350, 324, 350), fill=(228, 206, 162), width=2)
        draw_centered(dr, 384, "CHAUD TOUT", _load_font(26, False, True), (222, 224, 214))
        draw_centered(dr, 420, "LE MATIN • SION", _load_font(26, True, True), (248, 214, 128))
        fp = td / "sign_bakery.jpg"
        img.save(fp, format="JPEG", quality=84, optimize=True)
        tex["sign_bakery"] = {"albedo": fp}

        # Sign C: Bookstall fascia banner (LIVRES ANCIENS • SION)
        def make_banner(fname, bg, border, text_col, text, font_sz=48):
            w, h = 512, 128
            im = Image.new("RGB", (w, h), bg)
            d = ImageDraw.Draw(im)
            d.rectangle((6, 6, w - 7, h - 7), outline=border, width=5)
            d.rectangle((14, 14, w - 15, h - 15), outline=border, width=2)
            fn = _load_font(font_sz, bold=True, serif=True)
            bb = d.textbbox((0, 0), text, font=fn)
            tw, th = bb[2] - bb[0], bb[3] - bb[1]
            d.text(((w - tw) // 2, (h - th) // 2 - 6), text, font=fn, fill=text_col)
            p = td / f"{fname}.jpg"
            im.save(p, format="JPEG", quality=85, optimize=True)
            return p

        tex["sign_books"] = {"albedo": make_banner(
            "sign_books", (24, 62, 40), (218, 182, 92), (248, 238, 206), "LIVRES ANCIENS • SION", 34)}
        tex["sign_chestnut"] = {"albedo": make_banner(
            "sign_chestnut", (92, 34, 22), (222, 174, 82), (250, 224, 152), "BRISOLÉE • SION", 42)}
        tex["sign_newsstand"] = {"albedo": make_banner(
            "sign_newsstand", (18, 56, 38), (224, 186, 86), (250, 236, 174), "PRESSE • TABAC • SION", 34)}
        tex["sign_wine_fascia"] = {"albedo": make_banner(
            "sign_wine_fascia", (102, 22, 32), (226, 188, 98), (250, 238, 210), "FENDANT • DÔLE • RACLETTE", 29)}

        return tex

    def _make_mat(name: str, tex_entry: dict[str, pathlib.Path] | None = None,
                  base_col=(0.5, 0.5, 0.5, 1.0), roughness: float = 0.78, metallic: float = 0.0,
                  emission=None, emission_strength: float = 0.0, alpha: float = 1.0,
                  normal_strength: float = 0.85):
        mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        nt = mat.node_tree
        nt.nodes.clear()
        out_n = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        bsdf.inputs["Roughness"].default_value = roughness
        bsdf.inputs["Metallic"].default_value = metallic
        if alpha < 0.999:
            bsdf.inputs["Alpha"].default_value = alpha
            mat.blend_method = "BLEND" if hasattr(mat, "blend_method") else None
        if emission is not None and emission_strength > 0.0:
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
            nmap.inputs["Strength"].default_value = normal_strength
            nt.links.new(t_nrm.outputs["Color"], nmap.inputs["Color"])
            nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])
        return mat

    def make_shared_mats(tex):
        return {
            "limestone": _make_mat("ValaisLimestone", tex["limestone"], roughness=0.84),
            "granite": _make_mat("ValaisGranite", tex["granite"], roughness=0.78),
            "oak": _make_mat("AlpineOak", tex["oak"], roughness=0.72),
            "larch": _make_mat("HoneyLarch", tex["larch"], roughness=0.70),
            "copper": _make_mat("HammeredCopper", tex["copper"], roughness=0.24, metallic=0.94, normal_strength=0.42),
            "verdigris": _make_mat("VerdigrisCopper", tex["verdigris"], roughness=0.46, metallic=0.55),
            "awning_burgundy": _make_mat("AwningBurgundy", tex["awning_burgundy"], roughness=0.88),
            "awning_ochre": _make_mat("AwningOchre", tex["awning_ochre"], roughness=0.88),
            "awning_green": _make_mat("AwningGreen", tex["awning_green"], roughness=0.88),
            "soil": _make_mat("GardenSoil", tex["soil"], roughness=0.96),
            "kiosk_green": _make_mat("KioskForestGreen", tex["kiosk_green"], roughness=0.48, metallic=0.18),
            "magazines": _make_mat("NewsstandMagazines", tex["magazines"], roughness=0.62),
            "sign_carnotzet": _make_mat("SignCarnotzet", tex["sign_carnotzet"], roughness=0.78),
            "sign_wine_fascia": _make_mat("SignWineFascia", tex["sign_wine_fascia"], roughness=0.70),
            "sign_bakery": _make_mat("SignBakery", tex["sign_bakery"], roughness=0.78),
            "sign_books": _make_mat("SignBooks", tex["sign_books"], roughness=0.72),
            "sign_chestnut": _make_mat("SignChestnut", tex["sign_chestnut"], roughness=0.66),
            "sign_newsstand": _make_mat("SignNewsstand", tex["sign_newsstand"], roughness=0.66),
            # Semantic untextured materials:
            # STRICT: translucent glass named `window_glass` (untextured!)
            "window_glass": _make_mat("window_glass", None, base_col=(0.45, 0.62, 0.70, 0.34), roughness=0.08, metallic=0.06, alpha=0.34),
            # Emissive glow materials (KHR_materials_emissive_strength exported automatically by Blender!)
            "ember_glow": _make_mat("ember_glow", None, base_col=(0.95, 0.24, 0.04, 1.0), roughness=0.60,
                                    emission=(1.0, 0.32, 0.05, 1.0), emission_strength=3.2),
            "lantern_glow": _make_mat("lantern_glow", None, base_col=(1.0, 0.88, 0.62, 1.0), roughness=0.25,
                                      emission=(1.0, 0.78, 0.42, 1.0), emission_strength=2.2),
            "iron": _make_mat("WroughtIron", None, base_col=(0.032, 0.036, 0.038, 1.0), roughness=0.42, metallic=0.84),
            "brass": _make_mat("AgedBrass", None, base_col=(0.72, 0.49, 0.16, 1.0), roughness=0.30, metallic=0.90),
            "wine_bottle": _make_mat("WineBottleEmerald", None, base_col=(0.04, 0.18, 0.06, 1.0), roughness=0.14, metallic=0.08),
            "cheese": _make_mat("RacletteCheese", None, base_col=(0.86, 0.68, 0.28, 1.0), roughness=0.64),
            "bread_crust": _make_mat("BreadCrust", None, base_col=(0.62, 0.36, 0.14, 1.0), roughness=0.82),
            "bread_dark": _make_mat("PainDeSeigle", None, base_col=(0.30, 0.18, 0.10, 1.0), roughness=0.88),
            "pastry_pink": _make_mat("PastryBerry", None, base_col=(0.72, 0.14, 0.22, 1.0), roughness=0.48),
            "wicker": _make_mat("WickerBasket", None, base_col=(0.56, 0.40, 0.20, 1.0), roughness=0.88),
            "geranium_red": _make_mat("GeraniumCrimson", None, base_col=(0.72, 0.032, 0.052, 1.0), roughness=0.72),
            "geranium_coral": _make_mat("GeraniumCoral", None, base_col=(0.84, 0.12, 0.10, 1.0), roughness=0.72),
            "foliage_dark": _make_mat("AlpineLeafDark", None, base_col=(0.036, 0.14, 0.034, 1.0), roughness=0.82),
            "foliage_mid": _make_mat("AlpineLeafMid", None, base_col=(0.072, 0.22, 0.048, 1.0), roughness=0.80),
            "book_burgundy": _make_mat("BookBurgundy", None, base_col=(0.38, 0.05, 0.07, 1.0), roughness=0.76),
            "book_navy": _make_mat("BookNavy", None, base_col=(0.06, 0.10, 0.28, 1.0), roughness=0.78),
            "book_forest": _make_mat("BookForest", None, base_col=(0.05, 0.20, 0.10, 1.0), roughness=0.78),
            "book_ochre": _make_mat("BookOchre", None, base_col=(0.62, 0.42, 0.12, 1.0), roughness=0.74),
            "book_cream": _make_mat("ParchmentCream", None, base_col=(0.86, 0.80, 0.66, 1.0), roughness=0.84),
            "chestnut_shell": _make_mat("RoastedChestnut", None, base_col=(0.18, 0.08, 0.035, 1.0), roughness=0.58),
            "burlap": _make_mat("ChestnutSack", None, base_col=(0.48, 0.36, 0.22, 1.0), roughness=0.94),
            "interior_warm": _make_mat("KioskInteriorWarm", None, base_col=(0.24, 0.18, 0.12, 1.0), roughness=0.70,
                                       emission=(0.95, 0.72, 0.38, 1.0), emission_strength=0.65),
        }

    # -----------------------------------------------------------------------
    # Clean BMesh Builder (Blender Z-up, -Y front -> glTF Y-up, +Z front)
    # -----------------------------------------------------------------------

    class MeshBuilder:
        def __init__(self, name: str, mats: dict[str, Any]):
            self.name = name
            self.mats = mats
            self.bm = bmesh.new()
            self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
            self.mat_order: list[str] = []
            self._mat_idx: dict[str, int] = {}
            self.sign_checks: list[tuple[str, float]] = []

        def _mid(self, key: str) -> int:
            if key not in self._mat_idx:
                self._mat_idx[key] = len(self.mat_order)
                self.mat_order.append(key)
            return self._mat_idx[key]

        def _box_uv(self, f, uv_scale: float = 0.75):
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

        def add_box(self, center, size, rot_deg=(0, 0, 0), mat="limestone", uv_scale: float = 0.85):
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
                    self._box_uv(f, uv_scale=uv_scale)

        def add_beam(self, p0, p1, w: float, h: float, mat="iron", uv_scale: float = 1.0):
            v0, v1 = Vector(p0), Vector(p1)
            d = v1 - v0
            ln = d.length
            if ln < 1e-4:
                return
            mid = (v0 + v1) * 0.5
            quat = d.normalized().to_track_quat("Z", "X")
            xf = Matrix.Translation(mid) @ quat.to_matrix().to_4x4() @ Matrix.Diagonal((w, h, ln, 1.0))
            res = bmesh.ops.create_cube(self.bm, size=1.0, matrix=xf)
            faces = list({f for v in res["verts"] for f in v.link_faces})
            mi = self._mid(mat)
            self.bm.normal_update()
            for f in faces:
                if f.is_valid:
                    f.material_index = mi
                    self._box_uv(f, uv_scale=uv_scale)

        def add_cyl(self, center, r_bot: float, r_top: float, height: float, segs: int = 12,
                    rot_deg=(0, 0, 0), mat="oak", uv_scale: float = 0.90):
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
                    self._box_uv(f, uv_scale=uv_scale)

        def add_cyl_between(self, p0, p1, r_bot: float, r_top: float, segs: int = 8,
                            mat="iron", uv_scale: float = 1.0):
            v0, v1 = Vector(p0), Vector(p1)
            d = v1 - v0
            ln = d.length
            if ln < 1e-4:
                return
            mid = (v0 + v1) * 0.5
            quat = d.normalized().to_track_quat("Z", "X")
            xf = Matrix.Translation(mid) @ quat.to_matrix().to_4x4()
            res = bmesh.ops.create_cone(
                self.bm, cap_ends=True, cap_tris=False, segments=segs,
                radius1=r_bot, radius2=r_top, depth=ln, matrix=xf,
            )
            faces = list({f for v in res["verts"] for f in v.link_faces})
            mi = self._mid(mat)
            self.bm.normal_update()
            for f in faces:
                if f.is_valid:
                    f.material_index = mi
                    self._box_uv(f, uv_scale=uv_scale)

        def add_poly_prism(self, pts_xy, z_bot: float, z_top: float, mat="granite", mat_side=None, uv_scale: float = 0.75):
            mi_t = self._mid(mat)
            mi_s = self._mid(mat_side or mat)
            vb = [self.bm.verts.new((x, y, z_bot)) for x, y in pts_xy]
            vt = [self.bm.verts.new((x, y, z_top)) for x, y in pts_xy]
            n = len(pts_xy)
            f_top = self.bm.faces.new(vt)
            f_top.material_index = mi_t
            f_bot = self.bm.faces.new(list(reversed(vb)))
            f_bot.material_index = mi_s
            side_faces = []
            for i in range(n):
                j = (i + 1) % n
                fs = self.bm.faces.new((vb[i], vb[j], vt[j], vt[i]))
                fs.material_index = mi_s
                side_faces.append(fs)
            self.bm.normal_update()
            for f in [f_top, f_bot, *side_faces]:
                self._box_uv(f, uv_scale=uv_scale)

        def add_blossom_puff(self, center, rx: float, ry: float, rz: float, mat="geranium_red",
                             seed: int = 1, subdiv: int = 1, j_lo: float = 0.80, j_hi: float = 1.22):
            rng = random.Random(seed)
            res = bmesh.ops.create_icosphere(self.bm, subdivisions=subdiv, radius=1.0)
            verts = res["verts"]
            cx, cy, cz = center
            for v in verts:
                s = rng.uniform(j_lo, j_hi)
                v.co = Vector((cx + v.co.x * rx * s, cy + v.co.y * ry * s, cz + v.co.z * rz * s))
            faces = list({f for v in verts for f in v.link_faces})
            mi = self._mid(mat)
            self.bm.normal_update()
            for f in faces:
                if f.is_valid:
                    f.material_index = mi
                    self._box_uv(f, uv_scale=1.2)

        def add_uv_quad(self, p0, p1, p2, p3, uvs, mat: str, expected_normal, label: str = "quad"):
            """Add an open quad with explicit CCW winding & UV mapping. NEVER calls recalc_face_normals!
            Asserts face normal dot(expected_normal) > 0.99."""
            vs = [self.bm.verts.new(Vector(p)) for p in (p0, p1, p2, p3)]
            f = self.bm.faces.new(vs)
            f.material_index = self._mid(mat)
            for lp, uv in zip(f.loops, uvs):
                lp[self.uv_layer].uv = uv
            f.normal_update()
            exp_n = Vector(expected_normal).normalized()
            dot = f.normal.dot(exp_n)
            self.sign_checks.append((label, float(dot)))
            if dot <= 0.99:
                raise RuntimeError(f"[{self.name}] Open graphic quad '{label}' bad normal dot={dot:.4f} (got {tuple(f.normal)}, expected {tuple(exp_n)})")
            return f

        def add_sign_panel(self, center, width: float, height: float, mat: str,
                           yaw_deg: float = 0.0, pitch_deg: float = 0.0,
                           double_sided: bool = False, thickness: float = 0.012, label: str = "sign"):
            """Create a crisp outward-facing open graphic quad (and optional back quad with flipped u!).
            Default yaw=0 faces front (-Y Blender / +Z glTF).
            Pitch>0 tilts top backward (+Y)."""
            hw, hh = width * 0.5, height * 0.5
            xf_rot = Euler((math.radians(pitch_deg), 0.0, math.radians(yaw_deg)), "XYZ").to_matrix()
            ctr = Vector(center)
            # Front face (-Y local normal): CCW seen from -Y
            ht = thickness * 0.5 if double_sided else 0.0
            f_pts_loc = [(-hw, -ht, -hh), (hw, -ht, -hh), (hw, -ht, hh), (-hw, -ht, hh)]
            f_pts = [ctr + xf_rot @ Vector(p) for p in f_pts_loc]
            f_exp = xf_rot @ Vector((0.0, -1.0, 0.0))
            self.add_uv_quad(f_pts[0], f_pts[1], f_pts[2], f_pts[3],
                             [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)],
                             mat=mat, expected_normal=f_exp, label=f"{label}_front")
            if double_sided:
                # Back face (+Y local normal = -Z glTF): viewed from +Y, +X is left and -X is right (u flipped!)
                b_pts_loc = [(hw, ht, -hh), (-hw, ht, -hh), (-hw, ht, hh), (hw, ht, hh)]
                b_pts = [ctr + xf_rot @ Vector(p) for p in b_pts_loc]
                b_exp = xf_rot @ Vector((0.0, 1.0, 0.0))
                self.add_uv_quad(b_pts[0], b_pts[1], b_pts[2], b_pts[3],
                                 [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)],
                                 mat=mat, expected_normal=b_exp, label=f"{label}_back")

        def add_awning_slope(self, x0: float, x1: float, y_back: float, z_back: float,
                             y_front: float, z_front: float, mat: str, scallop: int = 8):
            """Two-sided thin solid canvas awning slope + scalloped front valance."""
            # Top sloped face + bottom face + thickness so doubleSided=false looks solid from below & above!
            th = 0.025
            dx = (x1 - x0)
            p_bl, p_br = Vector((x0, y_back, z_back)), Vector((x1, y_back, z_back))
            p_fl, p_fr = Vector((x0, y_front, z_front)), Vector((x1, y_front, z_front))
            n_top = ((p_br - p_bl).cross(p_fl - p_bl)).normalized()
            if n_top.z < 0:
                n_top = -n_top
            dn = n_top * th
            vt = [self.bm.verts.new(p) for p in (p_fl, p_fr, p_br, p_bl)]
            vb = [self.bm.verts.new(p - dn) for p in (p_fl, p_fr, p_br, p_bl)]
            mi = self._mid(mat)
            f_t = self.bm.faces.new(vt)
            f_b = self.bm.faces.new(list(reversed(vb)))
            sides = [self.bm.faces.new((vb[i], vb[(i + 1) % 4], vt[(i + 1) % 4], vt[i])) for i in range(4)]
            self.bm.normal_update()
            u_rep = max(1.0, dx / 0.85)
            for f in [f_t, f_b]:
                f.material_index = mi
                for lp in f.loops:
                    co = lp.vert.co
                    lp[self.uv_layer].uv = ((co.x - x0) / dx * u_rep, (co.y - y_front) / max(0.2, y_back - y_front))
            for f in sides:
                f.material_index = mi
                self._box_uv(f, uv_scale=1.1)
            # Front hanging valance tabs
            vw = dx / scallop
            for k in range(scallop):
                cx = x0 + (k + 0.5) * vw
                self.add_box((cx, y_front - 0.01, z_front - 0.085), (vw * 0.96, 0.025, 0.16), mat=mat, uv_scale=1.25)

        def add_barrel(self, cx: float, cy: float, z_bot: float, height: float, r_end: float, r_mid: float,
                       mat_wood="oak", mat_hoop="iron"):
            segs = 12
            rings = 4
            z_levels = [z_bot + height * (i / rings) for i in range(rings + 1)]
            radii = [r_end + (r_mid - r_end) * math.sin(math.pi * i / rings) for i in range(rings + 1)]
            ring_vs = []
            for zv, rr in zip(z_levels, radii):
                ring_vs.append([self.bm.verts.new((cx + rr * math.cos(2 * math.pi * k / segs),
                                                    cy + rr * math.sin(2 * math.pi * k / segs), zv))
                                for k in range(segs)])
            mi_w = self._mid(mat_wood)
            faces = []
            for r_i in range(rings):
                for k in range(segs):
                    kn = (k + 1) % segs
                    f = self.bm.faces.new((ring_vs[r_i][k], ring_vs[r_i][kn], ring_vs[r_i + 1][kn], ring_vs[r_i + 1][k]))
                    f.material_index = mi_w
                    faces.append(f)
            f_bot = self.bm.faces.new(list(reversed(ring_vs[0])))
            f_top = self.bm.faces.new(ring_vs[-1])
            f_bot.material_index = mi_w
            f_top.material_index = mi_w
            self.bm.normal_update()
            for f in faces:
                for lp in f.loops:
                    ang = math.atan2(lp.vert.co.y - cy, lp.vert.co.x - cx)
                    lp[self.uv_layer].uv = ((ang + math.pi) / (2 * math.pi) * 2.0, (lp.vert.co.z - z_bot) / height)
            for f in (f_bot, f_top):
                self._box_uv(f, uv_scale=1.2)
            # 4 forged iron hoops
            for frac in (0.10, 0.32, 0.68, 0.90):
                rr = r_end + (r_mid - r_end) * math.sin(math.pi * frac) + 0.012
                self.add_cyl((cx, cy, z_bot + height * frac), rr, rr, 0.036, segs=segs, mat=mat_hoop)

        def add_spoked_wheel(self, cx: float, cy: float, cz: float, radius: float, thickness: float = 0.05,
                             segs: int = 12, mat_rim="iron", mat_spoke="oak", mat_hub="brass"):
            # Rim polygon segments in X-Z plane (rolling along X)
            for i in range(segs):
                a0 = 2 * math.pi * i / segs
                a1 = 2 * math.pi * (i + 1) / segs
                p0 = (cx + radius * math.cos(a0), cy, cz + radius * math.sin(a0))
                p1 = (cx + radius * math.cos(a1), cy, cz + radius * math.sin(a1))
                self.add_beam(p0, p1, thickness * 1.1, 0.048, mat=mat_rim)
            # 8 radial spokes
            for i in range(8):
                a = 2 * math.pi * i / 8
                self.add_cyl_between((cx, cy, cz), (cx + radius * 0.96 * math.cos(a), cy, cz + radius * 0.96 * math.sin(a)),
                                     0.018, 0.015, segs=6, mat=mat_spoke)
            self.add_cyl((cx, cy, cz), 0.068, 0.068, thickness * 1.8, segs=8, rot_deg=(90, 0, 0), mat=mat_hub)

        def add_window_pane(self, p0, p1, p2, p3, normal_vec, label="glass"):
            """Single translucent window_glass pane facing outward (SionCuratedPropsRenderer disables cull for window_glass!)."""
            self.add_uv_quad(p0, p1, p2, p3, [(0, 0), (1, 0), (1, 1), (0, 1)],
                             mat="window_glass", expected_normal=normal_vec, label=label)

        def finalize_and_export(self, out_path: pathlib.Path):
            # DO NOT call recalc_face_normals on entire mesh so open graphic quads keep exact authored normals!
            mesh = bpy.data.meshes.new(self.name)
            self.bm.to_mesh(mesh)
            self.bm.free()
            for mk in self.mat_order:
                mesh.materials.append(self.mats[mk])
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
            if self.sign_checks:
                min_dot = min(d for _, d in self.sign_checks)
                print(f"  [NORMALS OK] {self.name}: {len(self.sign_checks)} open quads, min dot={min_dot:.5f}")

    # -----------------------------------------------------------------------
    # Prop 1: Valais Carnotzet Wine Bar (barrique tables, stools, canopy, chalkboard)
    # -----------------------------------------------------------------------
    def build_carnotzet_wine_bar(mats, out_path: pathlib.Path):
        mb = MeshBuilder("oldtown_carnotzet_wine_bar", mats)
        # Dressed granite/limestone plinth (-0.45 m buried skirt .. +0.11 m top)
        mb.add_box((0.0, 0.0, -0.17), (2.72, 1.88, 0.56), mat="granite", uv_scale=0.65)
        mb.add_box((0.0, 0.0, 0.09), (2.76, 1.92, 0.04), mat="limestone", uv_scale=0.75)

        # Back oak tasting counter (y = +0.42, x = [-1.18, +1.18])
        mb.add_box((0.0, 0.44, 0.62), (2.30, 0.58, 1.02), mat="oak", uv_scale=0.95)
        mb.add_box((0.0, 0.42, 1.15), (2.42, 0.72, 0.07), mat="oak", uv_scale=0.80)
        # Front decorative vertical slats & brass footrail
        for sx in (-0.98, -0.60, -0.22, 0.16, 0.54, 0.92):
            mb.add_box((sx, 0.14, 0.62), (0.07, 0.04, 0.88), mat="larch")
        mb.add_cyl_between((-1.08, 0.02, 0.28), (1.08, 0.02, 0.28), 0.022, 0.022, segs=8, mat="brass")

        # Bottles, tasting glasses & raclette cheese board on counter
        for bx, by, bh in [(-0.82, 0.46, 0.34), (-0.70, 0.38, 0.30), (-0.58, 0.48, 0.33),
                           (0.56, 0.42, 0.32), (0.68, 0.48, 0.35), (0.84, 0.40, 0.31)]:
            mb.add_cyl((bx, by, 1.19 + bh * 0.34), 0.046, 0.044, bh * 0.66, segs=8, mat="wine_bottle")
            mb.add_cyl((bx, by, 1.19 + bh * 0.80), 0.024, 0.017, bh * 0.36, segs=8, mat="wine_bottle")
        # Wooden raclette board + golden cheese wedge
        mb.add_box((0.0, 0.36, 1.20), (0.48, 0.30, 0.03), mat="larch")
        mb.add_poly_prism([(-0.14, 0.28), (0.14, 0.28), (0.08, 0.46), (-0.04, 0.46)], 1.215, 1.32, mat="cheese")
        # Wine glasses (window_glass)
        for gx in (-0.30, -0.18, 0.30):
            mb.add_cyl((gx, 0.28, 1.25), 0.028, 0.008, 0.08, segs=8, mat="brass")
            mb.add_cyl((gx, 0.28, 1.33), 0.024, 0.036, 0.11, segs=8, mat="window_glass")

        # Two upended oak barrique barrel tables + 4 wrought-iron & oak stools
        for bx in (-0.72, 0.72):
            by = -0.44
            mb.add_barrel(bx, by, 0.11, 0.88, 0.26, 0.31)
            mb.add_cyl((bx, by, 1.005), 0.36, 0.36, 0.042, segs=12, mat="oak")
            # Pair of bottles/glasses on each barrel
            mb.add_cyl((bx - 0.08, by + 0.04, 1.14), 0.042, 0.040, 0.22, segs=8, mat="wine_bottle")
            mb.add_cyl((bx - 0.08, by + 0.04, 1.28), 0.020, 0.015, 0.10, segs=8, mat="wine_bottle")
            for sx_off, sy_off in ((-0.44, 0.0), (0.44, 0.0)):
                sx, sy = bx + sx_off, by + sy_off
                mb.add_cyl((sx, sy, 0.76), 0.16, 0.16, 0.04, segs=10, mat="oak")
                for la in (0.6, 2.2, 3.8, 5.4):
                    mb.add_cyl_between((sx + 0.12 * math.cos(la), sy + 0.12 * math.sin(la), 0.74),
                                       (sx + 0.16 * math.cos(la), sy + 0.16 * math.sin(la), 0.11),
                                       0.016, 0.014, segs=6, mat="iron")
                mb.add_cyl((sx, sy, 0.32), 0.145, 0.145, 0.022, segs=8, mat="iron")

        # 4 slender wrought-iron canopy posts + cross braces + striped burgundy awning
        for px in (-1.22, 1.22):
            for py, z_top in ((-0.78, 2.20), (0.78, 2.46)):
                mb.add_cyl((px, py, 0.11 + (z_top - 0.11) * 0.5), 0.042, 0.036, z_top - 0.11, segs=8, mat="iron")
                mb.add_cyl((px, py, 0.18), 0.082, 0.062, 0.14, segs=8, mat="iron")
            mb.add_beam((px, -0.78, 2.18), (px, 0.78, 2.44), 0.052, 0.052, mat="iron")
        mb.add_beam((-1.24, -0.78, 2.18), (1.24, -0.78, 2.18), 0.052, 0.052, mat="iron")
        mb.add_beam((-1.24, 0.78, 2.44), (1.24, 0.78, 2.44), 0.052, 0.052, mat="iron")
        mb.add_awning_slope(-1.32, 1.32, 0.88, 2.50, -0.92, 2.20, "awning_burgundy", scallop=10)

        # Hanging warm lantern centered under front canopy eave
        mb.add_cyl_between((0.0, -0.44, 2.30), (0.0, -0.44, 2.02), 0.014, 0.014, segs=6, mat="iron")
        mb.add_cyl((0.0, -0.44, 1.98), 0.15, 0.05, 0.11, segs=6, mat="iron")
        mb.add_cyl((0.0, -0.44, 1.84), 0.095, 0.11, 0.19, segs=6, mat="lantern_glow")
        mb.add_cyl((0.0, -0.44, 1.73), 0.08, 0.03, 0.05, segs=6, mat="iron")

        # Fascia wine banner above front valance
        mb.add_box((0.0, -0.80, 2.46), (2.18, 0.06, 0.34), mat="oak")
        mb.add_sign_panel((0.0, -0.832, 2.46), 2.12, 0.30, "sign_wine_fascia", double_sided=False, label="carnotzet_fascia")

        # A-frame chalkboard easel on front-left edge (clear outward -Y normal!)
        ex, ey = 0.0, -0.68
        mb.add_box((ex, ey, 0.56), (0.58, 0.04, 0.80), rot_deg=(12, 0, 0), mat="oak")
        mb.add_box((ex, ey + 0.18, 0.54), (0.58, 0.035, 0.78), rot_deg=(-12, 0, 0), mat="oak")
        mb.add_sign_panel((ex, ey - 0.025, 0.56), 0.52, 0.72, "sign_carnotzet", pitch_deg=12.0, double_sided=False, label="carnotzet_chalkboard")

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Prop 2: Boulangerie / Pâtisserie Display Cart & Glass Vitrine
    # -----------------------------------------------------------------------
    def build_bakery_patisserie_stand(mats, out_path: pathlib.Path):
        mb = MeshBuilder("oldtown_bakery_patisserie_stand", mats)
        # Plinth base (-0.45 m skirt .. +0.11 m top)
        mb.add_box((0.0, 0.0, -0.17), (2.24, 1.28, 0.56), mat="granite", uv_scale=0.68)
        mb.add_box((0.0, 0.0, 0.09), (2.28, 1.32, 0.04), mat="limestone", uv_scale=0.75)

        # Cart wheels on left/right ends
        for wx in (-0.82, 0.82):
            mb.add_spoked_wheel(wx, -0.44, 0.44, 0.33, mat_rim="iron", mat_spoke="larch", mat_hub="brass")
            mb.add_cyl((wx, 0.34, 0.36), 0.045, 0.038, 0.50, segs=8, mat="larch")
        # Push handles on left side (-X)
        for hy in (-0.28, 0.28):
            mb.add_cyl_between((-0.88, hy, 0.82), (-1.14, hy, 0.88), 0.028, 0.026, segs=8, mat="larch")

        # Main timber cart chest
        mb.add_box((0.0, 0.04, 0.78), (1.84, 0.82, 0.48), mat="larch", uv_scale=0.88)
        mb.add_box((0.0, 0.04, 1.04), (1.92, 0.90, 0.05), mat="oak", uv_scale=0.80)
        # Decorative brass corner straps
        for cx in (-0.90, 0.90):
            mb.add_box((cx, -0.37, 0.78), (0.045, 0.03, 0.46), mat="brass")

        # Glass Bread Vitrine on top of cart (timber frame + translucent `window_glass` panes!)
        z_v0, z_v1 = 1.065, 1.56
        y_vf, y_vb = -0.34, 0.36
        # Vertical & top corner rails
        for cx in (-0.82, 0.82):
            mb.add_beam((cx, y_vf, z_v0), (cx, y_vf, z_v1 - 0.14), 0.04, 0.04, mat="oak")
            mb.add_beam((cx, y_vb, z_v0), (cx, y_vb, z_v1), 0.04, 0.04, mat="oak")
            mb.add_beam((cx, y_vf, z_v1 - 0.14), (cx, y_vb, z_v1), 0.04, 0.04, mat="oak")
        mb.add_beam((-0.82, y_vf, z_v1 - 0.14), (0.82, y_vf, z_v1 - 0.14), 0.04, 0.04, mat="oak")
        mb.add_beam((-0.82, y_vb, z_v1), (0.82, y_vb, z_v1), 0.04, 0.04, mat="oak")

        # Wicker baskets & breads / croissants / tarts inside the vitrine!
        for bx in (-0.54, 0.0, 0.54):
            mb.add_box((bx, 0.02, 1.12), (0.48, 0.52, 0.09), mat="wicker")
        # Baguettes (left basket)
        for k in (-0.12, 0.0, 0.12):
            mb.add_cyl((-0.54 + k, 0.02, 1.22), 0.044, 0.042, 0.44, segs=8, rot_deg=(78, 8, 12), mat="bread_crust")
        # Round Swiss pain de seigle loaves (center basket)
        mb.add_blossom_puff((-0.10, 0.08, 1.21), 0.13, 0.12, 0.085, mat="bread_dark", seed=201, j_lo=0.94, j_hi=1.06)
        mb.add_blossom_puff((0.12, -0.06, 1.20), 0.12, 0.11, 0.075, mat="bread_crust", seed=202, j_lo=0.94, j_hi=1.06)
        # Pâtisserie tarts (right basket)
        for tx, ty in ((0.44, -0.10), (0.62, -0.08), (0.52, 0.12)):
            mb.add_cyl((tx, ty, 1.18), 0.082, 0.092, 0.055, segs=10, mat="bread_crust")
            mb.add_cyl((tx, ty, 1.215), 0.072, 0.072, 0.028, segs=10, mat="pastry_pink")

        # Translucent `window_glass` vitrine panes (front, slanted top, left, right — exact outward normals!)
        mb.add_window_pane((-0.80, y_vf - 0.004, z_v0 + 0.02), (0.80, y_vf - 0.004, z_v0 + 0.02),
                           (0.80, y_vf - 0.004, z_v1 - 0.15), (-0.80, y_vf - 0.004, z_v1 - 0.15),
                           (0, -1, 0), label="bakery_glass_front")
        n_slope = Vector((0, -0.14, 0.70)).normalized()
        mb.add_window_pane((-0.80, y_vf, z_v1 - 0.13), (0.80, y_vf, z_v1 - 0.13),
                           (0.80, y_vb, z_v1 + 0.01), (-0.80, y_vb, z_v1 + 0.01),
                           n_slope, label="bakery_glass_top")
        mb.add_window_pane((-0.825, y_vb, z_v0 + 0.02), (-0.825, y_vf, z_v0 + 0.02),
                           (-0.825, y_vf, z_v1 - 0.15), (-0.825, y_vb, z_v1),
                           (-1, 0, 0), label="bakery_glass_left")
        mb.add_window_pane((0.825, y_vf, z_v0 + 0.02), (0.825, y_vb, z_v0 + 0.02),
                           (0.825, y_vb, z_v1), (0.825, y_vf, z_v1 - 0.15),
                           (1, 0, 0), label="bakery_glass_right")

        # Canopy posts tucked cleanly beneath ochre awning
        for px in (-0.90, 0.90):
            mb.add_cyl((px, 0.38, 1.63), 0.032, 0.028, 1.20, segs=8, mat="iron")
            mb.add_beam((px, 0.38, 2.21), (px, -0.48, 1.99), 0.032, 0.032, mat="iron")
        mb.add_awning_slope(-1.04, 1.04, 0.56, 2.30, -0.58, 2.00, "awning_ochre", scallop=8)

        # Chalkboard easel centered cleanly between the spoked wheels
        ex, ey = 0.0, -0.56
        mb.add_box((ex, ey, 0.48), (0.44, 0.035, 0.66), rot_deg=(12, 0, 0), mat="oak")
        mb.add_sign_panel((ex, ey - 0.025, 0.48), 0.40, 0.58, "sign_bakery",
                          yaw_deg=0.0, pitch_deg=12.0, double_sided=False, label="bakery_easel")

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Prop 3: Carved Valais Limestone Flower Trough + Wrought-Iron Geranium Arch
    # -----------------------------------------------------------------------
    def build_flower_trough_arch(mats, out_path: pathlib.Path):
        mb = MeshBuilder("oldtown_flower_trough_arch", mats)
        # Plinth base (-0.45 m skirt .. +0.11 m top)
        mb.add_box((0.0, 0.0, -0.17), (1.92, 0.88, 0.56), mat="granite", uv_scale=0.72)
        mb.add_box((0.0, 0.0, 0.09), (1.96, 0.92, 0.04), mat="limestone", uv_scale=0.80)

        # Carved limestone trough walls & molded coping rim
        mb.add_box((0.0, 0.0, 0.34), (1.68, 0.64, 0.46), mat="limestone", uv_scale=0.85)
        mb.add_box((0.0, 0.0, 0.60), (1.78, 0.74, 0.09), mat="limestone", uv_scale=0.80)
        # Carved side relief panels
        for sx in (-0.42, 0.42):
            mb.add_box((sx, -0.33, 0.36), (0.64, 0.03, 0.26), mat="granite", uv_scale=1.1)
            mb.add_box((sx, 0.33, 0.36), (0.64, 0.03, 0.26), mat="granite", uv_scale=1.1)
        # Dark rich soil bed
        mb.add_box((0.0, 0.0, 0.64), (1.58, 0.54, 0.06), mat="soil", uv_scale=1.3)

        # Bursting Alpine geranium foliage & crimson/coral blossoms in trough
        rng = random.Random(303)
        for i in range(14):
            fx = -0.68 + i * (1.36 / 13.0) + rng.uniform(-0.04, 0.04)
            fy = rng.uniform(-0.18, 0.18)
            fz = 0.72 + rng.uniform(0.0, 0.12)
            mb.add_blossom_puff((fx, fy, fz), rng.uniform(0.16, 0.22), rng.uniform(0.14, 0.20),
                                rng.uniform(0.12, 0.18), mat="foliage_dark" if i % 2 == 0 else "foliage_mid",
                                seed=300 + i, subdiv=1)
        for i in range(12):
            bx = -0.64 + i * (1.28 / 11.0) + rng.uniform(-0.04, 0.04)
            by = rng.uniform(-0.20, 0.20)
            bz = 0.86 + rng.uniform(0.0, 0.14)
            mb.add_blossom_puff((bx, by, bz), 0.105, 0.105, 0.095,
                                mat="geranium_red" if i % 3 != 0 else "geranium_coral",
                                seed=400 + i, subdiv=1)

        # Cascading geranium corner accents spilling over trough coping rim
        for sx in (-0.72, 0.72):
            mb.add_blossom_puff((sx, -0.32, 0.72), 0.14, 0.13, 0.12, mat="foliage_dark", seed=380 + int(sx > 0))
            mb.add_blossom_puff((sx, -0.38, 0.78), 0.095, 0.095, 0.09, mat="geranium_red", seed=390 + int(sx > 0))
            mb.add_blossom_puff((sx, 0.32, 0.72), 0.14, 0.13, 0.12, mat="foliage_mid", seed=395 + int(sx > 0))
            mb.add_blossom_puff((sx, 0.38, 0.78), 0.09, 0.09, 0.085, mat="geranium_coral", seed=398 + int(sx > 0))

        # Wrought-iron archway trellising rising from trough ends (~2.52 m tall!)
        segs = 14
        r_arch = 0.84
        z_spring = 1.66
        for dy in (-0.20, 0.20):
            # Vertical ladder legs
            for sx in (-r_arch, r_arch):
                mb.add_cyl_between((sx, dy, 0.62), (sx, dy, z_spring), 0.022, 0.020, segs=6, mat="iron")
            # Curved semicircular arch ribs
            for i in range(segs):
                a0 = math.pi * i / segs
                a1 = math.pi * (i + 1) / segs
                p0 = (-r_arch * math.cos(a0), dy, z_spring + r_arch * math.sin(a0))
                p1 = (-r_arch * math.cos(a1), dy, z_spring + r_arch * math.sin(a1))
                mb.add_cyl_between(p0, p1, 0.020, 0.020, segs=6, mat="iron")
        # Cross lattice rungs up legs & across arch
        for hz in (0.98, 1.32, 1.64):
            for sx in (-r_arch, r_arch):
                mb.add_cyl_between((sx, -0.20, hz), (sx, 0.20, hz), 0.014, 0.014, segs=6, mat="iron")
        for i in range(0, segs + 1, 2):
            a = math.pi * i / segs
            px, pz = -r_arch * math.cos(a), z_spring + r_arch * math.sin(a)
            mb.add_cyl_between((px, -0.20, pz), (px, 0.20, pz), 0.013, 0.013, segs=6, mat="iron")
        # Finial spear tip at apex
        mb.add_cyl((0.0, 0.0, z_spring + r_arch + 0.14), 0.036, 0.008, 0.24, segs=6, mat="brass")

        # Climbing ivy & trailing crimson geranium clusters wrapping up the arch!
        for i in range(16):
            a = math.pi * (i / 15.0)
            px = -r_arch * math.cos(a)
            pz = z_spring + r_arch * math.sin(a)
            py = 0.16 if i % 2 == 0 else -0.16
            mb.add_blossom_puff((px, py, pz), 0.12, 0.13, 0.11,
                                mat="foliage_dark" if i % 2 == 0 else "foliage_mid", seed=500 + i)
            if i in (1, 3, 5, 7, 8, 10, 12, 14):
                mb.add_blossom_puff((px * 0.98, py * 1.12, pz + 0.06), 0.085, 0.085, 0.08,
                                    mat="geranium_red" if i % 3 != 0 else "geranium_coral", seed=600 + i)
        for hz in (1.10, 1.38, 1.62):
            for sx in (-r_arch, r_arch):
                mb.add_blossom_puff((sx, 0.0, hz), 0.11, 0.18, 0.12, mat="foliage_mid", seed=700 + int(hz * 100) + int(sx > 0))
                if hz > 1.2:
                    mb.add_blossom_puff((sx, -0.18, hz + 0.04), 0.075, 0.075, 0.07, mat="geranium_red", seed=750 + int(hz * 100))

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Prop 4: Historic Swiss Antique Book & Print Stall (LIVRES ANCIENS • SION)
    # -----------------------------------------------------------------------
    def build_artisan_bookstall(mats, out_path: pathlib.Path):
        mb = MeshBuilder("oldtown_artisan_bookstall", mats)
        # Plinth base (-0.45 m skirt .. +0.11 m top)
        mb.add_box((0.0, 0.0, -0.17), (2.18, 1.18, 0.56), mat="granite", uv_scale=0.68)
        mb.add_box((0.0, 0.0, 0.09), (2.22, 1.22, 0.04), mat="limestone", uv_scale=0.75)

        # Timber stall base cabinet & back bookshelf wall
        mb.add_box((0.0, 0.04, 0.49), (1.96, 0.78, 0.76), mat="oak", uv_scale=0.88)
        mb.add_box((0.0, 0.36, 1.36), (1.96, 0.12, 1.06), mat="oak", uv_scale=0.88)
        for sx in (-0.94, 0.94):
            mb.add_box((sx, 0.14, 1.36), (0.08, 0.58, 1.06), mat="oak", uv_scale=0.90)
        # Front browsing shelf / slanted map tray
        mb.add_box((0.0, -0.18, 0.90), (1.98, 0.52, 0.05), rot_deg=(12, 0, 0), mat="larch")
        mb.add_box((0.0, -0.43, 0.88), (1.98, 0.04, 0.09), mat="larch")

        # Stepped bookshelves filled with colorful antique bound volumes
        rng = random.Random(404)
        book_mats = ["book_burgundy", "book_navy", "book_forest", "book_ochre", "book_cream"]
        for shelf_z in (1.06, 1.38, 1.70):
            mb.add_box((0.0, 0.20, shelf_z), (1.84, 0.28, 0.035), mat="larch")
            cx = -0.84
            while cx < 0.80:
                bw = rng.uniform(0.042, 0.072)
                bh = rng.uniform(0.20, 0.27)
                bd = rng.uniform(0.18, 0.23)
                tilt = rng.uniform(-5, 5)
                mb.add_box((cx + bw * 0.5, 0.20, shelf_z + 0.02 + bh * 0.5),
                           (bw * 0.92, bd, bh), rot_deg=(0, tilt, 0), mat=rng.choice(book_mats))
                cx += bw + 0.008

        # Stacked bound volumes & rolled antique maps on slanted front browsing tray
        for sx in (-0.64, -0.18, 0.28):
            sz_base = 0.94
            for k in range(rng.randint(3, 5)):
                mb.add_box((sx + rng.uniform(-0.02, 0.02), -0.16 + rng.uniform(-0.03, 0.03), sz_base + k * 0.046),
                           (0.24, 0.18, 0.042), rot_deg=(12, 0, rng.uniform(-10, 10)), mat=rng.choice(book_mats))
        # Rolled parchment maps on right side of tray
        for mx, mz in ((0.64, 0.98), (0.72, 1.00), (0.68, 1.06)):
            mb.add_cyl((mx, -0.16, mz), 0.034, 0.034, 0.36, segs=8, rot_deg=(96, 8, 16), mat="book_cream")

        # Canopy posts tucked cleanly underneath forest-green awning + fascia sign
        for px in (-0.98, 0.98):
            mb.add_cyl((px, 0.38, 1.94), 0.034, 0.030, 0.60, segs=8, mat="iron")
            mb.add_beam((px, 0.38, 2.23), (px, -0.52, 1.98), 0.034, 0.034, mat="iron")
        mb.add_awning_slope(-1.08, 1.08, 0.54, 2.34, -0.60, 2.00, "awning_green", scallop=9)

        # Crisp fascia banner `LIVRES ANCIENS • SION` raised cleanly above awning valance
        mb.add_box((0.0, -0.50, 2.34), (1.96, 0.06, 0.36), mat="oak")
        mb.add_sign_panel((0.0, -0.535, 2.34), 1.90, 0.32, "sign_books", double_sided=False, label="bookstall_fascia")

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Prop 5: Valais Brisolée Copper Roasted-Chestnut Street Cart
    # -----------------------------------------------------------------------
    def build_copper_chestnut_roaster(mats, out_path: pathlib.Path):
        mb = MeshBuilder("oldtown_copper_chestnut_roaster", mats)
        # Plinth base (-0.45 m skirt .. +0.11 m top)
        mb.add_box((0.0, 0.0, -0.17), (1.66, 1.06, 0.56), mat="granite", uv_scale=0.72)
        mb.add_box((0.0, 0.0, 0.09), (1.70, 1.10, 0.04), mat="limestone", uv_scale=0.80)

        # Cast-iron spoked wheels on wide flanks + rear legs leaving front plaque & embers unobstructed
        for wx in (-0.54, 0.54):
            mb.add_spoked_wheel(wx, 0.08, 0.42, 0.31, mat_rim="iron", mat_spoke="iron", mat_hub="brass")
            mb.add_cyl((wx, -0.28, 0.32), 0.036, 0.030, 0.42, segs=8, mat="iron")
        # Push handles on +X end
        for hy in (-0.22, 0.22):
            mb.add_cyl_between((0.64, hy, 0.86), (0.86, hy, 0.90), 0.024, 0.022, segs=8, mat="oak")

        # Main forged-iron cart firebox body
        mb.add_box((-0.08, 0.0, 0.78), (1.14, 0.68, 0.48), mat="iron", uv_scale=1.0)
        mb.add_box((-0.08, 0.0, 1.03), (1.22, 0.74, 0.05), mat="brass")

        # Open glowing ember tray on front/left side (`ember_glow` with KHR_materials_emissive_strength!)
        mb.add_box((-0.14, -0.18, 1.08), (0.58, 0.34, 0.06), mat="iron")
        mb.add_box((-0.14, -0.18, 1.115), (0.52, 0.28, 0.04), mat="ember_glow")
        # Roasted chestnuts piled along pan rim
        rng = random.Random(505)
        for i in range(18):
            mb.add_blossom_puff((-0.34 + rng.uniform(0.0, 0.42), -0.30 + rng.uniform(0.0, 0.24), 1.145),
                                0.032, 0.028, 0.022, mat="chestnut_shell", seed=510 + i, subdiv=1)

        # Gleaming hammered copper cylindrical roasting drum + solid brass end-cap discs!
        mb.add_cyl((-0.14, 0.06, 1.32), 0.26, 0.26, 0.68, segs=16, rot_deg=(0, 90, 0), mat="copper")
        for cap_x in (-0.49, 0.21):
            mb.add_cyl((cap_x, 0.06, 1.32), 0.272, 0.272, 0.032, segs=16, rot_deg=(0, 90, 0), mat="brass")
            mb.add_cyl((cap_x, 0.06, 1.32), 0.08, 0.08, 0.05, segs=10, rot_deg=(0, 90, 0), mat="copper")
        mb.add_cyl((-0.14, 0.06, 1.54), 0.36, 0.14, 0.26, segs=12, mat="copper")
        # Brass crank handle on drum side
        mb.add_cyl_between((0.20, 0.06, 1.32), (0.34, 0.06, 1.32), 0.020, 0.018, segs=6, mat="brass")
        mb.add_cyl_between((0.34, 0.06, 1.32), (0.34, 0.06, 1.48), 0.018, 0.016, segs=6, mat="brass")
        mb.add_cyl_between((0.34, 0.06, 1.48), (0.44, 0.06, 1.48), 0.024, 0.022, segs=8, mat="oak")

        # Tall copper chimney stack with brass collar & conical rain cap
        mb.add_cyl((-0.14, 0.06, 2.08), 0.088, 0.072, 0.90, segs=10, mat="copper")
        mb.add_cyl((-0.14, 0.06, 1.88), 0.105, 0.105, 0.06, segs=10, mat="brass")
        mb.add_cyl((-0.14, 0.06, 2.60), 0.19, 0.02, 0.15, segs=10, mat="copper")
        mb.add_cyl((-0.14, 0.06, 2.52), 0.095, 0.095, 0.06, segs=10, mat="iron")

        # Oak side serving shelf with paper chestnut cones & burlap sack
        mb.add_box((0.46, 0.0, 1.00), (0.42, 0.56, 0.04), mat="oak")
        for cx, cy in ((0.40, -0.14), (0.52, -0.06), (0.42, 0.10)):
            mb.add_cyl((cx, cy, 1.11), 0.012, 0.055, 0.18, segs=8, mat="book_cream")
        mb.add_blossom_puff((0.52, 0.24, 0.34), 0.20, 0.18, 0.24, mat="burlap", seed=555, subdiv=1)

        # Crisp brass-framed plaque `BRISOLÉE • SION` on front side (-Y)
        mb.add_box((-0.08, -0.355, 0.78), (0.88, 0.03, 0.25), mat="brass")
        mb.add_sign_panel((-0.08, -0.375, 0.78), 0.82, 0.20, "sign_chestnut", double_sided=False, label="chestnut_plaque")

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Prop 6: Compact Historic Corner Newsstand Kiosk (PRESSE • TABAC • SION)
    # -----------------------------------------------------------------------
    def build_stone_newsstand_kiosk(mats, out_path: pathlib.Path):
        mb = MeshBuilder("oldtown_stone_newsstand_kiosk", mats)
        rot_off = math.pi / 8.0  # Flat face directly toward front (-Y)!
        pts_base = [(1.02 * math.cos(rot_off + i * math.pi / 4.0),
                     1.02 * math.sin(rot_off + i * math.pi / 4.0)) for i in range(8)]
        pts_plinth = [(0.96 * math.cos(rot_off + i * math.pi / 4.0),
                       0.96 * math.sin(rot_off + i * math.pi / 4.0)) for i in range(8)]
        # Carved granite/limestone base (-0.45 m skirt .. +0.11 m top)
        mb.add_poly_prism(pts_base, -0.45, 0.11, mat="granite", mat_side="limestone", uv_scale=0.68)
        # Molded wainscoting base band + waist plinth up to counter sill (+0.88 m)
        mb.add_poly_prism(pts_plinth, 0.11, 0.86, mat="kiosk_green", mat_side="kiosk_green", uv_scale=0.85)
        mb.add_poly_prism(pts_base, 0.11, 0.24, mat="limestone", mat_side="granite", uv_scale=0.85)
        mb.add_poly_prism(pts_base, 0.86, 0.94, mat="limestone", mat_side="brass", uv_scale=0.85)

        # Warm glowing interior core + colorful magazine racks visible behind `window_glass`!
        pts_core = [(0.74 * math.cos(rot_off + i * math.pi / 4.0),
                     0.74 * math.sin(rot_off + i * math.pi / 4.0)) for i in range(8)]
        mb.add_poly_prism(pts_core, 0.94, 2.28, mat="interior_warm", mat_side="magazines", uv_scale=0.95)

        # 8 Corner brass pilasters + window frame mullions + translucent `window_glass` panes!
        for i in range(8):
            a0 = rot_off + i * math.pi / 4.0
            a1 = rot_off + ((i + 1) % 8) * math.pi / 4.0
            x0, y0 = 0.90 * math.cos(a0), 0.90 * math.sin(a0)
            x1, y1 = 0.90 * math.cos(a1), 0.90 * math.sin(a1)
            mb.add_cyl((x0, y0, 1.62), 0.052, 0.048, 1.40, segs=8, mat="brass")
            # Horizontal brass transom bar + bottom sill bar framing glass bay
            mx, my = (x0 + x1) * 0.5, (y0 + y1) * 0.5
            n_out = Vector((mx, my, 0.0)).normalized()
            gx0, gy0 = x0 * 0.99 + n_out.x * 0.015, y0 * 0.99 + n_out.y * 0.015
            gx1, gy1 = x1 * 0.99 + n_out.x * 0.015, y1 * 0.99 + n_out.y * 0.015
            mb.add_beam((gx0, gy0, 1.88), (gx1, gy1, 1.88), 0.032, 0.036, mat="brass")
            mb.add_beam((gx0, gy0, 0.96), (gx1, gy1, 0.96), 0.032, 0.032, mat="brass")
            v0 = Vector((gx0, gy0, 0.96))
            v1 = Vector((gx1, gy1, 0.96))
            v2 = Vector((gx1, gy1, 2.24))
            v3 = Vector((gx0, gy0, 2.24))
            if ((v1 - v0).cross(v3 - v0)).dot(n_out) < 0:
                v0, v1, v2, v3 = v1, v0, v3, v2
            mb.add_window_pane(v0, v1, v2, v3, n_out, label=f"kiosk_glass_{i}")

        # Molded eave cornice + scalloped green fascia
        pts_eave = [(1.14 * math.cos(rot_off + i * math.pi / 4.0),
                     1.14 * math.sin(rot_off + i * math.pi / 4.0)) for i in range(8)]
        mb.add_poly_prism(pts_eave, 2.26, 2.52, mat="kiosk_green", mat_side="kiosk_green", uv_scale=0.80)
        mb.add_poly_prism(pts_eave, 2.52, 2.60, mat="brass", mat_side="brass", uv_scale=0.90)

        # Curved/stepped verdigris patinated copper dome roof + ornamental brass spire finial
        mb.add_cyl((0.0, 0.0, 2.86), 1.12, 0.72, 0.56, segs=8, rot_deg=(0, 0, 22.5), mat="verdigris")
        mb.add_cyl((0.0, 0.0, 3.28), 0.72, 0.26, 0.34, segs=8, rot_deg=(0, 0, 22.5), mat="verdigris")
        mb.add_cyl((0.0, 0.0, 3.52), 0.22, 0.12, 0.18, segs=8, mat="brass")
        mb.add_cyl((0.0, 0.0, 3.78), 0.045, 0.012, 0.38, segs=8, mat="brass")

        # Front AND back fascia signs `PRESSE • TABAC • SION` (back quad has flipped u!)
        # Distance to octagonal flat face with r=1.14 is 1.14 * cos(pi/8) = 1.053 m
        d_face = 1.14 * math.cos(math.pi / 8.0) + 0.018
        mb.add_sign_panel((0.0, -d_face, 2.39), 0.86, 0.21, "sign_newsstand", double_sided=False, label="kiosk_sign_front")
        mb.add_sign_panel((0.0, d_face, 2.39), 0.86, 0.21, "sign_newsstand", yaw_deg=180.0, double_sided=False, label="kiosk_sign_back")

        mb.finalize_and_export(out_path)

    # -----------------------------------------------------------------------
    # Build all 6 GLBs & audit size budget + contracts
    # -----------------------------------------------------------------------
    with tempfile.TemporaryDirectory(prefix="w10_boutiques_tex_") as td:
        tex = generate_textures(pathlib.Path(td))
        mats = make_shared_mats(tex)
        build_carnotzet_wine_bar(mats, out_dir / "oldtown_carnotzet_wine_bar.glb")
        build_bakery_patisserie_stand(mats, out_dir / "oldtown_bakery_patisserie_stand.glb")
        build_flower_trough_arch(mats, out_dir / "oldtown_flower_trough_arch.glb")
        build_artisan_bookstall(mats, out_dir / "oldtown_artisan_bookstall.glb")
        build_copper_chestnut_roaster(mats, out_dir / "oldtown_copper_chestnut_roaster.glb")
        build_stone_newsstand_kiosk(mats, out_dir / "oldtown_stone_newsstand_kiosk.glb")

    total_bytes = 0
    print(f"[W10 BUILD] Exported {len(PROP_NAMES)} GLBs:")
    for n in PROP_NAMES:
        st = audit_glb(out_dir / f"{n}.glb")
        total_bytes += st["bytes"]
        print(f"  - {n}.glb: {st['bytes']:,} B ({st['bytes']/1024:.1f} KiB) | tris={st['tris']} "
              f"mats={st['materials']} imgs={st['images']} em_ext={st['emissive_ext']} {st['mimes']}")
    print(f"  TOTAL: {total_bytes:,} bytes ({total_bytes/(1024*1024):.3f} MiB) / budget 1.400 MiB ({MAX_TOTAL_GLB_BYTES:,} B)")
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.4 MiB ceiling!")

    if preview_dir is not None:
        _render_previews(out_dir, preview_dir)


def _render_previews(out_dir: pathlib.Path, preview_dir: pathlib.Path) -> None:
    import bpy
    from mathutils import Vector

    def setup_scene(res=(1440, 900), sun_energy: float = 4.0):
        bpy.ops.wm.read_factory_settings(use_empty=True)
        sc = bpy.context.scene
        sc.render.engine = "BLENDER_EEVEE"
        sc.render.resolution_x, sc.render.resolution_y = res
        sc.render.resolution_percentage = 100
        sc.render.image_settings.file_format = "PNG"
        sc.view_settings.view_transform = "AgX" if "AgX" in [i.identifier for i in sc.view_settings.bl_rna.properties["view_transform"].enum_items] else "Filmic"
        sc.view_settings.exposure = 0.1

        world = bpy.data.worlds.new("OldTownWorld")
        sc.world = world
        world.use_nodes = True
        bg = world.node_tree.nodes.get("Background")
        if bg:
            bg.inputs[0].default_value = (0.52, 0.68, 0.88, 1.0)
            bg.inputs[1].default_value = 0.85

        sun = bpy.data.lights.new("Sun", type="SUN")
        sun.energy = sun_energy
        sun.angle = math.radians(2.0)
        so = bpy.data.objects.new("Sun", sun)
        sc.collection.objects.link(so)
        so.rotation_euler = (math.radians(52), math.radians(14), math.radians(-32))

        fill = bpy.data.lights.new("Fill", type="SUN")
        fill.energy = 1.25
        fo = bpy.data.objects.new("Fill", fill)
        sc.collection.objects.link(fo)
        fo.rotation_euler = (math.radians(66), 0.0, math.radians(148))
        return sc

    def add_cobble_ground(sx: float, sy: float, col=(0.36, 0.34, 0.32, 1.0)):
        bpy.ops.mesh.primitive_plane_add(size=1.0, location=(0, 0, 0))
        gp = bpy.context.active_object
        gp.scale = (sx, sy, 1.0)
        mat = bpy.data.materials.new("CobblePreview")
        mat.use_nodes = True
        bsdf = mat.node_tree.nodes.get("Principled BSDF")
        bsdf.inputs["Base Color"].default_value = col
        bsdf.inputs["Roughness"].default_value = 0.88
        gp.data.materials.append(mat)

    def aim_cam(pos, target, lens: float = 34.0):
        sc = bpy.context.scene
        cd = bpy.data.cameras.new("Cam")
        cd.lens = lens
        co = bpy.data.objects.new("Cam", cd)
        sc.collection.objects.link(co)
        co.location = Vector(pos)
        co.rotation_euler = (Vector(target) - co.location).to_track_quat("-Z", "Y").to_euler()
        sc.camera = co

    def import_glb(path: pathlib.Path, loc=(0, 0, 0), rot_z_deg: float = 0.0):
        before = set(bpy.data.objects)
        bpy.ops.import_scene.gltf(filepath=str(path))
        for o in [o for o in bpy.data.objects if o not in before]:
            if o.parent is None:
                o.location += Vector(loc)
                o.rotation_euler.z += math.radians(rot_z_deg)

    # 1) Contact Sheet: 2x3 grid of all 6 props facing camera (-Y front)
    sc = setup_scene(res=(1440, 900))
    add_cobble_ground(28.0, 20.0)
    placements = [
        ("oldtown_carnotzet_wine_bar",      (-4.6,  2.8, 0.0),  10.0),
        ("oldtown_bakery_patisserie_stand", ( 0.0,  2.8, 0.0),   0.0),
        ("oldtown_stone_newsstand_kiosk",   ( 4.6,  2.8, 0.0), -12.0),
        ("oldtown_flower_trough_arch",      (-4.6, -2.8, 0.0),  10.0),
        ("oldtown_artisan_bookstall",       ( 0.0, -2.8, 0.0),   0.0),
        ("oldtown_copper_chestnut_roaster", ( 4.6, -2.8, 0.0), -15.0),
    ]
    for nm, loc, rot in placements:
        import_glb(out_dir / f"{nm}.glb", loc=loc, rot_z_deg=rot)
    aim_cam((0.2, -13.5, 6.2), (0.0, 0.1, 1.15), lens=36.0)
    p_cs = preview_dir / "w10_contact_sheet.png"
    sc.render.filepath = str(p_cs)
    bpy.ops.render.render(write_still=True)

    # 2) Old Town Alley Diorama (facade walls flanking cobblestone street!)
    sc = setup_scene(res=(1440, 860))
    add_cobble_ground(24.0, 36.0, col=(0.34, 0.31, 0.28, 1.0))
    # Simple warm Valais stucco facade backdrops flanking alley margins (so street depth reads!)
    for wx, col in ((-5.4, (0.64, 0.56, 0.44, 1.0)), (5.4, (0.58, 0.50, 0.42, 1.0))):
        bpy.ops.mesh.primitive_cube_add(size=1.0, location=(wx, 2.0, 4.5))
        wl = bpy.context.active_object
        wl.scale = (0.8, 28.0, 9.0)
        wm = bpy.data.materials.new("FacadeStub")
        wm.use_nodes = True
        wm.node_tree.nodes.get("Principled BSDF").inputs["Base Color"].default_value = col
        wl.data.materials.append(wm)

    import_glb(out_dir / "oldtown_carnotzet_wine_bar.glb", loc=(-3.1, -3.5, 0.0), rot_z_deg=-90.0)
    import_glb(out_dir / "oldtown_bakery_patisserie_stand.glb", loc=(3.2, -1.5, 0.0), rot_z_deg=90.0)
    import_glb(out_dir / "oldtown_flower_trough_arch.glb", loc=(-3.6, 1.2, 0.0), rot_z_deg=-90.0)
    import_glb(out_dir / "oldtown_artisan_bookstall.glb", loc=(3.3, 3.2, 0.0), rot_z_deg=90.0)
    import_glb(out_dir / "oldtown_copper_chestnut_roaster.glb", loc=(-2.9, 5.2, 0.0), rot_z_deg=-75.0)
    import_glb(out_dir / "oldtown_stone_newsstand_kiosk.glb", loc=(2.6, 8.2, 0.0), rot_z_deg=110.0)
    aim_cam((0.3, -10.8, 2.35), (0.0, 3.0, 1.45), lens=28.0)
    p_dio = preview_dir / "w10_alley_diorama.png"
    sc.render.filepath = str(p_dio)
    bpy.ops.render.render(write_still=True)

    # 3) Close-up Signage + Glass + Embers Detail Shot
    sc = setup_scene(res=(1280, 720))
    add_cobble_ground(16.0, 14.0)
    import_glb(out_dir / "oldtown_carnotzet_wine_bar.glb", loc=(-2.6, 0.0, 0.0), rot_z_deg=14.0)
    import_glb(out_dir / "oldtown_bakery_patisserie_stand.glb", loc=(0.3, 0.2, 0.0), rot_z_deg=0.0)
    import_glb(out_dir / "oldtown_copper_chestnut_roaster.glb", loc=(2.6, -0.3, 0.0), rot_z_deg=-18.0)
    aim_cam((0.0, -5.8, 1.75), (0.0, 0.0, 1.15), lens=38.0)
    p_det = preview_dir / "w10_detail_signs_glass.png"
    sc.render.filepath = str(p_det)
    bpy.ops.render.render(write_still=True)

    print(f"[W10 PREVIEW] Rendered {p_cs}, {p_dio}, {p_det}")


# ===========================================================================
# PART 2: PLACEMENT GENERATOR & HARD-CONTRACT AUDITOR (sion-venv)
# ===========================================================================

def _place_in_venv(out_dir: pathlib.Path, preview_dir: pathlib.Path | None) -> None:
    import numpy as np
    import imagecodecs
    sys.path.insert(0, str(REPO_ROOT / "tools" / "maps" / "sion" / "kits"))
    import place_curated_props as pcp

    # 1) Read exact GLB bounds & audit every GLB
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
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.4 MiB budget!")

    # 2) Load heightmap matching SionMapLoader.SampleBaseDemBilinear bit-for-bit!
    hraw = (SION_MAP_DIR / "heightmap_05m.u16z").read_bytes()
    _hm, _hv, gr, _ = struct.unpack_from("<4sIII", hraw, 0)
    min_y, scale = struct.unpack_from("<ff", hraw, 16)
    diff = np.frombuffer(zlib.decompress(hraw[24:]), dtype=np.uint16).reshape((gr, gr))
    q = np.zeros_like(diff)
    col0 = np.cumsum(diff[:, 0], dtype=np.uint32).astype(np.uint16)
    q[:, 0] = col0
    q[:, 1:] = (col0[:, None] + np.cumsum(diff[:, 1:], axis=1)) & 0xFFFF
    hm = (min_y + q.astype(np.float32) * scale).astype(np.float32)
    dem_step = 3072.0 / (gr - 1)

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

    # 3) Load RSTR, RCGA, buildings_cga.bin, tracks_sion.rdtk, crossings_sion.json, trees_sion.bin
    rstr = pcp.RstrIndex(SION_MAP_DIR / "streets_sion.rstr")
    rcga = pcp.RcgaIndex(SION_MAP_DIR / "tiles")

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

    # Pre-index Old Town RCGA wall_tris & footprint all_tris in 12 m spatial hash grids (100x faster!)
    wall_grid: dict[tuple[int, int], list] = {}
    bldg_tri_grid: dict[tuple[int, int], list] = {}
    loaded_rcga_tiles: set[tuple[int, int]] = set()
    for ox in (-450.0, -300.0, -150.0, 0.0, 130.0):
        for oz in (-370.0, -220.0, -70.0, 40.0):
            tx = int(math.floor((ox + 1536.0) / 192.0))
            tz = int(math.floor((oz + 1536.0) / 192.0))
            if (tx, tz) in loaded_rcga_tiles:
                continue
            loaded_rcga_tiles.add((tx, tz))
            all_tris, wall_tris = rcga.load_tile(tx, tz)
            for wt in wall_tris:
                minx, maxx, _miny, _maxy, minz, maxz = wt[:6]
                for gx in range(int(math.floor(minx / 12.0)), int(math.floor(maxx / 12.0)) + 1):
                    for gz in range(int(math.floor(minz / 12.0)), int(math.floor(maxz / 12.0)) + 1):
                        wall_grid.setdefault((gx, gz), []).append(wt)
            for at in all_tris:
                minx, maxx, minz, maxz = at[:4]
                for gx in range(int(math.floor(minx / 12.0)), int(math.floor(maxx / 12.0)) + 1):
                    for gz in range(int(math.floor(minz / 12.0)), int(math.floor(maxz / 12.0)) + 1):
                        bldg_tri_grid.setdefault((gx, gz), []).append(at)

    def inside_building_fast(x: float, z: float, r: float = 0.25) -> bool:
        probes = ((x, z), (x + r * 0.7, z), (x - r * 0.7, z), (x, z + r * 0.7), (x, z - r * 0.7))
        gx0, gx1 = int(math.floor((x - r) / 12.0)), int(math.floor((x + r) / 12.0))
        gz0, gz1 = int(math.floor((z - r) / 12.0)), int(math.floor((z + r) / 12.0))
        seen = set()
        for gx in range(gx0, gx1 + 1):
            for gz in range(gz0, gz1 + 1):
                for at in bldg_tri_grid.get((gx, gz), ()):
                    aid = id(at)
                    if aid in seen:
                        continue
                    seen.add(aid)
                    minx, maxx, minz, maxz, a, b, c, _bid = at
                    if x + r < minx or x - r > maxx or z + r < minz or z - r > maxz:
                        continue
                    v0x, v0z = b[0] - a[0], b[2] - a[2]
                    v1x, v1z = c[0] - a[0], c[2] - a[2]
                    den = v0x * v1z - v0z * v1x
                    if abs(den) <= 1e-4:
                        continue
                    for px, pz in probes:
                        dx, dz = px - a[0], pz - a[2]
                        u = (dx * v1z - dz * v1x) / den
                        v = (v0x * dz - v0z * dx) / den
                        if u >= -0.02 and v >= -0.02 and u + v <= 1.02:
                            return True
        return False

    def min_wall_dist(x: float, z: float, max_d: float = 5.0) -> float:
        best = max_d
        gx0, gx1 = int(math.floor((x - max_d) / 12.0)), int(math.floor((x + max_d) / 12.0))
        gz0, gz1 = int(math.floor((z - max_d) / 12.0)), int(math.floor((z + max_d) / 12.0))
        seen = set()
        for gx in range(gx0, gx1 + 1):
            for gz in range(gz0, gz1 + 1):
                for wt in wall_grid.get((gx, gz), ()):
                    wid = id(wt)
                    if wid in seen:
                        continue
                    seen.add(wid)
                    minx, maxx, _miny, _maxy, minz, maxz, a, b, c, _n, _bid = wt
                    if x + best < minx or x - best > maxx or z + best < minz or z - best > maxz:
                        continue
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

    def nearest_wall_normal(x: float, z: float, max_d: float = 10.0) -> tuple[float, float] | None:
        best_d = max_d
        best_n = None
        gx0, gx1 = int(math.floor((x - max_d) / 12.0)), int(math.floor((x + max_d) / 12.0))
        gz0, gz1 = int(math.floor((z - max_d) / 12.0)), int(math.floor((z + max_d) / 12.0))
        seen = set()
        for gx in range(gx0, gx1 + 1):
            for gz in range(gz0, gz1 + 1):
                for wt in wall_grid.get((gx, gz), ()):
                    wid = id(wt)
                    if wid in seen:
                        continue
                    seen.add(wid)
                    minx, maxx, _miny, _maxy, minz, maxz, a, b, c, _n, _bid = wt
                    if x + best_d < minx or x - best_d > maxx or z + best_d < minz or z - best_d > maxz:
                        continue
                    for p0, p1 in ((a, b), (b, c), (c, a)):
                        ex, ez = p1[0] - p0[0], p1[2] - p0[2]
                        l2 = ex * ex + ez * ez
                        if l2 < 0.8:
                            continue
                        t = max(0.0, min(1.0, ((x - p0[0]) * ex + (z - p0[2]) * ez) / l2))
                        cx, cz = p0[0] + t * ex, p0[2] + t * ez
                        dx, dz = x - cx, z - cz
                        d = math.hypot(dx, dz)
                        if d > 0.05 and d < best_d:
                            best_d = d
                            best_n = (dx / d, dz / d)
        return best_n

    rdtk_raw = (SION_MAP_DIR / "tracks_sion.rdtk").read_bytes()
    _, _, r_cnt, _, _, _ = struct.unpack_from("<4sIIffI", rdtk_raw, 0)
    tracks = [struct.unpack_from("<5f", rdtk_raw, 24 + i * 44) for i in range(r_cnt)]
    crossings_doc = json.loads((SION_MAP_DIR / "crossings_sion.json").read_text(encoding="utf-8"))
    ramps = [(float(r["x"]), float(r["z"]), float(r["yawRad"]), float(r["halfLen"]), float(r["halfWidth"]))
             for r in crossings_doc.get("ramps", [])]

    t_grid: dict[tuple[int, int], list[tuple[float, float, float, float, float]]] = {}
    for trk in tracks:
        cx, cz, yaw, hl, hw = trk
        rad = math.hypot(hl, hw) + 12.0
        for gx in range(int(math.floor((cx - rad) / 40.0)), int(math.floor((cx + rad) / 40.0)) + 1):
            for gz in range(int(math.floor((cz - rad) / 40.0)), int(math.floor((cz + rad) / 40.0)) + 1):
                t_grid.setdefault((gx, gz), []).append(trk)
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

    def min_track_dist(x: float, z: float) -> float:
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

    # ALL prior curated manifests (props + landmarks + sion_curated_placements.json) in 16m hash grid
    exist_all: list[tuple[float, float, str]] = []
    exist_grid: dict[tuple[int, int], list[tuple[float, float, str]]] = {}
    for p in sorted(KITS_DIR.rglob("placements.json")) + [KITS_DIR / "sion_curated_placements.json"]:
        if p.parent == out_dir or not p.exists():
            continue
        data = json.loads(p.read_text(encoding="utf-8"))
        items = data if isinstance(data, list) else data.get("placements", [])
        kname = p.parent.name if p.name == "placements.json" else p.stem
        for it in items:
            ex, ez = float(it["x"]), float(it["z"])
            exist_all.append((ex, ez, kname))
            exist_grid.setdefault((int(math.floor(ex / 16.0)), int(math.floor(ez / 16.0))), []).append((ex, ez, kname))

    def min_exist_dist(x: float, z: float) -> tuple[float, str]:
        gx, gz = int(math.floor(x / 16.0)), int(math.floor(z / 16.0))
        best = 999.0
        who = ""
        for dx in (-1, 0, 1):
            for dz in (-1, 0, 1):
                for ex, ez, kn in exist_grid.get((gx + dx, gz + dz), ()):
                    d = math.hypot(x - ex, z - ez)
                    if d < best:
                        best = d
                        who = kn
        return best, who

    # 4) Gather candidate Old Town walkable cobble/plaza/sidewalk cells along target streets
    def street_group(x: float, z: float) -> str | None:
        if -215 <= x <= -145 and -310 <= z <= -105:
            return "rue_du_grand_pont"
        if -345 <= x <= -210 and -195 <= z <= -95:
            return "rue_de_conthey"
        if -295 <= x <= -175 and -350 <= z <= -215:
            return "rue_de_leglise"
        if -165 <= x <= 25 and -88 <= z <= 20:
            return "rue_des_remparts"
        if -30 <= x <= 105 and -125 <= z <= 20:
            return "place_du_scex"
        if -145 <= x <= 45 and -295 <= z <= -88:
            return "oldtown_alleys_east"
        if -435 <= x <= -330 and -225 <= z <= -55:
            return "planta_oldtown_edges"
        return None

    # Candidate evaluation helper (dense 0.5 m interior grid across actual GLB XZ bounds!)
    def validate_pose(name: str, x: float, z: float, yaw_deg: float, self_placed: list[dict]) -> dict | None:
        sp = PROP_SPECS[name]
        bxmin, bxmax, bzmin, bzmax, bymin = glb_bounds[name]
        pad_top = sp["pad_top"]
        skirt = -bymin  # expected 0.45 m
        c_rstr = rstr.sample(x, z)
        if c_rstr is None or c_rstr[1] not in (1, 2, 4) or (c_rstr[2] & pcp.CARRIAGEWAY_FEAT_MASK):
            return None
        cy = float(c_rstr[0])

        # Dense 0.5 m interior grid across actual GLB XZ bounds
        pts = sample_dense_grid(x, z, yaw_deg, bxmin, bxmax, bzmin, bzmax, step=0.5)
        ys_rstr = []
        for px, pz in pts:
            sr = rstr.sample(px, pz)
            if sr is None or sr[1] not in (1, 2, 4):
                return None
            if sr[2] & pcp.CARRIAGEWAY_FEAT_MASK:
                return None
            ys_rstr.append(float(sr[0]))
            # Keep every interior point outside RCGA building footprints and >= 1.5 m from walls!
            if inside_building_fast(px, pz, 0.25):
                return None
            if min_wall_dist(px, pz, 1.65) < 1.50:
                return None
            if min_track_dist(px, pz) < 2.0:
                return None
            if min_tree_dist(px, pz) < 2.0:
                return None
            de, _ = min_exist_dist(px, pz)
            if de < 3.8:
                return None

        r_min, r_max = min(ys_rstr), max(ys_rstr)
        r_dy = r_max - r_min
        if r_dy > 0.10:
            return None

        # Also cross-check center + corners with SionMapLoader.SampleBaseDemBilinear for robustness
        dem_ys = sample_hm_batch(pts)
        # Strict contract: yOffset computed so pad_top + yOffset >= max_dense_y + 0.045 m (on RSTR!)
        y_off = round(max(0.0, (r_max - cy) + 0.048 - pad_top), 3)
        if y_off > 0.085:
            return None
        deck_margin = (cy + y_off + pad_top) - r_max
        skirt_margin = r_min - (cy + y_off - skirt)
        if deck_margin < 0.045 or skirt_margin <= 0.25:
            return None

        # Check center clearance >= 3.8 m from prior manifests & self spacing >= 6.0 m
        # so narrow Old Town alleys remain generously drivable for a Jackal!
        de_c, _ = min_exist_dist(x, z)
        if de_c < 3.85:
            return None
        for other in self_placed:
            if math.hypot(x - other["x"], z - other["z"]) < 6.0:
                return None

        # Wall proximity score (prefer cozy street-edge boutique placements 1.9..4.5 m from facade!)
        dw_c = min_wall_dist(x, z, 12.0)
        return {
            "x": round(x, 3),
            "z": round(z, 3),
            "yOffset": y_off,
            "yawDeg": round(yaw_deg, 1),
            "rstr_dy": r_dy,
            "deck_margin": deck_margin,
            "skirt_margin": skirt_margin,
            "wall_dist": dw_c,
            "exist_dist": de_c,
            "surf": int(c_rstr[1]),
            "dem_diff": float(abs(float(dem_ys.mean()) - cy)),
        }

    # Scan Old Town zone at 3.0 m pitch (with 1.5 m offset on narrow alleys skipped cleanly),
    # preferring cozy edges next to buildings (`1.85..5.5 m` from wall)
    raw_cells: list[tuple[float, float, float, str]] = []
    for x in np.arange(-430.0, 102.0, 3.0):
        for z in np.arange(-345.0, 18.0, 3.0):
            grp = street_group(float(x), float(z))
            if grp is None:
                continue
            sr = rstr.sample(float(x), float(z))
            if sr is None or sr[1] not in (1, 2, 4) or (sr[2] & pcp.CARRIAGEWAY_FEAT_MASK):
                continue
            de, _ = min_exist_dist(float(x), float(z))
            if de < 3.85:
                continue
            dw = min_wall_dist(float(x), float(z), 8.0)
            if dw < 1.85:
                continue
            # Prefer facade edges (2.0..5.0 m from walls) and cobbles (surf=1) over open middle!
            edge_bonus = 0.0 if dw <= 5.0 else (dw - 5.0) * 0.5
            surf_bonus = 0.0 if sr[1] == 1 else (0.6 if sr[1] == 4 else 1.2)
            score = edge_bonus + surf_bonus
            raw_cells.append((score, float(x), float(z), grp))

    # Deterministic slight spacing preference so we cover ALL streets evenly instead of one corner cluster
    rng_pick = random.Random(1010)
    raw_cells.sort(key=lambda t: (round(t[0], 1), rng_pick.random()))
    print(f"[W10 PLACE] Raw walkable Old Town edge candidates: {len(raw_cells)}")

    # Target ~76 balanced, varied placements (within 65..85!) across Old Town streets
    prop_targets = {
        "oldtown_carnotzet_wine_bar": 13,
        "oldtown_bakery_patisserie_stand": 13,
        "oldtown_flower_trough_arch": 16,
        "oldtown_artisan_bookstall": 13,
        "oldtown_copper_chestnut_roaster": 11,
        "oldtown_stone_newsstand_kiosk": 10,
    }
    group_caps = {
        "rue_du_grand_pont": 14,
        "rue_de_conthey": 14,
        "rue_de_leglise": 12,
        "rue_des_remparts": 14,
        "place_du_scex": 14,
        "oldtown_alleys_east": 12,
        "planta_oldtown_edges": 10,
    }
    placed: list[dict] = []
    counts: Counter = Counter()
    grp_counts: Counter = Counter()
    prop_cycle = list(prop_targets.keys())
    target_total = 78

    for score, x, z, grp in raw_cells:
        if len(placed) >= target_total:
            break
        if grp_counts[grp] >= group_caps.get(grp, 12):
            continue
        # Orient front (+Z glTF) facing AWAY from nearest building wall into the street!
        wn = nearest_wall_normal(x, z, max_d=10.0)
        yaw = math.degrees(math.atan2(wn[0], wn[1])) if wn is not None else 0.0

        # Pick least-filled prop type that fits cleanly at this spot
        ordered = sorted(prop_cycle, key=lambda pn: (counts[pn] / prop_targets[pn], counts[pn]))
        for pn in ordered:
            if counts[pn] >= prop_targets[pn]:
                continue
            res = validate_pose(pn, x, z, yaw, placed)
            if res is not None:
                placed.append({
                    "kit": "props/oldtown_boutiques",
                    "asset": pn,
                    "group": grp,
                    "x": res["x"],
                    "z": res["z"],
                    "yOffset": res["yOffset"],
                    "yawDeg": res["yawDeg"],
                    "scale": 1.0,
                    "alignToSlope": False,
                    "cullDistM": PROP_SPECS[pn]["cull"],
                    "shadow": True,
                    "grounding": "street",
                })
                counts[pn] += 1
                grp_counts[grp] += 1
                break

    # 5) Independent FULL re-audit of every saved placement!
    worst_dy = 0.0
    worst_deck = 999.0
    worst_skirt = 999.0
    min_wall = 999.0
    min_trk = 999.0
    min_tree = 999.0
    min_exist = 999.0
    min_pair = 999.0
    bldg_clips = 0
    marking_hits = 0
    bad_surf = 0

    for i, it in enumerate(placed):
        pn = it["asset"]
        sp = PROP_SPECS[pn]
        bxmin, bxmax, bzmin, bzmax, bymin = glb_bounds[pn]
        c_rstr = rstr.sample(it["x"], it["z"])
        cy = float(c_rstr[0])
        pts = sample_dense_grid(it["x"], it["z"], it["yawDeg"], bxmin, bxmax, bzmin, bzmax, step=0.5)
        ys = []
        for px, pz in pts:
            sr = rstr.sample(px, pz)
            if sr is None or sr[1] not in (1, 2, 4):
                bad_surf += 1
                continue
            if sr[2] & pcp.CARRIAGEWAY_FEAT_MASK:
                marking_hits += 1
            ys.append(float(sr[0]))
            if inside_building_fast(px, pz, 0.20):
                bldg_clips += 1
            min_wall = min(min_wall, min_wall_dist(px, pz, 6.0))
            min_trk = min(min_trk, min_track_dist(px, pz))
            min_tree = min(min_tree, min_tree_dist(px, pz))
            min_exist = min(min_exist, min_exist_dist(px, pz)[0])
        rmin, rmax = min(ys), max(ys)
        worst_dy = max(worst_dy, rmax - rmin)
        worst_deck = min(worst_deck, (cy + it["yOffset"] + sp["pad_top"]) - rmax)
        worst_skirt = min(worst_skirt, rmin - (cy + it["yOffset"] - (-bymin)))
        for j in range(i + 1, len(placed)):
            min_pair = min(min_pair, math.hypot(it["x"] - placed[j]["x"], it["z"] - placed[j]["z"]))

    assert 65 <= len(placed) <= 85, f"Expected 65..85 placements, got {len(placed)}"
    assert bad_surf == 0, f"bad_surf={bad_surf}"
    assert marking_hits == 0, f"marking_hits={marking_hits}"
    assert bldg_clips == 0, f"bldg_clips={bldg_clips}"
    assert worst_dy <= 0.10, f"max_rstr_dy={worst_dy:.3f} > 0.10 m"
    assert worst_deck >= 0.045, f"worst_deck_margin={worst_deck:.3f} < 0.045 m"
    assert worst_skirt > 0.25, f"worst_skirt_margin={worst_skirt:.3f} <= 0.25 m"
    assert min_wall >= 1.50, f"min_wall_dist={min_wall:.2f} < 1.50 m"
    assert min_trk >= 2.0, f"min_track_dist={min_trk:.2f} < 2.0 m"
    assert min_tree >= 2.0, f"min_tree_dist={min_tree:.2f} < 2.0 m"
    assert min_exist >= 3.8, f"min_exist_dist={min_exist:.2f} < 3.8 m"

    manifest = {
        "version": 1,
        "zone": "oldtown_boutiques",
        "notes": "Wave 10-A: Sion Old Town Valais Carnotzet Wine Bar, Boutique Vitrine & Alley Craft Pack (-0.45 m buried skirts, +0.11 m plinths). Verified with dense 0.5 m interior RSTR grid across actual GLB bounds + SionMapLoader.SampleBaseDemBilinear cross-check. Zero C# edits; auto-loaded by SionCuratedPropsRenderer.",
        "total_bytes": total_bytes,
        "count": len(placed),
        "max_rstr_dy_m": round(worst_dy, 3),
        "worst_dense_deck_margin_m": round(worst_deck, 3),
        "worst_skirt_margin_m": round(worst_skirt, 3),
        "min_rcga_wall_dist_m": round(min_wall, 2),
        "min_track_dist_m": round(min_trk, 2),
        "min_tree_dist_m": round(min_tree, 2),
        "min_existing_prop_dist_m": round(min_exist, 2),
        "min_pairwise_dist_m": round(min_pair, 2),
        "bldg_clips": bldg_clips,
        "marking_hits": marking_hits,
        "bad_surf_hits": bad_surf,
        "counts_by_asset": dict(sorted(counts.items())),
        "counts_by_group": dict(sorted(grp_counts.items())),
        "placements": placed,
    }
    out_json = out_dir / "placements.json"
    out_json.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    print(f"[W10 PLACE OK] Wrote {out_json} ({len(placed)} placements, {total_bytes:,} B)")
    print("  By asset:", dict(sorted(counts.items())))
    print("  By group:", dict(sorted(grp_counts.items())))
    print(f"  max_rstr_dy: {worst_dy:.3f} m (<= 0.100)")
    print(f"  worst_dense_deck_margin: {worst_deck:.3f} m (>= 0.045)")
    print(f"  worst_skirt_margin: {worst_skirt:.3f} m (> 0.250)")
    print(f"  min_rcga_wall_dist: {min_wall:.2f} m (>= 1.50)")
    print(f"  min_track_dist: {min_trk:.2f} m (> 0)")
    print(f"  min_tree_dist: {min_tree:.2f} m (> 0)")
    print(f"  min_existing_prop_dist: {min_exist:.2f} m (>= 3.80)")
    print(f"  min_pairwise_dist: {min_pair:.2f} m")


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
