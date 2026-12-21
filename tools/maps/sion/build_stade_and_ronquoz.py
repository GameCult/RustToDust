"""Deterministic Blender 5.3.1 generator for:
  1. Stade de Tourbillon Hero Landmark (assets/kits/sion/landmarks/stade_tourbillon/)
     Replaces RCGA bids [708, 371, 912, 924, 2326]:
       - stade_pitch_and_field.glb (striped mowed turf, FIFA markings, goals w/ 3D nets,
         corner flags, perimeter adboards, 2 team dugouts, tunnel canopy)
       - stade_tribune_nord.glb    (bid=371 Main Stand + glazed press/VIP box + trusses)
       - stade_tribune_sud.glb     (bid=708 South Stand + Valais red/white SION tiers)
       - stade_tribune_ouest.glb   (bid=912 West End Gradin Kop + FC SION fascia)
       - stade_tribune_est.glb     (bid=924 East End + elevated stadium LED scoreboard)
  2. Ronquoz Industrial Yard Prop Pack (assets/kits/sion/props/ronquoz_yard/)
     6 crisp industrial yard props grounded on baked streets_sion.rstr (zero road/rail/RCGA block):
       - ronquoz_container_40ft.glb
       - ronquoz_container_20ft.glb
       - ronquoz_silo_pair.glb
       - ronquoz_cargo_pallets.glb
       - ronquoz_security_fence.glb
       - ronquoz_flatbed_gantry.glb

All geometry is authored with outward-wound closed 2-manifold solids, embedded pure-NumPy
procedural PBR JPEG/PNG textures (zero Draco/meshopt/KTX2), and auto-loaded by
SionCuratedPropsRenderer.cs and SionKitCatalog.GetReplacedLandmarkBids().

Usage:
  "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
      --background --factory-startup \\
      --python tools/maps/sion/build_stade_and_ronquoz.py -- \\
      --render-dir <output_png_dir>
"""
from __future__ import annotations

import argparse
import json
import math
import os
import struct
import sys
import tempfile
import zlib
from pathlib import Path
from typing import Sequence

import bmesh
import bpy
import numpy as np
from mathutils import Matrix, Vector

REPO_ROOT = Path(__file__).resolve().parents[3]
SION_DIR = REPO_ROOT / "assets" / "maps" / "sion"
TILES_DIR = SION_DIR / "tiles"

STADE_OUT = REPO_ROOT / "assets" / "kits" / "sion" / "landmarks" / "stade_tourbillon"
RONQUOZ_OUT = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "ronquoz_yard"

# Exact Stade de Tourbillon world pitch frame derived from RCGA bid=2326
STADE_CENTER_X = 1014.924
STADE_CENTER_Z = -161.846
STADE_DATUM_Y = 6.25  # concourse apron base datum (skirt drops to -2.25 -> 4.00 m world)
STADE_UX, STADE_UZ = 0.83611, 0.54856   # long axis (+U ~ East-SE, 105.1 m)
STADE_VX, STADE_VZ = 0.54858, -0.83610  # short axis (+V ~ North-NE, 68.3 m)
# Orthonormalize V against U for exact right-handed basis
_dot = STADE_UX * STADE_VX + STADE_UZ * STADE_VZ
STADE_VX -= _dot * STADE_UX
STADE_VZ -= _dot * STADE_UZ
_vlen = math.hypot(STADE_VX, STADE_VZ)
STADE_VX /= _vlen
STADE_VZ /= _vlen

# Replaced bids: 4 stadium stands + 2m-too-tall pitch slab (bid=2326 ymax=8.62 vs terrain 6.37)
# Floodlight pylons 2322..2325 remain untouched outside stand corners.
REPLACES_CGA_BIDS = [708, 371, 912, 924, 2326]

MAX_STADE_BYTES = int(2.2 * 1024 * 1024)
MAX_RONQUOZ_BYTES = int(1.5 * 1024 * 1024)
MAX_TOTAL_BYTES = int(3.5 * 1024 * 1024)


def g2b(p: Sequence[float]) -> Vector:
    """Convert glTF Y-up (+X east, +Y up, +Z south) to Blender Z-up."""
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def stade_local_to_world_rel(u: float, y_rel: float, v: float) -> tuple[float, float, float]:
    """Map pitch-local (u along 105m, y_rel above datum, v along 68m) to glTF world delta."""
    wx = u * STADE_UX + v * STADE_VX
    wz = u * STADE_UZ + v * STADE_VZ
    return (wx, y_rel, wz)


# ---------------------------------------------------------------------------
# Pure-NumPy Bitmap Text & Procedural PBR Texture Helpers
# ---------------------------------------------------------------------------
FONT_5X7: dict[str, list[str]] = {
    "A": ["01110", "10001", "10001", "11111", "10001", "10001", "10001"],
    "B": ["11110", "10001", "10001", "11110", "10001", "10001", "11110"],
    "C": ["01111", "10000", "10000", "10000", "10000", "10000", "01111"],
    "D": ["11110", "10001", "10001", "10001", "10001", "10001", "11110"],
    "E": ["11111", "10000", "10000", "11110", "10000", "10000", "11111"],
    "F": ["11111", "10000", "10000", "11110", "10000", "10000", "10000"],
    "G": ["01111", "10000", "10000", "10111", "10001", "10001", "01110"],
    "H": ["10001", "10001", "10001", "11111", "10001", "10001", "10001"],
    "I": ["11111", "00100", "00100", "00100", "00100", "00100", "11111"],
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
    "Z": ["11111", "00001", "00010", "00100", "01000", "10000", "11111"],
    "0": ["01110", "10011", "10101", "10101", "11001", "10001", "01110"],
    "1": ["00100", "01100", "00100", "00100", "00100", "00100", "01110"],
    "2": ["01110", "10001", "00001", "00110", "01000", "10000", "11111"],
    "3": ["11110", "00001", "00001", "01110", "00001", "00001", "11110"],
    "4": ["00010", "00110", "01010", "10010", "11111", "00010", "00010"],
    "5": ["11111", "10000", "11110", "00001", "00001", "10001", "01110"],
    "6": ["01110", "10000", "11110", "10001", "10001", "10001", "01110"],
    "7": ["11111", "00001", "00010", "00100", "01000", "01000", "01000"],
    "8": ["01110", "10001", "10001", "01110", "10001", "10001", "01110"],
    "9": ["01110", "10001", "10001", "01111", "00001", "00001", "01110"],
    "-": ["00000", "00000", "00000", "11111", "00000", "00000", "00000"],
    ":": ["00000", "00100", "00100", "00000", "00100", "00100", "00000"],
    ".": ["00000", "00000", "00000", "00000", "00000", "01100", "01100"],
    " ": ["00000", "00000", "00000", "00000", "00000", "00000", "00000"],
}


def draw_text(img: np.ndarray, text: str, x: int, y: int, scale: int, color: tuple[float, float, float]):
    h, w, _ = img.shape
    cx = x
    for ch in text.upper():
        pat = FONT_5X7.get(ch, FONT_5X7[" "])
        for ry, row in enumerate(pat):
            for rx, bit in enumerate(row):
                if bit == "1":
                    y0, y1 = max(0, y + ry * scale), min(h, y + (ry + 1) * scale)
                    x0, x1 = max(0, cx + rx * scale), min(w, cx + (rx + 1) * scale)
                    if y1 > y0 and x1 > x0:
                        img[y0:y1, x0:x1] = color
        cx += 6 * scale


def draw_text_centered(img: np.ndarray, text: str, yc: int, scale: int, color: tuple[float, float, float], xc: int | None = None):
    tw = max(0, len(text) * 6 * scale - scale)
    if xc is None:
        xc = img.shape[1] // 2
    draw_text(img, text, xc - tw // 2, yc - (7 * scale) // 2, scale, color)


def _hash2d(ix: np.ndarray, iy: np.ndarray, seed: int) -> np.ndarray:
    n = (ix.astype(np.int64) * 374761393 + iy.astype(np.int64) * 668265263 + seed * 1442695041) & 0xFFFFFFFF
    n = ((n ^ (n >> 13)) * 1274126177) & 0xFFFFFFFF
    n = n ^ (n >> 16)
    return (n & 0xFFFFFF).astype(np.float32) / float(0x1000000)


def _tile_noise(h: int, w: int, fy: int, fx: int, seed: int) -> np.ndarray:
    gy = np.arange(h, dtype=np.float32) * (fy / h)
    gx = np.arange(w, dtype=np.float32) * (fx / w)
    mx, my = np.meshgrid(gx, gy)
    ix = np.floor(mx).astype(np.int32)
    iy = np.floor(my).astype(np.int32)
    tx, ty = mx - ix, my - iy
    sx = tx * tx * (3.0 - 2.0 * tx)
    sy = ty * ty * (3.0 - 2.0 * ty)
    x0, x1 = ix % fx, (ix + 1) % fx
    y0, y1 = iy % fy, (iy + 1) % fy
    v00 = _hash2d(x0, y0, seed)
    v10 = _hash2d(x1, y0, seed)
    v01 = _hash2d(x0, y1, seed)
    v11 = _hash2d(x1, y1, seed)
    return (v00 * (1.0 - sx) + v10 * sx) * (1.0 - sy) + (v01 * (1.0 - sx) + v11 * sx) * sy


def _fbm(h: int, w: int, fy: int, fx: int, octaves: int, seed: int) -> np.ndarray:
    acc = np.zeros((h, w), dtype=np.float32)
    amp = 0.5
    norm = 0.0
    for o in range(octaves):
        acc += amp * _tile_noise(h, w, fy * (1 << o), fx * (1 << o), seed + o * 73)
        norm += amp
        amp *= 0.5
    return acc / norm


def _save_tex(path: Path, arr: np.ndarray, fmt: str = "JPEG", quality: int = 86) -> Path:
    """Save sRGB-ready float32 [H, W, 3] top-down array via Blender Image API."""
    h, w, _ = arr.shape
    img = bpy.data.images.new(name=f"_t_{path.stem}", width=w, height=h, alpha=False, float_buffer=False)
    rgba = np.ones((h, w, 4), dtype=np.float32)
    rgba[..., :3] = np.flipud(np.clip(arr, 0.0, 1.0))
    img.pixels.foreach_set(rgba.ravel())
    scene = bpy.context.scene
    old_fmt = scene.render.image_settings.file_format
    old_q = scene.render.image_settings.quality
    old_cm = scene.render.image_settings.color_mode
    old_vt = scene.view_settings.view_transform
    old_lk = scene.view_settings.look
    try:
        scene.view_settings.view_transform = "Raw"
        scene.view_settings.look = "None"
        scene.render.image_settings.file_format = fmt
        scene.render.image_settings.quality = quality
        scene.render.image_settings.color_mode = "RGB"
        img.save_render(str(path), scene=scene)
    finally:
        scene.render.image_settings.file_format = old_fmt
        scene.render.image_settings.quality = old_q
        scene.render.image_settings.color_mode = old_cm
        scene.view_settings.view_transform = old_vt
        scene.view_settings.look = old_lk
    bpy.data.images.remove(img)
    return path


def generate_textures(tex_dir: Path) -> dict[str, Path]:
    tex_dir.mkdir(parents=True, exist_ok=True)
    paths: dict[str, Path] = {}

    # 1. Stade mowed-turf pitch with exact FIFA 105x68 markings mapped inside [-56..56, -37..37]
    pw, ph = 1024, 680
    u_min, u_max = -56.0, 56.0
    v_min, v_max = -37.0, 37.0
    xs = np.linspace(u_min, u_max, pw, dtype=np.float32)
    zs = np.linspace(v_max, v_min, ph, dtype=np.float32)  # row 0 = +v top
    uu, vv = np.meshgrid(xs, zs)

    # Unmistakable alternating 5.5 m mowed grass stripes along U (length: 105 m)
    stripe_idx = np.floor((uu + 52.5) / 5.5).astype(np.int32)
    stripe_light = ((stripe_idx & 1) == 0).astype(np.float32)
    # Subtle cross-cut mow pattern
    cross_idx = np.floor((vv + 34.0) / 5.5).astype(np.int32)
    cross_band = ((cross_idx & 1) == 0).astype(np.float32)

    noise_fine = _fbm(ph, pw, 16, 24, 3, 101)
    noise_macro = _fbm(ph, pw, 4, 6, 2, 202)
    # Rich sunlit Alpine stadium turf: lush unmistakable light-emerald / rich-green alternating stripes
    base_r = 0.068 + 0.072 * stripe_light + 0.008 * cross_band + 0.018 * (noise_fine - 0.5) + 0.014 * (noise_macro - 0.5)
    base_g = 0.325 + 0.150 * stripe_light + 0.014 * cross_band + 0.028 * (noise_fine - 0.5) + 0.018 * (noise_macro - 0.5)
    base_b = 0.062 + 0.043 * stripe_light + 0.005 * cross_band + 0.012 * (noise_fine - 0.5)

    # Slight turf darkening/wear inside goalmouths & center spot
    wear_l = np.exp(-(((uu + 50.5) / 3.8) ** 2 + (vv / 5.5) ** 2))
    wear_r = np.exp(-(((uu - 50.5) / 3.8) ** 2 + (vv / 5.5) ** 2))
    wear_c = np.exp(-((uu / 3.5) ** 2 + (vv / 3.5) ** 2)) * 0.22
    wear = np.clip(wear_l + wear_r + wear_c, 0.0, 0.45)
    # Surround apron slightly darker rich emerald so mowed pitch stands out cleanly
    outside = ((np.abs(uu) > 52.6) | (np.abs(vv) > 34.1)).astype(np.float32)
    r = base_r * (1.0 - 0.18 * wear) + 0.11 * wear
    g = base_g * (1.0 - 0.20 * wear) + 0.11 * wear
    b = base_b * (1.0 - 0.16 * wear) + 0.05 * wear
    r = r * (1.0 - outside) + (0.058 + 0.012 * noise_fine) * outside
    g = g * (1.0 - outside) + (0.240 + 0.020 * noise_fine) * outside
    b = b * (1.0 - outside) + (0.052 + 0.010 * noise_fine) * outside

    pitch = np.stack([r, g, b], axis=-1)

    # Crisp bright white FIFA chalk lines (widened slightly so razor-clear from 150-250 m flight)
    lw = 0.28
    line_mask = np.zeros((ph, pw), dtype=np.float32)

    def add_line(cond):
        nonlocal line_mask
        line_mask = np.maximum(line_mask, cond.astype(np.float32))

    # Outer touchlines & goal lines
    add_line((np.abs(np.abs(uu) - 52.5) <= lw) & (np.abs(vv) <= 34.0 + lw))
    add_line((np.abs(np.abs(vv) - 34.0) <= lw) & (np.abs(uu) <= 52.5 + lw))
    # Halfway line + center circle (r=9.15) + center spot
    add_line((np.abs(uu) <= lw) & (np.abs(vv) <= 34.0))
    dc = np.sqrt(uu * uu + vv * vv)
    add_line(np.abs(dc - 9.15) <= lw)
    add_line(dc <= 0.54)
    # Penalty boxes (16.5m deep, 40.32m wide -> +-20.16)
    for sgn in (-1.0, 1.0):
        u_pen = sgn * 36.0
        add_line((np.abs(uu - u_pen) <= lw) & (np.abs(vv) <= 20.16 + lw))
        add_line((np.abs(np.abs(vv) - 20.16) <= lw) & (np.abs(uu - sgn * 44.25) <= 8.25 + lw))
        # Goal boxes (5.5m deep, 18.32m wide -> +-9.16)
        u_ga = sgn * 47.0
        add_line((np.abs(uu - u_ga) <= lw) & (np.abs(vv) <= 9.16 + lw))
        add_line((np.abs(np.abs(vv) - 9.16) <= lw) & (np.abs(uu - sgn * 49.75) <= 2.75 + lw))
        # Penalty spot (11m from goal line -> +-41.5) & arc (r=9.15 outside penalty area)
        dp = np.sqrt((uu - sgn * 41.5) ** 2 + vv ** 2)
        add_line(dp <= 0.46)
        outside_pen = (sgn * uu) < 36.0
        add_line((np.abs(dp - 9.15) <= lw) & outside_pen)
    # Corner arcs (r=1.0)
    for su in (-1.0, 1.0):
        for sv in (-1.0, 1.0):
            dcor = np.sqrt((uu - su * 52.5) ** 2 + (vv - sv * 34.0) ** 2)
            add_line((np.abs(dcor - 1.0) <= lw) & (np.abs(uu) <= 52.5) & (np.abs(vv) <= 34.0))

    chalk = np.array([0.98, 0.98, 0.96], dtype=np.float32)
    pitch = pitch * (1.0 - line_mask[..., None]) + chalk * line_mask[..., None]
    paths["pitch"] = _save_tex(tex_dir / "stade_pitch_albedo.jpg", pitch, "JPEG", 86)

    # 2. Architectural cast-in-place board-formed concrete
    cw, ch = 512, 512
    cn1 = _fbm(ch, cw, 6, 6, 4, 303)
    cn2 = _tile_noise(ch, cw, 64, 4, 309)  # horizontal formwork boards
    yy = np.arange(ch, dtype=np.float32)[:, None]
    xx = np.arange(cw, dtype=np.float32)[None, :]
    seam_h = ((yy.astype(np.int32) % 64) < 2).astype(np.float32)
    seam_v = ((xx.astype(np.int32) % 128) < 2).astype(np.float32)
    base_c = 0.56 + 0.14 * (cn1 - 0.5) + 0.04 * (cn2 - 0.5) - 0.13 * np.maximum(seam_h, seam_v)
    # Tie-rod dimples
    tie = (((yy.astype(np.int32) % 64) >= 30) & ((yy.astype(np.int32) % 64) <= 33) &
           ((xx.astype(np.int32) % 64) >= 30) & ((xx.astype(np.int32) % 64) <= 33)).astype(np.float32)
    base_c -= 0.14 * tie
    conc = np.stack([base_c * 1.01, base_c * 0.99, base_c * 0.94], axis=-1)
    paths["concrete"] = _save_tex(tex_dir / "stade_concrete_albedo.jpg", conc, "JPEG", 84)

    # 3. Matte architectural coated-steel standing-seam roof/soffit (anti-moiré broad panels)
    rw, rh = 256, 256
    rx = np.arange(rw, dtype=np.float32)[None, :]
    # Low-frequency 4-panel standing-seam rhythm (no sub-pixel corrugation shimmer in flight)
    panel_phase = (rx % 64.0) / 64.0
    broad_tone = 0.5 + 0.5 * np.sin(rx * (2.0 * math.pi * 4.0 / rw))
    rn = _fbm(rh, rw, 4, 4, 3, 404)
    cv = 0.41 + 0.024 * broad_tone + 0.042 * (rn - 0.5)
    # Soft wide feathered standing-seam joints (no razor 1px aliasing lines)
    seam_dist = np.minimum(panel_phase, 1.0 - panel_phase) * 64.0
    pseam = np.exp(-((seam_dist / 2.2) ** 2)).astype(np.float32)
    cv -= 0.050 * pseam
    corr = np.stack([cv * 0.95, cv * 0.99, cv * 1.05], axis=-1)
    paths["corrugated"] = _save_tex(tex_dir / "stade_corrugated_albedo.jpg", corr, "JPEG", 84)

    # 4. Perimeter LED sponsor adboards ribbon (Valais red, white, slate, amber)
    aw, ah = 1024, 96
    ad = np.zeros((ah, aw, 3), dtype=np.float32)
    panels = [
        ((0.68, 0.07, 0.09), (0.96, 0.95, 0.92), "FC SION"),
        ((0.92, 0.91, 0.88), (0.68, 0.07, 0.09), "VALAIS"),
        ((0.09, 0.11, 0.15), (0.95, 0.72, 0.12), "TOURBILLON"),
        ((0.68, 0.07, 0.09), (0.96, 0.95, 0.92), "SION 1909"),
    ]
    pw_seg = aw // len(panels)
    for idx, (bg, fg, label) in enumerate(panels):
        x0, x1 = idx * pw_seg, (idx + 1) * pw_seg
        ad[:, x0:x1] = bg
        ad[:, x0:x0 + 4] = (0.06, 0.06, 0.07)
        ad[:5, x0:x1] = fg
        ad[-5:, x0:x1] = fg
        draw_text_centered(ad, label, ah // 2, 4, fg, xc=(x0 + x1) // 2)
    paths["adboards"] = _save_tex(tex_dir / "stade_adboards_albedo.jpg", ad, "JPEG", 86)

    # 5. Stand fascia banner: STADE DE TOURBILLON - FC SION
    fw, fh = 1024, 96
    fascia = np.full((fh, fw, 3), (0.66, 0.07, 0.08), dtype=np.float32)
    fascia[:10, :] = (0.95, 0.94, 0.91)
    fascia[-10:, :] = (0.95, 0.94, 0.91)
    # Small white Swiss/Valais accent blocks left & right
    fascia[20:76, 26:82] = (0.95, 0.94, 0.91)
    fascia[30:66, 48:60] = (0.66, 0.07, 0.08)
    fascia[42:54, 36:72] = (0.66, 0.07, 0.08)
    fascia[20:76, fw - 82:fw - 26] = (0.95, 0.94, 0.91)
    fascia[30:66, fw - 60:fw - 48] = (0.66, 0.07, 0.08)
    fascia[42:54, fw - 72:fw - 36] = (0.66, 0.07, 0.08)
    draw_text_centered(fascia, "STADE DE TOURBILLON", fh // 2, 5, (0.97, 0.96, 0.94))
    paths["fascia"] = _save_tex(tex_dir / "stade_fascia_albedo.jpg", fascia, "JPEG", 88)

    # 6. High-contrast Stadium LED Scoreboard (crisp legibility at 150 m in bright daylight)
    sw, sh = 1024, 512
    sb = np.full((sh, sw, 3), (0.014, 0.016, 0.022), dtype=np.float32)
    # Bold Valais red outer frame bezel accent
    sb[:16, :] = (0.82, 0.05, 0.07)
    sb[-16:, :] = (0.82, 0.05, 0.07)
    sb[:, :14] = (0.82, 0.05, 0.07)
    sb[:, -14:] = (0.82, 0.05, 0.07)
    # Crisp dark header bar
    sb[16:106, 14:-14] = (0.64, 0.05, 0.07)
    sb[106:114, 14:-14] = (0.98, 0.97, 0.94)
    draw_text_centered(sb, "STADE DE TOURBILLON", 61, 6, (0.99, 0.99, 0.97))
    # Subtle vertical divider line & high-contrast team names
    sb[132:260, sw // 2 - 4:sw // 2 + 4] = (0.28, 0.30, 0.34)
    draw_text_centered(sb, "SION", 196, 11, (1.00, 0.24, 0.18), xc=265)
    draw_text_centered(sb, "VALAIS", 196, 10, (0.98, 0.98, 0.96), xc=758)
    # Oversized high-contrast amber/gold LED score + crisp bright match clock
    draw_text_centered(sb, "2 - 0", 322, 20, (1.00, 0.88, 0.12))
    sb[404:410, 180:-180] = (0.35, 0.36, 0.40)
    draw_text_centered(sb, "74:12", 450, 8, (0.96, 0.98, 0.86))
    # Very subtle LED matrix scanline texture (no brightness loss)
    led_y = ((np.arange(sh) % 4) == 0).astype(np.float32)[:, None, None]
    sb *= (1.0 - 0.06 * led_y)
    paths["scoreboard"] = _save_tex(tex_dir / "stade_scoreboard_albedo.jpg", sb, "JPEG", 82)

    # 7. Ronquoz container corrugated steel (Swiss blue & oxide rust; plain roof/rib texture too)
    for key, base_col, wear_col, code_txt, seed in [
        ("cont_blue", (0.10, 0.24, 0.42), (0.30, 0.17, 0.10), "CH-40", 505),
        ("cont_rust", (0.44, 0.15, 0.09), (0.25, 0.10, 0.06), "VS-20", 606),
    ]:
        kw, kh = 512, 256
        kx = np.arange(kw, dtype=np.float32)[None, :]
        ky = np.arange(kh, dtype=np.float32)[:, None]
        rib_k = 0.5 + 0.5 * np.sin(kx * (2.0 * math.pi * 26.0 / kw))
        kn = _fbm(kh, kw, 8, 12, 3, seed)
        rust_mask = np.clip((kn - 0.56) * 3.0 + (ky / kh) * 0.22, 0.0, 0.65)
        img_k = np.zeros((kh, kw, 3), dtype=np.float32)
        for c in range(3):
            img_k[..., c] = base_col[c] * (1.0 - rust_mask) + wear_col[c] * rust_mask
        img_k *= (0.76 + 0.30 * rib_k[..., None] + 0.10 * (kn[..., None] - 0.5))
        img_k[:18, :] *= 0.72
        img_k[-20:, :] *= 0.62
        paths[f"{key}_plain"] = _save_tex(tex_dir / f"rq_{key}_plain.jpg", img_k.copy(), "JPEG", 82)
        draw_text(img_k, code_txt, 36, 38, 4, (0.92, 0.91, 0.88))
        paths[key] = _save_tex(tex_dir / f"rq_{key}.jpg", img_k, "JPEG", 82)

    # 8. Galvanized silo rings
    gw, gh = 256, 256
    gn = _fbm(gh, gw, 8, 8, 3, 707)
    gy = np.arange(gh, dtype=np.float32)[:, None]
    seam_ring = ((gy.astype(np.int32) % 42) < 3).astype(np.float32)
    gv = 0.64 + 0.12 * (gn - 0.5) - 0.16 * seam_ring
    galv = np.stack([gv * 0.97, gv * 1.00, gv * 1.04], axis=-1)
    paths["galv_silo"] = _save_tex(tex_dir / "rq_galv_silo.jpg", galv, "JPEG", 82)

    # 9. Wooden crate planks
    ww, wh = 256, 256
    wn = _fbm(wh, ww, 4, 24, 3, 808)
    wy = np.arange(wh, dtype=np.float32)[:, None]
    plank_seam = ((wy.astype(np.int32) % 32) < 2).astype(np.float32)
    plank_tone = (((wy.astype(np.int32) // 32) % 3) - 1) * 0.04
    wr = 0.54 + 0.12 * (wn - 0.5) + plank_tone - 0.22 * plank_seam
    wg = 0.40 + 0.10 * (wn - 0.5) + plank_tone * 0.8 - 0.18 * plank_seam
    wb = 0.24 + 0.06 * (wn - 0.5) + plank_tone * 0.5 - 0.12 * plank_seam
    paths["wood_crate"] = _save_tex(tex_dir / "rq_wood_crate.jpg", np.stack([wr, wg, wb], axis=-1), "JPEG", 82)

    return paths


# ---------------------------------------------------------------------------
# Material Factory
# ---------------------------------------------------------------------------
def _srgb_to_lin(c: float) -> float:
    return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4


def make_materials(tex_paths: dict[str, Path]) -> dict[str, bpy.types.Material]:
    mats: dict[str, bpy.types.Material] = {}

    def solid_mat(name: str, srgb: tuple[float, float, float], metallic=0.0, roughness=0.7, emit=0.0, alpha=1.0):
        mat = bpy.data.materials.get(name) or bpy.data.materials.new(name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        nt = mat.node_tree
        nt.nodes.clear()
        out = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
        lin = (_srgb_to_lin(srgb[0]), _srgb_to_lin(srgb[1]), _srgb_to_lin(srgb[2]), 1.0)
        bsdf.inputs["Base Color"].default_value = lin
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        if alpha < 0.999:
            bsdf.inputs["Alpha"].default_value = alpha
            if hasattr(mat, "surface_render_method"):
                mat.surface_render_method = "BLENDED"
        if emit > 0.0 and "Emission Color" in bsdf.inputs:
            bsdf.inputs["Emission Color"].default_value = lin
            bsdf.inputs["Emission Strength"].default_value = emit
        mats[name] = mat

    def tex_mat(name: str, path: Path, metallic=0.0, roughness=0.78, emit_strength=0.0):
        mat = bpy.data.materials.get(name) or bpy.data.materials.new(name)
        mat.use_nodes = True
        mat.use_backface_culling = True
        nt = mat.node_tree
        nt.nodes.clear()
        out = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        tex = nt.nodes.new("ShaderNodeTexImage")
        img = bpy.data.images.load(str(path), check_existing=True)
        img.pack()
        tex.image = img
        nt.links.new(tex.outputs["Color"], bsdf.inputs["Base Color"])
        bsdf.inputs["Metallic"].default_value = metallic
        bsdf.inputs["Roughness"].default_value = roughness
        if emit_strength > 0.0 and "Emission Color" in bsdf.inputs:
            nt.links.new(tex.outputs["Color"], bsdf.inputs["Emission Color"])
            bsdf.inputs["Emission Strength"].default_value = emit_strength
        nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
        mats[name] = mat

    # Textured materials
    tex_mat("pitch_turf", tex_paths["pitch"], metallic=0.0, roughness=0.93)
    tex_mat("concrete_tex", tex_paths["concrete"], metallic=0.02, roughness=0.88)
    tex_mat("roof_corrugated", tex_paths["corrugated"], metallic=0.14, roughness=0.80)
    tex_mat("adboards_tex", tex_paths["adboards"], metallic=0.05, roughness=0.42, emit_strength=0.18)
    tex_mat("fascia_tex", tex_paths["fascia"], metallic=0.08, roughness=0.44)
    tex_mat("scoreboard_tex", tex_paths["scoreboard"], metallic=0.0, roughness=0.88, emit_strength=1.15)
    tex_mat("cont_blue", tex_paths["cont_blue"], metallic=0.45, roughness=0.58)
    tex_mat("cont_blue_plain", tex_paths["cont_blue_plain"], metallic=0.45, roughness=0.58)
    tex_mat("cont_rust", tex_paths["cont_rust"], metallic=0.42, roughness=0.68)
    tex_mat("cont_rust_plain", tex_paths["cont_rust_plain"], metallic=0.42, roughness=0.68)
    tex_mat("galv_silo", tex_paths["galv_silo"], metallic=0.82, roughness=0.38)
    tex_mat("wood_crate", tex_paths["wood_crate"], metallic=0.0, roughness=0.86)

    # Solid architectural & prop materials (rich saturation tuned for AgX outdoor sun)
    solid_mat("valais_red", (0.58, 0.048, 0.052), metallic=0.08, roughness=0.52)
    solid_mat("seat_white", (0.91, 0.90, 0.87), metallic=0.04, roughness=0.48)
    solid_mat("concrete_dark", (0.30, 0.29, 0.27), metallic=0.02, roughness=0.90)
    solid_mat("concrete_light", (0.60, 0.59, 0.55), metallic=0.02, roughness=0.84)
    solid_mat("riser_shadow", (0.19, 0.20, 0.22), metallic=0.0, roughness=0.92)
    solid_mat("aisle_concrete", (0.64, 0.65, 0.66), metallic=0.0, roughness=0.86)
    solid_mat("track_apron", (0.38, 0.14, 0.12), metallic=0.0, roughness=0.88)
    solid_mat("steel_dark", (0.14, 0.16, 0.19), metallic=0.55, roughness=0.62)
    solid_mat("steel_galv", (0.60, 0.63, 0.66), metallic=0.62, roughness=0.54)
    solid_mat("scoreboard_bezel", (0.03, 0.032, 0.04), metallic=0.10, roughness=0.88)
    solid_mat("glass_vip", (0.20, 0.34, 0.45), metallic=0.18, roughness=0.10, alpha=0.84)
    solid_mat("glass_canopy", (0.48, 0.64, 0.74), metallic=0.05, roughness=0.14, alpha=0.62)
    solid_mat("goal_white", (0.98, 0.98, 0.96), metallic=0.12, roughness=0.28)
    solid_mat("net_cord", (0.94, 0.94, 0.92), metallic=0.0, roughness=0.72)
    solid_mat("safety_yellow", (0.82, 0.52, 0.025), metallic=0.10, roughness=0.36)
    solid_mat("drum_blue", (0.12, 0.30, 0.58), metallic=0.45, roughness=0.42)
    solid_mat("rubber_tire", (0.09, 0.09, 0.10), metallic=0.02, roughness=0.86)
    solid_mat("wood_deck", (0.44, 0.32, 0.20), metallic=0.0, roughness=0.88)
    solid_mat("lamp_white", (0.98, 0.95, 0.86), metallic=0.0, roughness=0.22, emit=1.5)
    return mats


# ---------------------------------------------------------------------------
# Closed 2-Manifold MeshBuilder (metric UVs + exact world transforms)
# ---------------------------------------------------------------------------
class MeshBuilder:
    def __init__(self, name: str, mats: dict[str, bpy.types.Material], world_xf=None):
        self.name = name
        self.mats = mats
        self.world_xf = world_xf  # optional callable (x, y, z) -> (gx, gy, gz)
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        self.mat_order: list[str] = []
        self.mat_idx_map: dict[str, int] = {}

    def _mat_idx(self, mat_name: str) -> int:
        idx = self.mat_idx_map.get(mat_name)
        if idx is None:
            idx = len(self.mat_order)
            self.mat_order.append(mat_name)
            self.mat_idx_map[mat_name] = idx
        return idx

    def _xf(self, p: Sequence[float]) -> Vector:
        if self.world_xf is not None:
            q = self.world_xf(float(p[0]), float(p[1]), float(p[2]))
            return Vector((float(q[0]), float(q[1]), float(q[2])))
        return Vector((float(p[0]), float(p[1]), float(p[2])))

    @staticmethod
    def _signed_vol(faces_pts: list[list[Vector]]) -> float:
        vol = 0.0
        for pts in faces_pts:
            p0 = pts[0]
            for i in range(1, len(pts) - 1):
                vol += p0.dot(pts[i].cross(pts[i + 1])) / 6.0
        return vol

    def add_polyhedron(
        self,
        verts_local: list[Sequence[float]],
        faces_idx: list[tuple[int, ...]],
        mat: str | list[str],
        face_uvs: list[list[tuple[float, float]]] | None = None,
        uv_scale: float = 0.25,
        smooth: bool = False,
    ):
        vg = [self._xf(p) for p in verts_local]
        fpts = [[vg[i] for i in f] for f in faces_idx]
        flip = self._signed_vol(fpts) < 0.0
        bverts = [self.bm.verts.new(g2b(p)) for p in vg]
        for fi, idxs in enumerate(faces_idx):
            mname = mat[fi] if isinstance(mat, list) else mat
            mi = self._mat_idx(mname)
            if flip:
                idxs_use = tuple(reversed(idxs))
                uvs_use = list(reversed(face_uvs[fi])) if face_uvs else None
            else:
                idxs_use = idxs
                uvs_use = face_uvs[fi] if face_uvs else None
            try:
                f = self.bm.faces.new([bverts[i] for i in idxs_use])
            except ValueError:
                continue
            f.material_index = mi
            f.smooth = smooth
            if uvs_use is not None:
                for loop, uv in zip(f.loops, uvs_use):
                    loop[self.uv_layer].uv = uv
            else:
                # Local metric box-projection UVs
                pts = [Vector((float(verts_local[i][0]), float(verts_local[i][1]), float(verts_local[i][2]))) for i in idxs_use]
                n = Vector((0.0, 0.0, 0.0))
                for k in range(len(pts)):
                    p0, p1 = pts[k], pts[(k + 1) % len(pts)]
                    n.x += (p0.y - p1.y) * (p0.z + p1.z)
                    n.y += (p0.z - p1.z) * (p0.x + p1.x)
                    n.z += (p0.x - p1.x) * (p0.y + p1.y)
                ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
                for loop, pt in zip(f.loops, pts):
                    if ay >= ax and ay >= az:
                        loop[self.uv_layer].uv = (pt.x * uv_scale, pt.z * uv_scale)
                    elif ax >= az:
                        loop[self.uv_layer].uv = (pt.z * uv_scale, pt.y * uv_scale)
                    else:
                        loop[self.uv_layer].uv = (pt.x * uv_scale, pt.y * uv_scale)

    def add_box(
        self,
        x0: float, y0: float, z0: float,
        x1: float, y1: float, z1: float,
        mat: str | list[str],
        uv_scale: float = 0.25,
        face_uvs: list[list[tuple[float, float]]] | None = None,
    ):
        if x1 <= x0 + 1e-5 or y1 <= y0 + 1e-5 or z1 <= z0 + 1e-5:
            return
        verts = [
            (x0, y0, z0), (x1, y0, z0), (x1, y1, z0), (x0, y1, z0),
            (x0, y0, z1), (x1, y0, z1), (x1, y1, z1), (x0, y1, z1),
        ]
        # Face order: -Z, +Z, -Y, +Y, -X, +X
        faces = [
            (0, 3, 2, 1),
            (4, 5, 6, 7),
            (0, 1, 5, 4),
            (3, 7, 6, 2),
            (0, 4, 7, 3),
            (1, 2, 6, 5),
        ]
        self.add_polyhedron(verts, faces, mat, face_uvs=face_uvs, uv_scale=uv_scale)

    def add_textured_quad_box(
        self,
        x0: float, y0: float, z0: float,
        x1: float, y1: float, z1: float,
        face_mat: str, body_mat: str,
        face: str = "+Y",
        uv_rect: tuple[float, float, float, float] = (0.0, 0.0, 1.0, 1.0),
    ):
        """Box where one named face carries un-mirrored world-oriented planar UV mapping.

        Computes screen-right = up x outward_normal in REAL world glTF space so signage/text
        is mathematically guaranteed to read left-to-right regardless of stand/pitch rotation.
        """
        u0, v0, u1, v1 = uv_rect
        f_names = ["-Z", "+Z", "-Y", "+Y", "-X", "+X"]
        verts = [
            (x0, y0, z0), (x1, y0, z0), (x1, y1, z0), (x0, y1, z0),
            (x0, y0, z1), (x1, y0, z1), (x1, y1, z1), (x0, y1, z1),
        ]
        faces = [
            (0, 3, 2, 1),  # -Z
            (4, 5, 6, 7),  # +Z
            (0, 1, 5, 4),  # -Y
            (3, 7, 6, 2),  # +Y
            (0, 4, 7, 3),  # -X
            (1, 2, 6, 5),  # +X
        ]
        mats = [face_mat if fn == face else body_mat for fn in f_names]
        # Default fallback UVs
        uvs_per_face = [[(u0, v0), (u1, v0), (u1, v1), (u0, v1)] for _ in f_names]
        fi = f_names.index(face)
        if face == "+Y":
            # Pitch top: keep exact (u along X, v along Z) matching pitch_turf orientation
            uvs_per_face[fi] = [(u0, v1), (u0, v0), (u1, v0), (u1, v1)]
        else:
            # Vertical signage face: compute exact outward normal in world glTF space
            v_local = [verts[idx] for idx in faces[fi]]
            v_world = [self._xf(p) for p in v_local]
            c_world = sum(v_world, Vector((0.0, 0.0, 0.0))) * 0.25
            box_c = sum((self._xf(p) for p in verts), Vector((0.0, 0.0, 0.0))) * 0.125
            n_out = (c_world - box_c)
            n_out.y = 0.0
            if n_out.length_squared < 1e-8:
                n_out = Vector((0.0, 0.0, 1.0))
            n_out.normalize()
            # Viewer looking AT face (direction = -n_out): screen-right = up x (-n_out) = n_out x up?
            # Verify: glTF (+X east, +Y up, +Z south). Viewer looking -Z (north) at +Z face:
            # n_out = (0,0,+1), up = (0,1,0). Viewer's RIGHT is +X!
            # (0,1,0) x (0,0,+1) = (+1, 0, 0) = +X! EXACTLY up x n_out!
            up_w = Vector((0.0, 1.0, 0.0))
            right_w = up_w.cross(n_out).normalized()
            rs = [(p - c_world).dot(right_w) for p in v_world]
            ys = [p.y for p in v_world]
            rmin, rmax = min(rs), max(rs)
            ymin, ymax = min(ys), max(ys)
            rspan = max(rmax - rmin, 1e-5)
            yspan = max(ymax - ymin, 1e-5)
            uvs_per_face[fi] = [
                (u0 + (rv - rmin) / rspan * (u1 - u0), v0 + (yv - ymin) / yspan * (v1 - v0))
                for rv, yv in zip(rs, ys)
            ]
        self.add_box(x0, y0, z0, x1, y1, z1, mats, face_uvs=uvs_per_face)

    def add_beam(self, p0: Sequence[float], p1: Sequence[float], w: float, h: float, mat: str, uv_scale: float = 0.25):
        a = Vector((float(p0[0]), float(p0[1]), float(p0[2])))
        b = Vector((float(p1[0]), float(p1[1]), float(p1[2])))
        d = b - a
        ln = d.length
        if ln < 1e-4:
            return
        fwd = d / ln
        up_ref = Vector((0.0, 1.0, 0.0)) if abs(fwd.y) < 0.94 else Vector((1.0, 0.0, 0.0))
        right = fwd.cross(up_ref).normalized()
        up = right.cross(fwd).normalized()
        hw, hh = w * 0.5, h * 0.5
        verts = []
        for end in (a, b):
            verts.extend([
                end - right * hw - up * hh,
                end + right * hw - up * hh,
                end + right * hw + up * hh,
                end - right * hw + up * hh,
            ])
        faces = [
            (0, 3, 2, 1), (4, 5, 6, 7),
            (0, 1, 5, 4), (1, 2, 6, 5), (2, 3, 7, 6), (3, 0, 4, 7),
        ]
        self.add_polyhedron(verts, faces, mat, uv_scale=uv_scale)

    def add_cylinder(
        self,
        center: Sequence[float],
        r_bot: float,
        r_top: float,
        h: float,
        segs: int,
        mat: str,
        axis: str = "Y",
        uv_scale: float = 0.35,
        smooth: bool = True,
    ):
        cx, cy, cz = float(center[0]), float(center[1]), float(center[2])
        verts = []
        for ring, r in enumerate((r_bot, r_top)):
            off = 0.0 if ring == 0 else h
            for i in range(segs):
                ang = (2.0 * math.pi * i) / segs
                ca, sa = math.cos(ang), math.sin(ang)
                if axis == "Y":
                    verts.append((cx + r * ca, cy + off, cz + r * sa))
                elif axis == "X":
                    verts.append((cx + off, cy + r * ca, cz + r * sa))
                else:
                    verts.append((cx + r * ca, cy + r * sa, cz + off))
        faces: list[tuple[int, ...]] = [
            tuple(reversed(range(segs))),
            tuple(range(segs, 2 * segs)),
        ]
        face_uvs: list[list[tuple[float, float]]] = [
            [(0.5 + 0.5 * math.cos(2 * math.pi * i / segs), 0.5 + 0.5 * math.sin(2 * math.pi * i / segs)) for i in reversed(range(segs))],
            [(0.5 + 0.5 * math.cos(2 * math.pi * i / segs), 0.5 + 0.5 * math.sin(2 * math.pi * i / segs)) for i in range(segs)],
        ]
        for i in range(segs):
            j = (i + 1) % segs
            faces.append((i, j, segs + j, segs + i))
            u0 = i / segs
            u1 = (i + 1) / segs
            face_uvs.append([(u0, 0.0), (u1, 0.0), (u1, h * uv_scale), (u0, h * uv_scale)])
        self.add_polyhedron(verts, faces, mat, face_uvs=face_uvs, smooth=smooth)

    def add_sloped_slab(
        self,
        p0: tuple[float, float],
        p1: tuple[float, float],
        p2: tuple[float, float],
        p3: tuple[float, float],
        y0_bot: float, y0_top: float,
        y1_bot: float, y1_top: float,
        mat_top: str, mat_bot: str, mat_side: str,
        uv_scale: float = 0.18,
    ):
        """Quad slab sloping from edge (p0,p1) at y0 to edge (p3,p2) at y1."""
        verts = [
            (p0[0], y0_bot, p0[1]), (p1[0], y0_bot, p1[1]),
            (p2[0], y1_bot, p2[1]), (p3[0], y1_bot, p3[1]),
            (p0[0], y0_top, p0[1]), (p1[0], y0_top, p1[1]),
            (p2[0], y1_top, p2[1]), (p3[0], y1_top, p3[1]),
        ]
        faces = [
            (0, 3, 2, 1),  # bot
            (4, 5, 6, 7),  # top
            (0, 1, 5, 4),
            (1, 2, 6, 5),
            (2, 3, 7, 6),
            (3, 0, 4, 7),
        ]
        mats = [mat_bot, mat_top, mat_side, mat_side, mat_side, mat_side]
        self.add_polyhedron(verts, faces, mats, uv_scale=uv_scale)

    def finalize(self) -> bpy.types.Object:
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces)
        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for mname in self.mat_order:
            mesh.materials.append(self.mats[mname])
        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.collection.objects.link(obj)
        return obj


def export_glb(obj: bpy.types.Object, out_path: Path) -> tuple[int, int]:
    bpy.ops.object.select_all(action="DESELECT")
    obj.select_set(True)
    bpy.context.view_layer.objects.active = obj
    out_path.parent.mkdir(parents=True, exist_ok=True)
    bpy.ops.export_scene.gltf(
        filepath=str(out_path),
        export_format="GLB",
        use_selection=True,
        export_yup=True,
        export_apply=True,
        export_texcoords=True,
        export_normals=True,
        export_materials="EXPORT",
        export_image_format="AUTO",
        export_draco_mesh_compression_enable=False,
    )
    tris = sum(max(0, len(p.vertices) - 2) for p in obj.data.polygons)
    return out_path.stat().st_size, tris


# ---------------------------------------------------------------------------
# STADE DE TOURBILLON BUILDERS
# ---------------------------------------------------------------------------
def build_stade_pitch(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    mb = MeshBuilder("stade_pitch_and_field", mats, world_xf=stade_local_to_world_rel)

    # Outer concrete base slab + skirt to -2.25m (4.0m world, prevents floating on low DTM edges)
    mb.add_box(-62.5, -2.25, -44.5, 62.5, 0.24, 44.5, "concrete_dark", uv_scale=0.10)
    # Valais red-slate athletic/run-off track apron surrounding the mowed pitch
    mb.add_box(-60.5, 0.24, -41.5, 60.5, 0.29, 41.5, "track_apron", uv_scale=0.15)

    # Striped mowed turf FIFA pitch (105x68 inside [-56..56, -37..37])
    mb.add_textured_quad_box(
        -56.0, 0.29, -37.0, 56.0, 0.34, 37.0,
        face_mat="pitch_turf", body_mat="concrete_dark", face="+Y",
        uv_rect=(0.0, 0.0, 1.0, 1.0),
    )

    # Goalposts + clearly visible real 3D netted back frames at u = +-52.5
    py = 0.34
    for sgn in (-1.0, 1.0):
        ux = sgn * 52.5
        bx = sgn * 54.7  # 2.2m deep net
        # Posts (7.32m wide -> z in [-3.66, 3.66], height 2.44m, thickened for aerial readability)
        for sz in (-3.66, 3.66):
            mb.add_beam((ux, py, sz), (ux, py + 2.48, sz), 0.22, 0.22, "goal_white")
            # Back stanchions & base bar in crisp white
            mb.add_beam((ux, py + 2.44, sz), (bx, py + 2.34, sz), 0.12, 0.12, "goal_white")
            mb.add_beam((bx, py + 2.34, sz), (bx, py, sz), 0.12, 0.12, "goal_white")
            mb.add_beam((ux, py, sz), (bx, py, sz), 0.12, 0.12, "goal_white")
        # Crossbar + rear top/bottom bars
        mb.add_beam((ux, py + 2.46, -3.77), (ux, py + 2.46, 3.77), 0.22, 0.22, "goal_white")
        mb.add_beam((bx, py + 2.34, -3.66), (bx, py + 2.34, 3.66), 0.11, 0.11, "goal_white")
        mb.add_beam((bx, py, -3.66), (bx, py, 3.66), 0.11, 0.11, "goal_white")
        # Real 3D cord net thickened for crisp silhouette at Hornet altitude (zero alpha sorting glitches)
        for nz in np.linspace(-3.3, 3.3, 9):
            mb.add_beam((bx, py + 0.04, float(nz)), (bx, py + 2.32, float(nz)), 0.058, 0.058, "net_cord")
            mb.add_beam((ux, py + 2.44, float(nz)), (bx, py + 2.34, float(nz)), 0.055, 0.055, "net_cord")
        for ny in (0.58, 1.16, 1.74, 2.22):
            mb.add_beam((bx, py + ny, -3.66), (bx, py + ny, 3.66), 0.052, 0.052, "net_cord")
            for sz in (-3.66, 3.66):
                mb.add_beam((ux, py + ny, sz), (bx, py + ny, sz), 0.052, 0.052, "net_cord")

    # 4 Corner Flags
    for su in (-1.0, 1.0):
        for sv in (-1.0, 1.0):
            fu, fv = su * 52.5, sv * 34.0
            mb.add_cylinder((fu, py, fv), 0.04, 0.035, 1.55, 6, "safety_yellow")
            mb.add_box(fu, py + 1.18, fv - 0.02, fu + 0.42 * (-su), py + 1.52, fv + 0.02, "valais_red") if su > 0 else \
                mb.add_box(fu, py + 1.18, fv - 0.02, fu + 0.42, py + 1.52, fv + 0.02, "valais_red")

    # Perimeter LED advertising boards (4 sides, leaving gap for North tunnel & dugouts)
    def add_ad_run_u(u0: float, u1: float, v_pos: float, face: str):
        seg_len = 24.0
        cur = u0
        while cur < u1 - 0.5:
            nxt = min(u1, cur + seg_len)
            mb.add_textured_quad_box(
                cur, 0.29, v_pos - 0.16, nxt, 1.32, v_pos + 0.16,
                face_mat="adboards_tex", body_mat="steel_dark", face=face,
                uv_rect=(0.0, 0.0, (nxt - cur) / seg_len, 1.0),
            )
            cur = nxt

    def add_ad_run_v(v0: float, v1: float, u_pos: float, face: str):
        seg_len = 24.0
        cur = v0
        while cur < v1 - 0.5:
            nxt = min(v1, cur + seg_len)
            mb.add_textured_quad_box(
                u_pos - 0.16, 0.29, cur, u_pos + 0.16, 1.32, nxt,
                face_mat="adboards_tex", body_mat="steel_dark", face=face,
                uv_rect=(0.0, 0.0, (nxt - cur) / seg_len, 1.0),
            )
            cur = nxt

    # Note: pitch faces inward toward (0,0)
    add_ad_run_u(-55.5, -21.0, 36.6, "-Z")   # North left of dugout
    add_ad_run_u(21.0, 55.5, 36.6, "-Z")     # North right of dugout
    add_ad_run_u(-55.5, 55.5, -36.6, "+Z")   # South sideline
    add_ad_run_v(-35.5, 35.5, -56.4, "+X")   # West goal end
    add_ad_run_v(-35.5, 35.5, 56.4, "-X")    # East goal end

    # 2 Team Dugout Shelters + central player tunnel canopy along Tribune Nord (v=+37.6..40.2)
    for uc in (-13.0, 13.0):
        mb.add_box(uc - 4.4, 0.28, 37.6, uc + 4.4, 0.42, 40.0, "concrete_light")
        # Back wall & curved side glazing frames
        mb.add_box(uc - 4.3, 0.42, 39.75, uc + 4.3, 2.25, 39.95, "glass_canopy")
        mb.add_box(uc - 4.35, 0.42, 37.65, uc - 4.18, 2.10, 39.95, "glass_canopy")
        mb.add_box(uc + 4.18, 0.42, 37.65, uc + 4.35, 2.10, 39.95, "glass_canopy")
        # Steel arched ribs & sloped canopy roof
        for ru in (uc - 4.3, uc - 1.4, uc + 1.4, uc + 4.3):
            mb.add_box(ru - 0.06, 0.42, 39.72, ru + 0.06, 2.38, 39.98, "steel_dark")
        mb.add_sloped_slab(
            (uc - 4.45, 37.55), (uc + 4.45, 37.55), (uc + 4.45, 40.05), (uc - 4.45, 40.05),
            2.12, 2.20, 2.34, 2.42, "glass_canopy", "glass_canopy", "steel_dark",
        )
        # Red & white seat bench inside dugout
        for bi in range(8):
            bx = uc - 3.5 + bi * 1.0
            mat_s = "valais_red" if bi % 2 == 0 else "seat_white"
            mb.add_box(bx - 0.35, 0.68, 39.05, bx + 0.35, 0.80, 39.55, mat_s)
            mb.add_box(bx - 0.35, 0.80, 39.46, bx + 0.35, 1.32, 39.58, mat_s)

    # Central player tunnel hood
    mb.add_box(-3.2, 0.28, 37.8, 3.2, 2.65, 41.7, "valais_red")
    mb.add_box(-2.4, 0.28, 37.7, 2.4, 2.25, 41.6, "concrete_dark")

    return mb.finalize()


def _build_tribune_geometry(
    name: str,
    mats: dict[str, bpy.types.Material],
    length: float,
    depth: float,
    n_tiers: int,
    y_front: float,
    y_back: float,
    roof_y_rear: float,
    roof_y_front: float,
    roof_overhang: float,
    n_trusses: int,
    n_aisles: int,
    map_stand_to_pitch,  # (s along length, y, d from pitch-front to rear) -> (u, y, v)
    seat_pattern: str = "stripes",  # "stripes" | "sion" | "kop"
    has_press_box: bool = False,
    has_scoreboard: bool = False,
    fascia_text: bool = True,
    uv_scale: float = 0.14,
) -> bpy.types.Object:
    """Generic high-craft Swiss football stand builder mapped into exact RCGA stand footprints."""
    mb = MeshBuilder(name, mats, world_xf=lambda s, y, d: stade_local_to_world_rel(*map_stand_to_pitch(s, y, d)))
    hl = length * 0.5
    deck_d = depth - 1.8

    # 1. Ground concrete concourse plinth + skirt to -2.25m (4.0m world)
    mb.add_box(-hl, -2.25, 0.0, hl, 0.40, depth, "concrete_dark", uv_scale=0.10)
    # Front pitch-side low concrete parapet wall + safety rail
    mb.add_box(-hl, 0.40, -0.15, hl, y_front + 0.35, 0.45, "concrete_light", uv_scale=0.18)
    mb.add_box(-hl, y_front + 0.35, 0.08, hl, y_front + 0.45, 0.22, "valais_red")
    mb.add_box(-hl, y_front + 0.90, 0.08, hl, y_front + 0.98, 0.20, "steel_galv")

    # 2. Stepped seating bowl (dark riser shadow bands + recessed seat rows + contrasting grey concrete radial aisles)
    tier_d = deck_d / n_tiers
    tier_h = (y_back - y_front) / n_tiers
    aisle_half_w = 0.95
    aisle_positions = [(-hl + (i + 1) * length / (n_aisles + 1)) for i in range(n_aisles)]

    # Solid concrete under-bowl massing so rear/sides are completely watertight
    mb.add_sloped_slab(
        (-hl, 0.0), (hl, 0.0), (hl, deck_d + 0.2), (-hl, deck_d + 0.2),
        0.35, y_front, 0.35, y_back,
        "riser_shadow", "concrete_dark", "concrete_tex", uv_scale=0.14,
    )

    for ti in range(n_tiers):
        d0 = ti * tier_d
        d1 = (ti + 1) * tier_d
        y0 = y_front + ti * tier_h
        y1 = y0 + tier_h
        # Dark shadowed concrete step riser/tread so every single seating row pops sharply from the air
        mb.add_box(-hl, y0 - 0.05, d0, hl, y1, d1, "riser_shadow", uv_scale=0.22)
        # Seat row strips broken cleanly by radial aisles
        cuts = [-hl]
        for ax in aisle_positions:
            if ax - aisle_half_w > -hl and ax + aisle_half_w < hl:
                cuts.extend([ax - aisle_half_w, ax + aisle_half_w])
        cuts.append(hl)
        # Seat colors per tier & bay
        for bi in range(0, len(cuts), 2):
            s0, s1 = cuts[bi], cuts[bi + 1]
            if s1 - s0 < 0.8:
                continue
            mid_s = 0.5 * (s0 + s1)
            if seat_pattern == "sion":
                # Iconic red field with crisp white central mosaic band + accent stripes
                in_white_band = (6 <= ti <= 13) and (abs(mid_s) < length * 0.28) and ((ti in (6, 13)) or (int((mid_s + hl) / 6.0) % 2 == 0))
                mat_seat = "seat_white" if in_white_band else ("valais_red" if ti % 4 != 2 else "seat_white")
                if ti in (0, 1, n_tiers - 1):
                    mat_seat = "valais_red"
            elif seat_pattern == "kop":
                # Standing lower terrace + bold red/white striped upper
                if ti < 6:
                    mat_seat = "concrete_dark"
                else:
                    mat_seat = "valais_red" if (ti % 3 != 1) else "seat_white"
            else:
                mat_seat = "valais_red" if ((ti % 2 == 0) or (abs(mid_s) < 8.0 and ti > 4)) else "seat_white"
                if ti in (3, 10, n_tiers - 2):
                    mat_seat = "seat_white"
            if seat_pattern == "kop" and ti < 6:
                # Standing terrace concrete deck band + yellow crush barrier bar
                mb.add_box(s0 + 0.08, y1, d0 + 0.14, s1 - 0.08, y1 + 0.12, d1 - 0.12, "concrete_dark")
                if ti in (2, 4):
                    mb.add_box(s0 + 0.35, y1 + 0.78, d0 + 0.14, s1 - 0.35, y1 + 0.88, d0 + 0.26, "safety_yellow")
            else:
                # Leave exposed dark concrete legroom & riser shadow band at front & rear of each row
                d_seat0 = d0 + tier_d * 0.26
                d_seat1 = d0 + tier_d * 0.74
                mb.add_box(s0 + 0.14, y1, d_seat0, s1 - 0.14, y1 + 0.42, d_seat1, mat_seat)
        # Contrasting grey concrete radial aisle staircases (safety yellow landing nosing every 3rd step)
        for ax in aisle_positions:
            if ax - aisle_half_w > -hl and ax + aisle_half_w < hl:
                mb.add_box(ax - aisle_half_w + 0.06, y1, d0 + 0.02, ax + aisle_half_w - 0.06, y1 + 0.16, d1, "aisle_concrete")
                if ti % 3 == 0 or ti == n_tiers - 1:
                    mb.add_box(ax - aisle_half_w + 0.08, y1 + 0.16, d0 + 0.03, ax + aisle_half_w - 0.08, y1 + 0.20, d0 + 0.18, "safety_yellow")

    # 3. Rear concrete concourse wall, structural piers, red cladding ribbon, and glazed entrances
    mb.add_box(-hl, 0.35, deck_d, hl, y_back + 0.35, depth - 0.35, "concrete_tex", uv_scale=0.14)
    # Architectural red upper cladding band on exterior back wall
    mb.add_box(-hl - 0.08, y_back - 1.2, depth - 0.42, hl + 0.08, y_back + 0.55, depth + 0.06, "valais_red")
    # Dark glazed entrance bays on ground exterior concourse
    bay_w = length / max(1, (n_trusses - 1))
    for i in range(n_trusses - 1):
        bx0 = -hl + i * bay_w + 1.2
        bx1 = -hl + (i + 1) * bay_w - 1.2
        if bx1 > bx0 + 1.0:
            mb.add_box(bx0, 0.40, depth - 0.48, bx1, 3.2, depth - 0.28, "steel_dark")
            if i % 2 == 0:
                mb.add_box(bx0 + 0.4, 0.45, depth - 0.42, bx1 - 0.4, 2.85, depth - 0.20, "glass_vip")
            # Red turnstile entrance canopy overhang
            mb.add_box(bx0 - 0.2, 3.15, depth - 0.1, bx1 + 0.2, 3.45, depth + 1.25, "valais_red")

    # Roof plane helpers (strict >= 0.08 m clearance prevents any deck/truss coplanar Z-fighting or poke-through)
    d_front = -roof_overhang
    d_rear = depth + 0.4
    roof_thick = 0.28

    def roof_bot_at(d_pos: float) -> float:
        t = (d_pos - d_front) / (d_rear - d_front)
        return roof_y_front + t * (roof_y_rear - roof_y_front)

    def roof_top_at(d_pos: float) -> float:
        return roof_bot_at(d_pos) + roof_thick

    # Exterior structural H-columns + rear steel roof support stanchions (seated cleanly under soffit)
    truss_xs = np.linspace(-hl + 1.0, hl - 1.0, n_trusses)
    for tx in truss_xs:
        fx = float(tx)
        col_top = roof_bot_at(depth - 0.08) - 0.04
        mb.add_box(fx - 0.32, 0.35, depth - 0.45, fx + 0.32, col_top, depth + 0.28, "concrete_light")
        # Rear angled steel brace strut terminates cleanly UNDER the soffit beam chord (zero roof poke-through)
        brace_y_top = roof_bot_at(depth - 2.6) - 0.26
        mb.add_beam((fx, y_back + 0.3, depth - 0.1), (fx, brace_y_top, depth - 2.6), 0.32, 0.32, "steel_dark")

    # Side gable walls + upper translucent windbreak screens
    for sgn in (-1.0, 1.0):
        sx0 = sgn * hl - (0.35 if sgn > 0 else 0.0)
        sx1 = sx0 + 0.35
        mb.add_sloped_slab(
            (sx0, 0.0), (sx1, 0.0), (sx1, depth), (sx0, depth),
            0.35, y_front + 0.9, 0.35, y_back + 0.5,
            "concrete_tex", "concrete_dark", "concrete_tex", uv_scale=0.14,
        )
        # Upper glass windbreak panel tucked cleanly inside roof envelope (zero protrusion!)
        mb.add_box(sx0 + 0.10, y_back - 0.15, deck_d * 0.55, sx1 - 0.10, roof_bot_at(depth - 0.35) - 0.16, depth - 0.35, "glass_canopy")

    # 4. Optional Suspended Press Box & Glazed VIP Skybox Gallery (Tribune Nord Main Stand)
    if has_press_box:
        pb_l = min(50.0, length * 0.44)
        mb.add_box(-pb_l * 0.5, y_back - 0.4, deck_d - 3.6, pb_l * 0.5, y_back + 0.15, depth - 0.2, "concrete_light")
        mb.add_box(-pb_l * 0.5 + 0.3, y_back + 0.15, deck_d - 3.2, pb_l * 0.5 - 0.3, y_back + 2.65, depth - 0.4, "glass_vip")
        # Aluminum mullions every 3m
        for mx in np.linspace(-pb_l * 0.5, pb_l * 0.5, 17):
            mb.add_box(float(mx) - 0.08, y_back + 0.12, deck_d - 3.3, float(mx) + 0.08, y_back + 2.75, deck_d - 3.05, "steel_dark")
        # Roof cap + glowing press studio strip (seated cleanly underneath roof_bot_at)
        pb_cap_top = min(y_back + 3.00, roof_bot_at(depth - 0.2) - 0.22)
        mb.add_box(-pb_l * 0.5 - 0.3, y_back + 2.65, deck_d - 3.8, pb_l * 0.5 + 0.3, pb_cap_top, depth - 0.2, "steel_dark")
        mb.add_box(-pb_l * 0.5 + 1.5, y_back + 2.42, deck_d - 3.15, pb_l * 0.5 - 1.5, y_back + 2.55, deck_d - 3.02, "lamp_white")

    # 5. Cantilevered Steel-Truss Canopy Roof (matte coated steel, zero coplanar overlaps)
    mb.add_sloped_slab(
        (-hl - 0.6, d_front), (hl + 0.6, d_front), (hl + 0.6, d_rear), (-hl - 0.6, d_rear),
        roof_y_front, roof_y_front + roof_thick, roof_y_rear, roof_y_rear + roof_thick,
        "roof_corrugated", "roof_corrugated", "steel_dark", uv_scale=0.08,
    )
    # Bold steel cantilevered truss rafters strictly offset >= 0.09 m clear of top & bottom roof planes
    for tx in truss_xs:
        fx = float(tx)
        d_tr_rear = d_rear - 1.0
        d_tr_front = d_front + 0.4
        # Lower soffit beam chord strictly below roof bottom (>= 0.09 m gap)
        mb.add_beam(
            (fx, roof_bot_at(d_rear - 0.5) - 0.28, d_rear - 0.5),
            (fx, roof_bot_at(d_front + 0.2) - 0.28, d_front + 0.2),
            0.26, 0.32, "steel_dark",
        )
        # Upper ridge chord base rail strictly above roof top (bottom face at roof_top + 0.09 m, zero Z-fighting!)
        mb.add_beam(
            (fx, roof_top_at(d_tr_rear) + 0.18, d_tr_rear),
            (fx, roof_top_at(d_tr_front) + 0.18, d_tr_front),
            0.24, 0.18, "steel_galv",
        )
        # Upper spine truss chord tapering toward cantilever tip
        mb.add_beam((fx, roof_top_at(d_tr_rear) + 1.75, d_tr_rear), (fx, roof_top_at(d_tr_front) + 0.65, d_tr_front), 0.24, 0.26, "steel_dark")
        # Diagonal Warren truss web struts connecting upper spine cleanly to ridge base rail
        n_web = 6
        for wi in range(n_web):
            t0, t1 = wi / n_web, (wi + 1) / n_web
            da = d_tr_rear + t0 * (d_tr_front - d_tr_rear)
            db = d_tr_rear + t1 * (d_tr_front - d_tr_rear)
            ya_top = roof_top_at(d_tr_rear) + 1.75 + t0 * ((roof_top_at(d_tr_front) + 0.65) - (roof_top_at(d_tr_rear) + 1.75))
            ya_bot = roof_top_at(da) + 0.18
            yb_bot = roof_top_at(db) + 0.18
            mb.add_beam((fx, ya_bot, da), (fx, ya_top, da), 0.14, 0.14, "steel_dark")
            mb.add_beam((fx, ya_top, da), (fx, yb_bot, db), 0.12, 0.12, "steel_galv")

    # Longitudinal purlins strictly under soffit (>= 0.10 m clear of roof bottom)
    for pf in (0.15, 0.45, 0.75):
        pd = d_front + pf * (d_rear - d_front)
        py_p = roof_bot_at(pd) - 0.22
        mb.add_box(-hl - 0.4, py_p - 0.10, pd - 0.12, hl + 0.4, py_p + 0.10, pd + 0.12, "steel_galv")

    # Front fascia banner facing the pitch (local -d face!)
    if fascia_text:
        bw = min(38.0, length * 0.46)
        mb.add_box(-hl - 0.65, roof_y_front - 0.55, d_front - 0.18, hl + 0.65, roof_y_front + 0.65, d_front + 0.08, "valais_red")
        mb.add_textured_quad_box(
            -bw * 0.5, roof_y_front - 0.42, d_front - 0.28, bw * 0.5, roof_y_front + 0.55, d_front - 0.16,
            face_mat="fascia_tex", body_mat="valais_red", face="-Z",
            uv_rect=(0.0, 0.0, 1.0, 1.0),
        )
    else:
        mb.add_box(-hl - 0.65, roof_y_front - 0.50, d_front - 0.18, hl + 0.65, roof_y_front + 0.58, d_front + 0.08, "valais_red")

    # Rear roof rain fascia trim
    mb.add_box(-hl - 0.65, roof_y_rear - 0.35, d_rear - 0.1, hl + 0.65, roof_y_rear + 0.60, d_rear + 0.16, "valais_red")

    # 6. Optional Elevated Stadium LED Scoreboard (Tribune Est facing west down pitch)
    if has_scoreboard:
        sb_w, sb_h = 16.8, 7.0
        sb_d = d_front + 3.2
        sb_deck_top = roof_top_at(sb_d + 0.08)
        sb_y0 = sb_deck_top + 0.75
        # Twin braced steel gantry masts strictly >= 0.08 m clear above roof deck top
        for sx in (-5.8, 5.8):
            mb.add_box(sx - 0.52, sb_deck_top + 0.08, sb_d + 0.08, sx + 0.52, sb_deck_top + 0.34, sb_d + 1.12, "steel_galv")
            mb.add_box(sx - 0.34, sb_deck_top + 0.34, sb_d + 0.25, sx + 0.34, sb_y0 + sb_h + 0.20, sb_d + 0.90, "scoreboard_bezel")
            mb.add_beam((sx, roof_top_at(sb_d + 3.4) + 0.18, sb_d + 3.4), (sx, sb_y0 + sb_h * 0.58, sb_d + 0.86), 0.24, 0.24, "steel_dark")
        # Deep matte dark bezel housing + crisp high-contrast LED matrix screen facing pitch (-d)
        mb.add_box(-sb_w * 0.5 - 0.50, sb_y0 - 0.42, sb_d - 0.38, sb_w * 0.5 + 0.50, sb_y0 + sb_h + 0.42, sb_d + 0.48, "scoreboard_bezel")
        mb.add_textured_quad_box(
            -sb_w * 0.5, sb_y0, sb_d - 0.52, sb_w * 0.5, sb_y0 + sb_h, sb_d - 0.38,
            face_mat="scoreboard_tex", body_mat="scoreboard_bezel", face="-Z",
            uv_rect=(0.0, 0.0, 1.0, 1.0),
        )

    return mb.finalize()


def build_all_stade(mats: dict[str, bpy.types.Material]) -> list[dict]:
    STADE_OUT.mkdir(parents=True, exist_ok=True)
    results = []

    # 1. Pitch & Field
    obj = build_stade_pitch(mats)
    sz, tris = export_glb(obj, STADE_OUT / "stade_pitch_and_field.glb")
    results.append({"asset": "stade_pitch_and_field", "bytes": sz, "tris": tris,
                    "note": "Striped mowed-turf FIFA pitch (replaces 2m-too-tall bid=2326), 3D netted goals, corner flags, adboards, dugouts"})
    bpy.data.objects.remove(obj, do_unlink=True)

    # Stand coordinate mappers: (s, y, d) -> (u, y, v)
    # Note: d=0 is pitch-side front, d=depth is exterior rear!
    specs = [
        {
            "name": "stade_tribune_nord",
            "note": "Tribune Nord Main Stand (bid=371): red/white tiers, glazed press/VIP skybox cleanly under raised roof, cantilevered trusses, STADE DE TOURBILLON fascia",
            "length": 114.0, "depth": 19.0, "n_tiers": 18,
            "y_front": 1.35, "y_back": 9.85, "roof_y_rear": 13.2, "roof_y_front": 14.6,
            "roof_overhang": 2.2, "n_trusses": 10, "n_aisles": 6,
            "mapper": lambda s, y, d: (-s, y, 41.7 + d),
            "seat_pattern": "stripes", "has_press_box": True, "has_scoreboard": False, "fascia_text": True,
        },
        {
            "name": "stade_tribune_sud",
            "note": "Tribune Sud (bid=708): taller south sideline stand with Valais red/white mosaic tiers & cantilevered roof trusses",
            "length": 108.0, "depth": 19.2, "n_tiers": 20,
            "y_front": 1.35, "y_back": 11.2, "roof_y_rear": 13.0, "roof_y_front": 14.5,
            "roof_overhang": 2.2, "n_trusses": 10, "n_aisles": 6,
            "mapper": lambda s, y, d: (s, y, -46.8 - d),
            "seat_pattern": "sion", "has_press_box": False, "has_scoreboard": False, "fascia_text": True,
        },
        {
            "name": "stade_tribune_ouest",
            "note": "Tribune Ouest / Gradin Kop (bid=912): lower standing kop terrace + upper red/white tiers facing pitch",
            "length": 72.4, "depth": 27.6, "n_tiers": 20,
            "y_front": 1.35, "y_back": 11.1, "roof_y_rear": 12.4, "roof_y_front": 13.9,
            "roof_overhang": 2.0, "n_trusses": 8, "n_aisles": 4,
            "mapper": lambda s, y, d: (-60.9 - d, y, s),
            "seat_pattern": "kop", "has_press_box": False, "has_scoreboard": False, "fascia_text": True,
        },
        {
            "name": "stade_tribune_est",
            "note": "Tribune Est (bid=924): east end stand + elevated stadium LED scoreboard facing west",
            "length": 72.4, "depth": 26.5, "n_tiers": 20,
            "y_front": 1.35, "y_back": 11.5, "roof_y_rear": 13.1, "roof_y_front": 14.6,
            "roof_overhang": 2.0, "n_trusses": 8, "n_aisles": 4,
            "mapper": lambda s, y, d: (60.2 + d, y, -s),
            "seat_pattern": "stripes", "has_press_box": False, "has_scoreboard": True, "fascia_text": False,
        },
    ]

    for sp in specs:
        obj = _build_tribune_geometry(
            sp["name"], mats,
            length=sp["length"], depth=sp["depth"], n_tiers=sp["n_tiers"],
            y_front=sp["y_front"], y_back=sp["y_back"],
            roof_y_rear=sp["roof_y_rear"], roof_y_front=sp["roof_y_front"],
            roof_overhang=sp["roof_overhang"], n_trusses=sp["n_trusses"], n_aisles=sp["n_aisles"],
            map_stand_to_pitch=sp["mapper"], seat_pattern=sp["seat_pattern"],
            has_press_box=sp["has_press_box"], has_scoreboard=sp["has_scoreboard"],
            fascia_text=sp["fascia_text"],
        )
        sz, tris = export_glb(obj, STADE_OUT / f"{sp['name']}.glb")
        results.append({"asset": sp["name"], "bytes": sz, "tris": tris, "note": sp["note"]})
        bpy.data.objects.remove(obj, do_unlink=True)

    # Write placements.json matching landmarks/tourbillon & landmarks/valere schema
    manifest = {
        "version": 1,
        "landmark": "stade_de_tourbillon",
        "kit": "landmarks/stade_tourbillon",
        "reference": "FC Sion Stade de Tourbillon photos + RCGA pitch bid=2326 & stands [708, 371, 912, 924] + streets_sion.rstr",
        "coordinate_space": "sion_gltf_yup_meters",
        "replaces_cga_bids": REPLACES_CGA_BIDS,
        "replaces_notes": "Replaces stands bid=371 (Nord), bid=708 (Sud), bid=912 (Ouest), bid=924 (Est), and elevated 8.62m pitch slab bid=2326. Floodlight pylons [2322, 2323, 2324, 2325] remain untouched.",
        "total_bytes": sum(r["bytes"] for r in results),
        "total_tris": sum(r["tris"] for r in results),
        "placements": [
            {
                "kit": "landmarks/stade_tourbillon",
                "asset": r["asset"],
                "glb": f"{r['asset']}.glb",
                "x": STADE_CENTER_X,
                "y": STADE_DATUM_Y,
                "z": STADE_CENTER_Z,
                "yOffset": 0.0,
                "yaw_deg": 0.0,
                "yawDeg": 0.0,
                "scale": 1.0,
                "alignToSlope": False,
                "cullDistM": 2400.0,
                "shadow": True,
                "note": r["note"],
            }
            for r in results
        ],
    }
    (STADE_OUT / "placements.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    return results


# ---------------------------------------------------------------------------
# RONQUOZ INDUSTRIAL YARD PROP BUILDERS
# ---------------------------------------------------------------------------
def _build_container(name: str, mats: dict[str, bpy.types.Material], length: float, tex_mat: str, plain_mat: str) -> bpy.types.Object:
    mb = MeshBuilder(name, mats)
    hl = length * 0.5
    hw, h = 1.22, 2.59
    # Timber/steel base skid rails with -0.06m skirt for slope grounding
    for sz in (-hw + 0.14, hw - 0.14):
        mb.add_box(-hl + 0.05, -0.06, sz - 0.10, hl - 0.05, 0.14, sz + 0.10, "steel_dark")
    # Core box uses plain corrugated steel on all sides (stencil lives on clean un-ribbed side plate)
    mb.add_box(-hl, 0.12, -hw, hl, h, hw, plain_mat, uv_scale=0.18)
    # Move container front slightly proud / keep ribs low-profile (0.025m) & put stencil on clean end-side corner
    n_ribs = int(length * 1.9)
    for i in range(n_ribs):
        rx = -hl + 0.45 + i * ((length - 0.9) / max(1, n_ribs - 1))
        mb.add_box(rx - 0.045, 0.24, hw, rx + 0.045, h - 0.14, hw + 0.025, plain_mat)
        mb.add_box(rx - 0.045, 0.24, -hw - 0.025, rx + 0.045, h - 0.14, -hw, plain_mat)
        mb.add_box(rx - 0.055, h, -hw + 0.14, rx + 0.055, h + 0.04, hw - 0.14, plain_mat)
    # Crisp un-ribbed flat stencil label plate on +Z front upper-left so text is 100% readable
    plate_x0, plate_x1 = -hl + 0.42, -hl + 2.35
    mb.add_textured_quad_box(plate_x0, h - 0.72, hw + 0.024, plate_x1, h - 0.22, hw + 0.046,
                             tex_mat, plain_mat, face="+Z", uv_rect=(0.04, 0.62, 0.34, 0.90))
    # Corner castings & vertical structural corner posts
    for sx in (-1.0, 1.0):
        for sz in (-1.0, 1.0):
            cx, cz = sx * hl, sz * hw
            mb.add_box(cx - 0.12, 0.08, cz - 0.12, cx + 0.12, h + 0.06, cz + 0.12, "steel_dark")
            for cy in (0.08, h - 0.12):
                mb.add_box(cx - 0.15, cy, cz - 0.15, cx + 0.15, cy + 0.18, cz + 0.15, "steel_galv")
    # Cargo double doors on +X end with 4 vertical locking bars
    mb.add_box(hl, 0.22, -hw + 0.16, hl + 0.05, h - 0.14, -0.02, plain_mat)
    mb.add_box(hl, 0.22, 0.02, hl + 0.05, h - 0.14, hw - 0.16, plain_mat)
    for bz in (-0.72, -0.28, 0.28, 0.72):
        mb.add_cylinder((hl + 0.075, 0.26, bz), 0.022, 0.022, h - 0.44, 6, "steel_galv")
    return mb.finalize()


def _build_silo_pair(name: str, mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    mb = MeshBuilder(name, mats)
    # Precast concrete plinth slab with -0.14m skirt
    mb.add_box(-3.6, -0.14, -2.0, 3.6, 0.28, 2.0, "concrete_tex", uv_scale=0.25)

    silo_xs = (-1.75, 1.75)
    for sx in silo_xs:
        # 4 braced galvanized steel legs up to hopper ring (y = 3.2m)
        leg_pts = [(sx + dx, dz) for dx in (-1.05, 1.05) for dz in (-1.05, 1.05)]
        for lx, lz in leg_pts:
            mb.add_box(lx - 0.10, 0.26, lz - 0.10, lx + 0.10, 3.65, lz + 0.10, "steel_dark")
        # X-bracing
        pairs = [((sx - 1.05, -1.05), (sx + 1.05, -1.05)),
                 ((sx - 1.05, 1.05), (sx + 1.05, 1.05)),
                 ((sx - 1.05, -1.05), (sx - 1.05, 1.05)),
                 ((sx + 1.05, -1.05), (sx + 1.05, 1.05))]
        for (ax, az), (bx, bz) in pairs:
            mb.add_beam((ax, 0.55, az), (bx, 3.15, bz), 0.06, 0.06, "steel_galv")
            mb.add_beam((bx, 0.55, bz), (ax, 3.15, az), 0.06, 0.06, "steel_galv")
        # Conical discharge hopper + bottom valve spout
        mb.add_cylinder((sx, 1.65, 0.0), 0.30, 1.32, 2.0, 12, "galv_silo")
        mb.add_cylinder((sx, 1.15, 0.0), 0.22, 0.28, 0.55, 8, "safety_yellow")
        # Main silo cylinder (Ø 2.64m, h=6.3m -> top at 9.95m)
        mb.add_cylinder((sx, 3.65, 0.0), 1.32, 1.32, 6.3, 16, "galv_silo")
        # Bolted horizontal flange stiffening rings
        for ry in (3.65, 5.75, 7.85, 9.90):
            mb.add_cylinder((sx, ry, 0.0), 1.39, 1.39, 0.12, 16, "steel_dark", smooth=False)
        # Conical roof cap + safety rim
        mb.add_cylinder((sx, 9.95, 0.0), 1.36, 0.26, 0.95, 16, "galv_silo")
        # Vertical pneumatic fill pipe down front leg
        mb.add_cylinder((sx + 1.38, 0.28, 0.55), 0.075, 0.075, 9.85, 8, "steel_galv")
        mb.add_beam((sx + 1.38, 10.10, 0.55), (sx + 0.35, 10.65, 0.15), 0.13, 0.13, "steel_galv")

    # Top steel catwalk bridge connecting both silo roofs + guardrails
    mb.add_box(-2.45, 10.05, -0.52, 2.45, 10.17, 0.52, "steel_dark")
    for gz in (-0.50, 0.50):
        mb.add_beam((-2.45, 11.12, gz), (2.45, 11.12, gz), 0.05, 0.05, "safety_yellow")
        mb.add_beam((-2.45, 10.65, gz), (2.45, 10.65, gz), 0.04, 0.04, "safety_yellow")
        for px in (-2.4, -1.2, 0.0, 1.2, 2.4):
            mb.add_box(px - 0.03, 10.17, gz - 0.03, px + 0.03, 11.15, gz + 0.03, "safety_yellow")

    # Vertical safety ladder with hoop cage on left silo
    mb.add_box(-3.26, 0.28, -0.24, -3.20, 11.10, -0.18, "safety_yellow")
    mb.add_box(-3.26, 0.28, 0.18, -3.20, 11.10, 0.24, "safety_yellow")
    for ly in np.linspace(0.7, 10.5, 16):
        mb.add_box(-3.26, float(ly), -0.20, -3.20, float(ly) + 0.04, 0.20, "steel_galv")
    for cy in (3.2, 5.2, 7.2, 9.2):
        mb.add_box(-3.88, cy, -0.40, -3.22, cy + 0.05, -0.35, "safety_yellow")
        mb.add_box(-3.88, cy, 0.35, -3.22, cy + 0.05, 0.40, "safety_yellow")
        mb.add_box(-3.88, cy, -0.40, -3.82, cy + 0.05, 0.40, "safety_yellow")

    # Small cyclone dust filter between silos
    mb.add_cylinder((0.0, 10.17, -0.3), 0.34, 0.34, 1.25, 10, "valais_red")
    mb.add_cylinder((0.0, 11.42, -0.3), 0.18, 0.18, 0.50, 8, "steel_galv")
    return mb.finalize()


def _build_cargo_pallets(name: str, mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    mb = MeshBuilder(name, mats)
    # 2 Euro pallets (-0.04m skirt so zero float)
    for px in (-0.82, 0.82):
        for bx in (-0.52, 0.0, 0.52):
            mb.add_box(px + bx - 0.06, -0.04, -0.60, px + bx + 0.06, 0.11, 0.60, "wood_deck")
        for sz in (-0.52, -0.26, 0.0, 0.26, 0.52):
            mb.add_box(px - 0.60, 0.11, sz - 0.08, px + 0.60, 0.15, sz + 0.08, "wood_crate")

    # Slatted wooden shipping crate on left pallet + strapped steel box on top
    mb.add_box(-1.38, 0.15, -0.52, -0.26, 1.18, 0.52, "wood_crate", uv_scale=0.8)
    for fx in (-1.38, -0.32):
        mb.add_box(fx, 0.15, -0.55, fx + 0.06, 1.18, 0.55, "wood_deck")
    mb.add_box(-1.38, 1.12, -0.55, -0.26, 1.20, 0.55, "wood_deck")
    # Small top steel instrument box
    mb.add_box(-1.18, 1.20, -0.34, -0.46, 1.72, 0.34, "steel_dark")
    mb.add_box(-1.20, 1.40, -0.36, -0.44, 1.46, 0.36, "safety_yellow")

    # 3 industrial blue chemical drums + 1 red hazard drum on right pallet
    drums = [(0.52, -0.28, "drum_blue"), (1.12, -0.28, "drum_blue"), (0.52, 0.28, "valais_red"), (1.12, 0.28, "drum_blue")]
    for dx, dz, dm in drums:
        mb.add_cylinder((dx, 0.15, dz), 0.28, 0.28, 0.90, 12, dm)
        for ry in (0.42, 0.72):
            mb.add_cylinder((dx, ry, dz), 0.298, 0.298, 0.04, 12, "steel_dark")
    return mb.finalize()


def _build_security_fence(name: str, mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    mb = MeshBuilder(name, mats)
    # 2 concrete Jersey footing blocks (-0.08m skirt)
    for fx in (-1.92, 1.92):
        mb.add_box(fx - 0.18, -0.08, -0.30, fx + 0.18, 0.32, 0.30, "concrete_tex")
        mb.add_box(fx - 0.045, 0.28, -0.045, fx + 0.045, 2.15, 0.045, "steel_galv")
        # Angled barbed-wire top outrigger
        mb.add_beam((fx, 2.12, 0.0), (fx, 2.48, 0.34), 0.04, 0.04, "steel_galv")
    # Welded mesh frame rails
    for ry in (0.38, 1.24, 2.08):
        mb.add_box(-1.92, ry, -0.03, 1.92, ry + 0.06, 0.03, "steel_galv")
    # Vertical steel mesh pickets
    for vx in np.linspace(-1.76, 1.76, 19):
        mb.add_box(float(vx) - 0.015, 0.38, -0.015, float(vx) + 0.015, 2.08, 0.015, "steel_galv")
    # 3 barbed-wire top strands
    for t in (0.35, 0.68, 1.0):
        mb.add_box(-1.92, 2.12 + 0.36 * t, 0.34 * t - 0.012, 1.92, 2.15 + 0.36 * t, 0.34 * t + 0.012, "steel_dark")
    # Safety yellow/black bumper bollard at end
    mb.add_cylinder((-2.15, -0.06, 0.38), 0.08, 0.08, 0.92, 8, "safety_yellow")
    mb.add_cylinder((-2.15, 0.66, 0.38), 0.084, 0.084, 0.14, 8, "steel_dark")
    return mb.finalize()


def _build_flatbed_gantry(name: str, mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    """Parked industrial flatbed semi-trailer straddled by a yellow steel A-frame gantry crane."""
    mb = MeshBuilder(name, mats)
    # 1. Flatbed trailer chassis & timber deck (length 8.6m, width 2.5m, deck y=1.18m)
    mb.add_box(-4.3, 0.98, -1.24, 4.3, 1.18, 1.24, "steel_dark")
    mb.add_box(-4.26, 1.18, -1.20, 4.26, 1.26, 1.20, "wood_deck", uv_scale=0.35)
    # Front steel bulkhead headboard
    mb.add_box(-4.3, 1.26, -1.24, -4.12, 2.48, 1.24, "valais_red")
    # Side underrun reflector rail
    for sz in (-1.24, 1.24):
        mb.add_box(-1.8, 0.62, sz - 0.04, 1.2, 0.72, sz + 0.04, "safety_yellow")
    # Front landing gear legs (-0.06m skirt)
    for sz in (-0.95, 0.95):
        mb.add_box(-2.95, -0.06, sz - 0.08, -2.75, 1.0, sz + 0.08, "steel_dark")
        mb.add_box(-3.08, -0.06, sz - 0.16, -2.62, 0.04, sz + 0.16, "steel_dark")
    # Tandem rear dual-wheel axles
    for ax in (2.05, 3.25):
        mb.add_cylinder((ax, 0.49, -1.18), 0.10, 0.10, 2.36, 8, "steel_dark", axis="Z")
        for sz in (-1.08, 1.08):
            mb.add_cylinder((ax, 0.49, sz - 0.18), 0.49, 0.49, 0.36, 14, "rubber_tire", axis="Z")
            mb.add_cylinder((ax, 0.49, sz - 0.20), 0.24, 0.24, 0.40, 10, "steel_galv", axis="Z")
    # Cargo strapped on trailer deck (compact machinery crate + pipe bundle)
    mb.add_box(-3.6, 1.26, -0.95, -0.9, 2.28, 0.95, "wood_crate", uv_scale=0.55)
    for pz in (-0.65, -0.35, -0.05):
        mb.add_cylinder((0.2, 1.48, pz), 0.16, 0.16, 3.4, 8, "steel_galv", axis="X")

    # 2. Yellow Steel A-Frame Overhead Gantry Crane straddling trailer at x = -0.2
    gx = -0.2
    for sz in (-1.92, 1.92):
        # Wheeled base beam (-0.06m skirt)
        mb.add_box(gx - 0.95, -0.06, sz - 0.16, gx + 0.95, 0.20, sz + 0.16, "steel_dark")
        # A-frame inclined legs
        mb.add_beam((gx - 0.85, 0.18, sz), (gx, 4.35, sz), 0.16, 0.16, "safety_yellow")
        mb.add_beam((gx + 0.85, 0.18, sz), (gx, 4.35, sz), 0.16, 0.16, "safety_yellow")
        mb.add_beam((gx - 0.48, 2.05, sz), (gx + 0.48, 2.05, sz), 0.10, 0.10, "steel_dark")
    # Overhead bridge I-beam + trolley hoist + chain drop hook
    mb.add_box(gx - 0.18, 4.25, -2.18, gx + 0.18, 4.65, 2.18, "safety_yellow")
    mb.add_box(gx - 0.26, 3.88, -0.32, gx + 0.26, 4.28, 0.32, "steel_dark")
    mb.add_box(gx - 0.03, 2.85, -0.03, gx + 0.03, 3.90, 0.03, "steel_galv")
    mb.add_box(gx - 0.14, 2.68, -0.14, gx + 0.14, 2.90, 0.14, "valais_red")
    return mb.finalize()


# ---------------------------------------------------------------------------
# RSTR + RCGA Grounded Placement Sampler for Ronquoz Industrial Yard
# ---------------------------------------------------------------------------
TILE_GRID = 16
TILE_SIZE = 192.0
ARENA_HALF = 1536.0
CARRIAGEWAY_MASK = (1 << 0) | (1 << 1) | (1 << 2) | (1 << 4) | (1 << 7)


class RstrIndex:
    def __init__(self, path: Path):
        self.raw = path.read_bytes()
        self.entries = [struct.unpack_from("<IIIIIII", self.raw, 40 + i * 28) for i in range(TILE_GRID * TILE_GRID)]
        self.cache: dict[tuple[int, int], list | None] = {}

    def load_tile(self, tx: int, tz: int):
        k = (tx, tz)
        if k in self.cache:
            return self.cache[k]
        if not (0 <= tx < TILE_GRID and 0 <= tz < TILE_GRID):
            self.cache[k] = None
            return None
        off, clen, ulen, rv, ri, cv, ci = self.entries[tz * TILE_GRID + tx]
        if ri < 3:
            self.cache[k] = None
            return None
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
            if (v0[4] & 64) or v0[3] == 3:
                continue
            tris.append((
                min(v0[0], v1[0], v2[0]), max(v0[0], v1[0], v2[0]),
                min(v0[2], v1[2], v2[2]), max(v0[2], v1[2], v2[2]),
                v0, v1, v2,
            ))
        self.cache[k] = tris
        return tris

    def sample(self, x: float, z: float) -> tuple[float, int, int] | None:
        tx = int(math.floor((x + ARENA_HALF) / TILE_SIZE))
        tz = int(math.floor((z + ARENA_HALF) / TILE_SIZE))
        tris = self.load_tile(tx, tz)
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


def load_ronquoz_rcga_boxes() -> list[tuple[float, float, float, float]]:
    boxes = []
    for tx in range(5, 8):
        for tz in range(10, 13):
            fp = TILES_DIR / f"city_{tx}_{tz}.rcga"
            if not fp.exists():
                continue
            raw = fp.read_bytes()
            _, _, _, _, bcnt, _ = struct.unpack_from("<4sIIIII", raw, 0)
            p = zlib.decompress(raw[24:])
            off = 0
            bldgs = []
            tot = 0
            for _ in range(bcnt):
                bid, zcnt, _ = struct.unpack_from("<HBB", p, off)
                ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", p, off + 4)
                fs = struct.unpack_from("<I", p, off + 28)[0]
                bldgs.append((bid, zcnt, ox, oy, oz, sx, sy, sz, fs))
                tot += zcnt
                off += 36
            slices = [struct.unpack_from("<IIII", p, off + i * 16) for i in range(tot)]
            off += tot * 16
            for bid, zcnt, ox, oy, oz, sx, sy, sz, fs in bldgs:
                xs, ys, zs = [], [], []
                for s in range(fs, fs + zcnt):
                    rvc, ric, cvc, cic = slices[s]
                    for vi in range(rvc):
                        qx, qy, qz = struct.unpack_from("<hhh", p, off + vi * 16)
                        xs.append(ox + qx * sx)
                        ys.append(oy + qy * sy)
                        zs.append(oz + qz * sz)
                    off += rvc * 16 + ric * 2 + cvc * 16 + cic * 2
                if xs and max(ys) - min(ys) >= 1.2:
                    boxes.append((min(xs), max(xs), min(zs), max(zs)))
    return boxes


PROP_HALF_EXTENTS: dict[str, tuple[float, float]] = {
    "ronquoz_container_40ft": (6.25, 1.35),
    "ronquoz_container_20ft": (3.15, 1.35),
    "ronquoz_silo_pair": (3.75, 2.15),
    "ronquoz_cargo_pallets": (1.65, 0.85),
    "ronquoz_security_fence": (2.25, 0.45),
    "ronquoz_flatbed_gantry": (4.45, 2.25),
}

SURF_LABELS = {0: "ASPHALT_LOT", 2: "SIDEWALK", 4: "PLAZA"}


def build_all_ronquoz(mats: dict[str, bpy.types.Material]) -> tuple[list[dict], list[dict]]:
    RONQUOZ_OUT.mkdir(parents=True, exist_ok=True)
    builders = [
        ("ronquoz_container_40ft", lambda: _build_container("ronquoz_container_40ft", mats, 12.19, "cont_blue", "cont_blue_plain")),
        ("ronquoz_container_20ft", lambda: _build_container("ronquoz_container_20ft", mats, 6.06, "cont_rust", "cont_rust_plain")),
        ("ronquoz_silo_pair", lambda: _build_silo_pair("ronquoz_silo_pair", mats)),
        ("ronquoz_cargo_pallets", lambda: _build_cargo_pallets("ronquoz_cargo_pallets", mats)),
        ("ronquoz_security_fence", lambda: _build_security_fence("ronquoz_security_fence", mats)),
        ("ronquoz_flatbed_gantry", lambda: _build_flatbed_gantry("ronquoz_flatbed_gantry", mats)),
    ]
    results = []
    for asset, fn in builders:
        obj = fn()
        sz, tris = export_glb(obj, RONQUOZ_OUT / f"{asset}.glb")
        results.append({"asset": asset, "bytes": sz, "tris": tris})
        bpy.data.objects.remove(obj, do_unlink=True)

    # Programmatically validate & scatter grounded props across Ronquoz asphalt/plaza lots
    rstr = RstrIndex(SION_DIR / "streets_sion.rstr")
    rcga_boxes = load_ronquoz_rcga_boxes()
    trees_xyr: list[tuple[float, float, float]] = []
    trees_bin = SION_DIR / "trees_sion.bin"
    if trees_bin.exists():
        tb = trees_bin.read_bytes()
        _, _, tcnt, _ = struct.unpack_from("<4sIII", tb, 0)
        for ti in range(tcnt):
            _, _, _, tx, _, tz, _, _, tr, _, _ = struct.unpack_from("<HBBffffffBB", tb, 16 + ti * 30)
            if -520.0 <= tx <= -120.0 and 520.0 <= tz <= 740.0:
                trees_xyr.append((tx, tz, tr))

    def try_place(asset: str, x: float, z: float, yaw_deg: float, placed_aabbs: list) -> dict | None:
        hw, hd = PROP_HALF_EXTENTS[asset]
        rad = math.radians(yaw_deg)
        ca, sa = math.cos(rad), math.sin(rad)
        # Reject any prop intersecting a baked tree trunk/crown clearance in trees_sion.bin
        for tx, tz, tr in trees_xyr:
            dx, dz = tx - x, tz - z
            lx = dx * ca - dz * sa
            lz = dx * sa + dz * ca
            ox = max(0.0, abs(lx) - hw)
            oz = max(0.0, abs(lz) - hd)
            if math.hypot(ox, oz) < tr + 0.5:
                return None
        ys = []
        surfs = set()
        for lx in (-hw, 0.0, hw):
            for lz in (-hd, 0.0, hd):
                wx = x + lx * ca + lz * sa
                wz = z - lx * sa + lz * ca
                if not (-500.0 <= wx <= -140.0 and 540.0 <= wz <= 720.0):
                    return None
                for bx0, bx1, bz0, bz1 in rcga_boxes:
                    if bx0 - 1.5 <= wx <= bx1 + 1.5 and bz0 - 1.5 <= wz <= bz1 + 1.5:
                        return None
                hit = rstr.sample(wx, wz)
                if hit is None:
                    return None
                y, surf, feat = hit
                if surf in (5, 6) or surf == 3:
                    return None
                if surf == 0 and (feat & CARRIAGEWAY_MASK):
                    return None
                if surf not in (0, 2, 4):
                    return None
                ys.append(y)
                surfs.add(surf)
        if max(ys) - min(ys) > 0.42:
            return None
        # Pairwise clearance check (bounding circle / rotated box approximation)
        rad_p = math.hypot(hw, hd) * 0.85
        for px, pz, pr, pa in placed_aabbs:
            # Allow security fence bays to sit close to containers/each other
            min_sep = (rad_p + pr) * (0.58 if asset == "ronquoz_security_fence" and pa == asset else 0.82)
            if math.hypot(x - px, z - pz) < min_sep:
                return None
        avg_y = sum(ys) / len(ys)
        placed_aabbs.append((x, z, rad_p, asset))
        surf_name = SURF_LABELS.get(min(surfs), "PLAZA")
        return {
            "kit": "props/ronquoz_yard",
            "asset": asset,
            "glb": f"{asset}.glb",
            "group": "ronquoz_industrial_yard",
            "surface": surf_name,
            "grounding": "absolute",
            "x": round(x, 2),
            "y": round(avg_y, 3),
            "z": round(z, 2),
            "yOffset": -0.04,
            "yawDeg": round(yaw_deg, 1),
            "scale": 1.0,
            "alignToSlope": False,
            "cullDistM": 550.0,
            "shadow": True,
        }

    # Priority curated slots + dense grid filler for authentic yard density
    placed: list[dict] = []
    placed_aabbs: list = []

    candidates = [
        # Cluster 1: Central-North industrial yard (X:-340..-265, Z:560..592)
        ("ronquoz_container_40ft", -308.0, 578.0, 0.0),
        ("ronquoz_flatbed_gantry", -324.0, 574.0, 0.0),
        ("ronquoz_cargo_pallets",  -296.0, 573.0, 12.0),
        ("ronquoz_cargo_pallets",  -316.0, 583.0, -8.0),
        ("ronquoz_security_fence", -300.0, 585.0, 0.0),
        ("ronquoz_security_fence", -304.5, 585.0, 0.0),
        # Cluster 2: East concrete/plaza depot (X:-240..-160, Z:665..718)
        ("ronquoz_silo_pair",      -198.0, 684.0, 90.0),
        ("ronquoz_container_20ft", -196.0, 714.0, 0.0),
        ("ronquoz_container_40ft", -174.0, 682.0, 90.0),
        ("ronquoz_flatbed_gantry", -186.0, 704.0, 90.0),
        ("ronquoz_cargo_pallets",  -230.0, 682.0, 15.0),
        ("ronquoz_cargo_pallets",  -182.0, 692.0, -10.0),
        ("ronquoz_security_fence", -232.0, 672.0, 0.0),
        ("ronquoz_security_fence", -236.5, 672.0, 0.0),
        # Cluster 3: West apron & south strip (X:-490..-400, Z:600..625)
        ("ronquoz_cargo_pallets",  -438.0, 616.0, 5.0),
        ("ronquoz_container_20ft", -458.0, 618.0, 0.0),
        ("ronquoz_security_fence", -428.0, 614.0, 0.0),
    ]
    for asset, x, z, yaw in candidates:
        rec = try_place(asset, x, z, yaw, placed_aabbs)
        if rec is not None:
            placed.append(rec)

    # Deterministic sweep across Ronquoz to ensure every prop type has rich, collision-free representation
    target_counts = {
        "ronquoz_container_40ft": 5,
        "ronquoz_container_20ft": 5,
        "ronquoz_silo_pair": 3,
        "ronquoz_cargo_pallets": 8,
        "ronquoz_security_fence": 8,
        "ronquoz_flatbed_gantry": 3,
    }
    sweep_order = [
        ("ronquoz_silo_pair", 90.0), ("ronquoz_silo_pair", 0.0),
        ("ronquoz_flatbed_gantry", 0.0), ("ronquoz_flatbed_gantry", 90.0),
        ("ronquoz_container_40ft", 0.0), ("ronquoz_container_40ft", 90.0),
        ("ronquoz_container_20ft", 0.0), ("ronquoz_container_20ft", 90.0),
        ("ronquoz_cargo_pallets", 10.0), ("ronquoz_security_fence", 0.0),
    ]
    for asset, yaw in sweep_order:
        if sum(1 for p in placed if p["asset"] == asset) >= target_counts[asset]:
            continue
        for z in range(554, 718, 6):
            if sum(1 for p in placed if p["asset"] == asset) >= target_counts[asset]:
                break
            for x in range(-488, -148, 6):
                if sum(1 for p in placed if p["asset"] == asset) >= target_counts[asset]:
                    break
                rec = try_place(asset, float(x), float(z), yaw, placed_aabbs)
                if rec is not None:
                    placed.append(rec)

    manifest = {
        "version": 1,
        "zone": "ronquoz_industrial_yard",
        "kit": "props/ronquoz_yard",
        "notes": "Grounded strictly against baked streets_sion.rstr (non-carriageway ASPHALT_LOT/SIDEWALK/PLAZA; zero rail/curb/road/RCGA overlap) across X in [-500,-140], Z in [540,720].",
        "total_bytes": sum(r["bytes"] for r in results),
        "total_tris": sum(r["tris"] for r in results),
        "count": len(placed),
        "placements": placed,
    }
    (RONQUOZ_OUT / "placements.json").write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    return results, placed


# ---------------------------------------------------------------------------
# Blender Cycles Verification Render Suite (4 views)
# ---------------------------------------------------------------------------
def _setup_render_scene(res_x=1280, res_y=720, samples=18):
    scene = bpy.context.scene
    scene.render.engine = "CYCLES"
    scene.cycles.device = "CPU"
    scene.cycles.samples = samples
    scene.cycles.max_bounces = 4
    scene.cycles.diffuse_bounces = 2
    scene.cycles.glossy_bounces = 2
    scene.cycles.transmission_bounces = 2
    scene.cycles.transparent_max_bounces = 2
    scene.cycles.use_denoising = False
    scene.render.resolution_x = res_x
    scene.render.resolution_y = res_y
    scene.render.resolution_percentage = 100
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"
    scene.view_settings.exposure = -0.80

    world = scene.world or bpy.data.worlds.new("World")
    scene.world = world
    world.use_nodes = True
    nt = world.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputWorld")
    bg = nt.nodes.new("ShaderNodeBackground")
    sky = nt.nodes.new("ShaderNodeTexSky")
    sky.sky_type = "MULTIPLE_SCATTERING"
    sky.sun_disc = True
    sky.sun_elevation = math.radians(34.0)
    sky.sun_rotation = math.radians(138.0)
    sky.air_density = 1.0
    bg.inputs["Strength"].default_value = 0.55
    nt.links.new(sky.outputs["Color"], bg.inputs["Color"])
    nt.links.new(bg.outputs["Background"], out.inputs["Surface"])


def _aim_camera(cam_obj: bpy.types.Object, pos: tuple[float, float, float], target: tuple[float, float, float], lens=34.0):
    cam_obj.location = Vector(pos)
    direction = Vector(target) - Vector(pos)
    cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
    cam_obj.data.lens = lens
    cam_obj.data.clip_start = 0.2
    cam_obj.data.clip_end = 1000.0


def _import_glb(path: Path) -> list[bpy.types.Object]:
    before = set(bpy.data.objects)
    bpy.ops.import_scene.gltf(filepath=str(path))
    return [o for o in bpy.data.objects if o not in before]


def _clear_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)


def render_verifications(render_dir: Path, stade_only: bool = False):
    render_dir.mkdir(parents=True, exist_ok=True)
    rendered: list[Path] = []

    # 1-3: Stade de Tourbillon assembled views
    _clear_scene()
    _setup_render_scene(1280, 720, samples=20)
    for fn in ["stade_pitch_and_field.glb", "stade_tribune_nord.glb", "stade_tribune_sud.glb",
               "stade_tribune_ouest.glb", "stade_tribune_est.glb"]:
        _import_glb(STADE_OUT / fn)

    # Subtle ground plane underneath stadium at datum
    bpy.ops.mesh.primitive_plane_add(size=420.0, location=(0.0, 0.0, 0.0))
    gp = bpy.context.active_object
    gm = bpy.data.materials.new("ground_ctx")
    gm.use_nodes = True
    gm.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.19, 0.20, 0.18, 1.0)
    gm.node_tree.nodes["Principled BSDF"].inputs["Roughness"].default_value = 0.95
    gp.data.materials.append(gm)

    cam_data = bpy.data.cameras.new("Cam")
    cam = bpy.data.objects.new("Cam", cam_data)
    bpy.context.collection.objects.link(cam)
    bpy.context.scene.camera = cam

    def s2b(u: float, y: float, v: float) -> tuple[float, float, float]:
        wx, wy, wz = stade_local_to_world_rel(u, y, v)
        bv = g2b((wx, wy, wz))
        return (bv.x, bv.y, bv.z)

    # View 1: Aerial 3/4 matching Hornet flight angle (SW looking diagonally across pitch, all 4 stands & east scoreboard)
    p1 = render_dir / "stade_aerial_34.png"
    _aim_camera(cam, s2b(-96.0, 68.0, -78.0), s2b(8.0, 6.0, 6.0), lens=32.0)
    bpy.context.scene.render.filepath = str(p1)
    bpy.ops.render.render(write_still=True)
    rendered.append(p1)

    # View 2: NW stand roof close-up (verify matte anti-moiré steel & ZERO dark square ridge holes / Z-fighting on Nord + Ouest)
    p2 = render_dir / "stade_nw_roof_closeup.png"
    _aim_camera(cam, s2b(-102.0, 31.0, 74.0), s2b(-32.0, 13.0, 44.0), lens=32.0)
    bpy.context.scene.render.filepath = str(p2)
    bpy.ops.render.render(write_still=True)
    rendered.append(p2)

    # View 3: Pitch + bleachers + scoreboard close-up (5.5m mowed stripes, white goals/nets, aisle stairs, crisp LED scoreboard)
    p3 = render_dir / "stade_pitch_scoreboard_closeup.png"
    _aim_camera(cam, s2b(-8.0, 14.5, -24.0), s2b(60.0, 10.5, 2.0), lens=30.0)
    bpy.context.scene.render.filepath = str(p3)
    bpy.ops.render.render(write_still=True)
    rendered.append(p3)

    if stade_only:
        return rendered

    # View 4: Ronquoz Industrial Yard Prop Contact Sheet (all 6 props arranged on studio apron)
    _clear_scene()
    _setup_render_scene(1280, 720, samples=18)
    bpy.ops.mesh.primitive_plane_add(size=120.0, location=(0.0, 0.0, 0.0))
    gp2 = bpy.context.active_object
    gm2 = bpy.data.materials.new("yard_ctx")
    gm2.use_nodes = True
    gm2.node_tree.nodes["Principled BSDF"].inputs["Base Color"].default_value = (0.24, 0.24, 0.25, 1.0)
    gm2.node_tree.nodes["Principled BSDF"].inputs["Roughness"].default_value = 0.90
    gp2.data.materials.append(gm2)

    layout = [
        ("ronquoz_container_40ft.glb", (-8.5, -5.5, 0.0), 0.0),
        ("ronquoz_container_20ft.glb", (5.5, -5.5, 0.0), 0.0),
        ("ronquoz_silo_pair.glb",      (-10.5, 5.5, 0.0), 0.0),
        ("ronquoz_flatbed_gantry.glb", (3.5, 4.2, 0.0), 0.0),
        ("ronquoz_cargo_pallets.glb",  (-2.5, -1.0, 0.0), 0.15),
        ("ronquoz_security_fence.glb", (10.5, -0.5, 0.0), -0.35),
    ]
    for fn, loc, rotz in layout:
        objs = _import_glb(RONQUOZ_OUT / fn)
        for o in objs:
            if o.parent is None:
                o.location = Vector(loc)
                o.rotation_euler.z += rotz

    cam_data2 = bpy.data.cameras.new("Cam2")
    cam2 = bpy.data.objects.new("Cam2", cam_data2)
    bpy.context.collection.objects.link(cam2)
    bpy.context.scene.camera = cam2
    p4 = render_dir / "ronquoz_props_sheet.png"
    _aim_camera(cam2, (16.5, -24.0, 12.5), (-1.5, 0.5, 2.8), lens=32.0)
    bpy.context.scene.render.filepath = str(p4)
    bpy.ops.render.render(write_still=True)
    rendered.append(p4)
    return rendered


def main():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    ap = argparse.ArgumentParser()
    ap.add_argument("--render-dir", default="")
    ap.add_argument("--stade-only", action="store_true")
    args = ap.parse_args(argv)

    bpy.ops.wm.read_factory_settings(use_empty=True)
    with tempfile.TemporaryDirectory() as tmp:
        tex_paths = generate_textures(Path(tmp))
        mats = make_materials(tex_paths)
        stade_res = build_all_stade(mats)
        rq_res, rq_placed = ([], []) if args.stade_only else build_all_ronquoz(mats)

    stade_bytes = sum(r["bytes"] for r in stade_res)
    rq_bytes = sum(r["bytes"] for r in rq_res)
    total_bytes = stade_bytes + rq_bytes

    print("\n=== BUILD SUMMARY ===")
    print(f"Stade de Tourbillon ({len(stade_res)} GLBs): {stade_bytes / 1024:.1f} KiB ({stade_bytes / (1024*1024):.3f} MiB), {sum(r['tris'] for r in stade_res)} tris  [budget <= 2.2 MiB]")
    for r in stade_res:
        print(f"  {r['asset']:28s} {r['bytes']/1024:7.1f} KiB  {r['tris']:6d} tris")
    if stade_bytes > MAX_STADE_BYTES:
        raise RuntimeError(f"Stade exceeded 2.2 MiB budget: {stade_bytes}")
    if not args.stade_only:
        print(f"Ronquoz Yard ({len(rq_res)} GLBs): {rq_bytes / 1024:.1f} KiB, {sum(r['tris'] for r in rq_res)} tris, {len(rq_placed)} placements")
        for r in rq_res:
            cnt = sum(1 for p in rq_placed if p["asset"] == r["asset"])
            print(f"  {r['asset']:28s} {r['bytes']/1024:7.1f} KiB  {r['tris']:6d} tris  placed={cnt}")
        print(f"TOTAL PACK SIZE: {total_bytes / 1024:.1f} KiB ({total_bytes / (1024*1024):.3f} MiB)  [budget <= 3.5 MiB]")
        if rq_bytes > MAX_RONQUOZ_BYTES:
            raise RuntimeError(f"Ronquoz exceeded 1.5 MiB budget: {rq_bytes}")
        if total_bytes > MAX_TOTAL_BYTES:
            raise RuntimeError(f"Total pack exceeded 3.5 MiB budget: {total_bytes}")

    if args.render_dir:
        rendered = render_verifications(Path(args.render_dir), stade_only=args.stade_only)
        print("\n=== RENDERS ===")
        for p in rendered:
            print(f"  {p}")


if __name__ == "__main__":
    main()
