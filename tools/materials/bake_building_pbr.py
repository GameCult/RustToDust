#!/usr/bin/env python3
"""
Offline Building PBR 10-layer Material Baker for RustToDust (Cut 19b-1).

Default mode fetches curated CC0 1.0 1K photogrammetry PBR scans from PolyHaven
(cached outside git in %TEMP%/building-cc0-cache), calibrates each architectural
surface to Sion's Valais linear albedo & roughness targets, packs seamless 1024x1024
{albedo,normal,ormh}.png sheets under assets/materials/building_pbr/, and writes
manifest.json + ATTRIBUTION.md.

Deterministic procedural fallback is used automatically if --procedural is passed
or if any individual network fetch fails.

ORMH channel layout (linear):
  R = Ambient Occlusion [0..1]
  G = Roughness         [0..1]
  B = Specular          [0..1]
  A = Height            [0..1] (normalized micro-relief for close POM & crevice AO)
"""

from __future__ import annotations

import argparse
import json
import math
import os
import sys
import tempfile
import urllib.request
from dataclasses import dataclass
from pathlib import Path
from typing import Dict, List, Optional, Tuple

import numpy as np
from PIL import Image


@dataclass(frozen=True)
class LayerSpec:
    index: int
    slug: str
    display_name: str
    polyhaven_ids: Tuple[str, ...]
    world_scale_m: float
    target_linear_rgb: Tuple[float, float, float]
    rough_min: float
    rough_max: float
    specular_base: float
    normal_strength: float
    height_gamma: float
    description: str


LAYERS: Tuple[LayerSpec, ...] = (
    LayerSpec(
        index=0,
        slug="00_crepis_plaster",
        display_name="Swiss Crepi Stucco Plaster",
        polyhaven_ids=("plastered_wall", "plaster_grey_04", "painted_plaster_wall"),
        world_scale_m=3.2,
        target_linear_rgb=(0.520, 0.480, 0.420),
        rough_min=0.78,
        rough_max=0.94,
        specular_base=0.40,
        normal_strength=1.05,
        height_gamma=1.0,
        description="Hand-troweled Swiss crepi lime stucco plaster for OldTown and residential walls",
    ),
    LayerSpec(
        index=1,
        slug="01_valais_moellons",
        display_name="Valais Dry-Stone & Rubble Moellons",
        polyhaven_ids=("rustic_stone_wall", "stone_wall", "rock_wall_04"),
        world_scale_m=2.6,
        target_linear_rgb=(0.170, 0.150, 0.120),
        rough_min=0.74,
        rough_max=0.96,
        specular_base=0.40,
        normal_strength=1.25,
        height_gamma=0.95,
        description="Irregular Valais alpine gneiss rubble masonry and dry-stone retaining walls",
    ),
    LayerSpec(
        index=2,
        slug="02_limestone_ashlar",
        display_name="Dressed Limestone Ashlar & Trim",
        polyhaven_ids=("stone_wall_02", "medieval_blocks_05", "castle_wall_slates"),
        world_scale_m=2.4,
        target_linear_rgb=(0.340, 0.300, 0.240),
        rough_min=0.70,
        rough_max=0.92,
        specular_base=0.42,
        normal_strength=1.15,
        height_gamma=1.0,
        description="Dressed alpine limestone ashlar for plinths, lintels, sills, quoins, and civic stonework",
    ),
    LayerSpec(
        index=3,
        slug="03_backstein_brick",
        display_name="Swiss Backstein Terracotta Brick",
        polyhaven_ids=("brick_wall_001", "red_brick_03", "brick_wall_02"),
        world_scale_m=2.0,
        target_linear_rgb=(0.360, 0.140, 0.080),
        rough_min=0.74,
        rough_max=0.95,
        specular_base=0.40,
        normal_strength=1.20,
        height_gamma=1.0,
        description="Exposed Swiss terracotta masonry brick revealed under spalled crepi plaster",
    ),
    LayerSpec(
        index=4,
        slug="04_board_concrete",
        display_name="Board-Formed Structural Concrete",
        polyhaven_ids=("concrete_wall_001", "concrete_wall_006", "concrete_wall_008"),
        world_scale_m=3.0,
        target_linear_rgb=(0.260, 0.250, 0.250),
        rough_min=0.76,
        rough_max=0.95,
        specular_base=0.42,
        normal_strength=1.05,
        height_gamma=1.0,
        description="Weathered architectural and industrial concrete slabs, bridge piers, and bunkers",
    ),
    LayerSpec(
        index=5,
        slug="05_corrugated_metal",
        display_name="Weathered Corrugated Steel Cladding",
        polyhaven_ids=("corrugated_iron", "corrugated_iron_02", "metal_plate"),
        world_scale_m=2.0,
        target_linear_rgb=(0.220, 0.240, 0.270),
        rough_min=0.34,
        rough_max=0.72,
        specular_base=0.56,
        normal_strength=1.25,
        height_gamma=1.0,
        description="Ribbed galvanized and weathered corrugated industrial steel cladding and trusses",
    ),
    LayerSpec(
        index=6,
        slug="06_clay_roof_tiles",
        display_name="Swiss Terracotta Clay Roof Tiles",
        polyhaven_ids=("clay_roof_tiles", "clay_roof_tiles_02", "roof_07"),
        world_scale_m=2.2,
        target_linear_rgb=(0.180, 0.055, 0.025),
        rough_min=0.64,
        rough_max=0.88,
        specular_base=0.44,
        normal_strength=1.20,
        height_gamma=1.0,
        description="Overlapping Swiss terracotta clay roof tuiles with weathered patina",
    ),
    LayerSpec(
        index=7,
        slug="07_slate_roof_lauzes",
        display_name="Valais Alpine Lauzes Slate Roof",
        polyhaven_ids=("roof_slates_02", "roof_slates_03", "slate_driveway"),
        world_scale_m=2.4,
        target_linear_rgb=(0.055, 0.068, 0.082),
        rough_min=0.58,
        rough_max=0.86,
        specular_base=0.48,
        normal_strength=1.20,
        height_gamma=1.0,
        description="Split Valais alpine slate lauzes roofing shingles",
    ),
    LayerSpec(
        index=8,
        slug="08_bitumen_roof",
        display_name="Bitumen & Ballast Flat Roof Membrane",
        polyhaven_ids=("asphalt_04", "asphalt_02", "roof_09"),
        world_scale_m=3.6,
        target_linear_rgb=(0.085, 0.090, 0.098),
        rough_min=0.68,
        rough_max=0.95,
        specular_base=0.38,
        normal_strength=0.95,
        height_gamma=1.0,
        description="Weathered bituminous felt and aggregate ballast flat roof membrane",
    ),
    LayerSpec(
        index=9,
        slug="09_weathered_timber",
        display_name="Weathered Timber & Painted Shutters",
        polyhaven_ids=("weathered_peeling_timber", "weathered_planks", "wood_planks_dirt", "bark_brown_02"),
        world_scale_m=1.8,
        target_linear_rgb=(0.240, 0.190, 0.140),
        rough_min=0.62,
        rough_max=0.90,
        specular_base=0.40,
        normal_strength=1.15,
        height_gamma=1.0,
        description="Aged alpine timber planks, shutter slats, and weathered structural beams",
    ),
)

MAX_TOTAL_BYTES = 38 * 1024 * 1024
USER_AGENT = "RustToDust-BuildingPbrBaker/1.0 (+https://eureka.gamecult.org)"


def srgb_to_linear(c: np.ndarray) -> np.ndarray:
    c = np.clip(c, 0.0, 1.0)
    return np.where(c <= 0.04045, c / 12.92, np.power((c + 0.055) / 1.055, 2.4))


def linear_to_srgb(c: np.ndarray) -> np.ndarray:
    c = np.clip(c, 0.0, 1.0)
    return np.where(c <= 0.0031308, c * 12.92, 1.055 * np.power(c, 1.0 / 2.4) - 0.055)


def fetch_json(url: str, timeout: float = 20.0) -> dict:
    req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        return json.loads(resp.read().decode("utf-8"))


def download_cached(url: str, dest: Path, timeout: float = 35.0) -> Path:
    dest.parent.mkdir(parents=True, exist_ok=True)
    if dest.exists() and dest.stat().st_size > 1024:
        return dest
    tmp = dest.with_suffix(dest.suffix + ".part")
    req = urllib.request.Request(url, headers={"User-Agent": USER_AGENT})
    with urllib.request.urlopen(req, timeout=timeout) as resp:
        data = resp.read()
    tmp.write_bytes(data)
    tmp.replace(dest)
    return dest


def load_resized_float(path: Path, res: int, mode: str) -> np.ndarray:
    with Image.open(path) as im:
        if mode == "L" and (im.mode.startswith("I;16") or im.mode == "I"):
            arr = np.asarray(im, dtype=np.float32)
            scale = 65535.0 if arr.max() > 255.0 else 255.0
            arr = np.clip(arr / scale, 0.0, 1.0)
            if im.size != (res, res):
                f_im = Image.fromarray(arr, mode="F").resize((res, res), Image.Resampling.LANCZOS)
                arr = np.clip(np.asarray(f_im, dtype=np.float32), 0.0, 1.0)
            return arr
        if mode == "L" and im.mode == "F":
            arr = np.clip(np.asarray(im, dtype=np.float32), 0.0, 1.0)
            if im.size != (res, res):
                f_im = Image.fromarray(arr, mode="F").resize((res, res), Image.Resampling.LANCZOS)
                arr = np.clip(np.asarray(f_im, dtype=np.float32), 0.0, 1.0)
            return arr
        im = im.convert(mode)
        if im.size != (res, res):
            im = im.resize((res, res), Image.Resampling.LANCZOS)
        arr = np.asarray(im, dtype=np.float32) / 255.0
    return arr


def try_fetch_polyhaven_layer(
    spec: LayerSpec,
    cache_dir: Path,
    res: int,
) -> Optional[Tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, Dict[str, str]]]:
    """
    Fetches Diffuse, nor_gl, arm (or AO+Rough), and Displacement at 1k from PolyHaven CC0 1.0 API.
    Returns (albedo_srgb[H,W,3], normal_rgb[H,W,3], ao[H,W], rough[H,W], height[H,W], meta).
    """
    last_exc: Optional[Exception] = None
    for ph_id in spec.polyhaven_ids:
        asset_dir = cache_dir / "polyhaven" / ph_id
        meta_cache = asset_dir / "files.json"
        try:
            if meta_cache.exists():
                files_json = json.loads(meta_cache.read_text(encoding="utf-8"))
            else:
                files_json = fetch_json(f"https://api.polyhaven.com/files/{ph_id}")
                asset_dir.mkdir(parents=True, exist_ok=True)
                meta_cache.write_text(json.dumps(files_json, indent=2), encoding="utf-8")

            def pick_1k_url(keys: Tuple[str, ...]) -> Optional[Tuple[str, str]]:
                for key in keys:
                    entry = files_json.get(key, {}).get("1k", {})
                    for ext in ("png", "jpg"):
                        if ext in entry and "url" in entry[ext]:
                            return entry[ext]["url"], ext
                return None

            diff_pick = pick_1k_url(("Diffuse", "diff", "Color"))
            nor_pick = pick_1k_url(("nor_gl", "Normal"))
            if diff_pick is None or nor_pick is None:
                raise KeyError(f"Missing Diffuse or nor_gl 1k map on '{ph_id}'")

            diff_url, diff_ext = diff_pick
            nor_url, nor_ext = nor_pick
            diff_path = download_cached(diff_url, asset_dir / f"diff_1k.{diff_ext}")
            nor_path = download_cached(nor_url, asset_dir / f"nor_gl_1k.{nor_ext}")

            albedo_srgb = load_resized_float(diff_path, res, "RGB")
            normal_rgb = load_resized_float(nor_path, res, "RGB")

            disp_pick = pick_1k_url(("Displacement", "disp", "Height"))
            if disp_pick is not None:
                disp_url, disp_ext = disp_pick
                disp_path = download_cached(disp_url, asset_dir / f"disp_1k.{disp_ext}")
                height = load_resized_float(disp_path, res, "L")
            else:
                # Derive subtle luminance-backed micro-height if PolyHaven lacks Displacement
                lum = (
                    albedo_srgb[:, :, 0] * 0.2126
                    + albedo_srgb[:, :, 1] * 0.7152
                    + albedo_srgb[:, :, 2] * 0.0722
                )
                height = np.clip(lum, 0.0, 1.0)

            arm_pick = pick_1k_url(("arm",))
            if arm_pick is not None:
                arm_url, arm_ext = arm_pick
                arm_path = download_cached(arm_url, asset_dir / f"arm_1k.{arm_ext}")
                arm = load_resized_float(arm_path, res, "RGB")
                ao = arm[:, :, 0]
                rough = arm[:, :, 1]
            else:
                rgh_pick = pick_1k_url(("Rough", "rough", "Roughness"))
                if rgh_pick is not None:
                    rgh_url, rgh_ext = rgh_pick
                    rgh_path = download_cached(rgh_url, asset_dir / f"rough_1k.{rgh_ext}")
                    rough = load_resized_float(rgh_path, res, "L")
                else:
                    rough = np.full((res, res), 0.5, dtype=np.float32)

                ao_pick = pick_1k_url(("AO", "ao"))
                if ao_pick is not None:
                    ao_url, ao_ext = ao_pick
                    ao_path = download_cached(ao_url, asset_dir / f"ao_1k.{ao_ext}")
                    ao = load_resized_float(ao_path, res, "L")
                else:
                    ao = np.clip(0.45 + 0.55 * height, 0.2, 1.0)

            meta = {
                "provider": "PolyHaven",
                "assetId": ph_id,
                "license": "CC0 1.0 Universal",
                "sourceUrl": f"https://polyhaven.com/a/{ph_id}",
                "licenseUrl": "https://creativecommons.org/publicdomain/zero/1.0/",
                "mode": "cc0_photogrammetry",
            }
            return albedo_srgb, normal_rgb, ao, rough, height, meta
        except Exception as exc:
            last_exc = exc
            continue

    print(
        f"  [WARN] PolyHaven fetch failed for {spec.slug} ({spec.polyhaven_ids}): {last_exc}",
        file=sys.stderr,
    )
    return None


# ---------------------------------------------------------------------------
# Deterministic tileable procedural fallback synthesis (zero external assets)
# ---------------------------------------------------------------------------

def _tileable_value_noise(res: int, period: int, seed: int) -> np.ndarray:
    rng = np.random.default_rng(seed)
    grid = rng.random((period, period), dtype=np.float32)
    coords = np.linspace(0.0, period, res, endpoint=False, dtype=np.float32)
    i0 = np.floor(coords).astype(np.int32) % period
    i1 = (i0 + 1) % period
    f = coords - np.floor(coords)
    u = f * f * (3.0 - 2.0 * f)
    g00 = grid[np.ix_(i0, i0)]
    g10 = grid[np.ix_(i0, i1)]
    g01 = grid[np.ix_(i1, i0)]
    g11 = grid[np.ix_(i1, i1)]
    ux = u[None, :]
    uy = u[:, None]
    return (g00 * (1.0 - ux) + g10 * ux) * (1.0 - uy) + (g01 * (1.0 - ux) + g11 * ux) * uy


def _tileable_fbm(res: int, base_period: int, octaves: int, seed: int) -> np.ndarray:
    acc = np.zeros((res, res), dtype=np.float32)
    amp = 0.5
    norm = 0.0
    for o in range(octaves):
        p = min(res // 2, base_period * (1 << o))
        acc += amp * _tileable_value_noise(res, max(2, p), seed + o * 97)
        norm += amp
        amp *= 0.5
    return acc / max(1e-6, norm)


def _tileable_voronoi(res: int, cells: int, seed: int, jitter: float = 0.80) -> Tuple[np.ndarray, np.ndarray]:
    rng = np.random.default_rng(seed)
    pts_x = (np.arange(cells)[None, :] + 0.5 + (rng.random((cells, cells)) - 0.5) * jitter).astype(np.float32)
    pts_y = (np.arange(cells)[:, None] + 0.5 + (rng.random((cells, cells)) - 0.5) * jitter).astype(np.float32)
    cell_id = rng.random((cells, cells), dtype=np.float32)

    gy, gx = np.meshgrid(
        np.linspace(0.0, cells, res, endpoint=False, dtype=np.float32),
        np.linspace(0.0, cells, res, endpoint=False, dtype=np.float32),
        indexing="ij",
    )
    ix = np.floor(gx).astype(np.int32)
    iy = np.floor(gy).astype(np.int32)

    f1 = np.full((res, res), 1e9, dtype=np.float32)
    f2 = np.full((res, res), 1e9, dtype=np.float32)
    best_id = np.zeros((res, res), dtype=np.float32)

    for dy in (-1, 0, 1):
        for dx in (-1, 0, 1):
            nx = (ix + dx) % cells
            ny = (iy + dy) % cells
            px = pts_x[ny, nx] + (ix + dx - nx)
            py = pts_y[ny, nx] + (iy + dy - ny)
            d = np.hypot(gx - px, gy - py)
            cid = cell_id[ny, nx]
            closer1 = d < f1
            f2 = np.where(closer1, f1, np.minimum(f2, d))
            f1 = np.where(closer1, d, f1)
            best_id = np.where(closer1, cid, best_id)

    edge = np.clip(f2 - f1, 0.0, 1.0)
    return edge, best_id


def _height_to_normal_gl(h: np.ndarray, strength: float) -> np.ndarray:
    dh_dx = (np.roll(h, -1, axis=1) - np.roll(h, 1, axis=1)) * 0.5 * strength
    dh_dy = (np.roll(h, -1, axis=0) - np.roll(h, 1, axis=0)) * 0.5 * strength
    nx = -dh_dx
    ny = dh_dy
    nz = np.ones_like(h)
    inv = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
    return np.stack([nx * inv * 0.5 + 0.5, ny * inv * 0.5 + 0.5, nz * inv * 0.5 + 0.5], axis=-1)


def synthesize_procedural_layer(
    spec: LayerSpec,
    res: int,
) -> Tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, np.ndarray, Dict[str, str]]:
    seed = 19200 + spec.index * 811
    fbm_lo = _tileable_fbm(res, 6, 4, seed + 1)
    fbm_hi = _tileable_fbm(res, 24, 4, seed + 17)
    y_norm, x_norm = np.meshgrid(
        np.linspace(0.0, 1.0, res, endpoint=False, dtype=np.float32),
        np.linspace(0.0, 1.0, res, endpoint=False, dtype=np.float32),
        indexing="ij",
    )

    if spec.index == 0:  # Crepis plaster
        stipple = _tileable_fbm(res, 48, 3, seed + 5)
        trowel = 0.5 + 0.5 * np.sin((x_norm * 4.0 + y_norm * 3.0 + fbm_lo * 2.5) * math.tau)
        h = np.clip(0.42 * stipple + 0.36 * fbm_hi + 0.22 * trowel, 0.0, 1.0)
        tone = 0.88 + 0.20 * (fbm_lo - 0.5) + 0.10 * (stipple - 0.5)
    elif spec.index == 1:  # Valais moellons
        edge, cid = _tileable_voronoi(res, 11, seed + 3)
        stone = np.clip(np.power(edge, 0.52), 0.0, 1.0)
        h = np.clip(0.70 * stone + 0.20 * fbm_hi + 0.10 * fbm_lo, 0.0, 1.0)
        tone = 0.68 + 0.42 * cid * (0.65 + 0.35 * stone)
    elif spec.index == 2:  # Limestone ashlar
        cols, rows = 6, 10
        row_idx = np.floor(y_norm * rows)
        gx = (x_norm * cols + 0.5 * (row_idx % 2.0)) % 1.0
        gy = (y_norm * rows) % 1.0
        bx = np.minimum(gx, 1.0 - gx)
        by = np.minimum(gy, 1.0 - gy)
        mortar = np.clip(np.minimum(bx * 18.0, by * 16.0), 0.0, 1.0)
        block_id = ((np.floor(x_norm * cols + 0.5 * (row_idx % 2.0)) * 37.0 + row_idx * 17.0) % 13.0) / 13.0
        h = np.clip(0.72 * np.power(mortar, 0.45) + 0.20 * fbm_hi + 0.08 * fbm_lo, 0.0, 1.0)
        tone = 0.80 + 0.20 * block_id + 0.16 * (mortar - 0.5)
    elif spec.index == 3:  # Backstein brick
        cols, rows = 8, 24
        row_idx = np.floor(y_norm * rows)
        gx = (x_norm * cols + 0.5 * (row_idx % 2.0)) % 1.0
        gy = (y_norm * rows) % 1.0
        bx = np.minimum(gx, 1.0 - gx)
        by = np.minimum(gy, 1.0 - gy)
        mortar = np.clip(np.minimum(bx * 14.0, by * 8.0), 0.0, 1.0)
        brick_var = ((np.floor(x_norm * cols + 0.5 * (row_idx % 2.0)) * 53.0 + row_idx * 29.0) % 19.0) / 19.0
        h = np.clip(0.76 * np.power(mortar, 0.40) + 0.24 * fbm_hi, 0.0, 1.0)
        tone = 0.72 + 0.34 * brick_var * (0.55 + 0.45 * mortar)
    elif spec.index == 4:  # Board concrete
        planks = np.clip(np.minimum((y_norm * 8.0) % 1.0, 1.0 - (y_norm * 8.0) % 1.0) * 28.0, 0.0, 1.0)
        h = np.clip(0.35 * planks + 0.40 * fbm_hi + 0.25 * fbm_lo, 0.0, 1.0)
        tone = 0.84 + 0.22 * (fbm_lo - 0.5) + 0.10 * (planks - 0.5)
    elif spec.index == 5:  # Corrugated metal
        rib = 0.5 + 0.5 * np.sin(x_norm * 18.0 * math.tau)
        h = np.clip(0.78 * rib + 0.14 * fbm_hi + 0.08 * fbm_lo, 0.0, 1.0)
        tone = 0.82 + 0.26 * rib + 0.12 * (fbm_lo - 0.5)
    elif spec.index == 6:  # Clay roof tiles
        cols, rows = 14, 10
        rib = 0.5 + 0.5 * np.cos(x_norm * cols * math.tau)
        step_v = (y_norm * rows) % 1.0
        lap = np.clip(step_v * 6.0, 0.0, 1.0)
        h = np.clip(0.45 * rib + 0.40 * lap + 0.15 * fbm_hi, 0.0, 1.0)
        tone = 0.76 + 0.28 * rib * lap + 0.14 * (fbm_lo - 0.5)
    elif spec.index == 7:  # Slate roof lauzes
        cols, rows = 8, 12
        row_idx = np.floor(y_norm * rows)
        gx = (x_norm * cols + 0.5 * (row_idx % 2.0)) % 1.0
        gy = (y_norm * rows) % 1.0
        seam = np.clip(np.minimum(np.minimum(gx, 1.0 - gx) * 18.0, gy * 10.0), 0.0, 1.0)
        h = np.clip(0.62 * seam + 0.24 * fbm_hi + 0.14 * fbm_lo, 0.0, 1.0)
        tone = 0.78 + 0.28 * seam + 0.14 * (fbm_lo - 0.5)
    elif spec.index == 8:  # Bitumen roof
        h = np.clip(0.35 * fbm_lo + 0.65 * fbm_hi, 0.0, 1.0)
        tone = 0.82 + 0.26 * (fbm_hi - 0.5)
    else:  # Weathered timber
        grain = 0.5 + 0.5 * np.sin((x_norm * 42.0 + fbm_lo * 6.0) * math.tau)
        plank = np.clip(np.minimum((x_norm * 6.0) % 1.0, 1.0 - (x_norm * 6.0) % 1.0) * 24.0, 0.0, 1.0)
        h = np.clip(0.45 * grain + 0.35 * plank + 0.20 * fbm_hi, 0.0, 1.0)
        tone = 0.78 + 0.24 * grain + 0.16 * (plank - 0.5)

    base_lin = np.array(spec.target_linear_rgb, dtype=np.float32)[None, None, :]
    alb_lin = np.clip(base_lin * tone[:, :, None], 0.004, 0.98)
    albedo_srgb = linear_to_srgb(alb_lin)
    normal_rgb = _height_to_normal_gl(h, strength=14.0 * spec.normal_strength)
    ao = np.clip(0.38 + 0.62 * np.power(h, 0.6), 0.18, 1.0)
    rough = np.clip(spec.rough_max - (spec.rough_max - spec.rough_min) * (0.65 * h + 0.35 * fbm_hi), 0.15, 0.98)

    meta = {
        "provider": "ProceduralFallback",
        "assetId": f"procedural_{spec.slug}",
        "license": "CC0 1.0 / Project Native",
        "sourceUrl": "",
        "licenseUrl": "https://creativecommons.org/publicdomain/zero/1.0/",
        "mode": "procedural_fallback",
    }
    return albedo_srgb, normal_rgb, ao, rough, h, meta


# ---------------------------------------------------------------------------
# Calibration, Seamless Enforcement & Unbiased Neutral-128 Quantization
# ---------------------------------------------------------------------------

def calibrate_albedo(albedo_srgb: np.ndarray, spec: LayerSpec) -> Tuple[np.ndarray, Tuple[float, float, float]]:
    lin = srgb_to_linear(albedo_srgb)
    src_mean = np.maximum(lin.mean(axis=(0, 1), dtype=np.float64), 1e-4)
    tgt = np.array(spec.target_linear_rgb, dtype=np.float64)
    gain = tgt / src_mean
    lum_gain = float(np.dot(tgt, [0.2126, 0.7152, 0.0722]) / max(1e-5, np.dot(src_mean, [0.2126, 0.7152, 0.0722])))
    gain = 0.78 * gain + 0.22 * lum_gain
    cal = lin * gain.astype(np.float32)[None, None, :]

    cal = np.where(cal > 0.85, 0.85 + 0.13 * np.tanh((cal - 0.85) / 0.15), cal)
    cal = np.clip(cal, 0.004, 0.985)
    cur_mean = np.maximum(cal.mean(axis=(0, 1), dtype=np.float64), 1e-4)
    cal = np.clip(cal * (tgt / cur_mean).astype(np.float32)[None, None, :], 0.004, 0.985)

    final_mean = tuple(round(float(v), 5) for v in cal.mean(axis=(0, 1), dtype=np.float64))
    return linear_to_srgb(cal), final_mean


def calibrate_normal(normal_rgb: np.ndarray, strength: float) -> np.ndarray:
    n = normal_rgb * 2.0 - 1.0
    nx = n[:, :, 0] * strength
    ny = n[:, :, 1] * strength
    nz = np.maximum(n[:, :, 2], 0.25)

    # Zero-mean tangent slope so mipmaps never bias lighting angle
    nx = nx - float(nx.mean(dtype=np.float64))
    ny = ny - float(ny.mean(dtype=np.float64))

    max_xy = 0.92
    xy_len = np.hypot(nx, ny)
    scale = np.where(xy_len > max_xy, max_xy / np.maximum(xy_len, 1e-6), 1.0)
    nx *= scale
    ny *= scale
    nz = np.sqrt(np.maximum(0.12, 1.0 - nx * nx - ny * ny))

    inv = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
    out = np.stack([nx * inv * 0.5 + 0.5, ny * inv * 0.5 + 0.5, nz * inv * 0.5 + 0.5], axis=-1)
    return np.clip(out, 0.0, 1.0)


def calibrate_ormh(
    ao: np.ndarray,
    rough: np.ndarray,
    height: np.ndarray,
    spec: LayerSpec,
) -> np.ndarray:
    lo = float(np.percentile(height, 1.0))
    hi = float(np.percentile(height, 99.0))
    if hi - lo < 1e-4:
        h_norm = np.full_like(height, 0.5)
    else:
        h_norm = np.clip((height - lo) / (hi - lo), 0.0, 1.0)
    h_norm = np.clip(0.04 + 0.92 * np.power(h_norm, spec.height_gamma), 0.02, 0.98)

    ao_clean = np.clip(ao * (0.78 + 0.22 * h_norm), 0.16, 1.0)

    r_lo = float(np.percentile(rough, 2.0))
    r_hi = float(np.percentile(rough, 98.0))
    if r_hi - r_lo < 1e-4:
        r_unit = np.full_like(rough, 0.5)
    else:
        r_unit = np.clip((rough - r_lo) / (r_hi - r_lo), 0.0, 1.0)

    r_cal = spec.rough_min + (spec.rough_max - spec.rough_min) * r_unit
    spec_ch = np.full_like(h_norm, spec.specular_base)
    return np.stack([ao_clean, np.clip(r_cal, 0.14, 0.98), spec_ch, h_norm], axis=-1)


def enforce_exact_wrap_seam(arr: np.ndarray) -> np.ndarray:
    """
    Guarantees both smooth periodic wrap continuity AND exact border equality
    (col[0] == col[-1], row[0] == row[-1]) so max_seam_diff == 0.
    """
    out = arr.copy()
    w = 4
    for i in range(w):
        t = 0.5 * (1.0 - i / float(w))
        left = out[:, i].copy()
        right = out[:, -(i + 1)].copy()
        out[:, i] = left * (1.0 - t) + right * t
        out[:, -(i + 1)] = right * (1.0 - t) + left * t
    for i in range(w):
        t = 0.5 * (1.0 - i / float(w))
        top = out[i, :].copy()
        bot = out[-(i + 1), :].copy()
        out[i, :] = top * (1.0 - t) + bot * t
        out[-(i + 1), :] = bot * (1.0 - t) + top * t

    edge_x = 0.5 * (out[:, 0] + out[:, -1])
    out[:, 0] = edge_x
    out[:, -1] = edge_x
    edge_y = 0.5 * (out[0, :] + out[-1, :])
    out[0, :] = edge_y
    out[-1, :] = edge_y
    return out


def to_u8_quantized(arr: np.ndarray, lsb_mask: int = 0xFF, center_128: bool = False) -> np.ndarray:
    """
    Quantize [0..1] float array to uint8 using nearest-step rounding (zero truncation bias).
    When center_128=True (tangent normal XY), 0.5 maps symmetrically to exact neutral 128.
    """
    if lsb_mask == 0xFF:
        return np.clip(np.rint(arr * 255.0), 0.0, 255.0).astype(np.uint8)
    step = float(256 - lsb_mask)
    if center_128:
        scaled = arr * 256.0
        q = np.rint(scaled / step) * step
        return np.clip(q, 0.0, 256.0 - step).astype(np.uint8)
    scaled = arr * 255.0
    q = np.rint(scaled / step) * step
    return np.clip(q, 0.0, 255.0).astype(np.uint8)


def save_png(u8: np.ndarray, path: Path, mode: str) -> int:
    img = Image.fromarray(u8, mode=mode)
    img.save(path, format="PNG", optimize=True, compress_level=9)
    return path.stat().st_size


def verify_layer_outputs(slug: str, alb_u8: np.ndarray, nor_u8: np.ndarray, ormh_u8: np.ndarray) -> None:
    for name, arr in (("albedo", alb_u8), ("normal", nor_u8), ("ormh", ormh_u8)):
        seam_x = int(np.max(np.abs(arr[:, 0].astype(np.int16) - arr[:, -1].astype(np.int16))))
        seam_y = int(np.max(np.abs(arr[0, :].astype(np.int16) - arr[-1, :].astype(np.int16))))
        if seam_x != 0 or seam_y != 0:
            raise AssertionError(f"{slug}_{name}: seam diff nonzero (x={seam_x}, y={seam_y})")

    nz_min = float(nor_u8[:, :, 2].min()) / 255.0 * 2.0 - 1.0
    if nz_min <= 0.25:
        raise AssertionError(f"{slug}_normal: min normal.z={nz_min:.3f} <= 0.25")
    nx_mean = float(nor_u8[:, :, 0].mean()) / 255.0
    ny_mean = float(nor_u8[:, :, 1].mean()) / 255.0
    if abs(nx_mean - 0.5) > 0.004 or abs(ny_mean - 0.5) > 0.004:
        raise AssertionError(
            f"{slug}_normal: tangent mean drifted ({nx_mean:.4f}, {ny_mean:.4f}); expected [0.496, 0.504]"
        )


def verify_existing_dir(out_dir: Path) -> int:
    manifest_path = out_dir / "manifest.json"
    attr_path = out_dir / "ATTRIBUTION.md"
    if not manifest_path.exists() or not attr_path.exists():
        raise FileNotFoundError(f"Missing manifest.json or ATTRIBUTION.md in {out_dir}")
    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    layers = manifest.get("layers", [])
    if len(layers) != len(LAYERS):
        raise AssertionError(f"Expected {len(LAYERS)} layers, got {len(layers)}")
    res = int(manifest["resolution"])
    total_bytes = 0
    for rec in layers:
        slug = rec["slug"]
        files = rec["files"]
        alb_u8 = np.asarray(Image.open(out_dir / files["albedo"]).convert("RGB"), dtype=np.uint8)
        nor_u8 = np.asarray(Image.open(out_dir / files["normal"]).convert("RGB"), dtype=np.uint8)
        ormh_u8 = np.asarray(Image.open(out_dir / files["ormh"]).convert("RGBA"), dtype=np.uint8)
        if alb_u8.shape[:2] != (res, res) or nor_u8.shape[:2] != (res, res) or ormh_u8.shape[:2] != (res, res):
            raise AssertionError(f"{slug}: unexpected image dimensions")
        verify_layer_outputs(slug, alb_u8, nor_u8, ormh_u8)
        for fn in (files["albedo"], files["normal"], files["ormh"]):
            total_bytes += (out_dir / fn).stat().st_size
    if total_bytes > MAX_TOTAL_BYTES:
        raise AssertionError(f"Total PNG size {total_bytes / (1024*1024):.2f} MiB exceeds {MAX_TOTAL_BYTES / (1024*1024):.0f} MiB")
    print(f"[bake_building_pbr] CHECK OK: {len(layers)}x{res}x{res}, {total_bytes / (1024*1024):.2f} MiB")
    return 0


def write_attribution(out_dir: Path, layer_records: List[dict]) -> None:
    lines = [
        "# Building PBR Material Attribution (Cut 19b-1)",
        "",
        "All photographic base scans used to bake `assets/materials/building_pbr/` are dedicated",
        "to the public domain under **CC0 1.0 Universal** (`https://creativecommons.org/publicdomain/zero/1.0/`).",
        "Each material was color-calibrated to Sion (Valais, Switzerland) architectural linear targets,",
        "normalized for seamless wrapping with unbiased neutral-128 tangent normals, and packed into",
        "`albedo`, `normal` (OpenGL tangent), and `ormh` (`R=AO, G=Roughness, B=Specular, A=Height`)",
        "`1024x1024` textures by `tools/materials/bake_building_pbr.py`.",
        "",
        "| Layer | Slug | Provider | Source Asset ID | License | Source URL |",
        "|---:|---|---|---|---|---|",
    ]
    for rec in layer_records:
        prov = rec["provenance"]
        url_cell = f"<{prov['sourceUrl']}>" if prov.get("sourceUrl") else "N/A (Procedural)"
        lines.append(
            f"| {rec['index']} | `{rec['slug']}` | {prov['provider']} | `{prov['assetId']}` "
            f"| [{prov['license']}]({prov['licenseUrl']}) | {url_cell} |"
        )
    lines.append("")
    (out_dir / "ATTRIBUTION.md").write_text("\n".join(lines), encoding="utf-8")


def main() -> int:
    parser = argparse.ArgumentParser(description="Bake 10-layer seamless 1024x1024 building PBR textures.")
    parser.add_argument("--res", type=int, default=1024, help="Output square texture resolution (default: 1024)")
    parser.add_argument(
        "--out-dir",
        type=Path,
        default=Path(__file__).resolve().parents[2] / "assets" / "materials" / "building_pbr",
        help="Output directory for PNGs, manifest.json, and ATTRIBUTION.md",
    )
    parser.add_argument(
        "--cache-dir",
        type=Path,
        default=Path(os.environ.get("TEMP", tempfile.gettempdir())) / "building-cc0-cache",
        help="External cache directory outside git for downloaded CC0 1.0 scans",
    )
    parser.add_argument(
        "--procedural",
        action="store_true",
        help="Force deterministic procedural synthesis without network fetches",
    )
    parser.add_argument(
        "--check",
        action="store_true",
        help="Verify existing output directory (seamless seams, neutral-128 normal means, size cap) without re-baking",
    )
    args = parser.parse_args()

    out_dir: Path = args.out_dir
    if args.check:
        return verify_existing_dir(out_dir)

    out_dir.mkdir(parents=True, exist_ok=True)
    res: int = args.res

    baked_layers: List[Tuple[LayerSpec, np.ndarray, np.ndarray, np.ndarray, Tuple[float, float, float], Dict[str, str]]] = []

    print(f"[bake_building_pbr] Baking {len(LAYERS)} layers @ {res}x{res} -> {out_dir}")
    for spec in LAYERS:
        fetched = None if args.procedural else try_fetch_polyhaven_layer(spec, args.cache_dir, res)
        if fetched is None:
            alb_raw, nor_raw, ao_raw, rgh_raw, h_raw, prov = synthesize_procedural_layer(spec, res)
        else:
            alb_raw, nor_raw, ao_raw, rgh_raw, h_raw, prov = fetched

        alb_cal, mean_lin = calibrate_albedo(alb_raw, spec)
        nor_cal = calibrate_normal(nor_raw, spec.normal_strength)
        ormh_cal = calibrate_ormh(ao_raw, rgh_raw, h_raw, spec)

        alb_cal = enforce_exact_wrap_seam(alb_cal)
        nor_cal = enforce_exact_wrap_seam(nor_cal)
        ormh_cal = enforce_exact_wrap_seam(ormh_cal)

        # Re-normalize normal vectors after edge midpoint average so length == 1.0
        nvec = nor_cal * 2.0 - 1.0
        nlen = np.sqrt(np.sum(nvec * nvec, axis=-1, keepdims=True) + 1e-8)
        nor_cal = np.clip((nvec / nlen) * 0.5 + 0.5, 0.0, 1.0)
        # Re-center tangent XY after re-normalization so neutral mean stays strictly within +-0.004
        nx_c = (nor_cal[:, :, 0] - 0.5) - float((nor_cal[:, :, 0] - 0.5).mean(dtype=np.float64))
        ny_c = (nor_cal[:, :, 1] - 0.5) - float((nor_cal[:, :, 1] - 0.5).mean(dtype=np.float64))
        nx_c = np.clip(nx_c, -0.46, 0.46)
        ny_c = np.clip(ny_c, -0.46, 0.46)
        nz_c = np.sqrt(np.maximum(0.12, 1.0 - (nx_c * 2.0) ** 2 - (ny_c * 2.0) ** 2))
        nor_cal = np.stack([nx_c + 0.5, ny_c + 0.5, nz_c * 0.5 + 0.5], axis=-1)
        nor_cal = np.clip(nor_cal, 0.0, 1.0)
        nor_cal[:, -1] = nor_cal[:, 0]
        nor_cal[-1, :] = nor_cal[0, :]

        baked_layers.append((spec, alb_cal, nor_cal, ormh_cal, mean_lin, prov))
        print(f"  [{spec.index}] {spec.slug:22s} source={prov['provider']}:{prov['assetId']:24s} meanLin={mean_lin}")

    schedule = (
        ("alb6_nor6_ormh6_nz4", 0xFC, 0xFC, 0xFC, 0xF0),
        ("alb5_nor6_ormh6_nz4", 0xF8, 0xFC, 0xFC, 0xF0),
        ("alb5_nor5_ormh6_nz4", 0xF8, 0xF8, 0xFC, 0xF0),
        ("alb5_nor5_ormh5_nz4", 0xF8, 0xF8, 0xF8, 0xF0),
        ("alb5_nor5_ormh5_nz3", 0xF8, 0xF8, 0xF8, 0xE0),
    )
    chosen_label = schedule[0][0]
    total_bytes = 0
    for label, alb_mask, nor_mask, ormh_mask, nz_mask in schedule:
        chosen_label = label
        total_bytes = 0
        for spec, alb_cal, nor_cal, ormh_cal, _, _ in baked_layers:
            alb_u8 = to_u8_quantized(alb_cal, alb_mask)
            nor_u8 = np.empty_like(alb_u8)
            nor_u8[:, :, 0] = to_u8_quantized(nor_cal[:, :, 0], nor_mask, center_128=True)
            nor_u8[:, :, 1] = to_u8_quantized(nor_cal[:, :, 1], nor_mask, center_128=True)
            nor_u8[:, :, 2] = np.maximum(to_u8_quantized(nor_cal[:, :, 2], nz_mask), 168)
            ormh_u8 = to_u8_quantized(ormh_cal, ormh_mask)
            verify_layer_outputs(spec.slug, alb_u8, nor_u8, ormh_u8)

            total_bytes += save_png(alb_u8, out_dir / f"{spec.slug}_albedo.png", "RGB")
            total_bytes += save_png(nor_u8, out_dir / f"{spec.slug}_normal.png", "RGB")
            total_bytes += save_png(ormh_u8, out_dir / f"{spec.slug}_ormh.png", "RGBA")

        mb = total_bytes / (1024 * 1024)
        print(f"  [pack] {label:20s} -> total PNG size = {mb:.2f} MiB (budget <= {MAX_TOTAL_BYTES / (1024*1024):.0f} MiB)")
        if total_bytes <= MAX_TOTAL_BYTES - 256 * 1024:
            break

    if total_bytes > MAX_TOTAL_BYTES:
        raise RuntimeError(
            f"Baked building PBR size {total_bytes / (1024*1024):.2f} MiB exceeds {MAX_TOTAL_BYTES / (1024*1024):.0f} MiB budget!"
        )

    layer_records = []
    for spec, _, _, _, mean_lin, prov in baked_layers:
        layer_records.append(
            {
                "index": spec.index,
                "slug": spec.slug,
                "displayName": spec.display_name,
                "worldScaleM": spec.world_scale_m,
                "meanLinearRgb": list(mean_lin),
                "files": {
                    "albedo": f"{spec.slug}_albedo.png",
                    "normal": f"{spec.slug}_normal.png",
                    "ormh": f"{spec.slug}_ormh.png",
                },
                "provenance": prov,
            }
        )

    manifest = {
        "version": 1,
        "resolution": res,
        "normalConvention": "opengl_tangent_plus_x_right_plus_y_up",
        "ormhChannels": ["ao", "roughness", "specular", "height"],
        "lsbMask": chosen_label,
        "totalPngBytes": total_bytes,
        "layers": layer_records,
    }
    (out_dir / "manifest.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    write_attribution(out_dir, layer_records)

    dir_bytes = sum(p.stat().st_size for p in out_dir.iterdir() if p.is_file())
    print(f"[bake_building_pbr] OK: {len(layer_records)} layers verified, total dir = {dir_bytes / (1024*1024):.2f} MiB")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
