"""Deterministic Blender 5.3.1 generator for Sion Wave 3-B:
Place du Midi / Avenue de la Gare & Gare CFF Rail Yard Civic Hero Props.

Builds 7 reusable, watertight, embedded-PBR glTF 2.0 (.glb) assets (total <= 2.0 MiB,
no Draco/meshopt/KTX2, doubleSided=false) into:
  assets/kits/sion/props/midi_gare_civic/*.glb

  1. sbb_flirt_end_car.glb           - SBB CFF FFS FLIRT (RABe 523) cab end car w/ pantograph
  2. sbb_flirt_mid_car.glb           - SBB CFF FFS FLIRT intermediate coach w/ Jacobs bellows
  3. sbb_catenary_portal_gantry.glb  - Galvanized steel 4-track SBB catenary portal gantry
  4. midi_cafe_kiosk_pergola.glb     - Place du Midi Swiss larch timber-and-glass cafe kiosk
  5. gare_bus_hub_totem.glb          - CarPostal / Bus Sedunois illuminated route pylon
  6. midi_civic_planter_bench.glb    - AcclimataSion granite/concrete planter bench w/ alpine flora
  7. civic_bike_shelter_station.glb  - Glazed bike rack shelter + Swiss 3-stream recycling station

Also validates and writes 55-80 grounded instances into:
  assets/kits/sion/props/midi_gare_civic/placements.json

And renders studio inspection PNGs straight from the exported GLBs:
  - contact_sheet_midi_gare_civic.png
  - closeup_flirt_train.png
  - closeup_midi_kiosk_civic.png
  - plan_view_placements.png

Usage:
  blender --background --factory-startup --python tools/maps/sion/build_midi_gare_civic.py -- \
      --out-dir assets/kits/sion/props/midi_gare_civic \
      --render-dir <scratch_dir>
"""
from __future__ import annotations

import argparse
import json
import math
import pathlib
import struct
import sys
import tempfile
import zlib
from collections import Counter
from typing import Sequence

import bmesh
import bpy
import numpy as np
from mathutils import Euler, Matrix, Vector

REPO_ROOT = pathlib.Path(__file__).resolve().parents[3]
SION_DIR = REPO_ROOT / "assets" / "maps" / "sion"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
DEFAULT_OUT_DIR = KITS_DIR / "props" / "midi_gare_civic"

ZONE_X_MIN, ZONE_X_MAX = -420.0, -40.0
ZONE_Z_MIN, ZONE_Z_MAX = -20.0, 560.0
MAX_TOTAL_GLB_BYTES = int(2.0 * 1024 * 1024)  # Strict 2.0 MiB budget


# ---------------------------------------------------------------------------
# Pure-stdlib PNG writer + compact 5x7 bitmap font for crisp signage textures
# ---------------------------------------------------------------------------
def write_png(path: pathlib.Path, rgb_or_rgba: np.ndarray) -> None:
    arr = np.asarray(rgb_or_rgba, dtype=np.uint8)
    h, w, ch = arr.shape
    color_type = 6 if ch == 4 else 2
    raw_rows = b"".join(b"\x00" + arr[y].tobytes() for y in range(h))

    def chunk(tag: bytes, data: bytes) -> bytes:
        crc = zlib.crc32(tag + data) & 0xFFFFFFFF
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", crc)

    ihdr = struct.pack(">IIBBBBB", w, h, 8, color_type, 0, 0, 0)
    png = b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr) + chunk(b"IDAT", zlib.compress(raw_rows, 9)) + chunk(b"IEND", b"")
    path.write_bytes(png)


def save_jpg_via_blender(path: pathlib.Path, rgb: np.ndarray, quality: int = 84) -> None:
    """Writes a compact RGB JPEG using Blender's built-in image encoder."""
    h, w, _ = rgb.shape
    img = bpy.data.images.new(name=f"_tmp_{path.stem}", width=w, height=h, alpha=False)
    rgba = np.ones((h, w, 4), dtype=np.float32)
    rgba[:, :, :3] = np.flipud(rgb).astype(np.float32) / 255.0
    img.pixels.foreach_set(rgba.ravel())
    img.filepath_raw = str(path)
    img.file_format = "JPEG"
    scene = bpy.context.scene
    prev_fmt = scene.render.image_settings.file_format
    prev_q = scene.render.image_settings.quality
    scene.render.image_settings.file_format = "JPEG"
    scene.render.image_settings.quality = quality
    img.save_render(str(path), scene=scene)
    scene.render.image_settings.file_format = prev_fmt
    scene.render.image_settings.quality = prev_q
    bpy.data.images.remove(img)


FONT_5X7: dict[str, list[str]] = {
    "A": ["01110", "10001", "10001", "11111", "10001", "10001", "10001"],
    "B": ["11110", "10001", "10001", "11110", "10001", "10001", "11110"],
    "C": ["01111", "10000", "10000", "10000", "10000", "10000", "01111"],
    "D": ["11110", "10001", "10001", "10001", "10001", "10001", "11110"],
    "E": ["11111", "10000", "10000", "11110", "10000", "10000", "11111"],
    "F": ["11111", "10000", "10000", "11110", "10000", "10000", "10000"],
    "G": ["01111", "10000", "10000", "10111", "10001", "10001", "01110"],
    "H": ["10001", "10001", "10001", "11111", "10001", "10001", "10001"],
    "I": ["01110", "00100", "00100", "00100", "00100", "00100", "01110"],
    "J": ["00111", "00010", "00010", "00010", "10010", "10010", "01100"],
    "K": ["10001", "10010", "10100", "11000", "10100", "10010", "10001"],
    "L": ["10000", "10000", "10000", "10000", "10000", "10000", "11111"],
    "M": ["10001", "11011", "10101", "10101", "10001", "10001", "10001"],
    "N": ["10001", "11001", "10101", "10011", "10001", "10001", "10001"],
    "O": ["01110", "10001", "10001", "10001", "10001", "10001", "01110"],
    "P": ["11110", "10001", "10001", "11110", "10000", "10000", "10000"],
    "R": ["11110", "10001", "10001", "11110", "10100", "10010", "10001"],
    "S": ["01111", "10000", "10000", "01110", "00001", "00001", "11110"],
    "T": ["11111", "00100", "00100", "00100", "00100", "00100", "00100"],
    "U": ["10001", "10001", "10001", "10001", "10001", "10001", "01110"],
    "V": ["10001", "10001", "10001", "10001", "10001", "01010", "00100"],
    "W": ["10001", "10001", "10001", "10101", "10101", "11011", "10001"],
    "Y": ["10001", "10001", "01010", "00100", "00100", "00100", "00100"],
    "0": ["01110", "10011", "10101", "10101", "11001", "10001", "01110"],
    "1": ["00100", "01100", "00100", "00100", "00100", "00100", "01110"],
    "2": ["01110", "10001", "00001", "00110", "01000", "10000", "11111"],
    "3": ["11110", "00001", "00001", "01110", "00001", "00001", "11110"],
    "5": ["11111", "10000", "11110", "00001", "00001", "10001", "01110"],
    "7": ["11111", "00001", "00010", "00100", "01000", "01000", "01000"],
    "8": ["01110", "10001", "10001", "01110", "10001", "10001", "01110"],
    "9": ["01110", "10001", "10001", "01111", "00001", "00001", "01110"],
    ".": ["00000", "00000", "00000", "00000", "00000", "01100", "01100"],
    ":": ["00000", "01100", "01100", "00000", "01100", "01100", "00000"],
    "'": ["00100", "00100", "00000", "00000", "00000", "00000", "00000"],
    "-": ["00000", "00000", "00000", "11111", "00000", "00000", "00000"],
    " ": ["00000", "00000", "00000", "00000", "00000", "00000", "00000"],
}


def draw_text(
    canvas: np.ndarray,
    text: str,
    x0: int,
    y0: int,
    scale: int,
    color: tuple[int, int, int],
    tracking: int = 1,
) -> None:
    h, w, _ = canvas.shape
    cx = x0
    col = np.array(color, dtype=np.uint8)
    for ch in text.upper():
        pat = FONT_5X7.get(ch, FONT_5X7[" "])
        for ry, row in enumerate(pat):
            for rx, bit in enumerate(row):
                if bit == "1":
                    px0 = max(0, cx + rx * scale)
                    px1 = min(w, cx + (rx + 1) * scale)
                    py0 = max(0, y0 + ry * scale)
                    py1 = min(h, y0 + (ry + 1) * scale)
                    if px1 > px0 and py1 > py0:
                        canvas[py0:py1, px0:px1, :3] = col
        cx += (5 + tracking) * scale


def draw_swiss_cross(canvas: np.ndarray, cx: int, cy: int, size: int, bg: tuple[int, int, int] = (205, 24, 24)) -> None:
    h, w, _ = canvas.shape
    hs = size // 2
    x0, x1 = max(0, cx - hs), min(w, cx + hs)
    y0, y1 = max(0, cy - hs), min(h, cy + hs)
    canvas[y0:y1, x0:x1, :3] = bg
    arm = max(2, int(size * 0.62))
    bar = max(1, int(size * 0.20))
    canvas[max(0, cy - bar // 2):min(h, cy + (bar + 1) // 2), max(0, cx - arm // 2):min(w, cx + (arm + 1) // 2), :3] = (248, 248, 246)
    canvas[max(0, cy - arm // 2):min(h, cy + (arm + 1) // 2), max(0, cx - bar // 2):min(w, cx + (bar + 1) // 2), :3] = (248, 248, 246)


# ---------------------------------------------------------------------------
# Procedural Embedded PBR Texture Atlas Generator (compact, crisp, deterministic)
# ---------------------------------------------------------------------------
def generate_textures(tex_dir: pathlib.Path) -> dict[str, pathlib.Path]:
    rng = np.random.default_rng(20261221)
    paths: dict[str, pathlib.Path] = {}

    # 1. Warm Swiss Larch Vertical Slats (albedo + subtle grain)
    W, H = 256, 256
    yy, xx = np.mgrid[0:H, 0:W]
    n_slats = 10
    slat_w = W / n_slats
    slat_id = np.floor(xx / slat_w).astype(np.int32)
    slat_pos = (xx % slat_w) / slat_w
    gap = (slat_pos < 0.08) | (slat_pos > 0.94)
    grain = (
        np.sin((yy * 0.07 + slat_id * 2.1) + 0.6 * np.sin(xx * 0.35)) * 0.5
        + np.sin(yy * 0.22 + slat_id * 5.7) * 0.25
        + np.sin(xx * 0.9 + yy * 0.03) * 0.25
    )
    slat_tint = rng.uniform(-16, 16, size=n_slats)[slat_id]
    larch = np.zeros((H, W, 3), dtype=np.float32)
    larch[:, :, 0] = 176 + slat_tint + grain * 14
    larch[:, :, 1] = 122 + slat_tint * 0.8 + grain * 10
    larch[:, :, 2] = 74 + slat_tint * 0.55 + grain * 7
    larch += rng.normal(0, 2.5, size=(H, W, 3))
    larch[gap] *= 0.28
    p = tex_dir / "tex_larch_wood.jpg"
    save_jpg_via_blender(p, np.clip(larch, 0, 255), quality=82)
    paths["larch"] = p

    # 2. Valais Granite / Architectural Honed Concrete
    W, H = 256, 256
    noise_lo = rng.normal(0, 1.0, size=(32, 32))
    noise_lo = np.repeat(np.repeat(noise_lo, 8, axis=0), 8, axis=1)
    speck = rng.normal(0, 1.0, size=(H, W))
    base = 174 + noise_lo * 8.0 + speck * 11.0
    granite = np.stack([base + 3, base + 1, base - 4], axis=-1)
    # Faint dark biotite flecks + light quartz flecks
    dark_f = rng.random((H, W)) < 0.045
    light_f = rng.random((H, W)) < 0.035
    granite[dark_f] *= 0.62
    granite[light_f] = np.minimum(255, granite[light_f] * 1.18 + 15)
    p = tex_dir / "tex_granite_concrete.jpg"
    save_jpg_via_blender(p, np.clip(granite, 0, 255), quality=80)
    paths["granite"] = p

    # 3. Retractable Cafe Awning Stripes (cream + Valais burgundy)
    W, H = 256, 128
    yy, xx = np.mgrid[0:H, 0:W]
    stripe = ((xx // 18) % 2) == 0
    weave = (np.sin(xx * 1.57) * 0.5 + np.sin(yy * 1.57) * 0.5) * 4.5
    awning = np.zeros((H, W, 3), dtype=np.float32)
    awning[stripe] = (232, 224, 206)
    awning[~stripe] = (146, 36, 40)
    awning += weave[:, :, None]
    awning[H - 12:, :, :] *= 0.85  # subtle hem shadow
    p = tex_dir / "tex_awning_stripe.jpg"
    save_jpg_via_blender(p, np.clip(awning, 0, 255), quality=84)
    paths["awning"] = p

    # 4. Kiosk Fascia Sign: "PRESSE . CAFE . MIDI"
    W, H = 512, 96
    ks = np.full((H, W, 3), (28, 32, 38), dtype=np.uint8)
    ks[0:6, :, :] = (204, 28, 28)
    ks[H - 5:H, :, :] = (182, 134, 82)
    draw_swiss_cross(ks, 48, 48, 42)
    draw_text(ks, "PRESSE - CAFE - MIDI", 92, 31, scale=3, color=(244, 240, 232), tracking=1)
    p = tex_dir / "tex_kiosk_sign.jpg"
    save_jpg_via_blender(p, ks, quality=86)
    paths["kiosk_sign"] = p

    # 5. SBB CFF FFS FLIRT Destination Matrix (emissive amber LED)
    W, H = 256, 64
    dest = np.full((H, W, 3), (10, 12, 14), dtype=np.uint8)
    draw_text(dest, "IR 90  SION", 22, 18, scale=3, color=(255, 178, 34), tracking=1)
    p = tex_dir / "tex_sbb_dest.jpg"
    save_jpg_via_blender(p, dest, quality=86)
    paths["sbb_dest"] = p

    # 6. SBB CFF FFS Car Side Livery Plaque
    W, H = 512, 96
    liv = np.full((H, W, 3), (236, 238, 240), dtype=np.uint8)
    liv[:10, :, :] = (34, 38, 44)
    liv[H - 12:, :, :] = (196, 24, 26)
    draw_swiss_cross(liv, 52, 46, 40)
    draw_text(liv, "SBB CFF FFS", 94, 30, scale=4, color=(24, 26, 30), tracking=1)
    p = tex_dir / "tex_sbb_logo.jpg"
    save_jpg_via_blender(p, liv, quality=88)
    paths["sbb_logo"] = p

    # 7. CarPostal / Bus Sedunois Hub Totem Face
    W, H = 256, 512
    tot = np.full((H, W, 3), (36, 40, 48), dtype=np.uint8)
    # PostAuto Swiss Yellow Header
    tot[0:118, :, :] = (242, 196, 18)
    tot[118:128, :, :] = (16, 62, 148)
    # Blue badge with yellow H / bus emblem
    tot[18:72, 22:82, :] = (16, 62, 148)
    draw_text(tot, "BUS", 32, 34, scale=2, color=(248, 204, 24), tracking=1)
    draw_text(tot, "CARPOSTAL", 92, 36, scale=2, color=(24, 26, 30), tracking=1)
    draw_text(tot, "SION GARE", 24, 80, scale=3, color=(20, 22, 26), tracking=1)
    # Cobalt-blue live departures LCD screen
    tot[148:308, 18:238, :] = (14, 48, 114)
    tot[148:174, 18:238, :] = (24, 78, 168)
    draw_text(tot, "DEPARTS", 28, 155, scale=2, color=(242, 244, 248), tracking=1)
    draw_text(tot, "L1 PLANTA  2'", 28, 190, scale=2, color=(252, 210, 58), tracking=1)
    draw_text(tot, "L2 VALERE  5'", 28, 222, scale=2, color=(244, 246, 250), tracking=1)
    draw_text(tot, "351 NENDAZ 8'", 28, 254, scale=2, color=(244, 246, 250), tracking=1)
    draw_text(tot, "371 AVEN  12'", 28, 282, scale=2, color=(220, 232, 252), tracking=1)
    # White illuminated timetable vitrine below
    tot[332:472, 22:234, :] = (228, 230, 232)
    tot[332:352, 22:234, :] = (202, 26, 28)
    for ry in range(366, 462, 16):
        tot[ry:ry + 4, 34:222, :] = (130, 138, 148)
        tot[ry:ry + 4, 34:68, :] = (16, 62, 148)
    tot[480:496, :, :] = (242, 196, 18)
    p = tex_dir / "tex_bus_totem.jpg"
    save_jpg_via_blender(p, tot, quality=86)
    paths["bus_totem"] = p

    # 8. Bus Totem Emissive Map (only LCD + header band glow softly)
    tot_em = np.zeros((H, W, 3), dtype=np.uint8)
    tot_em[148:308, 18:238, :] = tot[148:308, 18:238, :]
    tot_em[332:472, 22:234, :] = (tot[332:472, 22:234, :].astype(np.float32) * 0.35).astype(np.uint8)
    p = tex_dir / "tex_bus_totem_em.jpg"
    save_jpg_via_blender(p, tot_em, quality=82)
    paths["bus_totem_em"] = p

    # 9. Swiss 3-Stream Recycling Fascia Strip (PET / ALU / PAPIER)
    W, H = 512, 96
    rc = np.full((H, W, 3), (46, 50, 56), dtype=np.uint8)
    # PET blue bay
    rc[6:90, 8:166, :] = (18, 86, 178)
    draw_text(rc, "PET", 62, 34, scale=3, color=(248, 250, 252), tracking=2)
    # ALU yellow bay
    rc[6:90, 176:336, :] = (232, 182, 16)
    draw_text(rc, "ALU", 228, 34, scale=3, color=(26, 28, 32), tracking=2)
    # PAPIER anthracite bay
    rc[6:90, 346:504, :] = (64, 68, 74)
    draw_text(rc, "PAPIER", 362, 34, scale=3, color=(242, 244, 246), tracking=1)
    p = tex_dir / "tex_recycling.jpg"
    save_jpg_via_blender(p, rc, quality=86)
    paths["recycling"] = p

    return paths


# ---------------------------------------------------------------------------
# Coordinate & Material Helpers (glTF Y-up -> Blender Z-up)
# ---------------------------------------------------------------------------
def srgb_to_linear(c: float) -> float:
    return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4


def g2b(p: Sequence[float] | Vector) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def make_xf_gltf(
    pos: Sequence[float] = (0.0, 0.0, 0.0),
    rot_xyz_deg: Sequence[float] = (0.0, 0.0, 0.0),
    scale: Sequence[float] = (1.0, 1.0, 1.0),
) -> Matrix:
    e = Euler(tuple(math.radians(a) for a in rot_xyz_deg), "XYZ")
    return Matrix.Translation(Vector(pos)) @ e.to_matrix().to_4x4() @ Matrix.Diagonal((scale[0], scale[1], scale[2], 1.0))


def load_packed_image(path: pathlib.Path, colorspace: str = "sRGB") -> bpy.types.Image:
    img = bpy.data.images.load(str(path), check_existing=True)
    img.colorspace_settings.name = colorspace
    img.pack()
    return img


def make_materials(tex_paths: dict[str, pathlib.Path]) -> dict[str, bpy.types.Material]:
    mats: dict[str, bpy.types.Material] = {}

    def solid_mat(
        name: str,
        srgb: tuple[float, float, float],
        metallic: float,
        roughness: float,
        em_srgb: tuple[float, float, float] | None = None,
        em_strength: float = 0.0,
        alpha: float = 1.0,
    ) -> bpy.types.Material:
        mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        nt = mat.node_tree
        nt.nodes.clear()
        out = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
        bsdf.inputs["Base Color"].default_value = (
            srgb_to_linear(srgb[0]), srgb_to_linear(srgb[1]), srgb_to_linear(srgb[2]), alpha
        )
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        if alpha < 0.999:
            bsdf.inputs["Alpha"].default_value = alpha
        if em_srgb is not None and em_strength > 0.0:
            bsdf.inputs["Emission Color"].default_value = (
                srgb_to_linear(em_srgb[0]), srgb_to_linear(em_srgb[1]), srgb_to_linear(em_srgb[2]), 1.0
            )
            bsdf.inputs["Emission Strength"].default_value = em_strength
        mat.use_backface_culling = True
        mats[name] = mat
        return mat

    def tex_mat(
        name: str,
        albedo_key: str,
        metallic: float = 0.0,
        roughness: float = 0.65,
        em_key: str | None = None,
        em_strength: float = 0.0,
    ) -> bpy.types.Material:
        mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        nt = mat.node_tree
        nt.nodes.clear()
        out = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
        tex = nt.nodes.new("ShaderNodeTexImage")
        tex.image = load_packed_image(tex_paths[albedo_key], "sRGB")
        nt.links.new(tex.outputs["Color"], bsdf.inputs["Base Color"])
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        if em_key is not None and em_strength > 0.0:
            etex = nt.nodes.new("ShaderNodeTexImage")
            etex.image = load_packed_image(tex_paths[em_key], "sRGB")
            nt.links.new(etex.outputs["Color"], bsdf.inputs["Emission Color"])
            bsdf.inputs["Emission Strength"].default_value = em_strength
        mat.use_backface_culling = True
        mats[name] = mat
        return mat

    # Core architectural / railcar / street furniture materials
    solid_mat("sbb_white",       (0.91, 0.92, 0.93), 0.18, 0.30)
    solid_mat("sbb_red",         (0.79, 0.09, 0.10), 0.16, 0.28)
    solid_mat("sbb_anthracite",  (0.14, 0.15, 0.17), 0.35, 0.38)
    solid_mat("sbb_roof_grey",   (0.36, 0.38, 0.40), 0.42, 0.52)
    solid_mat("sbb_glass",       (0.10, 0.16, 0.20), 0.25, 0.08)
    solid_mat("sbb_yellow",      (0.95, 0.77, 0.08), 0.12, 0.34)
    solid_mat("rubber_black",    (0.08, 0.08, 0.09), 0.00, 0.88)
    solid_mat("wheel_steel",     (0.46, 0.48, 0.50), 0.88, 0.32)
    solid_mat("galv_steel",      (0.68, 0.71, 0.74), 0.84, 0.34)
    solid_mat("brushed_steel",   (0.76, 0.78, 0.80), 0.90, 0.26)
    solid_mat("dark_steel",      (0.16, 0.17, 0.19), 0.78, 0.38)
    solid_mat("copper_wire",     (0.72, 0.46, 0.28), 0.88, 0.32)
    solid_mat("ceramic_brown",   (0.42, 0.19, 0.11), 0.08, 0.22)
    solid_mat("safety_orange",   (0.92, 0.36, 0.04), 0.05, 0.40)
    solid_mat("headlight_led",   (1.00, 0.96, 0.84), 0.00, 0.12, (1.00, 0.94, 0.78), 3.0)
    solid_mat("taillight_red",   (0.92, 0.08, 0.06), 0.00, 0.18, (0.95, 0.08, 0.05), 2.0)
    solid_mat("warm_soffit",     (0.98, 0.90, 0.72), 0.00, 0.30, (1.00, 0.85, 0.58), 1.6)
    solid_mat("canopy_glass",    (0.56, 0.74, 0.80), 0.10, 0.08, alpha=0.52)
    solid_mat("cobalt_blue",     (0.06, 0.25, 0.62), 0.10, 0.34)
    solid_mat("post_yellow",     (0.95, 0.77, 0.07), 0.08, 0.34)
    solid_mat("soil_dark",       (0.20, 0.14, 0.09), 0.00, 0.96)
    solid_mat("foliage_sun",     (0.30, 0.48, 0.20), 0.00, 0.78)
    solid_mat("foliage_mid",     (0.20, 0.36, 0.14), 0.00, 0.84)
    solid_mat("foliage_sage",    (0.42, 0.52, 0.34), 0.00, 0.82)
    solid_mat("chalk_dark",      (0.11, 0.13, 0.13), 0.02, 0.86)
    solid_mat("larch_slat",      (0.62, 0.41, 0.23), 0.00, 0.66)
    solid_mat("coffee_cream",    (0.92, 0.89, 0.82), 0.00, 0.46)
    solid_mat("terracotta",      (0.68, 0.34, 0.22), 0.00, 0.80)
    solid_mat("news_accent",     (0.78, 0.22, 0.20), 0.00, 0.62)
    solid_mat("birch_bark",      (0.74, 0.71, 0.66), 0.00, 0.88)

    # Embedded texture materials
    tex_mat("larch_tex",         "larch",        metallic=0.00, roughness=0.70)
    tex_mat("granite_tex",       "granite",      metallic=0.02, roughness=0.84)
    tex_mat("awning_tex",        "awning",       metallic=0.00, roughness=0.88)
    tex_mat("kiosk_sign_tex",    "kiosk_sign",   metallic=0.08, roughness=0.38)
    tex_mat("sbb_dest_tex",      "sbb_dest",     metallic=0.00, roughness=0.20, em_key="sbb_dest", em_strength=1.9)
    tex_mat("sbb_logo_tex",      "sbb_logo",     metallic=0.14, roughness=0.32)
    tex_mat("bus_totem_tex",     "bus_totem",    metallic=0.10, roughness=0.34, em_key="bus_totem_em", em_strength=1.1)
    tex_mat("recycling_tex",     "recycling",    metallic=0.18, roughness=0.40)

    return mats


# ---------------------------------------------------------------------------
# Watertight Solid Mesh Builder (outward normals + metric/planar UV mapping)
# ---------------------------------------------------------------------------
class SolidBuilder:
    def __init__(self, name: str, mats: dict[str, bpy.types.Material]) -> None:
        self.name = name
        self.mats = mats
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        self.mat_order: list[str] = []
        self.mat_map: dict[str, int] = {}

    def mat_idx(self, name: str) -> int:
        if name not in self.mat_map:
            self.mat_map[name] = len(self.mat_order)
            self.mat_order.append(name)
        return self.mat_map[name]

    def _orient_faces_outward(self, faces: list[bmesh.types.BMFace]) -> None:
        bmesh.ops.recalc_face_normals(self.bm, faces=faces)

    def _auto_box_uv(self, faces: list[bmesh.types.BMFace], scale: float = 0.65) -> None:
        uv_l = self.uv_layer
        for f in faces:
            n = f.normal
            ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
            for loop in f.loops:
                co = loop.vert.co
                if az >= ax and az >= ay:
                    loop[uv_l].uv = (co.x * scale, co.y * scale)
                elif ax >= ay:
                    loop[uv_l].uv = (co.y * scale, co.z * scale)
                else:
                    loop[uv_l].uv = (co.x * scale, co.z * scale)

    def add_box(
        self,
        size: Sequence[float],
        center: Sequence[float],
        mat: str,
        rot_deg: Sequence[float] = (0.0, 0.0, 0.0),
        bevel: float = 0.0,
        uv_scale: float = 0.65,
    ) -> list[bmesh.types.BMFace]:
        sx, sy, sz = float(size[0]), float(size[1]), float(size[2])
        xf = make_xf_gltf(center, rot_deg)
        corners = [
            (-sx * 0.5, -sy * 0.5, -sz * 0.5),
            ( sx * 0.5, -sy * 0.5, -sz * 0.5),
            ( sx * 0.5,  sy * 0.5, -sz * 0.5),
            (-sx * 0.5,  sy * 0.5, -sz * 0.5),
            (-sx * 0.5, -sy * 0.5,  sz * 0.5),
            ( sx * 0.5, -sy * 0.5,  sz * 0.5),
            ( sx * 0.5,  sy * 0.5,  sz * 0.5),
            (-sx * 0.5,  sy * 0.5,  sz * 0.5),
        ]
        verts = [self.bm.verts.new(g2b(xf @ Vector(c))) for c in corners]
        quads = [
            (0, 3, 2, 1),
            (4, 5, 6, 7),
            (0, 1, 5, 4),
            (2, 3, 7, 6),
            (0, 4, 7, 3),
            (1, 2, 6, 5),
        ]
        mi = self.mat_idx(mat)
        faces = []
        for q in quads:
            f = self.bm.faces.new([verts[i] for i in q])
            f.material_index = mi
            f.smooth = False
            faces.append(f)
        self._orient_faces_outward(faces)
        if bevel > 0.0:
            edges = list({e for f in faces for e in f.edges})
            res = bmesh.ops.bevel(
                self.bm,
                geom=edges,
                offset=min(bevel, min(sx, sy, sz) * 0.24),
                segments=1,
                affect="EDGES",
                clamp_overlap=True,
            )
            all_f = [f for f in (set(faces) | {g for g in res["faces"] if isinstance(g, bmesh.types.BMFace)}) if f.is_valid]
            for f in all_f:
                f.material_index = mi
                f.smooth = False
            faces = all_f
        self._auto_box_uv(faces, uv_scale)
        return faces

    def add_uv_panel(
        self,
        width: float,
        height: float,
        thickness: float,
        center: Sequence[float],
        mat: str,
        side_mat: str,
        rot_deg: Sequence[float] = (0.0, 0.0, 0.0),
        flip_u: bool = False,
    ) -> None:
        """Thin solid box whose front (+Z in local frame) and back (-Z) faces carry full [0,1]x[0,1] UVs."""
        hw, hh, ht = width * 0.5, height * 0.5, thickness * 0.5
        xf = make_xf_gltf(center, rot_deg)
        pts = [
            (-hw, -hh, -ht), (hw, -hh, -ht), (hw, hh, -ht), (-hw, hh, -ht),
            (-hw, -hh,  ht), (hw, -hh,  ht), (hw, hh,  ht), (-hw, hh,  ht),
        ]
        vs = [self.bm.verts.new(g2b(xf @ Vector(c))) for c in pts]
        mi_f = self.mat_idx(mat)
        mi_s = self.mat_idx(side_mat)
        uv_l = self.uv_layer

        # Front (+Z) face: CCW looking from +Z
        u0, u1 = (1.0, 0.0) if flip_u else (0.0, 1.0)
        f_front = self.bm.faces.new([vs[4], vs[5], vs[6], vs[7]])
        f_front.material_index = mi_f
        for loop, uv in zip(f_front.loops, [(u0, 0.0), (u1, 0.0), (u1, 1.0), (u0, 1.0)]):
            loop[uv_l].uv = uv

        f_back = self.bm.faces.new([vs[1], vs[0], vs[3], vs[2]])
        f_back.material_index = mi_f
        for loop, uv in zip(f_back.loops, [(u0, 0.0), (u1, 0.0), (u1, 1.0), (u0, 1.0)]):
            loop[uv_l].uv = uv

        side_faces = []
        for q in [(0, 1, 5, 4), (2, 3, 7, 6), (0, 4, 7, 3), (1, 2, 6, 5)]:
            sf = self.bm.faces.new([vs[i] for i in q])
            sf.material_index = mi_s
            side_faces.append(sf)
        self._orient_faces_outward([f_front, f_back] + side_faces)
        # Re-assign crisp UVs in case orientation reversed winding (flip U on back face so text reads left-to-right from -Z)
        for f, is_back in ((f_front, False), (f_back, True)):
            coords = [xf.inverted() @ Vector((l.vert.co.x, l.vert.co.z, -l.vert.co.y)) for l in f.loops]
            for l, c in zip(f.loops, coords):
                u = (c.x + hw) / max(width, 1e-4)
                if flip_u ^ is_back:
                    u = 1.0 - u
                v = (c.y + hh) / max(height, 1e-4)
                l[uv_l].uv = (u, v)

    def add_cylinder(
        self,
        r0: float,
        r1: float,
        length: float,
        center: Sequence[float],
        mat: str,
        segs: int = 12,
        axis: str = "Y",
        smooth: bool = True,
        rot_deg: Sequence[float] = (0.0, 0.0, 0.0),
    ) -> list[bmesh.types.BMFace]:
        hl = length * 0.5
        xf = make_xf_gltf(center, rot_deg)
        ring0, ring1 = [], []
        for i in range(segs):
            a = 2.0 * math.pi * i / segs
            ca, sa = math.cos(a), math.sin(a)
            if axis == "Y":
                p0, p1 = (ca * r0, -hl, sa * r0), (ca * r1, hl, sa * r1)
            elif axis == "X":
                p0, p1 = (-hl, ca * r0, sa * r0), (hl, ca * r1, sa * r1)
            else:
                p0, p1 = (ca * r0, sa * r0, -hl), (ca * r1, sa * r1, hl)
            ring0.append(self.bm.verts.new(g2b(xf @ Vector(p0))))
            ring1.append(self.bm.verts.new(g2b(xf @ Vector(p1))))
        mi = self.mat_idx(mat)
        faces = []
        for i in range(segs):
            j = (i + 1) % segs
            f = self.bm.faces.new([ring0[i], ring0[j], ring1[j], ring1[i]])
            f.material_index = mi
            f.smooth = smooth
            faces.append(f)
        f0 = self.bm.faces.new(list(reversed(ring0)))
        f1 = self.bm.faces.new(ring1)
        f0.material_index = mi
        f1.material_index = mi
        f0.smooth = False
        f1.smooth = False
        faces.extend([f0, f1])
        self._orient_faces_outward(faces)
        self._auto_box_uv(faces, 0.7)
        return faces

    def add_strut(
        self,
        p0: Sequence[float],
        p1: Sequence[float],
        radius: float,
        mat: str,
        segs: int = 6,
    ) -> None:
        a = Vector(p0)
        b = Vector(p1)
        d = b - a
        ln = d.length
        if ln < 1e-4:
            return
        mid = (a + b) * 0.5
        z_dir = d.normalized()
        up = Vector((0, 1, 0)) if abs(z_dir.y) < 0.92 else Vector((1, 0, 0))
        x_dir = up.cross(z_dir).normalized()
        y_dir = z_dir.cross(x_dir).normalized()
        r0, r1 = [], []
        for i in range(segs):
            ang = 2.0 * math.pi * i / segs
            off = (x_dir * math.cos(ang) + y_dir * math.sin(ang)) * radius
            r0.append(self.bm.verts.new(g2b(a + off)))
            r1.append(self.bm.verts.new(g2b(b + off)))
        mi = self.mat_idx(mat)
        faces = []
        for i in range(segs):
            j = (i + 1) % segs
            f = self.bm.faces.new([r0[i], r0[j], r1[j], r1[i]])
            f.material_index = mi
            f.smooth = segs >= 8
            faces.append(f)
        f0 = self.bm.faces.new(list(reversed(r0)))
        f1 = self.bm.faces.new(r1)
        f0.material_index = mi
        f1.material_index = mi
        faces.extend([f0, f1])
        self._orient_faces_outward(faces)
        self._auto_box_uv(faces, 0.8)

    def add_profile_extrude_x(
        self,
        profile_yz: Sequence[tuple[float, float]],
        width_x: float,
        center_x: float,
        mat: str,
        smooth: bool = False,
    ) -> list[bmesh.types.BMFace]:
        hx = width_x * 0.5
        ring_l = [self.bm.verts.new(g2b((center_x - hx, py, pz))) for py, pz in profile_yz]
        ring_r = [self.bm.verts.new(g2b((center_x + hx, py, pz))) for py, pz in profile_yz]
        n = len(profile_yz)
        mi = self.mat_idx(mat)
        faces = []
        for i in range(n):
            j = (i + 1) % n
            f = self.bm.faces.new([ring_l[i], ring_l[j], ring_r[j], ring_r[i]])
            f.material_index = mi
            f.smooth = smooth
            faces.append(f)
        fl = self.bm.faces.new(list(reversed(ring_l)))
        fr = self.bm.faces.new(ring_r)
        fl.material_index = mi
        fr.material_index = mi
        faces.extend([fl, fr])
        self._orient_faces_outward(faces)
        self._auto_box_uv(faces, 0.4)
        return faces

    def add_shrub_cluster(
        self,
        center: Sequence[float],
        rx: float,
        ry: float,
        rz: float,
        mat: str,
        seed: int = 1,
        subdivisions: int = 1,
    ) -> None:
        """Organic faceted botanical foliage crown (jittered icosphere, never flat cones/frustums)."""
        res = bmesh.ops.create_icosphere(self.bm, subdivisions=subdivisions, radius=1.0)
        verts = res["verts"]
        cx, cy, cz = float(center[0]), float(center[1]), float(center[2])
        for v in verts:
            px, py, pz = v.co.x, v.co.y, v.co.z
            # Deterministic smooth botanical lobe variation
            n = (
                math.sin(px * 3.7 + seed * 1.9) * math.cos(py * 4.1 - seed * 0.7) * 0.14
                + math.sin(pz * 5.3 + seed * 2.7) * 0.10
            )
            s = 1.0 + n
            lx = px * rx * s
            ly = py * ry * s
            lz = pz * rz * s
            # Slightly flatten underside so shrubs sit grounded in mulch
            if ly < -ry * 0.35:
                ly = -ry * 0.35 + (ly + ry * 0.35) * 0.35
            v.co = g2b((cx + lx, cy + ly, cz + lz))
        mi = self.mat_idx(mat)
        faces = list({f for v in verts for f in v.link_faces})
        for f in faces:
            f.material_index = mi
            f.smooth = False
        self._orient_faces_outward(faces)
        self._auto_box_uv(faces, 1.2)

    def add_grass_tuft(
        self,
        base: Sequence[float],
        n_blades: int,
        height: float,
        spread: float,
        mat: str,
        seed: int = 0,
    ) -> None:
        """Slender radiating Valais ornamental grass blades fanning out from a mulch bed."""
        bx, by, bz = float(base[0]), float(base[1]), float(base[2])
        for i in range(n_blades):
            ang = (2.0 * math.pi * i / n_blades) + (seed * 0.73)
            lean = spread * (0.72 + 0.35 * math.sin(i * 2.3 + seed))
            bh = height * (0.78 + 0.32 * math.cos(i * 1.7 + seed))
            p0 = (bx + math.cos(ang) * 0.04, by, bz + math.sin(ang) * 0.04)
            p1 = (bx + math.cos(ang) * lean * 0.52, by + bh * 0.68, bz + math.sin(ang) * lean * 0.52)
            p2 = (bx + math.cos(ang) * lean, by + bh * 0.86, bz + math.sin(ang) * lean)
            self.add_strut(p0, p1, 0.014, mat, segs=4)
            self.add_strut(p1, p2, 0.008, mat, segs=4)

    def finalize(self) -> tuple[bpy.types.Object, dict]:
        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.collection.objects.link(obj)
        for mname in self.mat_order:
            obj.data.materials.append(self.mats[mname])
        tri_count = sum(max(0, len(p.vertices) - 2) for p in mesh.polygons)
        xs = [v.co.x for v in mesh.vertices]
        ys = [-v.co.y for v in mesh.vertices]  # back to glTF Z
        zs = [v.co.z for v in mesh.vertices]   # back to glTF Y
        stats = {
            "name": self.name,
            "tris": tri_count,
            "verts": len(mesh.vertices),
            "mats": len(self.mat_order),
            "bbox_gltf_m": [
                round(max(xs) - min(xs), 3),
                round(max(zs) - min(zs), 3),
                round(max(ys) - min(ys), 3),
            ],
            "min_y": round(min(zs), 3),
        }
        return obj, stats


# ---------------------------------------------------------------------------
# Reusable Train Bogie & Wheelset Builder
# ---------------------------------------------------------------------------
def add_bogie(sb: SolidBuilder, z_center: float, wheel_r: float = 0.41) -> None:
    """Standard-gauge (1.435m) Swiss low-floor railway bogie with Y=0 railhead contact."""
    gauge_half = 0.72
    wb_half = 1.05
    # Two axles (4 flanged steel wheels)
    for dz in (-wb_half, wb_half):
        az = z_center + dz
        sb.add_cylinder(0.085, 0.085, gauge_half * 2.0 + 0.16, (0.0, wheel_r, az), "dark_steel", segs=10, axis="X")
        for sx in (-1.0, 1.0):
            wx = sx * gauge_half
            sb.add_cylinder(wheel_r, wheel_r, 0.135, (wx, wheel_r, az), "wheel_steel", segs=16, axis="X")
            # Inner flange
            sb.add_cylinder(wheel_r + 0.032, wheel_r + 0.032, 0.032, (wx - sx * 0.068, wheel_r, az), "wheel_steel", segs=16, axis="X")
            # Brake disc hub
            sb.add_cylinder(wheel_r * 0.60, wheel_r * 0.60, 0.055, (wx + sx * 0.095, wheel_r, az), "dark_steel", segs=12, axis="X")
            # Axle box housing
            sb.add_box((0.18, 0.24, 0.26), (sx * 0.96, wheel_r, az), "sbb_anthracite")
            # Secondary air suspension spring cylinder
            sb.add_cylinder(0.14, 0.14, 0.20, (sx * 0.92, wheel_r + 0.24, z_center), "rubber_black", segs=10, axis="Y")
    # Heavy welded side frames & central bolster
    for sx in (-0.98, 0.98):
        sb.add_box((0.15, 0.26, wb_half * 2.0 + 0.55), (sx, wheel_r + 0.12, z_center), "sbb_anthracite")
    sb.add_box((1.98, 0.24, 0.72), (0.0, wheel_r + 0.18, z_center), "sbb_anthracite")


# ---------------------------------------------------------------------------
# Prop 1: SBB CFF FFS FLIRT (RABe 523) Aerodynamic Cab End Car
# Local coords: +Z = cab nose forward, X = width (2.82m), Y = 0 at railhead.
# Length ~18.6m (from z=-9.30 gangway to z=+9.30 nose tip).
# ---------------------------------------------------------------------------
def build_sbb_flirt_end_car(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("sbb_flirt_end_car", mats)
    W = 2.82
    hw = W * 0.5

    # Main passenger bodyshell profile (x-extruded along YZ? No, use solid tiered box + sloped nose!)
    # Lower underframe chassis skirt (-9.15 to +6.95)
    sb.add_box((W - 0.10, 0.42, 16.05), (0.0, 0.66, -1.12), "sbb_anthracite")
    # Side white body panels (-9.15 to +6.65)
    sb.add_box((W, 2.38, 15.80), (0.0, 2.04, -1.25), "sbb_white", bevel=0.05)
    # Recessed lower red pinstripe band along full length
    sb.add_box((W + 0.025, 0.16, 15.82), (0.0, 0.94, -1.25), "sbb_red")
    # Upper dark anthracite window ribbon band (flush panoramic glazing zone)
    sb.add_box((W + 0.02, 1.06, 15.60), (0.0, 2.32, -1.20), "sbb_anthracite")
    # First-class yellow stripe on upper front bay
    sb.add_box((W + 0.03, 0.10, 5.20), (0.0, 3.12, 1.80), "sbb_yellow")
    # Rounded-chamfer roof shell (matte grey + dark cantrail)
    sb.add_box((W - 0.06, 0.34, 16.00), (0.0, 3.40, -1.15), "sbb_roof_grey", bevel=0.10)
    sb.add_box((W - 0.48, 0.24, 15.70), (0.0, 3.64, -1.15), "sbb_roof_grey", bevel=0.08)
    # Roof side aerodynamic skirts concealing HVAC units (tapered seamlessly toward cab)
    for sx in (-1.0, 1.0):
        sb.add_box((0.12, 0.36, 13.80), (sx * (hw - 0.12), 3.66, -1.75), "sbb_white")
        sb.add_box((0.12, 0.24, 1.45), (sx * (hw - 0.14), 3.55, 5.75), "sbb_anthracite", rot_deg=(8, 0, 0))

    # Aerodynamic sloped FLIRT nose cone (+6.55 to +9.35)
    nose_yz = [
        (0.45, 6.50),
        (0.45, 8.75),
        (0.95, 9.25),
        (1.62, 9.18),
        (2.12, 8.48),
        (2.96, 7.62),
        (3.48, 6.85),
        (3.56, 6.50),
    ]
    sb.add_profile_extrude_x(nose_yz, W - 0.08, 0.0, "sbb_white", smooth=False)
    # Red aerodynamic lower nose chin wrap
    chin_yz = [
        (0.45, 6.55),
        (0.45, 8.82),
        (0.96, 9.32),
        (1.52, 9.24),
        (1.58, 8.85),
        (1.12, 8.55),
        (1.06, 6.55),
    ]
    sb.add_profile_extrude_x(chin_yz, W - 0.04, 0.0, "sbb_red", smooth=False)
    # Large sloped dark cab windscreen visor
    wind_yz = [
        (1.60, 9.08),
        (2.10, 8.52),
        (2.92, 7.68),
        (3.04, 7.50),
        (2.85, 7.42),
        (1.56, 8.78),
    ]
    sb.add_profile_extrude_x(wind_yz, W - 0.42, 0.0, "sbb_glass", smooth=False)
    # Cab side driver windows
    for sx in (-1.0, 1.0):
        sb.add_box((0.06, 0.96, 1.48), (sx * (hw - 0.03), 2.34, 6.95), "sbb_glass")
    # Roof nose fairing cap
    sb.add_box((W - 0.42, 0.28, 1.35), (0.0, 3.44, 6.72), "sbb_anthracite", rot_deg=(16, 0, 0))
    # Crisp amber LED destination matrix mounted cleanly flush at top of cab windscreen visor
    sb.add_uv_panel(1.36, 0.24, 0.06, (0.0, 2.94, 7.82), "sbb_dest_tex", "sbb_anthracite", rot_deg=(-46, 0, 0))
    # Subtle windscreen wiper blade
    sb.add_strut((0.20, 1.62, 8.95), (-0.18, 2.38, 8.22), 0.018, "rubber_black", segs=4)
    # Twin LED headlights + Swiss red upper marker light (inset cleanly)
    for sx in (-0.96, 0.96):
        sb.add_box((0.36, 0.14, 0.10), (sx, 1.38, 9.16), "headlight_led")
    sb.add_box((0.24, 0.11, 0.08), (0.0, 3.12, 7.46), "headlight_led")
    # Central Scharfenberg automatic coupler + buffer bumper block
    sb.add_box((0.68, 0.30, 0.60), (0.0, 0.92, 9.28), "sbb_anthracite")
    sb.add_box((0.46, 0.34, 0.34), (0.0, 0.92, 9.60), "dark_steel")
    sb.add_cylinder(0.09, 0.09, 0.55, (0.0, 0.92, 9.00), "dark_steel", segs=8, axis="Z")
    # Swept front snowplow / cowcatcher skirt under nose
    sb.add_box((W - 0.50, 0.30, 0.65), (0.0, 0.38, 8.70), "sbb_anthracite", rot_deg=(24, 0, 0))

    # Panoramic flush side passenger windows (left & right)
    win_zs = [-7.55, -5.85, -4.15, -0.35, 1.35, 3.05, 4.75]
    for sx in (-1.0, 1.0):
        for wz in win_zs:
            sb.add_box((0.04, 0.92, 1.46), (sx * (hw + 0.006), 2.32, wz), "sbb_glass")
        # Twin signature SBB signal-red sliding double plug doors!
        for dz in (-2.25, 5.85):
            sb.add_box((0.055, 2.26, 1.50), (sx * (hw + 0.008), 1.84, dz), "sbb_red")
            # Central rubber door seam
            sb.add_box((0.070, 2.22, 0.04), (sx * (hw + 0.010), 1.84, dz), "rubber_black")
            # Door glass panes
            for lx in (-0.36, 0.36):
                sb.add_box((0.075, 0.98, 0.54), (sx * (hw + 0.012), 2.18, dz + lx), "sbb_glass")
            # Low-floor yellow threshold visibility bar
            sb.add_box((0.075, 0.08, 1.44), (sx * (hw + 0.012), 0.72, dz), "sbb_yellow")
        # SBB CFF FFS side livery emblem panel centered cleanly under windows
        sb.add_uv_panel(
            2.30, 0.42, 0.04,
            (sx * (hw + 0.015), 1.42, 1.35),
            "sbb_logo_tex", "sbb_white",
            rot_deg=(0, 90 if sx > 0 else -90, 0),
        )

    # Rear pleated black rubber Jacobs inter-car gangway bellows (-9.15 to -9.48)
    for gi in range(3):
        gz = -9.18 - gi * 0.13
        gw = 2.12 if gi % 2 == 0 else 2.00
        gh = 2.58 if gi % 2 == 0 else 2.48
        sb.add_box((gw, gh, 0.11), (0.0, 2.05, gz), "rubber_black")

    # Underframe HVAC / battery equipment boxes
    for bz in (-4.4, -0.2, 2.2):
        sb.add_box((2.10, 0.42, 1.75), (0.0, 0.52, bz), "sbb_anthracite")

    # Twin bogies (front powered bogie + rear Jacobs bogie position)
    add_bogie(sb, 5.45)
    add_bogie(sb, -6.10)

    # Roof HVAC pods + ceramic HV busbar insulators
    sb.add_box((1.92, 0.36, 3.10), (0.0, 3.90, 2.40), "sbb_roof_grey", bevel=0.05)
    sb.add_box((1.84, 0.34, 2.75), (0.0, 3.88, -5.85), "sbb_roof_grey", bevel=0.05)
    for iz in (-3.6, -2.1, -0.6):
        sb.add_cylinder(0.09, 0.07, 0.24, (0.55, 3.86, iz), "ceramic_brown", segs=10, axis="Y")
    # Roof-mounted 15kV AC single-arm pantograph (raised to contact wire height ~5.25m!)
    pbase_z = -2.20
    sb.add_box((1.55, 0.16, 1.70), (0.0, 3.82, pbase_z), "sbb_anthracite")
    for ix, iz in [(-0.56, -0.62), (0.56, -0.62), (-0.56, 0.62), (0.56, 0.62)]:
        sb.add_cylinder(0.085, 0.065, 0.24, (ix, 3.96, pbase_z + iz), "ceramic_brown", segs=10, axis="Y")
    # Lower arm tilted aft
    sb.add_strut((-0.34, 4.08, pbase_z + 0.15), (-0.34, 4.68, pbase_z - 1.15), 0.036, "sbb_red", segs=6)
    sb.add_strut(( 0.34, 4.08, pbase_z + 0.15), ( 0.34, 4.68, pbase_z - 1.15), 0.036, "sbb_red", segs=6)
    sb.add_strut((-0.34, 4.68, pbase_z - 1.15), ( 0.34, 4.68, pbase_z - 1.15), 0.032, "galv_steel", segs=6)
    # Upper arm reaching forward to collector pan head at Y=5.25m
    sb.add_strut((-0.26, 4.68, pbase_z - 1.15), (-0.26, 5.20, pbase_z + 0.05), 0.028, "galv_steel", segs=6)
    sb.add_strut(( 0.26, 4.68, pbase_z - 1.15), ( 0.26, 5.20, pbase_z + 0.05), 0.028, "galv_steel", segs=6)
    # Carbon collector bow pan head (1.45m wide Swiss narrow profile!)
    sb.add_box((1.45, 0.055, 0.14), (0.0, 5.24, pbase_z + 0.05), "dark_steel")
    sb.add_strut((-0.72, 5.24, pbase_z + 0.05), (-0.94, 5.10, pbase_z + 0.05), 0.022, "galv_steel", segs=6)
    sb.add_strut(( 0.72, 5.24, pbase_z + 0.05), ( 0.94, 5.10, pbase_z + 0.05), 0.022, "galv_steel", segs=6)

    return sb.finalize()


# ---------------------------------------------------------------------------
# Prop 2: SBB CFF FFS FLIRT Intermediate Low-Floor Passenger Coach
# Local coords: length 17.8m (z in [-8.9, +8.9] + bellows), width 2.82m, Y=0 railhead.
# ---------------------------------------------------------------------------
def build_sbb_flirt_mid_car(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("sbb_flirt_mid_car", mats)
    W = 2.82
    hw = W * 0.5
    L = 17.40

    sb.add_box((W - 0.10, 0.42, L), (0.0, 0.66, 0.0), "sbb_anthracite")
    sb.add_box((W, 2.38, L), (0.0, 2.04, 0.0), "sbb_white", bevel=0.05)
    sb.add_box((W + 0.025, 0.16, L + 0.02), (0.0, 0.94, 0.0), "sbb_red")
    sb.add_box((W + 0.02, 1.06, L - 0.10), (0.0, 2.32, 0.0), "sbb_anthracite")
    sb.add_box((W - 0.06, 0.34, L + 0.10), (0.0, 3.40, 0.0), "sbb_roof_grey", bevel=0.10)
    sb.add_box((W - 0.48, 0.24, L - 0.20), (0.0, 3.64, 0.0), "sbb_roof_grey", bevel=0.08)
    for sx in (-1.0, 1.0):
        sb.add_box((0.12, 0.34, L - 1.60), (sx * (hw - 0.12), 3.66, 0.0), "sbb_white")

    # Panoramic windows + twin double red plug doors
    win_zs = [-7.10, -5.40, -1.65, 0.00, 1.65, 5.40, 7.10]
    for sx in (-1.0, 1.0):
        for wz in win_zs:
            sb.add_box((0.04, 0.92, 1.44), (sx * (hw + 0.006), 2.32, wz), "sbb_glass")
        for dz in (-3.55, 3.55):
            sb.add_box((0.055, 2.26, 1.50), (sx * (hw + 0.008), 1.84, dz), "sbb_red")
            sb.add_box((0.070, 2.22, 0.04), (sx * (hw + 0.010), 1.84, dz), "rubber_black")
            for lx in (-0.36, 0.36):
                sb.add_box((0.075, 0.98, 0.54), (sx * (hw + 0.012), 2.18, dz + lx), "sbb_glass")
            sb.add_box((0.075, 0.08, 1.44), (sx * (hw + 0.012), 0.72, dz), "sbb_yellow")
        sb.add_uv_panel(
            2.30, 0.42, 0.04,
            (sx * (hw + 0.015), 1.42, 0.0),
            "sbb_logo_tex", "sbb_white",
            rot_deg=(0, 90 if sx > 0 else -90, 0),
        )

    # Jacobs pleated rubber bellows at BOTH ends
    for end_s in (-1.0, 1.0):
        for gi in range(3):
            gz = end_s * (L * 0.5 + 0.05 + gi * 0.13)
            gw = 2.12 if gi % 2 == 0 else 2.00
            gh = 2.58 if gi % 2 == 0 else 2.48
            sb.add_box((gw, gh, 0.11), (0.0, 2.05, gz), "rubber_black")

    # Underframe boxes + twin bogies
    sb.add_box((2.10, 0.42, 2.20), (0.0, 0.52, -1.80), "sbb_anthracite")
    sb.add_box((2.10, 0.42, 2.20), (0.0, 0.52,  1.80), "sbb_anthracite")
    add_bogie(sb, -6.45)
    add_bogie(sb,  6.45)

    # Roof HVAC pods + HV busbar cable along top center
    sb.add_box((1.92, 0.36, 3.20), (0.0, 3.90, -3.50), "sbb_roof_grey", bevel=0.05)
    sb.add_box((1.92, 0.36, 3.20), (0.0, 3.90,  3.50), "sbb_roof_grey", bevel=0.05)
    sb.add_cylinder(0.032, 0.032, L, (0.55, 3.88, 0.0), "copper_wire", segs=6, axis="Z")
    for iz in (-6.5, -1.2, 1.2, 6.5):
        sb.add_cylinder(0.075, 0.06, 0.18, (0.55, 3.78, iz), "ceramic_brown", segs=8, axis="Y")

    return sb.finalize()


# ---------------------------------------------------------------------------
# Prop 3: Swiss SBB Hot-Dip Galvanized Steel 4-Track Catenary Portal Gantry
# Local coords: span along X (masts at x = +-9.15m, clear span 17.6m!), Y=0 at plinth base.
# Contact wire steady-arms align directly over 4 tracks at x = [-6.65, -2.20, +2.20, +6.65], Y = 5.26m!
# ---------------------------------------------------------------------------
def build_sbb_catenary_portal_gantry(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("sbb_catenary_portal_gantry", mats)
    mast_x = 9.15
    h_top = 7.75
    truss_y0 = 6.38
    truss_y1 = 7.22

    for sx in (-1.0, 1.0):
        mx = sx * mast_x
        # Concrete foundation plinth with slight slope skirt (-0.28m)
        sb.add_box((0.92, 0.72, 1.05), (mx, 0.08, 0.0), "granite_tex", bevel=0.04)
        # Galvanized steel anchor base plate + 4 corner gussets
        sb.add_box((0.68, 0.06, 0.80), (mx, 0.47, 0.0), "galv_steel")
        # Twin vertical welded H-beam / lattice mast legs
        for dz in (-0.24, 0.24):
            sb.add_box((0.20, h_top - 0.45, 0.12), (mx, 0.48 + (h_top - 0.45) * 0.5, dz), "galv_steel")
        # Mast diagonal X-lacing struts
        n_bays = 7
        bay_h = (truss_y1 - 0.55) / n_bays
        for b in range(n_bays):
            y0 = 0.55 + b * bay_h
            y1 = y0 + bay_h
            sb.add_strut((mx, y0, -0.24), (mx, y0, 0.24), 0.028, "galv_steel", segs=6)
            if b % 2 == 0:
                sb.add_strut((mx, y0, -0.24), (mx, y1, 0.24), 0.025, "galv_steel", segs=6)
            else:
                sb.add_strut((mx, y0, 0.24), (mx, y1, -0.24), 0.025, "galv_steel", segs=6)
        # Safety orange high-voltage warning band + lightning plaque facing yard
        sb.add_box((0.26, 0.42, 0.58), (mx, 2.55, 0.0), "safety_orange")
        # Mast top rain cap
        sb.add_box((0.40, 0.08, 0.72), (mx, h_top + 0.02, 0.0), "galv_steel")

    # Horizontal lattice truss beam spanning both masts (18.3m!)
    span_len = mast_x * 2.0 + 0.45
    for cy in (truss_y0, truss_y1):
        for dz in (-0.24, 0.24):
            sb.add_box((span_len, 0.14, 0.11), (0.0, cy, dz), "galv_steel")
    # Truss vertical posts & Warren diagonals across full span
    n_tbays = 16
    dx = (mast_x * 2.0) / n_tbays
    for i in range(n_tbays + 1):
        bx = -mast_x + i * dx
        for dz in (-0.24, 0.24):
            sb.add_strut((bx, truss_y0, dz), (bx, truss_y1, dz), 0.028, "galv_steel", segs=6)
        sb.add_strut((bx, truss_y0, -0.24), (bx, truss_y0, 0.24), 0.024, "galv_steel", segs=6)
        sb.add_strut((bx, truss_y1, -0.24), (bx, truss_y1, 0.24), 0.024, "galv_steel", segs=6)
        if i < n_tbays:
            bx_n = bx + dx
            if i % 2 == 0:
                sb.add_strut((bx, truss_y0, -0.24), (bx_n, truss_y1, -0.24), 0.026, "galv_steel", segs=6)
                sb.add_strut((bx, truss_y0,  0.24), (bx_n, truss_y1,  0.24), 0.026, "galv_steel", segs=6)
            else:
                sb.add_strut((bx, truss_y1, -0.24), (bx_n, truss_y0, -0.24), 0.026, "galv_steel", segs=6)
                sb.add_strut((bx, truss_y1,  0.24), (bx_n, truss_y0,  0.24), 0.026, "galv_steel", segs=6)

    # Diagonal knee gusset braces connecting masts to crossbeam
    for sx in (-1.0, 1.0):
        sb.add_strut((sx * mast_x, truss_y0 - 1.45, 0.0), (sx * (mast_x - 1.65), truss_y0, 0.0), 0.045, "galv_steel", segs=6)

    # 4 Track overhead catenary registration drops with ceramic HV insulators + copper contact arms
    track_xs = [-6.65, -2.20, 2.20, 6.65]
    for tx in track_xs:
        # Vertical galvanized drop hanger
        sb.add_strut((tx, truss_y0, 0.0), (tx, 5.42, 0.0), 0.032, "galv_steel", segs=6)
        # Upper messenger wire ribbed ceramic HV insulator
        sb.add_cylinder(0.075, 0.075, 0.42, (tx, 6.12, 0.0), "ceramic_brown", segs=10, axis="Y")
        for ry in (5.98, 6.12, 6.26):
            sb.add_cylinder(0.11, 0.11, 0.045, (tx, ry, 0.0), "ceramic_brown", segs=10, axis="Y")
        # Cantilever steady arm reaching cleanly to contact wire center at Y=5.26m
        sb.add_strut((tx - 0.55, 5.72, 0.0), (tx, 5.26, 0.0), 0.022, "galv_steel", segs=6)
        sb.add_cylinder(0.055, 0.055, 0.28, (tx - 0.36, 5.56, 0.0), "ceramic_brown", segs=8, axis="X", rot_deg=(0, 0, -40))
        # Short longitudinal copper contact wire & messenger wire stub cue (4m span)
        sb.add_cylinder(0.018, 0.018, 4.00, (tx, 5.26, 0.0), "copper_wire", segs=6, axis="Z")
        sb.add_cylinder(0.015, 0.015, 4.00, (tx, 6.08, 0.0), "copper_wire", segs=6, axis="Z")
        sb.add_strut((tx, 5.26, -1.6), (tx, 6.08, -1.6), 0.009, "copper_wire", segs=4)
        sb.add_strut((tx, 5.26,  1.6), (tx, 6.08,  1.6), 0.009, "copper_wire", segs=4)

    return sb.finalize()


# ---------------------------------------------------------------------------
# Prop 4: Place du Midi Modern Swiss Timber-and-Glass Cafe Pergola / Kiosk
# Local coords: +Z = serving counter & striped awning front, width 5.6m, depth 3.6m.
# ---------------------------------------------------------------------------
def build_midi_cafe_kiosk_pergola(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("midi_cafe_kiosk_pergola", mats)
    # Chamfered Valais granite plinth base with -0.08m skirt for slope immunity
    sb.add_box((5.60, 0.24, 3.60), (0.0, 0.04, 0.0), "granite_tex", bevel=0.03)
    # Rear warm oiled Swiss larch vertical slatted kiosk cabin (3.6m wide x 2.0m deep)
    sb.add_box((3.65, 2.52, 1.98), (-0.75, 1.42, -0.58), "larch_tex", bevel=0.02, uv_scale=0.55)
    # Dark charcoal steel architectural framing portal (6 vertical H-posts)
    for px in (-2.60, -0.75, 1.12, 2.60):
        sb.add_box((0.12, 2.86, 0.12), (px, 1.59, -1.56), "dark_steel")
    for px in (-2.60, 1.12, 2.60):
        sb.add_box((0.12, 2.86, 0.12), (px, 1.59,  1.48), "dark_steel")
    # Perimeter roof fascia steel beam ring
    sb.add_box((5.58, 0.26, 0.14), (0.0, 3.04,  1.48), "dark_steel")
    sb.add_box((5.58, 0.26, 0.14), (0.0, 3.04, -1.56), "dark_steel")
    sb.add_box((0.14, 0.26, 3.18), (-2.66, 3.04, -0.04), "dark_steel")
    sb.add_box((0.14, 0.26, 3.18), ( 2.66, 3.04, -0.04), "dark_steel")
    # Solid waterproof roof deck over cabin + slatted larch pergola rafters over terrace bay
    sb.add_box((3.82, 0.12, 2.30), (-0.78, 3.02, -0.46), "dark_steel")
    for rx in np.linspace(-2.45, 2.45, 13):
        sb.add_box((0.065, 0.16, 3.10), (float(rx), 2.94, -0.04), "larch_slat")
    # Subtle warm interior recessed soffit glow strip above serving counter
    sb.add_box((3.30, 0.04, 0.18), (-0.75, 2.74, 0.36), "warm_soffit")

    # Crisp illuminated fascia signboard on front steel beam: "PRESSE - CAFE - MIDI"
    sb.add_uv_panel(3.40, 0.56, 0.07, (-0.72, 3.30, 1.52), "kiosk_sign_tex", "dark_steel")

    # Frameless 3-pane glass corner showcase & serving window on front of cabin (+Z)
    sb.add_box((3.16, 1.05, 0.05), (-0.75, 1.78, 0.42), "sbb_glass")
    for mx in (-1.82, -0.75, 0.32):
        sb.add_box((0.045, 1.08, 0.075), (mx, 1.78, 0.43), "dark_steel")
    # Warm backlit cafe counter shelving glow strip inside window
    sb.add_box((2.96, 0.09, 0.06), (-0.75, 2.18, 0.39), "warm_soffit")
    # Warm timber serving counter ledge + stainless steel pass-through tray
    sb.add_box((3.45, 0.88, 0.36), (-0.75, 0.60, 0.56), "larch_slat", bevel=0.02)
    sb.add_box((3.56, 0.06, 0.48), (-0.75, 1.06, 0.60), "brushed_steel", bevel=0.01)
    # Recessed newspaper / magazine display racks flanking front lower cabin (with colorful magazine rows)
    for nx in (-2.05, 0.55):
        sb.add_box((0.72, 0.72, 0.16), (nx, 0.52, 0.78), "dark_steel", rot_deg=(-12, 0, 0))
        sb.add_box((0.64, 0.52, 0.04), (nx, 0.56, 0.86), "coffee_cream", rot_deg=(-12, 0, 0))
        # Printed magazine / headline cover cards
        for ox, cm in [(-0.18, "news_accent"), (0.02, "cobalt_blue"), (0.20, "post_yellow")]:
            sb.add_box((0.15, 0.21, 0.05), (nx + ox, 0.66, 0.88), cm, rot_deg=(-12, 0, 0))
        for ox, cm in [(-0.16, "dark_steel"), (0.04, "news_accent"), (0.21, "cobalt_blue")]:
            sb.add_box((0.15, 0.19, 0.05), (nx + ox, 0.44, 0.92), cm, rot_deg=(-12, 0, 0))
    # Espresso counter cups accent on stainless shelf
    for cx in (-1.20, -1.04, -0.88):
        sb.add_cylinder(0.045, 0.052, 0.11, (cx, 1.15, 0.58), "coffee_cream", segs=10, axis="Y")

    # Taut cream-and-Valais-burgundy striped retractable front canvas awning
    sb.add_uv_panel(5.30, 1.28, 0.055, (0.0, 2.66, 1.98), "awning_tex", "dark_steel", rot_deg=(-68, 0, 0))
    sb.add_box((5.32, 0.07, 0.06), (0.0, 2.40, 2.58), "dark_steel")  # front roller tube
    for sx in (-2.55, 2.55):
        sb.add_strut((sx, 2.86, 1.50), (sx, 2.40, 2.56), 0.022, "dark_steel", segs=6)

    # Side café standing terrace bay (+X side) with round bistro table & organic planter box
    sb.add_cylinder(0.36, 0.36, 0.04, (1.88, 1.06, 0.32), "larch_slat", segs=16, axis="Y")
    sb.add_cylinder(0.04, 0.04, 0.96, (1.88, 0.56, 0.32), "dark_steel", segs=10, axis="Y")
    sb.add_cylinder(0.24, 0.24, 0.04, (1.88, 0.18, 0.32), "dark_steel", segs=14, axis="Y")
    # Small chalkboard menu A-frame sign standing near front-right corner (with crisp chalk menu bars)
    sb.add_box((0.58, 0.86, 0.05), (2.15, 0.56, 1.25), "larch_slat", rot_deg=(-12, -16, 0))
    sb.add_box((0.48, 0.68, 0.06), (2.15, 0.58, 1.25), "chalk_dark", rot_deg=(-12, -16, 0))
    for ly, lw in [(0.74, 0.30), (0.64, 0.24), (0.55, 0.28), (0.46, 0.18)]:
        sb.add_box((lw, 0.025, 0.068), (2.15, ly, 1.26 - (ly - 0.58) * 0.21), "coffee_cream", rot_deg=(-12, -16, 0))
    sb.add_box((0.58, 0.86, 0.05), (2.11, 0.56, 1.07), "larch_slat", rot_deg=(12, -16, 0))
    # Rear terrace planter box accent (organic jittered icosphere shrubs)
    sb.add_box((1.20, 0.52, 0.54), (1.86, 0.42, -1.16), "granite_tex", bevel=0.02)
    sb.add_box((1.06, 0.08, 0.40), (1.86, 0.66, -1.16), "soil_dark")
    sb.add_shrub_cluster((1.56, 0.86, -1.14), 0.24, 0.24, 0.22, "foliage_sun", seed=11)
    sb.add_shrub_cluster((1.88, 0.90, -1.18), 0.28, 0.28, 0.25, "foliage_mid", seed=12)
    sb.add_shrub_cluster((2.20, 0.84, -1.14), 0.22, 0.22, 0.20, "foliage_sage", seed=13)

    return sb.finalize()


# ---------------------------------------------------------------------------
# Prop 5: Avenue de la Gare Modern Swiss CarPostal / Bus Sedunois Hub Totem
# Local coords: +Z = passenger display face, width 0.96m, height 3.55m.
# ---------------------------------------------------------------------------
def build_gare_bus_hub_totem(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("gare_bus_hub_totem", mats)
    # Granite footing pad w/ -0.06m skirt + stainless collar
    sb.add_box((1.16, 0.16, 0.58), (0.0, 0.02, 0.0), "granite_tex", bevel=0.02)
    sb.add_box((0.96, 0.06, 0.38), (0.0, 0.13, 0.0), "brushed_steel")
    # Extruded anthracite aluminum structural body frame
    sb.add_box((0.88, 3.24, 0.24), (0.0, 1.78, 0.0), "dark_steel", bevel=0.02)
    # Curved rounded vertical side cheek tubes in brushed aluminum
    for sx in (-1.0, 1.0):
        sb.add_cylinder(0.125, 0.125, 3.26, (sx * 0.44, 1.79, 0.0), "brushed_steel", segs=12, axis="Y")
        # Subtle warm vertical edge accent strip
        sb.add_box((0.025, 2.75, 0.04), (sx * 0.49, 1.85, 0.0), "warm_soffit")
    # Signature PostAuto Swiss Yellow top crown cap & cobalt accent collar
    sb.add_box((1.00, 0.16, 0.32), (0.0, 3.46, 0.0), "post_yellow", bevel=0.02)
    sb.add_box((0.96, 0.05, 0.30), (0.0, 3.36, 0.0), "cobalt_blue")
    # Illuminated CarPostal / Bus Sedunois front & rear printed panels (f_back auto-flips U in add_uv_panel)
    sb.add_uv_panel(0.84, 3.04, 0.04, (0.0, 1.78,  0.125), "bus_totem_tex", "dark_steel")
    sb.add_uv_panel(0.84, 3.04, 0.04, (0.0, 1.78, -0.125), "bus_totem_tex", "dark_steel")
    # Thin metallic perimeter bezel framing the illuminated timetable vitrine (never blocks printed face!)
    for sgn in (-1.0, 1.0):
        fz = sgn * 0.148
        sb.add_box((0.78, 0.028, 0.022), (0.0, 1.31, fz), "brushed_steel")
        sb.add_box((0.78, 0.028, 0.022), (0.0, 0.48, fz), "brushed_steel")
        sb.add_box((0.028, 0.86, 0.022), (-0.376, 0.895, fz), "brushed_steel")
        sb.add_box((0.028, 0.86, 0.022), ( 0.376, 0.895, fz), "brushed_steel")

    return sb.finalize()


# ---------------------------------------------------------------------------
# Prop 6: AcclimataSion Civic Granite Planter Bench w/ Larch Slats & Alpine Flora
# Local coords: length 3.60m (X), width 1.44m (Z), planter top 0.94m, seat 0.47m.
# ---------------------------------------------------------------------------
def build_midi_civic_planter_bench(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("midi_civic_planter_bench", mats)
    # Recessed dark shadow-gap skirt base (-0.06m to +0.08m)
    sb.add_box((3.42, 0.14, 1.18), (0.0, 0.01, 0.0), "dark_steel")
    # Main chamfered architectural concrete/Valais granite planter trough
    sb.add_box((3.60, 0.72, 1.32), (0.0, 0.44, 0.0), "granite_tex", bevel=0.04, uv_scale=0.55)
    # Honed light coping rim around planter opening
    sb.add_box((3.66, 0.08, 1.38), (0.0, 0.82, 0.0), "granite_tex", bevel=0.015, uv_scale=0.55)
    # Recessed dark soil mulch bed
    sb.add_box((3.24, 0.09, 0.98), (0.0, 0.84, 0.0), "soil_dark")

    # Warm Swiss larch slatted cantilevered bench seats on BOTH long faces (+Z and -Z)
    for sz in (-1.0, 1.0):
        # 3 matte anthracite steel cantilever brackets
        for bx in (-1.28, 0.0, 1.28):
            sb.add_box((0.06, 0.09, 0.42), (bx, 0.40, sz * 0.82), "dark_steel")
            sb.add_strut((bx, 0.18, sz * 0.65), (bx, 0.40, sz * 0.96), 0.025, "dark_steel", segs=6)
        # 4 solid oiled larch timber slats per seat (no zebra texture gaps!)
        for si in range(4):
            lz = sz * (0.72 + si * 0.098)
            sb.add_box((3.20, 0.055, 0.078), (0.0, 0.46, lz), "larch_slat", bevel=0.008)
        # Twin brushed dark-steel armrests dividing seating bays
        for ax in (-1.52, 0.0, 1.52):
            sb.add_box((0.045, 0.18, 0.34), (ax, 0.56, sz * 0.84), "dark_steel", bevel=0.008)

    # Organic multi-layered Valais alpine boxwood / juniper shrubs & feathery fountain grasses
    shrubs = [
        (-1.26,  0.08, 0.30, 0.25, 0.28, "foliage_mid",  21),
        (-0.88, -0.14, 0.32, 0.28, 0.30, "foliage_sage", 22),
        (-0.46,  0.16, 0.28, 0.22, 0.28, "foliage_sun",  23),
        ( 0.48,  0.14, 0.30, 0.26, 0.28, "foliage_sage", 24),
        ( 0.90, -0.12, 0.34, 0.30, 0.30, "foliage_mid",  25),
        ( 1.28,  0.08, 0.28, 0.24, 0.26, "foliage_sun",  26),
    ]
    for cx, cz, rx, ry, rz, mat, sd in shrubs:
        sb.add_shrub_cluster((cx, 0.98, cz), rx, ry, rz, mat, seed=sd, subdivisions=2)
    # Feathery Valais ornamental grass tufts tucked between shrubs
    sb.add_grass_tuft((-1.08, 0.86, -0.22), 7, 0.52, 0.26, "foliage_sun", seed=1)
    sb.add_grass_tuft((-0.24, 0.86, -0.20), 8, 0.58, 0.28, "foliage_sage", seed=2)
    sb.add_grass_tuft(( 0.28, 0.86,  0.22), 7, 0.50, 0.25, "foliage_sun", seed=3)
    sb.add_grass_tuft(( 1.08, 0.86, -0.22), 7, 0.54, 0.26, "foliage_mid", seed=4)

    # Center multi-stem alpine birch with airy layered organic foliage crown
    sb.add_strut((0.00, 0.84,  0.00), (-0.18, 1.88,  0.10), 0.036, "birch_bark", segs=6)
    sb.add_strut((0.00, 0.84,  0.00), ( 0.16, 2.02, -0.08), 0.034, "birch_bark", segs=6)
    sb.add_strut((-0.08, 1.38, 0.04), ( 0.02, 2.28,  0.12), 0.024, "birch_bark", segs=6)
    sb.add_shrub_cluster((-0.24, 1.98,  0.12), 0.42, 0.30, 0.38, "foliage_sun",  seed=31, subdivisions=2)
    sb.add_shrub_cluster(( 0.22, 2.12, -0.10), 0.44, 0.32, 0.40, "foliage_mid",  seed=32, subdivisions=2)
    sb.add_shrub_cluster(( 0.00, 2.34,  0.06), 0.38, 0.28, 0.36, "foliage_sage", seed=33, subdivisions=2)

    return sb.finalize()


# ---------------------------------------------------------------------------
# Prop 7: Modern Granite Bicycle Rack Shelter + Swiss 3-Stream Recycling Station
# Local coords: width 4.80m (X), depth 2.35m (Z), +Z = bike entry & bin slots.
# ---------------------------------------------------------------------------
def build_civic_bike_shelter_station(mats: dict[str, bpy.types.Material]) -> tuple[bpy.types.Object, dict]:
    sb = SolidBuilder("civic_bike_shelter_station", mats)
    # Chamfered Valais granite foundation slab w/ -0.07m skirt
    sb.add_box((4.86, 0.18, 2.32), (0.0, 0.02, 0.0), "granite_tex", bevel=0.03, uv_scale=0.55)

    # Shelter structure covering X in [-2.32, +0.92] (3.24m wide bike bay)
    bay_cx = -0.70
    bay_w = 3.24
    # 3 rear structural dark-steel columns + cantilevered sloped canopy rafters
    for px in (-2.20, -0.70, 0.80):
        sb.add_box((0.12, 2.38, 0.14), (px, 1.28, -0.96), "dark_steel")
        sb.add_box((0.10, 0.14, 2.18), (px, 2.40, 0.04), "dark_steel", rot_deg=(7, 0, 0))
        sb.add_strut((px, 1.72, -0.92), (px, 2.30, -0.18), 0.032, "dark_steel", segs=6)
    # Horizontal roof steel edge beams + rear windscreen glass frame
    sb.add_box((bay_w + 0.16, 0.11, 0.10), (bay_cx, 2.52, -0.96), "dark_steel")
    sb.add_box((bay_w + 0.16, 0.11, 0.10), (bay_cx, 2.26,  1.06), "dark_steel")
    # Sloped translucent laminated glass canopy + warm larch soffit battens
    sb.add_box((bay_w + 0.10, 0.035, 2.12), (bay_cx, 2.41, 0.05), "canopy_glass", rot_deg=(7, 0, 0))
    for rx in np.linspace(-2.05, 0.65, 9):
        sb.add_box((0.045, 0.06, 1.98), (float(rx), 2.35, 0.04), "larch_slat", rot_deg=(7, 0, 0))
    # Rear laminated windscreen glazing panel + stainless horizontal rail
    sb.add_box((bay_w - 0.18, 1.65, 0.035), (bay_cx, 1.18, -0.96), "canopy_glass")
    sb.add_cylinder(0.025, 0.025, bay_w - 0.12, (bay_cx, 1.05, -0.89), "brushed_steel", segs=8, axis="X")

    # 4 Brushed stainless steel inverted-U bicycle hoops bolted to granite pad
    for hx in (-1.92, -1.12, -0.32, 0.48):
        # Twin vertical legs + top crossbar + crossbar brace
        for hz in (-0.42, 0.42):
            sb.add_cylinder(0.030, 0.030, 0.80, (hx, 0.51, hz), "brushed_steel", segs=10, axis="Y")
            sb.add_cylinder(0.070, 0.070, 0.022, (hx, 0.12, hz), "dark_steel", segs=10, axis="Y")
        sb.add_cylinder(0.030, 0.030, 0.88, (hx, 0.91, 0.0), "brushed_steel", segs=10, axis="Z")
        sb.add_cylinder(0.020, 0.020, 0.84, (hx, 0.42, 0.0), "brushed_steel", segs=8, axis="Z")

    # Integrated Swiss Brushed-Steel 3-Stream Recycling Station (X in [+1.18, +2.36])
    rx = 1.76
    sb.add_box((1.22, 1.08, 0.56), (rx, 0.65, -0.04), "brushed_steel", bevel=0.025)
    # Recessed dark base kickplate
    sb.add_box((1.16, 0.10, 0.50), (rx, 0.16, -0.04), "dark_steel")
    # Sloped dark-steel hooded rain cap
    sb.add_box((1.28, 0.08, 0.66), (rx, 1.22, -0.02), "dark_steel", rot_deg=(6, 0, 0), bevel=0.015)
    # Crisp color-coded PET / ALU / PAPIER fascia strip on front (+Z)
    sb.add_uv_panel(1.16, 0.24, 0.03, (rx, 1.02, 0.25), "recycling_tex", "dark_steel")
    # 3 recessed deposit slot openings (color-trimmed)
    for ox, col_m in [(-0.38, "cobalt_blue"), (0.0, "post_yellow"), (0.38, "dark_steel")]:
        sb.add_box((0.28, 0.18, 0.05), (rx + ox, 0.78, 0.245), col_m)
        sb.add_box((0.20, 0.11, 0.06), (rx + ox, 0.78, 0.252), "rubber_black")

    return sb.finalize()


# ---------------------------------------------------------------------------
# GLB Exporter + Strict Header / Extension / Budget Verifier
# ---------------------------------------------------------------------------
def export_glb_verified(obj: bpy.types.Object, out_path: pathlib.Path) -> dict:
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
    )
    raw = out_path.read_bytes()
    magic, ver, length = struct.unpack_from("<III", raw, 0)
    assert magic == 0x46546C67 and ver == 2, f"Invalid GLB header on {out_path}"
    jlen, jtype = struct.unpack_from("<II", raw, 12)
    assert jtype == 0x4E4F534A, f"Missing JSON chunk on {out_path}"
    doc = json.loads(raw[20:20 + jlen].decode("utf-8"))
    exts = set(doc.get("extensionsRequired", [])) | set(doc.get("extensionsUsed", []))
    forbidden = exts & {"KHR_draco_mesh_compression", "EXT_meshopt_compression", "KHR_texture_basisu"}
    assert not forbidden, f"Forbidden glTF compression extension(s) in {out_path.name}: {forbidden}"
    for mat in doc.get("materials", []):
        assert not mat.get("doubleSided", False), f"Material {mat.get('name')} has doubleSided=true in {out_path.name}"
    return {
        "file": out_path.name,
        "bytes": len(raw),
        "images": len(doc.get("images", [])),
        "materials": len(doc.get("materials", [])),
    }


# ---------------------------------------------------------------------------
# RSTR / RCGA / RDPR / Existing-Placements Samplers
# ---------------------------------------------------------------------------
TILE_SIZE = 192.0
ARENA_HALF = 1536.0
SURF_OLD_TOWN = 1
SURF_SIDEWALK = 2
SURF_CURB = 3
SURF_PLAZA = 4
SURF_RAIL_BALLAST = 5
SURF_STEEL_RAIL = 6
FEAT_OUTER_SKIRT = 1 << 6
CARRIAGEWAY_FEAT_MASK = (1 << 0) | (1 << 1) | (1 << 2) | (1 << 4) | (1 << 7)


class RstrSampler:
    def __init__(self, path: pathlib.Path) -> None:
        self.raw = path.read_bytes()
        self.entries = [struct.unpack_from("<IIIIIII", self.raw, 40 + i * 28) for i in range(256)]
        self._cache: dict[tuple[int, int], list] = {}

    def _load(self, tx: int, tz: int) -> list:
        k = (tx, tz)
        if k in self._cache:
            return self._cache[k]
        if not (0 <= tx < 16 and 0 <= tz < 16):
            self._cache[k] = []
            return []
        off, clen, ulen, rv, ri, cv, ci = self.entries[tz * 16 + tx]
        if ri < 3:
            self._cache[k] = []
            return []
        p = zlib.decompress(self.raw[off:off + clen])
        ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", p, 0)
        verts = []
        for i in range(rv):
            qx, qy, qz, nx, ny, qu, qv, surf, feat, ao, hwdm = struct.unpack_from("<hhhbbhhBBBB", p, 24 + i * 16)
            verts.append((ox + qx * sx, oy + qy * sy, oz + qz * sz, surf, feat))
        idxs = struct.unpack_from(f"<{ri}H", p, 24 + rv * 16)
        tris = []
        for i in range(0, ri, 3):
            v0, v1, v2 = verts[idxs[i]], verts[idxs[i + 1]], verts[idxs[i + 2]]
            if (v0[4] & FEAT_OUTER_SKIRT) or v0[3] == SURF_CURB:
                continue
            tris.append((
                min(v0[0], v1[0], v2[0]), max(v0[0], v1[0], v2[0]),
                min(v0[2], v1[2], v2[2]), max(v0[2], v1[2], v2[2]),
                v0, v1, v2,
            ))
        self._cache[k] = tris
        return tris

    def sample(self, x: float, z: float):
        tx = int(math.floor((x + ARENA_HALF) / TILE_SIZE))
        tz = int(math.floor((z + ARENA_HALF) / TILE_SIZE))
        best = None
        for mnx, mxx, mnz, mxz, v0, v1, v2 in self._load(tx, tz):
            if x < mnx - 0.02 or x > mxx + 0.02 or z < mnz - 0.02 or z > mxz + 0.02:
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


class RcgaSampler:
    def __init__(self, tiles_dir: pathlib.Path) -> None:
        self.tiles_dir = tiles_dir
        self._cache: dict[tuple[int, int], list] = {}

    def _load(self, tx: int, tz: int) -> list:
        k = (tx, tz)
        if k in self._cache:
            return self._cache[k]
        fp = self.tiles_dir / f"city_{tx}_{tz}.rcga"
        if not fp.exists():
            self._cache[k] = []
            return []
        raw = fp.read_bytes()
        _, _, _, _, bcnt, _ = struct.unpack_from("<4sIIIII", raw, 0)
        p = zlib.decompress(raw[24:])
        off = 0
        bldgs = []
        total_slices = 0
        for _ in range(bcnt):
            bid, zcnt, lslot = struct.unpack_from("<HBB", p, off)
            ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", p, off + 4)
            fs = struct.unpack_from("<I", p, off + 28)[0]
            bldgs.append((ox, oy, oz, sx, sy, sz, fs, zcnt))
            total_slices += zcnt
            off += 36
        slices = [struct.unpack_from("<IIII", p, off + i * 16) for i in range(total_slices)]
        off += total_slices * 16
        tris = []
        for ox, oy, oz, sx, sy, sz, fs, zcnt in bldgs:
            for s in range(fs, fs + zcnt):
                rvc, ric, cvc, cic = slices[s]
                verts = []
                for vi in range(rvc):
                    qx, qy, qz = struct.unpack_from("<hhh", p, off + vi * 16)
                    verts.append((ox + qx * sx, oy + qy * sy, oz + qz * sz))
                off += rvc * 16
                if ric >= 3:
                    idxs = struct.unpack_from(f"<{ric}H", p, off)
                    for m in range(0, ric, 3):
                        a, b, c = verts[idxs[m]], verts[idxs[m + 1]], verts[idxs[m + 2]]
                        tris.append((
                            min(a[0], b[0], c[0]), max(a[0], b[0], c[0]),
                            min(a[2], b[2], c[2]), max(a[2], b[2], c[2]),
                            a, b, c,
                        ))
                off += ric * 2 + cvc * 16 + cic * 2
        self._cache[k] = tris
        return tris

    def inside_building(self, x: float, z: float, radius: float) -> bool:
        pad = radius + 2.0
        txs = {
            (int(math.floor((x + ox + ARENA_HALF) / TILE_SIZE)),
             int(math.floor((z + oz + ARENA_HALF) / TILE_SIZE)))
            for ox in (-pad, pad) for oz in (-pad, pad)
        }
        probes = [
            (x, z),
            (x + radius * 0.78, z), (x - radius * 0.78, z),
            (x, z + radius * 0.78), (x, z - radius * 0.78),
        ]
        for tx, tz in txs:
            for mnx, mxx, mnz, mxz, a, b, c in self._load(tx, tz):
                if x + radius < mnx or x - radius > mxx or z + radius < mnz or z - radius > mxz:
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


def load_rdpr(path: pathlib.Path) -> list[tuple[float, float]]:
    raw = path.read_bytes()
    _, _, _, icnt, cbytes = struct.unpack_from("<4sIIII", raw, 0)
    unp = zlib.decompress(raw[24:24 + cbytes])
    out = []
    for i in range(icnt):
        k, tx, tz, vf, x, y, z, yaw, sc = struct.unpack_from("<BBBBfffff", unp, i * 24)
        if k != 0:
            out.append((x, z))
    return out


def load_existing_curated_xy(own_dir_name: str = "midi_gare_civic") -> list[tuple[float, float]]:
    pts = []
    for mf in sorted(KITS_DIR.rglob("*placements*.json")):
        if mf.parent.name == own_dir_name:
            continue
        doc = json.loads(mf.read_text(encoding="utf-8"))
        for p in doc.get("placements", []):
            pts.append((float(p["x"]), float(p["z"])))
    return pts


# ---------------------------------------------------------------------------
# Placement Generator (Rail Yard exact fits + Civic Plaza/Sidewalk search)
# ---------------------------------------------------------------------------
PROP_RADII = {
    "midi_cafe_kiosk_pergola": 2.95,
    "gare_bus_hub_totem": 0.65,
    "midi_civic_planter_bench": 1.95,
    "civic_bike_shelter_station": 2.45,
}


def generate_placements(out_path: pathlib.Path) -> tuple[list[dict], list[tuple[float, float]]]:
    rstr = RstrSampler(SION_DIR / "streets_sion.rstr")
    rcga = RcgaSampler(SION_DIR / "tiles")
    rdpr_zone = [
        p for p in load_rdpr(SION_DIR / "props_sion.rdpr")
        if ZONE_X_MIN - 20 <= p[0] <= ZONE_X_MAX + 20 and ZONE_Z_MIN - 20 <= p[1] <= ZONE_Z_MAX + 20
    ]
    existing_pts = [
        p for p in load_existing_curated_xy()
        if ZONE_X_MIN - 25 <= p[0] <= ZONE_X_MAX + 25 and ZONE_Z_MIN - 25 <= p[1] <= ZONE_Z_MAX + 25
    ]

    accepted: list[dict] = []

    def add_rail_item(asset: str, x: float, y: float, z: float, yaw_deg: float, group: str) -> None:
        accepted.append({
            "kit": "props/midi_gare_civic",
            "asset": asset,
            "group": group,
            "x": round(x, 3),
            "y": round(y, 3),
            "z": round(z, 3),
            "grounding": "absolute",
            "yOffset": 0.0,
            "yawDeg": round(yaw_deg, 2),
            "scale": 1.0,
            "alignToSlope": False,
            "cullDistM": 850.0,
            "shadow": True,
        })

    # Exact PCA/least-squares track alignments verified directly against streets_sion.rstr:
    # Base rail frame from probe_sion.py / probe_tracks.py:
    def fit_line(mid_xz: tuple[float, float], dir_xz: tuple[float, float], offset_along: float) -> tuple[float, float]:
        return mid_xz[0] + offset_along * dir_xz[0], mid_xz[1] + offset_along * dir_xz[1]

    def sample_rail_y(x: float, z: float, default_y: float) -> float:
        s = rstr.sample(x, z)
        return s[0] if (s is not None and s[1] in (SURF_STEEL_RAIL, SURF_RAIL_BALLAST)) else default_y

    def check_car_clear(cx: float, cz: float, dir_xz: tuple[float, float], half_len: float) -> bool:
        for s in (-half_len, 0.0, half_len):
            px, pz = cx + s * dir_xz[0], cz + s * dir_xz[1]
            if rcga.inside_building(px, pz, 1.35):
                return False
        return True

    # --- 1. HERO 4-Car SBB FLIRT Train on Track 2 (North Passenger Bank, maxRes=0.18m) ---
    # Track 2 mid=(-138.92, 469.96) dir=(0.97512, -0.22167) yaw=102.81
    t2_mid = (-138.92, 469.96)
    t2_dir = (0.97512, -0.22167)
    t2_yaw = 102.81
    t2_y = sample_rail_y(t2_mid[0], t2_mid[1], 6.967)
    flirt_4car = [
        ("sbb_flirt_end_car", -27.30, t2_yaw + 180.0, 9.2),
        ("sbb_flirt_mid_car",  -9.00, t2_yaw,         8.8),
        ("sbb_flirt_mid_car",   9.00, t2_yaw,         8.8),
        ("sbb_flirt_end_car",  27.30, t2_yaw,         9.2),
    ]
    for asset, s_off, cyaw, hlen in flirt_4car:
        px, pz = fit_line(t2_mid, t2_dir, s_off + 2.0)
        if check_car_clear(px, pz, t2_dir, hlen):
            add_rail_item(asset, px, sample_rail_y(px, pz, t2_y), pz, cyaw, "gare_cff_rail_yard")
        else:
            print(f"SKIP blocked railcar {asset} at ({px:.1f},{pz:.1f})")

    # --- 2. 3-Car Regional Commuter Consist on Track 6 (South Yard Bank, maxRes=0.10m) ---
    t6_mid = (-130.74, 506.50)
    t6_dir = (0.97318, -0.23006)
    t6_yaw = 103.30
    t6_y = sample_rail_y(t6_mid[0], t6_mid[1], 6.799)
    for asset, s_off, cyaw, hlen in [
        ("sbb_flirt_end_car", -18.30, t6_yaw + 180.0, 9.2),
        ("sbb_flirt_mid_car",   0.00, t6_yaw,         8.8),
        ("sbb_flirt_end_car",  18.30, t6_yaw,         9.2),
    ]:
        px, pz = fit_line(t6_mid, t6_dir, s_off + 8.0)
        if check_car_clear(px, pz, t6_dir, hlen):
            add_rail_item(asset, px, sample_rail_y(px, pz, t6_y), pz, cyaw, "gare_cff_rail_yard")
        else:
            print(f"SKIP blocked railcar {asset} at ({px:.1f},{pz:.1f})")

    # --- 3. 2-Car Regional Shuttle Unit on Track 8 (South Yard outer track, staggered west) ---
    t8_mid = (-128.79, 515.21)
    t8_dir = (0.97321, -0.22993)
    t8_yaw = 103.29
    t8_y = sample_rail_y(t8_mid[0], t8_mid[1], 6.906)
    for asset, s_off, cyaw, hlen in [
        ("sbb_flirt_end_car", -9.55, t8_yaw + 180.0, 9.2),
        ("sbb_flirt_end_car",  9.55, t8_yaw,         9.2),
    ]:
        px, pz = fit_line(t8_mid, t8_dir, s_off - 14.0)
        if check_car_clear(px, pz, t8_dir, hlen):
            add_rail_item(asset, px, sample_rail_y(px, pz, t8_y), pz, cyaw, "gare_cff_rail_yard")
        else:
            print(f"SKIP blocked railcar {asset} at ({px:.1f},{pz:.1f})")

    # --- 4. 2-Car Parked West Approach Unit on Track 4 WEST (X in [-390, -345]) ---
    t4w_mid = (-368.22, 544.28)
    t4w_dir = (0.97298, -0.23088)
    t4w_yaw = 103.35
    t4w_y = sample_rail_y(t4w_mid[0], t4w_mid[1], 6.686)
    for asset, s_off, cyaw, hlen in [
        ("sbb_flirt_end_car", -9.55, t4w_yaw + 180.0, 9.2),
        ("sbb_flirt_end_car",  9.55, t4w_yaw,         9.2),
    ]:
        px, pz = fit_line(t4w_mid, t4w_dir, s_off)
        if check_car_clear(px, pz, t4w_dir, hlen):
            add_rail_item(asset, px, sample_rail_y(px, pz, t4w_y), pz, cyaw, "gare_cff_rail_yard")
        else:
            print(f"SKIP blocked railcar {asset} at ({px:.1f},{pz:.1f})")

    # --- 5. SBB Galvanized Steel 4-Track Catenary Portal Gantries (4 North + 4 South) ---
    # Gantry local X spans across tracks and local Z holds contact wire stubs,
    # so yawDeg = rail_yaw_deg aligns local +Z along rails and local X perpendicular across all 4 tracks.
    def try_place_gantry(cx: float, cz: float, rail_yaw_deg: float, default_y: float) -> None:
        rad = math.radians(rail_yaw_deg)
        rx, rz = math.cos(rad), -math.sin(rad)
        ly = default_y
        # Validate both legs clear of buildings
        ys = []
        for sgn in (-9.15, 9.15):
            lx, lz = cx + sgn * rx, cz + sgn * rz
            if rcga.inside_building(lx, lz, 0.75):
                print(f"SKIP blocked gantry leg at ({lx:.1f},{lz:.1f})")
                return
            ls = rstr.sample(lx, lz)
            if ls is not None:
                ys.append(ls[0])
        if ys:
            ly = min(ys) - 0.06
        add_rail_item("sbb_catenary_portal_gantry", cx, ly, cz, rail_yaw_deg, "gare_cff_rail_yard")

    # North 4-track bank (tracks 0..3) exact fitted centers from probe_tracks.py
    for cx, cz, gy in [
        (-183.14, 478.41, 6.991),
        (-152.90, 471.40, 6.980),
        (-122.25, 464.26, 6.972),
        ( -91.80, 457.18, 6.973),
    ]:
        try_place_gantry(cx, cz, 102.90, gy)

    # South 4-track bank (tracks 5..8) exact fitted centers from probe_tracks.py
    for cx, cz, gy in [
        (-174.04, 519.04, 6.829),
        (-143.65, 511.80, 6.822),
        (-113.20, 504.64, 6.820),
        ( -82.80, 497.40, 6.808),
    ]:
        try_place_gantry(cx, cz, 103.30, gy)

    # --- 6. Civic Furniture & Kiosk Placements: Place du Midi, Avenue de la Gare, Gare Forecourt ---
    def valid_civic_spot(asset: str, x: float, z: float, allowed_surfs: set[int]) -> tuple[bool, float, str]:
        if not (ZONE_X_MIN <= x <= ZONE_X_MAX and ZONE_Z_MIN <= z <= ZONE_Z_MAX):
            return False, 0.0, "out_of_zone"
        s = rstr.sample(x, z)
        if s is None:
            return False, 0.0, "no_deck"
        y, surf, feat = s
        if surf not in allowed_surfs:
            return False, y, f"surf_{surf}"
        if feat & CARRIAGEWAY_FEAT_MASK:
            return False, y, f"feat_{feat}"
        r = PROP_RADII[asset]
        check_r = max(0.35, r * 0.58)
        for k in range(8):
            ang = k * math.pi * 0.25
            ps = rstr.sample(x + math.cos(ang) * check_r, z + math.sin(ang) * check_r)
            if ps is None or ps[1] not in allowed_surfs or (ps[2] & CARRIAGEWAY_FEAT_MASK):
                return False, y, "ring_edge"
            if abs(ps[0] - y) > 0.26:
                return False, y, "steep_step"
        if rcga.inside_building(x, z, r * 0.88):
            return False, y, "inside_building"
        for px, pz in rdpr_zone:
            if math.hypot(px - x, pz - z) < r + 0.95:
                return False, y, "overlaps_rdpr"
        for ex, ez in existing_pts:
            if math.hypot(ex - x, ez - z) < r + 1.55:
                return False, y, "overlaps_existing"
        for other in accepted:
            if other["asset"] in PROP_RADII:
                orad = PROP_RADII[other["asset"]]
                if math.hypot(other["x"] - x, other["z"] - z) < (r + orad + 0.90):
                    return False, y, "overlaps_self"
            else:
                if math.hypot(other["x"] - x, other["z"] - z) < r + 3.0:
                    return False, y, "near_rail"
        sname = {SURF_OLD_TOWN: "OLD_TOWN", SURF_SIDEWALK: "SIDEWALK", SURF_PLAZA: "PLAZA"}.get(surf, str(surf))
        return True, y, sname

    OT_PLAZA = {SURF_OLD_TOWN, SURF_PLAZA, SURF_SIDEWALK}
    PLAZA_SW = {SURF_PLAZA, SURF_SIDEWALK}
    ANY_CIVIC = {SURF_OLD_TOWN, SURF_PLAZA, SURF_SIDEWALK}

    desired_civic: list[tuple[str, str, float, float, float, float, set[int]]] = [
        # === Place du Midi West / Center Pedestrian Spine (X in [-270, -65], Z in [-18, 60]) ===
        ("midi_cafe_kiosk_pergola",    "place_du_midi",    -128.0,   16.0,   12.0, 22.0, OT_PLAZA),
        ("midi_cafe_kiosk_pergola",    "place_du_midi",    -228.0,   14.0,  -15.0, 22.0, OT_PLAZA),
        ("midi_cafe_kiosk_pergola",    "place_du_midi",     -76.0,    8.0,  175.0, 18.0, OT_PLAZA),
        ("gare_bus_hub_totem",         "place_du_midi",     -84.0,   20.0,   90.0, 18.0, OT_PLAZA),
        ("gare_bus_hub_totem",         "place_du_midi",    -158.0,   24.0,  160.0, 18.0, OT_PLAZA),
        ("gare_bus_hub_totem",         "place_du_midi",    -248.0,   12.0,  180.0, 18.0, OT_PLAZA),
        ("midi_civic_planter_bench",   "place_du_midi",     -68.0,   18.0,    5.0, 16.0, OT_PLAZA),
        ("midi_civic_planter_bench",   "place_du_midi",     -94.0,   10.0,  -12.0, 16.0, OT_PLAZA),
        ("midi_civic_planter_bench",   "place_du_midi",    -112.0,   28.0,   10.0, 16.0, OT_PLAZA),
        ("midi_civic_planter_bench",   "place_du_midi",    -142.0,   14.0,   14.0, 16.0, OT_PLAZA),
        ("midi_civic_planter_bench",   "place_du_midi",    -178.0,   26.0,   -8.0, 16.0, OT_PLAZA),
        ("midi_civic_planter_bench",   "place_du_midi",    -204.0,   12.0,   12.0, 16.0, OT_PLAZA),
        ("midi_civic_planter_bench",   "place_du_midi",    -234.0,   28.0,   -5.0, 16.0, OT_PLAZA),
        ("midi_civic_planter_bench",   "place_du_midi",    -258.0,    4.0,   90.0, 16.0, OT_PLAZA),
        ("civic_bike_shelter_station", "place_du_midi",    -102.0,    0.0,   12.0, 20.0, OT_PLAZA),
        ("civic_bike_shelter_station", "place_du_midi",    -194.0,    4.0,  -12.0, 20.0, OT_PLAZA),
        ("civic_bike_shelter_station", "place_du_midi",    -252.0,   22.0,   90.0, 20.0, OT_PLAZA),

        # === Avenue de la Gare Promenade & Wide Aprons (X in [-250, -50], Z in [75, 310]) ===
        ("midi_cafe_kiosk_pergola",    "avenue_de_la_gare", -214.0, 268.0,  160.0, 22.0, PLAZA_SW),
        ("midi_cafe_kiosk_pergola",    "avenue_de_la_gare", -132.0, 250.0,  165.0, 24.0, PLAZA_SW),
        ("gare_bus_hub_totem",         "avenue_de_la_gare",  -54.0,  94.0,  180.0, 16.0, ANY_CIVIC),
        ("gare_bus_hub_totem",         "avenue_de_la_gare",  -76.0, 128.0,  165.0, 16.0, ANY_CIVIC),
        ("gare_bus_hub_totem",         "avenue_de_la_gare", -186.0, 118.0,  160.0, 16.0, ANY_CIVIC),
        ("gare_bus_hub_totem",         "avenue_de_la_gare", -196.0, 254.0,  165.0, 18.0, PLAZA_SW),
        ("gare_bus_hub_totem",         "avenue_de_la_gare", -228.0, 286.0,  160.0, 18.0, PLAZA_SW),
        ("gare_bus_hub_totem",         "avenue_de_la_gare",  -92.0, 310.0,  165.0, 18.0, PLAZA_SW),
        ("midi_civic_planter_bench",   "avenue_de_la_gare",  -52.0,  86.0,   90.0, 16.0, ANY_CIVIC),
        ("midi_civic_planter_bench",   "avenue_de_la_gare",  -52.0, 108.0,   90.0, 16.0, ANY_CIVIC),
        ("midi_civic_planter_bench",   "avenue_de_la_gare",  -72.0,  90.0,  165.0, 16.0, ANY_CIVIC),
        ("midi_civic_planter_bench",   "avenue_de_la_gare",  -86.0, 132.0,  165.0, 16.0, ANY_CIVIC),
        ("midi_civic_planter_bench",   "avenue_de_la_gare", -168.0, 110.0,  165.0, 16.0, ANY_CIVIC),
        ("midi_civic_planter_bench",   "avenue_de_la_gare", -192.0, 128.0,  165.0, 16.0, ANY_CIVIC),
        ("midi_civic_planter_bench",   "avenue_de_la_gare", -212.0, 126.0,  165.0, 16.0, ANY_CIVIC),
        ("midi_civic_planter_bench",   "avenue_de_la_gare", -174.0, 248.0,  162.0, 18.0, PLAZA_SW),
        ("midi_civic_planter_bench",   "avenue_de_la_gare", -202.0, 260.0,  162.0, 18.0, PLAZA_SW),
        ("midi_civic_planter_bench",   "avenue_de_la_gare", -222.0, 276.0,  162.0, 18.0, PLAZA_SW),
        ("midi_civic_planter_bench",   "avenue_de_la_gare", -138.0, 246.0,  165.0, 20.0, PLAZA_SW),
        ("civic_bike_shelter_station", "avenue_de_la_gare",  -58.0, 114.0,  -90.0, 18.0, ANY_CIVIC),
        ("civic_bike_shelter_station", "avenue_de_la_gare", -172.0, 128.0,  165.0, 18.0, ANY_CIVIC),
        ("civic_bike_shelter_station", "avenue_de_la_gare", -232.0, 264.0,  165.0, 20.0, PLAZA_SW),
        ("civic_bike_shelter_station", "avenue_de_la_gare", -150.0, 256.0,  165.0, 20.0, PLAZA_SW),

        # === Gare CFF West/South Esplanade & Forecourt Aprons (X in [-410, -210], Z in [445, 558]) ===
        ("midi_cafe_kiosk_pergola",    "gare_cff_esplanade", -368.0, 506.0,  103.0, 24.0, PLAZA_SW),
        ("gare_bus_hub_totem",         "gare_cff_esplanade", -346.0, 492.0,  103.0, 20.0, PLAZA_SW),
        ("gare_bus_hub_totem",         "gare_cff_esplanade", -392.0, 526.0,  103.0, 20.0, PLAZA_SW),
        ("gare_bus_hub_totem",         "gare_cff_esplanade", -236.0, 548.0,   12.0, 18.0, PLAZA_SW),
        ("midi_civic_planter_bench",   "gare_cff_esplanade", -334.0, 456.0,  103.0, 18.0, PLAZA_SW),
        ("midi_civic_planter_bench",   "gare_cff_esplanade", -332.0, 474.0,  103.0, 18.0, PLAZA_SW),
        ("midi_civic_planter_bench",   "gare_cff_esplanade", -358.0, 500.0,  103.0, 18.0, PLAZA_SW),
        ("midi_civic_planter_bench",   "gare_cff_esplanade", -382.0, 514.0,  103.0, 18.0, PLAZA_SW),
        ("midi_civic_planter_bench",   "gare_cff_esplanade", -294.0, 512.0,  103.0, 18.0, PLAZA_SW),
        ("midi_civic_planter_bench",   "gare_cff_esplanade", -246.0, 548.0,   13.0, 18.0, PLAZA_SW),
        ("midi_civic_planter_bench",   "gare_cff_esplanade", -218.0, 548.0,   13.0, 18.0, PLAZA_SW),
        ("civic_bike_shelter_station", "gare_cff_esplanade", -352.0, 478.0,  103.0, 20.0, PLAZA_SW),
        ("civic_bike_shelter_station", "gare_cff_esplanade", -386.0, 532.0,  103.0, 20.0, PLAZA_SW),
        ("civic_bike_shelter_station", "gare_cff_esplanade", -228.0, 546.0,   13.0, 20.0, PLAZA_SW),
    ]

    civic_ok = 0
    civic_skip = 0
    for asset, group, tx, tz, yaw, srad, surfs in desired_civic:
        found = None
        for sr in [0.0] + [1.6 * i for i in range(1, int(srad / 1.6) + 1)]:
            angs = [0.0] if sr == 0.0 else [k * (2.0 * math.pi / 16.0) for k in range(16)]
            for ang in angs:
                cx = round(tx + math.cos(ang) * sr, 2)
                cz = round(tz + math.sin(ang) * sr, 2)
                ok, y, sname = valid_civic_spot(asset, cx, cz, surfs)
                if ok:
                    found = (cx, cz, y, sname)
                    break
            if found is not None:
                break
        if found is None:
            civic_skip += 1
            print(f"SKIP civic {asset} near ({tx:.1f},{tz:.1f})")
            continue
        cx, cz, y, sname = found
        accepted.append({
            "kit": "props/midi_gare_civic",
            "asset": asset,
            "group": group,
            "x": cx,
            "y": round(y, 3),
            "z": cz,
            "surface": sname,
            "yOffset": -0.02,
            "yawDeg": round(yaw, 1),
            "scale": 1.0,
            "alignToSlope": False,
            "cullDistM": 320.0,
            "shadow": True,
        })
        civic_ok += 1

    doc = {
        "version": 1,
        "zone": "midi_gare_civic",
        "bounds": {"x": [ZONE_X_MIN, ZONE_X_MAX], "z": [ZONE_Z_MIN, ZONE_Z_MAX]},
        "notes": (
            "Wave 3-B high-craft civic & Swiss railway props for Place du Midi, Avenue de la Gare, "
            "and Gare CFF Rail Yard. Railcars & catenary portal gantries aligned to straight-line "
            "streets_sion.rstr SURF_STEEL_RAIL_TIMBER fits; civic props cleared against RSTR, RCGA, "
            "RDPR, and all prior curated placement manifests."
        ),
        "count": len(accepted),
        "counts": dict(sorted(Counter(p["asset"] for p in accepted).items())),
        "placements": accepted,
    }
    out_path.write_text(json.dumps(doc, indent=2) + "\n", encoding="utf-8")
    print(f"PLACEMENTS: {len(accepted)} total ({civic_ok} civic ok / {civic_skip} skipped) -> {out_path}")
    return accepted, existing_pts


# ---------------------------------------------------------------------------
# Cycles Render Verification (re-imports exported GLBs so renders = Godot truth)
# ---------------------------------------------------------------------------
def clear_scene() -> None:
    bpy.ops.wm.read_factory_settings(use_empty=True)


def setup_studio_world(scene: bpy.types.Scene, samples: int = 24, res: tuple[int, int] = (1600, 900)) -> None:
    scene.render.engine = "CYCLES"
    scene.cycles.device = "CPU"
    scene.cycles.samples = samples
    scene.cycles.use_denoising = False
    scene.render.resolution_x = res[0]
    scene.render.resolution_y = res[1]
    scene.render.resolution_percentage = 100
    scene.view_settings.view_transform = "AgX"
    scene.view_settings.exposure = 0.0

    world = bpy.data.worlds.new("Studio")
    scene.world = world
    world.use_nodes = True
    nt = world.node_tree
    bg = nt.nodes.get("Background")
    bg.inputs["Color"].default_value = (0.46, 0.58, 0.78, 1.0)
    bg.inputs["Strength"].default_value = 0.95

    # Warm alpine key sun
    sun_d = bpy.data.lights.new("SunKey", type="SUN")
    sun_d.energy = 3.8
    sun_d.color = (1.0, 0.95, 0.86)
    sun_d.angle = math.radians(2.0)
    sun = bpy.data.objects.new("SunKey", sun_d)
    sun.rotation_euler = (math.radians(52), math.radians(10), math.radians(38))
    bpy.context.collection.objects.link(sun)

    # Subtle ground shadow plane
    bpy.ops.mesh.primitive_plane_add(size=180.0, location=(0, 0, 0))
    ground = bpy.context.active_object
    gm = bpy.data.materials.new("GroundMat")
    gm.use_nodes = True
    bsdf = gm.node_tree.nodes["Principled BSDF"]
    bsdf.inputs["Base Color"].default_value = (0.34, 0.35, 0.37, 1.0)
    bsdf.inputs["Roughness"].default_value = 0.92
    ground.data.materials.append(gm)


def import_glb_group(path: pathlib.Path, loc: Sequence[float] = (0, 0, 0), rot_z_deg: float = 0.0) -> list[bpy.types.Object]:
    before = set(bpy.context.scene.objects)
    bpy.ops.import_scene.gltf(filepath=str(path))
    added = list(set(bpy.context.scene.objects) - before)
    parent = bpy.data.objects.new(f"grp_{path.stem}", None)
    bpy.context.collection.objects.link(parent)
    parent.location = loc
    parent.rotation_euler = (0.0, 0.0, math.radians(rot_z_deg))
    for o in added:
        if o.parent is None:
            o.parent = parent
    return added


def look_at_camera(pos: Sequence[float], target: Sequence[float], lens: float = 35.0) -> bpy.types.Object:
    cam_d = bpy.data.cameras.new("Cam")
    cam_d.lens = lens
    cam_d.clip_end = 500.0
    cam = bpy.data.objects.new("Cam", cam_d)
    cam.location = Vector(pos)
    direction = Vector(target) - Vector(pos)
    cam.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
    bpy.context.collection.objects.link(cam)
    bpy.context.scene.camera = cam
    return cam


def render_previews(out_dir: pathlib.Path, render_dir: pathlib.Path) -> None:
    render_dir.mkdir(parents=True, exist_ok=True)

    # 1. Contact Sheet (all 7 props arrayed on clean studio stage)
    clear_scene()
    setup_studio_world(bpy.context.scene, samples=20, res=(1920, 1080))
    # Back row: railcars & portal gantry
    import_glb_group(out_dir / "sbb_catenary_portal_gantry.glb", (0.0, 10.0, 0.0), 0.0)
    import_glb_group(out_dir / "sbb_flirt_end_car.glb", (-10.8, 1.5, 0.0), 90.0)
    import_glb_group(out_dir / "sbb_flirt_mid_car.glb", (10.6, 1.5, 0.0), 90.0)
    # Front row: 4 civic hero props
    import_glb_group(out_dir / "midi_cafe_kiosk_pergola.glb", (-6.8, -8.5, 0.0), 18.0)
    import_glb_group(out_dir / "gare_bus_hub_totem.glb", (-1.8, -8.2, 0.0), 12.0)
    import_glb_group(out_dir / "midi_civic_planter_bench.glb", (2.4, -8.2, 0.0), -10.0)
    import_glb_group(out_dir / "civic_bike_shelter_station.glb", (8.2, -8.6, 0.0), -16.0)
    look_at_camera((0.0, -28.0, 11.4), (0.0, -1.5, 2.2), lens=27.0)
    p1 = render_dir / "contact_sheet_midi_gare_civic.png"
    bpy.context.scene.render.filepath = str(p1)
    bpy.ops.render.render(write_still=True)

    # 2. Close-up: SBB FLIRT coupled consist under Catenary Portal Gantry
    clear_scene()
    setup_studio_world(bpy.context.scene, samples=24, res=(1600, 900))
    import_glb_group(out_dir / "sbb_flirt_end_car.glb", (-6.65, -9.2, 0.0), 0.0)
    import_glb_group(out_dir / "sbb_flirt_mid_car.glb", (-6.65,  8.8, 0.0), 0.0)
    import_glb_group(out_dir / "sbb_flirt_end_car.glb", ( 2.20, -14.0, 0.0), 180.0)
    import_glb_group(out_dir / "sbb_catenary_portal_gantry.glb", (0.0, -6.2, 0.0), 0.0)
    import_glb_group(out_dir / "sbb_catenary_portal_gantry.glb", (0.0, 12.0, 0.0), 0.0)
    look_at_camera((-16.5, -24.2, 5.2), (-2.0, -2.0, 2.9), lens=34.0)
    p2 = render_dir / "closeup_flirt_train.png"
    bpy.context.scene.render.filepath = str(p2)
    bpy.ops.render.render(write_still=True)

    # 3. Close-up: Place du Midi Kiosk + Bus Hub Totem + Planter Bench + Bike Shelter
    clear_scene()
    setup_studio_world(bpy.context.scene, samples=24, res=(1600, 900))
    import_glb_group(out_dir / "midi_cafe_kiosk_pergola.glb", (-3.2, 1.5, 0.0), 12.0)
    import_glb_group(out_dir / "gare_bus_hub_totem.glb", (1.8, -0.4, 0.0), 18.0)
    import_glb_group(out_dir / "midi_civic_planter_bench.glb", (-0.8, -3.2, 0.0), -6.0)
    import_glb_group(out_dir / "civic_bike_shelter_station.glb", (5.2, 0.8, 0.0), -12.0)
    look_at_camera((1.6, -11.4, 3.0), (0.8, 0.4, 1.4), lens=32.0)
    p3 = render_dir / "closeup_midi_kiosk_civic.png"
    bpy.context.scene.render.filepath = str(p3)
    bpy.ops.render.render(write_still=True)
    print(f"RENDERS SAVED: {p1.name}, {p2.name}, {p3.name}")


def render_plan_view(accepted: list[dict], existing_pts: list[tuple[float, float]], out_path: pathlib.Path) -> None:
    """Writes a clean 2D overhead verification map showing rail ballast, railheads, existing props, and new placements."""
    W, H = 960, 1120
    img = np.full((H, W, 3), (28, 32, 38), dtype=np.uint8)

    def to_px(x: float, z: float) -> tuple[int, int]:
        px = int((x - ZONE_X_MIN) / (ZONE_X_MAX - ZONE_X_MIN) * (W - 1))
        py = int((ZONE_Z_MAX - z) / (ZONE_Z_MAX - ZONE_Z_MIN) * (H - 1))
        return max(0, min(W - 1, px)), max(0, min(H - 1, py))

    # Plot RSTR rail (surf=6), ballast (5), plaza (4), old_town (1), sidewalk (2)
    rstr_raw = (SION_DIR / "streets_sion.rstr").read_bytes()
    entries = [struct.unpack_from("<IIIIIII", rstr_raw, 40 + i * 28) for i in range(256)]
    color_map = {
        1: (92, 82, 72),
        2: (68, 72, 78),
        4: (118, 112, 98),
        5: (74, 62, 54),
        6: (172, 166, 152),
    }
    for tz in range(7, 11):
        for tx in range(5, 8):
            off, clen, ulen, rv, ri, cv, ci = entries[tz * 16 + tx]
            if rv == 0:
                continue
            p = zlib.decompress(rstr_raw[off:off + clen])
            ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", p, 0)
            for i in range(0, rv, 2):
                qx, qy, qz, nx, ny, qu, qv, surf, feat, ao, hwdm = struct.unpack_from("<hhhbbhhBBBB", p, 24 + i * 16)
                c = color_map.get(surf)
                if not c:
                    continue
                x, z = ox + qx * sx, oz + qz * sz
                if ZONE_X_MIN <= x <= ZONE_X_MAX and ZONE_Z_MIN <= z <= ZONE_Z_MAX:
                    px, py = to_px(x, z)
                    img[max(0, py - 1):min(H, py + 2), max(0, px - 1):min(W, px + 2)] = c

    def dot(x: float, z: float, r: int, col: tuple[int, int, int]) -> None:
        px, py = to_px(x, z)
        img[max(0, py - r):min(H, py + r + 1), max(0, px - r):min(W, px + r + 1)] = col

    for ex, ez in existing_pts:
        if ZONE_X_MIN <= ex <= ZONE_X_MAX and ZONE_Z_MIN <= ez <= ZONE_Z_MAX:
            dot(ex, ez, 2, (120, 195, 255))

    acol = {
        "sbb_flirt_end_car": (245, 58, 52),
        "sbb_flirt_mid_car": (255, 130, 120),
        "sbb_catenary_portal_gantry": (250, 214, 48),
        "midi_cafe_kiosk_pergola": (255, 152, 32),
        "gare_bus_hub_totem": (62, 165, 255),
        "midi_civic_planter_bench": (88, 224, 118),
        "civic_bike_shelter_station": (212, 130, 255),
    }
    for p in accepted:
        r = 5 if p["asset"].startswith("sbb_") or p["asset"] == "midi_cafe_kiosk_pergola" else 3
        dot(p["x"], p["z"], r, acol.get(p["asset"], (255, 255, 255)))

    write_png(out_path, img)
    print(f"PLAN VIEW SAVED: {out_path.name}")


# ---------------------------------------------------------------------------
# Entry Point
# ---------------------------------------------------------------------------
def parse_args() -> argparse.Namespace:
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    ap = argparse.ArgumentParser()
    ap.add_argument("--out-dir", type=pathlib.Path, default=DEFAULT_OUT_DIR)
    ap.add_argument("--render-dir", type=pathlib.Path, default=None)
    return ap.parse_args(argv)


def main() -> None:
    args = parse_args()
    out_dir: pathlib.Path = args.out_dir
    out_dir.mkdir(parents=True, exist_ok=True)

    clear_scene()
    with tempfile.TemporaryDirectory(prefix="sion_midi_tex_") as td:
        tex_paths = generate_textures(pathlib.Path(td))
        mats = make_materials(tex_paths)

        builders = [
            build_sbb_flirt_end_car,
            build_sbb_flirt_mid_car,
            build_sbb_catenary_portal_gantry,
            build_midi_cafe_kiosk_pergola,
            build_gare_bus_hub_totem,
            build_midi_civic_planter_bench,
            build_civic_bike_shelter_station,
        ]
        total_bytes = 0
        print("=== EXPORTING 7 HERO GLBs ===")
        for fn in builders:
            obj, stats = fn(mats)
            glb_path = out_dir / f"{stats['name']}.glb"
            info = export_glb_verified(obj, glb_path)
            total_bytes += info["bytes"]
            print(
                f"  {info['file']:32s} {info['bytes']/1024:6.1f} KiB  tris={stats['tris']:5d}  "
                f"mats={info['materials']:2d} imgs={info['images']}  bbox={stats['bbox_gltf_m']}"
            )
            bpy.data.objects.remove(obj, do_unlink=True)

        print(f"TOTAL GLB SIZE: {total_bytes} bytes ({total_bytes / (1024 * 1024):.3f} MiB) / 2.000 MiB budget")
        assert total_bytes <= MAX_TOTAL_GLB_BYTES, f"GLB budget exceeded: {total_bytes} > {MAX_TOTAL_GLB_BYTES}"

    accepted, existing_pts = generate_placements(out_dir / "placements.json")

    if args.render_dir is not None:
        render_previews(out_dir, args.render_dir)
        render_plan_view(accepted, existing_pts, args.render_dir / "plan_view_placements.png")


if __name__ == "__main__":
    main()
