"""Deterministic Blender 5.3.1 generator for Gare de Sion (SBB CFF FFS) Hero Landmark.

Builds 3 high-craft, watertight-oriented, PBR-textured glTF 2.0 (.glb) landmark modules
matched directly to:
  - Swisstopo 2024 swissALTI3D 0.5m DTM (heightmap_05m.u16z)
  - Swisstopo swissBUILDINGS3D 3.0 exact footprints in city_6_10.rcga:
      * bid=1376  Main station hall + West & East wings (106.6m x 18.7m, axis -13.375 deg)
      * bid=2328  Platform 1 cantilevered canopy (214.0m x 5.7m, y_top ~12.45m)
      * bid=2327  Island Platform 2/3 butterfly V-wing canopy (258.6m x 8.1m, y_top ~12.46m)
  - streets_sion.rstr exact clearances (zero asphalt road intrusion v <= -12.0;
    zero Track 1 intrusion v in [14, 20]; zero Track 2 intrusion v >= 28)
  - Real Sion photo references (gare_de_sion_tracks_platforms.jpg & Wikimedia refs)

Output GLBs (<= 3.5 MiB total, embedded PBR textures, no Draco/meshopt/KTX2, doubleSided=false):
  1. gare_cff_station_hall.glb        — Central civic hall, arched portals, steep slate-hipped roof,
                                        copper dormers, timber/iron eaves, SBB clocks & SION signage,
                                        West (Buffet) & East wings, north iron/glass marquise,
                                        2 modern CarPostal forecourt shelters
  2. gare_cff_platform_canopy_1.glb   — Platform 1 concrete deck + 214m dark corrugated steel & glass
                                        cantilevered canopy, H-columns, hanging SBB clocks/signs/lights
  3. gare_cff_platform_canopy_island.glb — Island Platform 2/3 deck + 258.6m butterfly V-wing canopy,
                                        Y-rafters, underpass glass kiosk, benches, displays, SBB clocks

Coordinate convention:
  Authored in local station frame (u = East-NE along tracks, v = South toward tracks, y = world Y)
  rotated by +13.375 deg around glTF +Y into Sion world glTF Y-up space, shifted by anchor
  (ax=-282.85, ay=7.50, az=488.86), then converted to Blender Z-up via g2b(x,y,z)=(x,-z,y).
  Exported with export_yup=True so Godot restores exact world coordinates at yaw_deg=0, scale=1.
  Every foundation/column extends >= 2.0m below minimum surrounding ground height.
"""
from __future__ import annotations

import argparse
import json
import math
import struct
import sys
import tempfile
from pathlib import Path
from typing import Sequence

import bmesh
import bpy
import numpy as np
from mathutils import Matrix, Vector

# ---------------------------------------------------------------------------
# Exact Swisstopo / RSTR Site Constants (Sion glTF Y-up meters)
# ---------------------------------------------------------------------------
ANCHOR_X = -282.85
ANCHOR_Y = 7.50
ANCHOR_Z = 488.86
AXIS_ANGLE_DEG = -13.375  # XZ angle of +U axis (cos, sin) -> yaw_deg = +13.375 in Y-up
_RAD = math.radians(AXIS_ANGLE_DEG)
UX, UZ = math.cos(_RAD), math.sin(_RAD)   # (0.97288, -0.23132) East-NE along tracks
VX, VZ = -UZ, UX                          # (0.23132,  0.97288) South toward tracks
if VZ < 0.0:
    VX, VZ = -VX, -VZ

REPLACES_CGA_BIDS = [1376, 2327, 2328]
REPLACES_MANIFEST_IDS = ["sion_1200", "sion_2296"]

# World Y grounding datums (all >= 2.0m below min terrain in each footprint)
Y_GROUND_STATION = 7.58      # median DTM across bid=1376 (min=7.25, max=7.75)
Y_FOUND_STATION = 5.10       # -2.15m below min ground 7.25
Y_PLATFORM_TOP = 7.75        # matches DTM platform crest (~7.66..7.75)
Y_FOUND_PLAT1 = 4.80         # -2.16m below Track 1 trough (6.96)
Y_FOUND_ISLAND = 4.60        # -2.14m below Track 2 trough (6.74)

MAX_TOTAL_BYTES = int(3.5 * 1024 * 1024)


# ---------------------------------------------------------------------------
# Coordinate Transforms
# ---------------------------------------------------------------------------
def uvy_to_blender(u: float, v: float, y_world: float) -> Vector:
    """Convert station-local (u, v, y_world) -> anchor-relative Blender Z-up."""
    lx = u * UX + v * VX
    ly = y_world - ANCHOR_Y
    lz = u * UZ + v * VZ
    # glTF Y-up (lx, ly, lz) -> Blender Z-up (lx, -lz, ly)
    return Vector((lx, -lz, ly))


def uvy_to_gltf_rel(u: float, v: float, y_world: float) -> tuple[float, float, float]:
    return (u * UX + v * VX, y_world - ANCHOR_Y, u * UZ + v * VZ)


def station_matrix_blender(u0: float = 0.0, v0: float = 0.0, y0: float = ANCHOR_Y) -> Matrix:
    """4x4 matrix transforming local (u, v, y) axes (mapped as Blender X=u, Y=-v, Z=y) to world."""
    # Basis vectors in Blender Z-up:
    # local +X -> +U direction
    bu = uvy_to_blender(1.0, 0.0, ANCHOR_Y)
    # local +Y -> -V direction (North, away from tracks)
    bn = uvy_to_blender(0.0, -1.0, ANCHOR_Y)
    # local +Z -> +Y world (Up)
    bz = Vector((0.0, 0.0, 1.0))
    orig = uvy_to_blender(u0, v0, y0)
    m = Matrix((
        (bu.x, bn.x, bz.x, orig.x),
        (bu.y, bn.y, bz.y, orig.y),
        (bu.z, bn.z, bz.z, orig.z),
        (0.0,  0.0,  0.0,  1.0),
    ))
    return m


# ---------------------------------------------------------------------------
# Procedural Texture & Crisp Vector SDF Typography Synthesis (Pure NumPy)
# ---------------------------------------------------------------------------
def _fbm_tileable(res: int, octaves: int = 5, seed: int = 1, base_freq: int = 4) -> np.ndarray:
    """Deterministic periodic multi-octave smooth value noise in [0, 1]."""
    rng = np.random.default_rng(seed)
    acc = np.zeros((res, res), dtype=np.float32)
    amp = 0.5
    norm = 0.0
    for o in range(octaves):
        freq = max(2, base_freq * (1 << o))
        grid = rng.random((freq, freq), dtype=np.float32)
        yy = (np.arange(res, dtype=np.float32) / res) * freq
        xx = (np.arange(res, dtype=np.float32) / res) * freq
        yi = np.floor(yy).astype(np.int32)
        xi = np.floor(xx).astype(np.int32)
        fy = yy - yi
        fx = xx - xi
        sy = fy * fy * (3.0 - 2.0 * fy)
        sx = fx * fx * (3.0 - 2.0 * fx)
        y0 = yi % freq
        y1 = (yi + 1) % freq
        x0 = xi % freq
        x1 = (xi + 1) % freq
        v00 = grid[np.ix_(y0, x0)]
        v10 = grid[np.ix_(y0, x1)]
        v01 = grid[np.ix_(y1, x0)]
        v11 = grid[np.ix_(y1, x1)]
        interp = (v00 * (1.0 - sx)[None, :] + v10 * sx[None, :]) * (1.0 - sy)[:, None] + \
                 (v01 * (1.0 - sx)[None, :] + v11 * sx[None, :]) * sy[:, None]
        acc += interp * amp
        norm += amp
        amp *= 0.5
    return acc / max(norm, 1e-6)


def _height_to_normal(height: np.ndarray, strength: float = 2.0) -> np.ndarray:
    dx = (np.roll(height, -1, axis=1) - np.roll(height, 1, axis=1)) * 0.5 * strength
    dy = (np.roll(height, -1, axis=0) - np.roll(height, 1, axis=0)) * 0.5 * strength
    nx = -dx
    ny = dy  # OpenGL +Y up normal map convention (flip row orientation when saving)
    nz = np.ones_like(height)
    inv_len = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
    rgb = np.stack([(nx * inv_len) * 0.5 + 0.5, (ny * inv_len) * 0.5 + 0.5, (nz * inv_len) * 0.5 + 0.5], axis=-1)
    return np.clip(rgb, 0.0, 1.0)


def _save_image_blender(path: Path, rgb: np.ndarray, fmt: str = "JPEG", jpg_q: int = 86, non_color: bool = False) -> Path:
    """Save float32 [H, W, 3] RGB image (top-to-bottom row order) via Blender Image API."""
    h, w, _ = rgb.shape
    arr = np.clip(rgb, 0.0, 1.0).astype(np.float32)
    # Blender expects bottom-to-top flat RGBA float32
    flipped = np.flipud(arr)
    rgba = np.ones((h, w, 4), dtype=np.float32)
    rgba[:, :, :3] = flipped
    img = bpy.data.images.new(name=path.stem, width=w, height=h, alpha=False)
    img.colorspace_settings.name = "Non-Color" if non_color else "sRGB"
    img.pixels.foreach_set(rgba.ravel())
    path.parent.mkdir(parents=True, exist_ok=True)
    img.filepath_raw = str(path)
    img.file_format = fmt
    if fmt == "JPEG":
        bpy.context.scene.render.image_settings.quality = jpg_q
    img.save()
    bpy.data.images.remove(img)
    return path


def _draw_segment_sdf(xx: np.ndarray, yy: np.ndarray, x0: float, y0: float, x1: float, y1: float) -> np.ndarray:
    vx, vy = x1 - x0, y1 - y0
    l2 = vx * vx + vy * vy + 1e-10
    t = np.clip(((xx - x0) * vx + (yy - y0) * vy) / l2, 0.0, 1.0)
    dx = xx - (x0 + t * vx)
    dy = yy - (y0 + t * vy)
    return np.sqrt(dx * dx + dy * dy)


# Clean geometric sans-serif stroke glyphs in normalized [0..1] x [0..1] (Helvetica-inspired)
_GLYPHS: dict[str, list[tuple[float, float, float, float]]] = {
    "S": [(0.82, 0.14, 0.60, 0.06), (0.60, 0.06, 0.28, 0.06), (0.28, 0.06, 0.14, 0.20),
          (0.14, 0.20, 0.14, 0.34), (0.14, 0.34, 0.30, 0.45), (0.30, 0.45, 0.70, 0.54),
          (0.70, 0.54, 0.86, 0.66), (0.86, 0.66, 0.86, 0.82), (0.86, 0.82, 0.70, 0.94),
          (0.70, 0.94, 0.30, 0.94), (0.30, 0.94, 0.14, 0.84)],
    "I": [(0.50, 0.06, 0.50, 0.94), (0.30, 0.06, 0.70, 0.06), (0.30, 0.94, 0.70, 0.94)],
    "O": [(0.50, 0.06, 0.24, 0.14), (0.24, 0.14, 0.12, 0.36), (0.12, 0.36, 0.12, 0.64),
          (0.12, 0.64, 0.24, 0.86), (0.24, 0.86, 0.50, 0.94), (0.50, 0.94, 0.76, 0.86),
          (0.76, 0.86, 0.88, 0.64), (0.88, 0.64, 0.88, 0.36), (0.88, 0.36, 0.76, 0.14),
          (0.76, 0.14, 0.50, 0.06)],
    "N": [(0.16, 0.94, 0.16, 0.06), (0.16, 0.06, 0.84, 0.94), (0.84, 0.94, 0.84, 0.06)],
    "B": [(0.16, 0.06, 0.16, 0.94), (0.16, 0.06, 0.62, 0.06), (0.62, 0.06, 0.80, 0.18),
          (0.80, 0.18, 0.80, 0.36), (0.80, 0.36, 0.62, 0.48), (0.16, 0.48, 0.66, 0.48),
          (0.66, 0.48, 0.86, 0.60), (0.86, 0.60, 0.86, 0.80), (0.86, 0.80, 0.66, 0.94),
          (0.66, 0.94, 0.16, 0.94)],
    "C": [(0.84, 0.18, 0.64, 0.06), (0.64, 0.06, 0.34, 0.06), (0.34, 0.06, 0.14, 0.24),
          (0.14, 0.24, 0.14, 0.76), (0.14, 0.76, 0.34, 0.94), (0.34, 0.94, 0.64, 0.94),
          (0.64, 0.94, 0.84, 0.82)],
    "F": [(0.18, 0.06, 0.18, 0.94), (0.18, 0.06, 0.84, 0.06), (0.18, 0.48, 0.72, 0.48)],
    "U": [(0.16, 0.06, 0.16, 0.70), (0.16, 0.70, 0.30, 0.94), (0.30, 0.94, 0.70, 0.94),
          (0.70, 0.94, 0.84, 0.70), (0.84, 0.70, 0.84, 0.06)],
    "E": [(0.18, 0.06, 0.18, 0.94), (0.18, 0.06, 0.84, 0.06), (0.18, 0.48, 0.74, 0.48), (0.18, 0.94, 0.84, 0.94)],
    "T": [(0.10, 0.06, 0.90, 0.06), (0.50, 0.06, 0.50, 0.94)],
    "D": [(0.16, 0.06, 0.16, 0.94), (0.16, 0.06, 0.56, 0.06), (0.56, 0.06, 0.84, 0.26),
          (0.84, 0.26, 0.84, 0.74), (0.84, 0.74, 0.56, 0.94), (0.56, 0.94, 0.16, 0.94)],
    "L": [(0.18, 0.06, 0.18, 0.94), (0.18, 0.94, 0.84, 0.94)],
    "A": [(0.10, 0.94, 0.50, 0.06), (0.50, 0.06, 0.90, 0.94), (0.24, 0.62, 0.76, 0.62)],
    "G": [(0.84, 0.18, 0.64, 0.06), (0.64, 0.06, 0.34, 0.06), (0.34, 0.06, 0.14, 0.24),
          (0.14, 0.24, 0.14, 0.76), (0.14, 0.76, 0.34, 0.94), (0.34, 0.94, 0.68, 0.94),
          (0.68, 0.94, 0.86, 0.76), (0.86, 0.76, 0.86, 0.52), (0.52, 0.52, 0.86, 0.52)],
    "R": [(0.16, 0.06, 0.16, 0.94), (0.16, 0.06, 0.64, 0.06), (0.64, 0.06, 0.82, 0.18),
          (0.82, 0.18, 0.82, 0.38), (0.82, 0.38, 0.64, 0.50), (0.64, 0.50, 0.16, 0.50),
          (0.54, 0.50, 0.86, 0.94)],
    "V": [(0.10, 0.06, 0.50, 0.94), (0.50, 0.94, 0.90, 0.06)],
    "1": [(0.26, 0.26, 0.54, 0.06), (0.54, 0.06, 0.54, 0.94), (0.24, 0.94, 0.82, 0.94)],
    "2": [(0.16, 0.24, 0.32, 0.08), (0.32, 0.08, 0.68, 0.08), (0.68, 0.08, 0.84, 0.22),
          (0.84, 0.22, 0.84, 0.38), (0.84, 0.38, 0.16, 0.94), (0.16, 0.94, 0.86, 0.94)],
    "3": [(0.16, 0.20, 0.34, 0.06), (0.34, 0.06, 0.68, 0.06), (0.68, 0.06, 0.84, 0.20),
          (0.84, 0.20, 0.84, 0.36), (0.84, 0.36, 0.64, 0.48), (0.42, 0.48, 0.64, 0.48),
          (0.64, 0.48, 0.86, 0.62), (0.86, 0.62, 0.86, 0.80), (0.86, 0.80, 0.68, 0.94),
          (0.68, 0.94, 0.32, 0.94), (0.32, 0.94, 0.14, 0.80)],
    "M": [(0.12, 0.94, 0.12, 0.06), (0.12, 0.06, 0.50, 0.56), (0.50, 0.56, 0.88, 0.06),
          (0.88, 0.06, 0.88, 0.94)],
    "P": [(0.16, 0.06, 0.16, 0.94), (0.16, 0.06, 0.66, 0.06), (0.66, 0.06, 0.84, 0.20),
          (0.84, 0.20, 0.84, 0.40), (0.84, 0.40, 0.66, 0.54), (0.66, 0.54, 0.16, 0.54)],
    ".": [(0.48, 0.86, 0.52, 0.86)],
}


def _render_text(canvas: np.ndarray, text: str, x0: float, y0: float, char_w: float, char_h: float,
                 spacing: float, stroke_r: float, color: tuple[float, float, float]) -> None:
    h, w, _ = canvas.shape
    cx = x0
    yy, xx = np.mgrid[0:h, 0:w].astype(np.float32)
    mask = np.zeros((h, w), dtype=np.float32)
    for ch in text:
        if ch == " ":
            cx += char_w * 0.62 + spacing
            continue
        segs = _GLYPHS.get(ch.upper(), [])
        if segs:
            dmin = np.full((h, w), 1e9, dtype=np.float32)
            for ax, ay, bx, by in segs:
                d = _draw_segment_sdf(xx, yy, cx + ax * char_w, y0 + ay * char_h,
                                      cx + bx * char_w, y0 + by * char_h)
                dmin = np.minimum(dmin, d)
            cov = np.clip(stroke_r + 0.7 - dmin, 0.0, 1.0)
            mask = np.maximum(mask, cov)
        cx += char_w + spacing
    col = np.array(color, dtype=np.float32)[None, None, :]
    canvas[:] = canvas * (1.0 - mask[:, :, None]) + col * mask[:, :, None]


def gen_sbb_clock_face(res: int = 512) -> np.ndarray:
    """Iconic Hans Hilfiker Mondaine SBB CFF FFS station clock: luminous white dial, bold black ticks/hands, vivid red lollipop."""
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)
    cx = cy = (res - 1) * 0.5
    dx = (xx - cx) / (res * 0.5)
    dy = (yy - cy) / (res * 0.5)
    r = np.sqrt(dx * dx + dy * dy)
    # Crisp pure-white Mondaine enamel dial with subtle outer bevel shade
    img = np.ones((res, res, 3), dtype=np.float32) * 0.96
    img *= (1.0 - 0.08 * np.clip((r - 0.87) / 0.13, 0.0, 1.0))[:, :, None]
    # Brushed anodized aluminum bezel border
    rim = np.clip((r - 0.915) / 0.012, 0.0, 1.0)
    img = img * (1.0 - rim[:, :, None]) + np.array([0.52, 0.55, 0.59], dtype=np.float32) * rim[:, :, None]

    # 60 minute ticks + 12 bold rectangular hour bars (authentic 1944 Hilfiker proportions)
    black = np.array([0.015, 0.015, 0.02], dtype=np.float32)
    aa = 2.0 / res
    for i in range(60):
        ang = math.radians(i * 6.0 - 90.0)
        ca, sa = math.cos(ang), math.sin(ang)
        if i % 5 == 0:
            r0, r1, hw = 0.625, 0.885, 0.040
        else:
            r0, r1, hw = 0.785, 0.885, 0.016
        proj = dx * ca + dy * sa
        perp = np.abs(-dx * sa + dy * ca)
        m_len = np.clip((proj - r0) / aa, 0.0, 1.0) * np.clip((r1 - proj) / aa, 0.0, 1.0)
        m_wid = np.clip((hw - perp) / aa, 0.0, 1.0)
        m = m_len * m_wid
        img = img * (1.0 - m[:, :, None]) + black * m[:, :, None]

    def draw_tapered_hand(angle_deg: float, r_back: float, r_front: float, hw_back: float, hw_front: float, col):
        ang = math.radians(angle_deg - 90.0)
        ca, sa = math.cos(ang), math.sin(ang)
        proj = dx * ca + dy * sa
        perp = np.abs(-dx * sa + dy * ca)
        t = np.clip((proj - r_back) / max(r_front - r_back, 1e-4), 0.0, 1.0)
        hw = hw_back * (1.0 - t) + hw_front * t
        m = np.clip((proj - r_back) / aa, 0.0, 1.0) * np.clip((r_front - proj) / aa, 0.0, 1.0) * np.clip((hw - perp) / aa, 0.0, 1.0)
        c = np.array(col, dtype=np.float32)
        return img * (1.0 - m[:, :, None]) + c * m[:, :, None]

    # Classic 10:10 watchmaker pose!
    img = draw_tapered_hand(305.0, -0.17, 0.57, 0.060, 0.040, (0.012, 0.012, 0.018))  # hour
    img = draw_tapered_hand(59.0, -0.18, 0.84, 0.048, 0.030, (0.012, 0.012, 0.018))   # minute
    # Iconic vivid Swiss SBB red lollipop second hand (kelle)
    red = np.array([0.86, 0.04, 0.04], dtype=np.float32)
    img = draw_tapered_hand(188.0, -0.25, 0.62, 0.020, 0.018, (0.86, 0.04, 0.04))
    ang_s = math.radians(188.0 - 90.0)
    lx, ly = math.cos(ang_s) * 0.59, math.sin(ang_s) * 0.59
    dl = np.sqrt((dx - lx) ** 2 + (dy - ly) ** 2)
    disc = np.clip((0.115 - dl) / aa, 0.0, 1.0)
    img = img * (1.0 - disc[:, :, None]) + red * disc[:, :, None]
    hub = np.clip((0.042 - r) / aa, 0.0, 1.0)
    img = img * (1.0 - hub[:, :, None]) + red * hub[:, :, None]
    return np.clip(img, 0.0, 1.0)


def gen_sbb_station_sign(res_w: int = 768, res_h: int = 192, label: str = "SION", sub: bool = True) -> np.ndarray:
    """Deep SBB cobalt blue enamel station signboard with white text and red-white Swiss cross mark."""
    img = np.zeros((res_h, res_w, 3), dtype=np.float32)
    img[:, :] = np.array([0.02, 0.13, 0.39], dtype=np.float32)  # authentic rich SBB cobalt
    # Crisp thin white inner frame border
    pad = 8
    img[pad:pad+4, pad:res_w-pad] = 0.94
    img[res_h-pad-4:res_h-pad, pad:res_w-pad] = 0.94
    img[pad:res_h-pad, pad:pad+4] = 0.94
    img[pad:res_h-pad, res_w-pad-4:res_w-pad] = 0.94

    if sub:
        # Classic SBB red double-arrow badge on the left
        bx0, bx1, by0, by1 = 28, 126, 48, res_h - 48
        img[by0:by1, bx0:bx1] = np.array([0.82, 0.08, 0.08], dtype=np.float32)
        yy, xx = np.mgrid[0:res_h, 0:res_w].astype(np.float32)
        cy = (by0 + by1) * 0.5
        cx = (bx0 + bx1) * 0.5
        d_bar = (np.abs(yy - cy) < 5.5) & (xx > bx0 + 16) & (xx < bx1 - 16)
        d_v = (np.abs(xx - cx) < 5.5) & (yy > by0 + 20) & (yy < by1 - 20)
        al = _draw_segment_sdf(xx, yy, bx0 + 18, cy, bx0 + 34, cy - 16) < 4.5
        al2 = _draw_segment_sdf(xx, yy, bx0 + 18, cy, bx0 + 34, cy + 16) < 4.5
        ar = _draw_segment_sdf(xx, yy, bx1 - 18, cy, bx1 - 34, cy - 16) < 4.5
        ar2 = _draw_segment_sdf(xx, yy, bx1 - 18, cy, bx1 - 34, cy + 16) < 4.5
        m_logo = d_bar | d_v | al | al2 | ar | ar2
        img[m_logo] = 0.96
        _render_text(img, label, 152, 34, 62, 122, 18, 9.5, (0.97, 0.97, 0.97))
        _render_text(img, "SBB.CFF.FFS", 482, 68, 19, 52, 5, 3.0, (0.92, 0.94, 0.98))
    else:
        total_w = len(label) * 76 + (len(label) - 1) * 26
        _render_text(img, label, (res_w - total_w) * 0.5, 28, 76, 136, 26, 11.0, (0.97, 0.97, 0.97))
    return np.clip(img, 0.0, 1.0)


def gen_track_number_sign(num: str, res: int = 192) -> np.ndarray:
    """Swiss yellow-black/navy track indicator board matching gare_de_sion_tracks_platforms.jpg."""
    img = np.zeros((res, res, 3), dtype=np.float32)
    img[:, :] = np.array([0.92, 0.78, 0.16], dtype=np.float32)  # crisp rail yellow
    # dark slate border
    b = 12
    img[:b, :] = 0.10
    img[-b:, :] = 0.10
    img[:, :b] = 0.10
    img[:, -b:] = 0.10
    _render_text(img, num, 42, 30, 108, 132, 0, 12.0, (0.08, 0.09, 0.12))
    return np.clip(img, 0.0, 1.0)


def gen_sector_m_sign(res: int = 192, label: str = "M") -> np.ndarray:
    """Swiss SBB overhead sector plaque ('M' / 'M1') matching refs/gare_cff.jpg."""
    img = np.zeros((res, res, 3), dtype=np.float32)
    img[:, :] = np.array([0.93, 0.94, 0.95], dtype=np.float32)
    b = 14
    img[:b, :] = 0.08
    img[-b:, :] = 0.08
    img[:, :b] = 0.08
    img[:, -b:] = 0.08
    if len(label) == 1:
        _render_text(img, label, 36, 30, 120, 132, 0, 13.0, (0.06, 0.08, 0.14))
    else:
        _render_text(img, label, 22, 36, 68, 120, 10, 10.5, (0.06, 0.08, 0.14))
    return np.clip(img, 0.0, 1.0)


def gen_no_cross_sign(res_w: int = 384, res_h: int = 192) -> np.ndarray:
    """Swiss SBB cobalt-blue platform-end safety notice ('NE PAS PASSER / VOIES') matching refs/gare_cff.jpg."""
    img = np.zeros((res_h, res_w, 3), dtype=np.float32)
    img[:, :] = np.array([0.03, 0.18, 0.46], dtype=np.float32)
    pad = 8
    img[pad:pad+4, pad:res_w-pad] = 0.94
    img[res_h-pad-4:res_h-pad, pad:res_w-pad] = 0.94
    img[pad:res_h-pad, pad:pad+4] = 0.94
    img[pad:res_h-pad, res_w-pad-4:res_w-pad] = 0.94
    _render_text(img, "NE PAS", 64, 34, 34, 48, 10, 4.5, (0.96, 0.96, 0.96))
    _render_text(img, "PASSER", 58, 108, 34, 48, 10, 4.5, (0.96, 0.96, 0.96))
    return np.clip(img, 0.0, 1.0)


def gen_buffet_sign(res_w: int = 768, res_h: int = 128) -> np.ndarray:
    """Warm burgundy-red & gold enamel Buffet de la Gare fascia plaque."""
    img = np.zeros((res_h, res_w, 3), dtype=np.float32)
    img[:, :] = np.array([0.42, 0.09, 0.10], dtype=np.float32)
    img[6:10, 8:res_w-8] = np.array([0.84, 0.69, 0.36], dtype=np.float32)
    img[res_h-10:res_h-6, 8:res_w-8] = np.array([0.84, 0.69, 0.36], dtype=np.float32)
    _render_text(img, "BUFFET DE LA GARE", 54, 34, 31, 60, 8, 4.4, (0.95, 0.87, 0.62))
    return np.clip(img, 0.0, 1.0)


def gen_limestone_ashlar(res: int = 384, seed: int = 11) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Warm Swiss Valais dressed limestone/sandstone ashlar courses."""
    rng = np.random.default_rng(seed)
    n1 = _fbm_tileable(res, 5, seed=seed, base_freq=4)
    n2 = _fbm_tileable(res, 4, seed=seed + 7, base_freq=8)
    rows = 8
    cols = 4
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)
    ry = (yy / res) * rows
    row_idx = np.floor(ry).astype(np.int32)
    row_f = ry - row_idx
    stag = (row_idx % 2) * 0.5
    rx = (xx / res) * cols + stag
    col_idx = np.floor(rx).astype(np.int32) % cols
    col_f = rx - np.floor(rx)
    # Crisp mortar seams
    mh = np.minimum(row_f, 1.0 - row_f)
    mv = np.minimum(col_f, 1.0 - col_f)
    mortar = (mh < 0.038) | (mv < 0.022)
    bevel = np.clip(np.minimum(mh / 0.09, mv / 0.055), 0.0, 1.0)
    # Per-block warm limestone tint
    block_tone = rng.uniform(-0.045, 0.045, size=(rows, cols)).astype(np.float32)[row_idx % rows, col_idx]
    base = np.array([0.65, 0.60, 0.52], dtype=np.float32)[None, None, :]
    albedo = base + (block_tone + (n1 - 0.5) * 0.07 + (n2 - 0.5) * 0.03)[:, :, None]
    albedo[mortar] = np.array([0.50, 0.47, 0.42], dtype=np.float32)
    height = (0.35 + 0.50 * bevel + 0.15 * n1) * (~mortar).astype(np.float32) + 0.12 * mortar.astype(np.float32)
    normal = _height_to_normal(height, strength=3.2)
    ao = np.clip(0.68 + 0.32 * bevel, 0.0, 1.0)
    rough = np.clip(0.76 + 0.14 * n2 + 0.10 * mortar.astype(np.float32), 0.55, 0.96)
    metal = np.zeros_like(rough)
    orm = np.stack([ao, rough, metal], axis=-1)
    return np.clip(albedo, 0.0, 1.0), normal, orm


def gen_cream_plaster(res: int = 384, seed: int = 23) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Warm Valais civic lime-plaster / stucco facade."""
    n1 = _fbm_tileable(res, 5, seed=seed, base_freq=4)
    n2 = _fbm_tileable(res, 5, seed=seed + 13, base_freq=10)
    streak = _fbm_tileable(res, 3, seed=seed + 29, base_freq=6)
    streak_v = streak.mean(axis=0, keepdims=True)
    base = np.array([0.79, 0.73, 0.61], dtype=np.float32)[None, None, :]
    albedo = base + ((n1 - 0.5) * 0.065 + (n2 - 0.5) * 0.035 - 0.035 * streak_v)[:, :, None]
    height = 0.5 + 0.30 * (n2 - 0.5) + 0.20 * (n1 - 0.5)
    normal = _height_to_normal(height, strength=1.5)
    ao = np.clip(0.90 + 0.10 * n1, 0.75, 1.0)
    rough = np.clip(0.80 + 0.12 * n2, 0.65, 0.95)
    orm = np.stack([ao, rough, np.zeros_like(rough)], axis=-1)
    return np.clip(albedo, 0.0, 1.0), normal, orm


def gen_valais_slate(res: int = 384, seed: int = 37) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Dark charcoal-blue overlapping Valais slate roof shingles."""
    rng = np.random.default_rng(seed)
    n1 = _fbm_tileable(res, 4, seed=seed, base_freq=6)
    rows = 12
    cols = 8
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)
    ry = (yy / res) * rows
    ri = np.floor(ry).astype(np.int32)
    rf = ry - ri
    rx = (xx / res) * cols + (ri % 2) * 0.5
    ci = np.floor(rx).astype(np.int32) % cols
    cf = rx - np.floor(rx)
    tone = rng.uniform(-0.04, 0.045, size=(rows, cols)).astype(np.float32)[ri % rows, ci]
    blue_shift = rng.uniform(-0.015, 0.025, size=(rows, cols)).astype(np.float32)[ri % rows, ci]
    # Overlapping shingle ramp + dark bottom shadow line
    lap_shadow = np.clip(rf / 0.16, 0.45, 1.0)
    gap = (np.minimum(cf, 1.0 - cf) < 0.025)
    base = np.array([0.14, 0.16, 0.20], dtype=np.float32)[None, None, :]
    albedo = base + (tone + (n1 - 0.5) * 0.05)[:, :, None]
    albedo[:, :, 2] += blue_shift
    albedo *= lap_shadow[:, :, None]
    albedo[gap] *= 0.48
    height = (0.25 + 0.65 * rf + 0.10 * n1) * (~gap).astype(np.float32)
    normal = _height_to_normal(height, strength=4.2)
    ao = np.clip(0.58 + 0.42 * lap_shadow, 0.0, 1.0) * (~gap).astype(np.float32) + 0.25 * gap.astype(np.float32)
    rough = np.clip(0.52 + 0.20 * n1, 0.36, 0.80)
    orm = np.stack([ao, rough, np.full_like(rough, 0.08)], axis=-1)
    return np.clip(albedo, 0.0, 1.0), normal, orm


def gen_corrugated_canopy(res: int = 384, seed: int = 43) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Weathered anthracite corrugated metal platform canopy roof (matched to gare_de_sion_tracks_platforms.jpg)."""
    n1 = _fbm_tileable(res, 4, seed=seed, base_freq=6)
    xx = np.linspace(0.0, 2.0 * math.pi * 24.0, res, endpoint=False, dtype=np.float32)[None, :]
    wave = np.broadcast_to(0.5 + 0.5 * np.sin(xx), (res, res))
    base = np.array([0.21, 0.23, 0.25], dtype=np.float32)[None, None, :]
    albedo = base * (0.76 + 0.30 * wave)[:, :, None] + ((n1 - 0.5) * 0.045)[:, :, None]
    # Subtle warm rust-dust weathering streak
    albedo[:, :, 0] += 0.018 * (n1 > 0.58)
    height = 0.15 + 0.72 * wave + 0.08 * n1
    normal = _height_to_normal(height, strength=4.6)
    ao = np.clip(0.60 + 0.40 * wave, 0.0, 1.0)
    rough = np.clip(0.46 + 0.22 * n1, 0.30, 0.76)
    metal = np.full_like(rough, 0.62)
    orm = np.stack([ao, rough, metal], axis=-1)
    return np.clip(albedo, 0.0, 1.0), normal, orm


def gen_platform_concrete(res: int = 384, seed: int = 59) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Cool weathered grey Swiss SBB railway platform asphalt / brushed concrete (zero warm cobble/beige tile!)."""
    n_macro = _fbm_tileable(res, 5, seed=seed, base_freq=4)
    n_med = _fbm_tileable(res, 4, seed=seed + 5, base_freq=12)
    n_grit = _fbm_tileable(res, 3, seed=seed + 11, base_freq=48)
    # Subtle longitudinal brushed/foot-traffic streaks along platform axis
    streak = _fbm_tileable(res, 4, seed=seed + 17, base_freq=6)
    streak_u = streak.mean(axis=1, keepdims=True)
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)
    # Restrained expansion seams (only 2 per tile, soft tar-filled hairline, no bathroom-tile grid!)
    jy = (yy / res) * 2.0
    jx = (xx / res) * 2.0
    dy = np.minimum(jy - np.floor(jy), 1.0 - (jy - np.floor(jy)))
    dx = np.minimum(jx - np.floor(jx), 1.0 - (jx - np.floor(jx)))
    joint = (dy < 0.006) | (dx < 0.006)
    # Authentic cool weathered Swiss railway tarmac/concrete slate-grey
    base = np.array([0.39, 0.41, 0.44], dtype=np.float32)[None, None, :]
    albedo = base + ((n_macro - 0.5) * 0.075 + (n_med - 0.5) * 0.045 + (n_grit - 0.5) * 0.040 - (streak_u - 0.5) * 0.035)[:, :, None]
    # Cool mineral aggregate flecks (pale quartz + dark basalt grit)
    peb_hi = (n_grit > 0.72).astype(np.float32)[:, :, None]
    peb_lo = (n_grit < 0.26).astype(np.float32)[:, :, None]
    albedo = albedo + 0.055 * peb_hi - 0.045 * peb_lo
    albedo[joint] *= 0.70
    height = 0.55 + 0.24 * n_grit + 0.14 * n_med - 0.30 * joint.astype(np.float32)
    normal = _height_to_normal(height, strength=2.6)
    ao = np.clip(0.84 + 0.14 * n_macro - 0.24 * joint.astype(np.float32), 0.38, 1.0)
    rough = np.clip(0.86 + 0.10 * n_grit + 0.04 * (1.0 - n_macro), 0.78, 0.97)
    orm = np.stack([ao, rough, np.zeros_like(rough)], axis=-1)
    return np.clip(albedo, 0.0, 1.0), normal, orm


def gen_platform_coping(res: int = 256, seed: int = 67) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Cool weathered pale-grey Swiss precast concrete platform edge coping slabs."""
    n1 = _fbm_tileable(res, 4, seed=seed, base_freq=6)
    n2 = _fbm_tileable(res, 3, seed=seed + 9, base_freq=24)
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)
    jx = (xx / res) * 4.0
    dx = np.minimum(jx - np.floor(jx), 1.0 - (jx - np.floor(jx)))
    seam = dx < 0.016
    base = np.array([0.58, 0.60, 0.62], dtype=np.float32)[None, None, :]
    albedo = base + ((n1 - 0.5) * 0.07 + (n2 - 0.5) * 0.04)[:, :, None]
    albedo[seam] *= 0.62
    height = 0.62 + 0.22 * n2 - 0.42 * seam.astype(np.float32)
    normal = _height_to_normal(height, strength=2.8)
    ao = np.clip(0.86 + 0.12 * n1 - 0.30 * seam.astype(np.float32), 0.35, 1.0)
    rough = np.clip(0.84 + 0.12 * n2, 0.74, 0.96)
    orm = np.stack([ao, rough, np.zeros_like(rough)], axis=-1)
    return np.clip(albedo, 0.0, 1.0), normal, orm


def gen_tactile_yellow(res: int = 256, seed: int = 73) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Swiss SBB ribbed tactile yellow platform safety warning strip with raised guidance bars."""
    n1 = _fbm_tileable(res, 4, seed=seed, base_freq=8)
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)
    # 6 crisp parallel tactile guidance ribs running along platform axis
    rib = 0.5 + 0.5 * np.sin((yy / res) * 6.0 * 2.0 * math.pi)
    rib_sharp = np.clip((rib - 0.35) / 0.30, 0.0, 1.0)
    base = np.array([0.92, 0.76, 0.11], dtype=np.float32)[None, None, :]
    # Subtle weathered rail-dust darkening in rib valleys
    albedo = base * (0.78 + 0.24 * rib_sharp)[:, :, None] + ((n1 - 0.5) * 0.05)[:, :, None]
    height = 0.22 + 0.70 * rib_sharp + 0.08 * n1
    normal = _height_to_normal(height, strength=4.5)
    ao = np.clip(0.68 + 0.32 * rib_sharp, 0.45, 1.0)
    rough = np.clip(0.76 + 0.14 * n1, 0.62, 0.92)
    orm = np.stack([ao, rough, np.zeros_like(rough)], axis=-1)
    return np.clip(albedo, 0.0, 1.0), normal, orm


def gen_window_warm(res: int = 256, seed: int = 71) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Seamless deep reflective blue-slate glass with soft warm amber interior station lobby glow."""
    n1 = _fbm_tileable(res, 3, seed=seed, base_freq=4)
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)
    u = xx / res
    v = yy / res
    # Smoothly periodic vertical lobe (zero horizontal wrap seam at any UV offset!)
    cool = np.array([0.11, 0.19, 0.28], dtype=np.float32)
    warm = np.array([0.62, 0.45, 0.25], dtype=np.float32)
    v_lobe = 0.5 - 0.5 * np.cos(2.0 * math.pi * v)
    u_lobe = 0.55 + 0.45 * (0.5 - 0.5 * np.cos(2.0 * math.pi * u))
    glow = (v_lobe ** 1.6) * u_lobe * (0.70 + 0.30 * n1) * 0.72
    albedo = cool[None, None, :] * (1.0 - glow[:, :, None]) + warm[None, None, :] * glow[:, :, None]
    normal = np.full((res, res, 3), [0.5, 0.5, 1.0], dtype=np.float32)
    rough = np.clip(0.10 + 0.05 * n1, 0.06, 0.20)
    metal = np.full_like(rough, 0.26)
    ao = np.ones_like(rough)
    orm = np.stack([ao, rough, metal], axis=-1)
    return np.clip(albedo, 0.0, 1.0), normal, orm


def _make_textured_mat(name: str, tex_dir: Path, albedo: np.ndarray,
                       normal: np.ndarray | None = None, orm: np.ndarray | None = None,
                       fmt: str = "JPEG", jpg_q: int = 86,
                       metallic: float = 0.0, roughness: float = 0.7,
                       normal_strength: float = 1.0,
                       emissive_strength: float = 0.0) -> bpy.types.Material:
    mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    mat.use_backface_culling = True  # doubleSided=false in glTF
    nt = mat.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])

    ext = "png" if fmt == "PNG" else "jpg"
    ap = _save_image_blender(tex_dir / f"{name}_alb.{ext}", albedo, fmt=fmt, jpg_q=jpg_q)
    a_img = bpy.data.images.load(str(ap), check_existing=False)
    a_img.colorspace_settings.name = "sRGB"
    a_img.pack()
    tex_a = nt.nodes.new("ShaderNodeTexImage")
    tex_a.image = a_img
    nt.links.new(tex_a.outputs["Color"], bsdf.inputs["Base Color"])

    if emissive_strength > 0.0:
        nt.links.new(tex_a.outputs["Color"], bsdf.inputs["Emission Color"])
        bsdf.inputs["Emission Strength"].default_value = emissive_strength

    if normal is not None:
        np_path = _save_image_blender(tex_dir / f"{name}_nrm.jpg", normal, fmt="JPEG", jpg_q=84, non_color=True)
        n_img = bpy.data.images.load(str(np_path), check_existing=False)
        n_img.colorspace_settings.name = "Non-Color"
        n_img.pack()
        tex_n = nt.nodes.new("ShaderNodeTexImage")
        tex_n.image = n_img
        nmap = nt.nodes.new("ShaderNodeNormalMap")
        nmap.inputs["Strength"].default_value = normal_strength
        nt.links.new(tex_n.outputs["Color"], nmap.inputs["Color"])
        nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])

    if orm is not None:
        op = _save_image_blender(tex_dir / f"{name}_orm.jpg", orm, fmt="JPEG", jpg_q=82, non_color=True)
        o_img = bpy.data.images.load(str(op), check_existing=False)
        o_img.colorspace_settings.name = "Non-Color"
        o_img.pack()
        tex_o = nt.nodes.new("ShaderNodeTexImage")
        tex_o.image = o_img
        sep = nt.nodes.new("ShaderNodeSeparateColor")
        nt.links.new(tex_o.outputs["Color"], sep.inputs["Color"])
        nt.links.new(sep.outputs["Green"], bsdf.inputs["Roughness"])
        nt.links.new(sep.outputs["Blue"], bsdf.inputs["Metallic"])
    else:
        bsdf.inputs["Roughness"].default_value = roughness
        bsdf.inputs["Metallic"].default_value = metallic

    return mat


def _make_solid_mat(name: str, srgb: tuple[float, float, float],
                    metallic: float = 0.0, roughness: float = 0.65,
                    emissive: tuple[float, float, float] | None = None,
                    em_strength: float = 0.0) -> bpy.types.Material:
    mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    mat.use_backface_culling = True
    bsdf = mat.node_tree.nodes.get("Principled BSDF")
    def lin(c: float) -> float:
        return c / 12.92 if c <= 0.04045 else ((c + 0.055) / 1.055) ** 2.4
    bsdf.inputs["Base Color"].default_value = (lin(srgb[0]), lin(srgb[1]), lin(srgb[2]), 1.0)
    bsdf.inputs["Metallic"].default_value = metallic
    bsdf.inputs["Roughness"].default_value = roughness
    if emissive is not None and em_strength > 0.0:
        bsdf.inputs["Emission Color"].default_value = (lin(emissive[0]), lin(emissive[1]), lin(emissive[2]), 1.0)
        bsdf.inputs["Emission Strength"].default_value = em_strength
    return mat


def build_materials(tex_dir: Path) -> dict[str, bpy.types.Material]:
    tex_dir.mkdir(parents=True, exist_ok=True)
    m: dict[str, bpy.types.Material] = {}

    a, n, o = gen_limestone_ashlar(384, seed=11)
    m["limestone"] = _make_textured_mat("gare_limestone", tex_dir, a, n, o, normal_strength=1.1, jpg_q=84)

    a, n, o = gen_cream_plaster(384, seed=23)
    m["plaster"] = _make_textured_mat("gare_plaster", tex_dir, a, n, o, normal_strength=0.85, jpg_q=84)

    a, n, o = gen_valais_slate(384, seed=37)
    m["slate"] = _make_textured_mat("gare_slate_roof", tex_dir, a, n, o, normal_strength=1.35, jpg_q=85)

    a, n, o = gen_corrugated_canopy(384, seed=43)
    m["canopy_metal"] = _make_textured_mat("gare_canopy_metal", tex_dir, a, n, o, normal_strength=1.40, jpg_q=84)

    a, n, o = gen_platform_concrete(384, seed=59)
    m["concrete"] = _make_textured_mat("gare_concrete", tex_dir, a, n, o, normal_strength=1.15, jpg_q=84)

    a, n, o = gen_platform_coping(256, seed=67)
    m["coping_concrete"] = _make_textured_mat("gare_coping_concrete", tex_dir, a, n, o, normal_strength=1.10, jpg_q=84)

    a, n, o = gen_tactile_yellow(256, seed=73)
    m["tactile_yellow"] = _make_textured_mat("gare_tactile_yellow", tex_dir, a, n, o, normal_strength=1.30, jpg_q=84)

    a, n, o = gen_window_warm(256, seed=71)
    m["window_glass"] = _make_textured_mat("gare_window_warm", tex_dir, a, n, o, normal_strength=0.0, jpg_q=84)

    # Crisp vector signage & iconic SBB CFF FFS Mondaine clock (512px PNG for zero ringing)
    m["sbb_clock"] = _make_textured_mat("gare_sbb_clock", tex_dir, gen_sbb_clock_face(512),
                                        fmt="PNG", metallic=0.02, roughness=0.30, emissive_strength=0.04)
    m["sign_sion"] = _make_textured_mat("gare_sign_sion", tex_dir, gen_sbb_station_sign(768, 192, "SION", sub=True),
                                        fmt="PNG", metallic=0.06, roughness=0.34, emissive_strength=0.04)
    m["sign_sion_sm"] = _make_textured_mat("gare_sign_sion_sm", tex_dir, gen_sbb_station_sign(512, 160, "SION", sub=False),
                                           fmt="PNG", metallic=0.06, roughness=0.34, emissive_strength=0.04)
    m["sign_t1"] = _make_textured_mat("gare_track_1", tex_dir, gen_track_number_sign("1", 192),
                                      fmt="PNG", metallic=0.06, roughness=0.32, emissive_strength=0.06)
    m["sign_t2"] = _make_textured_mat("gare_track_2", tex_dir, gen_track_number_sign("2", 192),
                                      fmt="PNG", metallic=0.06, roughness=0.32, emissive_strength=0.06)
    m["sign_t3"] = _make_textured_mat("gare_track_3", tex_dir, gen_track_number_sign("3", 192),
                                      fmt="PNG", metallic=0.06, roughness=0.32, emissive_strength=0.06)
    m["sign_sector_m"] = _make_textured_mat("gare_track_m", tex_dir, gen_sector_m_sign(192, "M"),
                                            fmt="PNG", metallic=0.06, roughness=0.34, emissive_strength=0.04)
    m["sign_sector_m1"] = _make_textured_mat("gare_track_m1", tex_dir, gen_sector_m_sign(192, "M1"),
                                             fmt="PNG", metallic=0.06, roughness=0.34, emissive_strength=0.04)
    m["sign_no_cross"] = _make_textured_mat("gare_sign_nocross", tex_dir, gen_no_cross_sign(384, 192),
                                            fmt="PNG", metallic=0.06, roughness=0.36, emissive_strength=0.02)
    m["sign_buffet"] = _make_textured_mat("gare_sign_buffet", tex_dir, gen_buffet_sign(768, 128),
                                          fmt="PNG", metallic=0.06, roughness=0.34, emissive_strength=0.03)

    # Compact solid architectural PBR materials
    m["stone_trim"] = _make_solid_mat("gare_stone_trim", (0.70, 0.66, 0.58), metallic=0.0, roughness=0.78)
    m["coping_valais"] = _make_solid_mat("gare_coping_valais", (0.34, 0.30, 0.28), metallic=0.0, roughness=0.88)
    m["safety_white"] = _make_solid_mat("gare_safety_white", (0.86, 0.87, 0.88), metallic=0.0, roughness=0.82)
    m["plinth_dark"] = _make_solid_mat("gare_plinth_dark", (0.34, 0.35, 0.37), metallic=0.02, roughness=0.88)
    m["steel_dark"] = _make_solid_mat("gare_steel_dark", (0.14, 0.16, 0.19), metallic=0.76, roughness=0.40)
    m["steel_galv"] = _make_solid_mat("gare_steel_galv", (0.58, 0.61, 0.64), metallic=0.82, roughness=0.34)
    m["steel_weath"] = _make_solid_mat("gare_steel_weathered", (0.32, 0.25, 0.21), metallic=0.58, roughness=0.58)
    m["copper"] = _make_solid_mat("gare_copper_trim", (0.28, 0.38, 0.34), metallic=0.58, roughness=0.44)
    m["timber"] = _make_solid_mat("gare_timber_oak", (0.36, 0.24, 0.14), metallic=0.0, roughness=0.74)
    m["canopy_glass"] = _make_solid_mat("gare_canopy_glass", (0.30, 0.43, 0.52), metallic=0.22, roughness=0.12)
    m["canopy_soffit"] = _make_solid_mat("gare_canopy_soffit", (0.56, 0.58, 0.60), metallic=0.18, roughness=0.58)
    m["carpostal_yellow"] = _make_solid_mat("gare_carpostal_yellow", (0.94, 0.76, 0.05), metallic=0.06, roughness=0.32)
    m["sbb_red"] = _make_solid_mat("gare_sbb_red", (0.78, 0.07, 0.07), metallic=0.05, roughness=0.36)
    m["sbb_blue"] = _make_solid_mat("gare_sbb_blue", (0.02, 0.14, 0.42), metallic=0.08, roughness=0.34)
    m["display_dark"] = _make_solid_mat("gare_display_dark", (0.04, 0.07, 0.12), metallic=0.25, roughness=0.22,
                                        emissive=(0.18, 0.34, 0.55), em_strength=0.45)
    m["lamp_glow"] = _make_solid_mat("gare_lamp_glow", (0.98, 0.93, 0.80), metallic=0.0, roughness=0.22,
                                     emissive=(1.0, 0.90, 0.68), em_strength=1.4)
    m["terracotta"] = _make_solid_mat("gare_terracotta", (0.58, 0.30, 0.21), metallic=0.0, roughness=0.82)
    return m


# ---------------------------------------------------------------------------
# Fast Multi-Material BMesh Builder in Station-Local (u, v, y_world) Frame
# ---------------------------------------------------------------------------
class StationMeshBuilder:
    """Builds a single multi-material Blender object directly in station (u, v, y) meters.

    Convention:
      +u = East-NE along tracks
      +v = South toward tracks (so North / Place de la Gare is -v)
      +y = world elevation (meters above metadata.json baseElevationM)
    All faces automatically box-mapped with metric UVs (scale meters/repeat) or explicit planar UVs.
    """

    def __init__(self, name: str, mats: dict[str, bpy.types.Material]):
        self.name = name
        self.mats = mats
        self.mat_list: list[str] = []
        self.mat_idx: dict[str, int] = {}
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        # Track detached explicit-winding graphic faces (signs, clocks, track markers)
        # so recalc_face_normals can NEVER flip them inward for CullModeEnum.Back.
        self.explicit_outward_layer = self.bm.faces.layers.int.new("_explicit_dir")
        # 1=+u, 2=-u, 3=+v, 4=-v (station-local outward code)

    def _mi(self, mat_key: str) -> int:
        if mat_key not in self.mat_idx:
            self.mat_idx[mat_key] = len(self.mat_list)
            self.mat_list.append(mat_key)
        return self.mat_idx[mat_key]

    def _pt(self, u: float, v: float, y: float) -> Vector:
        return uvy_to_blender(u, v, y)

    def _dir_vec(self, dir_code: int) -> Vector:
        if dir_code == 1:
            return uvy_to_blender(1.0, 0.0, ANCHOR_Y) - uvy_to_blender(0.0, 0.0, ANCHOR_Y)
        if dir_code == 2:
            return uvy_to_blender(-1.0, 0.0, ANCHOR_Y) - uvy_to_blender(0.0, 0.0, ANCHOR_Y)
        if dir_code == 3:
            return uvy_to_blender(0.0, 1.0, ANCHOR_Y) - uvy_to_blender(0.0, 0.0, ANCHOR_Y)
        if dir_code == 4:
            return uvy_to_blender(0.0, -1.0, ANCHOR_Y) - uvy_to_blender(0.0, 0.0, ANCHOR_Y)
        return Vector((0.0, 0.0, 1.0))

    def _add_face_uv(self, pts: Sequence[tuple[float, float, float]], uvs: Sequence[tuple[float, float]],
                     mat: str, outward_dir: int = 0):
        verts = [self.bm.verts.new(self._pt(*p)) for p in pts]
        try:
            f = self.bm.faces.new(verts)
        except ValueError:
            return None
        f.material_index = self._mi(mat)
        f[self.explicit_outward_layer] = outward_dir
        for loop, uv in zip(f.loops, uvs):
            loop[self.uv_layer].uv = uv
        if outward_dir:
            f.normal_update()
            if f.normal.dot(self._dir_vec(outward_dir)) < 0.0:
                f.normal_flip()
        return f

    def _add_box_uv_face(self, pts: Sequence[tuple[float, float, float]], mat: str, uv_scale: float = 4.0):
        verts = [self.bm.verts.new(self._pt(*p)) for p in pts]
        try:
            f = self.bm.faces.new(verts)
        except ValueError:
            return None
        f.material_index = self._mi(mat)
        # Station-local metric triplanar UVs so courses always align cleanly with building axis!
        n_u = (pts[1][0] - pts[0][0], pts[1][1] - pts[0][1], pts[1][2] - pts[0][2])
        n_v = (pts[2][0] - pts[0][0], pts[2][1] - pts[0][1], pts[2][2] - pts[0][2])
        nx = n_u[1] * n_v[2] - n_u[2] * n_v[1]
        ny = n_u[2] * n_v[0] - n_u[0] * n_v[2]
        nz = n_u[0] * n_v[1] - n_u[1] * n_v[0]
        anx, any_, anz = abs(nx), abs(ny), abs(nz)
        inv = 1.0 / max(uv_scale, 1e-4)
        for loop, p in zip(f.loops, pts):
            pu, pv, py = p
            if anz >= anx and anz >= any_:
                loop[self.uv_layer].uv = (pu * inv, pv * inv)
            elif any_ >= anx:
                loop[self.uv_layer].uv = (pu * inv, py * inv)
            else:
                loop[self.uv_layer].uv = (pv * inv, py * inv)
        return f

    def box(self, u0: float, u1: float, v0: float, v1: float, y0: float, y1: float,
            mat: str, uv_scale: float = 4.0, skip_bottom: bool = False):
        """Closed axis-aligned box in station (u, v, y) space with outward CCW winding."""
        if u0 > u1: u0, u1 = u1, u0
        if v0 > v1: v0, v1 = v1, v0
        if y0 > y1: y0, y1 = y1, y0
        # Corners
        p000 = (u0, v0, y0)
        p100 = (u1, v0, y0)
        p110 = (u1, v1, y0)
        p010 = (u0, v1, y0)
        p001 = (u0, v0, y1)
        p101 = (u1, v0, y1)
        p111 = (u1, v1, y1)
        p011 = (u0, v1, y1)
        # Note: in station-to-Blender map, +u is +X, -v is +Y, +y is +Z (right-handed).
        # Outward CCW faces:
        self._add_box_uv_face([p001, p101, p111, p011], mat, uv_scale)  # top (+y)
        if not skip_bottom:
            self._add_box_uv_face([p010, p110, p100, p000], mat, uv_scale)  # bottom (-y)
        self._add_box_uv_face([p000, p100, p101, p001], mat, uv_scale)  # north (-v)
        self._add_box_uv_face([p110, p010, p011, p111], mat, uv_scale)  # south (+v)
        self._add_box_uv_face([p100, p110, p111, p101], mat, uv_scale)  # east (+u)
        self._add_box_uv_face([p010, p000, p001, p011], mat, uv_scale)  # west (-u)

    def quad_prism(self, pts_bot: Sequence[tuple[float, float, float]],
                   pts_top: Sequence[tuple[float, float, float]], mat: str, uv_scale: float = 4.0):
        """Extruded prism from 4 bottom corners (u,v,y) to 4 top corners (u,v,y)."""
        b0, b1, b2, b3 = pts_bot
        t0, t1, t2, t3 = pts_top
        self._add_box_uv_face([t0, t1, t2, t3], mat, uv_scale)
        self._add_box_uv_face([b3, b2, b1, b0], mat, uv_scale)
        for i in range(4):
            j = (i + 1) % 4
            self._add_box_uv_face([pts_bot[i], pts_bot[j], pts_top[j], pts_top[i]], mat, uv_scale)

    def hipped_roof(self, u0: float, u1: float, v0: float, v1: float,
                    y_eave: float, y_ridge: float, hip_inset: float,
                    mat_roof: str, mat_soffit: str = "timber", thickness: float = 0.22,
                    uv_scale: float = 3.2):
        """Solid overhanging hipped roof with flat soffit underside (zero paper-thin planes)."""
        if u0 > u1: u0, u1 = u1, u0
        if v0 > v1: v0, v1 = v1, v0
        vm = 0.5 * (v0 + v1)
        ru0 = u0 + min(hip_inset, (u1 - u0) * 0.42)
        ru1 = u1 - min(hip_inset, (u1 - u0) * 0.42)
        e0 = (u0, v0, y_eave)  # NW
        e1 = (u1, v0, y_eave)  # NE
        e2 = (u1, v1, y_eave)  # SE
        e3 = (u0, v1, y_eave)  # SW
        r0 = (ru0, vm, y_ridge)
        r1 = (ru1, vm, y_ridge)
        # Slopes
        self._add_box_uv_face([e0, e1, r1, r0], mat_roof, uv_scale)  # north slope
        self._add_box_uv_face([e2, e3, r0, r1], mat_roof, uv_scale)  # south slope
        self._add_box_uv_face([e1, e2, r1], mat_roof, uv_scale)      # east hip
        self._add_box_uv_face([e3, e0, r0], mat_roof, uv_scale)      # west hip
        # Thick soffit fascia skirt down by thickness
        s0 = (u0, v0, y_eave - thickness)
        s1 = (u1, v0, y_eave - thickness)
        s2 = (u1, v1, y_eave - thickness)
        s3 = (u0, v1, y_eave - thickness)
        self._add_box_uv_face([s3, s2, s1, s0], mat_soffit, uv_scale)
        self._add_box_uv_face([s0, s1, e1, e0], mat_soffit, uv_scale)
        self._add_box_uv_face([s2, s3, e3, e2], mat_soffit, uv_scale)
        self._add_box_uv_face([s1, s2, e2, e1], mat_soffit, uv_scale)
        self._add_box_uv_face([s3, s0, e0, e3], mat_soffit, uv_scale)

    def sign_panel(self, uc: float, vc: float, yc: float, width: float, height: float,
                   depth: float, facing: str, mat_face: str, mat_back: str = "steel_dark"):
        """3D framed signboard with exact [0..1] planar UVs on the graphic face(s)."""
        hw, hh, hd = width * 0.5, height * 0.5, depth * 0.5
        if facing in ("N", "S", "NS"):
            self.box(uc - hw - 0.06, uc + hw + 0.06, vc - hd, vc + hd, yc - hh - 0.06, yc + hh + 0.06, mat_back, 2.0)
            if facing in ("N", "NS"):
                vn = vc - hd - 0.015
                self._add_face_uv(
                    [(uc + hw, vn, yc - hh), (uc - hw, vn, yc - hh), (uc - hw, vn, yc + hh), (uc + hw, vn, yc + hh)],
                    [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)],
                    mat_face,
                    outward_dir=4,  # -v (North)
                )
            if facing in ("S", "NS"):
                vs = vc + hd + 0.015
                self._add_face_uv(
                    [(uc - hw, vs, yc - hh), (uc + hw, vs, yc - hh), (uc + hw, vs, yc + hh), (uc - hw, vs, yc + hh)],
                    [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)],
                    mat_face,
                    outward_dir=3,  # +v (South)
                )
        elif facing in ("E", "W", "EW"):
            self.box(uc - hd, uc + hd, vc - hw - 0.05, vc + hw + 0.05, yc - hh - 0.05, yc + hh + 0.05, mat_back, 2.0)
            if facing in ("E", "EW"):
                ue = uc + hd + 0.015
                self._add_face_uv(
                    [(ue, vc + hw, yc - hh), (ue, vc - hw, yc - hh), (ue, vc - hw, yc + hh), (ue, vc + hw, yc + hh)],
                    [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)],
                    mat_face,
                    outward_dir=1,  # +u (East)
                )
            if facing in ("W", "EW"):
                uw = uc - hd - 0.015
                self._add_face_uv(
                    [(uw, vc - hw, yc - hh), (uw, vc + hw, yc - hh), (uw, vc + hw, yc + hh), (uw, vc - hw, yc + hh)],
                    [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)],
                    mat_face,
                    outward_dir=2,  # -u (West)
                )

    def sbb_clock(self, uc: float, vc: float, yc: float, radius: float, thickness: float,
                  facing: str = "N", segs: int = 24):
        """Iconic round Swiss SBB CFF FFS station clock drum with brushed aluminum rim."""
        ht = thickness * 0.5
        if facing in ("N", "S", "NS"):
            # Cylindrical casing along v axis
            v0, v1 = vc - ht, vc + ht
            ring0, ring1 = [], []
            for i in range(segs):
                a = 2.0 * math.pi * i / segs
                ring0.append((uc + math.cos(a) * radius, v0, yc + math.sin(a) * radius))
                ring1.append((uc + math.cos(a) * radius, v1, yc + math.sin(a) * radius))
            for i in range(segs):
                j = (i + 1) % segs
                self._add_box_uv_face([ring0[i], ring0[j], ring1[j], ring1[i]], "steel_galv", 1.0)
            # Clock dials
            if facing in ("N", "NS"):
                vn = v0 - 0.012
                pts = [(uc - math.cos(2.0 * math.pi * i / segs) * radius * 0.96, vn,
                        yc + math.sin(2.0 * math.pi * i / segs) * radius * 0.96) for i in range(segs)]
                uvs = [(0.5 + 0.49 * math.cos(2.0 * math.pi * i / segs),
                        0.5 + 0.49 * math.sin(2.0 * math.pi * i / segs)) for i in range(segs)]
                self._add_face_uv(pts, uvs, "sbb_clock", outward_dir=4)  # -v (North)
            else:
                self._add_box_uv_face(list(reversed(ring0)), "steel_galv", 1.0)
            if facing in ("S", "NS"):
                vs = v1 + 0.012
                pts = [(uc + math.cos(2.0 * math.pi * i / segs) * radius * 0.96, vs,
                        yc + math.sin(2.0 * math.pi * i / segs) * radius * 0.96) for i in range(segs)]
                uvs = [(0.5 + 0.49 * math.cos(2.0 * math.pi * i / segs),
                        0.5 + 0.49 * math.sin(2.0 * math.pi * i / segs)) for i in range(segs)]
                self._add_face_uv(pts, uvs, "sbb_clock", outward_dir=3)  # +v (South)
            else:
                self._add_box_uv_face(ring1, "steel_galv", 1.0)
        elif facing == "EW":
            # Facing East/West along platforms (classic hanging platform clock!)
            u0, u1 = uc - ht, uc + ht
            ring0, ring1 = [], []
            for i in range(segs):
                a = 2.0 * math.pi * i / segs
                ring0.append((u0, vc + math.cos(a) * radius, yc + math.sin(a) * radius))
                ring1.append((u1, vc + math.cos(a) * radius, yc + math.sin(a) * radius))
            for i in range(segs):
                j = (i + 1) % segs
                self._add_box_uv_face([ring0[j], ring0[i], ring1[i], ring1[j]], "steel_galv", 1.0)
            # East (+u)
            pts_e = [(u1 + 0.012, vc - math.cos(2.0 * math.pi * i / segs) * radius * 0.96,
                      yc + math.sin(2.0 * math.pi * i / segs) * radius * 0.96) for i in range(segs)]
            uvs = [(0.5 + 0.49 * math.cos(2.0 * math.pi * i / segs),
                    0.5 + 0.49 * math.sin(2.0 * math.pi * i / segs)) for i in range(segs)]
            self._add_face_uv(pts_e, uvs, "sbb_clock", outward_dir=1)  # +u (East)
            # West (-u)
            pts_w = [(u0 - 0.012, vc + math.cos(2.0 * math.pi * i / segs) * radius * 0.96,
                      yc + math.sin(2.0 * math.pi * i / segs) * radius * 0.96) for i in range(segs)]
            self._add_face_uv(pts_w, uvs, "sbb_clock", outward_dir=2)  # -u (West)

    def arched_opening_facade(self, uc: float, v_wall: float, y_sill: float, y_spring: float,
                              width: float, depth: float, outward_sign: float,
                              mat_glass: str = "window_glass", mat_trim: str = "stone_trim",
                              mat_frame: str = "steel_dark", is_portal: bool = False,
                              segs: int = 8):
        """Recessed arched portal or window with limestone voussoir arch, keystone, pilasters, mullions."""
        hw = width * 0.5
        r = hw
        # outward_sign: -1.0 for North (-v), +1.0 for South (+v)
        v_out = v_wall + outward_sign * 0.24
        v_gl = v_wall + outward_sign * 0.06
        # Recessed glass jamb & arched head box
        self.box(uc - hw, uc + hw, min(v_wall, v_gl), max(v_wall, v_gl), y_sill, y_spring, mat_glass, 2.8)
        # Arched glass lunette
        for i in range(segs):
            a0 = math.pi * i / segs
            a1 = math.pi * (i + 1) / segs
            p0 = (uc - math.cos(a0) * r, v_gl, y_spring + math.sin(a0) * r)
            p1 = (uc - math.cos(a1) * r, v_gl, y_spring + math.sin(a1) * r)
            pc = (uc, v_gl, y_spring)
            if outward_sign > 0:
                self._add_box_uv_face([pc, p1, p0], mat_glass, 2.6)
            else:
                self._add_box_uv_face([pc, p0, p1], mat_glass, 2.6)

        # Bronze/dark-steel frame & mullions
        ft = 0.085
        self.box(uc - hw - 0.04, uc - hw + ft, min(v_wall, v_gl + outward_sign * 0.09),
                 max(v_wall, v_gl + outward_sign * 0.09), y_sill, y_spring, mat_frame, 1.0)
        self.box(uc + hw - ft, uc + hw + 0.04, min(v_wall, v_gl + outward_sign * 0.09),
                 max(v_wall, v_gl + outward_sign * 0.09), y_sill, y_spring, mat_frame, 1.0)
        # Central vertical mullion(s)
        if is_portal:
            for mu in (uc - width * 0.17, uc + width * 0.17):
                self.box(mu - 0.04, mu + 0.04, min(v_gl, v_gl + outward_sign * 0.10),
                         max(v_gl, v_gl + outward_sign * 0.10), y_sill, y_spring, mat_frame, 1.0)
        else:
            self.box(uc - 0.035, uc + 0.035, min(v_gl, v_gl + outward_sign * 0.08),
                     max(v_gl, v_gl + outward_sign * 0.08), y_sill, y_spring + r * 0.92, mat_frame, 1.0)
        # Horizontal transom bar at springing line
        self.box(uc - hw, uc + hw, min(v_gl, v_gl + outward_sign * 0.11),
                 max(v_gl, v_gl + outward_sign * 0.11), y_spring - 0.07, y_spring + 0.07, mat_frame, 1.0)

        # Stone surround pilasters + projecting sill + radiating voussoir arch ring
        jw = 0.28 if is_portal else 0.20
        self.box(uc - hw - jw, uc - hw + 0.01, min(v_wall, v_out), max(v_wall, v_out),
                 y_sill, y_spring + 0.05, mat_trim, 2.5)
        self.box(uc + hw - 0.01, uc + hw + jw, min(v_wall, v_out), max(v_wall, v_out),
                 y_sill, y_spring + 0.05, mat_trim, 2.5)
        # Impost caps
        self.box(uc - hw - jw - 0.08, uc - hw + 0.06, min(v_wall, v_out + outward_sign * 0.10),
                 max(v_wall, v_out + outward_sign * 0.10), y_spring - 0.08, y_spring + 0.12, mat_trim, 2.0)
        self.box(uc + hw - 0.06, uc + hw + jw + 0.08, min(v_wall, v_out + outward_sign * 0.10),
                 max(v_wall, v_out + outward_sign * 0.10), y_spring - 0.08, y_spring + 0.12, mat_trim, 2.0)
        if not is_portal:
            self.box(uc - hw - jw - 0.10, uc + hw + jw + 0.10, min(v_wall, v_out + outward_sign * 0.18),
                     max(v_wall, v_out + outward_sign * 0.18), y_sill - 0.22, y_sill + 0.02, mat_trim, 2.0)
        else:
            # Granite entrance step threshold
            self.box(uc - hw - 0.25, uc + hw + 0.25, min(v_wall, v_wall + outward_sign * 0.72),
                     max(v_wall, v_wall + outward_sign * 0.72), y_sill - 0.18, y_sill + 0.04, "plinth_dark", 2.0)

        # Voussoir arch segments
        r_out = r + (0.42 if is_portal else 0.30)
        for i in range(segs):
            a0 = math.pi * i / segs
            a1 = math.pi * (i + 1) / segs
            is_key = (i == segs // 2 - 1 or i == segs // 2) and False
            p_i0 = (uc - math.cos(a0) * r, v_wall, y_spring + math.sin(a0) * r)
            p_i1 = (uc - math.cos(a1) * r, v_wall, y_spring + math.sin(a1) * r)
            p_o1 = (uc - math.cos(a1) * r_out, v_wall, y_spring + math.sin(a1) * r_out)
            p_o0 = (uc - math.cos(a0) * r_out, v_wall, y_spring + math.sin(a0) * r_out)
            vp = v_out + outward_sign * 0.05
            q_i0 = (p_i0[0], vp, p_i0[2])
            q_i1 = (p_i1[0], vp, p_i1[2])
            q_o1 = (p_o1[0], vp, p_o1[2])
            q_o0 = (p_o0[0], vp, p_o0[2])
            self.quad_prism([p_i0, p_i1, p_o1, p_o0], [q_i0, q_i1, q_o1, q_o0], mat_trim, 2.0)
        # Carved protruding limestone keystone at crown
        kw = 0.24 if is_portal else 0.18
        self.box(uc - kw, uc + kw, min(v_wall, v_out + outward_sign * 0.22),
                 max(v_wall, v_out + outward_sign * 0.22),
                 y_spring + r - 0.08, y_spring + r_out + 0.22, mat_trim, 1.5)

    def dormer(self, uc: float, v_front: float, y_base: float, width: float, height: float,
               depth: float, outward_sign: float):
        """Gabled copper-trimmed dormer with recessed arched/framed window."""
        hw = width * 0.5
        v_back = v_front - outward_sign * depth
        # Cheeks & core
        self.box(uc - hw, uc + hw, min(v_front, v_back), max(v_front, v_back),
                 y_base, y_base + height, "copper", 2.0)
        # Framed window face
        v_g = v_front + outward_sign * 0.05
        self.box(uc - hw * 0.68, uc + hw * 0.68, min(v_front, v_g), max(v_front, v_g),
                 y_base + 0.16, y_base + height - 0.14, "window_glass", 2.0)
        self.box(uc - hw * 0.72, uc + hw * 0.72, min(v_front, v_g + outward_sign * 0.06),
                 max(v_front, v_g + outward_sign * 0.06), y_base + 0.06, y_base + 0.18, "stone_trim", 1.5)
        self.box(uc - 0.03, uc + 0.03, min(v_front, v_g + outward_sign * 0.06),
                 max(v_front, v_g + outward_sign * 0.06), y_base + 0.16, y_base + height - 0.14, "steel_dark", 1.0)
        # Pitched copper gable cap
        ow = hw + 0.18
        yf = y_base + height
        yr = yf + height * 0.58
        v0 = min(v_front + outward_sign * 0.25, v_back)
        v1 = max(v_front + outward_sign * 0.25, v_back)
        self.quad_prism(
            [(uc - ow, v0, yf), (uc, v0, yr), (uc, v1, yr), (uc - ow, v1, yf)],
            [(uc - ow, v0, yf - 0.10), (uc, v0, yr - 0.10), (uc, v1, yr - 0.10), (uc - ow, v1, yf - 0.10)],
            "slate", 2.0,
        )
        self.quad_prism(
            [(uc, v0, yr), (uc + ow, v0, yf), (uc + ow, v1, yf), (uc, v1, yr)],
            [(uc, v0, yr - 0.10), (uc + ow, v0, yf - 0.10), (uc + ow, v1, yf - 0.10), (uc, v1, yr - 0.10)],
            "slate", 2.0,
        )
        # Gable front tympanum triangle
        vf = v_front + outward_sign * 0.08
        tri = [(uc - hw, vf, yf), (uc + hw, vf, yf), (uc, vf, yr - 0.08)]
        if outward_sign < 0:
            tri = [tri[1], tri[0], tri[2]]
        self._add_box_uv_face(tri, "copper", 1.5)

    def chimney(self, uc: float, vc: float, y0: float, y1: float, wu: float = 1.4, wv: float = 0.9):
        """Limestone chimney stack with stepped cap and twin terracotta flue pots."""
        self.box(uc - wu * 0.5, uc + wu * 0.5, vc - wv * 0.5, vc + wv * 0.5, y0, y1, "limestone", 3.0)
        self.box(uc - wu * 0.62, uc + wu * 0.62, vc - wv * 0.62, vc + wv * 0.62, y1, y1 + 0.24, "stone_trim", 2.0)
        for off_u in (-wu * 0.22, wu * 0.22):
            self.box(uc + off_u - 0.14, uc + off_u + 0.14, vc - 0.14, vc + 0.14,
                     y1 + 0.24, y1 + 0.68, "terracotta", 1.0)

    def carpostal_shelter(self, u0: float, u1: float, v_front: float, v_back: float, y_base: float):
        """Sleek modern Swiss CarPostal / Place de la Gare forecourt glass & steel shelter."""
        # Concrete curb pad
        self.box(u0 - 0.3, u1 + 0.3, v_front - 0.2, v_back + 0.2, Y_FOUND_STATION, y_base + 0.08, "concrete", 3.0)
        yt = y_base + 3.05
        # Anthracite cantilevered steel roof + subtle front CarPostal yellow livery accent fascia
        self.box(u0 - 0.45, u1 + 0.45, v_front - 0.55, v_back + 0.15, yt, yt + 0.18, "steel_dark", 2.5)
        self.box(u0 - 0.46, u1 + 0.46, v_front - 0.57, v_front - 0.49, yt + 0.02, yt + 0.16, "carpostal_yellow", 1.0)
        # Glazed skylight ribbon on top
        self.box(u0 + 0.2, u1 - 0.2, v_front - 0.25, v_back - 0.2, yt + 0.18, yt + 0.22, "canopy_glass", 2.0)
        # Warm under-canopy light bar
        self.box(u0 + 0.8, u1 - 0.8, 0.5 * (v_front + v_back) - 0.12, 0.5 * (v_front + v_back) + 0.12,
                 yt - 0.06, yt, "lamp_glow", 1.0)
        # Back steel posts & glass windscreen panels (facing north toward Place de la Gare road)
        n_bays = max(3, int(round((u1 - u0) / 3.2)))
        us = np.linspace(u0 + 0.2, u1 - 0.2, n_bays + 1)
        for u in us:
            self.box(float(u) - 0.08, float(u) + 0.08, v_back - 0.12, v_back + 0.06, y_base, yt, "steel_dark", 1.5)
        for i in range(n_bays):
            ua, ub = float(us[i]) + 0.10, float(us[i + 1]) - 0.10
            self.box(ua, ub, v_back - 0.05, v_back - 0.01, y_base + 0.28, yt - 0.16, "canopy_glass", 2.5)
        # End glass windbreaks
        for u_end in (u0 + 0.15, u1 - 0.15):
            self.box(u_end - 0.03, u_end + 0.03, v_front + 0.25, v_back - 0.06, y_base + 0.28, yt - 0.16, "canopy_glass", 2.0)
            self.box(u_end - 0.06, u_end + 0.06, v_front + 0.20, v_front + 0.30, y_base, yt, "steel_dark", 1.0)
        # Slatted oak bench inside shelter
        um = 0.5 * (u0 + u1)
        self.box(um - 2.6, um + 2.6, v_back - 0.72, v_back - 0.28, y_base + 0.44, y_base + 0.52, "timber", 1.6)
        self.box(um - 2.6, um + 2.6, v_back - 0.32, v_back - 0.24, y_base + 0.52, y_base + 0.90, "timber", 1.6)
        for bu in (um - 2.2, um, um + 2.2):
            self.box(bu - 0.05, bu + 0.05, v_back - 0.66, v_back - 0.32, y_base + 0.08, y_base + 0.44, "steel_dark", 1.0)
        # Timetable vitrine totem on west end
        self.box(u0 + 0.5, u0 + 1.45, v_back - 0.22, v_back - 0.06, y_base + 0.85, y_base + 2.25, "sbb_blue", 1.0)
        self.box(u0 + 0.58, u0 + 1.37, v_back - 0.24, v_back - 0.21, y_base + 0.98, y_base + 2.08, "stone_trim", 1.0)

    def finalize(self) -> bpy.types.Object:
        bmesh.ops.remove_doubles(self.bm, verts=self.bm.verts, dist=1e-4)
        # Only run recalc_face_normals on closed solid faces; NEVER let it flip open graphic quads!
        solid_faces = [f for f in self.bm.faces if f[self.explicit_outward_layer] == 0]
        if solid_faces:
            bmesh.ops.recalc_face_normals(self.bm, faces=solid_faces)
        # Enforce and verify every explicit outward-facing sign / clock / track face
        explicit_count = 0
        for f in self.bm.faces:
            dcode = int(f[self.explicit_outward_layer])
            if dcode != 0:
                explicit_count += 1
                expected = self._dir_vec(dcode)
                f.normal_update()
                if f.normal.dot(expected) < 0.0:
                    f.normal_flip()
                    f.normal_update()
                assert f.normal.dot(expected) > 0.95, (
                    f"{self.name}: explicit face mat={self.mat_list[f.material_index]} "
                    f"normal {tuple(f.normal)} disagrees with expected {tuple(expected)}"
                )
        # Drop internal helper layer before mesh conversion
        self.bm.faces.layers.int.remove(self.explicit_outward_layer)
        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for mk in self.mat_list:
            mesh.materials.append(self.mats[mk])
        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.collection.objects.link(obj)
        print(f"[FINALIZE] {self.name}: enforced {explicit_count} outward graphic faces")
        return obj


# ---------------------------------------------------------------------------
# Module 1: Gare de Sion Main Station Hall & Forecourt Shelters (bid=1376)
# ---------------------------------------------------------------------------
def build_station_hall(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    b = StationMeshBuilder("gare_cff_station_hall", mats)
    yg = Y_GROUND_STATION

    # ---- A. GRAND CENTRAL CIVIC HALL (u=[-0.5, +23.0], v=[-9.6, +8.3], ridge y=20.0m) ----
    hu0, hu1 = -0.5, 23.0
    hv0, hv1 = -9.6, 8.3
    hum = 0.5 * (hu0 + hu1)  # +11.25
    # Dressed limestone plinth grounded to Y_FOUND_STATION (5.10m, -2.15m below min ground!)
    b.box(hu0 - 0.22, hu1 + 0.22, hv0 - 0.22, hv1 + 0.22, Y_FOUND_STATION, yg + 1.15, "limestone", 3.6, skip_bottom=True)
    # Dark granite ground base course
    b.box(hu0 - 0.28, hu1 + 0.28, hv0 - 0.28, hv1 + 0.28, Y_FOUND_STATION, yg + 0.28, "plinth_dark", 3.2, skip_bottom=True)
    # Main warm cream lime-plaster hall body
    y_eave_h = 17.35
    b.box(hu0, hu1, hv0, hv1, yg + 1.15, y_eave_h, "plaster", 4.5)
    # Limestone belt course separating arcade ground floor from piano nobile
    b.box(hu0 - 0.30, hu1 + 0.30, hv0 - 0.30, hv1 + 0.30, yg + 4.72, yg + 5.06, "stone_trim", 3.0)
    # Heavy classical cornice & dentil frieze band
    b.box(hu0 - 0.48, hu1 + 0.48, hv0 - 0.48, hv1 + 0.48, y_eave_h - 0.58, y_eave_h, "stone_trim", 3.0)
    b.box(hu0 - 0.26, hu1 + 0.26, hv0 - 0.26, hv1 + 0.26, y_eave_h - 0.92, y_eave_h - 0.58, "limestone", 3.0)

    # Corner limestone rusticated quoins
    for q_u in (hu0 - 0.14, hu1 - 0.66):
        for q_v in (hv0 - 0.14, hv1 - 0.66):
            for zi in range(12):
                qy = yg + 1.2 + zi * 0.72
                ext_u = 0.95 if zi % 2 == 0 else 0.75
                b.box(q_u, q_u + ext_u, q_v, q_v + 0.80, qy, qy + 0.60, "stone_trim", 2.0)

    # Giant fluted pilasters framing the 3 central bays on North & South facades
    bay_centers = [hum - 6.6, hum, hum + 6.6]
    pil_u = [hu0 + 1.15, hum - 3.3, hum + 3.3, hu1 - 1.15]
    for pu in pil_u:
        for vv, sgn in ((hv0, -1.0), (hv1, 1.0)):
            b.box(pu - 0.52, pu + 0.52, min(vv, vv + sgn * 0.30), max(vv, vv + sgn * 0.30),
                  yg + 0.25, y_eave_h - 0.55, "stone_trim", 2.5)
            # Pilaster capital
            b.box(pu - 0.68, pu + 0.68, min(vv, vv + sgn * 0.42), max(vv, vv + sgn * 0.42),
                  y_eave_h - 1.15, y_eave_h - 0.55, "stone_trim", 2.0)

    # 3 monumental ground-floor arched portals + 3 tall upper arched windows (cleanly below cornice!)
    for vv, sgn in ((hv0, -1.0), (hv1, 1.0)):
        for bc in bay_centers:
            b.arched_opening_facade(bc, vv, yg + 0.18, yg + 2.95, width=3.15, depth=0.35,
                                    outward_sign=sgn, is_portal=True, segs=10)
            b.arched_opening_facade(bc, vv, yg + 5.95, yg + 7.20, width=2.05, depth=0.30,
                                    outward_sign=sgn, is_portal=False, segs=8)

    # Overhanging timber/iron eaves & steep Valais slate hipped roof
    b.hipped_roof(hu0 - 0.95, hu1 + 0.95, hv0 - 0.95, hv1 + 0.95,
                  y_eave=y_eave_h + 0.18, y_ridge=21.25, hip_inset=5.8,
                  mat_roof="slate", mat_soffit="timber", thickness=0.28, uv_scale=3.0)
    # Curved iron eaves brackets around North & South central hall
    for bu in np.linspace(hu0 + 0.8, hu1 - 0.8, 11):
        for vv, sgn in ((hv0, -1.0), (hv1, 1.0)):
            b.box(float(bu) - 0.08, float(bu) + 0.08,
                  min(vv, vv + sgn * 0.88), max(vv, vv + sgn * 0.88),
                  y_eave_h - 0.20, y_eave_h + 0.08, "steel_dark", 1.0)
            b.box(float(bu) - 0.06, float(bu) + 0.06,
                  min(vv, vv + sgn * 0.42), max(vv, vv + sgn * 0.42),
                  y_eave_h - 0.72, y_eave_h - 0.20, "steel_dark", 1.0)

    # Copper standing-seam ridge roll & twin finials
    b.box(hu0 + 5.6, hu1 - 5.6, -0.82, -0.48, 21.15, 21.45, "copper", 1.5)
    for fu in (hu0 + 5.7, hu1 - 5.7):
        b.box(fu - 0.08, fu + 0.08, -0.73, -0.57, 21.32, 22.30, "copper", 1.0)
        b.box(fu - 0.18, fu + 0.18, -0.83, -0.47, 21.82, 22.02, "copper", 1.0)

    # Twin classical clock frontons (North Place de la Gare & South Platform 1!)
    for vv, sgn, face in ((hv0, -1.0, "N"), (hv1, 1.0, "S")):
        # Fronton pedestal rising proudly out of the slate roof eaves
        b.box(hum - 3.6, hum + 3.6, min(vv - sgn * 1.4, vv + sgn * 0.48), max(vv - sgn * 1.4, vv + sgn * 0.48),
              y_eave_h - 0.35, y_eave_h + 2.55, "limestone", 3.0)
        # Triangular limestone pediment cap
        pv = vv + sgn * 0.62
        pb = vv - sgn * 1.5
        p_y0 = y_eave_h + 2.52
        p_yp = y_eave_h + 4.15
        b.quad_prism(
            [(hum - 4.05, pb, p_y0), (hum, pb, p_yp), (hum, pv, p_yp), (hum - 4.05, pv, p_y0)],
            [(hum - 4.05, pb, p_y0 - 0.25), (hum, pb, p_yp - 0.25), (hum, pv, p_yp - 0.25), (hum - 4.05, pv, p_y0 - 0.25)],
            "stone_trim", 2.0,
        )
        b.quad_prism(
            [(hum, pb, p_yp), (hum + 4.05, pb, p_y0), (hum + 4.05, pv, p_y0), (hum, pv, p_yp)],
            [(hum, pb, p_yp - 0.25), (hum + 4.05, pb, p_y0 - 0.25), (hum + 4.05, pv, p_y0 - 0.25), (hum, pv, p_yp - 0.25)],
            "stone_trim", 2.0,
        )
        # Front tympanum fill
        tymp = [(hum - 3.65, pv - sgn * 0.14, p_y0 - 0.05),
                (hum + 3.65, pv - sgn * 0.14, p_y0 - 0.05),
                (hum, pv - sgn * 0.14, p_yp - 0.25)]
        if sgn < 0:
            tymp = [tymp[1], tymp[0], tymp[2]]
        b._add_box_uv_face(tymp, "plaster", 3.0)

        # ICONIC SWISS SBB CFF FFS STATION CLOCK (1.96m diameter!)
        b.sbb_clock(hum, vv + sgn * 0.56, y_eave_h + 1.32, radius=0.98, thickness=0.30, facing=face, segs=28)
        # Bold illuminated SION SBB.CFF.FFS signboard cleanly mounted above marquise & belt course
        b.sign_panel(hum, vv + sgn * 0.44, yg + 5.26, width=9.2, height=1.24, depth=0.22, facing=face, mat_face="sign_sion")

    # Flanking copper dormers on central hall roof
    for du in (hum - 7.3, hum + 7.3):
        b.dormer(du, hv0 + 0.55, y_eave_h + 0.35, width=1.95, height=1.65, depth=2.6, outward_sign=-1.0)
        b.dormer(du, hv1 - 0.55, y_eave_h + 0.35, width=1.95, height=1.65, depth=2.6, outward_sign=1.0)
    # Chimneys on central hall
    b.chimney(hu0 + 3.2, -0.65, 19.0, 22.55)
    b.chimney(hu1 - 3.2, -0.65, 19.0, 22.55)

    # ---- B. WEST WING — Buffet de la Gare & Ticket Concourse (u=[-53.0, -0.5], v=[-7.8, +8.0]) ----
    wu0, wu1 = -53.0, -0.5
    wv0, wv1 = -7.8, 8.0
    y_eave_w = 13.35
    b.box(wu0 - 0.18, wu1 + 0.1, wv0 - 0.18, wv1 + 0.18, Y_FOUND_STATION, yg + 0.95, "limestone", 3.6, skip_bottom=True)
    b.box(wu0 - 0.24, wu1 + 0.1, wv0 - 0.24, wv1 + 0.24, Y_FOUND_STATION, yg + 0.25, "plinth_dark", 3.2, skip_bottom=True)
    b.box(wu0, wu1, wv0, wv1, yg + 0.95, y_eave_w, "plaster", 4.5)
    b.box(wu0 - 0.38, wu1 + 0.1, wv0 - 0.38, wv1 + 0.38, y_eave_w - 0.45, y_eave_w, "stone_trim", 3.0)
    # 7 arched arcade bays along West Wing North & South (keystones cleanly below cornice!)
    w_bays = np.linspace(wu0 + 4.2, wu1 - 3.8, 7)
    for i, bc in enumerate(w_bays):
        is_door = (i in (1, 3, 5))
        b.arched_opening_facade(float(bc), wv0, yg + (0.16 if is_door else 0.95), yg + 2.95,
                                width=2.85, depth=0.30, outward_sign=-1.0, is_portal=is_door, segs=8)
        b.arched_opening_facade(float(bc), wv1, yg + (0.16 if is_door else 0.95), yg + 2.95,
                                width=2.85, depth=0.30, outward_sign=1.0, is_portal=is_door, segs=8)
    # West gable-end twin framed multi-pane windows (recessed stone surround + 2x3 mullions)
    for vw in (-3.6, 3.8):
        b.box(wu0 - 0.16, wu0 + 0.04, vw - 1.35, vw + 1.35, yg + 1.1, yg + 4.2, "window_glass", 2.6)
        b.box(wu0 - 0.30, wu0 + 0.06, vw - 1.56, vw + 1.56, yg + 0.90, yg + 1.15, "stone_trim", 2.0)
        b.box(wu0 - 0.30, wu0 + 0.06, vw - 1.56, vw + 1.56, yg + 4.18, yg + 4.52, "stone_trim", 2.0)
        b.box(wu0 - 0.26, wu0 + 0.05, vw - 1.52, vw - 1.33, yg + 1.12, yg + 4.20, "stone_trim", 2.0)
        b.box(wu0 - 0.26, wu0 + 0.05, vw + 1.33, vw + 1.52, yg + 1.12, yg + 4.20, "stone_trim", 2.0)
        b.box(wu0 - 0.22, wu0 + 0.05, vw - 0.04, vw + 0.04, yg + 1.1, yg + 4.2, "steel_dark", 1.0)
        for my in (yg + 2.15, yg + 3.18):
            b.box(wu0 - 0.21, wu0 + 0.05, vw - 1.34, vw + 1.34, my - 0.035, my + 0.035, "steel_dark", 1.0)
    # Burgundy-gold "BUFFET DE LA GARE" plaque on Place de la Gare side
    b.sign_panel(-41.5, wv0 - 0.28, y_eave_w - 0.85, width=7.2, height=0.90, depth=0.16, facing="N", mat_face="sign_buffet")

    # Hipped dark Valais slate roof on West Wing + iron eaves brackets
    b.hipped_roof(wu0 - 0.85, wu1 + 0.4, wv0 - 0.85, wv1 + 0.85,
                  y_eave=y_eave_w + 0.14, y_ridge=16.35, hip_inset=5.2,
                  mat_roof="slate", mat_soffit="timber", thickness=0.22, uv_scale=3.0)
    for bu in np.linspace(wu0 + 1.5, wu1 - 1.5, 14):
        for vv, sgn in ((wv0, -1.0), (wv1, 1.0)):
            b.box(float(bu) - 0.07, float(bu) + 0.07, min(vv, vv + sgn * 0.78), max(vv, vv + sgn * 0.78),
                  y_eave_w - 0.18, y_eave_w + 0.06, "steel_dark", 1.0)
    # 5 copper-trimmed gabled dormers on each slope
    for du in np.linspace(wu0 + 7.5, wu1 - 6.0, 5):
        b.dormer(float(du), wv0 + 0.65, y_eave_w + 0.35, width=1.65, height=1.35, depth=2.3, outward_sign=-1.0)
        b.dormer(float(du), wv1 - 0.65, y_eave_w + 0.35, width=1.65, height=1.35, depth=2.3, outward_sign=1.0)
    # Raised clerestory monitor echoing real swisstopo bid=1376 feature at u=[-42.6, -29.2]
    b.box(-42.4, -29.4, 0.2, 5.2, 14.4, 17.25, "plaster", 3.6)
    b.box(-42.5, -29.3, 0.05, 5.35, 15.1, 16.7, "window_glass", 2.4)
    b.hipped_roof(-42.9, -28.9, -0.3, 5.7, y_eave=17.25, y_ridge=18.35, hip_inset=2.2,
                  mat_roof="slate", mat_soffit="copper", thickness=0.18, uv_scale=2.6)
    b.chimney(-14.0, 0.1, 14.6, 17.75)

    # ---- C. EAST WING — Waiting Hall & Rail Offices (u=[+23.0, +53.0], v=[-8.0, +8.2]) ----
    eu0, eu1 = 23.0, 53.0
    ev0, ev1 = -8.0, 8.2
    b.box(eu0 - 0.1, eu1 + 0.18, ev0 - 0.18, ev1 + 0.18, Y_FOUND_STATION, yg + 0.95, "limestone", 3.6, skip_bottom=True)
    b.box(eu0 - 0.1, eu1 + 0.24, ev0 - 0.24, ev1 + 0.24, Y_FOUND_STATION, yg + 0.25, "plinth_dark", 3.2, skip_bottom=True)
    b.box(eu0, eu1, ev0, ev1, yg + 0.95, y_eave_w, "plaster", 4.5)
    b.box(eu0 - 0.1, eu1 + 0.38, ev0 - 0.38, ev1 + 0.38, y_eave_w - 0.45, y_eave_w, "stone_trim", 3.0)
    e_bays = np.linspace(eu0 + 4.2, eu1 - 4.0, 4)
    for i, bc in enumerate(e_bays):
        is_door = (i in (1, 2))
        b.arched_opening_facade(float(bc), ev0, yg + (0.16 if is_door else 0.95), yg + 2.95,
                                width=2.85, depth=0.30, outward_sign=-1.0, is_portal=is_door, segs=8)
        b.arched_opening_facade(float(bc), ev1, yg + (0.16 if is_door else 0.95), yg + 2.95,
                                width=2.85, depth=0.30, outward_sign=1.0, is_portal=is_door, segs=8)
    # East end windows
    for ve in (-3.6, 3.8):
        b.box(eu1 - 0.04, eu1 + 0.22, ve - 1.35, ve + 1.35, yg + 1.1, yg + 4.2, "window_glass", 2.6)
        b.box(eu1 - 0.06, eu1 + 0.28, ve - 1.50, ve + 1.50, yg + 0.95, yg + 1.15, "stone_trim", 2.0)
        b.box(eu1 - 0.06, eu1 + 0.28, ve - 1.50, ve + 1.50, yg + 4.18, yg + 4.48, "stone_trim", 2.0)
        b.box(eu1 - 0.05, eu1 + 0.26, ve - 0.04, ve + 0.04, yg + 1.1, yg + 4.2, "steel_dark", 1.0)
    b.hipped_roof(eu0 - 0.4, eu1 + 0.85, ev0 - 0.85, ev1 + 0.85,
                  y_eave=y_eave_w + 0.14, y_ridge=16.35, hip_inset=5.2,
                  mat_roof="slate", mat_soffit="timber", thickness=0.22, uv_scale=3.0)
    for bu in np.linspace(eu0 + 1.5, eu1 - 1.5, 9):
        for vv, sgn in ((ev0, -1.0), (ev1, 1.0)):
            b.box(float(bu) - 0.07, float(bu) + 0.07, min(vv, vv + sgn * 0.78), max(vv, vv + sgn * 0.78),
                  y_eave_w - 0.18, y_eave_w + 0.06, "steel_dark", 1.0)
    for du in np.linspace(eu0 + 6.5, eu1 - 6.8, 3):
        b.dormer(float(du), ev0 + 0.65, y_eave_w + 0.35, width=1.65, height=1.35, depth=2.3, outward_sign=-1.0)
        b.dormer(float(du), ev1 - 0.65, y_eave_w + 0.35, width=1.65, height=1.35, depth=2.3, outward_sign=1.0)
    b.chimney(37.5, 0.1, 14.6, 17.75)

    # ---- D. NORTH PLACE DE LA GARE ENTRANCE MARQUISE (v=[-11.90, -9.55], zero road intrusion!) ----
    mu0, mu1 = hu0 + 0.4, hu1 - 0.4
    mv0, mv1 = -11.90, hv0 + 0.05
    my_eave = yg + 3.85
    my_top = yg + 4.26
    # Sloped glass-and-iron entrance awning
    b.quad_prism(
        [(mu0, mv0, my_eave), (mu1, mv0, my_eave), (mu1, mv1, my_top), (mu0, mv1, my_top)],
        [(mu0, mv0, my_eave - 0.12), (mu1, mv0, my_eave - 0.12), (mu1, mv1, my_top - 0.12), (mu0, mv1, my_top - 0.12)],
        "canopy_glass", 2.2,
    )
    # Dark iron valence fascia + copper cresting trim
    b.box(mu0 - 0.12, mu1 + 0.12, mv0 - 0.12, mv0 + 0.10, my_eave - 0.28, my_eave + 0.08, "steel_dark", 1.5)
    b.box(mu0 - 0.14, mu1 + 0.14, mv0 - 0.14, mv0 + 0.06, my_eave + 0.06, my_eave + 0.16, "copper", 1.0)
    # Cast-iron support columns & flush sloped rafter ribs grounded to Y_FOUND_STATION
    col_us = np.linspace(mu0 + 0.9, mu1 - 0.9, 5)
    for cu in col_us:
        fcu = float(cu)
        b.box(fcu - 0.10, fcu + 0.10, mv0 + 0.18, mv0 + 0.38, Y_FOUND_STATION, my_eave, "steel_dark", 1.0)
        b.box(fcu - 0.18, fcu + 0.18, mv0 + 0.10, mv0 + 0.46, Y_FOUND_STATION, yg + 0.65, "plinth_dark", 1.2)
        b.quad_prism(
            [(fcu - 0.065, mv0, my_eave - 0.06), (fcu + 0.065, mv0, my_eave - 0.06),
             (fcu + 0.065, mv1, my_top - 0.06), (fcu - 0.065, mv1, my_top - 0.06)],
            [(fcu - 0.065, mv0, my_eave - 0.20), (fcu + 0.065, mv0, my_eave - 0.20),
             (fcu + 0.065, mv1, my_top - 0.20), (fcu - 0.065, mv1, my_top - 0.20)],
            "steel_dark", 1.0,
        )
        # Diagonal knee-brace strut
        b.quad_prism(
            [(fcu - 0.045, mv0 + 0.28, my_eave - 0.62), (fcu + 0.045, mv0 + 0.28, my_eave - 0.62),
             (fcu + 0.045, mv0 + 0.85, my_eave - 0.08), (fcu - 0.045, mv0 + 0.85, my_eave - 0.08)],
            [(fcu - 0.045, mv0 + 0.28, my_eave - 0.72), (fcu + 0.045, mv0 + 0.28, my_eave - 0.72),
             (fcu + 0.045, mv0 + 0.85, my_eave - 0.18), (fcu - 0.045, mv0 + 0.85, my_eave - 0.18)],
            "steel_dark", 1.0,
        )
    # Flush glazing bars aligned cleanly with slope (zero comb fins!)
    for ru in np.linspace(mu0 + 2.8, mu1 - 2.8, 12):
        fru = float(ru)
        b.quad_prism(
            [(fru - 0.028, mv0, my_eave + 0.015), (fru + 0.028, mv0, my_eave + 0.015),
             (fru + 0.028, mv1, my_top + 0.015), (fru - 0.028, mv1, my_top + 0.015)],
            [(fru - 0.028, mv0, my_eave - 0.10), (fru + 0.028, mv0, my_eave - 0.10),
             (fru + 0.028, mv1, my_top - 0.10), (fru - 0.028, mv1, my_top - 0.10)],
            "steel_dark", 1.0,
        )
    # Suspended double-sided SBB clock under the Place de la Gare marquise!
    b.box(hum - 0.04, hum + 0.04, mv0 + 0.62, mv0 + 0.70, my_eave - 0.65, my_eave + 0.05, "steel_dark", 1.0)
    b.sbb_clock(hum, mv0 + 0.66, my_eave - 0.88, radius=0.40, thickness=0.18, facing="EW", segs=20)
    # Subtle warm ceiling light strips under marquise
    for lu in (hum - 6.6, hum, hum + 6.6):
        b.box(lu - 1.4, lu + 1.4, mv0 + 0.9, mv0 + 1.15, my_eave - 0.16, my_eave - 0.04, "lamp_glow", 1.0)

    # ---- E. MODERN CARPOSTAL / PLACE DE LA GARE FORECOURT SHELTERS (on wide recessed wing aprons) ----
    # Both stay strictly inside v=[-11.3, -8.5], safely south of Place de la Gare asphalt (v <= -12.0)!
    b.carpostal_shelter(-39.5, -24.5, v_front=-11.20, v_back=-8.70, y_base=yg - 0.04)
    b.carpostal_shelter(27.5, 42.5, v_front=-11.20, v_back=-8.70, y_base=yg - 0.04)

    return b.finalize()


# ---------------------------------------------------------------------------
# Module 2: Platform 1 Concrete Deck & Cantilevered Canopy (bid=2328, 214m)
# ---------------------------------------------------------------------------
def build_platform_canopy_1(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    b = StationMeshBuilder("gare_cff_platform_canopy_1", mats)
    u0, u1 = -139.0, 74.9  # exact swisstopo bid=2328 span (213.9m)
    # Platform 1 cool weathered Swiss railway concrete/asphalt deck (v=[7.9, 13.1], Track 1 starts at v=14.0 -> zero intrusion!)
    pv0, pv1 = 7.9, 13.1
    b.box(u0, u1, pv0, pv1, Y_FOUND_PLAT1, Y_PLATFORM_TOP, "concrete", 6.0, skip_bottom=True)
    # Cool precast concrete platform edge coping + weathered dark vertical trackside apron + crisp tactile yellow & white safety strip
    b.box(u0, u1, pv1 - 0.56, pv1 + 0.08, Y_PLATFORM_TOP - 0.14, Y_PLATFORM_TOP + 0.025, "coping_concrete", 3.0)
    b.box(u0, u1, pv1 - 0.06, pv1 + 0.06, Y_FOUND_PLAT1, Y_PLATFORM_TOP - 0.14, "coping_valais", 3.0, skip_bottom=True)
    b.box(u0, u1, pv1 - 0.92, pv1 - 0.62, Y_PLATFORM_TOP - 0.005, Y_PLATFORM_TOP + 0.028, "tactile_yellow", 0.55)
    b.box(u0, u1, pv1 - 1.04, pv1 - 0.94, Y_PLATFORM_TOP - 0.005, Y_PLATFORM_TOP + 0.024, "safety_white", 2.0)

    # Crisp cantilevered SBB corrugated steel canopy sloping upward toward Track 1 (refs/gare_cff.jpg!)
    # Eliminates bulky horizontal soffit wedge — clean sloped corrugated roof deck, sloped soffit liner, Z-purlins & gusseted I-rafters!
    cv0, cv1 = 7.9, 13.35
    cy0, cy1 = 11.78, 12.42  # matches swisstopo bid=2328 top ~12.45m!
    def _plat1_roof_y(v: float) -> float:
        t = (v - cv0) / max(cv1 - cv0, 1e-4)
        return cy0 + (cy1 - cy0) * t

    # Main dark corrugated canopy deck (closed sloped slab)
    b.quad_prism(
        [(u0, cv0, cy0 + 0.14), (u1, cv0, cy0 + 0.14), (u1, cv1, cy1 + 0.14), (u0, cv1, cy1 + 0.14)],
        [(u0, cv0, cy0), (u1, cv0, cy0), (u1, cv1, cy1), (u0, cv1, cy1)],
        "canopy_metal", 3.2,
    )
    # Flush sloped underside soffit liner (follows roof slope cleanly — zero flat wedge!)
    b.quad_prism(
        [(u0 + 0.10, cv0 + 0.12, _plat1_roof_y(cv0 + 0.12)), (u1 - 0.10, cv0 + 0.12, _plat1_roof_y(cv0 + 0.12)),
         (u1 - 0.10, cv1 - 0.14, _plat1_roof_y(cv1 - 0.14)), (u0 + 0.10, cv1 - 0.14, _plat1_roof_y(cv1 - 0.14))],
        [(u0 + 0.10, cv0 + 0.12, _plat1_roof_y(cv0 + 0.12) - 0.045), (u1 - 0.10, cv0 + 0.12, _plat1_roof_y(cv0 + 0.12) - 0.045),
         (u1 - 0.10, cv1 - 0.14, _plat1_roof_y(cv1 - 0.14) - 0.045), (u0 + 0.10, cv1 - 0.14, _plat1_roof_y(cv1 - 0.14) - 0.045)],
        "canopy_soffit", 4.0,
    )
    # Flush sloped skylight glazing ribbon integrated into canopy slope
    sv0, sv1 = 9.40, 10.65
    b.quad_prism(
        [(u0 + 4.0, sv0, _plat1_roof_y(sv0) + 0.18), (u1 - 4.0, sv0, _plat1_roof_y(sv0) + 0.18),
         (u1 - 4.0, sv1, _plat1_roof_y(sv1) + 0.18), (u0 + 4.0, sv1, _plat1_roof_y(sv1) + 0.18)],
        [(u0 + 4.0, sv0, _plat1_roof_y(sv0) + 0.12), (u1 - 4.0, sv0, _plat1_roof_y(sv0) + 0.12),
         (u1 - 4.0, sv1, _plat1_roof_y(sv1) + 0.12), (u0 + 4.0, sv1, _plat1_roof_y(sv1) + 0.12)],
        "canopy_glass", 3.5,
    )
    # Crisp dark anthracite fascia gutter along Track 1 eave + longitudinal Z-purlins
    b.box(u0 - 0.08, u1 + 0.08, cv1 - 0.08, cv1 + 0.14, cy1 - 0.12, cy1 + 0.18, "steel_dark", 2.5)
    b.box(u0 - 0.08, u1 + 0.08, cv1 + 0.12, cv1 + 0.17, cy1 + 0.10, cy1 + 0.18, "steel_galv", 2.0)
    # Longitudinal steel spine purlin at column line (v=10.2) + secondary purlins
    vc = 10.20
    yc_col = _plat1_roof_y(vc)
    b.box(u0, u1, vc - 0.15, vc + 0.15, yc_col - 0.34, yc_col - 0.04, "steel_dark", 2.0)
    for vp in (8.65, 11.85, 12.95):
        yp = _plat1_roof_y(vp)
        b.box(u0, u1, vp - 0.05, vp + 0.05, yp - 0.16, yp - 0.04, "steel_dark", 2.0)

    # Repeating cantilevered steel H-beam columns & tapered rafters every 13.2m
    col_us = np.linspace(u0 + 5.0, u1 - 5.0, 17)
    for cu in col_us:
        fcu = float(cu)
        # H-column grounded to Y_FOUND_PLAT1 (4.80m, -2.16m below Track 1!)
        b.box(fcu - 0.13, fcu + 0.13, vc - 0.13, vc + 0.13, Y_FOUND_PLAT1, yc_col - 0.04, "steel_dark", 1.5)
        b.box(fcu - 0.20, fcu + 0.20, vc - 0.20, vc + 0.20, Y_PLATFORM_TOP, Y_PLATFORM_TOP + 0.42, "plinth_dark", 1.0)
        # Tapered cantilevered steel I-beam rafter spanning canopy width
        b.quad_prism(
            [(fcu - 0.09, cv0, cy0 - 0.05), (fcu + 0.09, cv0, cy0 - 0.05),
             (fcu + 0.09, cv1, cy1 - 0.05), (fcu - 0.09, cv1, cy1 - 0.05)],
            [(fcu - 0.09, cv0, cy0 - 0.32), (fcu + 0.09, cv0, cy0 - 0.32),
             (fcu + 0.09, cv1, cy1 - 0.18), (fcu - 0.09, cv1, cy1 - 0.18)],
            "steel_dark", 1.5,
        )
    # Galvanized zinc rainwater downspouts every 4th column
    for cu in col_us[1::4]:
        fcu = float(cu)
        b.box(fcu + 0.14, fcu + 0.24, vc - 0.05, vc + 0.05, Y_PLATFORM_TOP, yc_col - 0.04, "steel_galv", 1.0)

    # Warm linear overhead platform lights flush along sloped soffit
    yl_light = _plat1_roof_y(11.56)
    for lu in np.linspace(u0 + 12.0, u1 - 12.0, 14):
        b.box(float(lu) - 1.8, float(lu) + 1.8, 11.45, 11.68, yl_light - 0.10, yl_light - 0.04, "lamp_glow", 1.0)

    # Hanging iconic SBB CFF FFS Mondaine clocks (with twin vertical steel suspension rods — zero floating!)
    y_clk_ceil = _plat1_roof_y(11.86)
    for cu in (-62.0, -18.0, 11.25, 48.0, 66.0):
        b.box(cu - 0.035, cu + 0.035, 11.82, 11.90, 11.02, y_clk_ceil, "steel_dark", 1.0)
        b.box(cu - 0.12, cu + 0.12, 11.74, 11.98, y_clk_ceil - 0.08, y_clk_ceil, "steel_dark", 1.0)
        b.sbb_clock(cu, 11.86, 10.65, radius=0.46, thickness=0.20, facing="EW", segs=24)

    # Suspended SION blue station signboards with twin steel hanger rods
    y_sign_ceil = _plat1_roof_y(12.24)
    for su in (-88.0, -24.0, 28.0, 58.0):
        for ru in (su - 0.85, su + 0.85):
            b.box(ru - 0.03, ru + 0.03, 12.20, 12.28, 11.02, y_sign_ceil, "steel_dark", 1.0)
        b.sign_panel(su, 12.24, 10.68, width=2.2, height=0.66, depth=0.14, facing="S", mat_face="sign_sion_sm")

    # Crisp overhead Track "1" + Sector "M" plaques with twin hanger rods to canopy (refs/gare_cff.jpg!)
    y_trk_ceil = _plat1_roof_y(12.40)
    for tu in (-42.0, 11.25, 44.0, 68.0):
        for rv in (12.16, 12.64):
            b.box(tu - 0.03, tu + 0.03, rv - 0.03, rv + 0.03, 10.12, y_trk_ceil, "steel_dark", 1.0)
        b.sign_panel(tu, 12.40, 11.38, width=0.84, height=0.84, depth=0.10, facing="EW", mat_face="sign_t1")
        b.sign_panel(tu, 12.40, 10.42, width=0.64, height=0.64, depth=0.09, facing="EW", mat_face="sign_sector_m")

    # Platform 1 west-end Swiss SBB blue safety notice & weathered steel/oak buffer stop (refs/gare_cff.jpg!)
    b.box(u0 + 1.8, u0 + 1.92, 12.35, 12.47, Y_PLATFORM_TOP, Y_PLATFORM_TOP + 1.15, "steel_dark", 1.0)
    b.sign_panel(u0 + 1.86, 12.41, Y_PLATFORM_TOP + 0.92, width=0.86, height=0.44, depth=0.08, facing="EW", mat_face="sign_no_cross")
    # Weathered steel A-frame & heavy oak beam buffer stop (heurtoir) seated at west stub end (v=11.0..12.6)
    bu0 = u0 + 4.2
    b.box(bu0 - 0.14, bu0 + 0.14, 10.6, 12.4, Y_PLATFORM_TOP + 0.72, Y_PLATFORM_TOP + 1.08, "timber", 1.5)
    for bv in (10.85, 12.15):
        b.box(bu0 - 0.85, bu0 + 0.10, bv - 0.08, bv + 0.08, Y_PLATFORM_TOP, Y_PLATFORM_TOP + 0.14, "steel_weath", 1.0)
        b.box(bu0 - 0.08, bu0 + 0.08, bv - 0.08, bv + 0.08, Y_PLATFORM_TOP, Y_PLATFORM_TOP + 0.98, "steel_weath", 1.0)
        b.quad_prism(
            [(bu0 - 0.85, bv - 0.06, Y_PLATFORM_TOP + 0.10), (bu0 - 0.65, bv - 0.06, Y_PLATFORM_TOP + 0.10),
             (bu0 - 0.65, bv + 0.06, Y_PLATFORM_TOP + 0.10), (bu0 - 0.85, bv + 0.06, Y_PLATFORM_TOP + 0.10)],
            [(bu0 - 0.10, bv - 0.06, Y_PLATFORM_TOP + 0.92), (bu0 + 0.06, bv - 0.06, Y_PLATFORM_TOP + 0.92),
             (bu0 + 0.06, bv + 0.06, Y_PLATFORM_TOP + 0.92), (bu0 - 0.10, bv + 0.06, Y_PLATFORM_TOP + 0.92)],
            "steel_weath", 1.0,
        )

    # Classic slatted oak & steel platform benches near central station exit
    for bu in (-26.0, -8.0, 28.0, 44.0):
        b.box(bu - 1.4, bu + 1.4, 9.0, 9.52, Y_PLATFORM_TOP + 0.44, Y_PLATFORM_TOP + 0.52, "timber", 1.5)
        b.box(bu - 1.4, bu + 1.4, 9.0, 9.10, Y_PLATFORM_TOP + 0.52, Y_PLATFORM_TOP + 0.90, "timber", 1.5)
        for lu in (bu - 1.15, bu + 1.15):
            b.box(lu - 0.05, lu + 0.05, 9.06, 9.46, Y_PLATFORM_TOP, Y_PLATFORM_TOP + 0.44, "steel_dark", 1.0)

    return b.finalize()


# ---------------------------------------------------------------------------
# Module 3: Island Platform 2/3 & Butterfly V-Wing Canopy (bid=2327, 258.6m)
# ---------------------------------------------------------------------------
def build_platform_canopy_island(mats: dict[str, bpy.types.Material]) -> bpy.types.Object:
    b = StationMeshBuilder("gare_cff_platform_canopy_island", mats)
    u0, u1 = -142.5, 116.1  # exact swisstopo bid=2327 span (258.6m)
    # Island platform 2/3 cool weathered Swiss railway concrete/asphalt deck strictly between Track 1 (v<=20) and Track 2 (v>=28)!
    pv0, pv1 = 21.0, 27.3
    vc = 0.5 * (pv0 + pv1)  # 24.15
    b.box(u0, u1, pv0, pv1, Y_FOUND_ISLAND, Y_PLATFORM_TOP, "concrete", 6.0, skip_bottom=True)
    # Cool precast concrete coping edges + weathered dark trackside drop + ribbed tactile yellow & white safety lines on BOTH sides!
    b.box(u0, u1, pv0 - 0.08, pv0 + 0.56, Y_PLATFORM_TOP - 0.14, Y_PLATFORM_TOP + 0.025, "coping_concrete", 3.0)
    b.box(u0, u1, pv0 - 0.06, pv0 + 0.06, Y_FOUND_ISLAND, Y_PLATFORM_TOP - 0.14, "coping_valais", 3.0, skip_bottom=True)
    b.box(u0, u1, pv0 + 0.62, pv0 + 0.92, Y_PLATFORM_TOP - 0.005, Y_PLATFORM_TOP + 0.028, "tactile_yellow", 0.55)
    b.box(u0, u1, pv0 + 0.94, pv0 + 1.04, Y_PLATFORM_TOP - 0.005, Y_PLATFORM_TOP + 0.024, "safety_white", 2.0)

    b.box(u0, u1, pv1 - 0.56, pv1 + 0.08, Y_PLATFORM_TOP - 0.14, Y_PLATFORM_TOP + 0.025, "coping_concrete", 3.0)
    b.box(u0, u1, pv1 - 0.06, pv1 + 0.06, Y_FOUND_ISLAND, Y_PLATFORM_TOP - 0.14, "coping_valais", 3.0, skip_bottom=True)
    b.box(u0, u1, pv1 - 0.92, pv1 - 0.62, Y_PLATFORM_TOP - 0.005, Y_PLATFORM_TOP + 0.028, "tactile_yellow", 0.55)
    b.box(u0, u1, pv1 - 1.04, pv1 - 0.94, Y_PLATFORM_TOP - 0.005, Y_PLATFORM_TOP + 0.024, "safety_white", 2.0)

    # Iconic Swiss SBB butterfly V-wing canopy (v=[20.5, 27.9], low trough at spine y=11.72, outer eaves y=12.46!)
    cv0, cv1 = 20.5, 27.9
    y_spine = 11.72
    y_edge = 12.46  # matches swisstopo bid=2327 max 12.46m!
    def _island_roof_y(v: float) -> float:
        t = abs(v - vc) / max(0.5 * (cv1 - cv0), 1e-4)
        return y_spine + (y_edge - y_spine) * t

    # North wing (slopes up from spine to Track 1 edge)
    b.quad_prism(
        [(u0, cv0, y_edge + 0.14), (u1, cv0, y_edge + 0.14), (u1, vc, y_spine + 0.14), (u0, vc, y_spine + 0.14)],
        [(u0, cv0, y_edge), (u1, cv0, y_edge), (u1, vc, y_spine), (u0, vc, y_spine)],
        "canopy_metal", 3.2,
    )
    # South wing (slopes up from spine to Track 2 edge)
    b.quad_prism(
        [(u0, vc, y_spine + 0.14), (u1, vc, y_spine + 0.14), (u1, cv1, y_edge + 0.14), (u0, cv1, y_edge + 0.14)],
        [(u0, vc, y_spine), (u1, vc, y_spine), (u1, cv1, y_edge), (u0, cv1, y_edge)],
        "canopy_metal", 3.2,
    )
    # Flush sloped soffit liners on underside of both V-wings
    b.quad_prism(
        [(u0 + 0.10, cv0 + 0.14, _island_roof_y(cv0 + 0.14)), (u1 - 0.10, cv0 + 0.14, _island_roof_y(cv0 + 0.14)),
         (u1 - 0.10, vc - 0.20, _island_roof_y(vc - 0.20)), (u0 + 0.10, vc - 0.20, _island_roof_y(vc - 0.20))],
        [(u0 + 0.10, cv0 + 0.14, _island_roof_y(cv0 + 0.14) - 0.04), (u1 - 0.10, cv0 + 0.14, _island_roof_y(cv0 + 0.14) - 0.04),
         (u1 - 0.10, vc - 0.20, _island_roof_y(vc - 0.20) - 0.04), (u0 + 0.10, vc - 0.20, _island_roof_y(vc - 0.20) - 0.04)],
        "canopy_soffit", 4.0,
    )
    b.quad_prism(
        [(u0 + 0.10, vc + 0.20, _island_roof_y(vc + 0.20)), (u1 - 0.10, vc + 0.20, _island_roof_y(vc + 0.20)),
         (u1 - 0.10, cv1 - 0.14, _island_roof_y(cv1 - 0.14)), (u0 + 0.10, cv1 - 0.14, _island_roof_y(cv1 - 0.14))],
        [(u0 + 0.10, vc + 0.20, _island_roof_y(vc + 0.20) - 0.04), (u1 - 0.10, vc + 0.20, _island_roof_y(vc + 0.20) - 0.04),
         (u1 - 0.10, cv1 - 0.14, _island_roof_y(cv1 - 0.14) - 0.04), (u0 + 0.10, cv1 - 0.14, _island_roof_y(cv1 - 0.14) - 0.04)],
        "canopy_soffit", 4.0,
    )
    # Central skylight ribbon along spine
    b.box(u0 + 6.0, u1 - 6.0, vc - 0.85, vc + 0.85, y_spine + 0.20, y_spine + 0.30, "canopy_glass", 3.5)
    # Outer dark fascia trims + galvanized drip lip on both eaves
    b.box(u0 - 0.08, u1 + 0.08, cv0 - 0.14, cv0 + 0.10, y_edge - 0.12, y_edge + 0.18, "steel_dark", 2.5)
    b.box(u0 - 0.08, u1 + 0.08, cv0 - 0.17, cv0 - 0.12, y_edge + 0.10, y_edge + 0.18, "steel_galv", 2.0)
    b.box(u0 - 0.08, u1 + 0.08, cv1 - 0.10, cv1 + 0.14, y_edge - 0.12, y_edge + 0.18, "steel_dark", 2.5)
    b.box(u0 - 0.08, u1 + 0.08, cv1 + 0.12, cv1 + 0.17, y_edge + 0.10, y_edge + 0.18, "steel_galv", 2.0)
    # Central steel gutter spine beam + longitudinal wing purlins
    b.box(u0, u1, vc - 0.22, vc + 0.22, y_spine - 0.36, y_spine + 0.04, "steel_dark", 2.0)
    for vp in (cv0 + 1.15, cv1 - 1.15):
        yp = _island_roof_y(vp)
        b.box(u0, u1, vp - 0.05, vp + 0.05, yp - 0.16, yp - 0.04, "steel_dark", 2.0)

    # Repeating central H-columns & tapered butterfly Y-rafters every 13.5m
    col_us = np.linspace(u0 + 5.5, u1 - 5.5, 19)
    for cu in col_us:
        fcu = float(cu)
        b.box(fcu - 0.16, fcu + 0.16, vc - 0.16, vc + 0.16, Y_FOUND_ISLAND, y_spine - 0.04, "steel_dark", 1.5)
        b.box(fcu - 0.24, fcu + 0.24, vc - 0.24, vc + 0.24, Y_PLATFORM_TOP, Y_PLATFORM_TOP + 0.44, "plinth_dark", 1.0)
        # North Y-arm
        b.quad_prism(
            [(fcu - 0.10, cv0, y_edge - 0.04), (fcu + 0.10, cv0, y_edge - 0.04),
             (fcu + 0.10, vc, y_spine - 0.04), (fcu - 0.10, vc, y_spine - 0.04)],
            [(fcu - 0.10, cv0, y_edge - 0.18), (fcu + 0.10, cv0, y_edge - 0.18),
             (fcu + 0.10, vc, y_spine - 0.34), (fcu - 0.10, vc, y_spine - 0.34)],
            "steel_dark", 1.5,
        )
        # South Y-arm
        b.quad_prism(
            [(fcu - 0.10, vc, y_spine - 0.04), (fcu + 0.10, vc, y_spine - 0.04),
             (fcu + 0.10, cv1, y_edge - 0.04), (fcu - 0.10, cv1, y_edge - 0.04)],
            [(fcu - 0.10, vc, y_spine - 0.34), (fcu + 0.10, vc, y_spine - 0.34),
             (fcu + 0.10, cv1, y_edge - 0.18), (fcu - 0.10, cv1, y_edge - 0.18)],
            "steel_dark", 1.5,
        )

    # Passenger underpass (passage sous-voies) glass & dark steel stair hood centered with station hall!
    uu0, uu1 = 5.0, 17.5
    uv0, uv1 = vc - 1.35, vc + 1.35
    b.box(uu0, uu1, uv0, uv0 + 0.10, Y_PLATFORM_TOP, Y_PLATFORM_TOP + 2.35, "canopy_glass", 2.0)
    b.box(uu0, uu1, uv1 - 0.10, uv1, Y_PLATFORM_TOP, Y_PLATFORM_TOP + 2.35, "canopy_glass", 2.0)
    b.box(uu1 - 0.10, uu1, uv0, uv1, Y_PLATFORM_TOP, Y_PLATFORM_TOP + 2.35, "canopy_glass", 2.0)
    # Dark interior descending stair pit & concrete steps visible from west entrance
    b.box(uu0 + 0.25, uu1 - 0.25, uv0 + 0.15, uv1 - 0.15, Y_PLATFORM_TOP - 0.02, Y_PLATFORM_TOP + 0.06, "plinth_dark", 2.0)
    for si in range(6):
        su0 = uu0 + 0.6 + si * 0.65
        sh = Y_PLATFORM_TOP + 0.06 + (5 - si) * 0.0
        b.box(su0, su0 + 0.52, uv0 + 0.20, uv1 - 0.20, Y_PLATFORM_TOP + 0.04, Y_PLATFORM_TOP + 0.18 + (5 - si) * 0.02,
              "steel_dark" if si % 2 == 0 else "concrete", 1.0)
    # Dark steel portal mullions along both glass walls
    for mu in np.linspace(uu0, uu1, 6):
        fmu = float(mu)
        b.box(fmu - 0.07, fmu + 0.07, uv0 - 0.04, uv0 + 0.14, Y_PLATFORM_TOP, Y_PLATFORM_TOP + 2.40, "steel_dark", 1.0)
        b.box(fmu - 0.07, fmu + 0.07, uv1 - 0.14, uv1 + 0.04, Y_PLATFORM_TOP, Y_PLATFORM_TOP + 2.40, "steel_dark", 1.0)
    b.box(uu0 - 0.08, uu1 + 0.08, uv0 - 0.08, uv1 + 0.08, Y_PLATFORM_TOP + 2.35, Y_PLATFORM_TOP + 2.52, "steel_dark", 1.5)
    b.sign_panel(0.5 * (uu0 + uu1), uv0 - 0.12, Y_PLATFORM_TOP + 2.72, width=3.4, height=0.62, depth=0.14, facing="N", mat_face="sign_sion_sm")

    # Hanging SBB clocks, SION blue signs, yellow "2"/"3" track markers, warm ceiling lights
    for lu in np.linspace(u0 + 14.0, u1 - 14.0, 16):
        b.box(float(lu) - 1.9, float(lu) + 1.9, vc - 1.45, vc - 1.22, y_spine + 0.05, y_spine + 0.15, "lamp_glow", 1.0)
        b.box(float(lu) - 1.9, float(lu) + 1.9, vc + 1.22, vc + 1.45, y_spine + 0.05, y_spine + 0.15, "lamp_glow", 1.0)

    for cu in (-78.0, -24.0, 11.25, 44.0, 74.0, 102.0):
        b.box(cu - 0.035, cu + 0.035, vc - 0.04, vc + 0.04, 11.02, y_spine + 0.04, "steel_dark", 1.0)
        b.box(cu - 0.12, cu + 0.12, vc - 0.12, vc + 0.12, y_spine - 0.08, y_spine + 0.04, "steel_dark", 1.0)
        b.sbb_clock(cu, vc, 10.65, radius=0.46, thickness=0.20, facing="EW", segs=24)

    y_sn_n = _island_roof_y(cv0 + 0.22)
    y_sn_s = _island_roof_y(cv1 - 0.22)
    for su in (-98.0, -48.0, 2.0, 56.0, 92.0):
        for ru in (su - 0.85, su + 0.85):
            b.box(ru - 0.03, ru + 0.03, cv0 + 0.18, cv0 + 0.26, 11.68, y_sn_n, "steel_dark", 1.0)
            b.box(ru - 0.03, ru + 0.03, cv1 - 0.26, cv1 - 0.18, 11.68, y_sn_s, "steel_dark", 1.0)
        b.sign_panel(su, cv0 + 0.22, 11.40, width=2.2, height=0.64, depth=0.12, facing="N", mat_face="sign_sion_sm")
        b.sign_panel(su, cv1 - 0.22, 11.40, width=2.2, height=0.64, depth=0.12, facing="S", mat_face="sign_sion_sm")

    # Crisp overhead Track "2"/"M1" & Track "3"/"M" signs with twin hanger rods to V-wing canopy (refs/gare_cff.jpg!)
    y_t2_ceil = _island_roof_y(cv0 + 0.35)
    y_t3_ceil = _island_roof_y(cv1 - 0.35)
    for tu in (-54.0, 11.25, 48.0, 76.0, 100.0):
        for rv in (cv0 + 0.14, cv0 + 0.56):
            b.box(tu - 0.03, tu + 0.03, rv - 0.03, rv + 0.03, 10.22, y_t2_ceil, "steel_dark", 1.0)
        b.sign_panel(tu, cv0 + 0.35, 11.42, width=0.82, height=0.82, depth=0.10, facing="EW", mat_face="sign_t2")
        b.sign_panel(tu, cv0 + 0.35, 10.50, width=0.62, height=0.62, depth=0.09, facing="EW", mat_face="sign_sector_m1")
        for rv in (cv1 - 0.56, cv1 - 0.14):
            b.box(tu - 0.03, tu + 0.03, rv - 0.03, rv + 0.03, 10.22, y_t3_ceil, "steel_dark", 1.0)
        b.sign_panel(tu, cv1 - 0.35, 11.42, width=0.82, height=0.82, depth=0.10, facing="EW", mat_face="sign_t3")
        b.sign_panel(tu, cv1 - 0.35, 10.50, width=0.62, height=0.62, depth=0.09, facing="EW", mat_face="sign_sector_m")
    # Island platform west-end Swiss SBB blue safety notice (refs/gare_cff.jpg!)
    b.box(u0 + 2.0, u0 + 2.12, vc - 0.06, vc + 0.06, Y_PLATFORM_TOP, Y_PLATFORM_TOP + 1.15, "steel_dark", 1.0)
    b.sign_panel(u0 + 2.06, vc, Y_PLATFORM_TOP + 0.92, width=0.86, height=0.44, depth=0.08, facing="EW", mat_face="sign_no_cross")

    # Departure display boxes & slatted oak waiting benches
    for bu in (-64.0, -34.0, -8.0, 38.0, 62.0):
        b.box(bu - 1.5, bu + 1.5, vc - 0.45, vc + 0.45, Y_PLATFORM_TOP + 0.44, Y_PLATFORM_TOP + 0.52, "timber", 1.5)
        for lu in (bu - 1.2, bu + 1.2):
            b.box(lu - 0.05, lu + 0.05, vc - 0.38, vc + 0.38, Y_PLATFORM_TOP, Y_PLATFORM_TOP + 0.44, "steel_dark", 1.0)
    for du in (-18.0, 24.0):
        b.box(du - 0.9, du + 0.9, vc - 0.14, vc + 0.14, Y_PLATFORM_TOP, Y_PLATFORM_TOP + 2.15, "sbb_blue", 1.0)
        b.box(du - 0.80, du + 0.80, vc - 0.16, vc - 0.13, Y_PLATFORM_TOP + 1.15, Y_PLATFORM_TOP + 1.98, "display_dark", 1.0)
        b.box(du - 0.80, du + 0.80, vc + 0.13, vc + 0.16, Y_PLATFORM_TOP + 1.15, Y_PLATFORM_TOP + 1.98, "display_dark", 1.0)

    return b.finalize()


# ---------------------------------------------------------------------------
# Export, Verification & Multi-Angle Preview Rendering
# ---------------------------------------------------------------------------
def export_glb(obj: bpy.types.Object, out_path: Path) -> None:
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
        export_attributes=True,
    )


def verify_glb(path: Path) -> dict:
    raw = path.read_bytes()
    magic, ver, total_len = struct.unpack_from("<III", raw, 0)
    assert magic == 0x46546C67 and ver == 2, f"Bad GLB header: {path}"
    jlen, jtype = struct.unpack_from("<II", raw, 12)
    assert jtype == 0x4E4F534A
    doc = json.loads(raw[20:20 + jlen].decode("utf-8"))
    blen, btype = struct.unpack_from("<II", raw, 20 + jlen)
    assert btype == 0x004E4942
    bc = raw[28 + jlen:28 + jlen + blen]
    exts = set(doc.get("extensionsUsed", []))
    forbidden = exts & {"KHR_draco_mesh_compression", "EXT_meshopt_compression", "KHR_texture_basisu"}
    assert not forbidden, f"Forbidden extensions in {path}: {forbidden}"
    double_sided = [m.get("name") for m in doc.get("materials", []) if m.get("doubleSided", False)]
    assert not double_sided, f"doubleSided=true materials in {path}: {double_sided}"

    def _read_acc_np(acc_idx: int) -> np.ndarray:
        acc = doc["accessors"][acc_idx]
        bv = doc["bufferViews"][acc["bufferView"]]
        off = bv.get("byteOffset", 0) + acc.get("byteOffset", 0)
        comp_dtype = {5121: np.uint8, 5123: np.uint16, 5125: np.uint32, 5126: np.float32}[acc["componentType"]]
        ncomp = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4}[acc["type"]]
        stride = bv.get("byteStride")
        cnt = int(acc["count"])
        if stride and stride != ncomp * np.dtype(comp_dtype).itemsize:
            arr = np.empty((cnt, ncomp), dtype=comp_dtype)
            item_sz = ncomp * np.dtype(comp_dtype).itemsize
            for i in range(cnt):
                arr[i] = np.frombuffer(bc, dtype=comp_dtype, count=ncomp, offset=off + i * stride)
            return arr
        return np.frombuffer(bc, dtype=comp_dtype, count=cnt * ncomp, offset=off).reshape(cnt, ncomp)

    # Check outward winding & normals on EVERY gare_sign_*, gare_sbb_clock, gare_track_* face!
    # Cast exact rays from each graphic triangle centroid along -n (must hit backing frame/drum
    # within 0.005..0.40m) and verify exported vertex NORMAL matches geometric winding normal.
    back_tris_list: list[tuple[np.ndarray, np.ndarray, np.ndarray]] = []
    graphic_prims: list[tuple[str, np.ndarray, np.ndarray, np.ndarray]] = []
    tri_total = 0
    mats_doc = doc.get("materials", [])
    for mesh in doc.get("meshes", []):
        for prim in mesh.get("primitives", []):
            idx = _read_acc_np(prim["indices"]).reshape(-1, 3)
            pos = _read_acc_np(prim["attributes"]["POSITION"])
            nrm = _read_acc_np(prim["attributes"]["NORMAL"])
            tri_total += len(idx)
            mname = mats_doc[prim["material"]].get("name", "") if "material" in prim else ""
            if mname in ("gare_steel_dark", "gare_steel_galv"):
                back_tris_list.append((pos[idx[:, 0]], pos[idx[:, 1]], pos[idx[:, 2]]))
            if any(mname.startswith(pref) for pref in ("gare_sign_", "gare_sbb_clock", "gare_track_")):
                graphic_prims.append((mname, pos, nrm, idx))

    if graphic_prims:
        assert back_tris_list, f"{path}: missing backing frame/drum geometry for graphic outward-normal check"
        bt0 = np.vstack([t[0] for t in back_tris_list])
        bt1 = np.vstack([t[1] for t in back_tris_list])
        bt2 = np.vstack([t[2] for t in back_tris_list])
        e1 = bt1 - bt0
        e2 = bt2 - bt0

        def _ray_hits_backing(orig: np.ndarray, direction: np.ndarray, t_min: float, t_max: float) -> bool:
            h = np.cross(direction, e2)
            a = np.sum(e1 * h, axis=1)
            valid = np.abs(a) > 1e-7
            if not np.any(valid):
                return False
            f = 1.0 / a[valid]
            s = orig[None, :] - bt0[valid]
            u = f * np.sum(s * h[valid], axis=1)
            m = (u >= -1e-4) & (u <= 1.0 + 1e-4)
            if not np.any(m):
                return False
            q = np.cross(s[m], e1[valid][m])
            v = f[m] * np.sum(direction[None, :] * q, axis=1)
            m2 = (v >= -1e-4) & (u[m] + v <= 1.0 + 1e-4)
            if not np.any(m2):
                return False
            t = f[m][m2] * np.sum(e2[valid][m][m2] * q[m2], axis=1)
            return bool(np.any((t >= t_min) & (t <= t_max)))

        checked_tris = 0
        inverted_tris = 0
        for mname, pos, nrm, idx in graphic_prims:
            p0, p1, p2 = pos[idx[:, 0]], pos[idx[:, 1]], pos[idx[:, 2]]
            gn = np.cross(p1 - p0, p2 - p0)
            gn_len = np.linalg.norm(gn, axis=1, keepdims=True)
            gn = gn / np.maximum(gn_len, 1e-8)
            vn = (nrm[idx[:, 0]] + nrm[idx[:, 1]] + nrm[idx[:, 2]]) / 3.0
            vn = vn / np.maximum(np.linalg.norm(vn, axis=1, keepdims=True), 1e-8)
            centroids = (p0 + p1 + p2) / 3.0
            agree = np.sum(gn * vn, axis=1)
            for ti in range(len(idx)):
                c = centroids[ti]
                n = gn[ti]
                hit_behind = _ray_hits_backing(c, -n, 0.005, 0.42)
                hit_front = _ray_hits_backing(c, n, 0.005, 0.42)
                checked_tris += 1
                if agree[ti] < 0.95 or (hit_front and not hit_behind):
                    inverted_tris += 1
                    print(f"[INVERTED] {path.name} mat={mname} tri={ti} agree={agree[ti]:.3f} "
                          f"hit_behind={hit_behind} hit_front={hit_front} n={n} c={c}")
        assert inverted_tris == 0, f"{path.name}: {inverted_tris}/{checked_tris} graphic tris inverted!"
        print(f"[NORMALS OK] {path.name}: {checked_tris} sign/clock/track tris verified strictly outward (0 inverted)")

    return {
        "file": path.name,
        "bytes": len(raw),
        "tris": tri_total,
        "materials": len(doc.get("materials", [])),
        "images": len(doc.get("images", [])),
        "textures": len(doc.get("textures", [])),
    }


def _look_at(cam_obj: bpy.types.Object, eye: Vector, target: Vector) -> None:
    cam_obj.location = eye
    direction = target - eye
    cam_obj.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()


def render_views(render_dir: Path, mats: dict[str, bpy.types.Material], only_shot: str | None = None) -> list[str]:
    """Render 4 crisp verification views using Blender Cycles CPU (reliable headless quality)."""
    render_dir.mkdir(parents=True, exist_ok=True)
    # Add temporary ground plane representing Place de la Gare & rail corridor (hidden before export)
    bm = bmesh.new()
    # Ground plane at y = 7.45m, tracks trough at 6.95m
    p0 = uvy_to_blender(-165.0, -45.0, 7.45)
    p1 = uvy_to_blender(135.0, -45.0, 7.45)
    p2 = uvy_to_blender(135.0, 52.0, 7.45)
    p3 = uvy_to_blender(-165.0, 52.0, 7.45)
    vs = [bm.verts.new(p) for p in (p0, p1, p2, p3)]
    bm.faces.new(vs)
    gmesh = bpy.data.meshes.new("_temp_ground")
    bm.to_mesh(gmesh)
    bm.free()
    gmat = bpy.data.materials.new("_temp_ground_mat")
    gmat.use_nodes = True
    bsdf = gmat.node_tree.nodes.get("Principled BSDF")
    bsdf.inputs["Base Color"].default_value = (0.14, 0.15, 0.16, 1.0)
    bsdf.inputs["Roughness"].default_value = 0.92
    gmesh.materials.append(gmat)
    gobj = bpy.data.objects.new("_temp_ground", gmesh)
    bpy.context.collection.objects.link(gobj)

    # Temporary rail ballast & twin steel rails along Track 1 (v=14..20) & Track 2 (v=28..34) for clearance check
    bm_r = bmesh.new()
    rmat_bal = bpy.data.materials.new("_temp_ballast")
    rmat_bal.use_nodes = True
    rmat_bal.node_tree.nodes.get("Principled BSDF").inputs["Base Color"].default_value = (0.12, 0.11, 0.10, 1.0)
    rmat_bal.node_tree.nodes.get("Principled BSDF").inputs["Roughness"].default_value = 0.95
    rmat_rail = bpy.data.materials.new("_temp_rail")
    rmat_rail.use_nodes = True
    rb = rmat_rail.node_tree.nodes.get("Principled BSDF")
    rb.inputs["Base Color"].default_value = (0.45, 0.42, 0.39, 1.0)
    rb.inputs["Metallic"].default_value = 0.85
    rb.inputs["Roughness"].default_value = 0.35
    def _tbox(u0, u1, v0, v1, y0, y1, mi):
        pts = [
            uvy_to_blender(u0, v0, y0), uvy_to_blender(u1, v0, y0),
            uvy_to_blender(u1, v1, y0), uvy_to_blender(u0, v1, y0),
            uvy_to_blender(u0, v0, y1), uvy_to_blender(u1, v0, y1),
            uvy_to_blender(u1, v1, y1), uvy_to_blender(u0, v1, y1),
        ]
        vs_ = [bm_r.verts.new(p) for p in pts]
        for fi in [(4,5,6,7), (0,1,5,4), (2,3,7,6), (1,2,6,5), (3,0,4,7)]:
            fc = bm_r.faces.new([vs_[k] for k in fi])
            fc.material_index = mi
    for v_trk in (16.9, 30.8, 36.2):
        _tbox(-160.0, 130.0, v_trk - 2.3, v_trk + 2.3, 7.42, 7.50, 0)
        _tbox(-160.0, 130.0, v_trk - 0.78, v_trk - 0.68, 7.50, 7.64, 1)
        _tbox(-160.0, 130.0, v_trk + 0.68, v_trk + 0.78, 7.50, 7.64, 1)
    rmesh = bpy.data.meshes.new("_temp_rails")
    bm_r.to_mesh(rmesh)
    bm_r.free()
    rmesh.materials.append(rmat_bal)
    rmesh.materials.append(rmat_rail)
    robj = bpy.data.objects.new("_temp_rails", rmesh)
    bpy.context.collection.objects.link(robj)

    # Crisp Alpine afternoon sky + balanced exposure (AgX)
    scene = bpy.context.scene
    scene.render.engine = "CYCLES"
    scene.cycles.device = "CPU"
    scene.cycles.samples = 28
    scene.cycles.use_denoising = True
    try:
        scene.cycles.denoiser = "OPENIMAGEDENOISE"
    except Exception:
        scene.cycles.use_denoising = False
    scene.render.resolution_x = 1280
    scene.render.resolution_y = 720
    scene.render.image_settings.file_format = "PNG"
    scene.view_settings.view_transform = "AgX"

    world = bpy.data.worlds.new("_temp_world")
    scene.world = world
    world.use_nodes = True
    wnt = world.node_tree
    wnt.nodes.clear()
    bg = wnt.nodes.new("ShaderNodeBackground")
    sky = wnt.nodes.new("ShaderNodeTexSky")
    sky.sky_type = "MULTIPLE_SCATTERING"
    sky.sun_disc = True
    sky.sun_elevation = math.radians(33.0)
    sky.sun_rotation = math.radians(32.0)  # NW Alpine light onto Place de la Gare facade
    bg.inputs["Strength"].default_value = 0.20
    out = wnt.nodes.new("ShaderNodeOutputWorld")
    wnt.links.new(sky.outputs["Color"], bg.inputs["Color"])
    wnt.links.new(bg.outputs["Background"], out.inputs["Surface"])

    # Camera shots in station-local (u, v, y_world) for razor-sharp framing!
    shots = [
        ("01_place_de_la_gare_facade.png", (-24.0, -45.0, 14.8), (10.0, -4.0, 13.0), 29.0, 34.0),
        ("02_platform_canopy_side.png",    (56.0, 42.0, 12.2),   (2.0, 14.0, 11.2),  28.0, 146.0),
        ("03_aerial_overview.png",         (-68.0, -76.0, 56.0), (8.0, 8.0, 10.5),   28.0, 42.0),
        ("04_clock_portal_closeup.png",    (2.2, -28.0, 11.8),   (11.25, -9.2, 14.6), 40.0, 26.0),
    ]

    cam_data = bpy.data.cameras.new("_temp_cam")
    cam_obj = bpy.data.objects.new("_temp_cam", cam_data)
    bpy.context.collection.objects.link(cam_obj)
    scene.camera = cam_obj

    paths: list[str] = []
    for fname, eye_uvy, tgt_uvy, lens, sun_rot_deg in shots:
        if only_shot and only_shot not in fname:
            continue
        sky.sun_rotation = math.radians(sun_rot_deg)
        cam_data.lens = lens
        _look_at(cam_obj, uvy_to_blender(*eye_uvy), uvy_to_blender(*tgt_uvy))
        out_p = render_dir / fname
        scene.render.filepath = str(out_p)
        bpy.ops.render.render(write_still=True)
        paths.append(str(out_p))

    bpy.data.objects.remove(gobj, do_unlink=True)
    bpy.data.objects.remove(robj, do_unlink=True)
    bpy.data.objects.remove(cam_obj, do_unlink=True)
    return paths


def write_placements(out_dir: Path, stats: list[dict]) -> Path:
    total_bytes = sum(s["bytes"] for s in stats)
    total_tris = sum(s["tris"] for s in stats)
    payload = {
        "version": 1,
        "landmark": "Gare de Sion (SBB CFF FFS)",
        "kit": "landmarks/gare_cff",
        "coordinate_space": "sion_gltf_yup_meters",
        "reference": "swisstopo swissALTI3D 2024 0.5m DTM + swissBUILDINGS3D 3.0 (city_6_10.rcga bid=1376, 2327, 2328) + gare_de_sion_tracks_platforms.jpg",
        "station_axis_deg": AXIS_ANGLE_DEG,
        "replaces_cga_bids": REPLACES_CGA_BIDS,
        "replaces_manifest_ids": REPLACES_MANIFEST_IDS,
        "replaces_notes": "Suppress swisstopo bid=1376 (main Gare de Sion building), bid=2328 (Platform 1 canopy), bid=2327 (Island Platform 2/3 canopy). Preserve bid=1515, 2334, 2335, 1248.",
        "total_bytes": total_bytes,
        "total_tris": total_tris,
        "placements": [
            {
                "kit": "landmarks/gare_cff",
                "asset": "gare_cff_station_hall",
                "glb": "gare_cff_station_hall.glb",
                "x": ANCHOR_X,
                "y": ANCHOR_Y,
                "z": ANCHOR_Z,
                "yOffset": 0.0,
                "yaw_deg": 0.0,
                "yawDeg": 0.0,
                "scale": 1.0,
                "alignToSlope": False,
                "cullDistM": 2200.0,
                "shadow": True,
                "note": "Main Gare de Sion civic station hall, arched portals, steep slate-hipped roof, copper dormers, SBB clocks & SION signage, west Buffet & east wings, north iron/glass marquise, 2 CarPostal forecourt shelters (bid=1376, axis -13.375 deg baked into mesh)"
            },
            {
                "kit": "landmarks/gare_cff",
                "asset": "gare_cff_platform_canopy_1",
                "glb": "gare_cff_platform_canopy_1.glb",
                "x": ANCHOR_X,
                "y": ANCHOR_Y,
                "z": ANCHOR_Z,
                "yOffset": 0.0,
                "yaw_deg": 0.0,
                "yawDeg": 0.0,
                "scale": 1.0,
                "alignToSlope": False,
                "cullDistM": 2200.0,
                "shadow": True,
                "note": "Platform 1 concrete deck & 214m dark corrugated steel/glass cantilevered canopy with H-beam columns, SBB clocks, SION blue signs, track 1 markers & benches (bid=2328)"
            },
            {
                "kit": "landmarks/gare_cff",
                "asset": "gare_cff_platform_canopy_island",
                "glb": "gare_cff_platform_canopy_island.glb",
                "x": ANCHOR_X,
                "y": ANCHOR_Y,
                "z": ANCHOR_Z,
                "yOffset": 0.0,
                "yaw_deg": 0.0,
                "yawDeg": 0.0,
                "scale": 1.0,
                "alignToSlope": False,
                "cullDistM": 2200.0,
                "shadow": True,
                "note": "Island Platform 2/3 concrete deck & 258.6m butterfly V-wing steel/glass canopy, underpass glass kiosk, Y-rafters, SBB clocks, track 2/3 markers, benches & displays (bid=2327)"
            },
        ],
    }
    ppath = out_dir / "placements.json"
    ppath.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")
    return ppath


def main(argv: list[str]) -> None:
    if "--" in argv:
        argv = argv[argv.index("--") + 1:]
    ap = argparse.ArgumentParser()
    ap.add_argument("--out-dir", type=Path, required=True)
    ap.add_argument("--render-dir", type=Path, default=None)
    ap.add_argument("--only-shot", type=str, default=None)
    args = ap.parse_args(argv)

    bpy.ops.wm.read_factory_settings(use_empty=True)

    with tempfile.TemporaryDirectory(prefix="gare_cff_tex_") as tmp_tex:
        mats = build_materials(Path(tmp_tex))
        objs = [
            ("gare_cff_station_hall.glb", build_station_hall(mats)),
            ("gare_cff_platform_canopy_1.glb", build_platform_canopy_1(mats)),
            ("gare_cff_platform_canopy_island.glb", build_platform_canopy_island(mats)),
        ]

        stats: list[dict] = []
        for fname, obj in objs:
            out_p = args.out_dir / fname
            export_glb(obj, out_p)
            st = verify_glb(out_p)
            stats.append(st)
            print(f"[EXPORT] {st['file']}: {st['bytes']:,} B ({st['bytes']/1024/1024:.2f} MiB), "
                  f"{st['tris']:,} tris, {st['materials']} mats, {st['images']} imgs")

        total_bytes = sum(s["bytes"] for s in stats)
        total_tris = sum(s["tris"] for s in stats)
        print(f"[TOTAL] {total_bytes:,} B ({total_bytes/1024/1024:.2f} MiB / 3.50 MiB max), {total_tris:,} tris")
        assert total_bytes <= MAX_TOTAL_BYTES, f"Exceeded 3.5 MiB budget: {total_bytes} > {MAX_TOTAL_BYTES}"

        pp = write_placements(args.out_dir, stats)
        print(f"[MANIFEST] {pp}")

        if args.render_dir is not None:
            rpaths = render_views(args.render_dir, mats, only_shot=args.only_shot)
            for rp in rpaths:
                print(f"[RENDER] {rp}")


if __name__ == "__main__":
    main(sys.argv)
