#!/usr/bin/env python3
"""High-craft Blender 5.3.1 generator & grounded placement builder for Wave 14-A:
Place de la Majorie, Rue des Chateaux & Old Town Medieval Approach Heritage Pack.

Outputs (strictly inside owned paths):
  - assets/kits/sion/props/majorie_chateaux_heritage/majorie_museum_banner_totem.glb
  - assets/kits/sion/props/majorie_chateaux_heritage/chateaux_bronze_statue_plinth.glb
  - assets/kits/sion/props/majorie_chateaux_heritage/valais_carved_stone_bassin.glb
  - assets/kits/sion/props/majorie_chateaux_heritage/medieval_wrought_iron_lantern_post.glb
  - assets/kits/sion/props/majorie_chateaux_heritage/chateaux_stone_planter_railing.glb
  - assets/kits/sion/props/majorie_chateaux_heritage/oldtown_heritage_plaque_lectern.glb
  - assets/kits/sion/props/majorie_chateaux_heritage/placements.json

Hard Contracts:
  - Uncompressed .glb only (zero Draco / meshopt / KTX2, doubleSided=false, zero *_lod1.glb).
  - Embedded JPEG PBR textures only; total GLB footprint strictly <= 1.25 MiB (1,310,720 bytes).
  - Translucent glass/water material strictly untextured & named `window_glass` (alphaMode: BLEND).
  - Warm lantern core uses `KHR_materials_emissive_strength` (`lantern_glow` untextured).
  - Zero `recalc_face_normals` on open graphic quads; back-face UV reads L->R; assert dot > 0.99.
  - Auto-loaded by client/SionCuratedPropsRenderer.cs (zero C# edits).
  - Grounding:
      * Every RSTR placement uses `"grounding": "street"` with dense 0.5 m interior grid audit
        against actual RSTR deck triangle Y (surfaceClass in {1, 2, 4}, flags == 0).
      * pad_top + yOffset - max_rstr_y >= 0.045 m
      * min_rstr_y - (center_rstr_y + yOffset - skirt_depth) > 0.25 m
      * max_rstr_dy <= 0.35 m (small pedestals/lanterns/lecterns), <= 0.30 m (fountains/planters).
      * Only use `"grounding": "terrain"` if rstr_hits == 0 across entire dense footprint.
  - Clearances:
      * 0 buildings_cga.bin / RCGA wall clips (>= 1.50 m from walls)
      * 0 RSTR carriageway/marking hits
      * 0 tracks_sion.rdtk / crossings_sion.json (>= 2.0 m)
      * 0 trees_sion.bin (>= 2.0 m)
      * 0 water pixels
      * >= 3.80 m from ALL prior curated manifests under assets/kits/sion/

Usage:
  1) Build GLBs + beauty & closeup renders (Blender 5.3.1):
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/build_majorie_chateaux_heritage.py -- \\
       --preview-dir <scratch/artist-w14a>

  2) Sample, validate & write placements.json (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_majorie_chateaux_heritage.py --place-only \\
       --preview-dir <scratch/artist-w14a>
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
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "majorie_chateaux_heritage"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.25 * 1024 * 1024)  # 1,310,720 bytes hard ceiling

PROP_NAMES = [
    "majorie_museum_banner_totem",
    "chateaux_bronze_statue_plinth",
    "valais_carved_stone_bassin",
    "medieval_wrought_iron_lantern_post",
    "chateaux_stone_planter_railing",
    "oldtown_heritage_plaque_lectern",
]

PROP_SPECS: dict[str, dict[str, float]] = {
    "majorie_museum_banner_totem":      {"hx": 0.68, "hz": 0.44, "pad_top": 0.14, "skirt": 1.00, "max_dy": 0.35, "cull": 320.0},
    "chateaux_bronze_statue_plinth":      {"hx": 0.96, "hz": 0.96, "pad_top": 0.16, "skirt": 1.20, "max_dy": 0.35, "cull": 360.0},
    "valais_carved_stone_bassin":         {"hx": 1.18, "hz": 0.78, "pad_top": 0.15, "skirt": 1.00, "max_dy": 0.30, "cull": 340.0},
    "medieval_wrought_iron_lantern_post": {"hx": 0.38, "hz": 0.38, "pad_top": 0.14, "skirt": 1.00, "max_dy": 0.35, "cull": 320.0},
    "chateaux_stone_planter_railing":     {"hx": 1.22, "hz": 0.56, "pad_top": 0.15, "skirt": 1.00, "max_dy": 0.30, "cull": 310.0},
    "oldtown_heritage_plaque_lectern":    {"hx": 0.68, "hz": 0.48, "pad_top": 0.14, "skirt": 0.90, "max_dy": 0.35, "cull": 290.0},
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
    for m in gltf.get("materials", []):
        mn = m.get("name", "")
        if "glass" in mn.lower() and mn != "window_glass":
            raise RuntimeError(f"Glass material must be strictly 'window_glass', got '{mn}' in {glb_path.name}")
        if mn == "window_glass":
            if m.get("pbrMetallicRoughness", {}).get("baseColorTexture") is not None:
                raise RuntimeError(f"window_glass must stay untextured in {glb_path.name}")
            if m.get("alphaMode") != "BLEND":
                raise RuntimeError(f"window_glass must have alphaMode=BLEND in {glb_path.name}")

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
    from mathutils import Matrix, Vector
    from PIL import Image, ImageDraw, ImageFont

    out_dir.mkdir(parents=True, exist_ok=True)
    if preview_dir is not None:
        preview_dir.mkdir(parents=True, exist_ok=True)

    # -----------------------------------------------------------------------
    # Fonts & Procedural Tileable JPEG PBR Textures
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
        yy, xx = np.mgrid[0:R, 0:R]

        # 1) Valais warm dressed limestone (plinths, bassin, planters)
        n1 = _tile_fbm(R, [(4, 0.50), (10, 0.30), (24, 0.20)], 201)
        n2 = _tile_fbm(R, [(16, 0.55), (48, 0.45)], 202)
        mortar_y = (yy % 64 < 3).astype(np.float32)
        shift = ((yy // 64) % 2) * 64
        mortar_x = (((xx + shift) % 128) < 3).astype(np.float32)
        mortar = np.maximum(mortar_y, mortar_x)
        stone_h = np.clip(n1 * 0.65 + n2 * 0.35 - mortar * 0.40, 0.0, 1.0)
        tone = 0.74 + (n1 - 0.5) * 0.16 - mortar * 0.24
        limestone = np.stack([
            np.clip(tone * 222 + (n2 - 0.5) * 18, 0, 255),
            np.clip(tone * 210 + (n2 - 0.5) * 14, 0, 255),
            np.clip(tone * 188 + (n2 - 0.5) * 12, 0, 255),
        ], axis=-1).astype(np.uint8)
        tex["limestone"] = {
            "bc": _save_jpg(td, "limestone_bc", limestone, 74),
            "nm": _save_jpg(td, "limestone_nm", _height_to_normal(stone_h, 2.2), 70),
        }

        # 2) Valais cool grey granite (stepped statue monument pedestal)
        gn1 = _tile_fbm(R, [(6, 0.40), (16, 0.35), (40, 0.25)], 211)
        gn2 = _tile_fbm(R, [(32, 0.50), (64, 0.50)], 212)
        speck = (gn2 - 0.5) * 44
        granite = np.stack([
            np.clip(118 + (gn1 - 0.5) * 32 + speck, 0, 255),
            np.clip(119 + (gn1 - 0.5) * 30 + speck, 0, 255),
            np.clip(122 + (gn1 - 0.5) * 28 + speck, 0, 255),
        ], axis=-1).astype(np.uint8)
        tex["granite"] = {
            "bc": _save_jpg(td, "granite_bc", granite, 74),
            "nm": _save_jpg(td, "granite_nm", _height_to_normal(gn1 * 0.6 + gn2 * 0.4, 2.0), 70),
        }

        # 3) Antique patinated bronze with subtle verdigris (statue, totem frame, lion spout)
        bn1 = _tile_fbm(R, [(4, 0.45), (12, 0.35), (28, 0.20)], 221)
        bn2 = _tile_fbm(R, [(16, 0.60), (48, 0.40)], 222)
        verd = np.clip((bn1 - 0.56) * 3.1, 0.0, 1.0) * 0.55
        br_r = (86 + (bn2 - 0.5) * 28) * (1 - verd) + 74 * verd
        br_g = (69 + (bn2 - 0.5) * 22) * (1 - verd) + 128 * verd
        br_b = (48 + (bn2 - 0.5) * 18) * (1 - verd) + 108 * verd
        bronze = np.stack([np.clip(br_r, 0, 255), np.clip(br_g, 0, 255), np.clip(br_b, 0, 255)], axis=-1).astype(np.uint8)
        tex["bronze_patina"] = {
            "bc": _save_jpg(td, "bronze_patina_bc", bronze, 76),
            "nm": _save_jpg(td, "bronze_patina_nm", _height_to_normal(bn1 * 0.5 + bn2 * 0.5, 1.4), 68),
        }

        # 4) Forged wrought iron (lantern post, railings, chains, brackets)
        in1 = _tile_fbm(R, [(8, 0.45), (24, 0.35), (48, 0.20)], 231)
        iron = np.stack([
            np.clip(38 + (in1 - 0.5) * 18, 0, 255),
            np.clip(40 + (in1 - 0.5) * 18, 0, 255),
            np.clip(44 + (in1 - 0.5) * 20, 0, 255),
        ], axis=-1).astype(np.uint8)
        tex["wrought_iron"] = {
            "bc": _save_jpg(td, "wrought_iron_bc", iron, 72),
            "nm": _save_jpg(td, "wrought_iron_nm", _height_to_normal(in1, 1.3), 66),
        }

        # 5) Dark wet basin slate
        sn1 = _tile_fbm(R, [(6, 0.5), (18, 0.3), (36, 0.2)], 241)
        slate = np.stack([
            np.clip(52 + (sn1 - 0.5) * 20, 0, 255),
            np.clip(62 + (sn1 - 0.5) * 20, 0, 255),
            np.clip(68 + (sn1 - 0.5) * 22, 0, 255),
        ], axis=-1).astype(np.uint8)
        tex["slate_wet"] = {"bc": _save_jpg(td, "slate_wet_bc", slate, 70)}

        # 6) Rich dark soil
        dn1 = _tile_fbm(R, [(8, 0.4), (24, 0.35), (48, 0.25)], 251)
        soil = np.stack([
            np.clip(58 + (dn1 - 0.5) * 28, 0, 255),
            np.clip(42 + (dn1 - 0.5) * 20, 0, 255),
            np.clip(30 + (dn1 - 0.5) * 16, 0, 255),
        ], axis=-1).astype(np.uint8)
        tex["soil_dark"] = {"bc": _save_jpg(td, "soil_dark_bc", soil, 68)}

        # 7) Deep alpine ivy & geranium foliage
        fn1 = _tile_fbm(R, [(6, 0.45), (16, 0.35), (36, 0.20)], 261)
        foliage = np.stack([
            np.clip(44 + (fn1 - 0.5) * 24, 0, 255),
            np.clip(92 + (fn1 - 0.5) * 42, 0, 255),
            np.clip(42 + (fn1 - 0.5) * 20, 0, 255),
        ], axis=-1).astype(np.uint8)
        tex["foliage_ivy"] = {"bc": _save_jpg(td, "foliage_ivy_bc", foliage, 72)}

        # 8) Valais red & pink geranium blossoms
        gn_r = _tile_fbm(R, [(8, 0.5), (24, 0.5)], 271)
        ger_red = np.stack([
            np.clip(198 + (gn_r - 0.5) * 48, 0, 255),
            np.clip(34 + (gn_r - 0.5) * 20, 0, 255),
            np.clip(42 + (gn_r - 0.5) * 24, 0, 255),
        ], axis=-1).astype(np.uint8)
        tex["geranium_red"] = {"bc": _save_jpg(td, "geranium_red_bc", ger_red, 70)}

        ger_pink = np.stack([
            np.clip(226 + (gn_r - 0.5) * 30, 0, 255),
            np.clip(102 + (gn_r - 0.5) * 36, 0, 255),
            np.clip(128 + (gn_r - 0.5) * 34, 0, 255),
        ], axis=-1).astype(np.uint8)
        tex["geranium_pink"] = {"bc": _save_jpg(td, "geranium_pink_bc", ger_pink, 70)}

        # -------------------------------------------------------------------
        # Crisp PIL Heritage Signage Graphics
        # -------------------------------------------------------------------

        def _draw_centered(draw, text: str, cx: int, y: int, font, fill):
            bb = draw.textbbox((0, 0), text, font=font)
            tw = bb[2] - bb[0]
            draw.text((cx - tw // 2, y), text, font=font, fill=fill)

        # Sign A: Majorie Museum Exhibition Totem Panel (512 x 768)
        im_t = Image.new("RGB", (512, 768), (28, 30, 34))
        d = ImageDraw.Draw(im_t)
        d.rectangle([18, 18, 494, 750], outline=(182, 152, 92), width=4)
        d.rectangle([30, 30, 482, 738], outline=(90, 82, 66), width=2)
        # Valais red/cream crest block at top
        d.rectangle([196, 56, 256, 146], fill=(176, 28, 36))
        d.rectangle([256, 56, 316, 146], fill=(242, 236, 224))
        # Subtle star dots
        for sy in (78, 102, 126):
            d.ellipse([221, sy - 5, 231, sy + 5], fill=(242, 236, 224))
            d.ellipse([281, sy - 5, 291, sy + 5], fill=(176, 28, 36))
        d.rectangle([196, 56, 316, 146], outline=(182, 152, 92), width=3)

        f_sub = _load_font(22, bold=True, serif=False)
        f_title = _load_font(42, bold=True, serif=True)
        f_title2 = _load_font(27, bold=True, serif=True)
        f_body = _load_font(22, bold=False, serif=False)
        _draw_centered(d, "MUSÉES CANTONAUX", 256, 178, f_sub, (206, 178, 118))
        _draw_centered(d, "DU VALAIS", 256, 208, f_sub, (206, 178, 118))
        d.line([76, 254, 436, 254], fill=(182, 152, 92), width=3)
        _draw_centered(d, "MUSÉE D'ART", 256, 284, f_title, (244, 239, 228))
        _draw_centered(d, "MAJORIE", 256, 338, f_title, (244, 239, 228))
        d.line([156, 404, 356, 404], fill=(176, 28, 36), width=5)
        _draw_centered(d, "ANCIEN PÉNITENCIER", 256, 432, f_title2, (226, 218, 202))
        _draw_centered(d, "Rue des Châteaux · Sion", 256, 492, f_body, (186, 182, 174))

        # Stylized medieval arch & hill silhouette at bottom
        d.polygon([(70, 680), (140, 610), (205, 622), (256, 560), (315, 620), (375, 602), (442, 680)], fill=(48, 50, 56))
        d.rectangle([238, 536, 274, 578], fill=(182, 152, 92))
        d.polygon([(234, 536), (256, 514), (278, 536)], fill=(182, 152, 92))
        d.line([70, 680, 442, 680], fill=(182, 152, 92), width=3)
        _draw_centered(d, "EXPOSITION PERMANENTE", 256, 696, _load_font(18, bold=True), (196, 174, 128))
        tex["sign_majorie_totem"] = {"bc": _save_jpg(td, "sign_majorie_totem", np.array(im_t), 82)}

        # Sign B: Fluttering Vertical Heritage Banner (256 x 640)
        im_b = Image.new("RGB", (256, 640), (148, 24, 32))
        d = ImageDraw.Draw(im_b)
        d.rectangle([12, 12, 244, 628], outline=(238, 224, 192), width=5)
        d.rectangle([22, 22, 234, 618], outline=(194, 158, 92), width=2)
        # Cream top heraldic band with red Valais stars
        d.rectangle([26, 26, 230, 128], fill=(238, 230, 214))
        for cx in (66, 128, 190):
            d.ellipse([cx - 12, 64, cx + 12, 88], fill=(156, 24, 32))
        # Vertical heritage text
        f_ban = _load_font(34, bold=True, serif=True)
        f_ban_s = _load_font(22, bold=True, serif=False)
        _draw_centered(d, "MAJORIE", 128, 176, f_ban, (244, 238, 222))
        d.line([54, 230, 202, 230], fill=(214, 180, 108), width=3)
        _draw_centered(d, "CHÂTEAUX", 128, 256, f_ban_s, (240, 224, 186))
        _draw_centered(d, "DE SION", 128, 290, f_ban_s, (240, 224, 186))
        # Decorative gold cross emblem
        d.rectangle([120, 356, 136, 456], fill=(214, 180, 108))
        d.rectangle([88, 392, 168, 408], fill=(214, 180, 108))
        _draw_centered(d, "VALAIS", 128, 496, f_ban, (244, 238, 222))
        _draw_centered(d, "XIIIe", 128, 550, f_ban_s, (226, 196, 128))
        tex["sign_majorie_banner"] = {"bc": _save_jpg(td, "sign_majorie_banner", np.array(im_b), 82)}

        # Sign C: Bronze Statue Pedestal Plaque (512 x 256)
        im_p = Image.new("RGB", (512, 256), (52, 44, 34))
        d = ImageDraw.Draw(im_p)
        d.rectangle([12, 12, 500, 244], outline=(196, 164, 102), width=5)
        d.rectangle([22, 22, 490, 234], outline=(146, 120, 74), width=2)
        _draw_centered(d, "SION · XIIIe SIÈCLE", 256, 52, _load_font(36, bold=True, serif=True), (232, 204, 138))
        d.line([74, 108, 438, 108], fill=(196, 164, 102), width=3)
        _draw_centered(d, "PLACE DE LA MAJORIE", 256, 128, _load_font(26, bold=True, serif=False), (224, 212, 184))
        _draw_centered(d, "RUE DES CHÂTEAUX", 256, 174, _load_font(22, bold=False, serif=False), (194, 180, 148))
        tex["sign_statue_plaque"] = {"bc": _save_jpg(td, "sign_statue_plaque", np.array(im_p), 82)}

        # Sign D: Old Town Heritage Plaque Lectern (512 x 320)
        im_l = Image.new("RGB", (512, 320), (238, 232, 216))
        d = ImageDraw.Draw(im_l)
        d.rectangle([10, 10, 502, 310], outline=(42, 44, 48), width=6)
        d.rectangle([16, 16, 496, 86], fill=(38, 40, 46))
        d.rectangle([24, 24, 52, 78], fill=(168, 28, 36))
        d.rectangle([52, 24, 80, 78], fill=(242, 236, 224))
        d.text((98, 26), "CITÉ DE SION · PATRIMOINE", font=_load_font(25, bold=True, serif=True), fill=(242, 236, 222))
        d.text((98, 56), "XIIIe SIÈCLE · RUE DES CHÂTEAUX", font=_load_font(16, bold=True), fill=(208, 180, 118))

        # Stylized twin hills silhouette (Valère & Tourbillon)
        d.rectangle([30, 108, 250, 272], fill=(216, 212, 198), outline=(92, 86, 74), width=2)
        d.polygon([(36, 264), (82, 190), (132, 222), (188, 164), (244, 264)], fill=(122, 118, 104))
        d.rectangle([76, 166, 92, 194], fill=(64, 58, 50))
        d.rectangle([180, 134, 198, 168], fill=(64, 58, 50))
        d.polygon([(176, 134), (189, 118), (202, 134)], fill=(156, 42, 38))
        d.text((42, 278), "VALÈRE  ·  TOURBILLON", font=_load_font(15, bold=True), fill=(52, 48, 42))

        # Right side clean heritage info lines
        d.text((272, 112), "MAJORIE", font=_load_font(22, bold=True, serif=True), fill=(148, 24, 32))
        d.text((272, 142), "Château des Évêques", font=_load_font(16, bold=False), fill=(46, 44, 40))
        d.text((272, 166), "Musée d'Art du Valais", font=_load_font(16, bold=False), fill=(46, 44, 40))
        d.line([272, 196, 480, 196], fill=(168, 148, 104), width=2)
        d.text((272, 210), "RUE DU TUNNEL", font=_load_font(18, bold=True, serif=True), fill=(38, 40, 46))
        d.text((272, 236), "Ancien Pénitencier", font=_load_font(16, bold=False), fill=(46, 44, 40))
        d.text((272, 260), "Bassin historique XVIIIe", font=_load_font(16, bold=False), fill=(46, 44, 40))
        tex["sign_heritage_lectern"] = {"bc": _save_jpg(td, "sign_heritage_lectern", np.array(im_l), 82)}

        return tex

    # -----------------------------------------------------------------------
    # Material Library Builders
    # -----------------------------------------------------------------------

    def make_tex_mat(name: str, paths: dict[str, pathlib.Path], metallic: float = 0.0,
                     roughness: float = 0.72, nm_strength: float = 0.65) -> bpy.types.Material:
        mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        nt = mat.node_tree
        nt.nodes.clear()
        out = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])

        img_bc = bpy.data.images.load(str(paths["bc"]), check_existing=False)
        img_bc.pack()
        tex_bc = nt.nodes.new("ShaderNodeTexImage")
        tex_bc.image = img_bc
        nt.links.new(tex_bc.outputs["Color"], bsdf.inputs["Base Color"])

        if "nm" in paths:
            img_nm = bpy.data.images.load(str(paths["nm"]), check_existing=False)
            img_nm.colorspace_settings.name = "Non-Color"
            img_nm.pack()
            tex_nm = nt.nodes.new("ShaderNodeTexImage")
            tex_nm.image = img_nm
            nmap = nt.nodes.new("ShaderNodeNormalMap")
            nmap.inputs["Strength"].default_value = nm_strength
            nt.links.new(tex_nm.outputs["Color"], nmap.inputs["Color"])
            nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])
        return mat

    def make_solid_mat(name: str, rgb: tuple[float, float, float], metallic: float = 0.0,
                       roughness: float = 0.45, alpha: float = 1.0,
                       emission_rgb: tuple[float, float, float] | None = None,
                       emission_strength: float = 0.0) -> bpy.types.Material:
        mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        bsdf = mat.node_tree.nodes.get("Principled BSDF")
        bsdf.inputs["Base Color"].default_value = (rgb[0], rgb[1], rgb[2], alpha)
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        if alpha < 1.0:
            bsdf.inputs["Alpha"].default_value = alpha
            if hasattr(mat, "blend_method"):
                try:
                    mat.blend_method = "BLEND"
                except Exception:
                    pass
        if emission_rgb is not None and emission_strength > 0.0:
            bsdf.inputs["Emission Color"].default_value = (emission_rgb[0], emission_rgb[1], emission_rgb[2], 1.0)
            bsdf.inputs["Emission Strength"].default_value = emission_strength
        return mat

    # -----------------------------------------------------------------------
    # BMesh Geometry Helpers (box-projected UVs + strict outward sign quads)
    # -----------------------------------------------------------------------

    def reset_scene() -> None:
        bpy.ops.wm.read_factory_settings(use_empty=True)

    def create_mesh_obj(name: str, bm: bmesh.types.BMesh, mat: bpy.types.Material,
                        smooth: bool = False, uv_scale: float = 0.55,
                        skip_recalc: bool = False, auto_uv: bool = True) -> bpy.types.Object:
        bmesh.ops.triangulate(bm, faces=bm.faces[:])
        if not skip_recalc:
            bmesh.ops.recalc_face_normals(bm, faces=bm.faces[:])
        if auto_uv:
            uv_layer = bm.loops.layers.uv.verify()
            for f in bm.faces:
                n = f.normal
                ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
                for lp in f.loops:
                    co = lp.vert.co
                    if az >= ax and az >= ay:
                        lp[uv_layer].uv = (co.x * uv_scale, co.y * uv_scale)
                    elif ax >= ay:
                        lp[uv_layer].uv = (co.y * uv_scale, co.z * uv_scale)
                    else:
                        lp[uv_layer].uv = (co.x * uv_scale, co.z * uv_scale)
        mesh = bpy.data.meshes.new(name)
        bm.to_mesh(mesh)
        bm.free()
        for p in mesh.polygons:
            p.use_smooth = smooth
        obj = bpy.data.objects.new(name, mesh)
        obj.data.materials.append(mat)
        bpy.context.scene.collection.objects.link(obj)
        return obj

    def add_box(bm: bmesh.types.BMesh, cx: float, cy: float, z0: float, z1: float,
                hx: float, hy: float, bevel: float = 0.0) -> None:
        m = Matrix.Translation((cx, cy, 0.5 * (z0 + z1))) @ Matrix.Diagonal((2.0 * hx, 2.0 * hy, z1 - z0, 1.0))
        res = bmesh.ops.create_cube(bm, size=1.0, matrix=m)
        if bevel > 0.0:
            vs = res["verts"]
            edges = list({e for v in vs for e in v.link_edges})
            bmesh.ops.bevel(bm, geom=edges, offset=bevel, segments=1, affect="EDGES", clamp_overlap=True)

    def add_cyl(bm: bmesh.types.BMesh, cx: float, cy: float, z0: float, z1: float,
                r0: float, r1: float | None = None, segs: int = 12, cap: bool = True) -> None:
        if r1 is None:
            r1 = r0
        m = Matrix.Translation((cx, cy, 0.5 * (z0 + z1)))
        bmesh.ops.create_cone(bm, cap_ends=cap, cap_tris=True, segments=segs,
                              radius1=r0, radius2=r1, depth=(z1 - z0), matrix=m)

    def add_sphere(bm: bmesh.types.BMesh, cx: float, cy: float, cz: float,
                   rx: float, ry: float, rz: float, segs: int = 10, rings: int = 7) -> None:
        m = Matrix.Translation((cx, cy, cz)) @ Matrix.Diagonal((rx, ry, rz, 1.0))
        bmesh.ops.create_uvsphere(bm, u_segments=segs, v_segments=rings, radius=1.0, matrix=m)

    def add_tube_path(bm: bmesh.types.BMesh, pts: list[Vector], radius: float, segs: int = 6) -> None:
        rings = []
        for i, p in enumerate(pts):
            if i == 0:
                tang = (pts[1] - pts[0]).normalized()
            elif i == len(pts) - 1:
                tang = (pts[-1] - pts[-2]).normalized()
            else:
                tang = (pts[i + 1] - pts[i - 1]).normalized()
            ref = Vector((0, 0, 1)) if abs(tang.z) < 0.9 else Vector((1, 0, 0))
            u = tang.cross(ref).normalized()
            v = tang.cross(u).normalized()
            ring = []
            for s in range(segs):
                a = 2.0 * math.pi * s / segs
                ring.append(bm.verts.new(p + (u * math.cos(a) + v * math.sin(a)) * radius))
            rings.append(ring)
        for i in range(len(rings) - 1):
            r0, r1 = rings[i], rings[i + 1]
            for s in range(segs):
                sn = (s + 1) % segs
                bm.faces.new((r0[s], r0[sn], r1[sn], r1[s]))
        bm.faces.new(list(reversed(rings[0])))
        bm.faces.new(rings[-1])

    def make_sign_quad(name: str, p0: Vector, p1: Vector, p2: Vector, p3: Vector,
                       expected_normal: Vector, mat: bpy.types.Material,
                       uvs: list[tuple[float, float]] | None = None) -> bpy.types.Object:
        """Open single-sided graphic quad with strict outward normal & non-mirrored UV check."""
        bm = bmesh.new()
        uv_layer = bm.loops.layers.uv.verify()
        vs = [bm.verts.new(p) for p in (p0, p1, p2, p3)]
        f = bm.faces.new(vs)
        f.normal_update()
        en = expected_normal.normalized()
        dot = float(f.normal.dot(en))
        if dot < 0.99:
            raise RuntimeError(f"Sign quad '{name}' normal dot={dot:.4f} < 0.99 (got {tuple(f.normal)}, want {tuple(en)})")
        if uvs is None:
            uvs = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
        for lp, uv in zip(f.loops, uvs):
            lp[uv_layer].uv = uv
        return create_mesh_obj(name, bm, mat, smooth=False, skip_recalc=True, auto_uv=False)

    def export_glb(glb_path: pathlib.Path) -> dict[str, Any]:
        bpy.ops.export_scene.gltf(
            filepath=str(glb_path),
            export_format="GLB",
            export_yup=True,
            export_apply=True,
            export_normals=True,
            export_texcoords=True,
            export_materials="EXPORT",
            export_image_format="JPEG",
            export_jpeg_quality=78,
            export_draco_mesh_compression_enable=False,
        )
        return audit_glb(glb_path)

    # -----------------------------------------------------------------------
    # Build All 6 Heritage Assets
    # -----------------------------------------------------------------------

    with tempfile.TemporaryDirectory(prefix="majorie_tex_") as td_str:
        td = pathlib.Path(td_str)
        tex = generate_textures(td)

        def build_mat_set() -> dict[str, bpy.types.Material]:
            return {
                "limestone": make_tex_mat("limestone", tex["limestone"], metallic=0.0, roughness=0.80, nm_strength=0.65),
                "granite": make_tex_mat("granite", tex["granite"], metallic=0.0, roughness=0.72, nm_strength=0.60),
                "bronze_patina": make_tex_mat("bronze_patina", tex["bronze_patina"], metallic=0.78, roughness=0.38, nm_strength=0.45),
                "wrought_iron": make_tex_mat("wrought_iron", tex["wrought_iron"], metallic=0.82, roughness=0.42, nm_strength=0.40),
                "brass_trim": make_solid_mat("brass_trim", (0.76, 0.58, 0.28), metallic=0.88, roughness=0.28),
                "slate_wet": make_tex_mat("slate_wet", tex["slate_wet"], metallic=0.0, roughness=0.22),
                "soil_dark": make_tex_mat("soil_dark", tex["soil_dark"], metallic=0.0, roughness=0.95),
                "foliage_ivy": make_tex_mat("foliage_ivy", tex["foliage_ivy"], metallic=0.0, roughness=0.68),
                "geranium_red": make_tex_mat("geranium_red", tex["geranium_red"], metallic=0.0, roughness=0.62),
                "geranium_pink": make_tex_mat("geranium_pink", tex["geranium_pink"], metallic=0.0, roughness=0.62),
                # Untextured semantic materials
                "window_glass": make_solid_mat("window_glass", (0.72, 0.86, 0.92), metallic=0.05, roughness=0.08, alpha=0.34),
                "lantern_glow": make_solid_mat("lantern_glow", (1.0, 0.82, 0.48), metallic=0.0, roughness=0.20,
                                               emission_rgb=(1.0, 0.72, 0.32), emission_strength=6.5),
                # Crisp graphic sign materials
                "sign_majorie_totem": make_tex_mat("sign_majorie_totem", tex["sign_majorie_totem"], metallic=0.10, roughness=0.40),
                "sign_majorie_banner": make_tex_mat("sign_majorie_banner", tex["sign_majorie_banner"], metallic=0.0, roughness=0.82),
                "sign_statue_plaque": make_tex_mat("sign_statue_plaque", tex["sign_statue_plaque"], metallic=0.72, roughness=0.36),
                "sign_heritage_lectern": make_tex_mat("sign_heritage_lectern", tex["sign_heritage_lectern"], metallic=0.05, roughness=0.42),
            }

        results = []

        # -------------------------------------------------------------------
        # 1) majorie_museum_banner_totem.glb  (pad_top=0.14, skirt=-1.00)
        # -------------------------------------------------------------------
        reset_scene()
        M = build_mat_set()
        bm_stone = bmesh.new()
        add_box(bm_stone, 0.0, 0.0, -1.00, 0.14, 0.50, 0.36, bevel=0.025)  # buried skirt + plinth pad
        add_box(bm_stone, 0.0, 0.0, 0.14, 0.28, 0.44, 0.28, bevel=0.02)
        add_box(bm_stone, 0.0, 0.0, 0.28, 0.35, 0.47, 0.31, bevel=0.015)   # molded cornice
        create_mesh_obj("totem_plinth", bm_stone, M["limestone"])

        bm_br = bmesh.new()
        add_box(bm_br, 0.0, 0.0, 0.35, 2.38, 0.36, 0.075, bevel=0.012)     # sleek vertical bronze monolith
        add_box(bm_br, -0.37, 0.0, 0.35, 2.40, 0.028, 0.088, bevel=0.008)  # side bevel flange L
        add_box(bm_br, 0.37, 0.0, 0.35, 2.40, 0.028, 0.088, bevel=0.008)   # side bevel flange R
        add_box(bm_br, 0.0, 0.0, 2.38, 2.46, 0.41, 0.105, bevel=0.012)     # top cornice cap
        create_mesh_obj("totem_frame", bm_br, M["bronze_patina"])

        bm_bs = bmesh.new()
        add_box(bm_bs, 0.0, 0.0, 2.46, 2.495, 0.38, 0.088, bevel=0.006)
        add_box(bm_bs, 0.0, 0.0, 0.35, 0.39, 0.39, 0.095, bevel=0.006)
        add_sphere(bm_bs, 0.90, 0.0, 2.28, 0.028, 0.028, 0.032, 8, 6)      # banner arm brass finial
        create_mesh_obj("totem_brass", bm_bs, M["brass_trim"], smooth=True)

        # Wrought-iron projecting arm holding vertical fluttering heritage banner
        bm_ir = bmesh.new()
        add_cyl(bm_ir, 0.39, 0.0, 2.26, 2.26, 0.018, 0.018, 8)
        add_tube_path(bm_ir, [Vector((0.38, 0.0, 2.28)), Vector((0.88, 0.0, 2.28))], 0.016, 6)
        add_tube_path(bm_ir, [Vector((0.38, 0.0, 2.02)), Vector((0.46, 0.0, 2.16)), Vector((0.58, 0.0, 2.28))], 0.012, 6)
        add_tube_path(bm_ir, [Vector((0.38, 0.0, 1.32)), Vector((0.88, 0.0, 1.32))], 0.012, 6)
        create_mesh_obj("totem_banner_arm", bm_ir, M["wrought_iron"])

        # Double-sided graphic exhibition panels (+Z front = Blender -Y, -Z back = Blender +Y)
        make_sign_quad("totem_sign_front",
                       Vector((-0.33, -0.078, 0.68)), Vector((0.33, -0.078, 0.68)),
                       Vector((0.33, -0.078, 2.24)), Vector((-0.33, -0.078, 2.24)),
                       Vector((0, -1, 0)), M["sign_majorie_totem"])
        make_sign_quad("totem_sign_back",
                       Vector((0.33, 0.078, 0.68)), Vector((-0.33, 0.078, 0.68)),
                       Vector((-0.33, 0.078, 2.24)), Vector((0.33, 0.078, 2.24)),
                       Vector((0, 1, 0)), M["sign_majorie_totem"])

        # Gently fluttering vertical crimson Valais banner (two back-to-back single-sided ribbons)
        bm_bf = bmesh.new()
        bm_bb = bmesh.new()
        uvf = bm_bf.loops.layers.uv.verify()
        uvb = bm_bb.loops.layers.uv.verify()
        rows = 8
        cols_x = (0.44, 0.86)
        grid_f, grid_b = [], []
        for r in range(rows + 1):
            t = r / rows
            z = 2.26 - t * 0.96
            wave = math.sin(t * math.pi * 1.45) * 0.038 * t
            vf0 = bm_bf.verts.new((cols_x[0], -0.008 + wave, z))
            vf1 = bm_bf.verts.new((cols_x[1], -0.008 + wave * 1.15, z))
            grid_f.append((vf0, vf1, 1.0 - t))
            vb0 = bm_bb.verts.new((cols_x[1], 0.008 + wave * 1.15, z))
            vb1 = bm_bb.verts.new((cols_x[0], 0.008 + wave, z))
            grid_b.append((vb0, vb1, 1.0 - t))
        for r in range(rows):
            a0, a1, va = grid_f[r]
            b0, b1, vb = grid_f[r + 1]
            ff = bm_bf.faces.new((b0, b1, a1, a0))
            for lp, uv in zip(ff.loops, ((0.0, vb), (1.0, vb), (1.0, va), (0.0, va))):
                lp[uvf].uv = uv
            c0, c1, vc = grid_b[r]
            d0, d1, vd = grid_b[r + 1]
            fb = bm_bb.faces.new((d0, d1, c1, c0))
            for lp, uv in zip(fb.loops, ((0.0, vd), (1.0, vd), (1.0, vc), (0.0, vc))):
                lp[uvb].uv = uv
        create_mesh_obj("totem_banner_front", bm_bf, M["sign_majorie_banner"], smooth=True, skip_recalc=True, auto_uv=False)
        create_mesh_obj("totem_banner_back", bm_bb, M["sign_majorie_banner"], smooth=True, skip_recalc=True, auto_uv=False)
        results.append(export_glb(out_dir / "majorie_museum_banner_totem.glb"))

        # -------------------------------------------------------------------
        # 2) chateaux_bronze_statue_plinth.glb  (pad_top=0.16, skirt=-1.20)
        # -------------------------------------------------------------------
        reset_scene()
        M = build_mat_set()
        bm_gr = bmesh.new()
        add_box(bm_gr, 0.0, 0.0, -1.20, 0.16, 0.90, 0.90, bevel=0.025)   # buried granite base + ground step
        add_box(bm_gr, 0.0, 0.0, 0.16, 0.32, 0.72, 0.72, bevel=0.02)     # second step
        add_box(bm_gr, 0.0, 0.0, 0.32, 0.48, 0.56, 0.56, bevel=0.02)     # pedestal plinth foot
        # 4 corner stone bollards
        for sx in (-0.78, 0.78):
            for sy in (-0.78, 0.78):
                add_cyl(bm_gr, sx, sy, 0.16, 0.68, 0.095, 0.075, segs=8)
                add_sphere(bm_gr, sx, sy, 0.70, 0.078, 0.078, 0.068, 8, 5)
        create_mesh_obj("statue_granite", bm_gr, M["granite"])

        bm_ls = bmesh.new()
        add_box(bm_ls, 0.0, 0.0, 0.48, 1.38, 0.46, 0.46, bevel=0.018)    # main limestone shaft
        add_box(bm_ls, 0.0, 0.0, 1.38, 1.50, 0.54, 0.54, bevel=0.02)     # cornice cap
        add_box(bm_ls, 0.0, 0.0, 1.50, 1.58, 0.42, 0.42, bevel=0.015)    # statue plinth pad
        create_mesh_obj("statue_limestone", bm_ls, M["limestone"])

        # Draped catenary forged-iron chains linking the 4 corner bollards
        bm_ch = bmesh.new()
        b_corners = [Vector((-0.78, -0.78, 0.60)), Vector((0.78, -0.78, 0.60)),
                     Vector((0.78, 0.78, 0.60)), Vector((-0.78, 0.78, 0.60))]
        for i in range(4):
            a = b_corners[i]
            b = b_corners[(i + 1) % 4]
            pts = []
            for s in range(9):
                t = s / 8.0
                p = a.lerp(b, t)
                p.z -= math.sin(t * math.pi) * 0.16
                pts.append(p)
            add_tube_path(bm_ch, pts, 0.016, 6)
        create_mesh_obj("statue_chains", bm_ch, M["wrought_iron"])

        # Bronze plaques on front & back of pedestal
        make_sign_quad("statue_plaque_front",
                       Vector((-0.34, -0.464, 0.74)), Vector((0.34, -0.464, 0.74)),
                       Vector((0.34, -0.464, 1.12)), Vector((-0.34, -0.464, 1.12)),
                       Vector((0, -1, 0)), M["sign_statue_plaque"])
        make_sign_quad("statue_plaque_back",
                       Vector((0.34, 0.464, 0.74)), Vector((-0.34, 0.464, 0.74)),
                       Vector((-0.34, 0.464, 1.12)), Vector((0.34, 0.464, 1.12)),
                       Vector((0, 1, 0)), M["sign_statue_plaque"])

        # Sculpted patinated-bronze medieval bishop/knight statue
        bm_st = bmesh.new()
        add_cyl(bm_st, 0.0, 0.0, 1.58, 1.68, 0.31, 0.28, segs=12)        # sculpted base mound
        # Armored legs in slight contrapposto
        add_cyl(bm_st, -0.10, -0.02, 1.68, 2.34, 0.088, 0.095, segs=10)
        add_cyl(bm_st, 0.10, 0.04, 1.68, 2.34, 0.085, 0.092, segs=10)
        # Tunic skirt & flowing medieval mantle/cloak behind
        add_cyl(bm_st, 0.0, 0.02, 1.88, 2.48, 0.27, 0.18, segs=12)
        add_tube_path(bm_st, [Vector((0.0, 0.14, 2.94)), Vector((0.0, 0.20, 2.45)),
                              Vector((0.0, 0.25, 1.85)), Vector((0.0, 0.28, 1.66))], 0.16, 10)
        # Cuirass torso & broad pauldrons
        add_cyl(bm_st, 0.0, 0.0, 2.42, 2.98, 0.18, 0.22, segs=12)
        add_sphere(bm_st, -0.23, 0.0, 2.90, 0.11, 0.11, 0.09, 10, 6)
        add_sphere(bm_st, 0.23, 0.0, 2.90, 0.11, 0.11, 0.09, 10, 6)
        # Arms: right arm raised holding crozier/halberd, left resting on shield
        add_tube_path(bm_st, [Vector((0.23, 0.0, 2.88)), Vector((0.30, -0.08, 2.66)), Vector((0.28, -0.18, 2.58))], 0.058, 8)
        add_tube_path(bm_st, [Vector((-0.23, 0.0, 2.88)), Vector((-0.28, -0.06, 2.60)), Vector((-0.24, -0.14, 2.38))], 0.056, 8)
        # Neck, head & medieval bishop mitre / crested helm
        add_cyl(bm_st, 0.0, 0.0, 2.98, 3.08, 0.075, 0.07, segs=8)
        add_sphere(bm_st, 0.0, -0.02, 3.18, 0.105, 0.115, 0.125, 10, 7)
        add_cyl(bm_st, 0.0, 0.0, 3.24, 3.52, 0.115, 0.022, segs=8)        # tall bishop mitre silhouette
        # Tall bronze crozier / ceremonial halberd staff
        add_tube_path(bm_st, [Vector((0.28, -0.18, 1.66)), Vector((0.29, -0.18, 3.68))], 0.020, 8)
        add_tube_path(bm_st, [Vector((0.29, -0.18, 3.68)), Vector((0.36, -0.18, 3.82)),
                              Vector((0.29, -0.18, 3.92)), Vector((0.20, -0.18, 3.82)),
                              Vector((0.24, -0.18, 3.74))], 0.018, 6)
        # Heraldic Valais heater shield resting on plinth beside left leg
        add_box(bm_st, -0.26, -0.16, 1.72, 2.40, 0.14, 0.032, bevel=0.015)
        create_mesh_obj("statue_bronze_figure", bm_st, M["bronze_patina"], smooth=True)
        results.append(export_glb(out_dir / "chateaux_bronze_statue_plinth.glb"))

        # -------------------------------------------------------------------
        # 3) valais_carved_stone_bassin.glb  (pad_top=0.15, skirt=-1.00)
        # -------------------------------------------------------------------
        reset_scene()
        M = build_mat_set()
        bm_ls = bmesh.new()
        add_box(bm_ls, 0.0, 0.0, -1.00, 0.15, 1.12, 0.72, bevel=0.025)   # buried stone skirt + flagstone curb
        # Hollow rectangular trough walls
        add_box(bm_ls, 0.0, -0.50, 0.15, 0.88, 1.00, 0.12, bevel=0.02)   # front wall
        add_box(bm_ls, 0.0, 0.50, 0.15, 0.88, 1.00, 0.12, bevel=0.02)    # back wall
        add_box(bm_ls, -0.88, 0.0, 0.15, 0.88, 0.12, 0.50, bevel=0.02)   # left wall
        add_box(bm_ls, 0.88, 0.0, 0.15, 0.88, 0.12, 0.50, bevel=0.02)    # right wall
        # Molded coping lip around rim
        add_box(bm_ls, 0.0, -0.50, 0.86, 0.94, 1.05, 0.155, bevel=0.016)
        add_box(bm_ls, 0.0, 0.50, 0.86, 0.94, 1.05, 0.155, bevel=0.016)
        add_box(bm_ls, -0.88, 0.0, 0.86, 0.94, 0.155, 0.50, bevel=0.016)
        add_box(bm_ls, 0.88, 0.0, 0.86, 0.94, 0.155, 0.50, bevel=0.016)
        # Carved raised relief panels on front wall
        add_box(bm_ls, -0.44, -0.625, 0.32, 0.72, 0.28, 0.025, bevel=0.012)
        add_box(bm_ls, 0.44, -0.625, 0.32, 0.72, 0.28, 0.025, bevel=0.012)
        # Tall square carved fountain pillar at center-back
        add_box(bm_ls, 0.0, 0.46, 0.15, 2.08, 0.24, 0.24, bevel=0.02)
        add_box(bm_ls, 0.0, 0.46, 2.06, 2.18, 0.30, 0.30, bevel=0.018)   # capital
        add_cyl(bm_ls, 0.0, 0.46, 2.18, 2.48, 0.15, 0.03, segs=10)       # carved finial pine-cone
        create_mesh_obj("bassin_limestone", bm_ls, M["limestone"])

        # Wet dark-slate basin floor
        bm_sl = bmesh.new()
        add_box(bm_sl, 0.0, 0.0, 0.15, 0.32, 0.78, 0.39)
        create_mesh_obj("bassin_floor_slate", bm_sl, M["slate_wet"])

        # Bronze lion-head rosette & curved spout
        bm_br = bmesh.new()
        add_sphere(bm_br, 0.0, 0.21, 1.46, 0.14, 0.06, 0.14, 12, 8)
        add_sphere(bm_br, 0.0, 0.16, 1.45, 0.075, 0.055, 0.08, 10, 6)
        add_tube_path(bm_br, [Vector((0.0, 0.18, 1.42)), Vector((0.0, 0.02, 1.38)), Vector((0.0, -0.08, 1.31))], 0.024, 8)
        create_mesh_obj("bassin_bronze_spout", bm_br, M["bronze_patina"], smooth=True)

        # Forged iron corner tie bands & bucket rest bars
        bm_ir = bmesh.new()
        for sy in (-0.625, 0.625):
            add_box(bm_ir, 0.0, sy, 0.78, 0.82, 1.01, 0.015)
        add_tube_path(bm_ir, [Vector((0.52, -0.50, 0.96)), Vector((0.52, 0.50, 0.96))], 0.014, 6)
        add_tube_path(bm_ir, [Vector((0.70, -0.50, 0.96)), Vector((0.70, 0.50, 0.96))], 0.014, 6)
        create_mesh_obj("bassin_iron_bars", bm_ir, M["wrought_iron"])

        # Untextured translucent `window_glass` water surface + pouring arc stream
        bm_wa = bmesh.new()
        v0 = bm_wa.verts.new((-0.76, -0.38, 0.79))
        v1 = bm_wa.verts.new((0.76, -0.38, 0.79))
        v2 = bm_wa.verts.new((0.76, 0.38, 0.79))
        v3 = bm_wa.verts.new((-0.76, 0.38, 0.79))
        bm_wa.faces.new((v0, v1, v2, v3))
        add_tube_path(bm_wa, [Vector((0.0, -0.08, 1.31)), Vector((0.0, -0.14, 1.08)), Vector((0.0, -0.17, 0.79))], 0.016, 6)
        create_mesh_obj("bassin_water_glass", bm_wa, M["window_glass"], smooth=True, skip_recalc=True)
        results.append(export_glb(out_dir / "valais_carved_stone_bassin.glb"))

        # -------------------------------------------------------------------
        # 4) medieval_wrought_iron_lantern_post.glb (pad_top=0.14, skirt=-1.00)
        # -------------------------------------------------------------------
        reset_scene()
        M = build_mat_set()
        bm_st = bmesh.new()
        add_cyl(bm_st, 0.0, 0.0, -1.00, 0.14, 0.34, 0.30, segs=8)        # buried curbstone base
        add_cyl(bm_st, 0.0, 0.0, 0.14, 0.32, 0.25, 0.20, segs=8)         # chamfered plinth cap
        create_mesh_obj("lantern_curb_stone", bm_st, M["limestone"])

        bm_ir = bmesh.new()
        add_cyl(bm_ir, 0.0, 0.0, 0.32, 0.44, 0.17, 0.13, segs=8)         # iron pedestal collar
        add_cyl(bm_ir, 0.0, 0.0, 0.44, 1.12, 0.11, 0.085, segs=10)       # lower molded shaft
        add_cyl(bm_ir, 0.0, 0.0, 1.10, 1.18, 0.115, 0.115, segs=10)      # decorative collar ring
        add_cyl(bm_ir, 0.0, 0.0, 1.18, 3.05, 0.068, 0.048, segs=10)      # slender fluted column
        add_cyl(bm_ir, 0.0, 0.0, 3.02, 3.12, 0.092, 0.092, segs=10)      # neck ring
        # Graceful scrollwork bracket ring below lantern
        for a_deg in (0, 90, 180, 270):
            a = math.radians(a_deg)
            ca, sa = math.cos(a), math.sin(a)
            add_tube_path(bm_ir, [
                Vector((ca * 0.05, sa * 0.05, 2.86)),
                Vector((ca * 0.18, sa * 0.18, 2.94)),
                Vector((ca * 0.16, sa * 0.16, 3.12)),
                Vector((ca * 0.12, sa * 0.12, 3.20)),
            ], 0.011, 5)
        # Hexagonal lantern base cup, 6 corner ribs, tiered bell hood, finial spike
        add_cyl(bm_ir, 0.0, 0.0, 3.16, 3.26, 0.11, 0.17, segs=6)
        for s in range(6):
            a = math.radians(s * 60.0)
            ca, sa = math.cos(a), math.sin(a)
            add_tube_path(bm_ir, [
                Vector((ca * 0.165, sa * 0.165, 3.26)),
                Vector((ca * 0.245, sa * 0.245, 3.66)),
            ], 0.012, 5)
        add_cyl(bm_ir, 0.0, 0.0, 3.66, 3.71, 0.28, 0.26, segs=6)         # eaves rim
        add_cyl(bm_ir, 0.0, 0.0, 3.71, 3.92, 0.25, 0.06, segs=6)         # hexagonal pagoda hood
        add_cyl(bm_ir, 0.0, 0.0, 3.92, 4.10, 0.025, 0.008, segs=6)       # top finial spike
        create_mesh_obj("lantern_wrought_iron", bm_ir, M["wrought_iron"])

        # Brass collar accent & finial bead
        bm_bs = bmesh.new()
        add_sphere(bm_bs, 0.0, 0.0, 3.94, 0.042, 0.042, 0.042, 8, 6)
        add_cyl(bm_bs, 0.0, 0.0, 1.13, 1.155, 0.12, 0.12, segs=10)
        create_mesh_obj("lantern_brass", bm_bs, M["brass_trim"], smooth=True)

        # Warm glowing emissive lantern filament core (`KHR_materials_emissive_strength`)
        bm_glw = bmesh.new()
        add_sphere(bm_glw, 0.0, 0.0, 3.47, 0.075, 0.075, 0.105, 8, 6)
        create_mesh_obj("lantern_glow_core", bm_glw, M["lantern_glow"], smooth=True)

        # Untextured translucent `window_glass` hexagonal panes (outward normals)
        bm_gl = bmesh.new()
        for s in range(6):
            a0 = math.radians(s * 60.0)
            a1 = math.radians((s + 1) * 60.0)
            p0 = Vector((math.cos(a0) * 0.158, math.sin(a0) * 0.158, 3.27))
            p1 = Vector((math.cos(a1) * 0.158, math.sin(a1) * 0.158, 3.27))
            p2 = Vector((math.cos(a1) * 0.236, math.sin(a1) * 0.236, 3.65))
            p3 = Vector((math.cos(a0) * 0.236, math.sin(a0) * 0.236, 3.65))
            bm_gl.faces.new((bm_gl.verts.new(p0), bm_gl.verts.new(p1),
                             bm_gl.verts.new(p2), bm_gl.verts.new(p3)))
        create_mesh_obj("lantern_window_glass", bm_gl, M["window_glass"], smooth=False, skip_recalc=True)
        results.append(export_glb(out_dir / "medieval_wrought_iron_lantern_post.glb"))

        # -------------------------------------------------------------------
        # 5) chateaux_stone_planter_railing.glb  (pad_top=0.15, skirt=-1.00)
        # -------------------------------------------------------------------
        reset_scene()
        M = build_mat_set()
        bm_ls = bmesh.new()
        add_box(bm_ls, 0.0, 0.0, -1.00, 0.15, 1.18, 0.50, bevel=0.025)   # buried skirt + base pad
        add_box(bm_ls, 0.0, 0.0, 0.15, 0.62, 0.68, 0.36, bevel=0.022)    # central limestone trough
        add_box(bm_ls, 0.0, 0.0, 0.60, 0.69, 0.75, 0.42, bevel=0.018)    # molded coping rim
        # Side stone piers supporting heritage railing panels
        for sx in (-1.06, 1.06):
            add_box(bm_ls, sx, 0.0, 0.15, 0.38, 0.11, 0.18, bevel=0.015)
        create_mesh_obj("planter_limestone", bm_ls, M["limestone"])

        # Rich dark soil bed inside trough
        bm_so = bmesh.new()
        add_box(bm_so, 0.0, 0.0, 0.62, 0.68, 0.63, 0.31)
        create_mesh_obj("planter_soil", bm_so, M["soil_dark"])

        # Forged wrought-iron flanking railing panels with S-scroll accents
        bm_ir = bmesh.new()
        for side in (-1.0, 1.0):
            x_in = side * 0.72
            x_out = side * 1.12
            xm = 0.5 * (x_in + x_out)
            add_box(bm_ir, x_out, 0.0, 0.38, 1.16, 0.028, 0.028, bevel=0.005)  # end post
            add_box(bm_ir, x_in, 0.0, 0.64, 1.14, 0.024, 0.024, bevel=0.005)   # inner post
            add_tube_path(bm_ir, [Vector((x_in, 0.0, 1.06)), Vector((x_out, 0.0, 1.06))], 0.018, 6)
            add_tube_path(bm_ir, [Vector((x_in, 0.0, 0.68)), Vector((x_out, 0.0, 0.68))], 0.014, 6)
            add_tube_path(bm_ir, [Vector((xm, 0.0, 0.68)), Vector((xm, 0.0, 1.06))], 0.012, 6)
            # Decorative diagonal scroll curve
            add_tube_path(bm_ir, [
                Vector((x_in + side * 0.04, 0.0, 0.72)),
                Vector((xm, 0.0, 0.88)),
                Vector((x_out - side * 0.04, 0.0, 1.02)),
            ], 0.010, 5)
        create_mesh_obj("planter_railings", bm_ir, M["wrought_iron"])

        bm_bs = bmesh.new()
        for sx in (-1.12, 1.12):
            add_sphere(bm_bs, sx, 0.0, 1.19, 0.036, 0.036, 0.048, 8, 6)
        create_mesh_obj("planter_brass_finials", bm_bs, M["brass_trim"], smooth=True)

        # Lush alpine geranium foliage mound & cascading trailing ivy vines
        rng = random.Random(1401)
        bm_fol = bmesh.new()
        for i in range(36):
            fx = rng.uniform(-0.62, 0.62)
            fy = rng.uniform(-0.29, 0.29)
            fz = 0.72 + rng.uniform(0.0, 0.16)
            add_sphere(bm_fol, fx, fy, fz, rng.uniform(0.09, 0.14), rng.uniform(0.09, 0.14), rng.uniform(0.06, 0.10), 7, 5)
        # Trailing ivy cascades: clusters of overlapping leaf medallions draping naturally over rim
        for sx in (-0.54, -0.34, -0.14, 0.08, 0.28, 0.50):
            for sy_dir in (-1.0, 1.0):
                n_leaves = rng.randint(4, 6)
                lx = sx
                for k in range(n_leaves):
                    t = k / max(1, n_leaves - 1)
                    lx += rng.uniform(-0.025, 0.025)
                    ly = sy_dir * (0.37 + 0.08 * math.sin(t * 1.4))
                    lz = 0.70 - t * rng.uniform(0.28, 0.42)
                    add_sphere(bm_fol, lx, ly, lz,
                               rng.uniform(0.048, 0.072), rng.uniform(0.032, 0.048), rng.uniform(0.048, 0.070), 6, 4)
        create_mesh_obj("planter_foliage", bm_fol, M["foliage_ivy"], smooth=True)

        # Dense red & pink Valais geranium blossom clusters (smaller florets grouped in umbels)
        bm_red = bmesh.new()
        bm_pnk = bmesh.new()
        for i in range(28):
            bx = rng.uniform(-0.58, 0.58)
            by = rng.uniform(-0.26, 0.26)
            bz = 0.85 + rng.uniform(0.0, 0.14)
            target = bm_red if i % 2 == 0 else bm_pnk
            add_sphere(target, bx, by, bz, rng.uniform(0.038, 0.060), rng.uniform(0.038, 0.060), rng.uniform(0.034, 0.052), 6, 4)
        create_mesh_obj("planter_geranium_red", bm_red, M["geranium_red"], smooth=True)
        create_mesh_obj("planter_geranium_pink", bm_pnk, M["geranium_pink"], smooth=True)
        results.append(export_glb(out_dir / "chateaux_stone_planter_railing.glb"))

        # -------------------------------------------------------------------
        # 6) oldtown_heritage_plaque_lectern.glb  (pad_top=0.14, skirt=-0.90)
        # -------------------------------------------------------------------
        reset_scene()
        M = build_mat_set()
        bm_ls = bmesh.new()
        add_box(bm_ls, 0.0, 0.0, -0.90, 0.14, 0.64, 0.42, bevel=0.022)   # buried skirt + cobble-flush flagstone plinth
        create_mesh_obj("lectern_plinth", bm_ls, M["limestone"])

        # Cast-bronze lectern pedestal + angled desk tray (facing -Y front = glTF +Z)
        bm_br = bmesh.new()
        add_box(bm_br, 0.0, 0.0, 0.14, 0.24, 0.18, 0.14, bevel=0.015)
        add_cyl(bm_br, 0.0, 0.0, 0.24, 0.96, 0.062, 0.050, segs=10)
        add_cyl(bm_br, 0.0, 0.0, 0.94, 1.00, 0.082, 0.082, segs=10)
        # Angled bronze plaque housing: tilted 35 deg toward -Y viewer
        tilt = math.radians(35.0)
        m_tray = (Matrix.Translation((0.0, -0.02, 1.04))
                  @ Matrix.Rotation(tilt, 4, "X")
                  @ Matrix.Diagonal((0.68, 0.44, 0.045, 1.0)))
        res = bmesh.ops.create_cube(bm_br, size=1.0, matrix=m_tray)
        bmesh.ops.bevel(bm_br, geom=list({e for v in res["verts"] for e in v.link_edges}),
                        offset=0.010, segments=1, affect="EDGES", clamp_overlap=True)
        create_mesh_obj("lectern_bronze", bm_br, M["bronze_patina"])

        # Crisp angled historic-site graphic quad (tilted 35 deg toward -Y viewer!)
        m_rot = Matrix.Translation((0.0, -0.02, 1.04)) @ Matrix.Rotation(tilt, 4, "X")
        p0 = m_rot @ Vector((-0.31, -0.195, 0.025))
        p1 = m_rot @ Vector((0.31, -0.195, 0.025))
        p2 = m_rot @ Vector((0.31, 0.195, 0.025))
        p3 = m_rot @ Vector((-0.31, 0.195, 0.025))
        n_exp = (Matrix.Rotation(tilt, 3, "X") @ Vector((0.0, 0.0, 1.0))).normalized()
        make_sign_quad("lectern_sign_plate", p0, p1, p2, p3, n_exp, M["sign_heritage_lectern"])

        # Flanking cast-iron heritage bollard pair with brass collar rings
        bm_ir = bmesh.new()
        bm_bs = bmesh.new()
        for sx in (-0.50, 0.50):
            add_cyl(bm_ir, sx, 0.0, 0.14, 0.24, 0.095, 0.080, segs=10)
            add_cyl(bm_ir, sx, 0.0, 0.24, 0.86, 0.068, 0.056, segs=10)
            add_sphere(bm_ir, sx, 0.0, 0.89, 0.060, 0.060, 0.055, 10, 6)
            add_cyl(bm_bs, sx, 0.0, 0.72, 0.755, 0.066, 0.066, segs=10)
        create_mesh_obj("lectern_bollards", bm_ir, M["wrought_iron"])
        create_mesh_obj("lectern_bollard_rings", bm_bs, M["brass_trim"], smooth=True)
        results.append(export_glb(out_dir / "oldtown_heritage_plaque_lectern.glb"))

    total_bytes = sum(r["bytes"] for r in results)
    print(f"[W14-A BUILD] Exported {len(results)} GLBs, total={total_bytes:,} B ({total_bytes / (1024 * 1024):.3f} MiB / 1.250 MiB limit)")
    for r in results:
        print(f"  - {r['name']}.glb: {r['bytes']:,} B, {r['tris']} tris, {r['materials']} mats, {r['images']} imgs, emissive={r['emissive_ext']}")
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.25 MiB budget ({MAX_TOTAL_GLB_BYTES:,})!")

    # -----------------------------------------------------------------------
    # Beauty Lineup & Closeup Signage/Lantern Renders (OUTSIDE repo!)
    # -----------------------------------------------------------------------
    if preview_dir is not None:
        _render_previews(out_dir, preview_dir)


def _render_previews(out_dir: pathlib.Path, preview_dir: pathlib.Path) -> None:
    import bpy
    from mathutils import Vector

    def setup_scene(res_x: int = 1280, res_y: int = 720, samples: int = 24):
        bpy.ops.wm.read_factory_settings(use_empty=True)
        sc = bpy.context.scene
        sc.render.engine = "BLENDER_EEVEE"
        sc.render.resolution_x = res_x
        sc.render.resolution_y = res_y
        sc.render.resolution_percentage = 100
        if hasattr(sc, "eevee") and hasattr(sc.eevee, "taa_render_samples"):
            sc.eevee.taa_render_samples = samples
        sc.view_settings.view_transform = "AgX"

        world = bpy.data.worlds.new("W14AWorld")
        sc.world = world
        world.use_nodes = True
        bg = world.node_tree.nodes.get("Background")
        bg.inputs["Color"].default_value = (0.58, 0.69, 0.84, 1.0)
        bg.inputs["Strength"].default_value = 0.9

        # Golden Valais late-afternoon sun
        sun_d = bpy.data.lights.new("Sun", type="SUN")
        sun_d.energy = 3.6
        sun_d.color = (1.0, 0.94, 0.84)
        sun_o = bpy.data.objects.new("Sun", sun_d)
        sun_o.rotation_euler = (0.85, 0.25, -0.58)
        sc.collection.objects.link(sun_o)

        # Warm fill
        fill_d = bpy.data.lights.new("Fill", type="AREA")
        fill_d.energy = 140.0
        fill_d.size = 6.0
        fill_d.color = (0.82, 0.89, 1.0)
        fill_o = bpy.data.objects.new("Fill", fill_d)
        fill_o.location = (4.0, -5.0, 4.5)
        sc.collection.objects.link(fill_o)

        # Cobble street studio floor at Z=0 so buried skirts sit cleanly below ground
        bpy.ops.mesh.primitive_plane_add(size=28.0, location=(0.0, 0.0, 0.0))
        fl = bpy.context.active_object
        fm = bpy.data.materials.new("CobbleFloor")
        fm.use_nodes = True
        fbsdf = fm.node_tree.nodes.get("Principled BSDF")
        fbsdf.inputs["Base Color"].default_value = (0.34, 0.32, 0.29, 1.0)
        fbsdf.inputs["Roughness"].default_value = 0.86
        fl.data.materials.append(fm)
        return sc

    def import_glb(path: pathlib.Path, loc: tuple[float, float, float], rot_z_deg: float = 0.0):
        before = set(bpy.context.scene.objects)
        bpy.ops.import_scene.gltf(filepath=str(path))
        new_objs = [o for o in bpy.context.scene.objects if o not in before]
        root = bpy.data.objects.new(f"grp_{path.stem}", None)
        bpy.context.scene.collection.objects.link(root)
        root.location = loc
        root.rotation_euler = (0.0, 0.0, math.radians(rot_z_deg))
        for o in new_objs:
            if o.parent is None:
                o.parent = root
        return root

    def aim_cam(loc, target, lens: float = 38.0):
        cam_d = bpy.data.cameras.new("Cam")
        cam_d.lens = lens
        cam_o = bpy.data.objects.new("Cam", cam_d)
        cam_o.location = Vector(loc)
        d = Vector(target) - cam_o.location
        cam_o.rotation_euler = d.to_track_quat("-Z", "Y").to_euler()
        bpy.context.scene.collection.objects.link(cam_o)
        bpy.context.scene.camera = cam_o

    # 1) Full 6-asset heritage beauty lineup
    sc = setup_scene(1440, 760, samples=24)
    layout = [
        ("majorie_museum_banner_totem.glb", (-4.8, 0.0, 0.0), 12.0),
        ("chateaux_bronze_statue_plinth.glb", (-2.6, 0.4, 0.0), 6.0),
        ("valais_carved_stone_bassin.glb", (0.0, 0.2, 0.0), -6.0),
        ("medieval_wrought_iron_lantern_post.glb", (2.1, -0.3, 0.0), 0.0),
        ("chateaux_stone_planter_railing.glb", (4.0, 0.3, 0.0), -10.0),
        ("oldtown_heritage_plaque_lectern.glb", (6.2, -0.1, 0.0), -14.0),
    ]
    for fn, loc, rz in layout:
        import_glb(out_dir / fn, loc, rz)
    aim_cam((0.7, -14.2, 2.75), (0.65, 0.0, 1.55), lens=34.0)
    p_beauty = preview_dir / "w14a_beauty_lineup.png"
    sc.render.filepath = str(p_beauty)
    bpy.ops.render.render(write_still=True)

    # 2) Closeup signage, statue plaque & glowing lantern glass check
    sc = setup_scene(1280, 720, samples=24)
    import_glb(out_dir / "majorie_museum_banner_totem.glb", (-1.55, 0.0, 0.0), 8.0)
    import_glb(out_dir / "oldtown_heritage_plaque_lectern.glb", (0.25, -0.45, 0.0), 0.0)
    import_glb(out_dir / "chateaux_bronze_statue_plinth.glb", (1.95, 0.45, 0.0), -8.0)
    aim_cam((0.1, -4.4, 1.55), (0.15, 0.0, 1.18), lens=40.0)
    p_signs = preview_dir / "w14a_closeup_signs.png"
    sc.render.filepath = str(p_signs)
    bpy.ops.render.render(write_still=True)

    # 3) Closeup fountain water + glowing lantern + geranium planter
    sc = setup_scene(1280, 720, samples=24)
    import_glb(out_dir / "valais_carved_stone_bassin.glb", (-1.2, 0.0, 0.0), 12.0)
    import_glb(out_dir / "chateaux_stone_planter_railing.glb", (1.55, 0.1, 0.0), -10.0)
    import_glb(out_dir / "medieval_wrought_iron_lantern_post.glb", (0.35, 0.9, 0.0), 0.0)
    aim_cam((0.1, -5.2, 1.95), (0.1, 0.1, 1.15), lens=38.0)
    p_detail = preview_dir / "w14a_closeup_fountain_lantern.png"
    sc.render.filepath = str(p_detail)
    bpy.ops.render.render(write_still=True)

    print(f"[W14-A PREVIEW] Rendered {p_beauty}, {p_signs}, {p_detail}")


# ===========================================================================
# PART 2: PLACEMENT GENERATOR & HARD-CONTRACT AUDITOR (sion-venv)
# ===========================================================================

def _place_in_venv(out_dir: pathlib.Path, preview_dir: pathlib.Path | None) -> None:
    import numpy as np
    from PIL import Image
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
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.25 MiB budget!")

    # 2) Heightmap (zigzag-decoded matching SionMapLoader.SampleBaseDemBilinear)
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

    # Water mask check via terrain_surface_mask.png (blue-dominant / channel mask check)
    surf_mask_path = SION_MAP_DIR / "terrain_surface_mask.png"
    surf_mask = np.array(Image.open(surf_mask_path)) if surf_mask_path.exists() else None
    sm_h, sm_w = (surf_mask.shape[0], surf_mask.shape[1]) if surf_mask is not None else (0, 0)

    def is_water_pixel(x: float, z: float) -> bool:
        if surf_mask is None:
            return False
        u = int(max(0, min(sm_w - 1, round((x + 1536.0) / 3072.0 * (sm_w - 1)))))
        v = int(max(0, min(sm_h - 1, round((z + 1536.0) / 3072.0 * (sm_h - 1)))))
        px = surf_mask[v, u]
        if np.ndim(px) == 0:
            return False
        # In terrain_surface_mask RGB/RGBA, check if channel 2 (blue/water) dominates
        return int(px[2]) > 140 and int(px[2]) > int(px[0]) + 40 and int(px[2]) > int(px[1]) + 25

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

    # 3) Load RSTR, RCGA, tracks_sion.rdtk, crossings_sion.json, trees_sion.bin
    rstr = pcp.RstrIndex(SION_MAP_DIR / "streets_sion.rstr")
    rcga = pcp.RcgaIndex(SION_MAP_DIR / "tiles")

    wall_grid: dict[tuple[int, int], list] = {}
    bldg_tri_grid: dict[tuple[int, int], list] = {}
    loaded_rcga_tiles: set[tuple[int, int]] = set()
    for ox in range(-320, 321, 128):
        for oz in range(-480, 32, 128):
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

    def nearest_wall_normal(x: float, z: float, max_d: float = 12.0) -> tuple[float, float] | None:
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

    t_grid: dict[tuple[int, int], list] = {}
    for trk in tracks:
        cx, cz, yaw, hl, hw = trk
        rad = math.hypot(hl, hw) + 12.0
        for gx in range(int(math.floor((cx - rad) / 40.0)), int(math.floor((cx + rad) / 40.0)) + 1):
            for gz in range(int(math.floor((cz - rad) / 40.0)), int(math.floor((cz + rad) / 40.0)) + 1):
                t_grid.setdefault((gx, gz), []).append(trk)
    rmp_grid: dict[tuple[int, int], list] = {}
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

    # ALL prior curated manifests under assets/kits/sion/ (props + landmarks + root)
    exist_grid: dict[tuple[int, int], list[tuple[float, float, str]]] = {}
    for p in sorted(KITS_DIR.rglob("placements.json")) + [KITS_DIR / "sion_curated_placements.json"]:
        if p.parent == out_dir or not p.exists():
            continue
        data = json.loads(p.read_text(encoding="utf-8"))
        items = data if isinstance(data, list) else data.get("placements", [])
        kname = p.parent.name if p.name == "placements.json" else p.stem
        for it in items:
            ex, ez = float(it["x"]), float(it["z"])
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

    # Historic upper Old Town streetscape groups across x in [-260, +260], z in [-420, -40]
    def street_group(x: float, z: float) -> str | None:
        if -120 <= x <= 80 and -420 <= z <= -265:
            return "rue_des_chateaux_majorie"
        if 80 < x <= 260 and -420 <= z <= -225:
            return "rue_du_tunnel_approach"
        if -260 <= x < -120 and -420 <= z <= -265:
            return "rue_de_la_cathedrale"
        if -165 <= x <= 60 and -130 <= z <= -40:
            return "rue_des_remparts_upper"
        if 60 < x <= 260 and -225 < z <= -40:
            return "valere_approach_east"
        if -260 <= x <= 60 and -265 < z < -130:
            return "oldtown_medieval_plazas"
        return None

    def validate_pose(name: str, x: float, z: float, yaw_deg: float, self_placed: list[dict]) -> dict | None:
        sp = PROP_SPECS[name]
        bxmin, bxmax, bzmin, bzmax, bymin = glb_bounds[name]
        pad_top = sp["pad_top"]
        skirt = -bymin
        max_dy_lim = sp["max_dy"]

        c_rstr = rstr.sample(x, z)
        if c_rstr is None or c_rstr[1] not in (1, 2, 4) or c_rstr[2] != 0:
            return None
        cy = float(c_rstr[0])

        pts = sample_dense_grid(x, z, yaw_deg, bxmin, bxmax, bzmin, bzmax, step=0.5)
        ys_rstr = []
        for px, pz in pts:
            if is_water_pixel(px, pz):
                return None
            sr = rstr.sample(px, pz)
            if sr is None or sr[1] not in (1, 2, 4) or sr[2] != 0:
                return None
            ys_rstr.append(float(sr[0]))
            if inside_building_fast(px, pz, 0.25):
                return None
            if min_wall_dist(px, pz, 1.65) < 1.50:
                return None
            if min_track_dist(px, pz) < 2.0:
                return None
            if min_tree_dist(px, pz) < 2.0:
                return None
            de, _ = min_exist_dist(px, pz)
            if de < 3.80:
                return None

        r_min, r_max = min(ys_rstr), max(ys_rstr)
        r_dy = r_max - r_min
        if r_dy > max_dy_lim:
            return None

        # Compute yOffset so pad_top + yOffset >= r_max + 0.048 m (strictly >= 0.045 m margin!)
        y_off = round(max(0.0, (r_max - cy) + 0.048 - pad_top), 3)
        deck_margin = (cy + y_off + pad_top) - r_max
        skirt_margin = r_min - (cy + y_off - skirt)
        if deck_margin < 0.045 or skirt_margin <= 0.25:
            return None

        de_c, _ = min_exist_dist(x, z)
        if de_c < 3.85:
            return None
        for other in self_placed:
            if math.hypot(x - other["x"], z - other["z"]) < 7.0:
                return None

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
        }

    # Scan target upper Old Town heritage belt at 3.5 m pitch
    raw_cells: list[tuple[float, float, float, str]] = []
    for x in np.arange(-258.0, 259.0, 3.5):
        for z in np.arange(-418.0, -42.0, 3.5):
            grp = street_group(float(x), float(z))
            if grp is None:
                continue
            if is_water_pixel(float(x), float(z)):
                continue
            sr = rstr.sample(float(x), float(z))
            if sr is None or sr[1] not in (1, 2, 4) or sr[2] != 0:
                continue
            de, _ = min_exist_dist(float(x), float(z))
            if de < 3.85:
                continue
            dw = min_wall_dist(float(x), float(z), 10.0)
            if dw < 1.85:
                continue
            # Prefer facade-side heritage spots (2.0..5.5 m from walls) and cobbles (surf=1)
            edge_bonus = 0.0 if dw <= 5.5 else (dw - 5.5) * 0.45
            surf_bonus = 0.0 if sr[1] == 1 else (0.5 if sr[1] == 4 else 1.0)
            raw_cells.append((edge_bonus + surf_bonus, float(x), float(z), grp))

    rng_pick = random.Random(1414)
    raw_cells.sort(key=lambda t: (round(t[0], 1), rng_pick.random()))
    print(f"[W14-A PLACE] Raw walkable upper Old Town candidates: {len(raw_cells)}")

    # Target ~76 well-balanced heritage placements (strictly inside 65..85!)
    prop_targets = {
        "majorie_museum_banner_totem": 13,
        "chateaux_bronze_statue_plinth": 8,
        "valais_carved_stone_bassin": 10,
        "medieval_wrought_iron_lantern_post": 18,
        "chateaux_stone_planter_railing": 14,
        "oldtown_heritage_plaque_lectern": 13,
    }
    group_caps = {
        "rue_des_chateaux_majorie": 16,
        "rue_du_tunnel_approach": 12,
        "rue_de_la_cathedrale": 14,
        "rue_des_remparts_upper": 12,
        "valere_approach_east": 12,
        "oldtown_medieval_plazas": 12,
    }
    placed: list[dict] = []
    counts: Counter = Counter()
    grp_counts: Counter = Counter()
    prop_cycle = list(prop_targets.keys())
    target_total = 76

    for _score, x, z, grp in raw_cells:
        if len(placed) >= target_total:
            break
        if grp_counts[grp] >= group_caps.get(grp, 12):
            continue
        wn = nearest_wall_normal(x, z, max_d=12.0)
        yaw = math.degrees(math.atan2(wn[0], wn[1])) if wn is not None else 0.0

        ordered = sorted(prop_cycle, key=lambda pn: (counts[pn] / prop_targets[pn], counts[pn]))
        for pn in ordered:
            if counts[pn] >= prop_targets[pn]:
                continue
            res = validate_pose(pn, x, z, yaw, placed)
            if res is not None:
                placed.append({
                    "kit": "props/majorie_chateaux_heritage",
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

    # 4) Independent FULL re-audit of every saved placement
    worst_dy = 0.0
    worst_deck = 999.0
    worst_skirt = 999.0
    min_wall = 999.0
    min_trk = 999.0
    min_tree = 999.0
    min_exist = 999.0
    min_pair = 999.0
    bldg_clips = 0
    bad_surf = 0
    flag_hits = 0
    water_hits = 0

    for i, it in enumerate(placed):
        pn = it["asset"]
        sp = PROP_SPECS[pn]
        bxmin, bxmax, bzmin, bzmax, bymin = glb_bounds[pn]
        c_rstr = rstr.sample(it["x"], it["z"])
        cy = float(c_rstr[0])
        pts = sample_dense_grid(it["x"], it["z"], it["yawDeg"], bxmin, bxmax, bzmin, bzmax, step=0.5)
        ys = []
        for px, pz in pts:
            if is_water_pixel(px, pz):
                water_hits += 1
            sr = rstr.sample(px, pz)
            if sr is None or sr[1] not in (1, 2, 4):
                bad_surf += 1
                continue
            if sr[2] != 0:
                flag_hits += 1
            ys.append(float(sr[0]))
            if inside_building_fast(px, pz, 0.20):
                bldg_clips += 1
            min_wall = min(min_wall, min_wall_dist(px, pz, 6.0))
            min_trk = min(min_trk, min_track_dist(px, pz))
            min_tree = min(min_tree, min_tree_dist(px, pz))
            min_exist = min(min_exist, min_exist_dist(px, pz)[0])
        rmin, rmax = min(ys), max(ys)
        dy = rmax - rmin
        assert dy <= sp["max_dy"], f"{pn} at ({it['x']}, {it['z']}) dy={dy:.3f} > {sp['max_dy']}"
        worst_dy = max(worst_dy, dy)
        worst_deck = min(worst_deck, (cy + it["yOffset"] + sp["pad_top"]) - rmax)
        worst_skirt = min(worst_skirt, rmin - (cy + it["yOffset"] - (-bymin)))
        for j in range(i + 1, len(placed)):
            min_pair = min(min_pair, math.hypot(it["x"] - placed[j]["x"], it["z"] - placed[j]["z"]))

    assert 65 <= len(placed) <= 85, f"Expected 65..85 placements, got {len(placed)}"
    assert bad_surf == 0, f"bad_surf={bad_surf}"
    assert flag_hits == 0, f"flag_hits={flag_hits}"
    assert water_hits == 0, f"water_hits={water_hits}"
    assert bldg_clips == 0, f"bldg_clips={bldg_clips}"
    assert worst_dy <= 0.35, f"max_rstr_dy={worst_dy:.3f} > 0.35 m"
    assert worst_deck >= 0.045, f"worst_deck_margin={worst_deck:.3f} < 0.045 m"
    assert worst_skirt > 0.25, f"worst_skirt_margin={worst_skirt:.3f} <= 0.25 m"
    assert min_wall >= 1.50, f"min_wall_dist={min_wall:.2f} < 1.50 m"
    assert min_trk >= 2.0, f"min_track_dist={min_trk:.2f} < 2.0 m"
    assert min_tree >= 2.0, f"min_tree_dist={min_tree:.2f} < 2.0 m"
    assert min_exist >= 3.80, f"min_exist_dist={min_exist:.2f} < 3.80 m"

    manifest = {
        "version": 1,
        "zone": "majorie_chateaux_heritage",
        "notes": "Wave 14-A: Place de la Majorie, Rue des Chateaux & upper Old Town medieval approach heritage pack (-0.90 to -1.20 m buried skirts, +0.14 to +0.16 m plinths). Verified with dense 0.5 m interior RSTR deck grid (surfaceClass in {1,2,4}, flags==0). Zero C# edits; auto-loaded by SionCuratedPropsRenderer.",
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
        "flag_hits": flag_hits,
        "water_hits": water_hits,
        "bad_surf_hits": bad_surf,
        "counts_by_asset": dict(sorted(counts.items())),
        "counts_by_group": dict(sorted(grp_counts.items())),
        "placements": placed,
    }
    out_json = out_dir / "placements.json"
    out_json.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    print(f"[W14-A PLACE OK] Wrote {out_json} ({len(placed)} placements, {total_bytes:,} B)")
    print("  By asset:", dict(sorted(counts.items())))
    print("  By group:", dict(sorted(grp_counts.items())))
    print(f"  max_rstr_dy: {worst_dy:.3f} m (<= 0.350, wide <= 0.300)")
    print(f"  worst_dense_deck_margin: {worst_deck:.3f} m (>= 0.045)")
    print(f"  worst_skirt_margin: {worst_skirt:.3f} m (> 0.250)")
    print(f"  min_rcga_wall_dist: {min_wall:.2f} m (>= 1.50)")
    print(f"  min_track_dist: {min_trk:.2f} m (>= 2.00)")
    print(f"  min_tree_dist: {min_tree:.2f} m (>= 2.00)")
    print(f"  min_existing_prop_dist: {min_exist:.2f} m (>= 3.80)")
    print(f"  min_pairwise_dist: {min_pair:.2f} m")
    print(f"  water_hits={water_hits}, flag_hits={flag_hits}, bad_surf={bad_surf}, bldg_clips={bldg_clips}")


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
