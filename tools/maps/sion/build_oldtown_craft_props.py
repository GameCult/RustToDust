"""Deterministic Blender 5.3.1 hero prop generator & streets_sion.rstr placement
sampler for the Sion Old Town Craft Streetscape & Courtyard Prop Pack.

Authors 8 reusable hero glTF 2.0 (.glb) props with real multi-part geometry,
clean metric UVs, and embedded procedural PBR textures (JPEG/PNG, no Draco/KTX2)
compatible with client/SionCuratedPropsRenderer.cs with zero C# changes:

  1. oldtown_valais_fountain.glb       - Carved Valaisan limestone trough fountain,
                                         bucket rests, fluted column, bronze spouts
  2. oldtown_wrought_iron_lantern.glb  - Classic 19th-c. Swiss Old Town post lantern
                                         with ladder rest, verdigris cupola & amber glow
  3. oldtown_cafe_terrace_set.glb      - Valaisan cafe terrace: scalloped striped
                                         umbrella, 2 marble bistro tables, 4 chairs,
                                         low larch planter barrier with greenery
  4. oldtown_bollard_chain_barrier.glb - Pair of beveled limestone plaza bollards
                                         joined by catenary forged-iron link chain
  5. oldtown_tree_planter_grate.glb    - Raised limestone planter curb, slotted
                                         wrought-iron tree grate, iron guard & sapling
  6. oldtown_market_stall.glb          - Timber-framed Swiss market stall with striped
                                         canvas canopy & Valais produce/cheese crates
  7. oldtown_park_bench.glb            - Classic Sion green-painted timber & scrolled
                                         cast-iron park bench
  8. oldtown_wayfinding_signpost.glb   - Historic cast-iron & brass signpost with
                                         painted enamel landmark blades & Sion crest

Coordinate contract (glTF Y-up via export_yup=True):
  +X = right, +Y = up (ground Y = 0.0, anchor skirts <= -0.05 m), +Z = front.
  Internal glTF -> Blender transform: (x, y, z) -> (x, -z, y).

Usage:
  blender --background --factory-startup --python tools/maps/sion/build_oldtown_craft_props.py -- \
      --out-dir assets/kits/sion/props/oldtown_craft \
      --sheet-dir <scratch_dir>

  python tools/maps/sion/build_oldtown_craft_props.py --placements-only \
      --out-dir assets/kits/sion/props/oldtown_craft \
      --sheet-dir <scratch_dir>
"""
from __future__ import annotations

import argparse
import json
import math
import site
import struct
import sys
import tempfile
import zlib
from collections import Counter
from pathlib import Path
from typing import Sequence

_user_site = site.getusersitepackages()
if _user_site and _user_site not in sys.path:
    sys.path.append(_user_site)

REPO_ROOT = Path(__file__).resolve().parents[3]
GLB_MAGIC = 0x46546C67
GLB_VERSION = 2
CHUNK_JSON = 0x4E4F534A
CHUNK_BIN = 0x004E4942
MAX_TOTAL_BYTES = 3 * 1024 * 1024  # 3 MiB hard budget


# ---------------------------------------------------------------------------
# Procedural Seamless PBR Texture Synthesizer (numpy + PIL)
# ---------------------------------------------------------------------------

def generate_pbr_textures(tex_dir: Path) -> dict[str, dict[str, Path]]:
    """Synthesize compact, crisp, tileable PBR maps (JPG opaque, PNG crisp signs)."""
    import numpy as np
    from PIL import Image, ImageDraw, ImageFont

    tex_dir.mkdir(parents=True, exist_ok=True)

    def tile_noise(n: int, freq: int, seed: int) -> np.ndarray:
        rng = np.random.default_rng(seed)
        grid = rng.random((freq, freq), dtype=np.float32)
        yy = np.linspace(0, freq, n, endpoint=False, dtype=np.float32)
        xx = np.linspace(0, freq, n, endpoint=False, dtype=np.float32)
        y0 = np.floor(yy).astype(np.int32) % freq
        x0 = np.floor(xx).astype(np.int32) % freq
        y1 = (y0 + 1) % freq
        x1 = (x0 + 1) % freq
        fy = (yy - np.floor(yy))[:, None]
        fx = (xx - np.floor(xx))[None, :]
        sy = fy * fy * (3.0 - 2.0 * fy)
        sx = fx * fx * (3.0 - 2.0 * fx)
        a = grid[y0[:, None], x0[None, :]]
        b = grid[y0[:, None], x1[None, :]]
        c = grid[y1[:, None], x0[None, :]]
        d = grid[y1[:, None], x1[None, :]]
        return (a * (1 - sx) + b * sx) * (1 - sy) + (c * (1 - sx) + d * sx) * sy

    def tile_fbm(n: int, base_freq: int, octaves: int, seed: int) -> np.ndarray:
        acc = np.zeros((n, n), dtype=np.float32)
        norm = 0.0
        amp = 0.5
        f = base_freq
        for i in range(octaves):
            acc += amp * tile_noise(n, min(f, n), seed + i * 37)
            norm += amp
            amp *= 0.5
            f *= 2
        return acc / max(norm, 1e-6)

    def height_to_normal(h: np.ndarray, strength: float) -> np.ndarray:
        # OpenGL tangent-space normal (+X right, +Y up, +Z out)
        hl = np.roll(h, 1, axis=1)
        hr = np.roll(h, -1, axis=1)
        hu = np.roll(h, 1, axis=0)
        hd = np.roll(h, -1, axis=0)
        dx = (hl - hr) * strength
        dy = (hd - hu) * strength
        dz = np.ones_like(h)
        inv = 1.0 / np.sqrt(dx * dx + dy * dy + dz * dz)
        rgb = np.stack([0.5 + 0.5 * dx * inv, 0.5 + 0.5 * dy * inv, 0.5 + 0.5 * dz * inv], axis=-1)
        return np.clip(rgb * 255.0 + 0.5, 0, 255).astype(np.uint8)

    def save_jpg(arr: np.ndarray, path: Path, q: int = 84) -> Path:
        u8 = np.clip(arr, 0, 255).astype(np.uint8)
        Image.fromarray(u8, mode="RGB").save(path, format="JPEG", quality=q, optimize=True)
        return path

    def save_orm(r_ao: np.ndarray, g_rgh: np.ndarray, b_met: np.ndarray, path: Path, q: int = 82) -> Path:
        rgb = np.stack([r_ao, g_rgh, b_met], axis=-1) * 255.0
        return save_jpg(rgb, path, q=q)

    def load_font(size: int, bold: bool = True):
        cands = (
            ["C:/Windows/Fonts/georgiab.ttf", "C:/Windows/Fonts/segoeuib.ttf", "C:/Windows/Fonts/arialbd.ttf"]
            if bold
            else ["C:/Windows/Fonts/georgia.ttf", "C:/Windows/Fonts/segoeui.ttf", "C:/Windows/Fonts/arial.ttf"]
        )
        for fp in cands:
            try:
                return ImageFont.truetype(fp, size)
            except Exception:
                continue
        return ImageFont.load_default()

    out: dict[str, dict[str, Path]] = {}

    # 1. Weathered Valais limestone (256x256)
    n = 256
    macro = tile_fbm(n, 4, 4, 101)
    mid = tile_fbm(n, 16, 3, 131)
    rng = np.random.default_rng(149)
    grit = rng.random((n, n), dtype=np.float32)
    vein = np.abs(np.sin((np.linspace(0, 2 * math.pi, n)[:, None] * 2.0 + macro * 4.5)))
    fleck = np.where(grit < 0.10, -0.14, np.where(grit > 0.90, 0.08, 0.0))
    h_stone = np.clip(0.55 + (macro - 0.5) * 0.25 + (mid - 0.5) * 0.22 + (vein - 0.5) * 0.10 + fleck * 0.6, 0, 1)
    base = np.clip(0.70 + (macro - 0.5) * 0.16 + (mid - 0.5) * 0.10 + fleck * 0.55, 0.36, 0.92)
    lichen = np.clip((macro - 0.62) * 2.2, 0.0, 0.22)
    alb = np.stack([
        base * (1.03 - lichen * 0.40),
        base * (0.99 - lichen * 0.15),
        base * (0.90 - lichen * 0.45),
    ], axis=-1) * 255.0
    out["limestone"] = {
        "alb": save_jpg(alb, tex_dir / "limestone_alb.jpg", 84),
        "nrm": save_jpg(height_to_normal(h_stone, 2.2), tex_dir / "limestone_nrm.jpg", 80),
        "orm": save_orm(0.72 + 0.28 * h_stone, 0.86 - 0.16 * h_stone, np.full((n, n), 0.02, np.float32), tex_dir / "limestone_orm.jpg", 76),
    }

    # 2. Dark damp plinth granite (128x128)
    n = 128
    gm = tile_fbm(n, 4, 3, 211)
    gf = tile_noise(n, 32, 223)
    gg = np.random.default_rng(227).random((n, n), dtype=np.float32)
    h_plinth = np.clip(0.5 + (gm - 0.5) * 0.25 + (gf - 0.5) * 0.28 + (gg - 0.5) * 0.18, 0, 1)
    pl_l = np.clip(0.42 + (gm - 0.5) * 0.14 + (gf - 0.5) * 0.12 + (gg - 0.5) * 0.10, 0.22, 0.66)
    out["plinth_stone"] = {
        "alb": save_jpg(np.stack([pl_l * 1.02, pl_l * 0.99, pl_l * 0.93], axis=-1) * 255.0, tex_dir / "plinth_alb.jpg", 82),
        "nrm": save_jpg(height_to_normal(h_plinth, 2.5), tex_dir / "plinth_nrm.jpg", 78),
        "orm": save_orm(0.65 + 0.35 * h_plinth, 0.90 - 0.18 * h_plinth, np.full((n, n), 0.03, np.float32), tex_dir / "plinth_orm.jpg", 75),
    }

    # 3. Patinated wrought iron (128x128)
    n = 128
    im = tile_fbm(n, 6, 3, 307)
    ip = tile_noise(n, 24, 311)
    h_iron = np.clip(0.5 + (im - 0.5) * 0.28 + (ip - 0.5) * 0.30, 0, 1)
    rust = np.clip((im - 0.68) * 2.4 * (1.0 - h_iron), 0.0, 0.40)
    ir = np.clip(0.15 + (h_iron - 0.5) * 0.08 + rust * 0.30, 0.08, 0.48)
    ig = np.clip(0.155 + (h_iron - 0.5) * 0.08 + rust * 0.11, 0.08, 0.34)
    ib = np.clip(0.165 + (h_iron - 0.5) * 0.08 - rust * 0.04, 0.08, 0.30)
    out["wrought_iron"] = {
        "alb": save_jpg(np.stack([ir, ig, ib], axis=-1) * 255.0, tex_dir / "iron_alb.jpg", 82),
        "nrm": save_jpg(height_to_normal(h_iron, 1.8), tex_dir / "iron_nrm.jpg", 78),
        "orm": save_orm(0.70 + 0.30 * h_iron, 0.46 + 0.24 * (1.0 - h_iron) + rust * 0.25, np.full((n, n), 0.80, np.float32), tex_dir / "iron_orm.jpg", 75),
    }

    # 4. Oxidized bronze / verdigris patina (128x128)
    n = 128
    bm = tile_fbm(n, 4, 3, 401)
    bf = tile_noise(n, 20, 409)
    h_br = np.clip(0.52 + (bm - 0.5) * 0.22 + (bf - 0.5) * 0.18, 0, 1)
    verd = np.clip((bm - 0.48) * 2.1 * (1.0 - bf * 0.5), 0.0, 0.62)
    br = (0.42 * (1 - verd) + 0.22 * verd) * (0.85 + 0.30 * h_br)
    bg = (0.31 * (1 - verd) + 0.44 * verd) * (0.85 + 0.30 * h_br)
    bb = (0.20 * (1 - verd) + 0.38 * verd) * (0.85 + 0.30 * h_br)
    out["bronze_patina"] = {
        "alb": save_jpg(np.stack([br, bg, bb], axis=-1) * 255.0, tex_dir / "bronze_alb.jpg", 82),
        "nrm": save_jpg(height_to_normal(h_br, 1.5), tex_dir / "bronze_nrm.jpg", 78),
        "orm": save_orm(0.74 + 0.26 * h_br, 0.34 + 0.38 * verd, np.clip(0.86 - 0.48 * verd, 0.2, 0.92), tex_dir / "bronze_orm.jpg", 75),
    }

    # 5. Brushed antique brass (128x128)
    n = 128
    rng = np.random.default_rng(457)
    row = rng.random((n, 1), dtype=np.float32) * 0.7 + tile_noise(n, 16, 461) * 0.3
    tarn = tile_fbm(n, 4, 3, 463)
    h_bs = np.clip(0.5 + (row - 0.5) * 0.24, 0, 1)
    bl = np.clip(0.88 - tarn * 0.16 + (row - 0.5) * 0.10, 0.55, 1.0)
    out["brass"] = {
        "alb": save_jpg(np.stack([bl * 0.98, bl * 0.78, bl * 0.36], axis=-1) * 255.0, tex_dir / "brass_alb.jpg", 84),
        "nrm": save_jpg(height_to_normal(h_bs, 0.85), tex_dir / "brass_nrm.jpg", 78),
        "orm": save_orm(np.full((n, n), 0.92, np.float32), 0.24 + tarn * 0.22, np.full((n, n), 0.90, np.float32), tex_dir / "brass_orm.jpg", 75),
    }

    # 6. Aged Valais larch timber (256x128) — calm horizontal boards, subtle grain
    nh, nw = 128, 256
    yy = np.linspace(0, 1, nh, endpoint=False)[:, None]
    warp = tile_fbm(nh, 2, 3, 503)
    warp_w = np.tile(warp, (1, 2))
    ring = 0.5 + 0.5 * np.sin((yy * 20.0 + warp_w * 0.42) * 2.0 * math.pi)
    streak = tile_fbm(nh, 4, 3, 509)
    streak_w = np.tile(streak, (1, 2))
    h_wd = np.clip(0.5 + (ring - 0.5) * 0.14 + (streak_w - 0.5) * 0.16, 0, 1)
    plank_seam = np.where((np.arange(nh)[:, None] % 32) < 2, 0.62, 1.0)
    board_var = np.repeat(np.array([0.96, 1.03, 0.94, 1.01], dtype=np.float32), 32)[:, None]
    wr = np.clip((0.46 + 0.09 * ring + (streak_w - 0.5) * 0.08) * board_var * plank_seam, 0.16, 0.72)
    wg = np.clip((0.30 + 0.07 * ring + (streak_w - 0.5) * 0.06) * board_var * plank_seam, 0.10, 0.54)
    wb = np.clip((0.17 + 0.04 * ring + (streak_w - 0.5) * 0.04) * board_var * plank_seam, 0.06, 0.36)
    out["timber_larch"] = {
        "alb": save_jpg(np.stack([wr, wg, wb], axis=-1) * 255.0, tex_dir / "timber_alb.jpg", 84),
        "nrm": save_jpg(height_to_normal(h_wd * plank_seam, 1.2), tex_dir / "timber_nrm.jpg", 78),
        "orm": save_orm(0.76 + 0.24 * h_wd * plank_seam, 0.80 - 0.10 * ring, np.zeros((nh, nw), np.float32), tex_dir / "timber_orm.jpg", 74),
    }

    # 7. Classic Sion forest-green painted bench timber (256x128)
    wear = np.clip((streak_w - 0.68) * 2.2, 0.0, 0.30)
    gr = (0.14 * (1 - wear) + wr * wear) * (0.90 + 0.18 * ring)
    gg = (0.31 * (1 - wear) + wg * wear) * (0.90 + 0.18 * ring)
    gb = (0.20 * (1 - wear) + wb * wear) * (0.90 + 0.18 * ring)
    out["timber_sion_green"] = {
        "alb": save_jpg(np.stack([gr, gg, gb], axis=-1) * 255.0, tex_dir / "green_timber_alb.jpg", 84),
        "nrm": out["timber_larch"]["nrm"],
        "orm": save_orm(0.80 + 0.20 * h_wd, 0.52 + 0.24 * wear, np.zeros((nh, nw), np.float32), tex_dir / "green_timber_orm.jpg", 74),
    }

    # 8. Striped Valais woven canvas (wine-red & warm cream) (256x256)
    n = 256
    ux = np.linspace(0, 1, n, endpoint=False)[None, :]
    vy = np.linspace(0, 1, n, endpoint=False)[:, None]
    weave = 0.5 + 0.25 * np.sin(ux * 64.0 * 2.0 * math.pi) + 0.25 * np.sin(vy * 64.0 * 2.0 * math.pi)
    weath = tile_fbm(n, 3, 2, 607)
    stripe = (np.floor(ux * 8.0) % 2) == 0
    sr = np.where(stripe, 0.58, 0.90) * (0.88 + 0.14 * weave - 0.08 * (weath - 0.5))
    sg = np.where(stripe, 0.14, 0.85) * (0.88 + 0.14 * weave - 0.08 * (weath - 0.5))
    sb = np.where(stripe, 0.14, 0.74) * (0.88 + 0.14 * weave - 0.08 * (weath - 0.5))
    out["canvas_striped"] = {
        "alb": save_jpg(np.stack([sr, sg, sb], axis=-1) * 255.0, tex_dir / "canvas_striped_alb.jpg", 85),
        "nrm": save_jpg(height_to_normal(weave, 1.5), tex_dir / "canvas_nrm.jpg", 78),
        "orm": save_orm(0.80 + 0.20 * weave, 0.92 - 0.08 * weave, np.zeros((n, n), np.float32), tex_dir / "canvas_orm.jpg", 72),
    }

    # 9. Cream woven canvas (256x256)
    cr = 0.91 * (0.88 + 0.14 * weave - 0.09 * (weath - 0.5))
    cg = 0.86 * (0.88 + 0.14 * weave - 0.09 * (weath - 0.5))
    cb = 0.75 * (0.88 + 0.14 * weave - 0.09 * (weath - 0.5))
    out["canvas_cream"] = {
        "alb": save_jpg(np.stack([cr, cg, cb], axis=-1) * 255.0, tex_dir / "canvas_cream_alb.jpg", 84),
        "nrm": out["canvas_striped"]["nrm"],
        "orm": out["canvas_striped"]["orm"],
    }

    # 10. Fountain alpine water (128x128)
    n = 128
    ux = np.linspace(0, 1, n, endpoint=False)[None, :]
    vy = np.linspace(0, 1, n, endpoint=False)[:, None]
    r_d = np.sqrt((ux - 0.5) ** 2 + (vy - 0.5) ** 2)
    rip = 0.5 + 0.25 * np.sin(r_d * 34.0) + 0.25 * (tile_fbm(n, 6, 2, 701) - 0.5) * 2.0
    out["water"] = {
        "alb": save_jpg(np.stack([0.10 + 0.08 * rip, 0.26 + 0.14 * rip, 0.31 + 0.15 * rip], axis=-1) * 255.0, tex_dir / "water_alb.jpg", 82),
        "nrm": save_jpg(height_to_normal(rip, 1.3), tex_dir / "water_nrm.jpg", 78),
        "orm": save_orm(np.ones((n, n), np.float32), np.full((n, n), 0.07, np.float32), np.full((n, n), 0.12, np.float32), tex_dir / "water_orm.jpg", 72),
    }

    # 11. Marble cafe tabletop (128x128)
    n = 128
    mm = tile_fbm(n, 3, 4, 751)
    ux = np.linspace(0, 1, n, endpoint=False)[None, :]
    vy = np.linspace(0, 1, n, endpoint=False)[:, None]
    veins = np.exp(-((np.sin((ux * 2.0 + vy * 1.3 + mm * 1.8) * math.pi)) ** 2) * 26.0)
    mr = 0.90 - veins * 0.24
    mg = 0.88 - veins * 0.24
    mb = 0.84 - veins * 0.22
    out["marble"] = {
        "alb": save_jpg(np.stack([mr, mg, mb], axis=-1) * 255.0, tex_dir / "marble_alb.jpg", 84),
        "nrm": out["limestone"]["nrm"],
        "orm": save_orm(np.ones((n, n), np.float32), 0.18 + 0.12 * veins, np.zeros((n, n), np.float32), tex_dir / "marble_orm.jpg", 72),
    }

    # 12. Dark organic soil / mulch (128x128)
    n = 128
    sm = tile_fbm(n, 8, 3, 811)
    sg = np.random.default_rng(821).random((n, n), dtype=np.float32)
    hs = np.clip(sm * 0.65 + sg * 0.35, 0, 1)
    out["soil"] = {
        "alb": save_jpg(np.stack([0.24 + 0.18 * hs, 0.18 + 0.13 * hs, 0.12 + 0.09 * hs], axis=-1) * 255.0, tex_dir / "soil_alb.jpg", 82),
        "nrm": save_jpg(height_to_normal(hs, 2.8), tex_dir / "soil_nrm.jpg", 78),
        "orm": save_orm(0.55 + 0.45 * hs, 0.93 - 0.06 * hs, np.zeros((n, n), np.float32), tex_dir / "soil_orm.jpg", 72),
    }

    # 13. Rich Mediterranean / alpine boxwood foliage (128x128)
    n = 128
    fm = tile_fbm(n, 10, 3, 881)
    fg = np.random.default_rng(883).random((n, n), dtype=np.float32)
    hf = np.clip(fm * 0.65 + fg * 0.35, 0, 1)
    out["foliage"] = {
        "alb": save_jpg(np.stack([0.16 + 0.18 * hf, 0.30 + 0.24 * hf, 0.12 + 0.12 * hf], axis=-1) * 255.0, tex_dir / "foliage_alb.jpg", 84),
        "nrm": save_jpg(height_to_normal(hf, 2.6), tex_dir / "foliage_nrm.jpg", 78),
        "orm": save_orm(0.56 + 0.44 * hf, 0.78 - 0.14 * hf, np.zeros((n, n), np.float32), tex_dir / "foliage_orm.jpg", 72),
    }

    # 14. Warm frosted lantern glass emissive (128x128)
    n = 128
    ux = np.linspace(-1, 1, n)[None, :]
    vy = np.linspace(-1, 1, n)[:, None]
    glow = np.clip(1.0 - 0.55 * (ux * ux + vy * vy), 0.35, 1.0)
    out["lantern_glow"] = {
        "alb": save_jpg(np.stack([0.96 * glow, 0.84 * glow, 0.56 * glow], axis=-1) * 255.0, tex_dir / "lantern_glow.jpg", 84),
    }

    # 15. Painted heritage wayfinding blades atlas (512x256 PNG, crisp text)
    img = Image.new("RGB", (512, 256), (26, 48, 38))
    dr = ImageDraw.Draw(img)
    labels = [
        ("VALÈRE  ›", (236, 224, 186), (176, 146, 80)),
        ("TOURBILLON  ›", (236, 224, 186), (176, 146, 80)),
        ("RUE DES CHÂTEAUX", (236, 224, 186), (176, 146, 80)),
        ("PL. DE LA PLANTA", (236, 224, 186), (176, 146, 80)),
    ]
    f_sign = load_font(34, bold=True)
    for i, (txt, fg_col, bdr) in enumerate(labels):
        y0 = i * 64
        dr.rectangle([0, y0, 511, y0 + 63], fill=(24, 52, 40), outline=bdr, width=4)
        dr.rectangle([8, y0 + 8, 503, y0 + 55], outline=(136, 114, 62), width=2)
        dr.text((28, y0 + 13), txt, fill=fg_col, font=f_sign)
    sign_path = tex_dir / "wayfinding_blades.png"
    img.save(sign_path, format="PNG", optimize=True)
    out["wayfinding_sign"] = {"alb": sign_path}

    # 16. Sion heraldic crest plaque (128x128 PNG: white left, red right, two gold stars)
    cs = Image.new("RGB", (128, 128), (186, 30, 32))
    cdr = ImageDraw.Draw(cs)
    cdr.rectangle([0, 0, 63, 127], fill=(242, 238, 226))
    def draw_star(cx, cy, r_out, r_in, fill):
        pts = []
        for k in range(10):
            a = -math.pi * 0.5 + k * math.pi / 5.0
            r = r_out if k % 2 == 0 else r_in
            pts.append((cx + math.cos(a) * r, cy + math.sin(a) * r))
        cdr.polygon(pts, fill=fill)
    draw_star(32, 64, 18, 7, (198, 154, 48))
    draw_star(96, 64, 18, 7, (238, 210, 96))
    cdr.rectangle([0, 0, 127, 127], outline=(196, 158, 72), width=6)
    crest_path = tex_dir / "sion_crest.png"
    cs.save(crest_path, format="PNG", optimize=True)
    out["sion_crest"] = {"alb": crest_path}

    return out


# ---------------------------------------------------------------------------
# GLB Binary Validation Helper
# ---------------------------------------------------------------------------

def validate_glb(glb_path: Path) -> dict:
    data = glb_path.read_bytes()
    magic, version, total_len = struct.unpack_from("<III", data, 0)
    if magic != GLB_MAGIC or version != GLB_VERSION:
        raise ValueError(f"Bad GLB header in {glb_path}")
    off = 12
    gltf_json = None
    while off < total_len:
        c_len, c_type = struct.unpack_from("<II", data, off)
        off += 8
        c_bytes = data[off : off + c_len]
        off += c_len
        if c_type == CHUNK_JSON:
            gltf_json = json.loads(c_bytes.decode("utf-8").rstrip(" \t\r\n\x00"))
    assert gltf_json is not None
    ext_used = gltf_json.get("extensionsUsed", [])
    forbidden = {"KHR_draco_mesh_compression", "EXT_meshopt_compression", "KHR_texture_basisu"}
    bad_ext = forbidden.intersection(ext_used)
    if bad_ext:
        raise ValueError(f"Forbidden GLB extensions in {glb_path}: {bad_ext}")
    mats = gltf_json.get("materials", [])
    imgs = gltf_json.get("images", [])
    mime_types = [im.get("mimeType", "?") for im in imgs]
    for im in imgs:
        if im.get("mimeType") not in ("image/jpeg", "image/png"):
            raise ValueError(f"Unsupported image mimeType {im.get('mimeType')} in {glb_path}")
        if "bufferView" not in im:
            raise ValueError(f"Non-embedded image in {glb_path}")
    return {
        "bytes": glb_path.stat().st_size,
        "materials": len(mats),
        "images": len(imgs),
        "mimeTypes": sorted(set(mime_types)),
        "extensionsUsed": ext_used,
    }


# ---------------------------------------------------------------------------
# Blender 5.3.1 Geometry Builders (8 Hero Old Town Props)
# ---------------------------------------------------------------------------

def build_all_props_in_blender(out_dir: Path, sheet_dir: Path | None) -> list[dict]:
    import bmesh
    import bpy
    from mathutils import Matrix, Vector

    out_dir.mkdir(parents=True, exist_ok=True)
    tex_root = Path(tempfile.gettempdir()) / "sion_oldtown_craft_tex"
    tex_sets = generate_pbr_textures(tex_root)

    def g2b(p: Sequence[float]) -> Vector:
        # glTF Y-up (+X right, +Y up, +Z front) -> Blender Z-up
        return Vector((float(p[0]), -float(p[2]), float(p[1])))

    def clear_scene():
        bpy.ops.wm.read_factory_settings(use_empty=True)

    def load_img(path: Path, colorspace: str) -> bpy.types.Image:
        img = bpy.data.images.load(str(path), check_existing=True)
        img.colorspace_settings.name = colorspace
        try:
            img.pack()
        except Exception:
            pass
        return img

    def make_textured_mat(
        name: str,
        tex_key: str | None = None,
        tint: tuple[float, float, float, float] = (1.0, 1.0, 1.0, 1.0),
        metallic: float = 0.0,
        roughness: float = 0.75,
        emit_color: tuple[float, float, float] | None = None,
        emit_strength: float = 0.0,
        double_sided: bool = False,
        alpha: float = 1.0,
        normal_strength: float = 1.0,
        uv_scale: float = 1.0,
    ) -> bpy.types.Material:
        mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        mat.use_backface_culling = not double_sided
        nt = mat.node_tree
        nt.nodes.clear()
        out_n = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        nt.links.new(bsdf.outputs["BSDF"], out_n.inputs["Surface"])

        ts = tex_sets.get(tex_key) if tex_key else None
        if ts and "alb" in ts:
            t_alb = nt.nodes.new("ShaderNodeTexImage")
            t_alb.image = load_img(ts["alb"], "sRGB")
            if tint != (1.0, 1.0, 1.0, 1.0):
                mix = nt.nodes.new("ShaderNodeMix")
                mix.data_type = "RGBA"
                mix.blend_type = "MULTIPLY"
                mix.inputs["Factor"].default_value = 1.0
                mix.inputs[7].default_value = tint
                nt.links.new(t_alb.outputs["Color"], mix.inputs[6])
                nt.links.new(mix.outputs[2], bsdf.inputs["Base Color"])
            else:
                nt.links.new(t_alb.outputs["Color"], bsdf.inputs["Base Color"])
        else:
            bsdf.inputs["Base Color"].default_value = tint

        if ts and "orm" in ts:
            t_orm = nt.nodes.new("ShaderNodeTexImage")
            t_orm.image = load_img(ts["orm"], "Non-Color")
            sep = nt.nodes.new("ShaderNodeSeparateColor")
            nt.links.new(t_orm.outputs["Color"], sep.inputs["Color"])
            nt.links.new(sep.outputs["Green"], bsdf.inputs["Roughness"])
            nt.links.new(sep.outputs["Blue"], bsdf.inputs["Metallic"])
        else:
            bsdf.inputs["Metallic"].default_value = metallic
            bsdf.inputs["Roughness"].default_value = roughness

        if ts and "nrm" in ts:
            t_nrm = nt.nodes.new("ShaderNodeTexImage")
            t_nrm.image = load_img(ts["nrm"], "Non-Color")
            nmap = nt.nodes.new("ShaderNodeNormalMap")
            nmap.inputs["Strength"].default_value = normal_strength
            nt.links.new(t_nrm.outputs["Color"], nmap.inputs["Color"])
            nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])

        if emit_color is not None and emit_strength > 0.0:
            bsdf.inputs["Emission Color"].default_value = (*emit_color, 1.0)
            bsdf.inputs["Emission Strength"].default_value = emit_strength
            if ts and "alb" in ts:
                t_em = nt.nodes.new("ShaderNodeTexImage")
                t_em.image = load_img(ts["alb"], "sRGB")
                nt.links.new(t_em.outputs["Color"], bsdf.inputs["Emission Color"])

        if alpha < 0.999:
            bsdf.inputs["Alpha"].default_value = alpha
        return mat

    # --- Compact BMesh geometry primitives (all in glTF Y-up coords, auto-UV!) ---

    def make_obj(name: str, bm: bmesh.types.BMesh, mat: bpy.types.Material, smooth: bool = False, uv_scale: float = 1.0) -> bpy.types.Object:
        bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
        uv_layer = bm.loops.layers.uv.verify()
        # Box-projected metric UVs (preserve existing custom UVs if tagged)
        if not bm.get("custom_uv", False) if hasattr(bm, "get") else True:
            for f in bm.faces:
                n = f.normal
                ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
                for loop in f.loops:
                    co = loop.vert.co
                    if az >= ax and az >= ay:
                        u, v = co.x, co.y
                    elif ax >= ay:
                        u, v = co.y, co.z
                    else:
                        u, v = co.x, co.z
                    loop[uv_layer].uv = (u * uv_scale, v * uv_scale)
        for f in bm.faces:
            f.smooth = smooth
        mesh = bpy.data.meshes.new(name)
        bm.to_mesh(mesh)
        bm.free()
        mesh.materials.append(mat)
        obj = bpy.data.objects.new(name, mesh)
        bpy.context.scene.collection.objects.link(obj)
        return obj

    def add_box(bm: bmesh.types.BMesh, cx: float, cy: float, cz: float, sx: float, sy: float, sz: float, bevel: float = 0.0):
        # glTF center & sizes -> Blender
        mat = Matrix.Translation(g2b((cx, cy, cz))) @ Matrix.Diagonal((sx, sz, sy, 1.0))
        res = bmesh.ops.create_cube(bm, size=1.0, matrix=mat)
        verts = res["verts"]
        if bevel > 0.0:
            edges = list({e for v in verts for e in v.link_edges})
            bmesh.ops.bevel(bm, geom=edges, offset=bevel, segments=2, affect="EDGES", clamp_overlap=True)
        return verts

    def add_lathe(bm: bmesh.types.BMesh, profile: Sequence[tuple[float, float]], segs: int = 16, cx: float = 0.0, cz: float = 0.0, phase: float = 0.0, cap_bottom: bool = True, cap_top: bool = True):
        # profile: list of (radius, y_gltf)
        rings = []
        for r, yg in profile:
            ring = []
            for i in range(segs):
                a = phase + (2.0 * math.pi * i) / segs
                ring.append(bm.verts.new(g2b((cx + r * math.cos(a), yg, cz + r * math.sin(a)))))
            rings.append(ring)
        for k in range(len(rings) - 1):
            r0, r1 = rings[k], rings[k + 1]
            for i in range(segs):
                j = (i + 1) % segs
                bm.faces.new((r0[i], r0[j], r1[j], r1[i]))
        if cap_bottom and profile[0][0] > 1e-5:
            bm.faces.new(list(reversed(rings[0])))
        if cap_top and profile[-1][0] > 1e-5:
            bm.faces.new(rings[-1])

    def add_tube_between(bm: bmesh.types.BMesh, p0: Sequence[float], p1: Sequence[float], r0: float, r1: float | None = None, segs: int = 10, cap: bool = True):
        if r1 is None:
            r1 = r0
        a, b = g2b(p0), g2b(p1)
        d = b - a
        ln = d.length
        if ln < 1e-5:
            return
        quat = d.normalized().to_track_quat("Z", "Y")
        mat = Matrix.Translation((a + b) * 0.5) @ quat.to_matrix().to_4x4()
        bmesh.ops.create_cone(bm, cap_ends=cap, cap_tris=False, segments=segs, radius1=r0, radius2=r1, depth=ln, matrix=mat)

    def add_sweep(bm: bmesh.types.BMesh, pts: Sequence[tuple[float, float, float]], r: float, segs: int = 8, closed_loop: bool = False):
        bpts = [g2b(p) for p in pts]
        n = len(bpts)
        rings = []
        up_ref = Vector((0, 0, 1))
        for i in range(n):
            if closed_loop:
                t = (bpts[(i + 1) % n] - bpts[(i - 1) % n]).normalized()
            elif i == 0:
                t = (bpts[1] - bpts[0]).normalized()
            elif i == n - 1:
                t = (bpts[-1] - bpts[-2]).normalized()
            else:
                t = (bpts[i + 1] - bpts[i - 1]).normalized()
            ref = up_ref if abs(t.dot(up_ref)) < 0.92 else Vector((1, 0, 0))
            u = t.cross(ref).normalized()
            v = t.cross(u).normalized()
            ring = []
            for s in range(segs):
                a = 2.0 * math.pi * s / segs
                ring.append(bm.verts.new(bpts[i] + u * (math.cos(a) * r) + v * (math.sin(a) * r)))
            rings.append(ring)
        cnt = n if closed_loop else n - 1
        for k in range(cnt):
            r0, r1 = rings[k], rings[(k + 1) % n]
            for s in range(segs):
                s2 = (s + 1) % segs
                bm.faces.new((r0[s], r0[s2], r1[s2], r1[s]))
        if not closed_loop:
            bm.faces.new(list(reversed(rings[0])))
            bm.faces.new(rings[-1])

    def add_uv_box_obj(name: str, cx: float, cy: float, cz: float, sx: float, sy: float, sz: float, mat: bpy.types.Material, uv_rect: tuple[float, float, float, float] = (0, 0, 1, 1), yaw_rad: float = 0.0) -> bpy.types.Object:
        bm = bmesh.new()
        mat_x = Matrix.Translation(g2b((cx, cy, cz))) @ Matrix.Rotation(yaw_rad, 4, "Z") @ Matrix.Diagonal((sx, sz, sy, 1.0))
        bmesh.ops.create_cube(bm, size=1.0, matrix=mat_x)
        bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
        uv_layer = bm.loops.layers.uv.verify()
        u0, v0, u1, v1 = uv_rect
        mat_inv = mat_x.inverted()
        rot_inv = Matrix.Rotation(-yaw_rad, 3, "Z")
        for f in bm.faces:
            local_n = (rot_inv @ f.normal).normalized()
            # Front (-Y in Blender == +Z in glTF) & Back (+Y in Blender == -Z in glTF)
            if abs(local_n.y) > 0.7:
                for l in f.loops:
                    lp = mat_inv @ l.vert.co
                    # Looking directly at each face from outside: left -> right must go tu: 0 -> 1
                    tu = (lp.x + 0.5) if local_n.y < 0.0 else (0.5 - lp.x)
                    tv = lp.z + 0.5
                    l[uv_layer].uv = (u0 + tu * (u1 - u0), v0 + tv * (v1 - v0))
            else:
                for l in f.loops:
                    l[uv_layer].uv = (u0 + 0.01, v0 + 0.01)
        mesh = bpy.data.meshes.new(name)
        bm.to_mesh(mesh)
        bm.free()
        mesh.materials.append(mat)
        obj = bpy.data.objects.new(name, mesh)
        bpy.context.scene.collection.objects.link(obj)
        return obj

    def add_organic_tuft(bm: bmesh.types.BMesh, cx: float, cy: float, cz: float, rx: float, ry: float, rz: float, seed: int = 1, subdiv: int = 2):
        res = bmesh.ops.create_icosphere(
            bm, subdivisions=subdiv, radius=1.0,
            matrix=Matrix.Identity(4),
        )
        verts = res["verts"]
        for v in verts:
            p = v.co
            # Multi-frequency deterministic angular ruffle so foliage never reads like smooth spheres
            w = (
                0.18 * math.sin(p.x * 5.2 + seed * 1.7) * math.cos(p.y * 4.8 - seed * 0.9)
                + 0.14 * math.sin(p.z * 6.1 + p.x * 3.7 + seed * 2.3)
                + 0.10 * math.cos(p.y * 7.3 + p.z * 5.1 - seed * 1.1)
            )
            s = 1.0 + w
            v.co = g2b((cx + p.x * rx * s, cy + p.z * ry * s, cz - p.y * rz * s))

    def export_glb(asset_name: str) -> tuple[Path, dict]:
        bpy.ops.object.select_all(action="SELECT")
        total_tris = 0
        min_v = [1e9, 1e9, 1e9]
        max_v = [-1e9, -1e9, -1e9]
        for o in bpy.context.scene.objects:
            if o.type == "MESH":
                o.data.calc_loop_triangles()
                total_tris += len(o.data.loop_triangles)
                for corner in o.bound_box:
                    w = o.matrix_world @ Vector(corner)
                    # convert back to glTF Y-up for stats
                    gx, gy, gz = w.x, w.z, -w.y
                    min_v = [min(min_v[0], gx), min(min_v[1], gy), min(min_v[2], gz)]
                    max_v = [max(max_v[0], gx), max(max_v[1], gy), max(max_v[2], gz)]
        glb_path = out_dir / f"{asset_name}.glb"
        bpy.ops.export_scene.gltf(
            filepath=str(glb_path),
            export_format="GLB",
            export_yup=True,
            export_apply=True,
            export_texcoords=True,
            export_normals=True,
            export_materials="EXPORT",
            export_image_format="AUTO",
        )
        info = validate_glb(glb_path)
        info["name"] = asset_name
        info["triangles"] = total_tris
        info["gltfMin"] = [round(v, 3) for v in min_v]
        info["gltfMax"] = [round(v, 3) for v in max_v]
        info["gltfExtent"] = [round(max_v[i] - min_v[i], 3) for i in range(3)]
        return glb_path, info

    # -----------------------------------------------------------------------
    # 1. Historic Valaisan Carved Stone Street Fountain
    # -----------------------------------------------------------------------
    def build_valais_fountain():
        clear_scene()
        m_stone = make_textured_mat("valais_limestone", "limestone", uv_scale=0.65, normal_strength=1.15)
        m_plinth = make_textured_mat("valais_plinth", "plinth_stone", uv_scale=0.8)
        m_iron = make_textured_mat("wrought_iron", "wrought_iron", uv_scale=1.5)
        m_bronze = make_textured_mat("oxidized_bronze", "bronze_patina", uv_scale=1.4)
        m_water = make_textured_mat("alpine_water", "water", uv_scale=0.55)
        m_brass = make_textured_mat("antique_brass", "brass", uv_scale=2.0)

        # Stepped plinth + anchor skirt
        bm_p = bmesh.new()
        add_box(bm_p, 0.0, 0.03, 0.0, 3.05, 0.22, 2.25, bevel=0.025)
        make_obj("fountain_plinth", bm_p, m_plinth, uv_scale=0.7)

        # Carved rectangular limestone trough (4 thick walls + floor + corner bolsters + side bucket rest)
        bm_s = bmesh.new()
        # Basin floor
        add_box(bm_s, 0.0, 0.20, 0.0, 2.50, 0.14, 1.70, bevel=0.015)
        # Front / back walls
        for s in (-1, 1):
            add_box(bm_s, 0.0, 0.56, s * 0.77, 2.50, 0.68, 0.16, bevel=0.02)
            # Molded top coping lip
            add_box(bm_s, 0.0, 0.93, s * 0.78, 2.60, 0.08, 0.22, bevel=0.018)
            # Relief panel frame
            add_box(bm_s, 0.0, 0.55, s * 0.865, 1.80, 0.36, 0.03, bevel=0.008)
        # Left / right walls
        for s in (-1, 1):
            add_box(bm_s, s * 1.17, 0.56, 0.0, 0.16, 0.68, 1.40, bevel=0.02)
            add_box(bm_s, s * 1.18, 0.93, 0.0, 0.22, 0.08, 1.76, bevel=0.018)
            # Side relief boss
            add_box(bm_s, s * 1.265, 0.55, 0.0, 0.03, 0.36, 0.98, bevel=0.008)
        # Corner pilasters
        for sx in (-1, 1):
            for sz in (-1, 1):
                add_box(bm_s, sx * 1.18, 0.55, sz * 0.78, 0.24, 0.74, 0.24, bevel=0.02)

        # Carved bucket rest slab (repose-seau) on front edge
        add_box(bm_s, 0.0, 0.24, 1.00, 0.95, 0.18, 0.28, bevel=0.02)
        # Central sculpted column on rear interior side
        add_box(bm_s, 0.0, 0.56, -0.44, 0.56, 0.88, 0.56, bevel=0.025)
        add_box(bm_s, 0.0, 1.06, -0.44, 0.64, 0.12, 0.64, bevel=0.02)
        add_lathe(bm_s, [
            (0.26, 1.10), (0.24, 1.22), (0.19, 1.30), (0.20, 1.40),
            (0.165, 2.25), (0.19, 2.34), (0.27, 2.46), (0.29, 2.54), (0.21, 2.60)
        ], segs=12, cz=-0.44)
        add_box(bm_s, 0.0, 2.56, -0.44, 0.58, 0.10, 0.58, bevel=0.02)
        make_obj("fountain_stone", bm_s, m_stone, uv_scale=0.65)

        # Iron corner tension bands & pot-rest grate over water
        bm_i = bmesh.new()
        for ry in (0.42, 0.72):
            add_box(bm_i, 0.0, ry, 0.86, 2.58, 0.035, 0.02)
            add_box(bm_i, 0.0, ry, -0.86, 2.58, 0.035, 0.02)
            add_box(bm_i, 1.27, ry, 0.0, 0.02, 0.035, 1.72)
            add_box(bm_i, -1.27, ry, 0.0, 0.02, 0.035, 1.72)
        # Iron bucket-rest rails spanning inside trough
        for rx in (-0.34, 0.0, 0.34):
            add_tube_between(bm_i, (rx, 0.82, -0.18), (rx, 0.82, 0.68), 0.016, segs=8)
        for rz in (0.05, 0.38):
            add_tube_between(bm_i, (-0.42, 0.82, rz), (0.42, 0.82, rz), 0.016, segs=8)
        # Anchor studs on column
        add_tube_between(bm_i, (0.0, 2.86, -0.44), (0.0, 3.04, -0.44), 0.016, 0.008, segs=8)
        make_obj("fountain_iron", bm_i, m_iron, uv_scale=1.6)

        # Oxidized bronze domed cap, collar & twin curved spouts
        bm_b = bmesh.new()
        add_lathe(bm_b, [
            (0.24, 2.61), (0.21, 2.69), (0.14, 2.78), (0.07, 2.85), (0.09, 2.90), (0.04, 2.97), (0.0, 3.01)
        ], segs=16, cz=-0.44)
        # Rosette plate on front face of column
        add_lathe(bm_b, [(0.11, -0.26), (0.12, -0.24), (0.09, -0.21)], segs=12, cz=0.0)
        # Rotate rosette? Simpler: place horizontal bronze disc directly
        bm_b.free()
        bm_b = bmesh.new()
        add_lathe(bm_b, [
            (0.24, 2.61), (0.21, 2.69), (0.14, 2.78), (0.07, 2.85), (0.09, 2.90), (0.04, 2.97), (0.0, 3.01)
        ], segs=16, cz=-0.44)
        # Two curved bronze spouts projecting forward over the basin
        for sx in (-0.11, 0.11):
            add_tube_between(bm_b, (sx, 1.48, -0.28), (sx, 1.48, -0.22), 0.055, 0.042, segs=10)
            pts = [
                (sx, 1.48, -0.25),
                (sx, 1.46, -0.10),
                (sx, 1.40, 0.04),
                (sx, 1.31, 0.14),
                (sx, 1.21, 0.18),
            ]
            add_sweep(bm_b, pts, 0.022, segs=10)
        make_obj("fountain_bronze", bm_b, m_bronze, smooth=True, uv_scale=1.5)

        # Brass nozzles & drain finial
        bm_br = bmesh.new()
        for sx in (-0.11, 0.11):
            add_tube_between(bm_br, (sx, 1.22, 0.18), (sx, 1.15, 0.19), 0.026, 0.018, segs=10)
        add_lathe(bm_br, [(0.05, 3.00), (0.065, 3.05), (0.03, 3.12), (0.0, 3.15)], segs=12, cz=-0.44)
        make_obj("fountain_brass", bm_br, m_brass, smooth=True)

        # Water surface disc inside trough
        bm_w = bmesh.new()
        add_box(bm_w, 0.0, 0.78, 0.0, 2.18, 0.04, 1.38)
        make_obj("fountain_water", bm_w, m_water, uv_scale=0.6)

        return export_glb("oldtown_valais_fountain")

    # -----------------------------------------------------------------------
    # 2. Historic Wrought-Iron Old Town Post Lantern
    # -----------------------------------------------------------------------
    def build_wrought_iron_lantern():
        clear_scene()
        m_iron = make_textured_mat("wrought_iron", "wrought_iron", uv_scale=2.0)
        m_bronze = make_textured_mat("verdigris_cupola", "bronze_patina", uv_scale=2.0)
        m_brass = make_textured_mat("antique_brass", "brass", uv_scale=2.0)
        m_glow = make_textured_mat("lantern_amber_glow", "lantern_glow", emit_color=(1.0, 0.80, 0.44), emit_strength=1.4, roughness=0.25)

        bm_i = bmesh.new()
        # Stepped cast-iron octagonal base with anchor skirt
        add_lathe(bm_i, [
            (0.24, -0.06), (0.24, 0.06), (0.20, 0.12), (0.19, 0.34),
            (0.145, 0.44), (0.145, 0.78), (0.115, 0.88), (0.13, 0.94),
            (0.088, 1.00), (0.070, 2.05), (0.086, 2.11), (0.062, 2.18),
            (0.052, 2.98), (0.092, 3.04), (0.115, 3.12), (0.075, 3.18),
        ], segs=8)
        # Decorative wrought-iron ladder rest crossbar
        add_tube_between(bm_i, (-0.34, 2.94, 0.0), (0.34, 2.94, 0.0), 0.015, segs=8)
        for sx in (-1, 1):
            add_lathe(bm_i, [(0.026, 2.91), (0.032, 2.94), (0.020, 2.97)], segs=8, cx=sx * 0.35)
            # Scroll curl beneath crossbar
            pts = [
                (sx * 0.06, 2.74, 0.0),
                (sx * 0.14, 2.78, 0.0),
                (sx * 0.21, 2.86, 0.0),
                (sx * 0.20, 2.93, 0.0),
            ]
            add_sweep(bm_i, pts, 0.011, segs=6)
        # Hexagonal tapered lantern cage bottom ring, top ring, 6 corner ribs
        for i in range(6):
            a0 = i * math.pi / 3.0
            a1 = (i + 1) * math.pi / 3.0
            pb0 = (0.16 * math.cos(a0), 3.18, 0.16 * math.sin(a0))
            pb1 = (0.16 * math.cos(a1), 3.18, 0.16 * math.sin(a1))
            pt0 = (0.25 * math.cos(a0), 3.68, 0.25 * math.sin(a0))
            pt1 = (0.25 * math.cos(a1), 3.68, 0.25 * math.sin(a1))
            add_tube_between(bm_i, pb0, pt0, 0.012, segs=6)
            add_tube_between(bm_i, pb0, pb1, 0.014, segs=6)
            add_tube_between(bm_i, pt0, pt1, 0.016, segs=6)
        # Lower collar under lantern
        add_lathe(bm_i, [(0.08, 3.12), (0.175, 3.18), (0.165, 3.21)], segs=6)
        make_obj("lantern_iron", bm_i, m_iron, smooth=False)

        # Oxidized bronze/verdigris cupola hood
        bm_b = bmesh.new()
        add_lathe(bm_b, [
            (0.32, 3.67), (0.29, 3.71), (0.21, 3.79), (0.11, 3.88),
            (0.06, 3.92), (0.095, 3.96), (0.035, 4.02), (0.0, 4.06),
        ], segs=6)
        make_obj("lantern_cupola", bm_b, m_bronze, smooth=False)

        # Brass finial spire & collar bands
        bm_br = bmesh.new()
        add_lathe(bm_br, [(0.032, 4.04), (0.042, 4.09), (0.020, 4.18), (0.0, 4.24)], segs=10)
        add_lathe(bm_br, [(0.098, 2.09), (0.098, 2.13)], segs=10)
        make_obj("lantern_brass", bm_br, m_brass, smooth=True)

        # Warm amber frosted lantern diffuser core
        bm_g = bmesh.new()
        add_lathe(bm_g, [(0.125, 3.21), (0.20, 3.65)], segs=6)
        make_obj("lantern_diffuser", bm_g, m_glow, smooth=False)

        return export_glb("oldtown_wrought_iron_lantern")

    # -----------------------------------------------------------------------
    # 3. Valaisan Cafe Terrace Set (Umbrella + 2 Tables + 4 Chairs + Planter)
    # -----------------------------------------------------------------------
    def build_cafe_terrace_set():
        clear_scene()
        m_stone = make_textured_mat("stone_base", "plinth_stone", uv_scale=1.0)
        m_iron = make_textured_mat("wrought_iron", "wrought_iron", uv_scale=2.0)
        m_timber = make_textured_mat("larch_timber", "timber_larch", uv_scale=1.0)
        m_canvas = make_textured_mat("striped_canvas", "canvas_striped", uv_scale=0.55, double_sided=True)
        m_marble = make_textured_mat("bistro_marble", "marble", uv_scale=1.2)
        m_brass = make_textured_mat("antique_brass", "brass", uv_scale=2.0)
        m_soil = make_textured_mat("soil", "soil", uv_scale=1.4)
        m_foliage = make_textured_mat("boxwood", "foliage", uv_scale=1.6)
        m_porcelain = make_textured_mat("porcelain", tint=(0.94, 0.91, 0.86, 1.0), roughness=0.22)

        # Umbrella stone base + table legs + chair frames + planter corner brackets
        bm_s = bmesh.new()
        add_box(bm_s, 0.0, 0.025, 0.0, 0.56, 0.13, 0.56, bevel=0.02)
        make_obj("cafe_stone_base", bm_s, m_stone)

        bm_i = bmesh.new()
        # Umbrella collar
        add_lathe(bm_i, [(0.06, 0.09), (0.045, 0.24)], segs=10)
        # 2 Bistro table cast-iron tripod bases + central columns
        table_locs = [(-0.92, 0.12), (0.92, 0.12)]
        for tx, tz in table_locs:
            add_lathe(bm_i, [(0.07, 0.0), (0.045, 0.18), (0.032, 0.71)], segs=10, cx=tx, cz=tz)
            for k in range(3):
                a = k * (2.0 * math.pi / 3.0) + 0.3
                add_tube_between(bm_i, (tx, 0.14, tz), (tx + 0.27 * math.cos(a), 0.02, tz + 0.27 * math.sin(a)), 0.020, 0.015, segs=6)
        # 4 Bistro chair frames (2 per table)
        chair_defs = [
            (-1.42, 0.12, 0.15), (-0.42, 0.12, math.pi - 0.18),
            (0.42, 0.12, 0.22), (1.42, 0.12, math.pi - 0.12),
        ]
        for cx, cz, yaw in chair_defs:
            ca, sa = math.cos(yaw), math.sin(yaw)
            def lp(lx, ly, lz):
                return (cx + lx * ca + lz * sa, ly, cz - lx * sa + lz * ca)
            # 4 legs
            for lx, lz in [(-0.18, -0.17), (0.18, -0.17), (-0.18, 0.17), (0.18, 0.17)]:
                add_tube_between(bm_i, lp(lx, -0.02, lz), lp(lx * 0.92, 0.44, lz * 0.92), 0.012, segs=6)
            # Back uprights
            for lx in (-0.16, 0.16):
                add_tube_between(bm_i, lp(lx, 0.44, -0.16), lp(lx, 0.84, -0.21), 0.012, segs=6)
            # Seat rim
            add_box(bm_i, cx, 0.44, cz, 0.38, 0.022, 0.36, bevel=0.005)
        # Planter iron corner straps
        for sx in (-1.38, 0.0, 1.38):
            add_box(bm_i, sx, 0.22, -0.92, 0.04, 0.44, 0.38)
        make_obj("cafe_iron", bm_i, m_iron)

        # Timber: umbrella pole + ribs + chair slats + planter barrier box
        bm_t = bmesh.new()
        add_tube_between(bm_t, (0.0, 0.16, 0.0), (0.0, 2.52, 0.0), 0.028, 0.026, segs=10)
        for k in range(8):
            a = k * math.pi / 4.0
            add_tube_between(bm_t, (0.0, 2.48, 0.0), (1.42 * math.cos(a), 2.02, 1.42 * math.sin(a)), 0.014, 0.011, segs=6)
            add_tube_between(bm_t, (0.0, 1.98, 0.0), (0.70 * math.cos(a), 2.25, 0.70 * math.sin(a)), 0.010, segs=6)
        # Chair seat & backrest wooden slats (properly rotated to match chair yaw!)
        def add_rot_box(bm_dst, cx, cy, cz, sx, sy, sz, yaw_r):
            bm_tmp = bmesh.new()
            add_box(bm_tmp, 0.0, 0.0, 0.0, sx, sy, sz, bevel=0.004)
            xf = Matrix.Translation(g2b((cx, cy, cz))) @ Matrix.Rotation(yaw_r, 4, "Z")
            bmesh.ops.transform(bm_tmp, matrix=xf, verts=bm_tmp.verts)
            vmap = [bm_dst.verts.new(v.co) for v in bm_tmp.verts]
            for f in bm_tmp.faces:
                bm_dst.faces.new([vmap[v.index] for v in f.verts])
            bm_tmp.free()

        for cx, cz, yaw in chair_defs:
            ca, sa = math.cos(yaw), math.sin(yaw)
            for off_z in (-0.10, 0.0, 0.10):
                add_rot_box(bm_t, cx + off_z * sa, 0.46, cz + off_z * ca, 0.36, 0.022, 0.075, yaw)
            for by in (0.64, 0.78):
                add_rot_box(bm_t, cx - 0.19 * sa, by, cz - 0.19 * ca, 0.34, 0.085, 0.022, yaw)
        # Low timber planter barrier box along back edge
        add_box(bm_t, 0.0, 0.21, -0.92, 2.84, 0.46, 0.36, bevel=0.012)
        make_obj("cafe_timber", bm_t, m_timber, uv_scale=0.8)

        # Marble table tops + brass rim ring
        bm_m = bmesh.new()
        bm_br = bmesh.new()
        for tx, tz in table_locs:
            add_lathe(bm_m, [(0.36, 0.71), (0.37, 0.73), (0.36, 0.745)], segs=18, cx=tx, cz=tz)
            add_lathe(bm_br, [(0.376, 0.715), (0.376, 0.742)], segs=18, cx=tx, cz=tz, cap_bottom=False, cap_top=False)
        # Umbrella brass finial
        add_lathe(bm_br, [(0.045, 2.52), (0.055, 2.58), (0.02, 2.66), (0.0, 2.70)], segs=10)
        make_obj("cafe_marble_tops", bm_m, m_marble, smooth=True)
        make_obj("cafe_brass", bm_br, m_brass, smooth=True)

        # Porcelain espresso cups & saucers on tables
        bm_c = bmesh.new()
        for tx, tz, ox, oz in [(-0.92, 0.12, -0.11, 0.08), (-0.92, 0.12, 0.10, -0.09), (0.92, 0.12, 0.08, 0.10)]:
            add_lathe(bm_c, [(0.055, 0.745), (0.062, 0.758)], segs=10, cx=tx + ox, cz=tz + oz)
            add_lathe(bm_c, [(0.026, 0.755), (0.032, 0.805)], segs=10, cx=tx + ox, cz=tz + oz)
        make_obj("cafe_cups", bm_c, m_porcelain, smooth=True)

        # Octagonal striped canvas umbrella canopy + scalloped hanging valance
        bm_cv = bmesh.new()
        uv_l = bm_cv.loops.layers.uv.verify()
        apex = bm_cv.verts.new(g2b((0.0, 2.54, 0.0)))
        eaves = []
        valance = []
        for k in range(8):
            a = k * math.pi / 4.0
            eaves.append(bm_cv.verts.new(g2b((1.48 * math.cos(a), 2.04, 1.48 * math.sin(a)))))
            valance.append(bm_cv.verts.new(g2b((1.49 * math.cos(a), 1.84, 1.49 * math.sin(a)))))
        for k in range(8):
            k2 = (k + 1) % 8
            f1 = bm_cv.faces.new((apex, eaves[k2], eaves[k]))
            f2 = bm_cv.faces.new((eaves[k], eaves[k2], valance[k2], valance[k]))
            for loop, uv in zip(f1.loops, [(0.5, 1.0), (1.0, 0.25), (0.0, 0.25)]):
                loop[uv_l].uv = uv
            for loop, uv in zip(f2.loops, [(0.0, 0.25), (1.0, 0.25), (1.0, 0.0), (0.0, 0.0)]):
                loop[uv_l].uv = uv
        bmesh.ops.recalc_face_normals(bm_cv, faces=bm_cv.faces)
        mesh_cv = bpy.data.meshes.new("cafe_umbrella_canvas")
        bm_cv.to_mesh(mesh_cv)
        bm_cv.free()
        mesh_cv.materials.append(m_canvas)
        obj_cv = bpy.data.objects.new("cafe_umbrella_canvas", mesh_cv)
        bpy.context.scene.collection.objects.link(obj_cv)

        # Soil bed + organically sculpted boxwood hedge tufts in planter barrier
        bm_so = bmesh.new()
        add_box(bm_so, 0.0, 0.43, -0.92, 2.70, 0.05, 0.26)
        make_obj("cafe_planter_soil", bm_so, m_soil)
        bm_f = bmesh.new()
        tufts = [
            (-1.14, 0.56, -0.90, 0.16, 0.15, 0.14, 1),
            (-0.92, 0.62, -0.94, 0.18, 0.17, 0.15, 2),
            (-0.68, 0.54, -0.89, 0.16, 0.14, 0.14, 3),
            (-0.46, 0.61, -0.93, 0.18, 0.18, 0.15, 4),
            (-0.22, 0.55, -0.90, 0.17, 0.14, 0.14, 5),
            (0.02, 0.64, -0.93, 0.20, 0.19, 0.16, 6),
            (0.28, 0.56, -0.90, 0.17, 0.15, 0.14, 7),
            (0.52, 0.62, -0.94, 0.18, 0.17, 0.15, 8),
            (0.78, 0.55, -0.89, 0.17, 0.15, 0.14, 9),
            (1.04, 0.63, -0.93, 0.19, 0.18, 0.15, 10),
            (1.20, 0.54, -0.90, 0.14, 0.14, 0.13, 11),
        ]
        for px, py, pz, rx, ry, rz, sd in tufts:
            add_organic_tuft(bm_f, px, py, pz, rx, ry, rz, seed=sd, subdiv=2)
        make_obj("cafe_planter_shrubs", bm_f, m_foliage, smooth=True, uv_scale=2.0)

        return export_glb("oldtown_cafe_terrace_set")

    # -----------------------------------------------------------------------
    # 4. Carved Stone Bollard & Chain Barrier (2.6 m span)
    # -----------------------------------------------------------------------
    def build_bollard_chain_barrier():
        clear_scene()
        m_stone = make_textured_mat("valais_limestone", "limestone", uv_scale=0.9)
        m_iron = make_textured_mat("wrought_iron", "wrought_iron", uv_scale=2.2)

        bm_s = bmesh.new()
        for sx in (-1.25, 1.25):
            # Stepped square-chamfered heritage bollard
            add_box(bm_s, sx, 0.04, 0.0, 0.34, 0.20, 0.34, bevel=0.025)
            add_box(bm_s, sx, 0.48, 0.0, 0.26, 0.72, 0.26, bevel=0.032)
            # Chamfered cap
            add_lathe(bm_s, [(0.17, 0.83), (0.145, 0.90), (0.09, 0.95), (0.0, 0.97)], segs=8, cx=sx, phase=math.pi / 8.0)
        make_obj("bollards_stone", bm_s, m_stone, uv_scale=0.85)

        bm_i = bmesh.new()
        # Iron eye-collars + anchor rings
        for sx in (-1.25, 1.25):
            add_box(bm_i, sx, 0.72, 0.0, 0.29, 0.055, 0.29, bevel=0.008)
            inward = -1.0 if sx > 0 else 1.0
            add_tube_between(bm_i, (sx + inward * 0.14, 0.72, 0.0), (sx + inward * 0.19, 0.72, 0.0), 0.018, segs=8)
        # Catenary interlocking forged chain links spanning x in [-1.06, 1.06]
        n_links = 19
        for i in range(n_links):
            t = (i + 0.5) / n_links
            lx = -1.06 + t * 2.12
            ly = 0.72 - 0.30 * (1.0 - ((t - 0.5) * 2.0) ** 2)
            # Slope tangent
            dy_dx = 0.60 * ((t - 0.5) * 2.0) / 1.06
            ang = math.atan(dy_dx)
            horiz = (i % 2 == 0)
            pts = []
            for s in range(10):
                a = 2.0 * math.pi * s / 10.0
                ex = 0.068 * math.cos(a)
                ey = 0.030 * math.sin(a)
                # rotate by catenary tangent
                rx = ex * math.cos(ang) - (ey if horiz else 0.0) * math.sin(ang)
                ry = ex * math.sin(ang) + (ey if horiz else 0.0) * math.cos(ang)
                rz = 0.0 if horiz else ey
                pts.append((lx + rx, ly + ry, rz))
            add_sweep(bm_i, pts, 0.010, segs=6, closed_loop=True)
        make_obj("bollards_chain", bm_i, m_iron, smooth=True)

        return export_glb("oldtown_bollard_chain_barrier")

    # -----------------------------------------------------------------------
    # 5. Stone Plaza Tree Planter with Wrought-Iron Grate & Young Sapling
    # -----------------------------------------------------------------------
    def build_tree_planter_grate():
        clear_scene()
        m_stone = make_textured_mat("valais_limestone", "limestone", uv_scale=0.75)
        m_iron = make_textured_mat("wrought_iron", "wrought_iron", uv_scale=2.0)
        m_soil = make_textured_mat("mulch_soil", "soil", uv_scale=1.2)
        m_bark = make_textured_mat("sapling_bark", "timber_larch", tint=(0.62, 0.56, 0.48, 1.0), uv_scale=1.4)
        m_leaf = make_textured_mat("sapling_foliage", "foliage", uv_scale=1.4)

        bm_s = bmesh.new()
        # Stepped raised stone curb perimeter (2.20m square outer, 1.68m opening)
        for s in (-1, 1):
            add_box(bm_s, 0.0, 0.14, s * 0.97, 2.20, 0.40, 0.26, bevel=0.022)
            add_box(bm_s, s * 0.97, 0.14, 0.0, 0.26, 0.40, 1.68, bevel=0.022)
            # Molded top coping stone lip
            add_box(bm_s, 0.0, 0.36, s * 0.97, 2.28, 0.07, 0.32, bevel=0.016)
            add_box(bm_s, s * 0.97, 0.36, 0.0, 0.32, 0.07, 1.64, bevel=0.016)
        make_obj("planter_stone_curb", bm_s, m_stone, uv_scale=0.7)

        bm_so = bmesh.new()
        add_box(bm_so, 0.0, 0.24, 0.0, 1.72, 0.14, 1.72)
        make_obj("planter_soil", bm_so, m_soil)

        bm_i = bmesh.new()
        # Outer square iron frame sitting recessed inside stone curb
        for s in (-1, 1):
            add_box(bm_i, 0.0, 0.31, s * 0.82, 1.68, 0.025, 0.045)
            add_box(bm_i, s * 0.82, 0.31, 0.0, 0.045, 0.025, 1.60)
        # Slotted concentric rings + radial spokes
        for r in (0.28, 0.48, 0.68):
            pts = [(r * math.cos(a), 0.315, r * math.sin(a)) for a in [2 * math.pi * k / 20 for k in range(20)]]
            add_sweep(bm_i, pts, 0.013, segs=6, closed_loop=True)
        for k in range(12):
            a = k * math.pi / 6.0
            add_tube_between(bm_i, (0.28 * math.cos(a), 0.315, 0.28 * math.sin(a)), (0.81 * math.cos(a), 0.315, 0.81 * math.sin(a)), 0.012, segs=6)
        # Slender forged-iron protective sapling cage (4 vertical arches up to 1.45m)
        for r_ring, y_ring in [(0.26, 0.32), (0.31, 1.38)]:
            pts = [(r_ring * math.cos(a), y_ring, r_ring * math.sin(a)) for a in [2 * math.pi * k / 16 for k in range(16)]]
            add_sweep(bm_i, pts, 0.012, segs=6, closed_loop=True)
        for k in range(4):
            a = k * math.pi * 0.5 + math.pi * 0.25
            add_tube_between(bm_i, (0.26 * math.cos(a), 0.32, 0.26 * math.sin(a)), (0.31 * math.cos(a), 1.38, 0.31 * math.sin(a)), 0.013, segs=6)
        make_obj("planter_wrought_grate", bm_i, m_iron, smooth=False)

        # Graceful young ornamental plaza tree trunk & limbs
        bm_bk = bmesh.new()
        add_sweep(bm_bk, [(0.0, 0.24, 0.0), (0.02, 0.90, -0.02), (-0.01, 1.55, 0.01), (0.01, 2.05, 0.0)], 0.062, segs=9)
        branch_tips = [
            (0.46, 2.52, 0.22), (-0.42, 2.60, 0.32), (0.18, 2.75, -0.44),
            (-0.34, 2.48, -0.35), (0.05, 2.95, 0.08),
        ]
        for bx, by, bz in branch_tips:
            add_tube_between(bm_bk, (0.0, 1.88, 0.0), (bx, by, bz), 0.032, 0.016, segs=7)
        make_obj("planter_sapling_trunk", bm_bk, m_bark, smooth=True)

        # Sculpted organic botanical leaf-frond crown (no smooth spheres!)
        bm_lf = bmesh.new()
        clusters = [
            (0.50, 2.58, 0.22, 0.36, 0.22, 0.32, 1),
            (0.32, 2.70, 0.34, 0.30, 0.20, 0.28, 2),
            (0.62, 2.48, 0.06, 0.26, 0.18, 0.24, 3),
            (-0.46, 2.62, 0.32, 0.36, 0.22, 0.30, 4),
            (-0.28, 2.76, 0.24, 0.28, 0.20, 0.26, 5),
            (-0.56, 2.52, 0.12, 0.26, 0.17, 0.24, 6),
            (0.18, 2.82, -0.46, 0.34, 0.22, 0.32, 7),
            (0.32, 2.68, -0.30, 0.26, 0.18, 0.25, 8),
            (-0.34, 2.54, -0.38, 0.34, 0.22, 0.30, 9),
            (-0.18, 2.72, -0.32, 0.28, 0.19, 0.26, 10),
            (0.02, 3.06, 0.04, 0.40, 0.24, 0.36, 11),
            (0.18, 2.94, 0.16, 0.30, 0.20, 0.28, 12),
            (-0.16, 2.96, -0.06, 0.32, 0.20, 0.28, 13),
            (0.04, 3.24, -0.04, 0.28, 0.18, 0.26, 14),
            (0.26, 2.46, 0.44, 0.24, 0.17, 0.24, 15),
            (-0.12, 2.48, 0.40, 0.26, 0.17, 0.24, 16),
        ]
        for lx, ly, lz, rx, ry, rz, sd in clusters:
            add_organic_tuft(bm_lf, lx, ly, lz, rx, ry, rz, seed=sd, subdiv=2)
        make_obj("planter_sapling_crown", bm_lf, m_leaf, smooth=True, uv_scale=1.8)

        return export_glb("oldtown_tree_planter_grate")

    # -----------------------------------------------------------------------
    # 6. Timber-Framed Swiss Old Town Market Stall with Striped Canopy
    # -----------------------------------------------------------------------
    def build_market_stall():
        clear_scene()
        m_timber = make_textured_mat("aged_larch", "timber_larch", uv_scale=0.8)
        m_canvas = make_textured_mat("market_canvas", "canvas_striped", uv_scale=0.5, double_sided=True)
        m_iron = make_textured_mat("stall_iron", "wrought_iron", uv_scale=2.0)
        m_apple = make_textured_mat("valais_apples", tint=(0.76, 0.16, 0.12, 1.0), roughness=0.38)
        m_pear = make_textured_mat("williams_pears", tint=(0.68, 0.64, 0.16, 1.0), roughness=0.45)
        m_cheese = make_textured_mat("raclette_cheese", tint=(0.90, 0.74, 0.30, 1.0), roughness=0.62)
        m_bread = make_textured_mat("artisan_bread", tint=(0.62, 0.38, 0.18, 1.0), roughness=0.82)

        # Timber frame, legs, braces, counter planks, lower shelf, crates
        bm_t = bmesh.new()
        # 4 corner posts (front slightly taller? classic pitched roof sloping back-to-front)
        for sx in (-1.30, 1.30):
            add_box(bm_t, sx, 1.15, 0.62, 0.08, 2.40, 0.08, bevel=0.008)
            add_box(bm_t, sx, 1.28, -0.62, 0.08, 2.66, 0.08, bevel=0.008)
            # Side skirt rail & diagonal knee brace
            add_box(bm_t, sx, 0.85, 0.0, 0.06, 0.08, 1.32, bevel=0.006)
            add_tube_between(bm_t, (sx, 1.92, 0.62), (sx, 2.26, 0.22), 0.028, segs=6)
            add_tube_between(bm_t, (sx, 2.02, -0.62), (sx, 2.42, -0.22), 0.028, segs=6)
        # Front & back header beams + ridge bar
        add_box(bm_t, 0.0, 2.28, 0.62, 2.74, 0.08, 0.08, bevel=0.008)
        add_box(bm_t, 0.0, 2.54, -0.62, 2.74, 0.08, 0.08, bevel=0.008)
        # Rafters sloping gently toward front (+Z)
        for sx in (-1.30, 0.0, 1.30):
            add_tube_between(bm_t, (sx, 2.58, -0.78), (sx, 2.22, 0.90), 0.032, segs=6)
        # Front timber apron panel & slatted counter top
        add_box(bm_t, 0.0, 0.56, 0.56, 2.54, 0.60, 0.04, bevel=0.006)
        for i in range(6):
            cz = -0.46 + i * 0.21
            add_box(bm_t, 0.0, 0.88, cz, 2.68, 0.045, 0.19, bevel=0.005)
        # Display shelf on lower trestle
        add_box(bm_t, 0.0, 0.34, 0.0, 2.52, 0.04, 0.92, bevel=0.005)
        # 4 wooden produce crates angled on counter
        for cx in (-0.95, -0.32, 0.32, 0.95):
            add_box(bm_t, cx, 0.96, 0.18, 0.52, 0.12, 0.40, bevel=0.006)
        make_obj("stall_timber", bm_t, m_timber, uv_scale=0.85)

        # Iron corner brackets
        bm_i = bmesh.new()
        for sx in (-1.30, 1.30):
            for sz in (-0.62, 0.62):
                add_box(bm_i, sx, 0.02, sz, 0.10, 0.10, 0.10)
        make_obj("stall_iron_feet", bm_i, m_iron)

        # Pitched striped canvas roof + hanging front & back valances
        bm_c = bmesh.new()
        uv_l = bm_c.loops.layers.uv.verify()
        def add_quad_uv(p0, p1, p2, p3, uvs):
            vs = [bm_c.verts.new(g2b(p)) for p in (p0, p1, p2, p3)]
            f = bm_c.faces.new(vs)
            for l, uv in zip(f.loops, uvs):
                l[uv_l].uv = uv
        # Main sloped roof
        add_quad_uv((-1.46, 2.60, -0.84), (1.46, 2.60, -0.84), (1.46, 2.22, 0.96), (-1.46, 2.22, 0.96),
                    [(0, 1), (1, 1), (1, 0), (0, 0)])
        # Front valance flap
        add_quad_uv((-1.46, 2.22, 0.96), (1.46, 2.22, 0.96), (1.46, 1.98, 0.96), (-1.46, 1.98, 0.96),
                    [(0, 0.35), (1, 0.35), (1, 0), (0, 0)])
        # Back valance flap
        add_quad_uv((1.46, 2.60, -0.84), (-1.46, 2.60, -0.84), (-1.46, 2.40, -0.84), (1.46, 2.40, -0.84),
                    [(1, 0.35), (0, 0.35), (0, 0), (1, 0)])
        bmesh.ops.recalc_face_normals(bm_c, faces=bm_c.faces)
        mesh_c = bpy.data.meshes.new("stall_canvas_canopy")
        bm_c.to_mesh(mesh_c)
        bm_c.free()
        mesh_c.materials.append(m_canvas)
        obj_c = bpy.data.objects.new("stall_canvas_canopy", mesh_c)
        bpy.context.scene.collection.objects.link(obj_c)

        # Produce & goods: piled Valais apples, pears, Raclette cheese wheels, rustic bread
        bm_ap = bmesh.new()
        for dx, dy, dz in [
            (-0.15, 1.05, -0.07), (0.0, 1.05, -0.08), (0.15, 1.05, -0.06),
            (-0.10, 1.05, 0.06), (0.07, 1.05, 0.07), (-0.01, 1.11, -0.01),
            (-0.10, 1.11, -0.02), (0.08, 1.11, -0.02), (0.0, 1.16, 0.01),
        ]:
            bmesh.ops.create_icosphere(bm_ap, subdivisions=1, radius=0.060, matrix=Matrix.Translation(g2b((-0.95 + dx, dy, 0.18 + dz))))
        make_obj("stall_apples", bm_ap, m_apple, smooth=True)

        bm_pr = bmesh.new()
        for dx, dy, dz in [
            (-0.14, 1.05, -0.06), (0.02, 1.05, -0.08), (0.15, 1.05, 0.04),
            (-0.08, 1.05, 0.07), (0.05, 1.05, 0.06), (-0.03, 1.12, -0.01), (0.08, 1.12, -0.02),
        ]:
            bmesh.ops.create_icosphere(bm_pr, subdivisions=1, radius=0.058, matrix=Matrix.Translation(g2b((-0.32 + dx, dy, 0.18 + dz))) @ Matrix.Diagonal((0.95, 1.25, 0.95, 1.0)))
        make_obj("stall_pears", bm_pr, m_pear, smooth=True)

        bm_ch = bmesh.new()
        add_lathe(bm_ch, [(0.17, 1.02), (0.17, 1.13)], segs=14, cx=0.32, cz=0.18)
        add_lathe(bm_ch, [(0.14, 1.13), (0.14, 1.22)], segs=14, cx=0.34, cz=0.16)
        add_lathe(bm_ch, [(0.18, 0.90), (0.18, 1.01)], segs=14, cx=0.66, cz=-0.18)
        make_obj("stall_cheese", bm_ch, m_cheese, smooth=True)

        bm_bd = bmesh.new()
        for dx, dy, dz in [(-0.12, 1.05, 0.01), (0.12, 1.05, 0.03), (0.0, 1.09, -0.08), (0.01, 1.14, 0.02)]:
            bmesh.ops.create_icosphere(bm_bd, subdivisions=2, radius=0.102, matrix=Matrix.Translation(g2b((0.95 + dx, dy, 0.18 + dz))) @ Matrix.Diagonal((1.05, 0.65, 1.35, 1.0)))
        make_obj("stall_bread", bm_bd, m_bread, smooth=True)

        return export_glb("oldtown_market_stall")

    # -----------------------------------------------------------------------
    # 7. Classic Sion Green-Painted Timber & Cast-Iron Park Bench
    # -----------------------------------------------------------------------
    def build_park_bench():
        clear_scene()
        m_iron = make_textured_mat("bench_cast_iron", "wrought_iron", uv_scale=2.2)
        m_wood = make_textured_mat("sion_green_timber", "timber_sion_green", uv_scale=0.8)

        bm_i = bmesh.new()
        # 3 ornate scrolled cast-iron leg/back/armrest frames
        for sx in (-0.82, 0.0, 0.82):
            # Front leg curve
            add_sweep(bm_i, [(sx, -0.04, 0.25), (sx, 0.12, 0.22), (sx, 0.36, 0.25), (sx, 0.43, 0.24)], 0.022, segs=8)
            # Rear leg curving up into ergonomic backrest spine
            add_sweep(bm_i, [(sx, -0.04, -0.22), (sx, 0.18, -0.18), (sx, 0.41, -0.21), (sx, 0.62, -0.28), (sx, 0.83, -0.35)], 0.022, segs=8)
            # Seat cradle rail
            add_sweep(bm_i, [(sx, 0.43, 0.24), (sx, 0.42, 0.04), (sx, 0.41, -0.21)], 0.020, segs=8)
            # Foot pads
            add_box(bm_i, sx, 0.005, 0.25, 0.08, 0.05, 0.10)
            add_box(bm_i, sx, 0.005, -0.22, 0.08, 0.05, 0.10)
            # Cross stretcher bar
            add_tube_between(bm_i, (sx, 0.18, 0.22), (sx, 0.18, -0.18), 0.014, segs=6)
            # Decorative scrolled armrests on outer ends only
            if abs(sx) > 0.1:
                add_sweep(bm_i, [(sx, 0.43, 0.24), (sx, 0.58, 0.22), (sx, 0.63, 0.14), (sx, 0.62, -0.10), (sx, 0.60, -0.26)], 0.018, segs=8)
        # Diagonal center under-tie bars
        add_tube_between(bm_i, (-0.82, 0.20, 0.0), (0.82, 0.20, 0.0), 0.013, segs=6)
        make_obj("bench_iron_frames", bm_i, m_iron, smooth=True)

        bm_w = bmesh.new()
        # 5 contoured seat slats
        seat_pts = [(0.23, 0.455), (0.12, 0.445), (0.01, 0.435), (-0.09, 0.430), (-0.18, 0.435)]
        for sz, sy in seat_pts:
            add_box(bm_w, 0.0, sy, sz, 1.90, 0.032, 0.085, bevel=0.005)
        # 4 angled backrest slats
        back_pts = [(-0.23, 0.52), (-0.27, 0.62), (-0.31, 0.72), (-0.34, 0.82)]
        for bz, by in back_pts:
            bm_tmp = bmesh.new()
            add_box(bm_tmp, 0.0, 0.0, 0.0, 1.90, 0.082, 0.032, bevel=0.005)
            xf = Matrix.Translation(g2b((0.0, by, bz))) @ Matrix.Rotation(math.radians(18.0), 4, "X")
            bmesh.ops.transform(bm_tmp, matrix=xf, verts=bm_tmp.verts)
            # copy into bm_w
            vmap = [bm_w.verts.new(v.co) for v in bm_tmp.verts]
            for f in bm_tmp.faces:
                bm_w.faces.new([vmap[v.index] for v in f.verts])
            bm_tmp.free()
        make_obj("bench_timber_slats", bm_w, m_wood, uv_scale=0.65)

        return export_glb("oldtown_park_bench")

    # -----------------------------------------------------------------------
    # 8. Historic Brass & Enamel Wayfinding Signpost
    # -----------------------------------------------------------------------
    def build_wayfinding_signpost():
        clear_scene()
        m_iron = make_textured_mat("post_cast_iron", "wrought_iron", uv_scale=2.0)
        m_brass = make_textured_mat("sign_brass", "brass", uv_scale=2.0)
        m_signs = make_textured_mat("enamel_blades", "wayfinding_sign", roughness=0.28, metallic=0.12)
        m_crest = make_textured_mat("sion_crest_plaque", "sion_crest", roughness=0.28, metallic=0.18)

        bm_i = bmesh.new()
        add_lathe(bm_i, [
            (0.20, -0.06), (0.20, 0.06), (0.16, 0.14), (0.15, 0.56),
            (0.10, 0.68), (0.068, 0.78), (0.056, 2.98), (0.078, 3.04), (0.048, 3.12),
        ], segs=8)
        make_obj("signpost_iron", bm_i, m_iron)

        bm_b = bmesh.new()
        # Turned brass collars & acorn finial
        for cy in (0.72, 1.92, 2.28, 2.52, 2.76, 3.00):
            add_lathe(bm_b, [(0.076, cy - 0.025), (0.082, cy), (0.076, cy + 0.025)], segs=12)
        add_lathe(bm_b, [(0.055, 3.11), (0.072, 3.18), (0.058, 3.25), (0.022, 3.32), (0.0, 3.35)], segs=12)
        make_obj("signpost_brass", bm_b, m_brass, smooth=True)

        # 4 directional enameled sign blades with crisp non-mirrored text UV rects + brass frame trim
        blade_defs = [
            ("blade_valere",     2.88, 0.0,            (0.0, 0.75, 1.0, 1.0), 0.82),
            ("blade_tourbillon", 2.64, math.radians(48),  (0.0, 0.50, 1.0, 0.75), 0.88),
            ("blade_chateaux",   2.40, math.radians(-115),(0.0, 0.25, 1.0, 0.50), 0.94),
            ("blade_planta",     2.16, math.radians(175), (0.0, 0.00, 1.0, 0.25), 0.92),
        ]
        bm_bf = bmesh.new()
        for bname, by, yaw, uvr, blen in blade_defs:
            cx = (blen * 0.5 + 0.06) * math.cos(yaw)
            cz = -(blen * 0.5 + 0.06) * math.sin(yaw)
            add_uv_box_obj(bname, cx, by, cz, blen, 0.16, 0.026, m_signs, uv_rect=uvr, yaw_rad=yaw)
            # Subtle brass border frame around each blade
            xf = Matrix.Translation(g2b((cx, by, cz))) @ Matrix.Rotation(yaw, 4, "Z")
            for dy in (-0.088, 0.088):
                bm_tmp = bmesh.new()
                bmesh.ops.create_cube(bm_tmp, size=1.0, matrix=xf @ Matrix.Translation((0.0, 0.0, dy)) @ Matrix.Diagonal((blen + 0.024, 0.032, 0.018, 1.0)))
                vmap = [bm_bf.verts.new(v.co) for v in bm_tmp.verts]
                for f in bm_tmp.faces:
                    bm_bf.faces.new([vmap[v.index] for v in f.verts])
                bm_tmp.free()
        make_obj("signpost_blade_frames", bm_bf, m_brass, smooth=False)

        # Sion heraldic crest plaque facing +Z
        add_uv_box_obj("signpost_sion_crest", 0.0, 1.66, 0.080, 0.28, 0.32, 0.026, m_crest, uv_rect=(0, 0, 1, 1), yaw_rad=0.0)

        return export_glb("oldtown_wayfinding_signpost")

    builders = [
        build_valais_fountain,
        build_wrought_iron_lantern,
        build_cafe_terrace_set,
        build_bollard_chain_barrier,
        build_tree_planter_grate,
        build_market_stall,
        build_park_bench,
        build_wayfinding_signpost,
    ]
    glb_paths: dict[str, Path] = {}
    stats: list[dict] = []
    for fn in builders:
        gp, info = fn()
        glb_paths[info["name"]] = gp
        stats.append(info)
        print(f"[GLB] {info['name']:34s} {info['triangles']:5d} tris  {info['bytes']/1024:6.1f} KiB  imgs={info['images']} {info['mimeTypes']}  ext={info['gltfExtent']}", flush=True)

    total_bytes = sum(s["bytes"] for s in stats)
    if total_bytes > MAX_TOTAL_BYTES:
        print(f"[WARN] Total GLB pack {total_bytes/1024:.1f} KiB exceeds 3 MiB budget ({MAX_TOTAL_BYTES/1024:.0f} KiB)!", flush=True)
    else:
        print(f"[BUDGET OK] Total GLB pack: {total_bytes/1024:.1f} KiB ({total_bytes/(1024*1024):.2f} MiB) <= 3.00 MiB", flush=True)

    if sheet_dir is not None:
        render_contact_sheet(glb_paths, stats, sheet_dir)
    return stats


def render_contact_sheet(glb_paths: dict[str, Path], stats: list[dict], sheet_dir: Path):
    import bpy
    from mathutils import Vector
    from PIL import Image, ImageDraw, ImageFont

    def g2b(p: Sequence[float]) -> Vector:
        return Vector((float(p[0]), -float(p[2]), float(p[1])))

    def setup_studio(res_x: int = 640, res_y: int = 480):
        bpy.ops.wm.read_factory_settings(use_empty=True)
        scene = bpy.context.scene
        scene.render.engine = "BLENDER_EEVEE"
        scene.render.resolution_x = res_x
        scene.render.resolution_y = res_y
        scene.render.resolution_percentage = 100
        scene.render.image_settings.file_format = "PNG"
        scene.view_settings.view_transform = "AgX"
        scene.eevee.taa_render_samples = 24

        world = bpy.data.worlds.new("Studio")
        scene.world = world
        world.use_nodes = True
        bg = world.node_tree.nodes.get("Background")
        if bg:
            bg.inputs["Color"].default_value = (0.48, 0.56, 0.68, 1.0)
            bg.inputs["Strength"].default_value = 0.90

        sun = bpy.data.lights.new("KeySun", type="SUN")
        sun.energy = 4.5
        sun.color = (1.0, 0.94, 0.84)
        sun.angle = math.radians(1.6)
        so = bpy.data.objects.new("KeySun", sun)
        scene.collection.objects.link(so)
        so.rotation_euler = (math.radians(52.0), math.radians(10.0), math.radians(-38.0))

        fill = bpy.data.lights.new("FillSun", type="SUN")
        fill.energy = 1.25
        fill.color = (0.74, 0.85, 1.0)
        fill.angle = math.radians(24.0)
        fo = bpy.data.objects.new("FillSun", fill)
        scene.collection.objects.link(fo)
        fo.rotation_euler = (math.radians(66.0), 0.0, math.radians(140.0))

        bpy.ops.mesh.primitive_plane_add(size=18.0, location=g2b((0.0, 0.0, 0.0)))
        g = bpy.context.active_object
        gm = bpy.data.materials.new("StudioFloor")
        gm.use_nodes = True
        bsdf = next(n for n in gm.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
        bsdf.inputs["Base Color"].default_value = (0.24, 0.23, 0.21, 1.0)
        bsdf.inputs["Roughness"].default_value = 0.86
        g.data.materials.append(gm)

        cam_d = bpy.data.cameras.new("Cam")
        cam_o = bpy.data.objects.new("Cam", cam_d)
        scene.collection.objects.link(cam_o)
        scene.camera = cam_o
        return scene, cam_o

    def aim(cam_o, loc: Sequence[float], tgt: Sequence[float], lens: float = 40.0):
        bl, bt = g2b(loc), g2b(tgt)
        cam_o.location = bl
        cam_o.rotation_euler = (bt - bl).to_track_quat("-Z", "Y").to_euler()
        cam_o.data.lens = lens

    sheet_dir.mkdir(parents=True, exist_ok=True)
    panels = [
        ("01_valais_fountain",      "oldtown_valais_fountain",      (3.4, 2.3, 4.4),  (0.0, 1.20, -0.10), 38.0, "1. Valaisan Carved Stone Fountain"),
        ("02_wrought_iron_lantern", "oldtown_wrought_iron_lantern", (2.4, 2.6, 5.4),  (0.0, 2.15, 0.0),   36.0, "2. Old Town Wrought-Iron Lantern"),
        ("03_cafe_terrace_set",     "oldtown_cafe_terrace_set",     (3.2, 2.1, 4.2),  (0.0, 1.05, -0.15), 36.0, "3. Valaisan Cafe Terrace Set"),
        ("04_bollard_chain",        "oldtown_bollard_chain_barrier",(2.2, 1.4, 3.8),  (0.0, 0.45, 0.0),   38.0, "4. Stone Bollards & Chain Barrier"),
        ("05_tree_planter_grate",   "oldtown_tree_planter_grate",   (3.0, 2.4, 4.3),  (0.0, 1.35, 0.0),   36.0, "5. Tree Planter & Wrought Grate"),
        ("06_market_stall",         "oldtown_market_stall",         (3.1, 2.0, 4.4),  (0.0, 1.20, 0.0),   36.0, "6. Swiss Old Town Market Stall"),
        ("07_park_bench",           "oldtown_park_bench",           (2.0, 1.25, 2.8), (0.0, 0.42, 0.0),   40.0, "7. Sion Green Cast-Iron Bench"),
        ("08_wayfinding_signpost",  "oldtown_wayfinding_signpost",  (1.6, 2.25, 3.8), (0.12, 2.15, 0.0),  38.0, "8. Brass Wayfinding Signpost"),
    ]
    panel_paths = []
    for slug, asset, loc, tgt, lens, _label in panels:
        scene, cam_o = setup_studio(640, 480)
        bpy.ops.import_scene.gltf(filepath=str(glb_paths[asset]))
        aim(cam_o, loc, tgt, lens)
        out = sheet_dir / f"panel_{slug}.png"
        scene.render.filepath = str(out)
        bpy.ops.render.render(write_still=True)
        panel_paths.append(out)
        print(f"[PANEL] {out}", flush=True)

    # Composite 4x2 contact sheet
    by_name = {s["name"]: s for s in stats}
    pw, ph = 640, 480
    pad, hdr, cap = 14, 72, 42
    cols, rows = 4, 2
    W = cols * pw + (cols + 1) * pad
    H = hdr + rows * (ph + cap) + (rows + 1) * pad
    sheet = Image.new("RGB", (W, H), (22, 25, 30))
    draw = ImageDraw.Draw(sheet)

    def load_font(size: int, bold: bool = False):
        cands = (
            ["C:/Windows/Fonts/segoeuib.ttf", "C:/Windows/Fonts/arialbd.ttf"]
            if bold else ["C:/Windows/Fonts/segoeui.ttf", "C:/Windows/Fonts/arial.ttf"]
        )
        for fp in cands:
            try:
                return ImageFont.truetype(fp, size)
            except Exception:
                continue
        return ImageFont.load_default()

    total_bytes = sum(s["bytes"] for s in stats)
    total_tris = sum(s["triangles"] for s in stats)
    draw.text((pad, 14), "Sion Old Town Craft Streetscape & Courtyard Hero Prop Pack (W1-C)", fill=(242, 238, 224), font=load_font(26, True))
    draw.text((pad, 46), f"8 hero GLBs  |  embedded procedural PBR textures  |  {total_tris:,} tris  |  {total_bytes/1024:.1f} KiB ({total_bytes/(1024*1024):.2f} MiB) / 3.00 MiB budget  |  Blender 5.3.1 AgX", fill=(168, 178, 192), font=load_font(14))

    for idx, ((_slug, asset, _loc, _tgt, _lens, label), pp) in enumerate(zip(panels, panel_paths)):
        c, r = idx % cols, idx // cols
        x0 = pad + c * (pw + pad)
        y0 = hdr + pad + r * (ph + cap + pad)
        sheet.paste(Image.open(pp).convert("RGB"), (x0, y0))
        draw.rectangle([x0, y0 + ph, x0 + pw, y0 + ph + cap], fill=(32, 36, 44))
        draw.rectangle([x0, y0, x0 + pw, y0 + ph + cap], outline=(62, 70, 82), width=1)
        s = by_name[asset]
        ext = s["gltfExtent"]
        draw.text((x0 + 10, y0 + ph + 4), label, fill=(244, 238, 224), font=load_font(14, True))
        draw.text((x0 + 10, y0 + ph + 22), f"{s['triangles']:,} tris  |  {s['bytes']/1024:.1f} KiB  |  {ext[0]:.2f}x{ext[1]:.2f}x{ext[2]:.2f} m  |  imgs={s['images']}", fill=(148, 196, 162), font=load_font(12))

    sheet_out = sheet_dir / "oldtown_craft_contact_sheet.png"
    sheet.save(sheet_out, "PNG")
    (sheet_dir / "metrics.json").write_text(json.dumps(stats, indent=2), encoding="utf-8")
    print(f"[SHEET] {sheet_out}", flush=True)


# ---------------------------------------------------------------------------
# streets_sion.rstr + RCGA Placement Sampler & Verifier
# ---------------------------------------------------------------------------

TILE_GRID = 16
TILE_SIZE = 192.0
ARENA_HALF = 1536.0
SURF_ASPHALT = 0
SURF_OLD_TOWN = 1
SURF_SIDEWALK = 2
SURF_CURB = 3
SURF_PLAZA = 4
FEAT_OUTER_SKIRT = 1 << 6
CARRIAGEWAY_FEAT_MASK = (1 << 0) | (1 << 1) | (1 << 2) | (1 << 4) | (1 << 7)

PROP_RADIUS = {
    "oldtown_valais_fountain": 1.75,
    "oldtown_wrought_iron_lantern": 0.35,
    "oldtown_cafe_terrace_set": 1.65,
    "oldtown_bollard_chain_barrier": 0.38,
    "oldtown_tree_planter_grate": 1.25,
    "oldtown_market_stall": 1.60,
    "oldtown_park_bench": 1.05,
    "oldtown_wayfinding_signpost": 0.55,
}


class RstrSampler:
    def __init__(self, path: Path):
        self.raw = path.read_bytes()
        if self.raw[:4] != b"RSTR":
            raise ValueError(f"Bad RSTR magic in {path}")
        self.entries = [
            struct.unpack_from("<IIIIIII", self.raw, 40 + i * 28)
            for i in range(TILE_GRID * TILE_GRID)
        ]
        self._cache: dict[tuple[int, int], list] = {}

    def _tile(self, tx: int, tz: int) -> list:
        k = (tx, tz)
        if k in self._cache:
            return self._cache[k]
        if not (0 <= tx < TILE_GRID and 0 <= tz < TILE_GRID):
            self._cache[k] = []
            return []
        off, clen, _ulen, rv, ri, _cv, _ci = self.entries[tz * TILE_GRID + tx]
        if ri < 3:
            self._cache[k] = []
            return []
        p = zlib.decompress(self.raw[off : off + clen])
        ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", p, 0)
        verts = []
        for i in range(rv):
            qx, qy, qz, _nx, _ny, _qu, _qv, surf, feat, _ao, _hw = struct.unpack_from(
                "<hhhbbhhBBBB", p, 24 + i * 16
            )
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
        for minx, maxx, minz, maxz, v0, v1, v2 in self._tile(tx, tz):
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


class RcgaChecker:
    def __init__(self, tiles_dir: Path):
        self.tiles_dir = tiles_dir
        self._cache: dict[tuple[int, int], list] = {}

    def _tile(self, tx: int, tz: int) -> list:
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
        ts = 0
        for _ in range(bcnt):
            bid, zcnt, _lslot = struct.unpack_from("<HBB", p, off)
            ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", p, off + 4)
            fs = struct.unpack_from("<I", p, off + 28)[0]
            bldgs.append((bid, zcnt, (ox, oy, oz), (sx, sy, sz), fs))
            ts += zcnt
            off += 36
        slices = [struct.unpack_from("<IIII", p, off + i * 16) for i in range(ts)]
        off += ts * 16
        tris = []
        for _bid, zcnt, (ox, oy, oz), (sx, sy, sz), fs in bldgs:
            for s in range(fs, fs + zcnt):
                rvc, ric, cvc, cic = slices[s]
                verts = [
                    (ox + qx * sx, oy + qy * sy, oz + qz * sz)
                    for qx, qy, qz in (struct.unpack_from("<hhh", p, off + vi * 16) for vi in range(rvc))
                ]
                off += rvc * 16
                if ric >= 3:
                    idxs = struct.unpack_from(f"<{ric}H", p, off)
                    for j in range(0, ric, 3):
                        a, b, c = verts[idxs[j]], verts[idxs[j + 1]], verts[idxs[j + 2]]
                        tris.append((
                            min(a[0], b[0], c[0]), max(a[0], b[0], c[0]),
                            min(a[2], b[2], c[2]), max(a[2], b[2], c[2]),
                            a, b, c,
                        ))
                off += ric * 2 + cvc * 16 + cic * 2
        self._cache[k] = tris
        return tris

    def inside_building(self, x: float, z: float, r: float = 0.25) -> bool:
        txs = {
            (int(math.floor((x + ox + ARENA_HALF) / TILE_SIZE)),
             int(math.floor((z + oz + ARENA_HALF) / TILE_SIZE)))
            for ox in (-r - 1.0, r + 1.0)
            for oz in (-r - 1.0, r + 1.0)
        }
        probes = [(x, z), (x + r * 0.75, z), (x - r * 0.75, z), (x, z + r * 0.75), (x, z - r * 0.75)]
        for tx, tz in txs:
            for minx, maxx, minz, maxz, a, b, c in self._tile(tx, tz):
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


def generate_placements(out_dir: Path, sheet_dir: Path | None = None) -> Path:
    sion_dir = REPO_ROOT / "assets" / "maps" / "sion"
    rstr = RstrSampler(sion_dir / "streets_sion.rstr")
    rcga = RcgaChecker(sion_dir / "tiles")

    # Collect existing props from all sibling packs to guarantee zero overlap
    existing_pts: list[tuple[float, float, str]] = []
    for p in (REPO_ROOT / "assets" / "kits" / "sion" / "props").glob("*/placements.json"):
        if p.parent.name == "oldtown_craft":
            continue
        d = json.loads(p.read_text(encoding="utf-8"))
        for it in d.get("placements", []):
            existing_pts.append((float(it["x"]), float(it["z"]), p.parent.name))

    def item(asset: str, group: str, x: float, z: float, yaw_deg: float, y_offset: float = -0.02,
             cull_dist_m: float = 280.0, shadow: bool = True):
        return {
            "kit": "props/oldtown_craft",
            "asset": asset,
            "group": group,
            "x": round(x, 3),
            "z": round(z, 3),
            "yOffset": round(y_offset, 3),
            "yawDeg": round(yaw_deg, 2),
            "scale": 1.0,
            "alignToSlope": False,
            "cullDistM": cull_dist_m,
            "shadow": shadow,
            "grounding": "street",
        }

    # Hand-curated spatial compositions matching real Sion Old Town plazas & alleys:
    #  1) Place de la Planta (x in [-425, -352], z in [-155, -72]) — wide civic plaza
    #  2) Rue de Lausanne (east-west Old Town spine from Planta to Grand-Pont: x in [-342, -198], z in [-96, -34])
    #  3) Place de la Majorie (x in [-118, -55], z in [-308, -258]) — museum forecourt plaza
    #  4) Rue des Chateaux (NE pedestrian promenade climbing toward Valere: x in [-162, 48], z in [-294, -226])
    candidates = [
        # --- 1) PLACE DE LA PLANTA ---
        # Hero fountain in north-central focal area (leaves wide open south cross-axis)
        item("oldtown_valais_fountain", "place_de_la_planta", -390.0, -118.0, 15.0, -0.04, 420.0),

        # Saturday market stall row along north edge of Place de la Planta
        item("oldtown_market_stall", "place_de_la_planta_market", -406.0, -142.0, -15.0, -0.02),
        item("oldtown_market_stall", "place_de_la_planta_market", -396.5, -144.8, -15.0, -0.02),
        item("oldtown_market_stall", "place_de_la_planta_market", -386.5, -147.5, -15.0, -0.02),
        item("oldtown_market_stall", "place_de_la_planta_market", -376.5, -150.2, -15.0, -0.02),
        item("oldtown_market_stall", "place_de_la_planta_market", -367.0, -153.0, -15.0, -0.02),

        # Cafe terraces framing east side of Place de la Planta
        item("oldtown_cafe_terrace_set", "place_de_la_planta_cafe", -362.0, -126.0, -105.0, -0.02),
        item("oldtown_cafe_terrace_set", "place_de_la_planta_cafe", -360.5, -117.0, -105.0, -0.02),
        item("oldtown_cafe_terrace_set", "place_de_la_planta_cafe", -359.0, -108.0, -105.0, -0.02),
        item("oldtown_cafe_terrace_set", "place_de_la_planta_cafe", -357.5, -99.0, -105.0, -0.02),

        # Stone tree planters forming civic grove framing the square
        item("oldtown_tree_planter_grate", "place_de_la_planta_grove", -410.0, -128.0, 0.0, -0.02),
        item("oldtown_tree_planter_grate", "place_de_la_planta_grove", -412.0, -112.0, 90.0, -0.02),
        item("oldtown_tree_planter_grate", "place_de_la_planta_grove", -406.0, -94.0, 0.0, -0.02),
        item("oldtown_tree_planter_grate", "place_de_la_planta_grove", -374.0, -128.0, 45.0, -0.02),
        item("oldtown_tree_planter_grate", "place_de_la_planta_grove", -372.0, -96.0, 15.0, -0.02),
        item("oldtown_tree_planter_grate", "place_de_la_planta_grove", -388.0, -90.0, 0.0, -0.02),

        # Park benches flanking the fountain & planters (cleanly spaced)
        item("oldtown_park_bench", "place_de_la_planta", -397.0, -118.0, 90.0, -0.02),
        item("oldtown_park_bench", "place_de_la_planta", -383.0, -118.0, -90.0, -0.02),
        item("oldtown_park_bench", "place_de_la_planta", -390.0, -110.5, 180.0, -0.02),
        item("oldtown_park_bench", "place_de_la_planta", -390.0, -125.5, 0.0, -0.02),
        item("oldtown_park_bench", "place_de_la_planta", -404.0, -104.0, 75.0, -0.02),
        item("oldtown_park_bench", "place_de_la_planta", -378.0, -102.0, -75.0, -0.02),

        # Wrought-iron historic lanterns illuminating Place de la Planta perimeter
        item("oldtown_wrought_iron_lantern", "place_de_la_planta", -415.0, -136.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "place_de_la_planta", -398.0, -130.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "place_de_la_planta", -364.0, -135.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "place_de_la_planta", -365.0, -90.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "place_de_la_planta", -385.0, -82.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "place_de_la_planta", -408.0, -86.0, 0.0, -0.02),

        # Stone bollards & chains protecting pedestrian edges of Planta
        item("oldtown_bollard_chain_barrier", "place_de_la_planta", -422.0, -124.0, 82.0, -0.02),
        item("oldtown_bollard_chain_barrier", "place_de_la_planta", -420.5, -114.0, 82.0, -0.02),
        item("oldtown_bollard_chain_barrier", "place_de_la_planta", -419.0, -104.0, 82.0, -0.02),
        item("oldtown_bollard_chain_barrier", "place_de_la_planta", -358.0, -142.0, -18.0, -0.02),
        item("oldtown_bollard_chain_barrier", "place_de_la_planta", -378.0, -76.0, 18.0, -0.02),

        # Brass wayfinding signposts at major corners of Planta
        item("oldtown_wayfinding_signpost", "place_de_la_planta", -356.0, -84.0, 15.0, -0.02),
        item("oldtown_wayfinding_signpost", "place_de_la_planta", -416.0, -140.0, -35.0, -0.02),

        # --- 2) RUE DE LAUSANNE (wide spine east from Planta: z ~ -72..-115) ---
        item("oldtown_wrought_iron_lantern", "rue_de_lausanne", -338.0, -72.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "rue_de_lausanne", -318.0, -78.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "rue_de_lausanne", -298.0, -85.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "rue_de_lausanne", -278.0, -91.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "rue_de_lausanne", -258.0, -98.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "rue_de_lausanne", -238.0, -104.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "rue_de_lausanne", -218.0, -110.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "rue_de_lausanne", -328.0, -64.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "rue_de_lausanne", -286.0, -76.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "rue_de_lausanne", -246.0, -89.0, 0.0, -0.02),

        item("oldtown_cafe_terrace_set", "rue_de_lausanne", -324.0, -76.5, 18.0, -0.02),
        item("oldtown_cafe_terrace_set", "rue_de_lausanne", -306.0, -82.0, 18.0, -0.02),
        item("oldtown_cafe_terrace_set", "rue_de_lausanne", -268.0, -94.0, 18.0, -0.02),
        item("oldtown_cafe_terrace_set", "rue_de_lausanne", -228.0, -107.0, 18.0, -0.02),

        item("oldtown_park_bench", "rue_de_lausanne", -312.0, -72.0, -162.0, -0.02),
        item("oldtown_park_bench", "rue_de_lausanne", -292.0, -78.0, -162.0, -0.02),
        item("oldtown_park_bench", "rue_de_lausanne", -260.0, -88.0, -162.0, -0.02),
        item("oldtown_park_bench", "rue_de_lausanne", -236.0, -95.0, -162.0, -0.02),

        item("oldtown_tree_planter_grate", "rue_de_lausanne", -332.0, -73.0, 18.0, -0.02),
        item("oldtown_tree_planter_grate", "rue_de_lausanne", -282.0, -88.0, 18.0, -0.02),
        item("oldtown_tree_planter_grate", "rue_de_lausanne", -242.0, -101.0, 18.0, -0.02),

        item("oldtown_bollard_chain_barrier", "rue_de_lausanne", -300.0, -73.0, 18.0, -0.02),
        item("oldtown_bollard_chain_barrier", "rue_de_lausanne", -254.0, -87.0, 18.0, -0.02),
        item("oldtown_wayfinding_signpost", "rue_de_lausanne", -276.0, -79.0, 20.0, -0.02),
        item("oldtown_wayfinding_signpost", "rue_de_lausanne", -214.0, -104.0, -15.0, -0.02),

        # --- 3) PLACE DE LA MAJORIE (diagonal OLD_TOWN plaza near (-69, -291)) ---
        item("oldtown_valais_fountain", "place_de_la_majorie", -96.0, -280.0, 145.0, -0.08, 420.0),
        item("oldtown_wrought_iron_lantern", "place_de_la_majorie", -104.0, -276.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "place_de_la_majorie", -86.0, -286.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "place_de_la_majorie", -74.0, -296.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "place_de_la_majorie", -114.0, -268.0, 0.0, -0.02),
        item("oldtown_park_bench", "place_de_la_majorie", -102.0, -274.0, 142.0, -0.02),
        item("oldtown_park_bench", "place_de_la_majorie", -90.0, -285.0, -38.0, -0.02),
        item("oldtown_park_bench", "place_de_la_majorie", -79.0, -292.0, -38.0, -0.02),
        item("oldtown_cafe_terrace_set", "place_de_la_majorie", -106.0, -268.0, 142.0, -0.02),
        item("oldtown_tree_planter_grate", "place_de_la_majorie", -82.0, -288.0, 38.0, -0.02),
        item("oldtown_tree_planter_grate", "place_de_la_majorie", -118.0, -262.0, 38.0, -0.02),
        item("oldtown_bollard_chain_barrier", "place_de_la_majorie", -76.0, -289.0, 38.0, -0.02),
        item("oldtown_wayfinding_signpost", "place_de_la_majorie", -88.0, -282.0, 35.0, -0.02),

        # --- 4) RUE DES CHATEAUX (cobblestone NE promenade linking Grand-Pont -> Majorie -> Valere) ---
        item("oldtown_wrought_iron_lantern", "rue_des_chateaux", -150.0, -268.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "rue_des_chateaux", -132.0, -258.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "rue_des_chateaux", -114.0, -250.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "rue_des_chateaux", -62.0, -288.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "rue_des_chateaux", -42.0, -282.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "rue_des_chateaux", -18.0, -275.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "rue_des_chateaux", 6.0, -268.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "rue_des_chateaux", 32.0, -261.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "rue_des_chateaux", 56.0, -255.0, 0.0, -0.02),

        item("oldtown_bollard_chain_barrier", "rue_des_chateaux", -142.0, -276.0, 30.0, -0.02),
        item("oldtown_bollard_chain_barrier", "rue_des_chateaux", -124.0, -267.0, 30.0, -0.02),
        item("oldtown_bollard_chain_barrier", "rue_des_chateaux", -50.0, -284.0, 15.0, -0.02),
        item("oldtown_park_bench", "rue_des_chateaux", -138.0, -263.0, 120.0, -0.02),
        item("oldtown_park_bench", "rue_des_chateaux", -64.0, -295.0, 15.0, -0.02),
        item("oldtown_park_bench", "rue_des_chateaux", 18.0, -266.0, 15.0, -0.02),
        item("oldtown_wayfinding_signpost", "rue_des_chateaux", -154.0, -282.0, 25.0, -0.02),
        item("oldtown_wayfinding_signpost", "rue_des_chateaux", 28.0, -264.0, -10.0, -0.02),
        item("oldtown_market_stall", "rue_des_chateaux", -144.0, -252.0, 28.0, -0.02),
        item("oldtown_cafe_terrace_set", "rue_des_chateaux", -130.0, -254.0, 28.0, -0.02),

        # --- 5) Secondary open Old Town courtyards (east of Rue du Grand-Pont: x ~ -135..-75, z ~ -165..-115) ---
        item("oldtown_wrought_iron_lantern", "oldtown_courtyards", -156.0, -126.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "oldtown_courtyards", -136.0, -138.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "oldtown_courtyards", -104.0, -124.0, 0.0, -0.02),
        item("oldtown_wrought_iron_lantern", "oldtown_courtyards", -82.0, -116.0, 0.0, -0.02),
        item("oldtown_park_bench", "oldtown_courtyards", -124.0, -130.0, 0.0, -0.02),
        item("oldtown_park_bench", "oldtown_courtyards", -94.0, -120.0, 180.0, -0.02),
        item("oldtown_tree_planter_grate", "oldtown_courtyards", -114.0, -128.0, 0.0, -0.02),
        item("oldtown_cafe_terrace_set", "oldtown_courtyards", -144.0, -134.0, 0.0, -0.02),
    ]

    def probe_points(c: dict) -> list[tuple[float, float]]:
        x, z, asset = c["x"], c["z"], c["asset"]
        yaw = math.radians(c["yawDeg"])
        lx, lz = math.cos(yaw), -math.sin(yaw)
        fx, fz = math.sin(yaw), math.cos(yaw)
        pts = [(x, z)]
        if asset == "oldtown_bollard_chain_barrier":
            for s in (-1.35, -0.68, 0.68, 1.35):
                pts.append((x + s * lx, z + s * lz))
        elif asset == "oldtown_valais_fountain":
            for sx in (-1.50, 0.0, 1.50):
                for sz in (-1.10, 0.0, 1.10):
                    pts.append((x + sx * lx + sz * fx, z + sx * lz + sz * fz))
        elif asset == "oldtown_cafe_terrace_set":
            for k in range(8):
                a = k * math.pi * 0.25
                pts.append((x + 1.45 * math.cos(a), z + 1.45 * math.sin(a)))
        elif asset == "oldtown_market_stall":
            for sx in (-1.40, 0.0, 1.40):
                for sz in (-0.80, 0.0, 0.80):
                    pts.append((x + sx * lx + sz * fx, z + sx * lz + sz * fz))
        elif asset == "oldtown_tree_planter_grate":
            for sx in (-1.10, 1.10):
                for sz in (-1.10, 1.10):
                    pts.append((x + sx * lx + sz * fx, z + sx * lz + sz * fz))
        elif asset == "oldtown_park_bench":
            for s in (-0.95, 0.95):
                pts.append((x + s * lx, z + s * lz))
        return pts

    def try_place(c: dict, allow_shift: bool = True):
        base_x, base_z = c["x"], c["z"]
        rad = PROP_RADIUS[c["asset"]]
        offsets = [(0.0, 0.0)]
        if allow_shift:
            for ring in (1.0, 2.0, 3.0, 4.5, 6.0):
                for k in range(8):
                    a = k * math.pi * 0.25
                    offsets.append((ring * math.cos(a), ring * math.sin(a)))

        for ox, oz in offsets:
            x, z = base_x + ox, base_z + oz
            probe_c = {**c, "x": x, "z": z}
            base = rstr.sample(x, z)
            if base is None:
                continue
            if base[1] not in (SURF_OLD_TOWN, SURF_SIDEWALK, SURF_PLAZA):
                continue
            if base[2] & CARRIAGEWAY_FEAT_MASK:
                continue
            bad = False
            for px, pz in probe_points(probe_c):
                ps = rstr.sample(px, pz)
                if ps is None or ps[1] not in (SURF_OLD_TOWN, SURF_SIDEWALK, SURF_PLAZA):
                    bad = True
                    break
                if rcga.inside_building(px, pz, 0.25):
                    bad = True
                    break
            if bad or rcga.inside_building(x, z, min(0.8, rad * 0.45)):
                continue
            # Check slope variance across footprint (avoid stairs / steep retaining edge drops)
            ys = [rstr.sample(px, pz)[0] for px, pz in probe_points(probe_c)]
            max_var = 0.65 if c["asset"] == "oldtown_valais_fountain" else (0.50 if c["asset"] in ("oldtown_cafe_terrace_set", "oldtown_market_stall") else 0.35)
            if (max(ys) - min(ys)) > max_var:
                continue
            # Clearance against existing sibling packs
            if any(math.hypot(ex - x, ez - z) < max(2.2, rad + 0.8) for ex, ez, _ in existing_pts):
                continue
            # Clearance against already accepted props in this pack
            for other in accepted:
                min_d = rad + PROP_RADIUS[other["asset"]] + 0.35
                if c["asset"] == "oldtown_wrought_iron_lantern" and other["asset"] == "oldtown_wrought_iron_lantern":
                    min_d = max(min_d, 6.0)
                if math.hypot(other["x"] - x, other["z"] - z) < min_d:
                    bad = True
                    break
            if bad:
                continue
            return True, round(x, 3), round(z, 3), base[0], base[1], (ox != 0.0 or oz != 0.0)
        return False, base_x, base_z, None, None, False

    accepted: list[dict] = []
    rejected: list[dict] = []
    SURF_NAMES = {SURF_OLD_TOWN: "OLD_TOWN", SURF_SIDEWALK: "SIDEWALK", SURF_PLAZA: "PLAZA"}
    for c in candidates:
        ok, rx, rz, gy, surf, shifted = try_place(c, allow_shift=True)
        if ok and gy is not None:
            c["x"] = rx
            c["z"] = rz
            c["groundY"] = round(gy, 3)
            c["surface"] = SURF_NAMES.get(surf, "OLD_TOWN")
            if shifted:
                c["note"] = "auto-shifted onto nearest level clearance-verified pedestrian deck"
            accepted.append(c)
        else:
            rejected.append(c)

    out_dir.mkdir(parents=True, exist_ok=True)
    out_path = out_dir / "placements.json"
    payload = {
        "version": 1,
        "zone": "oldtown_craft",
        "bounds": {"x": [-430.0, 65.0], "z": [-310.0, -55.0]},
        "notes": (
            "Deterministic streets_sion.rstr-grounded Old Town Craft Streetscape & Courtyard props "
            "across Place de la Planta, Rue de Lausanne, Place de la Majorie, Rue des Chateaux, and "
            "central Old Town courtyards. Zero RCGA building overlap, zero sibling-pack overlap, "
            "OLD_TOWN/SIDEWALK/PLAZA decks only."
        ),
        "count": len(accepted),
        "placements": accepted,
    }
    out_path.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")

    by_asset = Counter(p["asset"] for p in accepted)
    by_group = Counter(p["group"] for p in accepted)
    print(f"[PLACEMENTS] {len(accepted)} accepted, {len(rejected)} rejected -> {out_path}")
    for a, cnt in sorted(by_asset.items()):
        print(f"  asset {a:34s} {cnt}")
    for g, cnt in sorted(by_group.items()):
        print(f"  group {g:34s} {cnt}")
    for r in rejected:
        print(f"  [REJECTED] {r['asset']:32s} {r['group']:26s} ({r['x']}, {r['z']})")

    if sheet_dir is not None:
        render_verify_map(sion_dir, accepted, existing_pts, sheet_dir / "placements_verify_map.png")
    return out_path


def render_verify_map(sion_dir: Path, accepted: list[dict], existing_pts: list[tuple[float, float, str]], out_png: Path):
    from PIL import Image, ImageDraw

    X0, X1, Z0, Z1, SCALE = -440.0, 80.0, -330.0, -40.0, 2.5
    W, H = int((X1 - X0) * SCALE), int((Z1 - Z0) * SCALE)
    def w2p(x, z):
        return (int((x - X0) * SCALE), int((z - Z0) * SCALE))

    img = Image.new("RGB", (W, H), (28, 32, 36))
    draw = ImageDraw.Draw(img)
    SURF_COL = {0: (72, 76, 86), 1: (192, 168, 128), 2: (146, 152, 158), 3: (100, 100, 100), 4: (224, 208, 164)}

    raw = (sion_dir / "streets_sion.rstr").read_bytes()
    entries = [struct.unpack_from("<IIIIIII", raw, 40 + i * 28) for i in range(TILE_GRID * TILE_GRID)]
    tx0, tx1 = max(0, int((X0 + ARENA_HALF) // TILE_SIZE)), min(15, int((X1 + ARENA_HALF) // TILE_SIZE))
    tz0, tz1 = max(0, int((Z0 + ARENA_HALF) // TILE_SIZE)), min(15, int((Z1 + ARENA_HALF) // TILE_SIZE))
    for tz in range(tz0, tz1 + 1):
        for tx in range(tx0, tx1 + 1):
            off, clen, _, rv, ri, _, _ = entries[tz * TILE_GRID + tx]
            if ri < 3:
                continue
            p = zlib.decompress(raw[off:off + clen])
            ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", p, 0)
            verts = [(ox + struct.unpack_from("<h", p, 24 + i * 16)[0] * sx, oz + struct.unpack_from("<h", p, 28 + i * 16)[0] * sz, p[24 + i * 16 + 12], p[24 + i * 16 + 13]) for i in range(rv)]
            idxs = struct.unpack_from(f"<{ri}H", p, 24 + rv * 16)
            for i in range(0, ri, 3):
                v0, v1, v2 = verts[idxs[i]], verts[idxs[i + 1]], verts[idxs[i + 2]]
                if v0[3] & FEAT_OUTER_SKIRT or v0[2] == 3:
                    continue
                draw.polygon([w2p(v0[0], v0[1]), w2p(v1[0], v1[1]), w2p(v2[0], v2[1])], fill=SURF_COL.get(v0[2], (180, 90, 180)))

    for tz in range(tz0, tz1 + 1):
        for tx in range(tx0, tx1 + 1):
            fp = sion_dir / "tiles" / f"city_{tx}_{tz}.rcga"
            if not fp.exists():
                continue
            braw = fp.read_bytes()
            _, _, _, _, bcnt, _ = struct.unpack_from("<4sIIIII", braw, 0)
            bp = zlib.decompress(braw[24:])
            off, bldgs, ts = 0, [], 0
            for _ in range(bcnt):
                bid, zcnt, _ = struct.unpack_from("<HBB", bp, off)
                ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", bp, off + 4)
                fs = struct.unpack_from("<I", bp, off + 28)[0]
                bldgs.append((zcnt, (ox, oy, oz), (sx, sy, sz), fs))
                ts += zcnt
                off += 36
            slices = [struct.unpack_from("<IIII", bp, off + i * 16) for i in range(ts)]
            off += ts * 16
            for zcnt, (ox, oy, oz), (sx, sy, sz), fs in bldgs:
                for s in range(fs, fs + zcnt):
                    rvc, ric, cvc, cic = slices[s]
                    verts = [(ox + struct.unpack_from("<h", bp, off + vi * 16)[0] * sx, oz + struct.unpack_from("<h", bp, off + vi * 16 + 4)[0] * sz) for vi in range(rvc)]
                    off += rvc * 16
                    if ric >= 3:
                        idxs = struct.unpack_from(f"<{ric}H", bp, off)
                        for j in range(0, ric, 3):
                            a, b, c = verts[idxs[j]], verts[idxs[j + 1]], verts[idxs[j + 2]]
                            draw.polygon([w2p(a[0], a[1]), w2p(b[0], b[1]), w2p(c[0], c[1])], fill=(52, 46, 44))
                    off += ric * 2 + cvc * 16 + cic * 2

    # Existing sibling props (muted gray dots)
    for ex, ez, _ in existing_pts:
        if X0 <= ex <= X1 and Z0 <= ez <= Z1:
            px, py = w2p(ex, ez)
            draw.ellipse([px - 3, py - 3, px + 3, py + 3], fill=(160, 160, 170), outline=(20, 20, 20))

    COL = {
        "oldtown_valais_fountain": (0, 220, 255),
        "oldtown_wrought_iron_lantern": (255, 215, 60),
        "oldtown_cafe_terrace_set": (255, 90, 90),
        "oldtown_bollard_chain_barrier": (210, 150, 255),
        "oldtown_tree_planter_grate": (70, 220, 90),
        "oldtown_market_stall": (255, 130, 30),
        "oldtown_park_bench": (40, 160, 100),
        "oldtown_wayfinding_signpost": (255, 255, 255),
    }
    for p in accepted:
        px, py = w2p(p["x"], p["z"])
        r = 6 if p["asset"] in ("oldtown_valais_fountain", "oldtown_market_stall", "oldtown_cafe_terrace_set") else 4
        draw.ellipse([px - r, py - r, px + r, py + r], fill=COL.get(p["asset"], (255, 255, 255)), outline=(0, 0, 0))

    ly = 10
    for k, c in COL.items():
        draw.rectangle([10, ly, 22, ly + 12], fill=c, outline=(0, 0, 0))
        draw.text((28, ly), k, fill=(240, 240, 240))
        ly += 15
    draw.text((10, ly + 6), f"Total placed: {len(accepted)} (sibling packs shown in gray)", fill=(255, 255, 180))

    out_png.parent.mkdir(parents=True, exist_ok=True)
    img.save(out_png)
    print(f"[VERIFY MAP] {out_png}")


def parse_args() -> argparse.Namespace:
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else sys.argv[1:]
    ap = argparse.ArgumentParser(description="Build Sion Old Town Craft hero prop pack & placements")
    ap.add_argument("--out-dir", default=str(REPO_ROOT / "assets" / "kits" / "sion" / "props" / "oldtown_craft"))
    ap.add_argument("--sheet-dir", default="")
    ap.add_argument("--placements-only", action="store_true")
    return ap.parse_args(argv)


def main():
    args = parse_args()
    out_dir = Path(args.out_dir).resolve()
    sheet_dir = Path(args.sheet_dir).resolve() if args.sheet_dir else None
    if args.placements_only:
        generate_placements(out_dir, sheet_dir)
        return
    build_all_props_in_blender(out_dir, sheet_dir)
    generate_placements(out_dir, sheet_dir)


if __name__ == "__main__":
    main()
