#!/usr/bin/env python3
"""
Offline Terrain PBR 8-layer Material Baker for RustToDust (Cut 19a-1).

Default mode fetches curated CC0 1.0 1K photogrammetry PBR scans from PolyHaven
(cached outside git in %TEMP%/terrain-cc0-cache), calibrates each biome to Sion's
Valais linear albedo & roughness targets, packs seamless 1024x1024 {albedo,normal,ormh}.png
sheets under assets/materials/terrain_pbr/, and writes manifest.json + ATTRIBUTION.md.

Deterministic procedural fallback is used automatically if --procedural is passed
or if any individual network fetch fails.

ORMH channel layout (linear):
  R = Ambient Occlusion [0..1]
  G = Roughness         [0..1]
  B = Specular          [0..1] (0.50 dielectric baseline; damp shingle slightly elevated)
  A = Height            [0..1] (normalized micro-relief for height-blend, POM & 0.5m disp)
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
    polyhaven_id: str
    world_scale_m: float
    disp_amplitude_m: float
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
        slug="00_valais_cliff",
        display_name="Valais Limestone & Schist Cliff",
        polyhaven_id="cliff_side",
        world_scale_m=4.2,
        disp_amplitude_m=0.14,
        target_linear_rgb=(0.140, 0.132, 0.118),
        rough_min=0.72,
        rough_max=0.96,
        specular_base=0.42,
        normal_strength=1.25,
        height_gamma=1.0,
        description="Stratified Valais limestone/schist cliff face with crisp fracture planes",
    ),
    LayerSpec(
        index=1,
        slug="01_alpine_turf",
        display_name="Alpine Meadow Turf",
        polyhaven_id="grass_ground",
        world_scale_m=3.2,
        disp_amplitude_m=0.06,
        target_linear_rgb=(0.085, 0.145, 0.036),
        rough_min=0.74,
        rough_max=0.95,
        specular_base=0.34,
        normal_strength=1.10,
        height_gamma=0.95,
        description="Fibrous Valais fescue meadow turf over dark humic root thatch",
    ),
    LayerSpec(
        index=2,
        slug="02_scree_rubble",
        display_name="Limestone Scree & Combat Rubble",
        polyhaven_id="gravel_stones",
        world_scale_m=2.8,
        disp_amplitude_m=0.14,
        target_linear_rgb=(0.175, 0.165, 0.148),
        rough_min=0.74,
        rough_max=0.96,
        specular_base=0.40,
        normal_strength=1.20,
        height_gamma=0.92,
        description="Angular broken limestone talus clasts and dusty crater fines",
    ),
    LayerSpec(
        index=3,
        slug="03_urban_paver",
        display_name="Dressed Granite Courtyard Pavers",
        polyhaven_id="cobblestone_pavement",
        world_scale_m=2.6,
        disp_amplitude_m=0.0,
        target_linear_rgb=(0.220, 0.212, 0.198),
        rough_min=0.62,
        rough_max=0.88,
        specular_base=0.46,
        normal_strength=1.15,
        height_gamma=1.05,
        description="Coursed European granite cobbles with recessed sandy joints",
    ),
    LayerSpec(
        index=4,
        slug="04_asphalt",
        display_name="Swiss Crushed-Basalt Asphalt",
        polyhaven_id="asphalt_04",
        world_scale_m=3.0,
        disp_amplitude_m=0.0,
        target_linear_rgb=(0.058, 0.060, 0.066),
        rough_min=0.58,
        rough_max=0.86,
        specular_base=0.48,
        normal_strength=0.90,
        height_gamma=1.0,
        description="Fine crushed-basalt road aggregate with subtle traffic wear",
    ),
    LayerSpec(
        index=5,
        slug="05_river_shingle",
        display_name="Wet Rhone River Shingle",
        polyhaven_id="river_small_rocks",
        world_scale_m=2.4,
        disp_amplitude_m=0.05,
        target_linear_rgb=(0.148, 0.138, 0.122),
        rough_min=0.22,
        rough_max=0.76,
        specular_base=0.56,
        normal_strength=1.15,
        height_gamma=1.0,
        description="Rounded alluvial cobbles over damp low-roughness river silt",
    ),
    LayerSpec(
        index=6,
        slug="06_alpine_snow",
        display_name="Granular Alpine Firn Snow",
        polyhaven_id="snow_02",
        world_scale_m=4.0,
        disp_amplitude_m=0.06,
        target_linear_rgb=(0.760, 0.810, 0.870),
        rough_min=0.46,
        rough_max=0.78,
        specular_base=0.52,
        normal_strength=0.95,
        height_gamma=1.0,
        description="Wind-worked granular alpine firn crystals and sastrugi",
    ),
    LayerSpec(
        index=7,
        slug="07_desert_sand",
        display_name="Saharan Rippled Sand",
        polyhaven_id="sand_01",
        world_scale_m=3.6,
        disp_amplitude_m=0.09,
        target_linear_rgb=(0.415, 0.205, 0.075),
        rough_min=0.78,
        rough_max=0.95,
        specular_base=0.38,
        normal_strength=1.15,
        height_gamma=1.0,
        description="Aeolian asymmetric wind-rippled sand with fine ironstone grit",
    ),
)

MAX_TOTAL_BYTES = 28 * 1024 * 1024
USER_AGENT = "RustToDust-TerrainPbrBaker/1.0 (+https://eureka.gamecult.org)"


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
    asset_dir = cache_dir / "polyhaven" / spec.polyhaven_id
    meta_cache = asset_dir / "files.json"
    try:
        if meta_cache.exists():
            files_json = json.loads(meta_cache.read_text(encoding="utf-8"))
        else:
            files_json = fetch_json(f"https://api.polyhaven.com/files/{spec.polyhaven_id}")
            asset_dir.mkdir(parents=True, exist_ok=True)
            meta_cache.write_text(json.dumps(files_json, indent=2), encoding="utf-8")

        def pick_1k_url(key: str) -> Tuple[str, str]:
            entry = files_json.get(key, {}).get("1k", {})
            # Prefer PNG for lossless precision; fallback to JPG
            for ext in ("png", "jpg"):
                if ext in entry and "url" in entry[ext]:
                    return entry[ext]["url"], ext
            raise KeyError(f"Missing 1k png/jpg for map '{key}' on '{spec.polyhaven_id}'")

        diff_url, diff_ext = pick_1k_url("Diffuse")
        nor_url, nor_ext = pick_1k_url("nor_gl")
        disp_url, disp_ext = pick_1k_url("Displacement")

        diff_path = download_cached(diff_url, asset_dir / f"diff_1k.{diff_ext}")
        nor_path = download_cached(nor_url, asset_dir / f"nor_gl_1k.{nor_ext}")
        disp_path = download_cached(disp_url, asset_dir / f"disp_1k.{disp_ext}")

        albedo_srgb = load_resized_float(diff_path, res, "RGB")
        normal_rgb = load_resized_float(nor_path, res, "RGB")
        height = load_resized_float(disp_path, res, "L")

        if "arm" in files_json and "1k" in files_json["arm"]:
            arm_url, arm_ext = pick_1k_url("arm")
            arm_path = download_cached(arm_url, asset_dir / f"arm_1k.{arm_ext}")
            arm = load_resized_float(arm_path, res, "RGB")
            ao = arm[:, :, 0]
            rough = arm[:, :, 1]
        else:
            ao_url, ao_ext = pick_1k_url("AO")
            rgh_url, rgh_ext = pick_1k_url("Rough")
            ao_path = download_cached(ao_url, asset_dir / f"ao_1k.{ao_ext}")
            rgh_path = download_cached(rgh_url, asset_dir / f"rough_1k.{rgh_ext}")
            ao = load_resized_float(ao_path, res, "L")
            rough = load_resized_float(rgh_path, res, "L")

        meta = {
            "provider": "PolyHaven",
            "assetId": spec.polyhaven_id,
            "license": "CC0 1.0 Universal",
            "sourceUrl": f"https://polyhaven.com/a/{spec.polyhaven_id}",
            "licenseUrl": "https://creativecommons.org/publicdomain/zero/1.0/",
            "mode": "cc0_photogrammetry",
        }
        return albedo_srgb, normal_rgb, ao, rough, height, meta
    except Exception as exc:
        print(f"  [WARN] PolyHaven fetch failed for {spec.slug} ({spec.polyhaven_id}): {exc}", file=sys.stderr)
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


def _tileable_voronoi(res: int, cells: int, seed: int, jitter: float = 0.82) -> Tuple[np.ndarray, np.ndarray]:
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
    # Periodic central differences; OpenGL convention (+X right, +Y up = -row)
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
    seed = 19100 + spec.index * 733
    fbm_lo = _tileable_fbm(res, 6, 4, seed + 1)
    fbm_hi = _tileable_fbm(res, 24, 4, seed + 17)
    y_norm, x_norm = np.meshgrid(
        np.linspace(0.0, 1.0, res, endpoint=False, dtype=np.float32),
        np.linspace(0.0, 1.0, res, endpoint=False, dtype=np.float32),
        indexing="ij",
    )

    if spec.index == 0:  # Valais cliff
        edge, cid = _tileable_voronoi(res, 10, seed + 3)
        strata = 0.5 + 0.5 * np.sin((y_norm * 14.0 + fbm_lo * 2.4) * math.tau)
        h = np.clip(0.45 * np.power(edge, 0.6) + 0.30 * strata + 0.25 * fbm_hi, 0.0, 1.0)
        tone = 0.72 + 0.28 * cid + 0.18 * (h - 0.5)
    elif spec.index == 1:  # Alpine turf
        blade_a = _tileable_fbm(res, 32, 3, seed + 5)
        blade_b = _tileable_fbm(res, 12, 4, seed + 9)
        h = np.clip(0.55 * blade_a + 0.35 * blade_b + 0.10 * fbm_lo, 0.0, 1.0)
        tone = 0.65 + 0.45 * h
    elif spec.index == 2:  # Scree rubble
        edge1, cid1 = _tileable_voronoi(res, 14, seed + 11)
        edge2, _ = _tileable_voronoi(res, 28, seed + 13)
        h = np.clip(0.55 * np.power(edge1, 0.55) + 0.28 * np.power(edge2, 0.65) + 0.17 * fbm_hi, 0.0, 1.0)
        tone = 0.70 + 0.35 * cid1 + 0.15 * (fbm_hi - 0.5)
    elif spec.index == 3:  # Urban paver
        cols, rows = 10, 16
        gx = (x_norm * cols + 0.5 * (np.floor(y_norm * rows) % 2.0)) % 1.0
        gy = (y_norm * rows) % 1.0
        bx = np.minimum(gx, 1.0 - gx)
        by = np.minimum(gy, 1.0 - gy)
        mortar = np.clip(np.minimum(bx * 10.0, by * 10.0), 0.0, 1.0)
        h = np.clip(0.75 * np.power(mortar, 0.45) + 0.25 * fbm_hi, 0.0, 1.0)
        tone = 0.80 + 0.25 * mortar + 0.12 * (fbm_lo - 0.5)
    elif spec.index == 4:  # Asphalt
        h = np.clip(0.35 * fbm_lo + 0.65 * fbm_hi, 0.0, 1.0)
        tone = 0.85 + 0.25 * (fbm_hi - 0.5)
    elif spec.index == 5:  # River shingle
        edge, cid = _tileable_voronoi(res, 18, seed + 23)
        pebble = np.clip(np.power(edge, 0.45), 0.0, 1.0)
        h = np.clip(0.78 * pebble + 0.22 * fbm_hi, 0.0, 1.0)
        tone = 0.72 + 0.36 * cid
    elif spec.index == 6:  # Alpine snow
        sastrugi = 0.5 + 0.5 * np.sin((x_norm * 5.0 + y_norm * 2.0 + fbm_lo * 1.6) * math.tau)
        h = np.clip(0.55 * sastrugi + 0.30 * fbm_lo + 0.15 * fbm_hi, 0.0, 1.0)
        tone = 0.90 + 0.14 * (h - 0.5)
    else:  # Desert sand
        ripple = 0.5 + 0.5 * np.sin((x_norm * 16.0 + y_norm * 4.0 + fbm_lo * 2.0) * math.tau)
        ripple = np.power(ripple, 1.35)
        h = np.clip(0.62 * ripple + 0.23 * fbm_lo + 0.15 * fbm_hi, 0.0, 1.0)
        tone = 0.86 + 0.22 * (h - 0.5)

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
# Calibration, Seamless Enforcement & Packing
# ---------------------------------------------------------------------------

def calibrate_albedo(albedo_srgb: np.ndarray, spec: LayerSpec) -> Tuple[np.ndarray, Tuple[float, float, float]]:
    lin = srgb_to_linear(albedo_srgb)
    # Match mean linear RGB to Valais palette target while preserving micro-contrast
    src_mean = np.maximum(lin.mean(axis=(0, 1), dtype=np.float64), 1e-4)
    tgt = np.array(spec.target_linear_rgb, dtype=np.float64)
    gain = tgt / src_mean
    # Gentle saturation clamp so strong photogrammetry color shifts stay realistic
    lum_gain = float(np.dot(tgt, [0.2126, 0.7152, 0.0722]) / max(1e-5, np.dot(src_mean, [0.2126, 0.7152, 0.0722])))
    gain = 0.78 * gain + 0.22 * lum_gain
    cal = lin * gain.astype(np.float32)[None, None, :]

    # Re-center exact per-channel mean after soft-shoulder highlight protection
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

    # Clamp steep spikes so normal.z stays strictly > 0.30 everywhere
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
    # Normalize height to crisp [0.04..0.96] dynamic range using robust 1st..99th percentiles
    lo = float(np.percentile(height, 1.0))
    hi = float(np.percentile(height, 99.0))
    if hi - lo < 1e-4:
        h_norm = np.full_like(height, 0.5)
    else:
        h_norm = np.clip((height - lo) / (hi - lo), 0.0, 1.0)
    h_norm = np.clip(0.04 + 0.92 * np.power(h_norm, spec.height_gamma), 0.02, 0.98)

    # AO combines photogrammetry AO with crevice cavity darkening from height lows
    ao_clean = np.clip(ao * (0.78 + 0.22 * h_norm), 0.16, 1.0)

    # Calibrate roughness to biome range
    r_lo = float(np.percentile(rough, 2.0))
    r_hi = float(np.percentile(rough, 98.0))
    if r_hi - r_lo < 1e-4:
        r_unit = np.full_like(rough, 0.5)
    else:
        r_unit = np.clip((rough - r_lo) / (r_hi - r_lo), 0.0, 1.0)

    if spec.index == 5:
        # Wet Rhone river shingle: silt troughs (low height) are damp & glossy; stone tops rougher
        r_cal = spec.rough_min + (spec.rough_max - spec.rough_min) * np.clip(0.55 * h_norm + 0.45 * r_unit, 0.0, 1.0)
        spec_ch = np.clip(spec.specular_base + 0.18 * (1.0 - h_norm), 0.35, 0.80)
    else:
        r_cal = spec.rough_min + (spec.rough_max - spec.rough_min) * r_unit
        spec_ch = np.full_like(h_norm, spec.specular_base)

    return np.stack([ao_clean, np.clip(r_cal, 0.14, 0.98), spec_ch, h_norm], axis=-1)


def enforce_exact_wrap_seam(arr: np.ndarray) -> np.ndarray:
    """
    Guarantees both smooth periodic wrap continuity AND exact border equality
    (col[0] == col[-1], row[0] == row[-1]) so max_seam_diff == 0.
    """
    out = arr.copy()
    # Gentle 4-pixel periodic feather only near the wrap boundary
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

    # Exact edge identity (0 seam delta across x=0/W-1 and y=0/H-1)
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
        raise AssertionError(f"{slug}_normal: tangent mean drifted ({nx_mean:.4f}, {ny_mean:.4f}); expected [0.496, 0.504]")


def write_attribution(out_dir: Path, layer_records: List[dict]) -> None:
    lines = [
        "# Terrain PBR Material Attribution (Cut 19a-1)",
        "",
        "All photographic base scans used to bake `assets/materials/terrain_pbr/` are dedicated",
        "to the public domain under **CC0 1.0 Universal** (`https://creativecommons.org/publicdomain/zero/1.0/`).",
        "Each material was color-calibrated to Sion (Valais, Switzerland) physical linear targets,",
        "normalized for seamless wrapping, and packed into `albedo`, `normal` (OpenGL tangent),",
        "and `ormh` (`R=AO, G=Roughness, B=Specular, A=Height`) `1024x1024` textures by",
        "`tools/materials/bake_terrain_pbr.py`.",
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
    parser = argparse.ArgumentParser(description="Bake 8-layer seamless 1024x1024 terrain PBR textures.")
    parser.add_argument("--res", type=int, default=1024, help="Output square texture resolution (default: 1024)")
    parser.add_argument(
        "--out-dir",
        type=Path,
        default=Path(__file__).resolve().parents[2] / "assets" / "materials" / "terrain_pbr",
        help="Output directory for PNGs, manifest.json, and ATTRIBUTION.md",
    )
    parser.add_argument(
        "--cache-dir",
        type=Path,
        default=Path(os.environ.get("TEMP", tempfile.gettempdir())) / "terrain-cc0-cache",
        help="External cache directory outside git for downloaded CC0 1.0 scans",
    )
    parser.add_argument(
        "--procedural",
        action="store_true",
        help="Force deterministic procedural synthesis without network fetches",
    )
    args = parser.parse_args()

    out_dir: Path = args.out_dir
    out_dir.mkdir(parents=True, exist_ok=True)
    res: int = args.res

    # Bake float arrays first so we can apply lossless-to-BC3/BC5 LSB quantization only if needed for <= 28 MiB cap
    baked_layers: List[Tuple[LayerSpec, np.ndarray, np.ndarray, np.ndarray, Tuple[float, float, float], Dict[str, str]]] = []

    print(f"[bake_terrain_pbr] Baking {len(LAYERS)} layers @ {res}x{res} -> {out_dir}")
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
        # Re-lock exact border identity on normal after normalize
        nor_cal[:, -1] = nor_cal[:, 0]
        nor_cal[-1, :] = nor_cal[0, :]

        baked_layers.append((spec, alb_cal, nor_cal, ormh_cal, mean_lin, prov))
        print(f"  [{spec.index}] {spec.slug:18s} source={prov['provider']}:{prov['assetId']:22s} meanLin={mean_lin}")

    # Progressive LSB mask schedule to fit cleanly inside the 28 MiB PNG repo budget.
    # Runtime S3Tc/BC5 compresses albedo to 5:6:5 Dxt1 and normal to 2-channel RgtcRg (BC5),
    # so coarse quantization on normal.b (reconstructed as sqrt(1-x^2-y^2) in shader) is visually lossless.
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
        raise RuntimeError(f"Baked terrain PBR size {total_bytes / (1024*1024):.2f} MiB exceeds 28 MiB budget!")

    layer_records = []
    for spec, _, _, _, mean_lin, prov in baked_layers:
        layer_records.append(
            {
                "index": spec.index,
                "slug": spec.slug,
                "displayName": spec.display_name,
                "worldScaleM": spec.world_scale_m,
                "dispAmplitudeM": spec.disp_amplitude_m,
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
    print(f"[bake_terrain_pbr] OK: {len(layer_records)} layers verified, total dir = {dir_bytes / (1024*1024):.2f} MiB")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
