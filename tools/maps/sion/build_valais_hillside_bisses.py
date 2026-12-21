#!/usr/bin/env python3
"""High-craft Blender 5.3.1 generator & grounded placement builder for W13-B:
Valais Hillside Vineyard Guerites, Historic Bisses & Alpine Trailheads (valais_hillside_bisses).

Outputs (strictly inside owned paths):
  - assets/kits/sion/props/valais_hillside_bisses/valais_stone_guerite_hut.glb
  - assets/kits/sion/props/valais_hillside_bisses/bisse_larch_sluice_section.glb
  - assets/kits/sion/props/valais_hillside_bisses/valais_hiking_trail_signpost.glb
  - assets/kits/sion/props/valais_hillside_bisses/valais_heritage_wine_press.glb
  - assets/kits/sion/props/valais_hillside_bisses/alpine_overlook_picnic_arbor.glb
  - assets/kits/sion/props/valais_hillside_bisses/valais_dry_stone_shrine_bench.glb
  - assets/kits/sion/props/valais_hillside_bisses/placements.json

Hard Contracts:
  - Uncompressed GLB v2 with embedded image/jpeg PBR textures only (zero Draco/meshopt/KTX2,
    doubleSided=false, zero *_lod1.glb).
  - Total GLB footprint strictly <= 1.25 MiB (1,310,720 bytes).
  - Translucent glass material (window_glass) strictly untextured semantic material (alphaMode=BLEND).
  - Outward graphic quads (yellow Tourisme Pedestre hiking blades, trail-blaze plaque):
    NEVER call bmesh.ops.recalc_face_normals(); flip u on back faces; assert dot > 0.99.
  - Dense 0.5 m interior grounding matching SionMapLoader.SampleBaseDemBilinear bit-for-bit
    (zigzag un-mapping on heightmap_05m.u16z, step = 3072.0 / (gr - 1)):
      * pad_top + yOffset >= max_dense_y + 0.045 m
      * worst_skirt_margin > 0.30 m across all interior grid points
      * slope_span <= 1.20 m
  - Clearances:
      * 0 RCGA buildings_cga.bin triangle overlaps
      * 0 streets_sion.rstr hits (rstr_hits == 0)
      * 0 tracks_sion.rdtk / crossings_sion.json graded cuts
      * 0 trees_sion.bin overlaps
      * 0 water pixels (terrain_surface_mask.png alpha > 0)
      * >= 5.0 m from ALL prior curated manifests (props + landmarks + sion_curated_placements.json)

Usage:
  1) Build GLBs + beauty & closeup signage renders (Blender 5.3.1):
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/build_valais_hillside_bisses.py -- \\
       --preview-dir <scratch/artist-w13b>

  2) Sample, validate & write placements.json (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_valais_hillside_bisses.py --place-only \\
       --preview-dir <scratch/artist-w13b>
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
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "valais_hillside_bisses"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.25 * 1024 * 1024)  # 1,310,720 bytes hard ceiling

PROP_NAMES = [
    "valais_stone_guerite_hut",
    "bisse_larch_sluice_section",
    "valais_hiking_trail_signpost",
    "valais_heritage_wine_press",
    "alpine_overlook_picnic_arbor",
    "valais_dry_stone_shrine_bench",
]

# Nominal footprint half-extents (glTF X, Z), pad top above local Y=0, skirt depth below Y=0, cull dist
PROP_SPECS: dict[str, dict[str, float]] = {
    "valais_stone_guerite_hut":      {"hx": 1.60, "hz": 1.30, "pad_top": 0.14, "skirt": 2.00, "cull": 900.0},
    "bisse_larch_sluice_section":    {"hx": 2.70, "hz": 0.80, "pad_top": 0.10, "skirt": 1.80, "cull": 900.0},
    "valais_hiking_trail_signpost":  {"hx": 0.52, "hz": 0.52, "pad_top": 0.12, "skirt": 1.20, "cull": 650.0},
    "valais_heritage_wine_press":    {"hx": 1.60, "hz": 1.25, "pad_top": 0.14, "skirt": 1.60, "cull": 850.0},
    "alpine_overlook_picnic_arbor":  {"hx": 1.90, "hz": 1.50, "pad_top": 0.16, "skirt": 1.80, "cull": 900.0},
    "valais_dry_stone_shrine_bench": {"hx": 1.30, "hz": 0.90, "pad_top": 0.12, "skirt": 1.50, "cull": 750.0},
}

TARGET_COUNTS: dict[str, int] = {
    "valais_stone_guerite_hut": 14,
    "bisse_larch_sluice_section": 14,
    "valais_hiking_trail_signpost": 16,
    "valais_heritage_wine_press": 8,
    "alpine_overlook_picnic_arbor": 10,
    "valais_dry_stone_shrine_bench": 14,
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

    bad_ds = [
        mat.get("name", f"#{i}")
        for i, mat in enumerate(gltf.get("materials", []))
        if mat.get("doubleSided", False)
    ]
    if bad_ds:
        raise RuntimeError(f"doubleSided=true materials in {glb_path.name}: {bad_ds}")

    mat_names = [mat.get("name", "") for mat in gltf.get("materials", [])]
    for m in gltf.get("materials", []):
        mn = m.get("name", "")
        if "glass" in mn.lower() and mn != "window_glass":
            raise RuntimeError(f"Glass material must be strictly 'window_glass', got '{mn}' in {glb_path.name}")
        if mn == "window_glass":
            if m.get("pbrMetallicRoughness", {}).get("baseColorTexture") is not None:
                raise RuntimeError(f"window_glass must be untextured semantic material in {glb_path.name}")
            if m.get("alphaMode") != "BLEND":
                raise RuntimeError(f"window_glass must have alphaMode=BLEND in {glb_path.name}")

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
        "images": len(gltf.get("images", [])),
        "mimes": mimes,
        "emissive_ext": "KHR_materials_emissive_strength" in used,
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

    def _load_font(size: int, bold: bool = True):
        candidates = [
            r"C:\Windows\Fonts\arialbd.ttf" if bold else r"C:\Windows\Fonts\arial.ttf",
            r"C:\Windows\Fonts\segoeuib.ttf" if bold else r"C:\Windows\Fonts\segoeui.ttf",
            r"C:\Windows\Fonts\calibrib.ttf" if bold else r"C:\Windows\Fonts\calibri.ttf",
        ]
        for c in candidates:
            p = pathlib.Path(c)
            if p.exists():
                return ImageFont.truetype(str(p), size)
        return ImageFont.load_default()

    def _save_jpeg(arr: np.ndarray, path: pathlib.Path, quality: int = 82) -> pathlib.Path:
        im = Image.fromarray(np.clip(arr, 0, 255).astype(np.uint8), mode="RGB")
        im.save(path, format="JPEG", quality=quality, optimize=True)
        return path

    def _tile_noise(h: int, w: int, seed: int, octaves: int = 4) -> np.ndarray:
        rng = np.random.default_rng(seed)
        acc = np.zeros((h, w), dtype=np.float32)
        amp = 1.0
        norm = 0.0
        for o in range(octaves):
            gh = max(4, h // (2 ** (octaves - o)))
            gw = max(4, w // (2 ** (octaves - o)))
            grid = rng.random((gh, gw), dtype=np.float32)
            up = np.array(
                Image.fromarray((grid * 255).astype(np.uint8)).resize((w, h), Image.BILINEAR),
                dtype=np.float32,
            ) / 255.0
            acc += up * amp
            norm += amp
            amp *= 0.5
        return acc / max(norm, 1e-6)

    def _make_dry_stone_tex(path: pathlib.Path, size: int = 256, seed: int = 101) -> pathlib.Path:
        """Warm Valais schist/gneiss dry-stone masonry with recessed mortarless joints."""
        rng = np.random.default_rng(seed)
        img = np.zeros((size, size, 3), dtype=np.float32)
        n = _tile_noise(size, size, seed + 17, 4)
        rows = 8
        rh = size // rows
        for r in range(rows):
            y0 = r * rh
            y1 = (r + 1) * rh if r < rows - 1 else size
            x = -int(rng.integers(0, 22))
            while x < size:
                bw = int(rng.integers(32, 64))
                x0 = max(0, x)
                x1 = min(size, x + bw)
                if x1 > x0 + 3:
                    hue = rng.uniform(-16, 18)
                    val = rng.uniform(96, 146)
                    col = np.array([val + hue * 0.65, val + hue * 0.35 - 3, val - hue * 0.30 - 11])
                    img[y0 + 2:y1 - 1, x0 + 2:x1 - 1] = col
                    # subtle highlight top edge, darker bottom
                    img[y0 + 2:min(y0 + 4, y1 - 1), x0 + 2:x1 - 1] += 14
                    img[max(y0 + 2, y1 - 3):y1 - 1, x0 + 2:x1 - 1] -= 16
                x += bw
        # Dark recessed dry-stone crevice lines
        mask_dark = img.sum(axis=2) < 5.0
        img[mask_dark] = np.array([34, 31, 28])
        img += (n[:, :, None] - 0.5) * 34.0
        return _save_jpeg(img, path, quality=80)

    def _make_lause_slate_tex(path: pathlib.Path, size: int = 256, seed: int = 202) -> pathlib.Path:
        """Overlapping Valais stone-slab (lause) roof texture with mossy lichen flecks."""
        rng = np.random.default_rng(seed)
        img = np.zeros((size, size, 3), dtype=np.float32)
        n = _tile_noise(size, size, seed + 33, 4)
        rows = 7
        rh = size // rows
        for r in range(rows):
            y0 = r * rh
            y1 = (r + 1) * rh if r < rows - 1 else size
            x = -int(rng.integers(0, 28))
            while x < size:
                bw = int(rng.integers(38, 72))
                x0 = max(0, x)
                x1 = min(size, x + bw)
                if x1 > x0 + 4:
                    base = rng.uniform(70, 108)
                    warm = rng.uniform(-8, 10)
                    col = np.array([base + warm * 0.4, base + warm * 0.25 + 2, base + 7 - warm * 0.3])
                    img[y0 + 1:y1 - 2, x0 + 1:x1 - 1] = col
                    # shadow under overlapping course
                    img[max(y0 + 1, y1 - 4):y1 - 1, x0 + 1:x1 - 1] -= 22
                x += bw
        mask_dark = img.sum(axis=2) < 5.0
        img[mask_dark] = np.array([28, 30, 32])
        moss = np.clip((n - 0.66) * 3.8, 0.0, 1.0)
        img[:, :, 0] = img[:, :, 0] * (1.0 - moss * 0.35) + 86 * moss * 0.35
        img[:, :, 1] = img[:, :, 1] * (1.0 - moss * 0.35) + 98 * moss * 0.35
        img[:, :, 2] = img[:, :, 2] * (1.0 - moss * 0.35) + 52 * moss * 0.35
        img += (n[:, :, None] - 0.5) * 24.0
        return _save_jpeg(img, path, quality=80)

    def _make_weathered_larch_tex(path: pathlib.Path, size: int = 256, seed: int = 303,
                                  warm: bool = False) -> pathlib.Path:
        """Sun-baked Valais alpine larch wood planks."""
        rng = np.random.default_rng(seed)
        img = np.zeros((size, size, 3), dtype=np.float32)
        n = _tile_noise(size, size, seed + 11, 4)
        planks = 6
        ph = size // planks
        for p in range(planks):
            y0 = p * ph
            y1 = (p + 1) * ph if p < planks - 1 else size
            if warm:
                base = np.array([rng.uniform(118, 148), rng.uniform(82, 106), rng.uniform(52, 68)])
            else:
                base = np.array([rng.uniform(88, 118), rng.uniform(66, 86), rng.uniform(46, 62)])
            img[y0 + 1:y1 - 1, :] = base
            # Horizontal wood grain streaks
            grain = np.sin(np.linspace(0, rng.uniform(14, 24), y1 - y0 - 2))[:, None] * 6.0
            img[y0 + 1:y1 - 1, :] += grain[:, :, None]
            img[y0:y0 + 1, :] = np.array([28, 20, 14])
        img += (n[:, :, None] - 0.5) * 26.0
        return _save_jpeg(img, path, quality=80)

    def _make_flagstone_tex(path: pathlib.Path, size: int = 256, seed: int = 404) -> pathlib.Path:
        """Flat Valais granite/gneiss paving slabs."""
        rng = np.random.default_rng(seed)
        img = np.full((size, size, 3), [52, 50, 46], dtype=np.float32)
        n = _tile_noise(size, size, seed + 23, 4)
        for gy in range(4):
            for gx in range(4):
                x0 = gx * (size // 4) + int(rng.integers(2, 6))
                y0 = gy * (size // 4) + int(rng.integers(2, 6))
                x1 = (gx + 1) * (size // 4) - int(rng.integers(2, 6))
                y1 = (gy + 1) * (size // 4) - int(rng.integers(2, 6))
                v = rng.uniform(118, 152)
                t = rng.uniform(-8, 10)
                img[y0:y1, x0:x1] = [v + t * 0.6, v + t * 0.3, v - t * 0.2 - 5]
        img += (n[:, :, None] - 0.5) * 28.0
        return _save_jpeg(img, path, quality=80)

    def _make_bisse_water_tex(path: pathlib.Path, size: int = 256, seed: int = 505) -> pathlib.Path:
        """Crisp glacial-fed alpine bisse water with subtle flow ripples."""
        y = np.linspace(0, 1, size)[:, None]
        x = np.linspace(0, 1, size)[None, :]
        n = _tile_noise(size, size, seed, 4)
        ripple = 0.5 + 0.5 * np.sin((x * 16.0 + n * 2.5) * math.pi * 2.0) * np.cos((y * 6.0 + n) * math.pi * 2.0)
        img = np.zeros((size, size, 3), dtype=np.float32)
        img[:, :, 0] = 34 + ripple * 48 + n * 22
        img[:, :, 1] = 108 + ripple * 54 + n * 28
        img[:, :, 2] = 132 + ripple * 48 + n * 26
        return _save_jpeg(img, path, quality=82)

    def _make_hiking_blade_tex(path: pathlib.Path, title: str, minutes: str,
                               point_right: bool = True) -> pathlib.Path:
        """Authentic Swiss yellow Tourisme Pedestre / Valais Rando directional blade."""
        w, h = 512, 128
        im = Image.new("RGB", (w, h), (242, 198, 22))  # Swiss hiking yellow
        dr = ImageDraw.Draw(im)
        # Subtle dark border frame
        dr.rectangle([2, 2, w - 3, h - 3], outline=(48, 38, 12), width=3)
        # Red-white-red mountain trail tip stripe on the chevron end
        tip_w = 54
        if point_right:
            dr.rectangle([w - tip_w - 4, 4, w - 4, h - 5], fill=(246, 246, 244))
            dr.rectangle([w - tip_w - 4, 4, w - 4, 42], fill=(208, 24, 30))
            dr.rectangle([w - tip_w - 4, h - 42, w - 4, h - 5], fill=(208, 24, 30))
            tx0, tx1 = 22, w - tip_w - 18
            # Small left arrow chevron icon
            dr.polygon([(tx1 + 14, h // 2), (tx1 - 2, h // 2 - 14), (tx1 - 2, h // 2 + 14)], fill=(20, 20, 20))
        else:
            dr.rectangle([4, 4, tip_w + 4, h - 5], fill=(246, 246, 244))
            dr.rectangle([4, 4, tip_w + 4, 42], fill=(208, 24, 30))
            dr.rectangle([4, h - 42, tip_w + 4, h - 5], fill=(208, 24, 30))
            tx0, tx1 = tip_w + 22, w - 18
            dr.polygon([(tx0 - 14, h // 2), (tx0 + 2, h // 2 - 14), (tx0 + 2, h // 2 + 14)], fill=(20, 20, 20))

        # Crisp dark lettering
        f_title = _load_font(40 if len(title) <= 13 else 30, bold=True)
        f_time = _load_font(28, bold=True)
        dr.text((tx0 + 6, 18), title, font=f_title, fill=(18, 16, 14))
        dr.text((tx0 + 6, 74), minutes, font=f_time, fill=(36, 30, 22))
        im.save(path, format="JPEG", quality=92, optimize=True)
        return path

    def _make_trail_blaze_tex(path: pathlib.Path) -> pathlib.Path:
        """Classic Swiss alpine white-red-white trail blaze plaque."""
        w, h = 192, 128
        im = Image.new("RGB", (w, h), (242, 240, 236))
        dr = ImageDraw.Draw(im)
        dr.rectangle([0, 0, w, 40], fill=(204, 24, 28))
        dr.rectangle([0, h - 40, w, h], fill=(204, 24, 28))
        dr.rectangle([3, 3, w - 4, h - 4], outline=(40, 36, 34), width=3)
        f = _load_font(20, bold=True)
        dr.text((w // 2, h // 2), "VALAIS RANDO", font=f, fill=(22, 20, 18), anchor="mm")
        im.save(path, format="JPEG", quality=90, optimize=True)
        return path

    def _make_mat(name: str, tex_path: pathlib.Path | None, base_col=(0.8, 0.8, 0.8, 1.0),
                  roughness: float = 0.82, metallic: float = 0.0, alpha: float = 1.0,
                  emission=None, emission_strength: float = 0.0):
        mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        nt = mat.node_tree
        nt.nodes.clear()
        out = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
        bsdf.inputs["Roughness"].default_value = roughness
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Alpha"].default_value = alpha
        if tex_path is not None:
            ti = nt.nodes.new("ShaderNodeTexImage")
            img = bpy.data.images.load(str(tex_path), check_existing=True)
            img.pack()
            ti.image = img
            nt.links.new(ti.outputs["Color"], bsdf.inputs["Base Color"])
        else:
            bsdf.inputs["Base Color"].default_value = base_col
        if emission is not None and emission_strength > 0.0:
            bsdf.inputs["Emission Color"].default_value = emission
            bsdf.inputs["Emission Strength"].default_value = emission_strength
        if alpha < 0.99:
            # Blender 5.x glTF exporter writes alphaMode=BLEND for Principled Alpha < 1.0
            mat.blend_method = "BLEND" if hasattr(mat, "blend_method") else mat.surface_render_method
        return mat

    tex_dir = pathlib.Path(tempfile.mkdtemp(prefix="valais_bisses_tex_"))
    t_stone = _make_dry_stone_tex(tex_dir / "dry_stone.jpg")
    t_slate = _make_lause_slate_tex(tex_dir / "lause_slate.jpg")
    t_larch = _make_weathered_larch_tex(tex_dir / "larch_old.jpg", warm=False)
    t_larch_warm = _make_weathered_larch_tex(tex_dir / "larch_warm.jpg", warm=True)
    t_flag = _make_flagstone_tex(tex_dir / "flagstone.jpg")
    t_water = _make_bisse_water_tex(tex_dir / "bisse_water.jpg")
    t_sign_val = _make_hiking_blade_tex(tex_dir / "blade_valere.jpg", "VALÈRE", "15 MIN  •  571 m", True)
    t_sign_tou = _make_hiking_blade_tex(tex_dir / "blade_tourb.jpg", "TOURBILLON", "20 MIN  •  655 m", False)
    t_sign_bis = _make_hiking_blade_tex(tex_dir / "blade_bisse.jpg", "BISSE DE CLAVAU", "25 MIN  •  590 m", True)
    t_blaze = _make_trail_blaze_tex(tex_dir / "trail_blaze.jpg")

    def make_palette() -> dict[str, Any]:
        return {
            "stone": _make_mat("ValaisDryStone", t_stone, roughness=0.92),
            "stone_dark": _make_mat("ValaisStoneDark", t_stone, base_col=(0.42, 0.40, 0.37, 1.0), roughness=0.94),
            "slate": _make_mat("ValaisLauseSlate", t_slate, roughness=0.84),
            "larch": _make_mat("WeatheredLarch", t_larch, roughness=0.86),
            "larch_warm": _make_mat("WarmLarch", t_larch_warm, roughness=0.80),
            "flagstone": _make_mat("ValaisFlagstone", t_flag, roughness=0.88),
            "bisse_water": _make_mat("BisseAlpineWater", t_water, roughness=0.14, metallic=0.05),
            "iron": _make_mat("WroughtIron", None, base_col=(0.045, 0.048, 0.052, 1.0), roughness=0.44, metallic=0.86),
            "galv_steel": _make_mat("GalvanizedPost", None, base_col=(0.56, 0.59, 0.61, 1.0), roughness=0.38, metallic=0.78),
            "blade_yellow": _make_mat("SwissHikingYellow", None, base_col=(0.92, 0.68, 0.03, 1.0), roughness=0.34, metallic=0.12),
            "sign_valere": _make_mat("BladeValere", t_sign_val, roughness=0.32, metallic=0.05),
            "sign_tourb": _make_mat("BladeTourbillon", t_sign_tou, roughness=0.32, metallic=0.05),
            "sign_bisse": _make_mat("BladeBisseClavau", t_sign_bis, roughness=0.32, metallic=0.05),
            "blaze": _make_mat("SwissTrailBlaze", t_blaze, roughness=0.36, metallic=0.05),
            # Strictly untextured glass semantic material
            "window_glass": _make_mat("window_glass", None, base_col=(0.40, 0.56, 0.64, 0.36), roughness=0.08, metallic=0.05, alpha=0.36),
            # Subtle warm candle glow in oratoire niche
            "candle_glow": _make_mat("candle_glow", None, base_col=(1.0, 0.84, 0.45, 1.0), roughness=0.30,
                                     emission=(1.0, 0.72, 0.25, 1.0), emission_strength=3.0),
            "wicker": _make_mat("HarvestWicker", None, base_col=(0.52, 0.35, 0.16, 1.0), roughness=0.90),
            "foliage_dark": _make_mat("VineLeafDark", None, base_col=(0.06, 0.18, 0.04, 1.0), roughness=0.80),
            "foliage_mid": _make_mat("VineLeafMid", None, base_col=(0.12, 0.28, 0.06, 1.0), roughness=0.78),
            "grape": _make_mat("ValaisGrape", None, base_col=(0.16, 0.05, 0.20, 1.0), roughness=0.36),
            "firewood_end": _make_mat("FirewoodCut", None, base_col=(0.64, 0.46, 0.26, 1.0), roughness=0.88),
            "niche_dark": _make_mat("OratoireInterior", None, base_col=(0.14, 0.12, 0.10, 1.0), roughness=0.92),
            "oak_barrel": _make_mat("OakBarrel", t_larch_warm, roughness=0.76),
            "stone_cross": _make_mat("CrossStone", None, base_col=(0.58, 0.56, 0.52, 1.0), roughness=0.88),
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

        def _box_uv(self, f, uv_scale: float = 0.72):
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

        def add_box(self, center, size, rot_deg=(0, 0, 0), mat="stone", uv_scale: float = 0.72):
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

        def add_battered_box(self, cx: float, cy: float, z0: float, z1: float,
                             sx0: float, sy0: float, sx1: float, sy1: float,
                             mat="stone", uv_scale: float = 0.65):
            hx0, hy0 = sx0 * 0.5, sy0 * 0.5
            hx1, hy1 = sx1 * 0.5, sy1 * 0.5
            b = [
                self.bm.verts.new((cx - hx0, cy - hy0, z0)),
                self.bm.verts.new((cx + hx0, cy - hy0, z0)),
                self.bm.verts.new((cx + hx0, cy + hy0, z0)),
                self.bm.verts.new((cx - hx0, cy + hy0, z0)),
            ]
            t = [
                self.bm.verts.new((cx - hx1, cy - hy1, z1)),
                self.bm.verts.new((cx + hx1, cy - hy1, z1)),
                self.bm.verts.new((cx + hx1, cy + hy1, z1)),
                self.bm.verts.new((cx - hx1, cy + hy1, z1)),
            ]
            mi = self._mid(mat)
            fs = [
                self.bm.faces.new(t),
                self.bm.faces.new(list(reversed(b))),
                self.bm.faces.new((b[0], b[1], t[1], t[0])),
                self.bm.faces.new((b[1], b[2], t[2], t[1])),
                self.bm.faces.new((b[2], b[3], t[3], t[2])),
                self.bm.faces.new((b[3], b[0], t[0], t[3])),
            ]
            self.bm.normal_update()
            for f in fs:
                f.material_index = mi
                self._box_uv(f, uv_scale=uv_scale)

        def add_gable_prism(self, cx: float, cy: float, z_eave: float, z_ridge: float,
                            sx: float, sy: float, mat="stone", uv_scale: float = 0.65):
            """Triangular gable fill prism with ridge along X axis."""
            hx, hy = sx * 0.5, sy * 0.5
            v = [
                self.bm.verts.new((cx - hx, cy - hy, z_eave)),
                self.bm.verts.new((cx - hx, cy + hy, z_eave)),
                self.bm.verts.new((cx - hx, cy, z_ridge)),
                self.bm.verts.new((cx + hx, cy - hy, z_eave)),
                self.bm.verts.new((cx + hx, cy + hy, z_eave)),
                self.bm.verts.new((cx + hx, cy, z_ridge)),
            ]
            mi = self._mid(mat)
            fs = [
                self.bm.faces.new((v[0], v[2], v[1])),           # -X gable
                self.bm.faces.new((v[3], v[4], v[5])),           # +X gable
                self.bm.faces.new((v[0], v[3], v[5], v[2])),     # -Y slope
                self.bm.faces.new((v[1], v[2], v[5], v[4])),     # +Y slope
                self.bm.faces.new((v[0], v[1], v[4], v[3])),     # bottom
            ]
            self.bm.normal_update()
            for f in fs:
                f.material_index = mi
                self._box_uv(f, uv_scale=uv_scale)

        def add_cyl(self, center, r_bot: float, r_top: float, height: float, segs: int = 12,
                    rot_deg=(0, 0, 0), mat="larch", uv_scale: float = 0.85):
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

        def add_beam(self, p0, p1, w: float, h: float, mat="larch", uv_scale: float = 0.9):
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

        def add_puff(self, center, rx: float, ry: float, rz: float, mat="foliage_dark", seed: int = 1):
            rng = random.Random(seed)
            res = bmesh.ops.create_icosphere(self.bm, subdivisions=1, radius=1.0)
            cx, cy, cz = center
            verts = res["verts"]
            for v in verts:
                s = rng.uniform(0.80, 1.20)
                v.co = Vector((cx + v.co.x * rx * s, cy + v.co.y * ry * s, cz + v.co.z * rz * s))
            faces = list({f for v in verts for f in v.link_faces})
            mi = self._mid(mat)
            self.bm.normal_update()
            for f in faces:
                if f.is_valid:
                    f.material_index = mi
                    self._box_uv(f, uv_scale=1.2)

        def add_uv_quad(self, p0, p1, p2, p3, uvs, mat: str, expected_normal, label: str = "quad"):
            """Add an open graphic quad with explicit CCW winding & UVs.
            NEVER calls bmesh.ops.recalc_face_normals()! Asserts dot > 0.99."""
            vs = [self.bm.verts.new(Vector(p)) for p in (p0, p1, p2, p3)]
            f = self.bm.faces.new(vs)
            f.material_index = self._mid(mat)
            for lp, uv in zip(f.loops, uvs):
                lp[self.uv_layer].uv = uv
            f.normal_update()
            exp_n = Vector(expected_normal).normalized()
            dot = float(f.normal.dot(exp_n))
            self.sign_checks.append((label, dot))
            if dot <= 0.99:
                raise RuntimeError(
                    f"[{self.name}] Open graphic quad '{label}' bad normal dot={dot:.4f} "
                    f"(got {tuple(f.normal)}, expected {tuple(exp_n)})"
                )
            return f

        def add_double_sided_sign(self, center, width: float, height: float, mat: str,
                                  yaw_deg: float = 0.0, thickness: float = 0.018, label: str = "sign"):
            """Double-sided outward graphic sign quads with flipped U on back face so text is readable from both sides."""
            hw, hh, ht = width * 0.5, height * 0.5, thickness * 0.5
            xf = Euler((0.0, 0.0, math.radians(yaw_deg)), "XYZ").to_matrix()
            ctr = Vector(center)
            # Front face (-Y local normal)
            f_loc = [(-hw, -ht, -hh), (hw, -ht, -hh), (hw, -ht, hh), (-hw, -ht, hh)]
            f_pts = [ctr + xf @ Vector(p) for p in f_loc]
            n_front = xf @ Vector((0.0, -1.0, 0.0))
            self.add_uv_quad(*f_pts, [(0, 0), (1, 0), (1, 1), (0, 1)], mat, n_front, label=f"{label}_front")
            # Back face (+Y local normal) — reversed vertex order flips U horizontally so text reads properly
            b_loc = [(hw, ht, -hh), (-hw, ht, -hh), (-hw, ht, hh), (hw, ht, hh)]
            b_pts = [ctr + xf @ Vector(p) for p in b_loc]
            n_back = xf @ Vector((0.0, 1.0, 0.0))
            self.add_uv_quad(*b_pts, [(0, 0), (1, 0), (1, 1), (0, 1)], mat, n_back, label=f"{label}_back")

        def export_glb(self, path: pathlib.Path) -> None:
            mesh = bpy.data.meshes.new(self.name)
            self.bm.to_mesh(mesh)
            self.bm.free()
            for key in self.mat_order:
                mesh.materials.append(self.mats[key])
            obj = bpy.data.objects.new(self.name, mesh)
            bpy.context.scene.collection.objects.link(obj)
            bpy.ops.object.select_all(action="DESELECT")
            obj.select_set(True)
            bpy.context.view_layer.objects.active = obj
            bpy.ops.export_scene.gltf(
                filepath=str(path),
                use_selection=True,
                export_format="GLB",
                export_yup=True,
                export_apply=True,
                export_texcoords=True,
                export_normals=True,
                export_materials="EXPORT",
                export_image_format="JPEG",
                export_jpeg_quality=82,
            )
            bpy.data.objects.remove(obj, do_unlink=True)
            bpy.data.meshes.remove(mesh, do_unlink=True)
            min_dot = min((d for _, d in self.sign_checks), default=1.0)
            print(f"[EXPORT] {path.name}: {path.stat().st_size:,} bytes | sign_quads={len(self.sign_checks)} min_dot={min_dot:.4f}")

    # -----------------------------------------------------------------------
    # 1) valais_stone_guerite_hut (-2.0 m buried skirt)
    # -----------------------------------------------------------------------
    def build_guerite(mats) -> MeshBuilder:
        mb = MeshBuilder("valais_stone_guerite_hut", mats)
        # Deep battered dry-stone plinth skirt for steep Valais vineyard slopes
        mb.add_battered_box(0.0, 0.0, -2.00, 0.14, 3.24, 2.64, 3.04, 2.44, mat="stone", uv_scale=0.55)
        mb.add_box((0.0, 0.0, 0.14), (3.08, 2.48, 0.06), mat="flagstone", uv_scale=0.65)
        # Main stone walls
        mb.add_box((0.0, 0.0, 1.12), (2.56, 1.98, 1.92), mat="stone", uv_scale=0.65)
        # Gable triangles
        mb.add_gable_prism(0.0, 0.0, 2.08, 2.86, 2.56, 1.98, mat="stone", uv_scale=0.65)
        # Stone corner quoins
        for sx in (-1.28, 1.28):
            for sy in (-0.99, 0.99):
                for z in (0.34, 0.78, 1.22, 1.66):
                    mb.add_box((sx, sy, z), (0.22, 0.22, 0.28), mat="stone_dark", uv_scale=0.8)
        # Pitched stone-slab (lause) roof with projecting eaves
        mb.add_box((0.0, -0.68, 2.42), (3.08, 1.56, 0.11), rot_deg=(36.0, 0.0, 0.0), mat="slate", uv_scale=0.72)
        mb.add_box((0.0, 0.68, 2.42), (3.08, 1.56, 0.11), rot_deg=(-36.0, 0.0, 0.0), mat="slate", uv_scale=0.72)
        mb.add_box((0.0, 0.0, 2.90), (3.12, 0.22, 0.09), mat="stone_dark", uv_scale=0.8)
        # Exposed larch purlin tails under eaves
        for py in (-1.18, 0.0, 1.18):
            pz = 2.00 if abs(py) > 0.5 else 2.80
            mb.add_box((0.0, py, pz), (3.02, 0.10, 0.12), mat="larch", uv_scale=0.9)
        # Front weathered larch plank door (-Y front -> +Z glTF)
        mb.add_box((-0.42, -1.00, 0.94), (0.86, 0.06, 1.58), mat="larch_warm", uv_scale=0.8)
        # Stone lintel & jambs
        mb.add_box((-0.42, -1.01, 1.79), (1.08, 0.12, 0.16), mat="flagstone", uv_scale=0.8)
        mb.add_box((-0.89, -1.01, 0.94), (0.12, 0.10, 1.60), mat="stone_dark", uv_scale=0.8)
        mb.add_box((0.05, -1.01, 0.94), (0.12, 0.10, 1.60), mat="stone_dark", uv_scale=0.8)
        # Iron strap hinges & latch ring
        for hz in (0.48, 1.38):
            mb.add_box((-0.66, -1.045, hz), (0.40, 0.02, 0.055), mat="iron")
        mb.add_cyl((-0.10, -1.055, 0.92), 0.035, 0.035, 0.02, segs=10, rot_deg=(90, 0, 0), mat="iron")
        # Threshold step
        mb.add_box((-0.42, -1.20, 0.18), (1.08, 0.34, 0.10), mat="flagstone", uv_scale=0.8)
        # Small wooden shuttered window on front right (4-piece stone frame around recessed dark interior)
        # Left/right jambs, sill, and lintel leaving a clean 0.44 x 0.46 opening for glass & mullions
        mb.add_box((0.425, -1.01, 1.24), (0.07, 0.09, 0.46), mat="stone_dark", uv_scale=0.8)
        mb.add_box((0.935, -1.01, 1.24), (0.07, 0.09, 0.46), mat="stone_dark", uv_scale=0.8)
        mb.add_box((0.68, -1.01, 0.975), (0.58, 0.11, 0.07), mat="stone_dark", uv_scale=0.8)
        mb.add_box((0.68, -1.01, 1.505), (0.58, 0.10, 0.07), mat="stone_dark", uv_scale=0.8)
        # Recessed dark interior backing (Y in [-1.005, -0.985])
        mb.add_box((0.68, -0.995, 1.24), (0.44, 0.02, 0.46), mat="niche_dark")
        # Translucent window_glass (Y in [-1.030, -1.015], untextured alphaMode=BLEND)
        mb.add_box((0.68, -1.0225, 1.24), (0.44, 0.015, 0.46), mat="window_glass")
        # Larch cross mullions (slightly staggered Y depth to prevent center coplanar z-fighting)
        mb.add_box((0.68, -1.0390, 1.24), (0.04, 0.015, 0.46), mat="larch")
        mb.add_box((0.68, -1.0375, 1.24), (0.44, 0.012, 0.04), mat="larch")
        # Open timber shutters
        mb.add_box((0.34, -1.05, 1.24), (0.20, 0.03, 0.48), rot_deg=(0, 0, 12), mat="larch", uv_scale=0.9)
        mb.add_box((1.02, -1.05, 1.24), (0.20, 0.03, 0.48), rot_deg=(0, 0, -12), mat="larch", uv_scale=0.9)
        # Side stacked firewood niche under lean-to shelf (+X side)
        mb.add_box((1.38, 0.0, 1.04), (0.42, 1.32, 0.06), mat="larch")
        mb.add_box((1.52, -0.60, 0.60), (0.08, 0.08, 0.88), mat="larch")
        mb.add_box((1.52, 0.60, 0.60), (0.08, 0.08, 0.88), mat="larch")
        for row_i, z in enumerate((0.25, 0.40, 0.55, 0.70, 0.84)):
            for j in range(6):
                ly = -0.46 + j * 0.18 + (0.04 if row_i % 2 else -0.02)
                mb.add_cyl((1.38, ly, z), 0.065, 0.062, 0.34, segs=7, rot_deg=(0, 90, 0), mat="firewood_end")
        return mb

    # -----------------------------------------------------------------------
    # 2) bisse_larch_sluice_section (-1.8 m buried skirt)
    # -----------------------------------------------------------------------
    def build_bisse(mats) -> MeshBuilder:
        mb = MeshBuilder("bisse_larch_sluice_section", mats)
        # Deep stone-and-timber trestle piers
        for px in (-2.05, 0.0, 2.05):
            mb.add_battered_box(px, 0.0, -1.80, 0.10, 0.62, 1.36, 0.48, 1.16, mat="stone", uv_scale=0.7)
            # Timber cap beam + cross braces
            mb.add_box((px, 0.0, 0.16), (0.28, 1.32, 0.14), mat="larch")
            mb.add_box((px, -0.34, 0.44), (0.14, 0.14, 0.50), mat="larch")
            mb.add_box((px, 0.34, 0.44), (0.14, 0.14, 0.50), mat="larch")
            mb.add_beam((px, -0.48, 0.16), (px, -0.34, 0.62), 0.08, 0.08, mat="larch")
            mb.add_beam((px, 0.48, 0.16), (px, 0.34, 0.62), 0.08, 0.08, mat="larch")
        # Horizontal weathered larch trough (5.36 m long)
        mb.add_box((0.0, 0.0, 0.66), (5.36, 0.72, 0.09), mat="larch", uv_scale=0.6)  # bottom
        mb.add_box((0.0, -0.34, 0.90), (5.36, 0.07, 0.48), mat="larch", uv_scale=0.6)  # front side
        mb.add_box((0.0, 0.34, 0.90), (5.36, 0.07, 0.48), mat="larch", uv_scale=0.6)   # back side
        # Iron reinforcement tie-braces around trough
        for bx in (-2.2, -1.1, 0.0, 1.1, 2.2):
            mb.add_box((bx, -0.385, 0.90), (0.05, 0.025, 0.50), mat="iron")
            mb.add_box((bx, 0.385, 0.90), (0.05, 0.025, 0.50), mat="iron")
            mb.add_box((bx, 0.0, 1.14), (0.04, 0.80, 0.03), mat="iron")
        # Shimmering alpine water surface inside trough
        mb.add_box((0.0, 0.0, 0.98), (5.30, 0.60, 0.06), mat="bisse_water", uv_scale=0.65)
        # Wooden diversion sluice gate frame & iron hand-wheel near center
        for sy in (-0.41, 0.41):
            mb.add_box((0.35, sy, 1.24), (0.11, 0.09, 1.16), mat="larch_warm")
        mb.add_box((0.35, 0.0, 1.82), (0.14, 0.96, 0.11), mat="larch_warm")
        mb.add_box((0.35, 0.0, 1.00), (0.05, 0.62, 0.44), mat="larch")  # gate paddle
        mb.add_cyl((0.35, 0.0, 1.56), 0.024, 0.024, 0.96, segs=8, mat="iron")  # threaded rod
        # Hand-wheel rim & spokes
        wheel_z = 2.04
        for a_i in range(8):
            a0 = a_i * math.pi / 4.0
            a1 = (a_i + 1) * math.pi / 4.0
            r = 0.22
            mb.add_beam(
                (0.35 + r * math.cos(a0), r * math.sin(a0), wheel_z),
                (0.35 + r * math.cos(a1), r * math.sin(a1), wheel_z),
                0.032, 0.032, mat="iron",
            )
            if a_i % 2 == 0:
                mb.add_beam((0.35, 0.0, wheel_z), (0.35 + r * math.cos(a0), r * math.sin(a0), wheel_z), 0.024, 0.024, mat="iron")
        # Narrow hiker timber footwalk plank along -Y front edge + simple handrail
        mb.add_box((0.0, -0.66, 0.66), (5.36, 0.42, 0.06), mat="larch_warm", uv_scale=0.65)
        for rx in (-2.05, 0.0, 2.05):
            mb.add_box((rx, -0.82, 1.12), (0.07, 0.07, 0.98), mat="larch")
        mb.add_box((0.0, -0.82, 1.58), (5.36, 0.07, 0.06), mat="larch_warm")
        return mb

    # -----------------------------------------------------------------------
    # 3) valais_hiking_trail_signpost (-1.2 m buried skirt)
    # -----------------------------------------------------------------------
    def build_signpost(mats) -> MeshBuilder:
        mb = MeshBuilder("valais_hiking_trail_signpost", mats)
        # Dry-stone cairn base with deep buried skirt
        mb.add_battered_box(0.0, 0.0, -1.20, 0.12, 1.00, 1.00, 0.80, 0.80, mat="stone", uv_scale=0.9)
        mb.add_cyl((0.0, 0.0, 0.24), 0.34, 0.22, 0.28, segs=8, mat="stone_dark", uv_scale=0.9)
        mb.add_cyl((0.0, 0.0, 0.42), 0.22, 0.14, 0.16, segs=7, mat="flagstone", uv_scale=0.9)
        # Galvanized steel trailhead post + finial cap
        mb.add_cyl((0.0, 0.0, 1.50), 0.042, 0.040, 2.50, segs=12, mat="galv_steel")
        mb.add_cyl((0.0, 0.0, 2.77), 0.056, 0.030, 0.06, segs=12, mat="galv_steel")
        # Red/white/red Swiss Valais Rando trail-blaze plaque on front of post
        mb.add_box((0.0, -0.048, 1.52), (0.28, 0.016, 0.19), mat="galv_steel")
        mb.add_double_sided_sign((0.0, -0.052, 1.52), 0.26, 0.17, "blaze", yaw_deg=0.0, thickness=0.018, label="blaze")

        # 3 crisp yellow Tourisme Pedestre directional blades with chevron tips!
        def add_blade(z_h: float, yaw_deg: float, mat_key: str, length: float = 0.78,
                      point_right: bool = True, label: str = "blade"):
            bh = 0.185
            thick = 0.018
            sign_x = 1.0 if point_right else -1.0
            cx = sign_x * (length * 0.5 + 0.03)
            xf = Euler((0.0, 0.0, math.radians(yaw_deg)), "XYZ").to_matrix()
            ctr = xf @ Vector((cx, 0.0, z_h))
            # Solid yellow aluminum blade core
            mb.add_box(ctr, (length, thick, bh), rot_deg=(0.0, 0.0, yaw_deg), mat="blade_yellow")
            # Collar bracket around post
            mb.add_cyl((0.0, 0.0, z_h), 0.058, 0.058, 0.09, segs=10, mat="galv_steel")
            # Double-sided graphic sign quads offset slightly outside core so zero z-fighting
            mb.add_double_sided_sign(
                ctr, length - 0.02, bh - 0.012, mat_key,
                yaw_deg=yaw_deg, thickness=thick + 0.008, label=label,
            )

        add_blade(2.54, yaw_deg=12.0, mat_key="sign_valere", length=0.80, point_right=True, label="blade_valere")
        add_blade(2.29, yaw_deg=-24.0, mat_key="sign_tourb", length=0.82, point_right=False, label="blade_tourbillon")
        add_blade(2.04, yaw_deg=38.0, mat_key="sign_bisse", length=0.86, point_right=True, label="blade_bisse")
        return mb

    # -----------------------------------------------------------------------
    # 4) valais_heritage_wine_press (-1.6 m buried skirt)
    # -----------------------------------------------------------------------
    def build_wine_press(mats) -> MeshBuilder:
        mb = MeshBuilder("valais_heritage_wine_press", mats)
        # Flagstone plinth skirt
        mb.add_battered_box(0.0, 0.0, -1.60, 0.14, 3.16, 2.46, 2.98, 2.28, mat="stone", uv_scale=0.6)
        mb.add_box((0.0, 0.0, 0.14), (3.00, 2.30, 0.06), mat="flagstone", uv_scale=0.65)
        # 4 chamfered larch canopy posts + diagonal knee braces
        for px in (-1.28, 1.28):
            for py in (-0.92, 0.92):
                mb.add_box((px, py, 1.26), (0.15, 0.15, 2.24), mat="larch")
                # brace along X
                bx_in = px - (0.42 if px > 0 else -0.42)
                mb.add_beam((px, py, 1.92), (bx_in, py, 2.30), 0.09, 0.09, mat="larch")
        # Header beams & pitched lause roof canopy
        mb.add_box((0.0, -0.92, 2.34), (2.78, 0.15, 0.14), mat="larch")
        mb.add_box((0.0, 0.92, 2.34), (2.78, 0.15, 0.14), mat="larch")
        mb.add_box((0.0, -0.66, 2.66), (3.30, 1.48, 0.10), rot_deg=(28.0, 0.0, 0.0), mat="slate", uv_scale=0.72)
        mb.add_box((0.0, 0.66, 2.66), (3.30, 1.48, 0.10), rot_deg=(-28.0, 0.0, 0.0), mat="slate", uv_scale=0.72)
        mb.add_box((0.0, 0.0, 3.04), (3.34, 0.20, 0.08), mat="stone_dark")
        # Traditional Valais wooden screw pressoir (left/center)
        px0 = -0.32
        for lx in (-0.52, 0.52):
            mb.add_box((px0 + lx, 0.0, 0.44), (0.16, 1.10, 0.56), mat="larch")
        mb.add_box((px0, 0.0, 0.74), (1.36, 1.24, 0.10), mat="larch_warm")  # pressing bed
        # Drain spout at front
        mb.add_box((px0, -0.68, 0.72), (0.16, 0.22, 0.08), mat="larch_warm")
        # Slatted circular stave basket + iron hoops
        mb.add_cyl((px0, 0.0, 1.14), 0.44, 0.44, 0.72, segs=14, mat="larch_warm", uv_scale=0.9)
        for hz in (0.90, 1.14, 1.38):
            mb.add_cyl((px0, 0.0, hz), 0.458, 0.458, 0.045, segs=14, mat="iron")
        # Central vertical wooden screw & iron turning yoke/bar
        mb.add_cyl((px0, 0.0, 1.66), 0.068, 0.068, 0.72, segs=10, mat="iron")
        mb.add_box((px0, 0.0, 1.56), (0.96, 0.18, 0.12), mat="larch")
        mb.add_cyl((px0, 0.0, 1.72), 0.032, 0.032, 1.26, segs=8, rot_deg=(0, 90, 18), mat="iron")
        # Banded oak wine barrel beside press
        bx0, by0 = 0.86, 0.18
        mb.add_cyl((bx0, by0, 0.52), 0.27, 0.31, 0.38, segs=12, mat="oak_barrel")
        mb.add_cyl((bx0, by0, 0.80), 0.31, 0.27, 0.38, segs=12, mat="oak_barrel")
        for hz in (0.40, 0.66, 0.90):
            r = 0.315 if abs(hz - 0.66) < 0.08 else 0.292
            mb.add_cyl((bx0, by0, hz), r, r, 0.035, segs=12, mat="iron")
        # Woven Valais harvest brante basket next to barrel
        mb.add_cyl((0.88, -0.52, 0.46), 0.18, 0.27, 0.56, segs=10, mat="wicker")
        return mb

    # -----------------------------------------------------------------------
    # 5) alpine_overlook_picnic_arbor (-1.8 m buried skirt)
    # -----------------------------------------------------------------------
    def build_picnic_arbor(mats) -> MeshBuilder:
        mb = MeshBuilder("alpine_overlook_picnic_arbor", mats)
        # Dry-stone overlook terrace plinth with deep buried skirt
        mb.add_battered_box(0.0, 0.0, -1.80, 0.16, 3.76, 2.96, 3.56, 2.76, mat="stone", uv_scale=0.55)
        mb.add_box((0.0, 0.0, 0.16), (3.60, 2.80, 0.06), mat="flagstone", uv_scale=0.6)
        # Low front stone parapet lip + wooden panoramic railing (-Y front overlook edge)
        mb.add_box((0.0, -1.30, 0.32), (3.44, 0.22, 0.28), mat="stone_dark", uv_scale=0.7)
        for rx in (-1.52, -0.50, 0.50, 1.52):
            mb.add_box((rx, -1.30, 0.78), (0.09, 0.09, 0.76), mat="larch")
        mb.add_box((0.0, -1.30, 1.14), (3.24, 0.12, 0.06), mat="larch_warm")
        mb.add_box((0.0, -1.30, 0.78), (3.20, 0.07, 0.05), mat="larch")
        # 4 timber pergola posts + overhead beams & slats
        for px in (-1.42, 1.42):
            for py in (-0.98, 0.98):
                mb.add_box((px, py, 1.32), (0.14, 0.14, 2.28), mat="larch")
        for py in (-0.98, 0.98):
            mb.add_box((0.0, py, 2.48), (3.46, 0.12, 0.14), mat="larch")
        for rx in (-1.42, -0.71, 0.0, 0.71, 1.42):
            mb.add_box((rx, 0.0, 2.60), (0.09, 2.54, 0.08), mat="larch_warm")
        # Rustic grapevine foliage tufts & hanging clusters draped along pergola slats
        rng = random.Random(71)
        for i in range(16):
            vx = -1.48 + i * 0.20 + rng.uniform(-0.07, 0.07)
            vy = rng.uniform(-0.98, 0.98)
            mb.add_puff((vx, vy, 2.66 + rng.uniform(-0.04, 0.05)), 0.34, 0.28, 0.11,
                        mat="foliage_dark" if i % 2 == 0 else "foliage_mid", seed=200 + i)
            if i % 3 == 0:
                mb.add_puff((vx, vy, 2.50), 0.14, 0.14, 0.11, mat="foliage_dark", seed=300 + i)
                mb.add_puff((vx, vy, 2.38), 0.06, 0.06, 0.10, mat="grape", seed=400 + i)
        # Larch plank picnic table + 2 split benches
        mb.add_box((0.0, 0.0, 0.90), (2.06, 0.86, 0.06), mat="larch_warm", uv_scale=0.65)
        for lx in (-0.72, 0.72):
            mb.add_beam((lx, -0.34, 0.18), (lx, -0.18, 0.88), 0.09, 0.09, mat="larch")
            mb.add_beam((lx, 0.34, 0.18), (lx, 0.18, 0.88), 0.09, 0.09, mat="larch")
            mb.add_box((lx, 0.0, 0.44), (0.08, 1.42, 0.07), mat="larch")
        for by in (-0.64, 0.64):
            mb.add_box((0.0, by, 0.60), (2.02, 0.28, 0.05), mat="larch_warm", uv_scale=0.65)
        return mb

    # -----------------------------------------------------------------------
    # 6) valais_dry_stone_shrine_bench (-1.5 m buried skirt)
    # -----------------------------------------------------------------------
    def build_shrine_bench(mats) -> MeshBuilder:
        mb = MeshBuilder("valais_dry_stone_shrine_bench", mats)
        # Compact flagstone pad with deep buried skirt
        mb.add_battered_box(0.0, 0.0, -1.50, 0.12, 2.58, 1.78, 2.40, 1.60, mat="stone", uv_scale=0.65)
        mb.add_box((0.0, 0.0, 0.12), (2.42, 1.62, 0.06), mat="flagstone", uv_scale=0.7)
        # Traditional Valais stone oratoire niche shrine (left side)
        sx = -0.58
        mb.add_battered_box(sx, 0.12, 0.15, 0.92, 0.92, 0.72, 0.82, 0.64, mat="stone", uv_scale=0.8)
        # Niche side walls & dark recessed back
        mb.add_box((sx - 0.30, 0.12, 1.32), (0.20, 0.56, 0.80), mat="stone", uv_scale=0.8)
        mb.add_box((sx + 0.30, 0.12, 1.32), (0.20, 0.56, 0.80), mat="stone", uv_scale=0.8)
        mb.add_box((sx, 0.28, 1.32), (0.48, 0.22, 0.80), mat="niche_dark")
        mb.add_box((sx, 0.12, 1.72), (0.82, 0.60, 0.14), mat="stone_dark", uv_scale=0.8)
        # Warm votive candle inside niche
        mb.add_cyl((sx, 0.06, 1.02), 0.038, 0.038, 0.14, segs=8, mat="stone_cross")
        mb.add_cyl((sx, 0.06, 1.13), 0.022, 0.010, 0.06, segs=8, mat="candle_glow")
        # Small wrought-iron grille bars across niche front
        for gx in (-0.12, 0.0, 0.12):
            mb.add_cyl((sx + gx, -0.13, 1.30), 0.012, 0.012, 0.72, segs=6, mat="iron")
        mb.add_box((sx, -0.13, 1.30), (0.44, 0.022, 0.022), mat="iron")
        # Pitched slate cap & weathered stone cross finial
        mb.add_box((sx, -0.05, 1.94), (1.02, 0.52, 0.08), rot_deg=(30.0, 0.0, 0.0), mat="slate")
        mb.add_box((sx, 0.29, 1.94), (1.02, 0.52, 0.08), rot_deg=(-30.0, 0.0, 0.0), mat="slate")
        mb.add_box((sx, 0.12, 2.28), (0.09, 0.08, 0.42), mat="stone_cross")
        mb.add_box((sx, 0.12, 2.34), (0.28, 0.08, 0.08), mat="stone_cross")
        # Paired split-log hiker bench on stone supports (right side)
        bx = 0.54
        for ly in (-0.30, 0.26):
            mb.add_box((bx - 0.36, ly, 0.34), (0.20, 0.28, 0.40), mat="stone_dark")
            mb.add_box((bx + 0.36, ly, 0.34), (0.20, 0.28, 0.40), mat="stone_dark")
        mb.add_box((bx, -0.02, 0.56), (1.28, 0.44, 0.09), mat="larch_warm", uv_scale=0.7)
        # Proper hiker backrest: two end uprights + horizontal larch plank
        for rx in (bx - 0.44, bx + 0.44):
            mb.add_box((rx, 0.17, 0.78), (0.07, 0.06, 0.42), mat="larch")
        mb.add_box((bx, 0.14, 0.94), (1.24, 0.05, 0.18), mat="larch_warm", uv_scale=0.7)
        return mb

    # Reset Blender scene
    bpy.ops.wm.read_factory_settings(use_empty=True)
    mats = make_palette()

    builders = {
        "valais_stone_guerite_hut": build_guerite,
        "bisse_larch_sluice_section": build_bisse,
        "valais_hiking_trail_signpost": build_signpost,
        "valais_heritage_wine_press": build_wine_press,
        "alpine_overlook_picnic_arbor": build_picnic_arbor,
        "valais_dry_stone_shrine_bench": build_shrine_bench,
    }

    total_bytes = 0
    for name in PROP_NAMES:
        mb = builders[name](mats)
        gp = out_dir / f"{name}.glb"
        mb.export_glb(gp)
        st = audit_glb(gp)
        total_bytes += st["bytes"]
        print(f"  audit ok: {st['name']} tris={st['tris']} bytes={st['bytes']:,} imgs={st['images']}")
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.25 MiB ({MAX_TOTAL_GLB_BYTES:,})!")
    print(f"[TOTAL GLB SIZE] {total_bytes:,} bytes ({total_bytes / 1024 / 1024:.3f} MiB <= 1.25 MiB)")

    # Render beauty contact sheet + closeup hiking signpost sheet outside repo!
    if preview_dir is not None:
        _render_previews(out_dir, preview_dir)


def _render_previews(out_dir: pathlib.Path, preview_dir: pathlib.Path) -> None:
    import bpy
    from mathutils import Vector

    def reset_scene():
        bpy.ops.wm.read_factory_settings(use_empty=True)
        sc = bpy.context.scene
        sc.render.engine = "BLENDER_WORKBENCH" if False else "CYCLES"
        sc.cycles.device = "CPU"
        sc.cycles.samples = 24
        sc.cycles.use_denoising = False
        sc.render.resolution_x = 1280
        sc.render.resolution_y = 720
        sc.view_settings.view_transform = "Standard"
        world = bpy.data.worlds.new("ValaisSky")
        sc.world = world
        world.use_nodes = True
        bg = world.node_tree.nodes.get("Background")
        if bg:
            bg.inputs[0].default_value = (0.58, 0.72, 0.90, 1.0)
            bg.inputs[1].default_value = 0.85
        # Sun light
        sun_d = bpy.data.lights.new("Sun", type="SUN")
        sun_d.energy = 3.2
        sun_d.color = (1.0, 0.95, 0.86)
        sun = bpy.data.objects.new("Sun", sun_d)
        sun.rotation_euler = (math.radians(52), math.radians(12), math.radians(38))
        sc.collection.objects.link(sun)
        # Warm ground plane at Z=0 so skirts are cleanly buried
        bpy.ops.mesh.primitive_plane_add(size=40.0, location=(0.0, 0.0, 0.0))
        gp = bpy.context.active_object
        gm = bpy.data.materials.new("MeadowGround")
        gm.use_nodes = True
        gm.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.30, 0.36, 0.20, 1.0)
        gm.node_tree.nodes["Principled BSDF"].inputs["Roughness"].default_value = 0.96
        gp.data.materials.append(gm)
        cam_d = bpy.data.cameras.new("Cam")
        cam = bpy.data.objects.new("Cam", cam_d)
        sc.collection.objects.link(cam)
        sc.camera = cam
        return sc, cam

    def aim_cam(cam, pos, target, lens=36.0):
        cam.location = Vector(pos)
        direction = Vector(target) - cam.location
        cam.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
        cam.data.lens = lens

    def import_glb(path: pathlib.Path, loc=(0, 0, 0), rot_z_deg: float = 0.0):
        before = set(bpy.context.scene.objects)
        bpy.ops.import_scene.gltf(filepath=str(path))
        new_objs = [o for o in bpy.context.scene.objects if o not in before]
        for o in new_objs:
            if o.parent is None:
                o.location = (o.location.x + loc[0], o.location.y + loc[1], o.location.z + loc[2])
                o.rotation_euler.z += math.radians(rot_z_deg)

    # 1) Beauty contact sheet (all 6 assets arranged cleanly on alpine meadow)
    sc, cam = reset_scene()
    layout = [
        ("valais_stone_guerite_hut.glb", (-5.4, 2.2, 0.0), 16.0),
        ("bisse_larch_sluice_section.glb", (0.2, 2.8, 0.0), -6.0),
        ("valais_heritage_wine_press.glb", (5.6, 1.8, 0.0), -16.0),
        ("alpine_overlook_picnic_arbor.glb", (-4.4, -3.6, 0.0), 12.0),
        ("valais_hiking_trail_signpost.glb", (0.4, -2.6, 0.0), 0.0),
        ("valais_dry_stone_shrine_bench.glb", (4.0, -3.2, 0.0), -12.0),
    ]
    for fn, loc, rz in layout:
        import_glb(out_dir / fn, loc=loc, rot_z_deg=rz)
    aim_cam(cam, (0.2, -14.2, 5.2), (0.2, -0.2, 1.15), lens=30.0)
    p_beauty = preview_dir / "w13b_beauty_all6.png"
    sc.render.filepath = str(p_beauty)
    bpy.ops.render.render(write_still=True)

    # 2) Closeup hiking signpost signage sheet (front + back readability check!)
    sc, cam = reset_scene()
    sc.render.resolution_x = 1280
    sc.render.resolution_y = 720
    import_glb(out_dir / "valais_hiking_trail_signpost.glb", loc=(-0.75, 0.0, 0.0), rot_z_deg=0.0)
    import_glb(out_dir / "valais_hiking_trail_signpost.glb", loc=(0.75, 0.0, 0.0), rot_z_deg=180.0)
    aim_cam(cam, (0.0, -3.15, 2.15), (0.0, 0.0, 2.08), lens=44.0)
    p_sign = preview_dir / "w13b_signpost_closeup.png"
    sc.render.filepath = str(p_sign)
    bpy.ops.render.render(write_still=True)

    print(f"[W13-B PREVIEW] Rendered {p_beauty} and {p_sign}")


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
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.25 MiB ({MAX_TOTAL_GLB_BYTES:,})!")

    # 2) Load heightmap_05m.u16z WITH zigzag un-mapping matching SionMapLoader.SampleBaseDemBilinear!
    hraw = (SION_MAP_DIR / "heightmap_05m.u16z").read_bytes()
    magic, ver, gr, min_y, scale, _ = struct.unpack_from("<4sIIffI", hraw, 0)
    if magic != b"RDHM" or ver != 2:
        raise RuntimeError("Unexpected heightmap_05m.u16z format")
    zz = np.frombuffer(zlib.decompress(hraw[24:]), dtype="<u2").reshape(gr, gr)
    diff = ((zz.astype(np.int32) >> 1) ^ -(zz.astype(np.int32) & 1)).astype(np.int64)
    col0 = np.cumsum(diff[:, 0]) & 0xFFFF
    q = np.empty((gr, gr), dtype=np.int64)
    q[:, 0] = col0
    q[:, 1:] = (col0[:, None] + np.cumsum(diff[:, 1:], axis=1)) & 0xFFFF
    hm = (min_y + q.astype(np.float32) * scale).astype(np.float32)
    dem_step = 3072.0 / (gr - 1)

    def sample_hm(x: float, z: float) -> float:
        fx = min(max((x + 1536.0) / dem_step, 0.0), gr - 1.0001)
        fz = min(max((z + 1536.0) / dem_step, 0.0), gr - 1.0001)
        ix, iz = int(fx), int(fz)
        tx, tz = fx - ix, fz - iz
        return float(
            (hm[iz, ix] * (1.0 - tx) + hm[iz, ix + 1] * tx) * (1.0 - tz)
            + (hm[iz + 1, ix] * (1.0 - tx) + hm[iz + 1, ix + 1] * tx) * tz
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

    def sample_grad(x: float, z: float, eps: float = 2.0) -> tuple[float, float, float]:
        gx = (sample_hm(x + eps, z) - sample_hm(x - eps, z)) / (2.0 * eps)
        gz = (sample_hm(x, z + eps) - sample_hm(x, z - eps)) / (2.0 * eps)
        return gx, gz, math.degrees(math.atan(math.hypot(gx, gz)))

    def _local_to_world(x: float, z: float, yaw_deg: float, lx: float, lz: float) -> tuple[float, float]:
        yr = math.radians(yaw_deg)
        c, s = math.cos(yr), math.sin(yr)
        return (x + lx * c + lz * s, z - lx * s + lz * c)

    def sample_dense_grid(x: float, z: float, yaw_deg: float,
                          xmin: float, xmax: float, zmin: float, zmax: float,
                          scale_f: float = 1.0, step: float = 0.5) -> list[tuple[float, float]]:
        x0, x1 = xmin * scale_f, xmax * scale_f
        z0, z1 = zmin * scale_f, zmax * scale_f
        nx = max(2, int(math.ceil((x1 - x0) / step)))
        nz = max(2, int(math.ceil((z1 - z0) / step)))
        xs = np.linspace(x0, x1, nx + 1)
        zs = np.linspace(z0, z1, nz + 1)
        return [_local_to_world(x, z, yaw_deg, float(lx), float(lz)) for lx in xs for lz in zs]

    # 3) Load surface mask (water alpha), RSTR, RCGA, buildings_cga.bin, tracks_sion.rdtk, crossings, trees
    smask = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface_mask.png"))
    mh, mw = smask.shape[:2]

    def water_alpha(x: float, z: float) -> int:
        if smask.shape[2] < 4:
            return 0
        mx = int(np.clip((x + 1536.0) / 3072.0 * mw, 0, mw - 1))
        mz = int(np.clip((z + 1536.0) / 3072.0 * mh, 0, mh - 1))
        return int(smask[mz, mx, 3])

    rstr = pcp.RstrIndex(SION_MAP_DIR / "streets_sion.rstr")
    rcga = pcp.RcgaIndex(SION_MAP_DIR / "tiles")

    # Quick AABB prefilter from buildings_cga.bin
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

    # Lazy-loaded RCGA triangle grid for real footprint checks
    rcga_tile_cache: dict[tuple[int, int], list] = {}

    def inside_rcga_tri(x: float, z: float, r: float = 0.35) -> bool:
        tx = int(math.floor((x + 1536.0) / 192.0))
        tz = int(math.floor((z + 1536.0) / 192.0))
        key = (tx, tz)
        if key not in rcga_tile_cache:
            all_tris, _ = rcga.load_tile(tx, tz)
            rcga_tile_cache[key] = all_tris
        probes = ((x, z), (x + r, z), (x - r, z), (x, z + r), (x, z - r))
        for at in rcga_tile_cache[key]:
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

    def near_building_aabb(x: float, z: float, pad: float = 2.0) -> bool:
        gx0, gx1 = int(math.floor((x - pad) / 24.0)), int(math.floor((x + pad) / 24.0))
        gz0, gz1 = int(math.floor((z - pad) / 24.0)), int(math.floor((z + pad) / 24.0))
        for gx in range(gx0, gx1 + 1):
            for gz in range(gz0, gz1 + 1):
                for bx0, bx1, bz0, bz1 in b_grid.get((gx, gz), ()):
                    if x + pad >= bx0 and x - pad <= bx1 and z + pad >= bz0 and z - pad <= bz1:
                        return True
        return False

    # Graded tracks & crossing ramps
    rdtk_raw = (SION_MAP_DIR / "tracks_sion.rdtk").read_bytes()
    _, _, r_cnt, _, _, _ = struct.unpack_from("<4sIIffI", rdtk_raw, 0)
    tracks = [struct.unpack_from("<5f", rdtk_raw, 24 + i * 44) for i in range(r_cnt)]
    crossings_doc = json.loads((SION_MAP_DIR / "crossings_sion.json").read_text(encoding="utf-8"))
    ramps = [
        (float(r["x"]), float(r["z"]), float(r["yawRad"]), float(r["halfLen"]), float(r["halfWidth"]))
        for r in crossings_doc.get("ramps", [])
    ]

    t_grid: dict[tuple[int, int], list[tuple[float, float, float, float, float]]] = {}
    for trk in tracks:
        cx, cz, yaw, hl, hw = trk
        rad = math.hypot(hl, hw) + 18.0
        for gx in range(int(math.floor((cx - rad) / 40.0)), int(math.floor((cx + rad) / 40.0)) + 1):
            for gz in range(int(math.floor((cz - rad) / 40.0)), int(math.floor((cz + rad) / 40.0)) + 1):
                t_grid.setdefault((gx, gz), []).append(trk)
    rmp_grid: dict[tuple[int, int], list[tuple[float, float, float, float, float]]] = {}
    for rmp in ramps:
        cx, cz, yaw, hl, hw = rmp
        rad = math.hypot(hl, hw) + 18.0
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

    # Trees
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
            ex, ez = float(it["x"]), float(it["z"])
            exist_grid.setdefault((int(math.floor(ex / 20.0)), int(math.floor(ez / 20.0))), []).append((ex, ez, kname))

    # Also load landmark manifests under assets/maps/sion/landmarks/**
    lm_dir = SION_MAP_DIR / "landmarks"
    if lm_dir.exists():
        for p in sorted(lm_dir.rglob("*.json")):
            try:
                data = json.loads(p.read_text(encoding="utf-8"))
            except Exception:
                continue
            items = data if isinstance(data, list) else data.get("placements", [])
            if isinstance(items, list):
                for it in items:
                    if isinstance(it, dict) and "x" in it and "z" in it:
                        ex, ez = float(it["x"]), float(it["z"])
                        exist_grid.setdefault((int(math.floor(ex / 20.0)), int(math.floor(ez / 20.0))), []).append((ex, ez, p.stem))

    def min_exist_dist(x: float, z: float) -> float:
        gx, gz = int(math.floor(x / 20.0)), int(math.floor(z / 20.0))
        best = 999.0
        for dx in (-1, 0, 1):
            for dz in (-1, 0, 1):
                for ex, ez, _kn in exist_grid.get((gx + dx, gz + dz), ()):
                    d = math.hypot(x - ex, z - ez)
                    if d < best:
                        best = d
        return best

    # 4) Target Valais hillside belts (strictly z < -260 OR eastern foothills x > 550)
    belts = [
        ("montorge_west",        -1020, -520, -760, -320),
        ("gravelone_north",       -520, -140, -760, -360),
        ("valere_tourb_approach", -120,  210, -680, -290),
        ("clavau_upper_flanks",    190,  620, -820, -450),
        ("lentine_ne_slopes",      560, 1020, -800, -270),
        ("east_foothills",         570, 1120, -250,  340),
        ("borgne_gorge_trails",    570, 1120,  350,  900),
    ]

    def validate_pose(name: str, group: str, x: float, z: float, yaw_deg: float, scale_f: float,
                      placed_list: list[dict]) -> dict | None:
        # Must live inside northern hillside (z < -260) or eastern foothills (x > 550)
        if not (z < -260.0 or x > 550.0):
            return None
        if water_alpha(x, z) > 0:
            return None
        if rstr.sample(x, z) is not None:
            return None
        if min_track_dist(x, z) < 12.0:
            return None
        if min_tree_dist(x, z) < 4.5:
            return None
        if min_exist_dist(x, z) < 8.5:
            return None
        if near_building_aabb(x, z, pad=3.5):
            return None
        # Self-spacing >= 12 m (tighter than prior kits but still scenic clusters)
        for p in placed_list:
            if math.hypot(x - p["x"], z - p["z"]) < 14.0:
                return None

        sp = PROP_SPECS[name]
        bxmin, bxmax, bzmin, bzmax, bymin = glb_bounds[name]
        pad_top = sp["pad_top"] * scale_f
        skirt_depth = -bymin * scale_f
        pts = sample_dense_grid(x, z, yaw_deg, bxmin, bxmax, bzmin, bzmax, scale_f=scale_f, step=0.5)

        # Check every interior point for RSTR, water, RCGA tris, buildings, tracks, trees, prior props
        for px, pz in pts:
            if water_alpha(px, pz) > 0:
                return None
            if rstr.sample(px, pz) is not None:
                return None
            if inside_rcga_tri(px, pz, r=0.35):
                return None

        cy = sample_hm(x, z)
        ys = sample_hm_batch(pts)
        y_min = float(np.min(ys))
        y_max = float(np.max(ys))
        slope_span = y_max - y_min
        if slope_span > 1.20:
            return None

        # Pad top + yOffset >= max_dense_y + 0.045 m
        y_off = round(max(0.0, (y_max - cy) + 0.050 - pad_top), 3)
        pad_margin = (cy + y_off + pad_top) - y_max
        skirt_margin = y_min - (cy + y_off - skirt_depth)
        if pad_margin < 0.045 or skirt_margin <= 0.30:
            return None

        _gx, _gz, slope_deg = sample_grad(x, z)
        return {
            "kit": "props/valais_hillside_bisses",
            "asset": name,
            "group": group,
            "x": round(x, 3),
            "z": round(z, 3),
            "yOffset": y_off,
            "yawDeg": round(yaw_deg, 2),
            "scale": round(scale_f, 3),
            "alignToSlope": False,
            "cullDistM": sp["cull"],
            "shadow": True,
            "grounding": "terrain",
            "demY": round(cy, 3),
            "slopeDeg": round(slope_deg, 1),
            "slopeSpanM": round(slope_span, 3),
            "skirtMarginM": round(skirt_margin, 3),
            "padMarginM": round(pad_margin, 3),
        }

    # Build shuffled pool of candidate spots across all 7 belts
    rng = random.Random(13022026)
    candidates: list[tuple[str, float, float]] = []
    for gname, x0, x1, z0, z1 in belts:
        for x in range(x0, x1, 22):
            for z in range(z0, z1, 22):
                candidates.append((gname, float(x) + rng.uniform(-7.0, 7.0), float(z) + rng.uniform(-7.0, 7.0)))
    rng.shuffle(candidates)

    placed: list[dict] = []
    counts = Counter()

    # Round-robin across asset types so every belt gets a rich mix of Valais hillside craft
    order: list[str] = []
    rem = dict(TARGET_COUNTS)
    while any(rem.values()):
        for n in PROP_NAMES:
            if rem[n] > 0:
                order.append(n)
                rem[n] -= 1

    cand_idx = 0
    for asset_name in order:
        found = False
        tries = 0
        while cand_idx < len(candidates) and tries < 260:
            gname, cx, cz = candidates[cand_idx]
            cand_idx += 1
            tries += 1
            gx, gz, _ = sample_grad(cx, cz)
            # Orient contour-aligned for bisse/arbor/guerite, varied for signpost/shrine/press
            if asset_name == "bisse_larch_sluice_section":
                yaw_deg = math.degrees(math.atan2(-gz, gx)) if math.hypot(gx, gz) > 0.02 else rng.uniform(0, 360)
            elif asset_name in ("valais_stone_guerite_hut", "alpine_overlook_picnic_arbor"):
                # Face downhill for scenic Rhone valley overlook!
                yaw_deg = math.degrees(math.atan2(-gx, -gz)) if math.hypot(gx, gz) > 0.02 else rng.uniform(-35, 35)
            else:
                yaw_deg = rng.uniform(0.0, 360.0)
            scale_f = rng.uniform(0.96, 1.04)
            rec = validate_pose(asset_name, gname, cx, cz, yaw_deg, scale_f, placed)
            if rec is not None:
                placed.append(rec)
                counts[asset_name] += 1
                found = True
                break
        if not found:
            print(f"[WARN] Could not place extra {asset_name} (placed {counts[asset_name]}/{TARGET_COUNTS[asset_name]})")

    if not (65 <= len(placed) <= 85):
        raise RuntimeError(f"Placed count {len(placed)} outside target window [65, 85]!")

    # Final hard-contract audit pass over all placed entries
    rstr_hits = sum(1 for p in placed if rstr.sample(p["x"], p["z"]) is not None)
    water_hits = sum(1 for p in placed if water_alpha(p["x"], p["z"]) > 0)
    min_tr = min(min_track_dist(p["x"], p["z"]) for p in placed)
    min_tree = min(min_tree_dist(p["x"], p["z"]) for p in placed)
    min_ex = min(min_exist_dist(p["x"], p["z"]) for p in placed)
    worst_skirt = min(p["skirtMarginM"] for p in placed)
    worst_pad = min(p["padMarginM"] for p in placed)
    max_span = max(p["slopeSpanM"] for p in placed)

    assert rstr_hits == 0, f"rstr_hits={rstr_hits}"
    assert water_hits == 0, f"water_hits={water_hits}"
    assert worst_skirt > 0.30, f"worst_skirt={worst_skirt}"
    assert worst_pad >= 0.045, f"worst_pad={worst_pad}"
    assert max_span <= 1.20, f"max_span={max_span}"

    grp_counts = Counter(p["group"] for p in placed)
    manifest = {
        "version": 1,
        "zone": "valais_hillside_bisses",
        "bounds": {
            "wx": [-1050, 1150],
            "wz": [-840, 920],
        },
        "notes": (
            "W13-B: Valais hillside vineyard guerites, historic larch bisses, yellow Tourisme Pedestre "
            "hiking signposts, heritage wine presses, vine-draped overlook arbors, and wayside stone "
            "oratoires. Grounded strictly to heightmap_05m.u16z (zigzag decoded, step=3072/(gr-1)) "
            "with dense 0.5 m interior audits and deep -1.2..-2.0 m buried skirts. Zero C# edits."
        ),
        "total_bytes": total_bytes,
        "count": len(placed),
        "rstr_hits": rstr_hits,
        "water_hits": water_hits,
        "min_graded_cut_dist_m": round(min_tr, 2),
        "min_tree_dist_m": round(min_tree, 2),
        "min_existing_prop_dist_m": round(min_ex, 2),
        "worst_skirt_margin_m": round(worst_skirt, 3),
        "worst_pad_margin_m": round(worst_pad, 3),
        "max_slope_span_m": round(max_span, 3),
        "counts_by_asset": dict(counts),
        "counts_by_group": dict(grp_counts),
        "placements": placed,
    }
    out_json = out_dir / "placements.json"
    out_json.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print(f"[PLACEMENTS OK] count={len(placed)} total_glb={total_bytes:,}B ({total_bytes/1024/1024:.3f} MiB)")
    print(f"  rstr_hits={rstr_hits} water_hits={water_hits} min_track={min_tr:.2f}m min_tree={min_tree:.2f}m min_exist={min_ex:.2f}m")
    print(f"  worst_skirt_margin={worst_skirt:.3f}m worst_pad_margin={worst_pad:.3f}m max_slope_span={max_span:.3f}m")
    print(f"  by_asset={dict(counts)}")
    print(f"  by_group={dict(grp_counts)}")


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
