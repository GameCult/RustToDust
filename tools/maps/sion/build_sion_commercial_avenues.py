#!/usr/bin/env python3
"""High-craft Blender 5.3.1 generator & grounded placement builder for Wave 14-B:
Sion Modern Commercial Avenues & Cafe-Terrace Boulevards (`sion_commercial_avenues`).

Outputs (strictly inside owned paths):
  - assets/kits/sion/props/sion_commercial_avenues/swiss_citylight_poster_vitrine.glb
  - assets/kits/sion/props/sion_commercial_avenues/boulevard_cafe_parasol_set.glb
  - assets/kits/sion/props/sion_commercial_avenues/swiss_pharmacy_clock_column.glb
  - assets/kits/sion/props/sion_commercial_avenues/modern_stainless_drinking_fountain.glb
  - assets/kits/sion/props/sion_commercial_avenues/swiss_architectural_bike_rack.glb
  - assets/kits/sion/props/sion_commercial_avenues/boulevard_corten_tree_bench_bay.glb
  - assets/kits/sion/props/sion_commercial_avenues/placements.json

Hard Contracts:
  - Uncompressed GLB v2, embedded image/jpeg PBR textures only (NO Draco / meshopt / KTX2,
    doubleSided=false, zero *_lod1.glb).
  - Total GLB footprint strictly <= 1.25 MiB (1,310,720 bytes).
  - Translucent glazing strictly named `window_glass` (untextured, alphaMode: "BLEND").
  - Emissive signage/elements use `KHR_materials_emissive_strength`.
  - Outward graphic quads built explicitly without recalc_face_normals; assert dot > 0.99
    and non-mirrored UV tangent (viewer's right = +u).
  - Buried skirts down to -0.90 m, granite plinth/pad top at +0.12 m.
  - Grounded on RSTR sidewalks/plazas (`grounding: "street"`, surfaceClass in {1,2,4},
    zero carriageway markings), dense 0.5 m interior grid audit:
      * pad_top + yOffset - max_rstr_y >= 0.045 m
      * min_rstr_y - (center_rstr_y + yOffset - skirt_depth) > 0.25 m
      * max_rstr_dy <= 0.30 m
  - Clearances: zero overlap with RCGA buildings, RSTR carriageways/markings, tracks,
    crossings, trees, water pixels, and >= 4.5 m from ALL prior curated manifests.
  - Zero C# edits; auto-loaded by SionCuratedPropsRenderer.

Usage:
  1) Build GLBs + beauty/closeup renders (Blender 5.3.1):
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/build_sion_commercial_avenues.py -- \\
       --preview-dir <scratch/artist-w14b>

  2) Sample, validate & write placements.json (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/build_sion_commercial_avenues.py \\
       --place-only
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
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "sion_commercial_avenues"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
MAX_TOTAL_GLB_BYTES = int(1.25 * 1024 * 1024)  # 1,310,720 bytes hard ceiling

PROP_NAMES = [
    "swiss_citylight_poster_vitrine",
    "boulevard_cafe_parasol_set",
    "swiss_pharmacy_clock_column",
    "modern_stainless_drinking_fountain",
    "swiss_architectural_bike_rack",
    "boulevard_corten_tree_bench_bay",
]

# Plinth top (+Y glTF), skirt depth (-Y glTF), cull distance (m)
PROP_SPECS: dict[str, dict[str, float]] = {
    "swiss_citylight_poster_vitrine":     {"pad_top": 0.12, "skirt": 0.90, "cull": 360.0},
    "boulevard_cafe_parasol_set":         {"pad_top": 0.12, "skirt": 0.90, "cull": 380.0},
    "swiss_pharmacy_clock_column":        {"pad_top": 0.12, "skirt": 0.90, "cull": 420.0},
    "modern_stainless_drinking_fountain": {"pad_top": 0.12, "skirt": 0.90, "cull": 300.0},
    "swiss_architectural_bike_rack":      {"pad_top": 0.12, "skirt": 0.90, "cull": 360.0},
    "boulevard_corten_tree_bench_bay":    {"pad_top": 0.12, "skirt": 0.90, "cull": 380.0},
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
            raise RuntimeError(f"Translucent glass material must be strictly 'window_glass', got '{mn}' in {glb_path.name}")
        if mn == "window_glass":
            if m.get("pbrMetallicRoughness", {}).get("baseColorTexture") is not None:
                raise RuntimeError(f"window_glass must stay untextured in {glb_path.name}")
            if m.get("alphaMode") != "BLEND":
                raise RuntimeError(f"window_glass must have alphaMode='BLEND', got {m.get('alphaMode')} in {glb_path.name}")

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

    tmp_tex = pathlib.Path(tempfile.mkdtemp(prefix="sion_w14b_tex_"))

    def _load_font(size: int, bold: bool = True, serif: bool = False):
        candidates = []
        if serif:
            candidates += [
                r"C:\Windows\Fonts\georgiab.ttf" if bold else r"C:\Windows\Fonts\georgia.ttf",
                r"C:\Windows\Fonts\timesbd.ttf" if bold else r"C:\Windows\Fonts\times.ttf",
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
            iy0 = np.floor(fy).astype(np.int32) % freq
            ix0 = np.floor(fx).astype(np.int32) % freq
            iy1 = (iy0 + 1) % freq
            ix1 = (ix0 + 1) % freq
            ty = fy - np.floor(fy)
            tx = fx - np.floor(fx)
            ty = ty * ty * (3.0 - 2.0 * ty)
            tx = tx * tx * (3.0 - 2.0 * tx)
            v00 = g[iy0[:, None], ix0[None, :]]
            v10 = g[iy0[:, None], ix1[None, :]]
            v01 = g[iy1[:, None], ix0[None, :]]
            v11 = g[iy1[:, None], ix1[None, :]]
            v0 = v00 * (1.0 - tx[None, :]) + v10 * tx[None, :]
            v1 = v01 * (1.0 - tx[None, :]) + v11 * tx[None, :]
            acc += (v0 * (1.0 - ty[:, None]) + v1 * ty[:, None]) * amp
            tw += amp
        return acc / max(tw, 1e-6)

    def _save_jpg(arr: np.ndarray, name: str, quality: int = 86) -> pathlib.Path:
        p = tmp_tex / name
        u8 = np.clip(arr * 255.0, 0, 255).astype(np.uint8)
        Image.fromarray(u8, mode="RGB").save(p, format="JPEG", quality=quality, optimize=True)
        return p

    # -----------------------------------------------------------------------
    # Generate compact, crisp procedural JPEG textures + Swiss graphic posters
    # -----------------------------------------------------------------------

    def generate_textures() -> dict[str, pathlib.Path]:
        tex: dict[str, pathlib.Path] = {}

        # 1) Valais speckled granite (256x256)
        r = 256
        n1 = _tile_fbm(r, [(6, 0.5), (14, 0.3), (32, 0.2)], 101)
        n2 = _tile_fbm(r, [(24, 0.5), (64, 0.5)], 102)
        base = 0.54 + 0.16 * (n1 - 0.5) + 0.18 * (n2 - 0.5)
        speck = np.random.default_rng(103).random((r, r), dtype=np.float32)
        dark = (speck < 0.08).astype(np.float32)
        lite = (speck > 0.93).astype(np.float32)
        base = base * (1.0 - 0.35 * dark) + 0.14 * lite
        gran = np.stack([base * 1.01, base * 1.00, base * 0.98], axis=-1)
        tex["granite"] = _save_jpg(gran, "granite.jpg", 82)

        # 2) Brushed stainless steel (256x256)
        rng = np.random.default_rng(202)
        streaks = rng.normal(0.0, 0.032, (r, 1)).astype(np.float32)
        micro = _tile_fbm(r, [(8, 0.5), (32, 0.5)], 203)
        st = 0.77 + np.repeat(streaks, r, axis=1) + 0.05 * (micro - 0.5)
        tex["stainless"] = _save_jpg(np.stack([st * 0.99, st * 1.00, st * 1.03], axis=-1), "stainless.jpg", 82)

        # 3) Light European oak slats (256x256)
        yy = np.linspace(0.0, 1.0, r, dtype=np.float32)[:, None]
        g1 = _tile_fbm(r, [(4, 0.6), (16, 0.4)], 301)
        grain = 0.5 + 0.5 * np.sin((yy * 28.0 + g1 * 2.2) * math.pi)
        plank = np.sin(np.linspace(0, 6 * math.pi, r, dtype=np.float32))[:, None]
        seam = (np.abs(plank) < 0.07).astype(np.float32)
        oak_r = (0.68 + 0.11 * grain) * (1.0 - 0.32 * seam)
        oak_g = (0.50 + 0.09 * grain) * (1.0 - 0.32 * seam)
        oak_b = (0.31 + 0.06 * grain) * (1.0 - 0.32 * seam)
        tex["oak"] = _save_jpg(np.stack([oak_r, oak_g, oak_b], axis=-1), "oak.jpg", 84)

        # 4) Weathered Corten steel (256x256)
        c1 = _tile_fbm(r, [(4, 0.5), (10, 0.3), (24, 0.2)], 401)
        c2 = _tile_fbm(r, [(12, 0.5), (36, 0.5)], 402)
        cr = 0.54 + 0.22 * (c1 - 0.5) + 0.08 * (c2 - 0.5)
        cg = 0.25 + 0.14 * (c1 - 0.5) + 0.05 * (c2 - 0.5)
        cb = 0.12 + 0.06 * (c1 - 0.5)
        tex["corten"] = _save_jpg(np.stack([cr, cg, cb], axis=-1), "corten.jpg", 84)

        # 5) Dark anthracite powdercoat (128x128)
        m1 = _tile_fbm(128, [(6, 0.6), (18, 0.4)], 501)
        an = 0.14 + 0.03 * (m1 - 0.5)
        tex["anthracite"] = _save_jpg(np.stack([an * 0.98, an * 1.00, an * 1.06], axis=-1), "anthracite.jpg", 80)

        # 6) Poster Front: FESTIVAL DE SION · VALAIS (384x512)
        im = Image.new("RGB", (384, 512), (244, 240, 232))
        d = ImageDraw.Draw(im)
        # Bold Swiss International Typographic blocks
        d.rectangle([0, 0, 384, 148], fill=(138, 22, 36))      # Valais burgundy header
        d.rectangle([0, 148, 384, 158], fill=(22, 24, 28))
        # Geometric Alpine sun & twin peaks (Valere & Tourbillon homage)
        d.ellipse([236, 186, 336, 286], fill=(214, 158, 42))
        d.polygon([(0, 412), (112, 232), (232, 412)], fill=(38, 44, 54))
        d.polygon([(140, 412), (262, 266), (384, 412)], fill=(86, 94, 108))
        d.polygon([(112, 232), (144, 286), (116, 278), (94, 294)], fill=(246, 244, 240))
        d.rectangle([0, 412, 384, 512], fill=(22, 24, 28))
        d.text((24, 26), "FESTIVAL", font=_load_font(44, True), fill=(248, 245, 240))
        d.text((24, 78), "DE SION", font=_load_font(44, True), fill=(248, 245, 240))
        d.text((24, 428), "VALAIS · ÉTÉ", font=_load_font(28, True), fill=(248, 245, 240))
        d.text((24, 468), "CONCERTS · PLACE DU MIDI", font=_load_font(17, False), fill=(218, 200, 162))
        # Tiny APG|SGA mark
        d.text((294, 474), "APG|SGA", font=_load_font(13, True), fill=(160, 166, 174))
        p_front = tmp_tex / "poster_festival.jpg"
        im.save(p_front, format="JPEG", quality=86, optimize=True)
        tex["poster_front"] = p_front

        # 7) Poster Back: EXPOSITION · MUSÉE D'ART (384x512)
        im2 = Image.new("RGB", (384, 512), (238, 242, 244))
        d2 = ImageDraw.Draw(im2)
        d2.rectangle([0, 0, 384, 162], fill=(18, 72, 82))     # Modern teal header
        d2.rectangle([28, 198, 232, 382], fill=(22, 24, 28))
        d2.rectangle([52, 222, 208, 358], fill=(216, 102, 58))
        d2.rectangle([168, 264, 356, 396], fill=(18, 72, 82))
        d2.rectangle([196, 290, 328, 370], fill=(244, 242, 236))
        d2.rectangle([0, 412, 384, 512], fill=(22, 24, 28))
        d2.text((24, 26), "EXPOSITION", font=_load_font(40, True), fill=(245, 248, 248))
        d2.text((24, 82), "MUSÉE D'ART", font=_load_font(36, True), fill=(224, 238, 238))
        d2.text((24, 126), "SION · CANTON DU VALAIS", font=_load_font(16, False), fill=(186, 214, 218))
        d2.text((24, 428), "LUMIERES ALPINES", font=_load_font(25, True), fill=(248, 245, 240))
        d2.text((24, 468), "MA–DI  11H00–18H00", font=_load_font(17, False), fill=(176, 210, 214))
        d2.text((294, 474), "APG|SGA", font=_load_font(13, True), fill=(160, 166, 174))
        p_back = tmp_tex / "poster_expo.jpg"
        im2.save(p_back, format="JPEG", quality=86, optimize=True)
        tex["poster_back"] = p_back

        # 8) Cafe Chalkboard A-frame: CAFÉ · CROISSANT · APÉRO (256x384)
        imc = Image.new("RGB", (256, 384), (26, 28, 30))
        dc = ImageDraw.Draw(imc)
        dc.rectangle([10, 10, 246, 374], outline=(212, 182, 118), width=3)
        dc.rectangle([18, 18, 238, 366], outline=(116, 104, 78), width=1)
        dc.text((42, 42), "BOULEVARD", font=_load_font(26, True), fill=(216, 182, 108))
        dc.line([40, 82, 216, 82], fill=(216, 182, 108), width=2)
        dc.text((34, 104), "CAFÉ", font=_load_font(38, True, serif=True), fill=(244, 240, 232))
        dc.text((30, 162), "CROISSANT", font=_load_font(28, True, serif=True), fill=(244, 240, 232))
        dc.text((34, 214), "APÉRO", font=_load_font(36, True, serif=True), fill=(224, 128, 114))
        dc.line([40, 274, 216, 274], fill=(164, 152, 124), width=2)
        dc.text((44, 294), "Fendant · Petite Arvine", font=_load_font(16, False, serif=True), fill=(218, 214, 200))
        dc.text((66, 326), "TERRASSE · SION", font=_load_font(15, True), fill=(216, 182, 108))
        p_chalk = tmp_tex / "cafe_chalkboard.jpg"
        imc.save(p_chalk, format="JPEG", quality=86, optimize=True)
        tex["chalkboard"] = p_chalk

        # 9) Swiss Pharmacy Digital Readout: PHARMACIE · SION · 14°C (256x384)
        imp = Image.new("RGB", (256, 384), (16, 20, 24))
        dp = ImageDraw.Draw(imp)
        dp.rectangle([8, 8, 248, 376], outline=(52, 188, 104), width=4)
        # Small header cross
        dp.rectangle([108, 30, 148, 86], fill=(42, 206, 102))
        dp.rectangle([90, 44, 166, 72], fill=(42, 206, 102))
        dp.text((32, 112), "PHARMACIE", font=_load_font(31, True), fill=(238, 246, 242))
        dp.text((78, 156), "SION", font=_load_font(36, True), fill=(92, 232, 142))
        dp.line([36, 212, 220, 212], fill=(56, 78, 72), width=2)
        dp.text((62, 230), "14°C", font=_load_font(56, True), fill=(116, 250, 154))
        dp.text((66, 306), "10:42", font=_load_font(44, True), fill=(230, 248, 236))
        p_pharm = tmp_tex / "pharmacy_readout.jpg"
        imp.save(p_pharm, format="JPEG", quality=86, optimize=True)
        tex["pharmacy"] = p_pharm

        # 10) Dark slate/terrace paver (256x256)
        s1 = _tile_fbm(r, [(4, 0.5), (12, 0.35), (28, 0.15)], 601)
        yy2, xx2 = np.mgrid[0:r, 0:r]
        grid_x = (xx2 % 64) < 3
        grid_y = (yy2 % 64) < 3
        seam2 = (grid_x | grid_y).astype(np.float32)
        sl = (0.31 + 0.08 * (s1 - 0.5)) * (1.0 - 0.35 * seam2)
        tex["slate"] = _save_jpg(np.stack([sl * 0.98, sl * 1.00, sl * 1.03], axis=-1), "slate.jpg", 82)

        return tex

    tex_paths = generate_textures()

    # -----------------------------------------------------------------------
    # Material Builders (Strict glTF v2 compliance)
    # -----------------------------------------------------------------------

    def _clear_scene() -> None:
        bpy.ops.wm.read_factory_settings(use_empty=True)

    def _make_tex_mat(
        name: str,
        img_path: pathlib.Path,
        roughness: float = 0.65,
        metallic: float = 0.0,
        emissive_strength: float = 0.0,
    ):
        mat = bpy.data.materials.new(name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        nt = mat.node_tree
        nt.nodes.clear()
        out = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        bsdf.inputs["Roughness"].default_value = roughness
        bsdf.inputs["Metallic"].default_value = metallic
        img = bpy.data.images.load(str(img_path), check_existing=True)
        img.pack()
        tex_n = nt.nodes.new("ShaderNodeTexImage")
        tex_n.image = img
        nt.links.new(tex_n.outputs["Color"], bsdf.inputs["Base Color"])
        if emissive_strength > 0.0:
            nt.links.new(tex_n.outputs["Color"], bsdf.inputs["Emission Color"])
            bsdf.inputs["Emission Strength"].default_value = emissive_strength
        nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
        return mat

    def _make_solid_mat(
        name: str,
        rgb: tuple[float, float, float],
        roughness: float = 0.55,
        metallic: float = 0.0,
        alpha: float = 1.0,
        emissive_rgb: tuple[float, float, float] | None = None,
        emissive_strength: float = 0.0,
    ):
        mat = bpy.data.materials.new(name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        nt = mat.node_tree
        nt.nodes.clear()
        out = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        bsdf.inputs["Base Color"].default_value = (rgb[0], rgb[1], rgb[2], 1.0)
        bsdf.inputs["Roughness"].default_value = roughness
        bsdf.inputs["Metallic"].default_value = metallic
        if alpha < 1.0:
            bsdf.inputs["Alpha"].default_value = alpha
            if hasattr(mat, "blend_method"):
                mat.blend_method = "BLEND"
        if emissive_rgb is not None and emissive_strength > 0.0:
            bsdf.inputs["Emission Color"].default_value = (emissive_rgb[0], emissive_rgb[1], emissive_rgb[2], 1.0)
            bsdf.inputs["Emission Strength"].default_value = emissive_strength
        nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
        return mat

    def _make_window_glass():
        # Strictly untextured, named "window_glass", alphaMode BLEND
        return _make_solid_mat("window_glass", (0.76, 0.86, 0.90), roughness=0.06, metallic=0.05, alpha=0.24)

    # -----------------------------------------------------------------------
    # BMesh Geometry Helpers (Consistent CCW normals + box UV projection)
    # -----------------------------------------------------------------------

    def _new_obj(name: str, bm, mat):
        mesh = bpy.data.meshes.new(name)
        bm.to_mesh(mesh)
        bm.free()
        obj = bpy.data.objects.new(name, mesh)
        if mat is not None:
            obj.data.materials.append(mat)
        bpy.context.scene.collection.objects.link(obj)
        return obj

    def _box_uv(bm, scale: float = 1.0) -> None:
        uv_layer = bm.loops.layers.uv.verify()
        for f in bm.faces:
            n = f.normal
            ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
            for l in f.loops:
                co = l.vert.co
                if az >= ax and az >= ay:
                    u, v = co.x * scale, co.y * scale
                elif ax >= ay:
                    u, v = co.y * scale, co.z * scale
                else:
                    u, v = co.x * scale, co.z * scale
                l[uv_layer].uv = (u, v)

    def _add_box(bm, cx: float, cy: float, cz: float, sx: float, sy: float, sz: float, rot_euler=(0.0, 0.0, 0.0)):
        mat = Matrix.Translation((cx, cy, cz)) @ Euler(rot_euler, "XYZ").to_matrix().to_4x4() @ Matrix.Diagonal((sx, sy, sz, 1.0))
        res = bmesh.ops.create_cube(bm, size=1.0, matrix=mat)
        return res["verts"]

    def _add_cyl(bm, cx: float, cy: float, cz: float, r1: float, r2: float, depth: float, segs: int = 16, rot_euler=(0.0, 0.0, 0.0)):
        mat = Matrix.Translation((cx, cy, cz)) @ Euler(rot_euler, "XYZ").to_matrix().to_4x4()
        res = bmesh.ops.create_cone(
            bm,
            cap_ends=True,
            cap_tris=False,
            segments=segs,
            radius1=r1,
            radius2=r2,
            depth=depth,
            matrix=mat,
        )
        return res["verts"]

    def _add_tube_between(bm, p0: Vector, p1: Vector, radius: float, segs: int = 10):
        vec = p1 - p0
        length = vec.length
        if length < 1e-5:
            return
        mid = (p0 + p1) * 0.5
        quat = Vector((0.0, 0.0, 1.0)).rotation_difference(vec.normalized())
        mat = Matrix.Translation(mid) @ quat.to_matrix().to_4x4()
        bmesh.ops.create_cone(
            bm,
            cap_ends=True,
            cap_tris=False,
            segments=segs,
            radius1=radius,
            radius2=radius,
            depth=length,
            matrix=mat,
        )

    def _add_granite_plinth(hx: float, hy: float, mat_granite, pad_top: float = 0.12, skirt: float = 0.90):
        """Solid granite plinth from -skirt up to +pad_top with slight top chamfer."""
        bm = bmesh.new()
        h_tot = pad_top + skirt
        _add_box(bm, 0.0, 0.0, (pad_top - skirt) * 0.5, hx * 2.0, hy * 2.0, h_tot)
        # Slightly stepped decorative curb lip right at pad_top
        _add_box(bm, 0.0, 0.0, pad_top - 0.025, hx * 2.0 + 0.04, hy * 2.0 + 0.04, 0.05)
        bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
        _box_uv(bm, scale=0.9)
        return _new_obj("granite_plinth", bm, mat_granite)

    def _add_sign_quad(
        name: str,
        center: Vector,
        width: float,
        height: float,
        facing: str,
        mat,
        tilt_x_deg: float = 0.0,
    ):
        """Create a single-sided outward graphic quad with verified normal dot > 0.99
        and non-mirrored UV orientation (viewer's right = +u, viewer's up = +v).
        NEVER runs bmesh.ops.recalc_face_normals()!

        facing:
          '-Y' -> faces Blender -Y (glTF +Z front)
          '+Y' -> faces Blender +Y (glTF -Z back)
        """
        bm = bmesh.new()
        uv_layer = bm.loops.layers.uv.verify()
        hw, hh = width * 0.5, height * 0.5
        if facing == "-Y":
            local_pts = [Vector((-hw, 0.0, -hh)), Vector((hw, 0.0, -hh)), Vector((hw, 0.0, hh)), Vector((-hw, 0.0, hh))]
            exp_n = Vector((0.0, -1.0, 0.0))
            exp_r = Vector((1.0, 0.0, 0.0))
        elif facing == "+Y":
            local_pts = [Vector((hw, 0.0, -hh)), Vector((-hw, 0.0, -hh)), Vector((-hw, 0.0, hh)), Vector((hw, 0.0, hh))]
            exp_n = Vector((0.0, 1.0, 0.0))
            exp_r = Vector((-1.0, 0.0, 0.0))
        else:
            raise ValueError(f"Unsupported facing: {facing}")

        rmat = Euler((math.radians(tilt_x_deg), 0.0, 0.0), "XYZ").to_matrix()
        exp_n = (rmat @ exp_n).normalized()
        exp_r = (rmat @ exp_r).normalized()
        pts = [center + (rmat @ p) for p in local_pts]
        verts = [bm.verts.new(p) for p in pts]
        face = bm.faces.new(verts)
        uvs = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
        for loop, uv in zip(face.loops, uvs):
            loop[uv_layer].uv = uv
        face.normal_update()
        dot_n = face.normal.dot(exp_n)
        tang_u = (pts[1] - pts[0]).normalized()
        dot_r = tang_u.dot(exp_r)
        assert dot_n > 0.99, f"{name} ({facing}): bad normal dot={dot_n:.4f}"
        assert dot_r > 0.99, f"{name} ({facing}): mirrored UV tangent dot={dot_r:.4f}"
        return _new_obj(name, bm, mat)

    def _export_glb(glb_path: pathlib.Path) -> None:
        bpy.ops.export_scene.gltf(
            filepath=str(glb_path),
            export_format="GLB",
            export_yup=True,
            export_apply=True,
            export_texcoords=True,
            export_normals=True,
            export_materials="EXPORT",
            export_image_format="JPEG",
            export_jpeg_quality=85,
            export_draco_mesh_compression_enable=False,
        )

    # -----------------------------------------------------------------------
    # ASSET 1: swiss_citylight_poster_vitrine.glb
    # -----------------------------------------------------------------------

    def build_citylight_vitrine(out_path: pathlib.Path) -> None:
        _clear_scene()
        m_gran = _make_tex_mat("granite", tex_paths["granite"], roughness=0.78)
        m_anth = _make_tex_mat("anthracite", tex_paths["anthracite"], roughness=0.34, metallic=0.68)
        m_steel = _make_tex_mat("stainless", tex_paths["stainless"], roughness=0.28, metallic=0.88)
        m_pfront = _make_tex_mat("poster_festival", tex_paths["poster_front"], roughness=0.45, emissive_strength=1.15)
        m_pback = _make_tex_mat("poster_expo", tex_paths["poster_back"], roughness=0.45, emissive_strength=1.15)
        m_glass = _make_window_glass()

        _add_granite_plinth(0.86, 0.36, m_gran)

        # Dark anodized aluminum vitrine body & frame
        bm = bmesh.new()
        # Base mounting collar & central pedestal foot
        _add_box(bm, 0.0, 0.0, 0.16, 0.88, 0.24, 0.08)
        _add_box(bm, 0.0, 0.0, 0.31, 0.72, 0.20, 0.24)
        # Main recessed core housing
        _add_box(bm, 0.0, 0.0, 1.40, 1.38, 0.22, 1.98)
        # Left/Right/Top/Bottom perimeter beveled frame rails
        for sx in (-0.70, 0.70):
            _add_box(bm, sx, 0.0, 1.40, 0.10, 0.27, 2.04)
        _add_box(bm, 0.0, 0.0, 2.40, 1.50, 0.29, 0.11)  # Top drip cap
        _add_box(bm, 0.0, 0.0, 0.40, 1.50, 0.27, 0.09)  # Bottom sill
        bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
        _box_uv(bm, scale=0.8)
        _new_obj("vitrine_frame", bm, m_anth)

        # Brushed stainless side reveal accents + anchor bolts
        bm_s = bmesh.new()
        for sx in (-0.755, 0.755):
            _add_box(bm_s, sx, 0.0, 1.40, 0.015, 0.08, 1.86)
        for bx in (-0.36, 0.36):
            for by in (-0.09, 0.09):
                _add_cyl(bm_s, bx, by, 0.195, 0.014, 0.014, 0.02, segs=8)
        bmesh.ops.recalc_face_normals(bm_s, faces=bm_s.faces)
        _box_uv(bm_s, scale=1.5)
        _new_obj("vitrine_trim", bm_s, m_steel)

        # Front & Back backlit poster quads (NEVER recalc_face_normals!)
        _add_sign_quad("poster_front", Vector((0.0, -0.116, 1.40)), 1.24, 1.78, "-Y", m_pfront)
        _add_sign_quad("poster_back", Vector((0.0, +0.116, 1.40)), 1.24, 1.78, "+Y", m_pback)

        # Translucent protective glazing panes (untextured window_glass, BLEND)
        _add_sign_quad("glass_front", Vector((0.0, -0.132, 1.40)), 1.26, 1.82, "-Y", m_glass)
        _add_sign_quad("glass_back", Vector((0.0, +0.132, 1.40)), 1.26, 1.82, "+Y", m_glass)

        _export_glb(out_path)

    # -----------------------------------------------------------------------
    # ASSET 2: boulevard_cafe_parasol_set.glb
    # -----------------------------------------------------------------------

    def build_cafe_parasol_set(out_path: pathlib.Path) -> None:
        _clear_scene()
        m_gran = _make_tex_mat("granite", tex_paths["granite"], roughness=0.78)
        m_slate = _make_tex_mat("slate", tex_paths["slate"], roughness=0.72)
        m_anth = _make_tex_mat("anthracite", tex_paths["anthracite"], roughness=0.40, metallic=0.65)
        m_oak = _make_tex_mat("oak", tex_paths["oak"], roughness=0.62)
        m_marble = _make_solid_mat("marble_top", (0.88, 0.86, 0.82), roughness=0.22)
        m_cream = _make_solid_mat("parasol_cream", (0.93, 0.89, 0.80), roughness=0.78)
        m_burg = _make_solid_mat("parasol_burgundy", (0.38, 0.05, 0.08), roughness=0.75)
        m_chalk = _make_tex_mat("cafe_chalkboard", tex_paths["chalkboard"], roughness=0.70)
        m_porc = _make_solid_mat("porcelain", (0.96, 0.95, 0.93), roughness=0.18)

        # Low granite-bordered slate deck
        _add_granite_plinth(1.78, 1.38, m_gran)
        bm_d = bmesh.new()
        _add_box(bm_d, 0.0, 0.0, 0.125, 3.36, 2.56, 0.02)
        bmesh.ops.recalc_face_normals(bm_d, faces=bm_d.faces)
        _box_uv(bm_d, scale=0.6)
        _new_obj("terrace_slate", bm_d, m_slate)

        # Bistro tables & steel/oak chairs
        bm_metal = bmesh.new()
        bm_top = bmesh.new()
        bm_wood = bmesh.new()
        bm_cup = bmesh.new()

        for tx in (-0.90, 0.90):
            ty = -0.10
            # Pedestal table
            _add_cyl(bm_metal, tx, ty, 0.155, 0.24, 0.22, 0.04, segs=12)
            _add_cyl(bm_metal, tx, ty, 0.50, 0.032, 0.028, 0.68, segs=10)
            _add_cyl(bm_top, tx, ty, 0.86, 0.42, 0.42, 0.032, segs=18)
            _add_cyl(bm_metal, tx, ty, 0.858, 0.428, 0.428, 0.018, segs=18)
            # Espresso cups & saucers
            _add_cyl(bm_cup, tx - 0.14, ty - 0.08, 0.883, 0.06, 0.068, 0.012, segs=10)
            _add_cyl(bm_cup, tx - 0.14, ty - 0.08, 0.912, 0.030, 0.035, 0.048, segs=10)
            _add_cyl(bm_cup, tx + 0.12, ty + 0.10, 0.883, 0.06, 0.068, 0.012, segs=10)
            _add_cyl(bm_cup, tx + 0.12, ty + 0.10, 0.912, 0.030, 0.035, 0.048, segs=10)

            # Twin chairs facing each other along Y (leaving central parasol clear)
            for cy, yaw in ((ty - 0.68, 0.0), (ty + 0.68, math.pi)):
                rm = Matrix.Translation((tx, cy, 0.135)) @ Euler((0.0, 0.0, yaw), "XYZ").to_matrix().to_4x4()
                for lx in (-0.17, 0.17):
                    for ly in (-0.16, 0.16):
                        p0 = rm @ Vector((lx, ly, 0.0))
                        p1 = rm @ Vector((lx * 0.92, ly * 0.92, 0.44))
                        _add_tube_between(bm_metal, p0, p1, 0.013, segs=6)
                # Backrest posts
                for lx in (-0.17, 0.17):
                    p0 = rm @ Vector((lx * 0.92, -0.15, 0.44))
                    p1 = rm @ Vector((lx * 0.92, -0.20, 0.83))
                    _add_tube_between(bm_metal, p0, p1, 0.013, segs=6)
                # Seat & curved backrest slats in light oak
                s_mat = rm @ Matrix.Translation((0.0, 0.0, 0.455)) @ Matrix.Diagonal((0.39, 0.37, 0.028, 1.0))
                bmesh.ops.create_cube(bm_wood, size=1.0, matrix=s_mat)
                b_mat = rm @ Matrix.Translation((0.0, -0.185, 0.72)) @ Euler((math.radians(-10), 0, 0), "XYZ").to_matrix().to_4x4() @ Matrix.Diagonal((0.38, 0.024, 0.16, 1.0))
                bmesh.ops.create_cube(bm_wood, size=1.0, matrix=b_mat)

        # Central parasol heavy base & steel mast
        _add_box(bm_metal, 0.0, 0.25, 0.175, 0.48, 0.48, 0.09)
        _add_cyl(bm_metal, 0.0, 0.25, 1.56, 0.036, 0.032, 2.75, segs=12)
        # Diagonal struts under canopy
        hub = Vector((0.0, 0.25, 2.18))
        for dx, dy in ((-1.05, -0.85), (1.05, -0.85), (1.05, 0.85), (-1.05, 0.85)):
            _add_tube_between(bm_metal, hub, Vector((dx, 0.25 + dy, 2.38)), 0.014, segs=6)

        # A-frame chalkboard stand near front-right corner (proper A-shape: wide at base, narrow at apex!)
        af_pos = Vector((1.35, -1.02, 0.135))
        _add_box(bm_wood, af_pos.x, af_pos.y - 0.10, af_pos.z + 0.42, 0.56, 0.035, 0.84, rot_euler=(math.radians(-12), 0.0, 0.0))
        _add_box(bm_wood, af_pos.x, af_pos.y + 0.10, af_pos.z + 0.42, 0.56, 0.035, 0.84, rot_euler=(math.radians(12), 0.0, 0.0))

        bmesh.ops.recalc_face_normals(bm_metal, faces=bm_metal.faces)
        _box_uv(bm_metal, scale=1.0)
        _new_obj("cafe_metal", bm_metal, m_anth)

        bmesh.ops.recalc_face_normals(bm_top, faces=bm_top.faces)
        _box_uv(bm_top, scale=1.0)
        _new_obj("table_tops", bm_top, m_marble)

        bmesh.ops.recalc_face_normals(bm_wood, faces=bm_wood.faces)
        _box_uv(bm_wood, scale=1.2)
        _new_obj("cafe_oak", bm_wood, m_oak)

        bmesh.ops.recalc_face_normals(bm_cup, faces=bm_cup.faces)
        _box_uv(bm_cup, scale=2.0)
        _new_obj("cafe_cups", bm_cup, m_porc)

        # Large square cream cafe parasol pyramid canopy + burgundy valance trim
        bm_can = bmesh.new()
        py0, py1 = 0.25 - 1.32, 0.25 + 1.32
        px0, px1 = -1.48, 1.48
        v_apex = bm_can.verts.new((0.0, 0.25, 2.96))
        c0 = bm_can.verts.new((px0, py0, 2.38))
        c1 = bm_can.verts.new((px1, py0, 2.38))
        c2 = bm_can.verts.new((px1, py1, 2.38))
        c3 = bm_can.verts.new((px0, py1, 2.38))
        bm_can.faces.new((c0, c1, v_apex))
        bm_can.faces.new((c1, c2, v_apex))
        bm_can.faces.new((c2, c3, v_apex))
        bm_can.faces.new((c3, c0, v_apex))
        # Underside face closure so doubleSided=false never drops canopy from below!
        bm_can.faces.new((c3, c2, c1, c0))
        bmesh.ops.recalc_face_normals(bm_can, faces=bm_can.faces)
        _box_uv(bm_can, scale=0.5)
        _new_obj("parasol_canopy", bm_can, m_cream)

        bm_val = bmesh.new()
        _add_box(bm_val, 0.0, py0, 2.31, 2.98, 0.03, 0.16)
        _add_box(bm_val, 0.0, py1, 2.31, 2.98, 0.03, 0.16)
        _add_box(bm_val, px0, 0.25, 2.31, 0.03, 2.66, 0.16)
        _add_box(bm_val, px1, 0.25, 2.31, 0.03, 2.66, 0.16)
        bmesh.ops.recalc_face_normals(bm_val, faces=bm_val.faces)
        _box_uv(bm_val, scale=0.8)
        _new_obj("parasol_valance", bm_val, m_burg)

        # Crisp A-frame chalkboard graphics (front & back, proudly outside oak panels, non-mirrored!)
        _add_sign_quad("chalk_front", Vector((af_pos.x, af_pos.y - 0.124, af_pos.z + 0.44)), 0.46, 0.68, "-Y", m_chalk, tilt_x_deg=-12.0)
        _add_sign_quad("chalk_back", Vector((af_pos.x, af_pos.y + 0.124, af_pos.z + 0.44)), 0.46, 0.68, "+Y", m_chalk, tilt_x_deg=12.0)

        _export_glb(out_path)

    # -----------------------------------------------------------------------
    # ASSET 3: swiss_pharmacy_clock_column.glb
    # -----------------------------------------------------------------------

    def build_pharmacy_clock_column(out_path: pathlib.Path) -> None:
        _clear_scene()
        m_gran = _make_tex_mat("granite", tex_paths["granite"], roughness=0.78)
        m_anth = _make_tex_mat("anthracite", tex_paths["anthracite"], roughness=0.32, metallic=0.72)
        m_steel = _make_tex_mat("stainless", tex_paths["stainless"], roughness=0.25, metallic=0.90)
        m_read = _make_tex_mat("pharmacy_readout", tex_paths["pharmacy"], roughness=0.35, emissive_strength=0.75)
        m_cross = _make_solid_mat(
            "croix_verte_glow",
            (0.10, 0.85, 0.34),
            roughness=0.25,
            emissive_rgb=(0.12, 0.96, 0.38),
            emissive_strength=2.8,
        )
        m_glass = _make_window_glass()

        _add_granite_plinth(0.56, 0.48, m_gran)

        # Brushed stainless monolith column with anthracite side reveals & crown
        bm_st = bmesh.new()
        _add_box(bm_st, 0.0, 0.0, 1.56, 0.62, 0.34, 2.88)
        _add_box(bm_st, 0.0, 0.0, 3.04, 0.66, 0.38, 0.08)  # Beveled crown
        bmesh.ops.recalc_face_normals(bm_st, faces=bm_st.faces)
        _box_uv(bm_st, scale=0.8)
        _new_obj("column_stainless", bm_st, m_steel)

        bm_an = bmesh.new()
        # Base collar
        _add_box(bm_an, 0.0, 0.0, 0.19, 0.70, 0.42, 0.14)
        # Side dark vertical reveal strips
        for sx in (-0.318, 0.318):
            _add_box(bm_an, sx, 0.0, 1.56, 0.03, 0.16, 2.72)
        # Display bezel housings
        _add_box(bm_an, 0.0, -0.175, 2.08, 0.50, 0.04, 0.72)
        _add_box(bm_an, 0.0, +0.175, 2.08, 0.50, 0.04, 0.72)
        # Projecting Swiss Croix Verte bracket & bezel box (on +X side)
        _add_box(bm_an, 0.40, 0.0, 2.66, 0.22, 0.10, 0.14)
        _add_box(bm_an, 0.62, 0.0, 2.66, 0.54, 0.11, 0.54)
        bmesh.ops.recalc_face_normals(bm_an, faces=bm_an.faces)
        _box_uv(bm_an, scale=1.0)
        _new_obj("column_anthracite", bm_an, m_anth)

        # Glowing green Swiss pharmacy cross (front & back proud of bezel)
        bm_cr = bmesh.new()
        for sy in (-0.062, 0.062):
            _add_box(bm_cr, 0.62, sy, 2.66, 0.12, 0.025, 0.38)
            _add_box(bm_cr, 0.62, sy, 2.66, 0.38, 0.025, 0.12)
        bmesh.ops.recalc_face_normals(bm_cr, faces=bm_cr.faces)
        _box_uv(bm_cr, scale=1.0)
        _new_obj("croix_verte", bm_cr, m_cross)

        # Outward digital readout quads + untextured window_glass cover panes
        _add_sign_quad("readout_front", Vector((0.0, -0.200, 2.08)), 0.44, 0.66, "-Y", m_read)
        _add_sign_quad("readout_back", Vector((0.0, +0.200, 2.08)), 0.44, 0.66, "+Y", m_read)
        _add_sign_quad("glass_front", Vector((0.0, -0.208, 2.08)), 0.45, 0.67, "-Y", m_glass)
        _add_sign_quad("glass_back", Vector((0.0, +0.208, 2.08)), 0.45, 0.67, "+Y", m_glass)

        _export_glb(out_path)

    # -----------------------------------------------------------------------
    # ASSET 4: modern_stainless_drinking_fountain.glb
    # -----------------------------------------------------------------------

    def build_drinking_fountain(out_path: pathlib.Path) -> None:
        _clear_scene()
        m_gran = _make_tex_mat("granite", tex_paths["granite"], roughness=0.76)
        m_steel = _make_tex_mat("stainless", tex_paths["stainless"], roughness=0.22, metallic=0.92)
        m_anth = _make_tex_mat("anthracite", tex_paths["anthracite"], roughness=0.45, metallic=0.65)
        m_water = _make_solid_mat("fountain_water", (0.24, 0.56, 0.68), roughness=0.05, metallic=0.10)

        _add_granite_plinth(0.68, 0.54, m_gran)

        # Granite splash curb bumper & dog-bowl alcove block
        bm_g = bmesh.new()
        _add_box(bm_g, 0.0, 0.34, 0.34, 1.02, 0.16, 0.44)
        # Side cheeks framing the dog bowl alcove
        _add_box(bm_g, -0.24, -0.24, 0.22, 0.10, 0.34, 0.20)
        _add_box(bm_g, 0.24, -0.24, 0.22, 0.10, 0.34, 0.20)
        bmesh.ops.recalc_face_normals(bm_g, faces=bm_g.faces)
        _box_uv(bm_g, scale=0.9)
        _new_obj("fountain_granite_alcove", bm_g, m_gran)

        # Tapered brushed-stainless fountain monolith & upper drinking basin
        bm_st = bmesh.new()
        _add_cyl(bm_st, 0.0, 0.08, 0.65, 0.18, 0.145, 1.06, segs=20)
        _add_cyl(bm_st, 0.0, 0.08, 1.19, 0.16, 0.14, 0.05, segs=20)  # Top cap
        # Projecting upper basin
        _add_cyl(bm_st, 0.0, -0.14, 0.88, 0.15, 0.21, 0.12, segs=18)
        # Curved drinking spout & push button
        _add_tube_between(bm_st, Vector((0.0, 0.02, 1.05)), Vector((0.0, -0.13, 1.03)), 0.018, segs=10)
        _add_tube_between(bm_st, Vector((0.0, -0.13, 1.03)), Vector((0.0, -0.15, 0.99)), 0.014, segs=8)
        _add_cyl(bm_st, 0.13, 0.02, 0.92, 0.026, 0.026, 0.04, segs=10, rot_euler=(0.0, math.radians(90), 0.0))
        # Dog bowl rim at base
        _add_cyl(bm_st, 0.0, -0.25, 0.18, 0.14, 0.165, 0.11, segs=18)
        bmesh.ops.recalc_face_normals(bm_st, faces=bm_st.faces)
        _box_uv(bm_st, scale=1.2)
        _new_obj("fountain_stainless", bm_st, m_steel)

        # Dark recessed splash drain grate on plinth front
        bm_gr = bmesh.new()
        _add_box(bm_gr, 0.0, -0.25, 0.128, 0.42, 0.36, 0.014)
        for sx in (-0.16, -0.08, 0.0, 0.08, 0.16):
            _add_box(bm_gr, sx, -0.25, 0.137, 0.014, 0.34, 0.008)
        bmesh.ops.recalc_face_normals(bm_gr, faces=bm_gr.faces)
        _box_uv(bm_gr, scale=2.0)
        _new_obj("fountain_drain_grate", bm_gr, m_anth)

        # Glossy water discs inside upper basin & dog bowl
        bm_w = bmesh.new()
        _add_cyl(bm_w, 0.0, -0.14, 0.942, 0.18, 0.18, 0.008, segs=16)
        _add_cyl(bm_w, 0.0, -0.25, 0.236, 0.14, 0.14, 0.008, segs=16)
        bmesh.ops.recalc_face_normals(bm_w, faces=bm_w.faces)
        _box_uv(bm_w, scale=1.0)
        _new_obj("fountain_water_discs", bm_w, m_water)

        _export_glb(out_path)

    # -----------------------------------------------------------------------
    # ASSET 5: swiss_architectural_bike_rack.glb
    # -----------------------------------------------------------------------

    def build_bike_rack(out_path: pathlib.Path) -> None:
        _clear_scene()
        m_gran = _make_tex_mat("granite", tex_paths["granite"], roughness=0.78)
        m_steel = _make_tex_mat("stainless", tex_paths["stainless"], roughness=0.28, metallic=0.88)
        m_tire = _make_solid_mat("bike_tire", (0.10, 0.10, 0.11), roughness=0.82)
        m_anth = _make_tex_mat("anthracite", tex_paths["anthracite"], roughness=0.38, metallic=0.70)
        m_bike_red = _make_solid_mat("bike_crimson", (0.64, 0.12, 0.14), roughness=0.32, metallic=0.45)
        m_bike_grn = _make_solid_mat("bike_forest", (0.12, 0.34, 0.22), roughness=0.32, metallic=0.45)
        m_bike_blu = _make_solid_mat("bike_slate", (0.16, 0.28, 0.48), roughness=0.32, metallic=0.45)
        m_seat = _make_solid_mat("bike_saddle", (0.28, 0.17, 0.10), roughness=0.68)

        _add_granite_plinth(1.86, 0.94, m_gran)

        # 5 modern brushed-steel curved inverted-U hoops
        bm_h = bmesh.new()
        hoop_xs = [-1.48, -0.74, 0.0, 0.74, 1.48]
        for hx in hoop_xs:
            # Anchor base plates
            for hy in (-0.36, 0.36):
                _add_cyl(bm_h, hx, hy, 0.132, 0.06, 0.06, 0.022, segs=10)
            # Continuous arched tubular hoop (vertical legs + rounded shoulder arc)
            pts = [
                Vector((hx, -0.36, 0.13)),
                Vector((hx, -0.36, 0.68)),
                Vector((hx, -0.28, 0.84)),
                Vector((hx, -0.14, 0.92)),
                Vector((hx, 0.0, 0.94)),
                Vector((hx, 0.14, 0.92)),
                Vector((hx, 0.28, 0.84)),
                Vector((hx, 0.36, 0.68)),
                Vector((hx, 0.36, 0.13)),
            ]
            for a, b in zip(pts, pts[1:]):
                _add_tube_between(bm_h, a, b, 0.026, segs=8)
        bmesh.ops.recalc_face_normals(bm_h, faces=bm_h.faces)
        _box_uv(bm_h, scale=1.0)
        _new_obj("bike_hoops", bm_h, m_steel)

        # Helper to add a crisp Swiss city bicycle parked cleanly beside a hoop (zero clipping!)
        bm_tires = bmesh.new()
        bm_dark = bmesh.new()
        bm_sad = bmesh.new()

        def _add_wheel(cx: float, cy: float, cz: float, r: float):
            segs = 16
            for i in range(segs):
                a0 = (i / segs) * math.tau
                a1 = ((i + 1) / segs) * math.tau
                p0 = Vector((cx, cy + math.cos(a0) * r, cz + math.sin(a0) * r))
                p1 = Vector((cx, cy + math.cos(a1) * r, cz + math.sin(a1) * r))
                _add_tube_between(bm_tires, p0, p1, 0.022, segs=6)
            # Hub
            _add_cyl(bm_dark, cx, cy, cz, 0.025, 0.025, 0.07, segs=8, rot_euler=(0.0, math.radians(90), 0.0))

        def _add_bike(bx: float, by_off: float, frame_mat):
            bm_f = bmesh.new()
            z0 = 0.12
            wr = 0.32
            y_rear = by_off - 0.50
            y_front = by_off + 0.50
            z_hub = z0 + wr
            _add_wheel(bx, y_rear, z_hub, wr)
            _add_wheel(bx, y_front, z_hub, wr)
            bb = Vector((bx, by_off - 0.10, z0 + 0.28))
            seat_top = Vector((bx, by_off - 0.22, z0 + 0.78))
            head_bot = Vector((bx, by_off + 0.34, z0 + 0.66))
            head_top = Vector((bx, by_off + 0.30, z0 + 0.84))
            rear_hub = Vector((bx, y_rear, z_hub))
            front_hub = Vector((bx, y_front, z_hub))
            # Diamond frame + fork + stays
            _add_tube_between(bm_f, rear_hub, bb, 0.015, segs=6)
            _add_tube_between(bm_f, rear_hub, seat_top, 0.014, segs=6)
            _add_tube_between(bm_f, bb, seat_top, 0.019, segs=6)
            _add_tube_between(bm_f, bb, head_bot, 0.021, segs=6)
            _add_tube_between(bm_f, seat_top, head_top, 0.018, segs=6)
            _add_tube_between(bm_f, head_bot, head_top, 0.022, segs=6)
            _add_tube_between(bm_f, head_bot, front_hub, 0.015, segs=6)
            bmesh.ops.recalc_face_normals(bm_f, faces=bm_f.faces)
            _box_uv(bm_f, scale=1.5)
            _new_obj(f"bike_frame_{bx:.2f}", bm_f, frame_mat)

            # Seatpost + saddle + stem + handlebars
            _add_tube_between(bm_dark, seat_top, seat_top + Vector((0, -0.02, 0.12)), 0.014, segs=6)
            _add_box(bm_sad, bx, by_off - 0.25, z0 + 0.91, 0.14, 0.24, 0.045)
            _add_tube_between(bm_dark, head_top, head_top + Vector((0, -0.02, 0.13)), 0.015, segs=6)
            hbar_c = head_top + Vector((0, -0.02, 0.13))
            _add_tube_between(bm_dark, hbar_c + Vector((-0.24, -0.04, 0.02)), hbar_c + Vector((0.24, -0.04, 0.02)), 0.014, segs=6)

        # Park 3 bikes neatly BETWEEN/BESIDE hoops (+0.16 m offset from hoop center => zero clipping!)
        _add_bike(-1.32, 0.02, m_bike_red)
        _add_bike(-0.58, -0.04, m_bike_grn)
        _add_bike(0.90, 0.02, m_bike_blu)

        # Modern dark-anthracite e-scooter beside the rightmost hoop
        sc_x = 1.66
        _add_box(bm_dark, sc_x, 0.0, 0.22, 0.16, 0.72, 0.045)   # Deck
        _add_cyl(bm_tires, sc_x, -0.34, 0.22, 0.10, 0.10, 0.05, segs=12, rot_euler=(0.0, math.radians(90), 0.0))
        _add_cyl(bm_tires, sc_x, 0.36, 0.22, 0.10, 0.10, 0.05, segs=12, rot_euler=(0.0, math.radians(90), 0.0))
        _add_tube_between(bm_dark, Vector((sc_x, 0.32, 0.24)), Vector((sc_x, 0.20, 1.18)), 0.020, segs=8)
        _add_tube_between(bm_dark, Vector((sc_x - 0.22, 0.20, 1.18)), Vector((sc_x + 0.22, 0.20, 1.18)), 0.016, segs=8)

        bmesh.ops.recalc_face_normals(bm_tires, faces=bm_tires.faces)
        _box_uv(bm_tires, scale=1.5)
        _new_obj("bike_tires", bm_tires, m_tire)

        bmesh.ops.recalc_face_normals(bm_dark, faces=bm_dark.faces)
        _box_uv(bm_dark, scale=1.5)
        _new_obj("bike_hardware_scooter", bm_dark, m_anth)

        bmesh.ops.recalc_face_normals(bm_sad, faces=bm_sad.faces)
        _box_uv(bm_sad, scale=2.0)
        _new_obj("bike_saddles", bm_sad, m_seat)

        _export_glb(out_path)

    # -----------------------------------------------------------------------
    # ASSET 6: boulevard_corten_tree_bench_bay.glb
    # -----------------------------------------------------------------------

    def build_corten_bench_bay(out_path: pathlib.Path) -> None:
        _clear_scene()
        m_gran = _make_tex_mat("granite", tex_paths["granite"], roughness=0.78)
        m_corten = _make_tex_mat("corten", tex_paths["corten"], roughness=0.76, metallic=0.22)
        m_oak = _make_tex_mat("oak", tex_paths["oak"], roughness=0.58)
        m_anth = _make_tex_mat("anthracite", tex_paths["anthracite"], roughness=0.38, metallic=0.68)
        m_soil = _make_solid_mat("soil_mulch", (0.16, 0.12, 0.09), roughness=0.95)
        m_grass = _make_solid_mat("ornamental_grass", (0.32, 0.44, 0.22), roughness=0.78)
        m_lav = _make_solid_mat("valais_lavender", (0.42, 0.30, 0.58), roughness=0.75)
        m_led = _make_solid_mat(
            "bollard_led_glow",
            (1.0, 0.86, 0.62),
            roughness=0.20,
            emissive_rgb=(1.0, 0.82, 0.52),
            emissive_strength=3.2,
        )

        _add_granite_plinth(1.82, 0.86, m_gran)

        # Corten-steel planter box on the left end
        bm_c = bmesh.new()
        px = -1.16
        _add_box(bm_c, px, 0.0, 0.40, 1.06, 1.06, 0.56)
        # Folded top flange rim
        _add_box(bm_c, px, 0.0, 0.69, 1.12, 1.12, 0.04)
        bmesh.ops.recalc_face_normals(bm_c, faces=bm_c.faces)
        _box_uv(bm_c, scale=0.8)
        _new_obj("corten_planter", bm_c, m_corten)

        # Dark soil bed
        bm_s = bmesh.new()
        _add_box(bm_s, px, 0.0, 0.695, 0.96, 0.96, 0.03)
        bmesh.ops.recalc_face_normals(bm_s, faces=bm_s.faces)
        _box_uv(bm_s, scale=1.0)
        _new_obj("planter_soil", bm_s, m_soil)

        # Ornamental grass clumps & purple Valais lavender tufts
        rng = random.Random(1406)
        bm_gr = bmesh.new()
        for cx, cy in ((px - 0.24, -0.22), (px + 0.20, 0.22), (px + 0.02, -0.02)):
            for _ in range(14):
                ang = rng.uniform(0.0, math.tau)
                tilt = rng.uniform(0.18, 0.55)
                h = rng.uniform(0.32, 0.58)
                base = Vector((cx + rng.uniform(-0.08, 0.08), cy + rng.uniform(-0.08, 0.08), 0.70))
                tip = base + Vector((math.cos(ang) * h * math.sin(tilt), math.sin(ang) * h * math.sin(tilt), h * math.cos(tilt)))
                _add_tube_between(bm_gr, base, tip, 0.012, segs=4)
        bmesh.ops.recalc_face_normals(bm_gr, faces=bm_gr.faces)
        _box_uv(bm_gr, scale=1.0)
        _new_obj("ornamental_grass", bm_gr, m_grass)

        bm_lv = bmesh.new()
        for cx, cy in ((px - 0.24, 0.24), (px + 0.26, -0.22)):
            for _ in range(9):
                ox = cx + rng.uniform(-0.12, 0.12)
                oy = cy + rng.uniform(-0.12, 0.12)
                _add_cyl(
                    bm_lv,
                    ox,
                    oy,
                    0.86,
                    0.028,
                    0.010,
                    rng.uniform(0.18, 0.28),
                    segs=6,
                    rot_euler=(rng.uniform(-0.18, 0.18), rng.uniform(-0.18, 0.18), 0.0),
                )
        bmesh.ops.recalc_face_normals(bm_lv, faces=bm_lv.faces)
        _box_uv(bm_lv, scale=1.0)
        _new_obj("valais_lavender", bm_lv, m_lav)

        # Architectural slatted oak bench on anthracite steel legs
        bm_an = bmesh.new()
        bm_ok = bmesh.new()
        bx = 0.28
        for lx in (bx - 0.76, bx, bx + 0.76):
            _add_box(bm_an, lx, 0.0, 0.30, 0.06, 0.46, 0.36)
            # Backrest bracket arm
            _add_box(bm_an, lx, 0.25, 0.64, 0.05, 0.06, 0.42, rot_euler=(math.radians(-12), 0.0, 0.0))
        # Armrests at both ends
        for lx in (bx - 0.84, bx + 0.84):
            _add_box(bm_an, lx, 0.0, 0.66, 0.04, 0.40, 0.04)
            _add_box(bm_an, lx, -0.18, 0.56, 0.04, 0.04, 0.20)
        # Seat slats (5 crisp oak boards)
        for i in range(5):
            sy = -0.18 + i * 0.09
            _add_box(bm_ok, bx, sy, 0.495, 1.84, 0.072, 0.036)
        # Backrest slats (3 crisp oak boards)
        for i in range(3):
            sz = 0.66 + i * 0.105
            sy = 0.23 + i * 0.022
            _add_box(bm_ok, bx, sy, sz, 1.84, 0.032, 0.082, rot_euler=(math.radians(-12), 0.0, 0.0))

        # Low architectural LED path bollard on the right end
        bol_x = 1.54
        _add_box(bm_an, bol_x, 0.0, 0.54, 0.15, 0.15, 0.84)
        _add_box(bm_an, bol_x, 0.0, 0.96, 0.18, 0.18, 0.04)  # Top cap
        bmesh.ops.recalc_face_normals(bm_an, faces=bm_an.faces)
        _box_uv(bm_an, scale=1.0)
        _new_obj("bench_and_bollard_steel", bm_an, m_anth)

        bmesh.ops.recalc_face_normals(bm_ok, faces=bm_ok.faces)
        _box_uv(bm_ok, scale=1.0)
        _new_obj("bench_oak_slats", bm_ok, m_oak)

        # Warm glowing LED slot on the bollard
        bm_ld = bmesh.new()
        _add_box(bm_ld, bol_x, 0.0, 0.82, 0.162, 0.162, 0.09)
        bmesh.ops.recalc_face_normals(bm_ld, faces=bm_ld.faces)
        _box_uv(bm_ld, scale=1.0)
        _new_obj("bollard_led", bm_ld, m_led)

        _export_glb(out_path)

    builders = {
        "swiss_citylight_poster_vitrine": build_citylight_vitrine,
        "boulevard_cafe_parasol_set": build_cafe_parasol_set,
        "swiss_pharmacy_clock_column": build_pharmacy_clock_column,
        "modern_stainless_drinking_fountain": build_drinking_fountain,
        "swiss_architectural_bike_rack": build_bike_rack,
        "boulevard_corten_tree_bench_bay": build_corten_bench_bay,
    }

    total_bytes = 0
    for name in PROP_NAMES:
        gp = out_dir / f"{name}.glb"
        builders[name](gp)
        st = audit_glb(gp)
        total_bytes += st["bytes"]
        print(
            f"[W14B GLB] {name}.glb  {st['bytes']:>7,} B  tris={st['tris']:>4}  "
            f"mats={st['materials']}  imgs={st['images']}  emissive={st['emissive_ext']}"
        )

    print(f"[W14B TOTAL] {total_bytes:,} B / {MAX_TOTAL_GLB_BYTES:,} B ({total_bytes / (1024*1024):.3f} MiB)")
    if total_bytes > MAX_TOTAL_GLB_BYTES:
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.25 MiB ceiling!")

    if preview_dir is not None:
        _render_previews(out_dir, preview_dir)


def _render_previews(out_dir: pathlib.Path, preview_dir: pathlib.Path) -> None:
    import bpy
    from mathutils import Vector

    def setup_scene(res=(1280, 720)):
        bpy.ops.wm.read_factory_settings(use_empty=True)
        sc = bpy.context.scene
        engines = [e.identifier for e in sc.render.bl_rna.properties["engine"].enum_items]
        sc.render.engine = "BLENDER_EEVEE_NEXT" if "BLENDER_EEVEE_NEXT" in engines else "BLENDER_EEVEE"
        sc.render.resolution_x = res[0]
        sc.render.resolution_y = res[1]
        sc.render.image_settings.file_format = "PNG"
        sc.world = bpy.data.worlds.new("Sky")
        sc.world.use_nodes = True
        bg = sc.world.node_tree.nodes.get("Background")
        if bg:
            bg.inputs["Color"].default_value = (0.58, 0.72, 0.88, 1.0)
            bg.inputs["Strength"].default_value = 0.9
        # Sun key light
        sun_d = bpy.data.lights.new("Sun", "SUN")
        sun_d.energy = 3.2
        sun_d.color = (1.0, 0.96, 0.88)
        sun = bpy.data.objects.new("Sun", sun_d)
        sun.rotation_euler = (math.radians(52), math.radians(12), math.radians(-38))
        sc.collection.objects.link(sun)
        return sc

    def add_ground(w=22.0, d=16.0):
        bpy.ops.mesh.primitive_plane_add(size=1.0, location=(0.0, 0.0, 0.0))
        pl = bpy.context.active_object
        pl.scale = (w, d, 1.0)
        mat = bpy.data.materials.new("GraniteGround")
        mat.use_nodes = True
        bsdf = mat.node_tree.nodes.get("Principled BSDF")
        bsdf.inputs["Base Color"].default_value = (0.48, 0.48, 0.50, 1.0)
        bsdf.inputs["Roughness"].default_value = 0.82
        pl.data.materials.append(mat)

    def import_glb(path: pathlib.Path, loc=(0.0, 0.0, 0.0), rot_z_deg=0.0):
        before = set(bpy.data.objects)
        bpy.ops.import_scene.gltf(filepath=str(path))
        new_objs = [o for o in bpy.data.objects if o not in before and o.parent is None]
        for o in new_objs:
            o.location = (o.location.x + loc[0], o.location.y + loc[1], o.location.z + loc[2])
            o.rotation_euler.z += math.radians(rot_z_deg)

    def aim_cam(loc, target, lens=35.0):
        cd = bpy.data.cameras.new("Cam")
        cd.lens = lens
        cam = bpy.data.objects.new("Cam", cd)
        cam.location = Vector(loc)
        d = Vector(target) - cam.location
        cam.rotation_euler = d.to_track_quat("-Z", "Y").to_euler()
        bpy.context.scene.collection.objects.link(cam)
        bpy.context.scene.camera = cam

    # 1) Full 6-asset beauty contact sheet (2 rows x 3 cols)
    sc = setup_scene((1440, 810))
    add_ground(24.0, 18.0)
    layout = [
        ("swiss_citylight_poster_vitrine.glb", (-4.4, 2.2, 0.0), -12.0),
        ("boulevard_cafe_parasol_set.glb", (0.0, 2.2, 0.0), 8.0),
        ("swiss_pharmacy_clock_column.glb", (4.4, 2.2, 0.0), -18.0),
        ("modern_stainless_drinking_fountain.glb", (-4.4, -2.2, 0.0), 12.0),
        ("swiss_architectural_bike_rack.glb", (0.0, -2.2, 0.0), -6.0),
        ("boulevard_corten_tree_bench_bay.glb", (4.6, -2.2, 0.0), 10.0),
    ]
    for fn, loc, rz in layout:
        import_glb(out_dir / fn, loc=loc, rot_z_deg=rz)
    aim_cam((0.2, -10.5, 4.1), (0.1, 0.0, 1.05), lens=32.0)
    p_beauty = preview_dir / "w14b_beauty_sheet.png"
    sc.render.filepath = str(p_beauty)
    bpy.ops.render.render(write_still=True)

    # 2) Close-up signage & glass detail shot (front faces!)
    sc = setup_scene((1280, 720))
    add_ground(18.0, 14.0)
    import_glb(out_dir / "swiss_citylight_poster_vitrine.glb", loc=(-2.2, 0.0, 0.0), rot_z_deg=10.0)
    import_glb(out_dir / "swiss_pharmacy_clock_column.glb", loc=(0.2, 0.2, 0.0), rot_z_deg=0.0)
    import_glb(out_dir / "boulevard_cafe_parasol_set.glb", loc=(2.8, 0.2, 0.0), rot_z_deg=-15.0)
    aim_cam((-0.3, -5.8, 1.75), (0.1, 0.0, 1.45), lens=38.0)
    p_sign = preview_dir / "w14b_closeup_signage.png"
    sc.render.filepath = str(p_sign)
    bpy.ops.render.render(write_still=True)

    # 3) Back-face anti-mirror check (camera looking at +Y Blender / -Z glTF back faces)
    aim_cam((0.2, 6.0, 1.85), (0.0, 0.0, 1.45), lens=38.0)
    p_back = preview_dir / "w14b_backface_check.png"
    sc.render.filepath = str(p_back)
    bpy.ops.render.render(write_still=True)

    print(f"[W14B PREVIEW] Rendered {p_beauty}, {p_sign}, {p_back}")


# ===========================================================================
# PART 2: FAST PLACEMENT GENERATOR & HARD-CONTRACT AUDITOR (sion-venv)
# ===========================================================================

def _place_in_venv(out_dir: pathlib.Path) -> None:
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
        raise RuntimeError(f"Total GLB size {total_bytes:,} exceeds 1.25 MiB budget!")

    # 2) Commercial avenue bounding boxes
    GROUPS = {
        "avenue_de_la_gare":   (-280.0,  20.0, 120.0, 505.0),
        "avenue_du_midi":      (-250.0, 110.0, -30.0, 150.0),
        "avenue_de_france":    (-670.0,-345.0,  25.0, 415.0),
        "avenue_de_pratifori": (-375.0,-100.0, 190.0, 455.0),
        "rue_de_lausanne":     (-710.0,-370.0,-230.0,  75.0),
        "avenue_de_tourbillon":(  95.0, 610.0,-150.0, 210.0),
    }

    # Pre-index RSTR triangles in 12m spatial grid for instant queries
    rstr = pcp.RstrIndex(SION_MAP_DIR / "streets_sion.rstr")
    r_grid: dict[tuple[int, int], list] = {}
    loaded_rstr: set[tuple[int, int]] = set()
    for x0, x1, z0, z1 in GROUPS.values():
        for tx in range(int(math.floor((x0 + 1536.0) / 192.0)), int(math.floor((x1 + 1536.0) / 192.0)) + 1):
            for tz in range(int(math.floor((z0 + 1536.0) / 192.0)), int(math.floor((z1 + 1536.0) / 192.0)) + 1):
                if (tx, tz) in loaded_rstr:
                    continue
                loaded_rstr.add((tx, tz))
                for tr in (rstr.load_tile(tx, tz) or []):
                    minx, maxx, minz, maxz = tr[:4]
                    for gx in range(int(math.floor(minx / 12.0)), int(math.floor(maxx / 12.0)) + 1):
                        for gz in range(int(math.floor(minz / 12.0)), int(math.floor(maxz / 12.0)) + 1):
                            r_grid.setdefault((gx, gz), []).append(tr)

    def rstr_sample_fast(x: float, z: float):
        best = None
        for minx, maxx, minz, maxz, v0, v1, v2 in r_grid.get((int(math.floor(x / 12.0)), int(math.floor(z / 12.0))), ()):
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

    # Load RCGA building tris (12m grid)
    rcga = pcp.RcgaIndex(SION_MAP_DIR / "tiles")
    wall_grid: dict[tuple[int, int], list] = {}
    bldg_tri_grid: dict[tuple[int, int], list] = {}
    loaded_rcga: set[tuple[int, int]] = set()
    for tx, tz in loaded_rstr:
        if (tx, tz) in loaded_rcga:
            continue
        loaded_rcga.add((tx, tz))
        all_tris, wall_tris = rcga.load_tile(tx, tz)
        for wt in wall_tris:
            minx, maxx, _my0, _my1, minz, maxz = wt[:6]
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

    def min_wall_dist(x: float, z: float, max_d: float = 8.0) -> float:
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
                    minx, maxx, _my0, _my1, minz, maxz, a, b, c, _n, _bid = wt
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
                    minx, maxx, _my0, _my1, minz, maxz, a, b, c, _n, _bid = wt
                    if x + best_d < minx or x - best_d > maxx or z + best_d < minz or z - best_d > maxz:
                        continue
                    for p0, p1 in ((a, b), (b, c), (c, a)):
                        ex, ez = p1[0] - p0[0], p1[2] - p0[2]
                        l2 = ex * ex + ez * ez
                        if l2 < 0.8:
                            continue
                        t = max(0.0, min(1.0, ((x - p0[0]) * ex + (z - p0[2]) * ez) / l2))
                        dx, dz = x - (p0[0] + t * ex), z - (p0[2] + t * ez)
                        d = math.hypot(dx, dz)
                        if 0.05 < d < best_d:
                            best_d = d
                            best_n = (dx / d, dz / d)
        return best_n

    # Load water mask (alpha > 20 = water)
    smask = imagecodecs.imread(str(SION_MAP_DIR / "terrain_surface_mask.png"))
    mh, mw = smask.shape[:2]

    def is_water_near(x: float, z: float, r: float = 2.0) -> bool:
        mx = int((x + 1536.0) / 3072.0 * (mw - 1))
        mz = int((z + 1536.0) / 3072.0 * (mh - 1))
        pr = int(math.ceil(r / (3072.0 / (mw - 1)))) + 1
        x0, x1 = max(0, mx - pr), min(mw - 1, mx + pr)
        z0, z1 = max(0, mz - pr), min(mh - 1, mz + pr)
        return bool(np.any(smask[z0:z1 + 1, x0:x1 + 1, 3] > 20))

    # Load tracks & crossings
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
            best = min(best, _obb_dist(x, z, cx, cz, yaw, hl, hw))
        for cx, cz, yaw, hl, hw in rmp_grid.get((gx, gz), ()):
            best = min(best, _obb_dist(x, z, cx, cz, yaw, hl, hw), _obb_dist(x, z, cx, cz, -yaw, hl, hw))
        return best

    # Load trees_sion.bin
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

    # ALL prior curated manifests (props + landmarks + sion_curated_placements.json)
    exist_grid: dict[tuple[int, int], list[tuple[float, float]]] = {}
    for p in sorted(KITS_DIR.rglob("placements.json")) + sorted((SION_MAP_DIR / "landmarks").rglob("placements.json")) + [KITS_DIR / "sion_curated_placements.json"]:
        if p.parent == out_dir or not p.exists():
            continue
        data = json.loads(p.read_text(encoding="utf-8"))
        items = data if isinstance(data, list) else data.get("placements", [])
        for it in items:
            ex, ez = float(it["x"]), float(it["z"])
            exist_grid.setdefault((int(math.floor(ex / 16.0)), int(math.floor(ez / 16.0))), []).append((ex, ez))

    def min_exist_dist(x: float, z: float) -> float:
        gx, gz = int(math.floor(x / 16.0)), int(math.floor(z / 16.0))
        best = 999.0
        for dx in (-1, 0, 1):
            for dz in (-1, 0, 1):
                for ex, ez in exist_grid.get((gx + dx, gz + dz), ()):
                    best = min(best, math.hypot(x - ex, z - ez))
        return best

    def _local_to_world(x: float, z: float, yaw_deg: float, lx: float, lz: float) -> tuple[float, float]:
        yr = math.radians(yaw_deg)
        c, s = math.cos(yr), math.sin(yr)
        return (x + lx * c + lz * s, z - lx * s + lz * c)

    def sample_dense_grid(x: float, z: float, yaw_deg: float, xmin: float, xmax: float, zmin: float, zmax: float, step: float = 0.5):
        nx = max(2, int(math.ceil((xmax - xmin) / step)))
        nz = max(2, int(math.ceil((zmax - zmin) / step)))
        xs = np.linspace(xmin, xmax, nx + 1)
        zs = np.linspace(zmin, zmax, nz + 1)
        return [_local_to_world(x, z, yaw_deg, float(lx), float(lz)) for lx in xs for lz in zs]

    def validate_pose(name: str, x: float, z: float, yaw_deg: float, placed_list: list[dict]) -> dict | None:
        sp = PROP_SPECS[name]
        bxmin, bxmax, bzmin, bzmax, bymin = glb_bounds[name]
        pad_top = sp["pad_top"]
        skirt = -bymin  # expected 0.90 m
        c_rstr = rstr_sample_fast(x, z)
        if c_rstr is None or c_rstr[1] not in (1, 2, 4) or (c_rstr[2] & pcp.CARRIAGEWAY_FEAT_MASK):
            return None
        cy = float(c_rstr[0])

        # Center clearances
        if min_exist_dist(x, z) < 4.55:
            return None
        if min_wall_dist(x, z, 2.5) < 1.80:
            return None
        if is_water_near(x, z, 2.5):
            return None
        for other in placed_list:
            if math.hypot(x - other["x"], z - other["z"]) < 14.0:
                return None

        pts = sample_dense_grid(x, z, yaw_deg, bxmin, bxmax, bzmin, bzmax, step=0.5)
        ys_rstr = []
        for px, pz in pts:
            sr = rstr_sample_fast(px, pz)
            if sr is None or sr[1] not in (1, 2, 4):
                return None
            if sr[2] & pcp.CARRIAGEWAY_FEAT_MASK:
                return None
            ys_rstr.append(float(sr[0]))
            if inside_building_fast(px, pz, 0.25):
                return None
            if min_wall_dist(px, pz, 1.5) < 1.30:
                return None
            if min_track_dist(px, pz) < 2.2:
                return None
            if min_tree_dist(px, pz) < 2.2:
                return None
            if is_water_near(px, pz, 1.0):
                return None
            if min_exist_dist(px, pz) < 4.50:
                return None

        r_min, r_max = min(ys_rstr), max(ys_rstr)
        r_dy = r_max - r_min
        if r_dy > 0.30:
            return None

        y_off = round(max(0.0, (r_max - cy) + 0.052 - pad_top), 3)
        deck_margin = (cy + y_off + pad_top) - r_max
        skirt_margin = r_min - (cy + y_off - skirt)
        if deck_margin < 0.045 or skirt_margin <= 0.25:
            return None

        return {
            "x": round(x, 3),
            "z": round(z, 3),
            "yOffset": y_off,
            "yawDeg": round(yaw_deg, 1),
            "rstr_dy": r_dy,
            "deck_margin": deck_margin,
            "skirt_margin": skirt_margin,
        }

    # Gather sidewalk candidates per boulevard (prioritize wide modern sidewalks surf=2,4 near storefronts)
    cands_by_grp: dict[str, list[tuple[float, float, float]]] = {}
    rng = random.Random(1420)
    for grp, (x0, x1, z0, z1) in GROUPS.items():
        pts = []
        for x in np.arange(x0, x1, 6.0):
            for z in np.arange(z0, z1, 6.0):
                sr = rstr_sample_fast(float(x), float(z))
                if sr is None or sr[1] not in (1, 2, 4) or (sr[2] & pcp.CARRIAGEWAY_FEAT_MASK):
                    continue
                if min_exist_dist(float(x), float(z)) < 4.55:
                    continue
                dw = min_wall_dist(float(x), float(z), 10.0)
                if dw < 2.2:
                    continue
                # Score: prefer storefront edge (2.5..6.0 m from wall) & modern sidewalk/plaza (surf 2,4)
                edge = 0.0 if dw <= 6.0 else (dw - 6.0) * 0.4
                surf_pen = 0.0 if sr[1] in (2, 4) else 0.8
                pts.append((edge + surf_pen + rng.random() * 0.6, float(x), float(z)))
        pts.sort(key=lambda t: t[0])
        cands_by_grp[grp] = pts
        print(f"[W14B CAND] {grp:22s}: {len(pts)} sidewalk candidates")

    # Target 84 balanced placements (14 per boulevard, 14 per asset)
    target_per_grp = {
        "avenue_de_la_gare": 14,
        "avenue_du_midi": 14,
        "avenue_de_france": 14,
        "avenue_de_pratifori": 14,
        "rue_de_lausanne": 14,
        "avenue_de_tourbillon": 14,
    }
    target_per_asset = {n: 14 for n in PROP_NAMES}
    placed: list[dict] = []
    counts: Counter = Counter()
    grp_counts: Counter = Counter()

    # Round-robin across boulevards for even geographic coverage
    grp_order = list(GROUPS.keys())
    grp_idx = {g: 0 for g in grp_order}
    made_progress = True
    while made_progress and len(placed) < 84:
        made_progress = False
        for grp in grp_order:
            if grp_counts[grp] >= target_per_grp[grp]:
                continue
            lst = cands_by_grp[grp]
            while grp_idx[grp] < len(lst):
                _sc, x, z = lst[grp_idx[grp]]
                grp_idx[grp] += 1
                wn = nearest_wall_normal(x, z, max_d=12.0)
                yaw = math.degrees(math.atan2(wn[0], wn[1])) if wn is not None else 0.0
                ordered = sorted(PROP_NAMES, key=lambda pn: (counts[pn] / target_per_asset[pn], counts[pn]))
                ok = False
                for pn in ordered:
                    if counts[pn] >= target_per_asset[pn]:
                        continue
                    res = validate_pose(pn, x, z, yaw, placed)
                    if res is not None:
                        placed.append({
                            "kit": "props/sion_commercial_avenues",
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
                        ok = True
                        made_progress = True
                        break
                if ok:
                    break

    # Independent FULL re-audit of every saved placement using exact rstr.sample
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
            sr = rstr.sample(px, pz)
            if sr is None or sr[1] not in (1, 2, 4):
                bad_surf += 1
                continue
            if sr[2] & pcp.CARRIAGEWAY_FEAT_MASK:
                marking_hits += 1
            ys.append(float(sr[0]))
            if inside_building_fast(px, pz, 0.20):
                bldg_clips += 1
            if is_water_near(px, pz, 0.5):
                water_hits += 1
            min_wall = min(min_wall, min_wall_dist(px, pz, 6.0))
            min_trk = min(min_trk, min_track_dist(px, pz))
            min_tree = min(min_tree, min_tree_dist(px, pz))
            min_exist = min(min_exist, min_exist_dist(px, pz))
        rmin, rmax = min(ys), max(ys)
        worst_dy = max(worst_dy, rmax - rmin)
        worst_deck = min(worst_deck, (cy + it["yOffset"] + sp["pad_top"]) - rmax)
        worst_skirt = min(worst_skirt, rmin - (cy + it["yOffset"] - (-bymin)))
        for j in range(i + 1, len(placed)):
            min_pair = min(min_pair, math.hypot(it["x"] - placed[j]["x"], it["z"] - placed[j]["z"]))

    assert 70 <= len(placed) <= 90, f"Expected 70..90 placements, got {len(placed)}"
    assert bad_surf == 0, f"bad_surf={bad_surf}"
    assert marking_hits == 0, f"marking_hits={marking_hits}"
    assert bldg_clips == 0, f"bldg_clips={bldg_clips}"
    assert water_hits == 0, f"water_hits={water_hits}"
    assert worst_dy <= 0.30, f"max_rstr_dy={worst_dy:.3f} > 0.30 m"
    assert worst_deck >= 0.045, f"worst_deck_margin={worst_deck:.3f} < 0.045 m"
    assert worst_skirt > 0.25, f"worst_skirt_margin={worst_skirt:.3f} <= 0.25 m"
    assert min_exist >= 4.5, f"min_exist_dist={min_exist:.2f} < 4.5 m"

    manifest = {
        "version": 1,
        "zone": "sion_commercial_avenues",
        "notes": "Wave 14-B: Sion Modern Commercial Avenues & Cafe-Terrace Boulevards (citylight poster vitrines, cafe parasol terraces, Swiss pharmacy clock columns, stainless drinking fountains, architectural bike racks, Corten bench bays). -0.90 m buried skirts, +0.12 m plinths, dense 0.5 m interior RSTR grid audit. Zero C# edits; auto-loaded by SionCuratedPropsRenderer.",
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
        "water_hits": water_hits,
        "counts_by_asset": dict(sorted(counts.items())),
        "counts_by_group": dict(sorted(grp_counts.items())),
        "placements": placed,
    }
    out_json = out_dir / "placements.json"
    out_json.write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")

    print(f"[W14B PLACE OK] Wrote {out_json} ({len(placed)} placements, {total_bytes:,} B)")
    print("  By asset:", dict(sorted(counts.items())))
    print("  By group:", dict(sorted(grp_counts.items())))
    print(f"  max_rstr_dy: {worst_dy:.3f} m (<= 0.300)")
    print(f"  worst_dense_deck_margin: {worst_deck:.3f} m (>= 0.045)")
    print(f"  worst_skirt_margin: {worst_skirt:.3f} m (> 0.250)")
    print(f"  min_rcga_wall_dist: {min_wall:.2f} m")
    print(f"  min_track_dist: {min_trk:.2f} m")
    print(f"  min_tree_dist: {min_tree:.2f} m")
    print(f"  min_existing_prop_dist: {min_exist:.2f} m (>= 4.50)")
    print(f"  min_pairwise_dist: {min_pair:.2f} m")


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
