#!/usr/bin/env python3
"""Deterministic Blender 5.3.1 generator & RSTR placement sampler for Sion Zones 5 & 6:
Cathedrale / Rue de l'Eglise / Rue du Rawil / Tour des Sorciers street props.

Outputs (strictly inside owned paths):
  - assets/kits/sion/props/cathedrale_rawil/oldtown_tavern_sign_lantern.glb
  - assets/kits/sion/props/cathedrale_rawil/oldtown_fluted_pedestal_lamp.glb
  - assets/kits/sion/props/cathedrale_rawil/oldtown_tree_grate_guard.glb
  - assets/kits/sion/props/cathedrale_rawil/oldtown_rubble_curb_pier.glb
  - assets/kits/sion/props/cathedrale_rawil/oldtown_cafe_terracotta_set.glb
  - assets/kits/sion/props/cathedrale_rawil/placements.json

All 5 GLBs enforce:
  - glTF 2.0 right-handed Y-up space (+X right, +Y up, +Z outward/front)
  - 100% closed 2-manifold shells (0 boundary edges, 0 non-manifold edges)
  - 0 degenerate triangles (area > 1e-10 m^2)
  - Positive signed volume (outward winding) on every connected shell
  - doubleSided: false explicitly written on every material in GLB JSON
  - Metric TEXCOORD_0 UVs (1 UV = 1 m) on opaque faces; normalized [0,1] on sign/poster/glass
  - Crevice ambient occlusion baked into COLOR_0 (R=1, G=1, B=ao)
  - Real PBR semantic material names matching client/SionCuratedPropsRenderer.cs

Usage:
  1) Build GLBs + studio contact sheet (Blender 5.3.1):
     "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
       --background --factory-startup --python tools/maps/sion/props/build_cathedrale_rawil.py -- \\
       --out-dir assets/kits/sion/props/cathedrale_rawil \\
       --preview-sheet <path/to/prop_cathedrale_rawil_sheet.png>

  2) Sample & validate grounded placements against streets_sion.rstr (Python venv):
     F:\\Temp\\sion-venv\\Scripts\\python.exe tools/maps/sion/props/build_cathedrale_rawil.py --place-only
"""

from __future__ import annotations

import argparse
import collections
import json
import math
import pathlib
import struct
import sys
import tempfile
import zlib
from typing import Sequence

REPO_ROOT = pathlib.Path(__file__).resolve().parents[4]
DEFAULT_OUT_DIR = REPO_ROOT / "assets" / "kits" / "sion" / "props" / "cathedrale_rawil"
SION_MAP_DIR = REPO_ROOT / "assets" / "maps" / "sion"

PROP_NAMES = [
    "oldtown_tavern_sign_lantern",
    "oldtown_fluted_pedestal_lamp",
    "oldtown_tree_grate_guard",
    "oldtown_rubble_curb_pier",
    "oldtown_cafe_terracotta_set",
]

# Semantic PBR materials (linear RGBA, metallic, roughness, emit)
# Names intentionally match client/SionCuratedPropsRenderer.cs BuildWeatheredMaterial switch!
# Custom names (terracotta_pot, tavern_sign_face, vitrine_poster) hit the default PowderCoat PBR
# branch in SionCuratedPropsRenderer.cs while preserving baseColorFactor, and carry crisp textures
# in GLB/Blender views.
SEMANTIC_MATERIALS: dict[str, tuple[tuple[float, float, float, float], float, float, float]] = {
    "cast_iron":        ((0.085, 0.082, 0.080, 1.0), 0.78, 0.52, 0.0),
    "metal_dark":       ((0.055, 0.058, 0.064, 1.0), 0.74, 0.42, 0.0),
    "metal_galv":       ((0.52, 0.55, 0.58, 1.0),    0.84, 0.34, 0.0),
    "bronze_patina":    ((0.145, 0.108, 0.075, 1.0), 0.78, 0.38, 0.0),
    "brass_gilt":       ((0.78, 0.58, 0.22, 1.0),    0.90, 0.26, 0.0),
    "timber_warm":      ((0.28, 0.16, 0.085, 1.0),   0.00, 0.72, 0.0),
    "cafe_red":         ((0.48, 0.058, 0.055, 1.0),  0.14, 0.40, 0.0),
    "stone_trim":       ((0.42, 0.39, 0.34, 1.0),    0.02, 0.84, 0.0),
    "plinth_stone":     ((0.24, 0.225, 0.20, 1.0),   0.02, 0.90, 0.0),
    "concrete_slab":    ((0.36, 0.35, 0.32, 1.0),    0.02, 0.86, 0.0),
    "shelter_cream":    ((0.68, 0.63, 0.52, 1.0),    0.00, 0.82, 0.0),
    "window_glass":     ((0.40, 0.56, 0.64, 0.22),   0.08, 0.08, 0.0),
    "lamp_glow":        ((0.98, 0.86, 0.58, 1.0),    0.00, 0.26, 1.8),
    "display_dark":     ((0.032, 0.038, 0.048, 1.0), 0.20, 0.18, 0.0),
    "soil_dark":        ((0.085, 0.062, 0.042, 1.0), 0.00, 0.94, 0.0),
    "foliage_shrub":    ((0.145, 0.195, 0.105, 1.0), 0.00, 0.76, 0.0),  # Silvery olive green
    "foliage_deep":     ((0.085, 0.125, 0.062, 1.0), 0.00, 0.82, 0.0),  # Shaded olive foliage
    "frame_light":      ((0.82, 0.80, 0.76, 1.0),    0.04, 0.46, 0.0),
    "terracotta_pot":   ((0.48, 0.145, 0.072, 1.0),  0.00, 0.78, 0.0),  # Warm Valais terracotta clay
    "tavern_sign_face": ((0.30, 0.065, 0.055, 1.0),  0.06, 0.48, 0.0),  # Au Vieux Valais plaque
    "vitrine_poster":   ((0.76, 0.73, 0.67, 1.0),    0.00, 0.62, 0.0),  # Glazed notice board poster
}

# ---------------------------------------------------------------------------
# Pure-Python Deterministic PNG & Bitmap-Font Helpers (zero external deps)
# ---------------------------------------------------------------------------

FONT_5X7: dict[str, tuple[str, ...]] = {
    "A": (".###.", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"),
    "B": ("####.", "#...#", "#...#", "####.", "#...#", "#...#", "####."),
    "C": (".####", "#....", "#....", "#....", "#....", "#....", ".####"),
    "D": ("####.", "#...#", "#...#", "#...#", "#...#", "#...#", "####."),
    "E": ("#####", "#....", "#....", "####.", "#....", "#....", "#####"),
    "F": ("#####", "#....", "#....", "####.", "#....", "#....", "#...."),
    "G": (".####", "#....", "#....", "#..##", "#...#", "#...#", ".###."),
    "H": ("#...#", "#...#", "#...#", "#####", "#...#", "#...#", "#...#"),
    "I": ("#####", "..#..", "..#..", "..#..", "..#..", "..#..", "#####"),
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
    ":": (".....", "..#..", "..#..", ".....", "..#..", "..#..", "....."),
    ".": (".....", ".....", ".....", ".....", ".....", ".##..", ".##.."),
    "/": ("....#", "...#.", "...#.", "..#..", ".#...", ".#...", "#...."),
    "'": ("..#..", "..#..", ".#...", ".....", ".....", ".....", "....."),
    "(": ("...#.", "..#..", ".#...", ".#...", ".#...", "..#..", "...#."),
    ")": (".#...", "..#..", "...#.", "...#.", "...#.", "..#..", ".#..."),
    " ": (".....", ".....", ".....", ".....", ".....", ".....", "....."),
    "_": (".....", ".....", ".....", ".....", ".....", ".....", "#####"),
    ",": (".....", ".....", ".....", ".....", "..#..", "..#..", ".#..."),
}


def write_png_rgba(path: pathlib.Path, w: int, h: int, buf: bytearray) -> None:
    def chunk(tag: bytes, data: bytes) -> bytes:
        return struct.pack(">I", len(data)) + tag + data + struct.pack(">I", zlib.crc32(tag + data) & 0xFFFFFFFF)

    raw = bytearray()
    stride = w * 4
    for y in range(h):
        raw.append(0)
        raw.extend(buf[y * stride : (y + 1) * stride])
    png = bytearray(b"\x89PNG\r\n\x1a\n")
    png.extend(chunk(b"IHDR", struct.pack(">IIBBBBB", w, h, 8, 6, 0, 0, 0)))
    png.extend(chunk(b"IDAT", zlib.compress(bytes(raw), level=9)))
    png.extend(chunk(b"IEND", b""))
    path.write_bytes(bytes(png))


def _set_px(buf: bytearray, w: int, h: int, x: int, y: int, rgba: tuple[int, int, int, int]) -> None:
    if 0 <= x < w and 0 <= y < h:
        i = (y * w + x) * 4
        buf[i] = rgba[0]
        buf[i + 1] = rgba[1]
        buf[i + 2] = rgba[2]
        buf[i + 3] = rgba[3]


def _draw_rect(buf: bytearray, w: int, h: int, x0: int, y0: int, x1: int, y1: int, rgba: tuple[int, int, int, int]) -> None:
    for y in range(max(0, y0), min(h, y1)):
        for x in range(max(0, x0), min(w, x1)):
            i = (y * w + x) * 4
            buf[i] = rgba[0]
            buf[i + 1] = rgba[1]
            buf[i + 2] = rgba[2]
            buf[i + 3] = rgba[3]


def _draw_text_centered(
    buf: bytearray,
    w: int,
    h: int,
    text: str,
    cy: int,
    scale: int,
    rgba: tuple[int, int, int, int],
    cx: int | None = None,
) -> None:
    s = text.upper()
    adv = 6 * scale
    tw = max(0, len(s) * adv - scale)
    sx = (w // 2 if cx is None else cx) - tw // 2
    sy = cy - (7 * scale) // 2
    for ch in s:
        glyph = FONT_5X7.get(ch, FONT_5X7[" "])
        for gy, row in enumerate(glyph):
            for gx, c in enumerate(row):
                if c == "#":
                    _draw_rect(buf, w, h, sx + gx * scale, sy + gy * scale, sx + (gx + 1) * scale, sy + (gy + 1) * scale, rgba)
        sx += adv


def generate_tavern_sign_png(path: pathlib.Path) -> None:
    w, h = 256, 256
    buf = bytearray(w * h * 4)
    # Deep oxblood/burgundy barrel tavern face with subtle wood grain bands & aged gold border
    for y in range(h):
        grain = int(7 * math.sin(y * 0.24) + 4 * math.sin(y * 0.67))
        for x in range(w):
            dx = (x - w * 0.5) / (w * 0.5)
            dy = (y - h * 0.5) / (h * 0.5)
            vig = max(0.0, 1.0 - 0.34 * (dx * dx + dy * dy))
            r = max(20, min(255, int((132 + grain) * vig)))
            g = max(12, min(255, int((40 + grain // 3) * vig)))
            b = max(12, min(255, int((34 + grain // 3) * vig)))
            i = (y * w + x) * 4
            buf[i] = r
            buf[i + 1] = g
            buf[i + 2] = b
            buf[i + 3] = 255
    gold = (228, 192, 108, 255)
    cream = (244, 232, 200, 255)
    dark = (52, 20, 18, 255)
    # Double ornate frame
    _draw_rect(buf, w, h, 14, 14, w - 14, 20, gold)
    _draw_rect(buf, w, h, 14, h - 20, w - 14, h - 14, gold)
    _draw_rect(buf, w, h, 14, 14, 20, h - 14, gold)
    _draw_rect(buf, w, h, w - 20, 14, w - 14, h - 14, gold)
    _draw_rect(buf, w, h, 26, 26, w - 26, 29, cream)
    _draw_rect(buf, w, h, 26, h - 29, w - 26, h - 26, cream)
    # Valais stars diamond crest
    for dy in range(-10, 11):
        span = 10 - abs(dy)
        _draw_rect(buf, w, h, w // 2 - span, 58 + dy, w // 2 + span + 1, 59 + dy, gold)
    _draw_rect(buf, w, h, 44, 192, w - 44, 195, gold)
    # Drop-shadowed typography
    _draw_text_centered(buf, w, h, "AU", 94, 4, dark, cx=w // 2 + 2)
    _draw_text_centered(buf, w, h, "AU", 92, 4, gold)
    _draw_text_centered(buf, w, h, "VIEUX", 130, 5, dark, cx=w // 2 + 2)
    _draw_text_centered(buf, w, h, "VIEUX", 128, 5, cream)
    _draw_text_centered(buf, w, h, "VALAIS", 170, 5, dark, cx=w // 2 + 2)
    _draw_text_centered(buf, w, h, "VALAIS", 168, 5, cream)
    _draw_text_centered(buf, w, h, "RESTAURANT", 214, 2, gold)
    write_png_rgba(path, w, h, buf)


def generate_vitrine_poster_png(path: pathlib.Path) -> None:
    w, h = 256, 256
    buf = bytearray(w * h * 4)
    # Neutral brushed felt/grey museum backing
    _draw_rect(buf, w, h, 0, 0, w, h, (206, 202, 192, 255))
    # Header bar (Valais crimson-red + crisp white)
    _draw_rect(buf, w, h, 14, 14, 128, 242, (238, 234, 224, 255))
    _draw_rect(buf, w, h, 14, 14, 128, 50, (164, 42, 38, 255))
    _draw_text_centered(buf, w, h, "SION", 32, 3, (245, 240, 232, 255), cx=71)
    # Simulated alpine art poster block
    _draw_rect(buf, w, h, 24, 62, 118, 148, (76, 108, 138, 255))
    # Simple mountain peak silhouette
    for x in range(24, 118):
        peak = max(148 - int(48 * (1.0 - abs(x - 62) / 36.0)), 148 - int(36 * (1.0 - abs(x - 94) / 28.0)))
        for y in range(max(62, peak), 148):
            _set_px(buf, w, h, x, y, (226, 224, 218, 255) if y < peak + 14 else (64, 72, 82, 255))
    # Text lines beneath poster
    for ly in (164, 178, 192, 206, 220):
        lw = 84 if ly % 28 else 62
        _draw_rect(buf, w, h, 26, ly, 26 + lw, ly + 6, (58, 56, 54, 255))
    # Right side: two smaller municipal notices
    _draw_rect(buf, w, h, 140, 14, 242, 122, (242, 239, 230, 255))
    _draw_rect(buf, w, h, 140, 14, 242, 34, (44, 62, 78, 255))
    _draw_text_centered(buf, w, h, "INFO", 24, 2, (240, 240, 236, 255), cx=191)
    for ly in (46, 60, 74, 88, 102):
        _draw_rect(buf, w, h, 150, ly, 230, ly + 5, (72, 70, 68, 255))
    _draw_rect(buf, w, h, 140, 134, 242, 242, (226, 216, 190, 255))
    _draw_rect(buf, w, h, 152, 148, 230, 168, (152, 92, 48, 255))
    for ly in (180, 194, 208, 222):
        _draw_rect(buf, w, h, 150, ly, 224, ly + 5, (64, 58, 52, 255))
    # Subtle grid border
    _draw_rect(buf, w, h, 0, 0, w, 6, (108, 112, 116, 255))
    _draw_rect(buf, w, h, 0, h - 6, w, h, (108, 112, 116, 255))
    _draw_rect(buf, w, h, 0, 0, 6, h, (108, 112, 116, 255))
    _draw_rect(buf, w, h, w - 6, 0, w, h, (108, 112, 116, 255))
    write_png_rgba(path, w, h, buf)


# ---------------------------------------------------------------------------
# Placement Sampler (pure Python venv; imports repo RSTR/RCGA/RDPR readers)
# ---------------------------------------------------------------------------

def run_placement_sampler(out_dir: pathlib.Path) -> int:
    sys.path.insert(0, str(REPO_ROOT / "tools" / "maps" / "sion" / "kits"))
    import place_curated_props as pcp

    rstr = pcp.RstrIndex(SION_MAP_DIR / "streets_sion.rstr")
    rcga = pcp.RcgaIndex(SION_MAP_DIR / "tiles")
    rdpr = pcp.load_rdpr_props(SION_MAP_DIR / "props_sion.rdpr")

    # Strict zone bounding boxes from assignment
    ZONE5 = (-310.0, -215.0, -230.0, -95.0)
    ZONE6 = (-265.0, -155.0, -535.0, -345.0)
    ALLOWED_SURFS = {pcp.SURF_OLD_TOWN, pcp.SURF_SIDEWALK, pcp.SURF_PLAZA}
    SURF_LABEL = {
        pcp.SURF_OLD_TOWN: "OLD_TOWN",
        pcp.SURF_SIDEWALK: "SIDEWALK",
        pcp.SURF_PLAZA: "PLAZA",
    }

    def in_owned_zones(x: float, z: float) -> bool:
        return (
            (ZONE5[0] <= x <= ZONE5[1] and ZONE5[2] <= z <= ZONE5[3])
            or (ZONE6[0] <= x <= ZONE6[1] and ZONE6[2] <= z <= ZONE6[3])
        )

    accepted: list[dict] = []

    def min_pair_clear(asset: str, x: float, z: float, min_dist: float) -> bool:
        for other in accepted:
            if math.hypot(other["x"] - x, other["z"] - z) < min_dist:
                return False
        for _, px, pz in rdpr:
            if math.hypot(px - x, pz - z) < 1.3:
                return False
        return True

    def is_clean_ground(x: float, z: float, radius: float, allowed: set[int]) -> tuple[bool, float, int]:
        if not in_owned_zones(x, z):
            return False, 0.0, -1
        s = rstr.sample(x, z)
        if s is None or s[1] not in allowed or (s[2] & pcp.CARRIAGEWAY_FEAT_MASK):
            return False, 0.0, -1
        if rcga.point_inside_building(x, z, max(0.22, radius * 0.85)):
            return False, 0.0, -1
        for k in range(8):
            ang = k * math.pi * 0.25
            s2 = rstr.sample(x + radius * math.cos(ang), z + radius * math.sin(ang))
            if s2 is None or s2[1] not in allowed or (s2[2] & pcp.CARRIAGEWAY_FEAT_MASK):
                return False, 0.0, -1
        return True, s[0], s[1]

    def add_item(
        asset: str,
        group: str,
        x: float,
        z: float,
        deck_y: float,
        surf: int,
        yaw_deg: float,
        y_offset: float,
        align_to_slope: bool = False,
        shadow: bool = True,
        cull_dist_m: float = 260.0,
    ) -> None:
        accepted.append({
            "kit": "props/cathedrale_rawil",
            "asset": asset,
            "group": group,
            "x": round(x, 3),
            "z": round(z, 3),
            "deckY": round(deck_y, 3),
            "surface": SURF_LABEL.get(surf, str(surf)),
            "yOffset": round(y_offset, 3),
            "yawDeg": round(yaw_deg, 2),
            "scale": 1.0,
            "alignToSlope": align_to_slope,
            "cullDistM": cull_dist_m,
            "shadow": shadow,
        })

    def snap_wall_site(qx: float, qz: float, out_probe: float, clear_r: float, allowed: set[int]):
        s0 = rstr.sample(qx, qz)
        if s0 is None or s0[1] not in allowed:
            return None
        w = rcga.snap_to_nearest_wall(qx, qz, s0[0] + 2.4, max_dist=18.0)
        if w is None:
            return None
        dist, wx, wz, nx, nz, _bid = w
        if dist > 16.0:
            return None
        px = wx + nx * out_probe
        pz = wz + nz * out_probe
        ok, dy, surf = is_clean_ground(px, pz, clear_r, allowed)
        if not ok:
            return None
        yaw = math.degrees(math.atan2(nx, nz))
        return wx, wz, px, pz, dy, surf, nx, nz, yaw

    # 1. Wall-mounted Tavern Signs + Lanterns (Rue de l'Eglise, Rue Saint-Theodule, Rue de Conthey, Cathedrale, Tour des Sorciers)
    tavern_zones = [
        ("rue_de_leglise", (-262, -216, -224, -196), 2),
        ("rue_saint_theodule", (-260, -216, -134, -96), 2),
        ("rue_de_conthey", (-308, -246, -162, -118), 2),
        ("cathedrale_notre_dame", (-306, -258, -220, -170), 1),
        ("tour_des_sorciers", (-260, -206, -460, -356), 1),
    ]
    tavern_added = 0
    for grp, (x0, x1, z0, z1), quota in tavern_zones:
        got = 0
        for z in range(z0, z1 + 1, 4):
            for x in range(x0, x1 + 1, 4):
                if got >= quota:
                    break
                hit = snap_wall_site(float(x), float(z), out_probe=0.72, clear_r=0.18, allowed={pcp.SURF_OLD_TOWN, pcp.SURF_PLAZA})
                if hit is None:
                    continue
                wx, wz, _px, _pz, dy, surf, nx, nz, yaw = hit
                mx, mz = wx + nx * 0.02, wz + nz * 0.02
                if in_owned_zones(mx, mz) and min_pair_clear("oldtown_tavern_sign_lantern", mx, mz, 7.0):
                    add_item("oldtown_tavern_sign_lantern", grp, mx, mz, dy, surf, yaw, y_offset=2.65, shadow=True)
                    got += 1
                    tavern_added += 1

    # 2. Cafe Terracotta Sets (tucked flush beside building walls facing open OLD_TOWN/PLAZA)
    cafe_zones = [
        ("rue_saint_theodule", (-260, -216, -134, -96), 2),
        ("cathedrale_notre_dame", (-306, -256, -222, -168), 2),
        ("rue_de_leglise", (-262, -216, -224, -196), 1),
        ("rue_de_conthey", (-308, -246, -162, -118), 1),
        ("tour_des_sorciers", (-260, -206, -460, -356), 1),
    ]
    cafe_added = 0
    for grp, (x0, x1, z0, z1), quota in cafe_zones:
        got = 0
        for z in range(z0, z1 + 1, 4):
            for x in range(x0, x1 + 1, 4):
                if got >= quota or cafe_added >= 7:
                    break
                hit = snap_wall_site(float(x), float(z), out_probe=0.82, clear_r=0.45, allowed={pcp.SURF_OLD_TOWN, pcp.SURF_PLAZA})
                if hit is None:
                    continue
                wx, wz, _px, _pz, dy, surf, nx, nz, yaw = hit
                cx, cz = wx + nx * 0.04, wz + nz * 0.04
                if not in_owned_zones(cx, cz) or not min_pair_clear("oldtown_cafe_terracotta_set", cx, cz, 7.5):
                    continue
                fx, fz = wx + nx * 1.05, wz + nz * 1.05
                ok_f, dy_f, _sf = is_clean_ground(fx, fz, 0.35, {pcp.SURF_OLD_TOWN, pcp.SURF_PLAZA})
                if not ok_f or abs(dy_f - dy) > 0.45:
                    continue
                add_item("oldtown_cafe_terracotta_set", grp, cx, cz, dy, surf, yaw, y_offset=-0.015, shadow=True)
                got += 1
                cafe_added += 1

    # 3. Cast-iron Tree Grate + Guard Hoop (Rue du Rawil SIDEWALK + Chemin du Calvaire SIDEWALK/PLAZA)
    grate_added = 0
    for grp, (x0, x1, z0, z1), allowed, quota in [
        ("rue_du_rawil", (-206, -158, -526, -424), {pcp.SURF_SIDEWALK}, 7),
        ("chemin_du_calvaire", (-260, -210, -532, -514), {pcp.SURF_SIDEWALK, pcp.SURF_PLAZA}, 3),
    ]:
        got = 0
        z = float(z0)
        while z <= z1 and got < quota:
            x = float(x0)
            while x <= x1 and got < quota:
                ok, dy, surf = is_clean_ground(x, z, 0.72, allowed)
                if ok and min_pair_clear("oldtown_tree_grate_guard", x, z, 9.5):
                    yaw = 0.0 if grp == "rue_du_rawil" else 12.0
                    add_item("oldtown_tree_grate_guard", grp, x, z, dy, surf, yaw, y_offset=0.005, shadow=True)
                    got += 1
                    grate_added += 1
                x += 2.0
            z += 3.0

    # 4. Heritage Fluted Pedestal Streetlamps (Tour des Sorciers, Calvaire, Cathedrale, Rue de l'Eglise, Rue de Conthey, Theodule, Rawil)
    lamp_regions = [
        ("tour_des_sorciers", (-258, -212, -460, -366), 3),
        ("chemin_du_calvaire", (-262, -214, -528, -482), 2),
        ("cathedrale_notre_dame", (-304, -264, -216, -172), 2),
        ("rue_de_leglise", (-256, -218, -220, -198), 2),
        ("rue_de_conthey", (-306, -252, -154, -122), 2),
        ("rue_saint_theodule", (-256, -220, -128, -98), 1),
    ]
    lamp_added = 0
    for grp, (x0, x1, z0, z1), quota in lamp_regions:
        got = 0
        for z in range(z0, z1 + 1, 3):
            for x in range(x0, x1 + 1, 3):
                if got >= quota:
                    break
                ok, dy, surf = is_clean_ground(float(x), float(z), 0.55, ALLOWED_SURFS)
                if not ok:
                    continue
                if not min_pair_clear("oldtown_fluted_pedestal_lamp", float(x), float(z), 9.0):
                    continue
                w = rcga.snap_to_nearest_wall(float(x), float(z), dy + 1.5, max_dist=3.0)
                if w is not None and w[0] < 1.15:
                    continue
                add_item("oldtown_fluted_pedestal_lamp", grp, float(x), float(z), dy, surf, 0.0, y_offset=-0.02, shadow=True)
                got += 1
                lamp_added += 1

    # 5. Valais Rubble-Stone Retaining Curb + Rounded Granite Piers & Handrail
    #    (Tour des Sorciers, Chemin du Calvaire, Cathedrale slopes, Rue de Conthey, Rue du Rawil edge)
    curb_regions = [
        ("tour_des_sorciers", (-258, -206, -460, -356), 4),
        ("chemin_du_calvaire", (-262, -214, -528, -482), 2),
        ("cathedrale_notre_dame", (-306, -264, -222, -172), 2),
        ("rue_de_conthey", (-306, -248, -158, -118), 1),
        ("rue_du_rawil", (-206, -158, -516, -424), 1),
    ]
    curb_added = 0
    for grp, (x0, x1, z0, z1), quota in curb_regions:
        got = 0
        for z in range(z0, z1 + 1, 3):
            for x in range(x0, x1 + 1, 3):
                if got >= quota:
                    break
                ok, dy, surf = is_clean_ground(float(x), float(z), 0.60, ALLOWED_SURFS)
                if not ok:
                    continue
                if not min_pair_clear("oldtown_rubble_curb_pier", float(x), float(z), 8.5):
                    continue
                w = rcga.snap_to_nearest_wall(float(x), float(z), dy + 1.2, max_dist=6.5)
                if w is None or w[0] < 0.70:
                    continue
                _, _wx, _wz, nx, nz, _bid = w
                yaw = math.degrees(math.atan2(nx, nz))
                tx, tz = math.cos(math.radians(yaw)), -math.sin(math.radians(yaw))
                ok_l, dy_l, _ = is_clean_ground(x - tx * 1.3, z - tz * 1.3, 0.30, ALLOWED_SURFS)
                ok_r, dy_r, _ = is_clean_ground(x + tx * 1.3, z + tz * 1.3, 0.30, ALLOWED_SURFS)
                if not (ok_l and ok_r):
                    continue
                if abs(dy_l - dy) > 0.55 or abs(dy_r - dy) > 0.55:
                    continue
                add_item("oldtown_rubble_curb_pier", grp, float(x), float(z), dy, surf, yaw, y_offset=-0.04, align_to_slope=True, shadow=True)
                got += 1
                curb_added += 1

    # Verify strict count and write placements.json
    out_dir.mkdir(parents=True, exist_ok=True)
    out_json = out_dir / "placements.json"
    payload = {
        "version": 1,
        "zone": "cathedrale_rawil",
        "bounds": {
            "zone5_cathedrale_eglise_theodule_conthey": {"wx": [-310, -215], "wz": [-230, -95]},
            "zone6_rawil_calvaire_tour_des_sorciers": {"wx": [-265, -155], "wz": [-535, -345]},
        },
        "notes": "Deterministic RSTR-grounded placements for Sion Zones 5 & 6 street props (OLD_TOWN / SIDEWALK / PLAZA only).",
        "placements": accepted,
    }
    out_json.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")

    by_asset = collections.Counter(p["asset"] for p in accepted)
    by_group = collections.Counter(p["group"] for p in accepted)
    by_surf = collections.Counter(p["surface"] for p in accepted)
    print(f"Wrote {len(accepted)} placements -> {out_json}")
    print("  By asset:", dict(sorted(by_asset.items())))
    print("  By group:", dict(sorted(by_group.items())))
    print("  By surface:", dict(sorted(by_surf.items())))

    # Validate GLBs in out_dir
    total_bytes = 0
    for name in PROP_NAMES:
        glb = out_dir / f"{name}.glb"
        if not glb.exists():
            print(f"  WARN: missing GLB {glb}")
            continue
        raw = glb.read_bytes()
        total_bytes += len(raw)
        magic, ver, length = struct.unpack_from("<III", raw, 0)
        jlen, jtype = struct.unpack_from("<II", raw, 12)
        doc = json.loads(raw[20 : 20 + jlen].decode("utf-8"))
        mats = doc.get("materials", [])
        ds_flags = [m.get("doubleSided", False) for m in mats]
        assert magic == 0x46546C67 and ver == 2 and length == len(raw), f"Bad GLB header in {glb}"
        assert all(not f for f in ds_flags), f"doubleSided=true found in {glb}: {mats}"
        print(f"  GLB OK: {glb.name:36s} {len(raw):7d} B  mats={len(mats)}  doubleSided={ds_flags}")
    print(f"  Total GLB size: {total_bytes} B ({total_bytes / (1024*1024):.3f} MiB, limit 2.500 MiB)")
    return 0


# ---------------------------------------------------------------------------
# Blender 5.3.1 Geometry Builder
# ---------------------------------------------------------------------------

def run_blender_build(out_dir: pathlib.Path, preview_sheet: pathlib.Path | None) -> int:
    import bmesh
    import bpy
    from mathutils import Vector

    def g2b(p: Sequence[float]) -> Vector:
        # Target glTF right-handed Y-up (+X right, +Y up, +Z front/outward)
        # Blender Z-up -> export_yup=True maps (X, Y, Z) -> (X, Z, -Y)
        return Vector((float(p[0]), -float(p[2]), float(p[1])))

    def ensure_materials(tex_dir: pathlib.Path) -> dict[str, bpy.types.Material]:
        tavern_png = tex_dir / "tavern_sign_face.png"
        vitrine_png = tex_dir / "vitrine_poster.png"
        generate_tavern_sign_png(tavern_png)
        generate_vitrine_poster_png(vitrine_png)

        mats: dict[str, bpy.types.Material] = {}
        for name, (rgba, metallic, roughness, emit) in SEMANTIC_MATERIALS.items():
            mat = bpy.data.materials.get(name) or bpy.data.materials.new(name=name)
            mat.use_nodes = True
            mat.use_backface_culling = True
            mat.diffuse_color = rgba
            nt = mat.node_tree
            nt.nodes.clear()
            out = nt.nodes.new("ShaderNodeOutputMaterial")
            bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
            nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
            bsdf.inputs["Base Color"].default_value = rgba
            bsdf.inputs["Metallic"].default_value = metallic
            bsdf.inputs["Roughness"].default_value = roughness
            if rgba[3] < 0.99 and "Alpha" in bsdf.inputs:
                bsdf.inputs["Alpha"].default_value = rgba[3]
                if hasattr(mat, "blend_method"):
                    mat.blend_method = "BLEND"
            if emit > 0.0 and "Emission Color" in bsdf.inputs and "Emission Strength" in bsdf.inputs:
                bsdf.inputs["Emission Color"].default_value = rgba
                bsdf.inputs["Emission Strength"].default_value = emit
            if name == "window_glass" and "Specular IOR Level" in bsdf.inputs:
                bsdf.inputs["Specular IOR Level"].default_value = 0.88
            if name == "tavern_sign_face":
                img = bpy.data.images.load(str(tavern_png), check_existing=True)
                img.pack()
                tex = nt.nodes.new("ShaderNodeTexImage")
                tex.image = img
                nt.links.new(tex.outputs["Color"], bsdf.inputs["Base Color"])
            elif name == "vitrine_poster":
                img = bpy.data.images.load(str(vitrine_png), check_existing=True)
                img.pack()
                tex = nt.nodes.new("ShaderNodeTexImage")
                tex.image = img
                nt.links.new(tex.outputs["Color"], bsdf.inputs["Base Color"])
            mats[name] = mat
        return mats

    class PropBuilder:
        """Strictly closed, outward-wound 2-manifold solid builder in glTF Y-up space."""

        def __init__(self, name: str, mats: dict[str, bpy.types.Material]):
            self.name = name
            self.mats = mats
            self.mat_order: list[str] = []
            self.mat_map: dict[str, int] = {}
            self.bm = bmesh.new()
            self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
            self.col_layer = self.bm.loops.layers.color.new("Col")

        def mat_idx(self, mat_name: str) -> int:
            idx = self.mat_map.get(mat_name)
            if idx is None:
                idx = len(self.mat_order)
                self.mat_order.append(mat_name)
                self.mat_map[mat_name] = idx
            return idx

        @staticmethod
        def _signed_vol(faces_pts: list[list[Vector]]) -> float:
            vol = 0.0
            for pts in faces_pts:
                p0 = pts[0]
                for i in range(1, len(pts) - 1):
                    vol += p0.dot(pts[i].cross(pts[i + 1])) / 6.0
            return vol

        @staticmethod
        def _tangent_frame(n: Vector) -> tuple[Vector, Vector]:
            n = n.normalized()
            ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
            if az >= ax and az >= ay or ax >= ay:
                t = Vector((0.0, 1.0, 0.0)).cross(n).normalized()
                b = n.cross(t).normalized()
            else:
                t = Vector((1.0, 0.0, 0.0)) if n.y >= 0.0 else Vector((-1.0, 0.0, 0.0))
                b = n.cross(t).normalized()
            return t, b

        def _apply_metric_uv(self, face, pts_g: list[Vector], ao: float, mat_name: str) -> None:
            n_g = Vector((0.0, 0.0, 0.0))
            m = len(pts_g)
            for i in range(m):
                p0, p1 = pts_g[i], pts_g[(i + 1) % m]
                n_g.x += (p0.y - p1.y) * (p0.z + p1.z)
                n_g.y += (p0.z - p1.z) * (p0.x + p1.x)
                n_g.z += (p0.x - p1.x) * (p0.y + p1.y)
            n_g = Vector((0.0, 1.0, 0.0)) if n_g.length_squared < 1e-18 else n_g.normalized()
            t, b = self._tangent_frame(n_g)
            face.material_index = self.mat_idx(mat_name)
            av = max(0.0, min(1.0, float(ao)))
            for p, loop in zip(pts_g, face.loops):
                loop[self.uv_layer].uv = (p.dot(t), p.dot(b))
                loop[self.col_layer] = (1.0, 1.0, av, 1.0)

        def add_closed_polyhedron(
            self,
            verts_g: list[Sequence[float]],
            faces_idx: list[tuple[int, ...]],
            face_mats: list[str] | str,
            face_ao: list[float] | float = 0.94,
            explicit_uvs: list[list[tuple[float, float]] | None] | None = None,
        ) -> None:
            vg = [Vector((float(v[0]), float(v[1]), float(v[2]))) for v in verts_g]
            fpts = [[vg[i] for i in f] for f in faces_idx]
            flip = self._signed_vol(fpts) < 0.0
            bm_verts = [self.bm.verts.new(g2b(v)) for v in vg]
            for fi, f in enumerate(faces_idx):
                idxs = tuple(reversed(f)) if flip else f
                pts = [vg[i] for i in idxs]
                try:
                    face = self.bm.faces.new([bm_verts[i] for i in idxs])
                except ValueError:
                    continue
                mat_name = face_mats if isinstance(face_mats, str) else face_mats[fi]
                ao = face_ao if isinstance(face_ao, (int, float)) else face_ao[fi]
                uvs = None if explicit_uvs is None else explicit_uvs[fi]
                if uvs is not None:
                    if flip:
                        uvs = list(reversed(uvs))
                    face.material_index = self.mat_idx(mat_name)
                    av = max(0.0, min(1.0, float(ao)))
                    for uv, loop in zip(uvs, face.loops):
                        loop[self.uv_layer].uv = uv
                        loop[self.col_layer] = (1.0, 1.0, av, 1.0)
                else:
                    self._apply_metric_uv(face, pts, ao, mat_name)

        def add_box(
            self,
            cx: float, cy: float, cz: float,
            sx: float, sy: float, sz: float,
            mat: str,
            ao: float = 0.92,
            rot_x: float = 0.0,
            rot_y: float = 0.0,
            rot_z: float = 0.0,
            face_mats: list[str] | None = None,
            explicit_uvs: list[list[tuple[float, float]] | None] | None = None,
        ) -> None:
            hx, hy, hz = sx * 0.5, sy * 0.5, sz * 0.5
            local = [
                (-hx, -hy, -hz), (hx, -hy, -hz), (hx, hy, -hz), (-hx, hy, -hz),
                (-hx, -hy, hz), (hx, -hy, hz), (hx, hy, hz), (-hx, hy, hz),
            ]
            cxr, sxr = math.cos(rot_x), math.sin(rot_x)
            cyr, syr = math.cos(rot_y), math.sin(rot_y)
            czr, szr = math.cos(rot_z), math.sin(rot_z)
            verts = []
            for x, y, z in local:
                # X
                y, z = y * cxr - z * sxr, y * sxr + z * cxr
                # Z
                x, y = x * czr - y * szr, x * szr + y * czr
                # Y
                x, z = x * cyr + z * syr, -x * syr + z * cyr
                verts.append((cx + x, cy + y, cz + z))
            faces = [
                (0, 3, 2, 1),  # -Z
                (4, 5, 6, 7),  # +Z
                (0, 1, 5, 4),  # -Y
                (3, 7, 6, 2),  # +Y
                (0, 4, 7, 3),  # -X
                (1, 2, 6, 5),  # +X
            ]
            aos = [ao * 0.92, ao * 0.96, ao * 0.80, ao * 1.0, ao * 0.92, ao * 0.94]
            self.add_closed_polyhedron(verts, faces, face_mats or mat, aos, explicit_uvs=explicit_uvs)

        def add_frustum(
            self,
            cx: float, cz: float, y0: float, y1: float,
            r0: float, r1: float, segs: int,
            mat: str,
            ao: float = 0.93,
            angle_offset: float = 0.0,
            flute_amp: float = 0.0,
            flutes: int = 0,
            cap_mat: str | None = None,
            scale_x: float = 1.0,
            scale_z: float = 1.0,
        ) -> None:
            verts: list[tuple[float, float, float]] = []
            for ring_i, (y, r) in enumerate(((y0, r0), (y1, r1))):
                for i in range(segs):
                    ang = angle_offset + 2.0 * math.pi * i / segs
                    rr = r
                    if flute_amp != 0.0 and flutes > 0:
                        rr = r + flute_amp * math.cos(flutes * ang)
                    verts.append((cx + rr * scale_x * math.cos(ang), y, cz + rr * scale_z * math.sin(ang)))
            faces: list[tuple[int, ...]] = []
            fmats: list[str] = []
            faos: list[float] = []
            for i in range(segs):
                ni = (i + 1) % segs
                faces.append((i, ni, segs + ni, segs + i))
                fmats.append(mat)
                faos.append(ao)
            faces.append(tuple(range(segs - 1, -1, -1)))
            fmats.append(cap_mat or mat)
            faos.append(ao * 0.82)
            faces.append(tuple(range(segs, 2 * segs)))
            fmats.append(cap_mat or mat)
            faos.append(ao * 1.0)
            self.add_closed_polyhedron(verts, faces, fmats, faos)

        def add_tube_sweep(
            self,
            pts: Sequence[Sequence[float]],
            radius: float,
            segs: int,
            mat: str,
            closed_loop: bool = False,
            ao: float = 0.90,
        ) -> None:
            P = [Vector((float(p[0]), float(p[1]), float(p[2]))) for p in pts]
            n = len(P)
            if n < 2:
                return
            rings: list[list[Vector]] = []
            prev_n = None
            for i in range(n):
                if closed_loop:
                    t = (P[(i + 1) % n] - P[(i - 1) % n]).normalized()
                elif i == 0:
                    t = (P[1] - P[0]).normalized()
                elif i == n - 1:
                    t = (P[-1] - P[-2]).normalized()
                else:
                    t = (P[i + 1] - P[i - 1]).normalized()
                if prev_n is None:
                    ref = Vector((0.0, 1.0, 0.0)) if abs(t.y) < 0.9 else Vector((1.0, 0.0, 0.0))
                    u = t.cross(ref).normalized()
                else:
                    proj = prev_n - t * prev_n.dot(t)
                    if proj.length_squared < 1e-8:
                        ref = Vector((0.0, 1.0, 0.0)) if abs(t.y) < 0.9 else Vector((1.0, 0.0, 0.0))
                        u = t.cross(ref).normalized()
                    else:
                        u = proj.normalized()
                v = t.cross(u).normalized()
                prev_n = u
                ring = [P[i] + (u * math.cos(2.0 * math.pi * k / segs) + v * math.sin(2.0 * math.pi * k / segs)) * radius for k in range(segs)]
                rings.append(ring)

            verts = [p for ring in rings for p in ring]
            faces: list[tuple[int, ...]] = []
            ring_cnt = n if closed_loop else n - 1
            for i in range(ring_cnt):
                ni = (i + 1) % n
                b0, b1 = i * segs, ni * segs
                for k in range(segs):
                    nk = (k + 1) % segs
                    faces.append((b0 + k, b0 + nk, b1 + nk, b1 + k))
            if not closed_loop:
                faces.append(tuple(range(segs - 1, -1, -1)))
                last = (n - 1) * segs
                faces.append(tuple(range(last, last + segs)))
            self.add_closed_polyhedron(verts, faces, mat, ao)

        def add_uv_sphere(
            self,
            cx: float, cy: float, cz: float,
            rx: float, ry: float, rz: float,
            u_segs: int, v_segs: int,
            mat: str,
            ao: float = 0.92,
            wobble: float = 0.0,
            seed: int = 0,
        ) -> None:
            verts: list[tuple[float, float, float]] = [(cx, cy - ry, cz)]
            for vi in range(1, v_segs):
                phi = -0.5 * math.pi + math.pi * vi / v_segs
                cp, sp = math.cos(phi), math.sin(phi)
                for ui in range(u_segs):
                    th = 2.0 * math.pi * ui / u_segs
                    w = 1.0
                    if wobble != 0.0:
                        w += wobble * math.sin(th * 3.0 + seed) * math.cos(phi * 2.5 - seed * 0.7)
                    verts.append((cx + rx * w * cp * math.cos(th), cy + ry * w * sp, cz + rz * w * cp * math.sin(th)))
            top_idx = len(verts)
            verts.append((cx, cy + ry, cz))
            faces: list[tuple[int, ...]] = []
            for ui in range(u_segs):
                nui = (ui + 1) % u_segs
                faces.append((0, 1 + nui, 1 + ui))
            for vi in range(v_segs - 2):
                b0 = 1 + vi * u_segs
                b1 = b0 + u_segs
                for ui in range(u_segs):
                    nui = (ui + 1) % u_segs
                    faces.append((b0 + ui, b0 + nui, b1 + nui, b1 + ui))
            last_b = 1 + (v_segs - 2) * u_segs
            for ui in range(u_segs):
                nui = (ui + 1) % u_segs
                faces.append((last_b + ui, last_b + nui, top_idx))
            self.add_closed_polyhedron(verts, faces, mat, ao)

        def add_lathe_y(
            self,
            cx: float, cz: float,
            profile: Sequence[tuple[float, float]],
            segs: int,
            mat: str,
            ao: float = 0.92,
        ) -> None:
            # Closed lathe from bottom center -> profile rings -> top center
            verts: list[tuple[float, float, float]] = [(cx, profile[0][1], cz)]
            for r, y in profile:
                for i in range(segs):
                    th = 2.0 * math.pi * i / segs
                    verts.append((cx + r * math.cos(th), y, cz + r * math.sin(th)))
            top_idx = len(verts)
            verts.append((cx, profile[-1][1], cz))
            faces: list[tuple[int, ...]] = []
            for i in range(segs):
                ni = (i + 1) % segs
                faces.append((0, 1 + ni, 1 + i))
            for ri in range(len(profile) - 1):
                b0 = 1 + ri * segs
                b1 = b0 + segs
                for i in range(segs):
                    ni = (i + 1) % segs
                    faces.append((b0 + i, b0 + ni, b1 + ni, b1 + i))
            last_b = 1 + (len(profile) - 1) * segs
            for i in range(segs):
                ni = (i + 1) % segs
                faces.append((last_b + i, last_b + ni, top_idx))
            self.add_closed_polyhedron(verts, faces, mat, ao)

        def add_hex_lantern(self, cx: float, base_y: float, cz: float, scale: float = 1.0, hanging: bool = False) -> None:
            s = scale
            # Lower bowl & bottom finial
            self.add_frustum(cx, cz, base_y, base_y + 0.06 * s, 0.055 * s, 0.135 * s, 6, "cast_iron", ao=0.84)
            self.add_frustum(cx, cz, base_y - 0.07 * s, base_y, 0.008 * s, 0.032 * s, 8, "brass_gilt", ao=0.90)
            # Inner frosted warm amber lantern bulb core (emissive daylight frosted glass)
            self.add_uv_sphere(cx, base_y + 0.24 * s, cz, 0.078 * s, 0.115 * s, 0.078 * s, 10, 6, "lamp_glow", ao=1.0)
            # 6 tapered translucent glass panes (single closed frustum slightly inset inside mullions)
            self.add_frustum(cx, cz, base_y + 0.06 * s, base_y + 0.39 * s, 0.120 * s, 0.185 * s, 6, "window_glass", ao=0.96)
            # 6 forged iron corner mullions
            for i in range(6):
                ang = 2.0 * math.pi * i / 6.0
                p0 = (cx + 0.130 * s * math.cos(ang), base_y + 0.055 * s, cz + 0.130 * s * math.sin(ang))
                p1 = (cx + 0.200 * s * math.cos(ang), base_y + 0.400 * s, cz + 0.200 * s * math.sin(ang))
                self.add_tube_sweep([p0, p1], 0.011 * s, 6, "cast_iron", ao=0.86)
            # Upper cornice collar + stepped pagoda cupola hood + vent crown + brass finial
            self.add_frustum(cx, cz, base_y + 0.39 * s, base_y + 0.43 * s, 0.228 * s, 0.245 * s, 6, "cast_iron", ao=0.88)
            self.add_frustum(cx, cz, base_y + 0.43 * s, base_y + 0.56 * s, 0.238 * s, 0.088 * s, 6, "cast_iron", ao=0.92)
            self.add_frustum(cx, cz, base_y + 0.56 * s, base_y + 0.62 * s, 0.095 * s, 0.058 * s, 6, "bronze_patina", ao=0.94)
            self.add_frustum(cx, cz, base_y + 0.62 * s, base_y + 0.67 * s, 0.068 * s, 0.025 * s, 8, "cast_iron", ao=0.92)
            self.add_frustum(cx, cz, base_y + 0.67 * s, base_y + 0.77 * s, 0.022 * s, 0.005 * s, 8, "brass_gilt", ao=0.98)
            if hanging:
                # Top suspension ring
                ring = [(cx + 0.042 * s * math.cos(2 * math.pi * k / 10), base_y + 0.80 * s + 0.042 * s * math.sin(2 * math.pi * k / 10), cz) for k in range(10)]
                self.add_tube_sweep(ring, 0.009 * s, 6, "cast_iron", closed_loop=True, ao=0.90)

        def finalize_object(self) -> tuple[bpy.types.Object, dict]:
            bmesh.ops.triangulate(self.bm, faces=self.bm.faces)
            self.bm.normal_update()
            # Drop ultra-tiny degenerate faces if any
            bad = [f for f in self.bm.faces if f.calc_area() < 1e-10]
            if bad:
                bmesh.ops.delete(self.bm, geom=bad, context="FACES")
            self.bm.edges.ensure_lookup_table()
            bnd = sum(1 for e in self.bm.edges if len(e.link_faces) == 1)
            nonm = sum(1 for e in self.bm.edges if len(e.link_faces) > 2)
            tris = len(self.bm.faces)
            verts = len(self.bm.verts)

            mesh = bpy.data.meshes.new(self.name)
            self.bm.to_mesh(mesh)
            self.bm.free()
            for mn in self.mat_order:
                mesh.materials.append(self.mats[mn])
            obj = bpy.data.objects.new(self.name, mesh)
            bpy.context.scene.collection.objects.link(obj)
            # Compute glTF bounds from Blender coords: (x, y, z)_gltf = (X, Z, -Y)_bl
            xs = [v.co.x for v in mesh.vertices]
            ys = [v.co.z for v in mesh.vertices]
            zs = [-v.co.y for v in mesh.vertices]
            stats = {
                "name": self.name,
                "verts": verts,
                "tris": tris,
                "boundary_edges": bnd,
                "non_manifold_edges": nonm,
                "bounds_min": [round(min(xs), 3), round(min(ys), 3), round(min(zs), 3)],
                "bounds_max": [round(max(xs), 3), round(max(ys), 3), round(max(zs), 3)],
                "materials": list(self.mat_order),
            }
            return obj, stats

    # --- Prop 1: Au Vieux Valais scroll-arm tavern sign + hanging 6-sided lantern ---
    def build_tavern_sign_lantern(mats) -> PropBuilder:
        pb = PropBuilder("oldtown_tavern_sign_lantern", mats)
        # Wall backplate flush at z=0.0, projecting into +Z
        pb.add_box(0.0, 0.42, 0.018, 0.14, 0.92, 0.036, "cast_iron", ao=0.84)
        pb.add_box(0.0, 0.87, 0.022, 0.18, 0.055, 0.044, "cast_iron", ao=0.88)
        pb.add_box(0.0, -0.02, 0.022, 0.18, 0.055, 0.044, "cast_iron", ao=0.82)
        for ry in (0.08, 0.30, 0.56, 0.78):
            for rx in (-0.045, 0.045):
                pb.add_uv_sphere(rx, ry, 0.038, 0.014, 0.014, 0.012, 8, 5, "brass_gilt", ao=0.95)
        # Main horizontal crossbar arm projecting to z=+1.06m
        pb.add_box(0.0, 0.74, 0.55, 0.034, 0.038, 1.08, "cast_iron", ao=0.90)
        # Diagonal lower brace
        pb.add_tube_sweep([(0.0, 0.16, 0.03), (0.0, 0.45, 0.36), (0.0, 0.73, 0.74)], 0.015, 8, "cast_iron", ao=0.86)
        # Upper sweeping S-scroll wrought iron crest (terminating cleanly on iron crossbar!)
        upper_scroll = [
            (0.0, 0.84, 0.04), (0.0, 0.94, 0.16), (0.0, 0.99, 0.32), (0.0, 0.92, 0.48),
            (0.0, 0.80, 0.62), (0.0, 0.86, 0.78), (0.0, 0.94, 0.92), (0.0, 0.88, 1.04),
            (0.0, 0.74, 1.08),
        ]
        pb.add_tube_sweep(upper_scroll, 0.014, 8, "cast_iron", ao=0.92)
        # Inner C-scroll curl with gilt rosette eyes seated ON the iron curves
        c_scroll = [
            (0.0, 0.72, 0.18), (0.0, 0.62, 0.12), (0.0, 0.52, 0.18),
            (0.0, 0.48, 0.30), (0.0, 0.56, 0.40), (0.0, 0.72, 0.38),
        ]
        pb.add_tube_sweep(c_scroll, 0.012, 8, "cast_iron", ao=0.88)
        for cy, cz in ((0.56, 0.40), (0.99, 0.32), (0.94, 0.92)):
            pb.add_uv_sphere(0.0, cy, cz, 0.026, 0.024, 0.024, 8, 5, "brass_gilt", ao=0.96)
        # Hanging tavern sign ("Au Vieux Valais") barrel-framed sign at z=0.42m
        for rz in (0.28, 0.56):
            ring = [(0.0, 0.695 + 0.032 * math.sin(2 * math.pi * k / 10), rz + 0.032 * math.cos(2 * math.pi * k / 10)) for k in range(10)]
            pb.add_tube_sweep(ring, 0.008, 6, "cast_iron", closed_loop=True, ao=0.88)
            pb.add_tube_sweep([(0.0, 0.665, rz), (0.0, 0.615, rz)], 0.009, 6, "cast_iron", ao=0.86)
        # Carved timber barrel body & iron hoops
        pb.add_box(0.0, 0.38, 0.42, 0.088, 0.48, 0.46, "timber_warm", ao=0.90)
        for hy in (0.16, 0.60):
            pb.add_box(0.0, hy, 0.42, 0.104, 0.034, 0.49, "cast_iron", ao=0.86)
        for hz in (0.19, 0.65):
            pb.add_box(0.0, 0.38, hz, 0.104, 0.49, 0.034, "cast_iron", ao=0.86)
        # Front & back painted sign plaques (+X and -X faces facing down the narrow alley, upright UVs!)
        # add_box -X face verts: (0,4,7,3) = (-y,-z), (-y,+z), (+y,+z), (+y,-z) -> map u=z, v=y!
        # add_box +X face verts: (1,2,6,5) = (-y,-z), (+y,-z), (+y,+z), (-y,+z) -> map u=1-z, v=y!
        uv_neg_x = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
        uv_pos_x = [(1.0, 0.0), (1.0, 1.0), (0.0, 1.0), (0.0, 0.0)]
        pb.add_box(
            0.0, 0.38, 0.42, 0.112, 0.41, 0.41, "tavern_sign_face", ao=0.96,
            face_mats=["cast_iron", "cast_iron", "cast_iron", "cast_iron", "tavern_sign_face", "tavern_sign_face"],
            explicit_uvs=[None, None, None, None, uv_neg_x, uv_pos_x],
        )
        # Lower ornamental brass scroll finial bar
        pb.add_box(0.0, 0.115, 0.42, 0.036, 0.045, 0.30, "bronze_patina", ao=0.90)
        pb.add_uv_sphere(0.0, 0.078, 0.42, 0.022, 0.028, 0.022, 8, 5, "brass_gilt", ao=0.95)
        # Hanging 6-sided heritage street lantern at outer arm tip (z=+0.98m)
        pb.add_tube_sweep([(0.0, 0.725, 0.98), (0.0, 0.56, 0.98)], 0.010, 6, "cast_iron", ao=0.88)
        pb.add_hex_lantern(0.0, -0.26, 0.98, scale=0.98, hanging=True)
        return pb

    # --- Prop 2: Heritage Fluted Cast-Iron Pedestal Streetlamp (Tour des Sorciers) ---
    def build_fluted_pedestal_lamp(mats) -> PropBuilder:
        pb = PropBuilder("oldtown_fluted_pedestal_lamp", mats)
        # Buried slope skirt + stepped octagonal Valais granite plinth
        pb.add_frustum(0.0, 0.0, -0.08, 0.10, 0.34, 0.32, 8, "plinth_stone", ao=0.78)
        pb.add_frustum(0.0, 0.0, 0.10, 0.18, 0.30, 0.25, 8, "stone_trim", ao=0.86)
        # Cast-iron molded pedestal drum
        pb.add_frustum(0.0, 0.0, 0.18, 0.24, 0.22, 0.19, 12, "cast_iron", ao=0.82)
        pb.add_frustum(0.0, 0.0, 0.24, 0.88, 0.175, 0.135, 8, "cast_iron", ao=0.88)
        # Raised inspection access door & latch on +Z side
        pb.add_box(0.0, 0.56, 0.145, 0.11, 0.30, 0.028, "cast_iron", ao=0.84)
        pb.add_uv_sphere(0.032, 0.56, 0.165, 0.012, 0.012, 0.010, 6, 4, "brass_gilt", ao=0.95)
        # Bulbous turned cast-iron waist moldings
        waist = [(0.155, 0.88), (0.185, 0.92), (0.175, 0.97), (0.125, 1.03), (0.145, 1.08), (0.105, 1.13)]
        pb.add_lathe_y(0.0, 0.0, waist, 16, "cast_iron", ao=0.90)
        # True 12-flute tapered cast-iron column shaft
        pb.add_frustum(0.0, 0.0, 1.13, 2.86, 0.088, 0.062, 36, "cast_iron", ao=0.94, flute_amp=0.0085, flutes=12)
        # Ornamental capital collar (bronze + brass gilt band)
        cap = [(0.066, 2.86), (0.102, 2.91), (0.128, 2.97), (0.095, 3.03), (0.115, 3.08), (0.068, 3.12)]
        pb.add_lathe_y(0.0, 0.0, cap, 16, "bronze_patina", ao=0.95)
        pb.add_frustum(0.0, 0.0, 2.94, 2.98, 0.124, 0.124, 16, "brass_gilt", ao=0.98)
        # 3-scroll forged iron lantern frog/cradle
        for i in range(3):
            ang = 2.0 * math.pi * i / 3.0
            ca, sa = math.cos(ang), math.sin(ang)
            pts = [
                (0.06 * ca, 2.98, 0.06 * sa),
                (0.16 * ca, 3.02, 0.16 * sa),
                (0.19 * ca, 3.10, 0.19 * sa),
                (0.13 * ca, 3.18, 0.13 * sa),
            ]
            pb.add_tube_sweep(pts, 0.012, 6, "cast_iron", ao=0.90)
        # Classic 6-sided tapered glass lantern on top (total height ~3.92m)
        pb.add_hex_lantern(0.0, 3.14, 0.0, scale=1.02, hanging=False)
        return pb

    # --- Prop 3: Cast-Iron Sidewalk Tree Grate + Tubular Dark-Steel Guard Hoop (Rue du Rawil) ---
    def build_tree_grate_guard(mats) -> PropBuilder:
        pb = PropBuilder("oldtown_tree_grate_guard", mats)
        # Outer square granite surround curb frame with buried slope skirt
        outer_h = 0.72
        inner_h = 0.62
        bar_w = outer_h - inner_h
        for sgn in (-1.0, 1.0):
            pb.add_box(0.0, -0.015, sgn * (inner_h + bar_w * 0.5), outer_h * 2.0, 0.09, bar_w, "stone_trim", ao=0.88)
            pb.add_box(sgn * (inner_h + bar_w * 0.5), -0.015, 0.0, bar_w, 0.09, inner_h * 2.0, "stone_trim", ao=0.88)
        # Recessed dark soil bed beneath the cast-iron grate
        pb.add_box(0.0, -0.032, 0.0, inner_h * 1.98, 0.04, inner_h * 1.98, "soil_dark", ao=0.72)
        # Outer cast-iron square frame border sitting flush at y=+0.025m
        f_out = 0.61
        f_in = 0.53
        fw = f_out - f_in
        for sgn in (-1.0, 1.0):
            pb.add_box(0.0, 0.012, sgn * (f_in + fw * 0.5), f_out * 2.0, 0.032, fw, "cast_iron", ao=0.86)
            pb.add_box(sgn * (f_in + fw * 0.5), 0.012, 0.0, fw, 0.032, f_in * 2.0, "cast_iron", ao=0.86)
        # Inner circular cast-iron collar ring around trunk opening (r=0.24m)
        ring_pts = [(0.245 * math.cos(2 * math.pi * k / 24), 0.012, 0.245 * math.sin(2 * math.pi * k / 24)) for k in range(24)]
        pb.add_tube_sweep(ring_pts, 0.022, 6, "cast_iron", closed_loop=True, ao=0.88)
        # 24 radial cast-iron grate ribs creating drainage slots matching rue_du_rawil_streetscape.jpg
        for k in range(24):
            ang = 2.0 * math.pi * k / 24.0
            ca, sa = math.cos(ang), math.sin(ang)
            # Clip ray to square inner boundary |x|,|z| <= f_in
            t_max = f_in / max(abs(ca), abs(sa), 1e-4)
            r0 = 0.245
            r1 = t_max
            rc = 0.5 * (r0 + r1)
            rlen = r1 - r0
            pb.add_box(rc * ca, 0.012, rc * sa, rlen, 0.028, 0.024, "cast_iron", ao=0.85, rot_y=-ang)
        # Split-seam center ribs + bolt bosses
        for sgn in (-1.0, 1.0):
            for bx in (-0.36, 0.36):
                pb.add_frustum(bx, sgn * 0.57, 0.024, 0.042, 0.018, 0.018, 6, "metal_galv", ao=0.92)
        # Tubular dark-steel tree-guard hoop (4 curved splayed posts + bolted flanges + upper & mid ring)
        hoop_r = 0.36
        hoop_y = 0.88
        hoop_pts = [(hoop_r * math.cos(2 * math.pi * k / 28), hoop_y, hoop_r * math.sin(2 * math.pi * k / 28)) for k in range(28)]
        pb.add_tube_sweep(hoop_pts, 0.022, 8, "metal_dark", closed_loop=True, ao=0.92)
        # Lower brace ring welded cleanly into the splayed leg path (r=0.39 at y=0.28)
        brace_pts = [(0.392 * math.cos(2 * math.pi * k / 24), 0.28, 0.392 * math.sin(2 * math.pi * k / 24)) for k in range(24)]
        pb.add_tube_sweep(brace_pts, 0.014, 6, "metal_dark", closed_loop=True, ao=0.88)
        for i in range(4):
            ang = math.pi * 0.25 + i * math.pi * 0.5
            ca, sa = math.cos(ang), math.sin(ang)
            pb.add_frustum(0.42 * ca, 0.42 * sa, 0.022, 0.052, 0.046, 0.036, 8, "metal_dark", ao=0.84)
            leg = [
                (0.42 * ca, 0.04, 0.42 * sa),
                (0.39 * ca, 0.28, 0.39 * sa),
                (0.36 * ca, 0.62, 0.36 * sa),
                (0.36 * ca, 0.88, 0.36 * sa),
            ]
            pb.add_tube_sweep(leg, 0.020, 8, "metal_dark", ao=0.90)
        return pb

    # --- Prop 4: Low Valais Rubble-Stone Retaining Curb + Rounded Granite End-Piers & Steel Handrail ---
    def build_rubble_curb_pier(mats) -> PropBuilder:
        pb = PropBuilder("oldtown_rubble_curb_pier", mats)
        # Core low retaining wall with -0.22m buried foundation skirt
        pb.add_box(0.0, 0.14, 0.0, 2.52, 0.72, 0.44, "plinth_stone", ao=0.84)
        # Coursed protruding Valais rubble-stone relief blocks on both +Z and -Z faces
        courses = [
            (0.08, [(-1.10, 0.42), (-0.64, 0.38), (-0.18, 0.46), (0.30, 0.36), (0.76, 0.44), (1.14, 0.28)]),
            (0.24, [(-1.02, 0.36), (-0.54, 0.48), (-0.02, 0.42), (0.48, 0.44), (0.98, 0.42)]),
            (0.40, [(-1.12, 0.40), (-0.66, 0.44), (-0.18, 0.40), (0.28, 0.46), (0.78, 0.38), (1.14, 0.30)]),
        ]
        for sgn in (-1.0, 1.0):
            for ci, (cy, blocks) in enumerate(courses):
                for bi, (bx, bw) in enumerate(blocks):
                    depth = 0.065 + 0.022 * (((ci * 7 + bi * 5) % 3) - 1)
                    mat = "stone_trim" if (ci + bi) % 3 == 0 else "plinth_stone"
                    pb.add_box(bx, cy, sgn * (0.22 + depth * 0.42), bw * 0.94, 0.135, depth, mat, ao=0.88 + 0.02 * (bi % 2))
        # Overhanging dressed granite coping slab
        pb.add_box(0.0, 0.54, 0.0, 2.56, 0.10, 0.54, "stone_trim", ao=0.94)
        # Two flanking rounded-cap granite end-piers
        for px in (-1.42, 1.42):
            pb.add_box(px, -0.02, 0.0, 0.62, 0.42, 0.62, "plinth_stone", ao=0.82)
            pb.add_box(px, 0.48, 0.0, 0.56, 0.62, 0.56, "plinth_stone", ao=0.88)
            pb.add_box(px, 0.82, 0.0, 0.64, 0.08, 0.64, "stone_trim", ao=0.94)
            # Rounded granite pier dome cap
            pb.add_uv_sphere(px, 0.86, 0.0, 0.285, 0.16, 0.285, 16, 8, "stone_trim", ao=0.97)
            pb.add_box(px, 0.87, 0.0, 0.54, 0.04, 0.54, "stone_trim", ao=0.95)
        # Black-steel stair/retaining handrail anchored along coping top
        for sx in (-0.98, 0.0, 0.98):
            pb.add_frustum(sx, 0.0, 0.59, 0.625, 0.068, 0.056, 8, "metal_dark", ao=0.86)
            pb.add_frustum(sx, 0.0, 0.62, 1.12, 0.022, 0.022, 8, "metal_dark", ao=0.92)
        # Continuous top grab rail with graceful return bends descending toward piers
        rail = [
            (-1.14, 0.96, 0.0), (-1.10, 1.07, 0.0), (-0.98, 1.12, 0.0),
            (0.0, 1.12, 0.0),
            (0.98, 1.12, 0.0), (1.10, 1.07, 0.0), (1.14, 0.96, 0.0),
        ]
        pb.add_tube_sweep(rail, 0.024, 10, "metal_dark", ao=0.95)
        # Slim horizontal mid-rail bar
        pb.add_tube_sweep([(-1.14, 0.86, 0.0), (1.14, 0.86, 0.0)], 0.014, 8, "metal_dark", ao=0.90)
        return pb

    # --- Prop 5: Red Metal Cafe Bistro Set + Terracotta Potted Olive + Wall-Mounted Glazed Vitrine ---
    def build_cafe_terracotta_set(mats) -> PropBuilder:
        pb = PropBuilder("oldtown_cafe_terracotta_set", mats)

        def add_bistro_chair(cx: float, cz: float, yaw: float) -> None:
            cy, sy = math.cos(yaw), math.sin(yaw)

            def rot(lx: float, ly: float, lz: float) -> tuple[float, float, float]:
                return (cx + lx * cy + lz * sy, ly, cz - lx * sy + lz * cy)

            # 4 slender tubular legs (splayed slightly)
            legs = [
                ((-0.18, 0.0, -0.18), (-0.17, 0.44, -0.16)),
                ((0.18, 0.0, -0.18), (0.17, 0.44, -0.16)),
                ((-0.19, 0.0, 0.19), (-0.17, 0.44, 0.16)),
                ((0.19, 0.0, 0.19), (0.17, 0.44, 0.16)),
            ]
            for p0, p1 in legs:
                pb.add_tube_sweep([rot(*p0), rot(*p1)], 0.012, 6, "cafe_red", ao=0.88)
            # Rear backrest uprights sweeping gently backward
            for sx in (-0.17, 0.17):
                pb.add_tube_sweep(
                    [rot(sx, 0.44, -0.16), rot(sx, 0.64, -0.20), rot(sx, 0.82, -0.23)],
                    0.012, 6, "cafe_red", ao=0.92,
                )
            # Cross-brace rungs
            pb.add_tube_sweep([rot(-0.18, 0.18, -0.18), rot(0.18, 0.18, -0.18)], 0.008, 6, "cafe_red", ao=0.84)
            pb.add_tube_sweep([rot(-0.18, 0.18, 0.18), rot(0.18, 0.18, 0.18)], 0.008, 6, "cafe_red", ao=0.84)
            # 5 slatted seat strips
            for si in range(5):
                lz = -0.14 + si * 0.07
                p = rot(0.0, 0.452, lz)
                pb.add_box(p[0], p[1], p[2], 0.37, 0.018, 0.052, "cafe_red", ao=0.93, rot_y=yaw)
            # Twin curved backrest slats
            for by, bz in ((0.66, -0.205), (0.79, -0.228)):
                p = rot(0.0, by, bz)
                pb.add_box(p[0], p[1], p[2], 0.38, 0.068, 0.016, "cafe_red", ao=0.95, rot_x=-0.16, rot_y=yaw)

        # Square bistro cafe table centered at (0.34, 0.80)
        tx, tz = 0.34, 0.80
        pb.add_frustum(tx, tz, 0.0, 0.04, 0.24, 0.21, 8, "metal_dark", ao=0.80)
        for i in range(4):
            ang = math.pi * 0.25 + i * math.pi * 0.5
            pb.add_tube_sweep([(tx, 0.06, tz), (tx + 0.27 * math.cos(ang), 0.02, tz + 0.27 * math.sin(ang))], 0.016, 6, "metal_dark", ao=0.84)
        pb.add_frustum(tx, tz, 0.04, 0.72, 0.036, 0.032, 10, "metal_dark", ao=0.88)
        pb.add_box(tx, 0.735, tz, 0.68, 0.034, 0.68, "metal_dark", ao=0.92)
        pb.add_box(tx, 0.750, tz, 0.62, 0.014, 0.62, "concrete_slab", ao=0.97)
        # Two angled red metal bistro chairs tucked casually beside the table
        add_bistro_chair(tx - 0.50, tz - 0.04, math.radians(-82.0))
        add_bistro_chair(tx + 0.50, tz + 0.08, math.radians(104.0))

        # Potted olive tree in warm terracotta planter at (-0.64, 0.52)
        px, pz = -0.64, 0.52
        pot_prof = [
            (0.155, 0.0), (0.168, 0.04), (0.188, 0.14), (0.242, 0.34),
            (0.258, 0.44), (0.285, 0.475), (0.285, 0.535), (0.255, 0.545),
        ]
        pb.add_lathe_y(px, pz, pot_prof, 18, "terracotta_pot", ao=0.92)
        pb.add_uv_sphere(px, 0.515, pz, 0.235, 0.035, 0.235, 14, 5, "soil_dark", ao=0.76)
        # Gnarled woody olive trunk + 3 forked branches
        pb.add_tube_sweep([(px, 0.50, pz), (px + 0.025, 0.78, pz - 0.015), (px - 0.018, 1.08, pz + 0.02)], 0.040, 8, "timber_warm", ao=0.86)
        branches = [
            [(px - 0.015, 1.02, pz + 0.015), (px - 0.18, 1.24, pz + 0.12), (px - 0.26, 1.40, pz + 0.16)],
            [(px - 0.010, 1.04, pz + 0.010), (px + 0.17, 1.28, pz - 0.09), (px + 0.26, 1.44, pz - 0.14)],
            [(px - 0.010, 1.05, pz + 0.018), (px + 0.04, 1.32, pz + 0.16), (px + 0.08, 1.54, pz + 0.20)],
        ]
        for br in branches:
            pb.add_tube_sweep(br, 0.018, 6, "timber_warm", ao=0.88)
        # Layered organic silvery-olive foliage canopy puffs (staggered multi-lobe silhouette)
        clusters = [
            (px - 0.25, 1.41, pz + 0.13, 0.18, 0.14, 0.16, "foliage_shrub", 1),
            (px + 0.22, 1.45, pz - 0.12, 0.19, 0.15, 0.17, "foliage_shrub", 2),
            (px + 0.05, 1.60, pz + 0.12, 0.19, 0.14, 0.18, "foliage_deep", 3),
            (px - 0.08, 1.54, pz - 0.12, 0.17, 0.13, 0.16, "foliage_shrub", 4),
            (px + 0.01, 1.35, pz + 0.02, 0.16, 0.12, 0.15, "foliage_deep", 5),
            (px - 0.18, 1.53, pz + 0.04, 0.15, 0.12, 0.14, "foliage_deep", 6),
            (px + 0.16, 1.56, pz + 0.05, 0.15, 0.11, 0.14, "foliage_shrub", 7),
            (px + 0.11, 1.40, pz + 0.18, 0.14, 0.11, 0.13, "foliage_shrub", 8),
            (px - 0.14, 1.36, pz - 0.10, 0.14, 0.11, 0.13, "foliage_deep", 9),
        ]
        for fx, fy, fz, rx, ry, rz, fm, sd in clusters:
            pb.add_uv_sphere(fx, fy, fz, rx, ry, rz, 12, 8, fm, ao=0.92, wobble=0.16, seed=sd)

        # Wall-mounted glazed notice vitrine flush at z=0.0 (matching rue_saint_theodule_northbound.jpg!)
        vx, vy = -0.32, 1.56
        vw, vh, vd = 0.96, 1.06, 0.085
        # Recessed dark backing box (front face at vd * 0.60)
        pb.add_box(vx, vy, vd * 0.30, vw - 0.04, vh - 0.04, vd * 0.60, "display_dark", ao=0.82)
        # Painted Swiss poster board sheet inside vitrine (upright facing +Z, front face at vd * 0.78)
        uv_full = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
        pb.add_box(
            vx, vy, vd * 0.68, vw - 0.12, vh - 0.12, 0.016, "vitrine_poster", ao=0.96,
            face_mats=["display_dark", "vitrine_poster", "display_dark", "display_dark", "display_dark", "display_dark"],
            explicit_uvs=[None, uv_full, None, None, None, None],
        )
        # Extruded brushed aluminum outer frame rails (top, bottom, left, right)
        fw = 0.052
        pb.add_box(vx, vy + vh * 0.5 - fw * 0.5, vd * 0.54, vw, fw, vd, "metal_galv", ao=0.95)
        pb.add_box(vx, vy - vh * 0.5 + fw * 0.5, vd * 0.54, vw, fw, vd, "metal_galv", ao=0.86)
        pb.add_box(vx - vw * 0.5 + fw * 0.5, vy, vd * 0.54, fw, vh - 2 * fw, vd, "metal_galv", ao=0.92)
        pb.add_box(vx + vw * 0.5 - fw * 0.5, vy, vd * 0.54, fw, vh - 2 * fw, vd, "metal_galv", ao=0.92)
        # Ultra-thin translucent protective glazing strip at front perimeter (kept thin & clear so poster stays crisp!)
        pb.add_box(vx, vy, vd * 0.90, vw - 2 * fw + 0.01, vh - 2 * fw + 0.01, 0.008, "window_glass", ao=0.98)
        return pb

    def enforce_glb_doublesided_false(glb_path: pathlib.Path) -> tuple[int, list[str]]:
        raw = bytearray(glb_path.read_bytes())
        magic, ver, _total = struct.unpack_from("<III", raw, 0)
        assert magic == 0x46546C67 and ver == 2
        jlen, jtype = struct.unpack_from("<II", raw, 12)
        assert jtype == 0x4E4F534A
        jbytes = bytes(raw[20 : 20 + jlen])
        bin_chunk = bytes(raw[20 + jlen :])
        doc = json.loads(jbytes.decode("utf-8"))
        mat_names = []
        for m in doc.get("materials", []):
            m["doubleSided"] = False
            mat_names.append(m.get("name", "?"))
        new_j = json.dumps(doc, separators=(",", ":")).encode("utf-8")
        pad = (4 - (len(new_j) % 4)) % 4
        new_j += b" " * pad
        out = bytearray()
        total_len = 12 + 8 + len(new_j) + len(bin_chunk)
        out.extend(struct.pack("<III", 0x46546C67, 2, total_len))
        out.extend(struct.pack("<II", len(new_j), 0x4E4F534A))
        out.extend(new_j)
        out.extend(bin_chunk)
        glb_path.write_bytes(bytes(out))
        return len(out), mat_names

    def render_contact_sheet(objs_and_stats: list[tuple[bpy.types.Object, dict]], out_png: pathlib.Path) -> None:
        scene = bpy.context.scene
        scene.render.engine = "BLENDER_EEVEE"
        scene.render.resolution_x = 640
        scene.render.resolution_y = 480
        scene.render.image_settings.file_format = "PNG"
        scene.world = bpy.data.worlds.new("StudioWorld")
        scene.world.use_nodes = True
        bg = scene.world.node_tree.nodes.get("Background")
        if bg:
            bg.inputs["Color"].default_value = (0.72, 0.77, 0.84, 1.0)
            bg.inputs["Strength"].default_value = 0.9

        # Studio directional sun + soft fill
        sun_d = bpy.data.lights.new("KeySun", type="SUN")
        sun_d.energy = 3.2
        sun_d.color = (1.0, 0.96, 0.89)
        sun_o = bpy.data.objects.new("KeySun", sun_d)
        sun_o.rotation_euler = (math.radians(48), math.radians(12), math.radians(34))
        scene.collection.objects.link(sun_o)

        fill_d = bpy.data.lights.new("FillArea", type="AREA")
        fill_d.energy = 120.0
        fill_d.size = 5.0
        fill_d.color = (0.82, 0.90, 1.0)
        fill_o = bpy.data.objects.new("FillArea", fill_d)
        fill_o.location = (-3.5, -2.5, 3.0)
        scene.collection.objects.link(fill_o)

        # Subtle neutral ground pedestal plane
        bpy.ops.mesh.primitive_plane_add(size=12.0, location=(0.0, 0.0, 0.0))
        gnd = bpy.context.active_object
        gmat = bpy.data.materials.new("StudioGround")
        gmat.use_nodes = True
        gbsdf = gmat.node_tree.nodes.get("Principled BSDF")
        if gbsdf:
            gbsdf.inputs["Base Color"].default_value = (0.52, 0.50, 0.47, 1.0)
            gbsdf.inputs["Roughness"].default_value = 0.88
        gnd.data.materials.append(gmat)

        # Wall backing helper shown only for wall-mounted tavern sign
        bpy.ops.mesh.primitive_plane_add(size=2.6, location=(0.0, 0.02, 0.5))
        wall = bpy.context.active_object
        wall.rotation_euler = (math.radians(90.0), 0.0, 0.0)
        wmat = bpy.data.materials.new("StudioWall")
        wmat.use_nodes = True
        wbsdf = wmat.node_tree.nodes.get("Principled BSDF")
        if wbsdf:
            wbsdf.inputs["Base Color"].default_value = (0.68, 0.63, 0.54, 1.0)
            wbsdf.inputs["Roughness"].default_value = 0.88
        wall.data.materials.append(wmat)

        cam_d = bpy.data.cameras.new("PreviewCam")
        cam_d.lens = 42.0
        cam_o = bpy.data.objects.new("PreviewCam", cam_d)
        scene.collection.objects.link(cam_o)
        scene.camera = cam_o

        def aim_cam(pos: tuple[float, float, float], target: tuple[float, float, float]) -> None:
            cam_o.location = Vector(pos)
            d = Vector(target) - cam_o.location
            cam_o.rotation_euler = d.to_track_quat("-Z", "Y").to_euler()

        # Frame angles tuned per prop (Blender Z-up space!)
        cam_views = {
            "oldtown_tavern_sign_lantern":  ((2.15, -1.55, 0.62), (0.0, -0.52, 0.36), False, True),
            "oldtown_fluted_pedestal_lamp": ((4.10, -5.00, 2.30), (0.0, 0.0, 1.92), True, False),
            "oldtown_tree_grate_guard":     ((1.85, -1.95, 1.42), (0.0, 0.0, 0.38), True, False),
            "oldtown_rubble_curb_pier":     ((2.55, -3.55, 1.65), (0.0, 0.0, 0.50), True, False),
            "oldtown_cafe_terracotta_set":  ((2.35, -3.95, 1.72), (-0.08, -0.45, 1.08), True, True),
        }

        with tempfile.TemporaryDirectory() as td:
            tdp = pathlib.Path(td)
            tiles: list[tuple[list[int], dict]] = []
            for obj, _ in objs_and_stats:
                obj.hide_render = True
            for obj, st in objs_and_stats:
                obj.hide_render = False
                pos, tgt, show_gnd, show_wall = cam_views[st["name"]]
                gnd.hide_render = not show_gnd
                wall.hide_render = not show_wall
                aim_cam(pos, tgt)
                tile_p = tdp / f"{st['name']}.png"
                scene.render.filepath = str(tile_p)
                bpy.ops.render.render(write_still=True)
                img = bpy.data.images.load(str(tile_p), check_existing=False)
                # Flip vertically because Blender image pixels start bottom-left
                px = list(img.pixels[:])
                bpy.data.images.remove(img)
                tiles.append((px, st))
                obj.hide_render = True

        # Compose crisp 3x2 labeled contact sheet (1920 x 1060)
        tw, th = 640, 480
        lh = 50
        cw, ch = tw * 3, (th + lh) * 2
        buf = bytearray(cw * ch * 4)
        _draw_rect(buf, cw, ch, 0, 0, cw, ch, (28, 30, 34, 255))

        for idx, (px, st) in enumerate(tiles):
            col = idx % 3
            row = idx // 3
            ox, oy = col * tw, row * (th + lh)
            for y in range(th):
                src_y = (th - 1 - y) * tw * 4
                dst_y = ((oy + y) * cw + ox) * 4
                for x in range(tw):
                    si = src_y + x * 4
                    di = dst_y + x * 4
                    buf[di] = max(0, min(255, int(px[si] * 255)))
                    buf[di + 1] = max(0, min(255, int(px[si + 1] * 255)))
                    buf[di + 2] = max(0, min(255, int(px[si + 2] * 255)))
                    buf[di + 3] = 255
            # Label strip
            _draw_rect(buf, cw, ch, ox, oy + th, ox + tw, oy + th + lh, (18, 20, 24, 255))
            _draw_text_centered(buf, cw, ch, st["name"], oy + th + 16, 2, (238, 214, 152, 255), cx=ox + tw // 2)
            dims = [round(st["bounds_max"][k] - st["bounds_min"][k], 2) for k in range(3)]
            meta = f"{st['tris']} TRIS  {st['size_kb']} KB  {dims[0]}X{dims[1]}X{dims[2]}M  DS=FALSE"
            _draw_text_centered(buf, cw, ch, meta, oy + th + 36, 1, (192, 198, 206, 255), cx=ox + tw // 2)

        # 6th summary card
        ox, oy = 2 * tw, th + lh
        _draw_rect(buf, cw, ch, ox + 16, oy + 16, ox + tw - 16, oy + th + lh - 16, (36, 40, 46, 255))
        _draw_text_centered(buf, cw, ch, "SION ZONES 5 AND 6", oy + 100, 3, (238, 214, 152, 255), cx=ox + tw // 2)
        _draw_text_centered(buf, cw, ch, "CATHEDRALE / EGLISE", oy + 146, 2, (220, 224, 230, 255), cx=ox + tw // 2)
        _draw_text_centered(buf, cw, ch, "RAWIL / TOUR DES SORCIERS", oy + 176, 2, (220, 224, 230, 255), cx=ox + tw // 2)
        tot_tris = sum(s["tris"] for _, s in objs_and_stats)
        tot_kb = sum(s["size_kb"] for _, s in objs_and_stats)
        _draw_text_centered(buf, cw, ch, f"5 GLBS  TOTAL {tot_tris} TRIS", oy + 260, 2, (162, 214, 168, 255), cx=ox + tw // 2)
        _draw_text_centered(buf, cw, ch, f"TOTAL SIZE {tot_kb:.1f} KB", oy + 292, 2, (162, 214, 168, 255), cx=ox + tw // 2)
        _draw_text_centered(buf, cw, ch, "ALL 2-MANIFOLD CLOSED", oy + 328, 2, (182, 206, 234, 255), cx=ox + tw // 2)
        _draw_text_centered(buf, cw, ch, "DOUBLESIDED FALSE", oy + 360, 2, (182, 206, 234, 255), cx=ox + tw // 2)

        out_png.parent.mkdir(parents=True, exist_ok=True)
        write_png_rgba(out_png, cw, ch, buf)
        print(f"Saved contact sheet -> {out_png} ({cw}x{ch})")

    # Clear default scene
    bpy.ops.wm.read_factory_settings(use_empty=True)
    out_dir.mkdir(parents=True, exist_ok=True)

    with tempfile.TemporaryDirectory() as tex_tmp:
        mats = ensure_materials(pathlib.Path(tex_tmp))
        builders = [
            build_tavern_sign_lantern(mats),
            build_fluted_pedestal_lamp(mats),
            build_tree_grate_guard(mats),
            build_rubble_curb_pier(mats),
            build_cafe_terracotta_set(mats),
        ]
        objs_and_stats: list[tuple[bpy.types.Object, dict]] = []
        total_bytes = 0
        for pb in builders:
            obj, stats = pb.finalize_object()
            bpy.ops.object.select_all(action="DESELECT")
            obj.select_set(True)
            bpy.context.view_layer.objects.active = obj
            glb_path = out_dir / f"{stats['name']}.glb"
            bpy.ops.export_scene.gltf(
                filepath=str(glb_path),
                export_format="GLB",
                use_selection=True,
                export_yup=True,
                export_apply=True,
                export_texcoords=True,
                export_normals=True,
                export_materials="EXPORT",
                export_attributes=True,
            )
            fsize, _mat_names = enforce_glb_doublesided_false(glb_path)
            total_bytes += fsize
            stats["bytes"] = fsize
            stats["size_kb"] = round(fsize / 1024.0, 1)
            print(
                f"EXPORT {stats['name']:30s} verts={stats['verts']:4d} tris={stats['tris']:4d} "
                f"bnd={stats['boundary_edges']} nonm={stats['non_manifold_edges']} "
                f"size={stats['size_kb']:6.1f} KB bounds={stats['bounds_min']}..{stats['bounds_max']}"
            )
            assert stats["boundary_edges"] == 0, f"Open boundary edges in {stats['name']}"
            assert stats["non_manifold_edges"] == 0, f"Non-manifold edges in {stats['name']}"
            objs_and_stats.append((obj, stats))

        print(f"TOTAL GLB FOOTPRINT: {total_bytes} B ({total_bytes / (1024 * 1024):.3f} MiB, limit 2.500 MiB)")
        assert total_bytes <= int(2.5 * 1024 * 1024), f"Exceeded 2.5 MiB budget: {total_bytes}"

        if preview_sheet is not None:
            render_contact_sheet(objs_and_stats, preview_sheet)

    return 0


def parse_args() -> argparse.Namespace:
    argv = sys.argv
    if "--" in argv:
        argv = argv[argv.index("--") + 1 :]
    else:
        argv = argv[1:]
    ap = argparse.ArgumentParser()
    ap.add_argument("--out-dir", type=pathlib.Path, default=DEFAULT_OUT_DIR)
    ap.add_argument("--preview-sheet", type=pathlib.Path, default=None)
    ap.add_argument("--place-only", action="store_true")
    return ap.parse_args(argv)


def main() -> int:
    args = parse_args()
    if args.place_only:
        return run_placement_sampler(args.out_dir)
    return run_blender_build(args.out_dir, args.preview_sheet)


if __name__ == "__main__":
    raise SystemExit(main())
