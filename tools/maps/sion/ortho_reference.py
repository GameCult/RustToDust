#!/usr/bin/env python3
"""
SWISSIMAGE 10cm (swisstopo DOP10 2023) orthophoto tile cache, per-building roof
color/palette sampler, and lightweight cropped reference panel renderer.

Constraints:
  - Uses stdlib `urllib.request`, `numpy`, `shapely`, `tifffile`, `imagecodecs`
  - Zero Pillow (`PIL`) or `requests` dependency
  - Processes one 1km GeoTIFF (~300 MB) at a time during batch sampling
"""

from __future__ import annotations

import math
import os
import shutil
import time
import urllib.request
from collections import defaultdict
from pathlib import Path
from typing import Any, Sequence

import imagecodecs
import numpy as np
import shapely
from shapely.geometry import Polygon
import tifffile

SWISSIMAGE_BASE_URL = (
    "https://data.geo.admin.ch/ch.swisstopo.swissimage-dop10/"
    "swissimage-dop10_2023_{ek}-{nk}/swissimage-dop10_2023_{ek}-{nk}_0.1_2056.tif"
)
SWISSIMAGE_EK_RANGE = range(2592, 2596)  # 2592..2595
SWISSIMAGE_NK_RANGE = range(1118, 1122)  # 1118..1121
MIN_FREE_DISK_BYTES = int(1.5 * 1024 * 1024 * 1024)  # 1.5 GB preflight

PAL_ROOF_TERRACOTTA = 15
PAL_ROOF_LAUZES = 16
PAL_ROOF_INDUSTRIAL = 17

# 5x7 uppercase/ASCII bitmap font for pure-numpy crisp panel labels (no PIL required)
_FONT_5X7: dict[str, tuple[str, ...]] = {
    "A": ("01110", "10001", "10001", "11111", "10001", "10001", "10001"),
    "B": ("11110", "10001", "10001", "11110", "10001", "10001", "11110"),
    "C": ("01110", "10001", "10000", "10000", "10000", "10001", "01110"),
    "D": ("11100", "10010", "10001", "10001", "10001", "10010", "11100"),
    "E": ("11111", "10000", "10000", "11110", "10000", "10000", "11111"),
    "F": ("11111", "10000", "10000", "11110", "10000", "10000", "10000"),
    "G": ("01110", "10001", "10000", "10111", "10001", "10001", "01110"),
    "H": ("10001", "10001", "10001", "11111", "10001", "10001", "10001"),
    "I": ("01110", "00100", "00100", "00100", "00100", "00100", "01110"),
    "J": ("00111", "00010", "00010", "00010", "10010", "10010", "01100"),
    "K": ("10001", "10010", "10100", "11000", "10100", "10010", "10001"),
    "L": ("10000", "10000", "10000", "10000", "10000", "10000", "11111"),
    "M": ("10001", "11011", "10101", "10101", "10001", "10001", "10001"),
    "N": ("10001", "11001", "10101", "10011", "10001", "10001", "10001"),
    "O": ("01110", "10001", "10001", "10001", "10001", "10001", "01110"),
    "P": ("11110", "10001", "10001", "11110", "10000", "10000", "10000"),
    "Q": ("01110", "10001", "10001", "10001", "10101", "10010", "01101"),
    "R": ("11110", "10001", "10001", "11110", "10100", "10010", "10001"),
    "S": ("01111", "10000", "10000", "01110", "00001", "00001", "11110"),
    "T": ("11111", "00100", "00100", "00100", "00100", "00100", "00100"),
    "U": ("10001", "10001", "10001", "10001", "10001", "10001", "01110"),
    "V": ("10001", "10001", "10001", "10001", "10001", "01010", "00100"),
    "W": ("10001", "10001", "10001", "10101", "10101", "11011", "10001"),
    "X": ("10001", "10001", "01010", "00100", "01010", "10001", "10001"),
    "Y": ("10001", "10001", "01010", "00100", "00100", "00100", "00100"),
    "Z": ("11111", "00001", "00010", "00100", "01000", "10000", "11111"),
    "0": ("01110", "10011", "10101", "10101", "11001", "10001", "01110"),
    "1": ("00100", "01100", "00100", "00100", "00100", "00100", "01110"),
    "2": ("01110", "10001", "00001", "00110", "01000", "10000", "11111"),
    "3": ("11110", "00001", "00001", "01110", "00001", "00001", "11110"),
    "4": ("00010", "00110", "01010", "10010", "11111", "00010", "00010"),
    "5": ("11111", "10000", "11110", "00001", "00001", "10001", "01110"),
    "6": ("01110", "10000", "11110", "10001", "10001", "10001", "01110"),
    "7": ("11111", "00001", "00010", "00100", "01000", "01000", "01000"),
    "8": ("01110", "10001", "10001", "01110", "10001", "10001", "01110"),
    "9": ("01110", "10001", "10001", "01111", "00001", "00010", "01100"),
    " ": ("00000", "00000", "00000", "00000", "00000", "00000", "00000"),
    "-": ("00000", "00000", "00000", "11111", "00000", "00000", "00000"),
    "_": ("00000", "00000", "00000", "00000", "00000", "00000", "11111"),
    ".": ("00000", "00000", "00000", "00000", "00000", "01100", "01100"),
    ",": ("00000", "00000", "00000", "00000", "00000", "00100", "01000"),
    ":": ("00000", "00100", "00100", "00000", "00100", "00100", "00000"),
    "/": ("00001", "00010", "00010", "00100", "01000", "01000", "10000"),
    "|": ("00100", "00100", "00100", "00100", "00100", "00100", "00100"),
    "=": ("00000", "00000", "11111", "00000", "11111", "00000", "00000"),
    "(": ("00010", "00100", "01000", "01000", "01000", "00100", "00010"),
    ")": ("01000", "00100", "00010", "00010", "00010", "00100", "01000"),
    "[": ("01110", "01000", "01000", "01000", "01000", "01000", "01110"),
    "]": ("01110", "00010", "00010", "00010", "00010", "00010", "01110"),
    "#": ("01010", "11111", "01010", "01010", "11111", "01010", "00000"),
    "%": ("11001", "11010", "00100", "00100", "01011", "10011", "00000"),
    ">": ("10000", "01000", "00100", "00010", "00100", "01000", "10000"),
    "+": ("00000", "00100", "00100", "11111", "00100", "00100", "00000"),
}


def draw_text_numpy(
    img: np.ndarray,
    x0: int,
    y0: int,
    text: str,
    color: tuple[int, int, int] = (255, 232, 140),
    scale: int = 1,
) -> None:
    """Draw crisp 5x7 ASCII text directly onto a uint8 RGB numpy array."""
    h, w, _ = img.shape
    cx = int(x0)
    cy = int(y0)
    col = np.array(color, dtype=np.uint8)
    for ch in text.upper():
        glyph = _FONT_5X7.get(ch, _FONT_5X7[" "])
        for ry, row_str in enumerate(glyph):
            py0 = cy + ry * scale
            py1 = py0 + scale
            if py1 <= 0 or py0 >= h:
                continue
            for rx, bit in enumerate(row_str):
                if bit == "1":
                    px0 = cx + rx * scale
                    px1 = px0 + scale
                    if px1 <= 0 or px0 >= w:
                        continue
                    img[max(0, py0) : min(h, py1), max(0, px0) : min(w, px1)] = col
        cx += 6 * scale


# ---------------------------------------------------------------------------
# Coordinate & RGB555 Packing Helpers
# ---------------------------------------------------------------------------
def world_xz_to_lv95(x: float | np.ndarray, z: float | np.ndarray, cE: float, cN: float):
    """Arena world (x, z) -> Swiss LV95 (E, N). North = -Z."""
    return cE + x, cN - z


def lv95_to_tile_pixel(
    E: float | np.ndarray,
    N: float | np.ndarray,
    ek: int,
    nk: int,
    pixel_size_m: float = 0.1,
):
    """LV95 (E, N) -> (col, row) pixel coordinates in 1km tile `(ek, nk)`."""
    e0 = float(ek) * 1000.0
    n_top = float(nk + 1) * 1000.0
    col = (E - e0) / pixel_size_m
    row = (n_top - N) / pixel_size_m
    return col, row


def pack_roof_rgb555(r: int, g: int, b: int, ok: bool = True) -> int:
    """Pack sRGB uint8 triple into uint16: bit 15 = has_ortho, bits 14..10 = r5, 9..5 = g5, 4..0 = b5."""
    if not ok:
        return 0
    r5 = max(0, min(31, int(r) >> 3))
    g5 = max(0, min(31, int(g) >> 3))
    b5 = max(0, min(31, int(b) >> 3))
    return 0x8000 | (r5 << 10) | (g5 << 5) | b5


def unpack_roof_rgb555(packed: int) -> tuple[int, int, int] | None:
    """Unpack uint16 packed_roof_rgb555 -> (r8, g8, b8) sRGB uint8 or None if bit 15 is 0."""
    p = int(packed) & 0xFFFF
    if (p & 0x8000) == 0:
        return None
    r5 = (p >> 10) & 0x1F
    g5 = (p >> 5) & 0x1F
    b5 = p & 0x1F
    return (
        (r5 << 3) | (r5 >> 2),
        (g5 << 3) | (g5 >> 2),
        (b5 << 3) | (b5 >> 2),
    )


def pack_rgb555_to_uv2_float(packed: int) -> tuple[float, float]:
    """Encode packed_roof_rgb555 into UV2 (u2x, u2y) matching SionTileMeshStaging & shaders."""
    p = int(packed) & 0xFFFF
    has_ortho = 1 if (p & 0x8000) != 0 else 0
    r5 = (p >> 10) & 0x1F
    g5 = (p >> 5) & 0x1F
    b5 = p & 0x1F
    u2x = float((r5 << 5) | g5) / 1023.0
    u2y = float((b5 << 1) | has_ortho) / 63.0
    return u2x, u2y


def pack_rgb555_to_uv2_u16(packed: int) -> tuple[int, int]:
    """Encode packed_roof_rgb555 into normalized UNSIGNED_SHORT TEXCOORD_1 pair for glTF 2.0."""
    u2x, u2y = pack_rgb555_to_uv2_float(packed)
    return int(round(u2x * 65535.0)), int(round(u2y * 65535.0))


# ---------------------------------------------------------------------------
# Tile Cache Downloader
# ---------------------------------------------------------------------------
def swissimage_tile_path(cache_dir: Path, ek: int, nk: int) -> Path:
    return Path(cache_dir) / "swissimage_10cm" / f"swissimage-dop10_2023_{ek}-{nk}_0.1_2056.tif"


def ensure_swissimage_tiles(cache_dir: Path, timeout_s: float = 90.0) -> Path:
    """
    Ensure all 16 1km SWISSIMAGE 10cm Sion tiles (ek=2592..2595, nk=1118..1121) exist
    in `cache_dir / 'swissimage_10cm'`. Downloads missing tiles atomically via `.part`
    rename after verifying >= 1.5 GB free disk space.
    """
    out_dir = Path(cache_dir) / "swissimage_10cm"
    out_dir.mkdir(parents=True, exist_ok=True)

    missing: list[tuple[int, int, Path]] = []
    for ek in SWISSIMAGE_EK_RANGE:
        for nk in SWISSIMAGE_NK_RANGE:
            p = swissimage_tile_path(cache_dir, ek, nk)
            if not p.exists() or p.stat().st_size < 1_000_000:
                missing.append((ek, nk, p))

    if not missing:
        return out_dir

    free_bytes = shutil.disk_usage(out_dir).free
    if free_bytes < MIN_FREE_DISK_BYTES:
        raise RuntimeError(
            f"Insufficient disk space in {out_dir}: {free_bytes / (1024**3):.2f} GiB free "
            f"(need >= {MIN_FREE_DISK_BYTES / (1024**3):.2f} GiB for {len(missing)} SWISSIMAGE tiles)."
        )

    print(
        f"[Ortho] Fetching {len(missing)}/16 SWISSIMAGE 10cm GeoTIFF tiles into {out_dir} "
        f"({free_bytes / (1024**3):.1f} GiB free)...",
        flush=True,
    )
    t0 = time.perf_counter()
    for idx, (ek, nk, dest) in enumerate(missing, 1):
        url = SWISSIMAGE_BASE_URL.format(ek=ek, nk=nk)
        part = dest.with_suffix(dest.suffix + ".part")
        req = urllib.request.Request(url, headers={"User-Agent": "RustToDust-SionBaker/1.0"})
        last_err: Exception | None = None
        for attempt in range(1, 4):
            try:
                with urllib.request.urlopen(req, timeout=timeout_s) as resp, open(part, "wb") as f:
                    while True:
                        chunk = resp.read(1024 * 1024)
                        if not chunk:
                            break
                        f.write(chunk)
                # Validate TIFF magic before atomic promotion
                with open(part, "rb") as f:
                    hdr = f.read(4)
                if hdr not in (b"II*\x00", b"MM\x00*", b"II+\x00", b"MM\x00+"):
                    raise RuntimeError(f"Downloaded file {part.name} has invalid TIFF header {hdr!r}")
                os.replace(part, dest)
                mb = dest.stat().st_size / (1024 * 1024)
                print(
                    f"  [Ortho] ({idx}/{len(missing)}) {dest.name} ({mb:.1f} MiB, {time.perf_counter() - t0:.1f}s)",
                    flush=True,
                )
                last_err = None
                break
            except Exception as exc:
                last_err = exc
                if part.exists():
                    try:
                        part.unlink()
                    except OSError:
                        pass
                if attempt < 3:
                    time.sleep(1.5 * attempt)
        if last_err is not None:
            raise RuntimeError(f"Failed to download {url}: {last_err}") from last_err

    return out_dir


# ---------------------------------------------------------------------------
# Roof Pixel Filtering & Material Classification
# ---------------------------------------------------------------------------
def _rgb_to_hsv_np(rgb_f: np.ndarray) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """Vectorized sRGB [0,1] -> (H_deg [0,360), S [0,1], V [0,1])."""
    r = rgb_f[:, 0]
    g = rgb_f[:, 1]
    b = rgb_f[:, 2]
    cmax = np.maximum(np.maximum(r, g), b)
    cmin = np.minimum(np.minimum(r, g), b)
    delta = cmax - cmin

    h = np.zeros_like(cmax)
    nz = delta > 1e-6
    m_r = nz & (cmax == r)
    m_g = nz & (cmax == g) & ~m_r
    m_b = nz & ~m_r & ~m_g
    h[m_r] = (60.0 * (((g[m_r] - b[m_r]) / delta[m_r]) % 6.0))
    h[m_g] = (60.0 * (((b[m_g] - r[m_g]) / delta[m_g]) + 2.0))
    h[m_b] = (60.0 * (((r[m_b] - g[m_b]) / delta[m_b]) + 4.0))
    h = np.mod(h, 360.0)

    s = np.where(cmax > 1e-6, delta / np.maximum(cmax, 1e-6), 0.0)
    v = cmax
    return h, s, v


def filter_roof_pixels_and_classify(
    rgb_u8: np.ndarray,
    is_flat_roof: bool = False,
    is_historic_or_civic: bool = False,
) -> dict[str, Any]:
    """
    Filter tree-canopy, cast-shadow, and specular-glare outliers from sampled roof pixels,
    compute luminance-trimmed [p30..p80] median RGB, solar fraction, and roof palette ID.
    """
    arr = np.asarray(rgb_u8, dtype=np.uint8)
    if arr.ndim != 2 or arr.shape[1] < 3 or len(arr) < 4:
        return {
            "ok": False,
            "rgb_srgb_u8": None,
            "packed_roof_rgb555": 0,
            "roof_pal": None,
            "solar_frac": 0.0,
            "n_samples": int(len(arr)) if arr.ndim == 2 else 0,
        }

    rgb_f = arr[:, :3].astype(np.float32) / 255.0
    h, s, v = _rgb_to_hsv_np(rgb_f)
    exg = 2.0 * rgb_f[:, 1] - rgb_f[:, 0] - rgb_f[:, 2]

    # 1) Filter green tree canopies
    tree_mask = (exg > 0.10) & (h >= 65.0) & (h <= 165.0) & (s > 0.18)
    non_tree = ~tree_mask
    if int(np.count_nonzero(non_tree)) < 4:
        non_tree = np.ones(len(rgb_f), dtype=bool)

    # Solar panel fraction on non-tree roof pixels (dark blue-indigo photovoltaic arrays)
    solar_mask = non_tree & (h >= 195.0) & (h <= 255.0) & (s >= 0.15) & (v >= 0.06) & (v <= 0.42)
    solar_frac = float(np.count_nonzero(solar_mask)) / float(max(1, int(np.count_nonzero(non_tree))))

    # 2) Filter dark cast shadows while preserving genuinely dark slate roofs
    nt_idx = np.flatnonzero(non_tree)
    v_nt = v[nt_idx]
    dark_frac = float(np.count_nonzero(v_nt < 0.14)) / float(len(v_nt))
    if dark_frac > 0.75:
        # Genuine dark slate roof: keep [p25..p85] luminance band
        lum_nt = 0.2126 * rgb_f[nt_idx, 0] + 0.7152 * rgb_f[nt_idx, 1] + 0.0722 * rgb_f[nt_idx, 2]
        lo, hi = np.percentile(lum_nt, [25.0, 85.0])
        keep_shadow = (lum_nt >= lo) & (lum_nt <= hi)
        cand_idx = nt_idx[keep_shadow]
    else:
        cand_idx = nt_idx[v_nt >= 0.14]

    if len(cand_idx) < 4:
        cand_idx = nt_idx

    # 3) Filter specular glare (V > p90 & V > 0.90)
    v_cand = v[cand_idx]
    p90 = float(np.percentile(v_cand, 90.0))
    glare_mask = (v_cand > p90) & (v_cand > 0.90)
    surv_idx = cand_idx[~glare_mask]
    if len(surv_idx) < 4:
        surv_idx = cand_idx

    # 4) Median RGB of [p30..p80] luminance-sorted surviving pixels
    surv_rgb = rgb_f[surv_idx]
    lum = 0.2126 * surv_rgb[:, 0] + 0.7152 * surv_rgb[:, 1] + 0.0722 * surv_rgb[:, 2]
    order = np.argsort(lum)
    n_s = len(order)
    i0 = int(math.floor(0.30 * n_s))
    i1 = max(i0 + 1, int(math.ceil(0.80 * n_s)))
    band_rgb = surv_rgb[order[i0:i1]]
    med_f = np.median(band_rgb, axis=0)

    r8 = int(np.clip(round(float(med_f[0]) * 255.0), 0, 255))
    g8 = int(np.clip(round(float(med_f[1]) * 255.0), 0, 255))
    b8 = int(np.clip(round(float(med_f[2]) * 255.0), 0, 255))

    mh, ms, mv = _rgb_to_hsv_np(med_f[None, :])
    h_med = float(mh[0])
    s_med = float(ms[0])
    v_med = float(mv[0])

    # Classify roof palette from median HSV (weathered Valais clay tiles desaturate to s~0.16..0.22;
    # Valais slate stays LAUZES up to v_med < 0.68 on sunlit slopes).
    if (h_med >= 345.0 or h_med <= 40.0) and s_med >= 0.16 and v_med >= 0.20 and not is_flat_roof:
        roof_pal = PAL_ROOF_TERRACOTTA
    elif v_med < 0.68 and s_med < 0.24 and (not is_flat_roof or is_historic_or_civic):
        roof_pal = PAL_ROOF_LAUZES
    else:
        roof_pal = PAL_ROOF_INDUSTRIAL

    return {
        "ok": True,
        "rgb_srgb_u8": (r8, g8, b8),
        "packed_roof_rgb555": pack_roof_rgb555(r8, g8, b8, ok=True),
        "roof_pal": roof_pal,
        "solar_frac": round(solar_frac, 4),
        "n_samples": int(len(surv_idx)),
    }


def _sample_footprint_xz_points(fp: Polygon, max_pts: int = 2500) -> tuple[np.ndarray, np.ndarray]:
    """Inset footprint (-0.55m -> -0.20m -> raw) and sample a 0.25m interior grid (<= max_pts)."""
    inset = fp.buffer(-0.55, join_style="bevel")
    if inset.is_empty or inset.area < 15.0:
        inset2 = fp.buffer(-0.20, join_style="bevel")
        if not inset2.is_empty and inset2.area >= 1.0:
            inset = inset2
        else:
            inset = fp

    minx, minz, maxx, maxz = inset.bounds
    span_x = max(0.25, maxx - minx)
    span_z = max(0.25, maxz - minz)
    bbox_area = span_x * span_z
    step = 0.25
    if bbox_area / (step * step) > max_pts * 1.6:
        step = max(0.25, math.sqrt(bbox_area / float(max_pts)))

    xs = np.arange(minx + 0.5 * step, maxx, step, dtype=np.float64)
    zs = np.arange(minz + 0.5 * step, maxz, step, dtype=np.float64)
    if len(xs) == 0 or len(zs) == 0:
        pt = inset.representative_point()
        return np.array([float(pt.x)], dtype=np.float64), np.array([float(pt.y)], dtype=np.float64)

    gx, gz = np.meshgrid(xs, zs)
    gx_r = gx.ravel()
    gz_r = gz.ravel()
    mask = shapely.contains_xy(inset, gx_r, gz_r)
    px = gx_r[mask]
    pz = gz_r[mask]
    if len(px) == 0:
        pt = inset.representative_point()
        return np.array([float(pt.x)], dtype=np.float64), np.array([float(pt.y)], dtype=np.float64)
    if len(px) > max_pts:
        stride = max(1, len(px) // max_pts)
        px = px[::stride][:max_pts]
        pz = pz[::stride][:max_pts]
    return px, pz


def sample_buildings_roof_ortho(
    records: Sequence[dict[str, Any]],
    cache_dir: Path,
    cE: float,
    cN: float,
) -> dict[int, dict[str, Any]]:
    """
    Sample real SWISSIMAGE 10cm roof RGB + roof_pal for every building record in `records`.
    Groups records by primary 1km tile `(ek, nk)` before loading so at most ONE GeoTIFF
    (~300 MB) is resident in RAM at any moment.

    Each record dict must contain `"poly"` (Shapely Polygon in arena XZ) and optionally
    `"cx"`, `"cz"`, `"is_flat_roof"`, `"is_historic_or_civic"`.
    Returns a dict mapping `record_index -> {ok, rgb_srgb_u8, packed_roof_rgb555, roof_pal, solar_frac, n_samples}`.
    """
    ensure_swissimage_tiles(cache_dir)

    tile_groups: dict[tuple[int, int], list[int]] = defaultdict(list)
    for idx, rec in enumerate(records):
        fp: Polygon = rec["poly"]
        if "cx" in rec and "cz" in rec:
            cx, cz = float(rec["cx"]), float(rec["cz"])
        else:
            c_pt = fp.centroid
            cx, cz = float(c_pt.x), float(c_pt.y)
        E, N = world_xz_to_lv95(cx, cz, cE, cN)
        ek = int(math.floor(E / 1000.0))
        nk = int(math.floor(N / 1000.0))
        tile_groups[(ek, nk)].append(idx)

    results: dict[int, dict[str, Any]] = {}
    t0 = time.perf_counter()
    ok_count = 0

    for (ek, nk), idxs in sorted(tile_groups.items()):
        tpath = swissimage_tile_path(cache_dir, ek, nk)
        if not tpath.exists():
            for idx in idxs:
                results[idx] = {
                    "ok": False,
                    "rgb_srgb_u8": None,
                    "packed_roof_rgb555": 0,
                    "roof_pal": None,
                    "solar_frac": 0.0,
                    "n_samples": 0,
                }
            continue

        img = tifffile.imread(str(tpath))  # (10000, 10000, 3) uint8
        h_img, w_img = img.shape[0], img.shape[1]

        for idx in idxs:
            rec = records[idx]
            fp: Polygon = rec["poly"]
            px, pz = _sample_footprint_xz_points(fp, max_pts=2500)
            E_pts, N_pts = world_xz_to_lv95(px, pz, cE, cN)
            cols, rows = lv95_to_tile_pixel(E_pts, N_pts, ek, nk, pixel_size_m=0.1)
            ci = np.rint(cols).astype(np.int32)
            ri = np.rint(rows).astype(np.int32)
            in_bounds = (ci >= 0) & (ci < w_img) & (ri >= 0) & (ri < h_img)
            if int(np.count_nonzero(in_bounds)) < 4:
                results[idx] = {
                    "ok": False,
                    "rgb_srgb_u8": None,
                    "packed_roof_rgb555": 0,
                    "roof_pal": None,
                    "solar_frac": 0.0,
                    "n_samples": 0,
                }
                continue

            rgb_samples = img[ri[in_bounds], ci[in_bounds], :3]
            res = filter_roof_pixels_and_classify(
                rgb_samples,
                is_flat_roof=bool(rec.get("is_flat_roof", False)),
                is_historic_or_civic=bool(rec.get("is_historic_or_civic", False)),
            )
            results[idx] = res
            if res["ok"]:
                ok_count += 1

        del img

    pct = (100.0 * ok_count / max(1, len(records)))
    print(
        f"[Ortho] Sampled {ok_count}/{len(records)} ({pct:.1f}%) buildings across "
        f"{len(tile_groups)} SWISSIMAGE tiles in {time.perf_counter() - t0:.1f}s",
        flush=True,
    )
    return results


# ---------------------------------------------------------------------------
# Lightweight Cropped Ortho Reference Panel Renderer (Zero Full-Tile Decode)
# ---------------------------------------------------------------------------
def _read_tiled_geotiff_crop(
    tif_path: Path,
    r0: int,
    r1: int,
    c0: int,
    c1: int,
) -> np.ndarray:
    """
    Decode only the 256x256 TIFF tiles intersecting `[r0:r1, c0:c1]` from a tiled
    SWISSIMAGE GeoTIFF, avoiding full 300 MB image decompression.
    """
    out_h = max(0, r1 - r0)
    out_w = max(0, c1 - c0)
    out = np.zeros((out_h, out_w, 3), dtype=np.uint8)
    if out_h == 0 or out_w == 0:
        return out

    with tifffile.TiffFile(str(tif_path)) as tf:
        page = tf.pages[0]
        if not page.is_tiled:
            full = page.asarray()
            return np.ascontiguousarray(full[r0:r1, c0:c1, :3], dtype=np.uint8)

        tw = int(page.tilewidth)
        th = int(page.tilelength)
        img_h, img_w = int(page.shape[0]), int(page.shape[1])
        tiles_across = (img_w + tw - 1) // tw

        tr0 = max(0, r0 // th)
        tr1 = min((img_h + th - 1) // th, (r1 + th - 1) // th)
        tc0 = max(0, c0 // tw)
        tc1 = min(tiles_across, (c1 + tw - 1) // tw)

        fh = tf.filehandle
        offsets = page.dataoffsets
        bytecounts = page.databytecounts
        jpegtables = page.jpegtables

        for tr in range(tr0, tr1):
            for tc in range(tc0, tc1):
                tidx = tr * tiles_across + tc
                if tidx >= len(offsets) or bytecounts[tidx] == 0:
                    continue
                fh.seek(offsets[tidx])
                raw = fh.read(bytecounts[tidx])
                decoded, _, _ = page.decode(raw, tidx, jpegtables=jpegtables)
                tile_arr = decoded.reshape(th, tw, -1)[..., :3]

                ty0 = tr * th
                tx0 = tc * tw
                sy0 = max(r0, ty0)
                sy1 = min(r1, ty0 + th)
                sx0 = max(c0, tx0)
                sx1 = min(c1, tx0 + tw)
                if sy1 > sy0 and sx1 > sx0:
                    out[sy0 - r0 : sy1 - r0, sx0 - c0 : sx1 - c0] = tile_arr[
                        sy0 - ty0 : sy1 - ty0, sx0 - tx0 : sx1 - tx0
                    ]
    return out


def _draw_segment_numpy(
    img: np.ndarray,
    x0: float,
    y0: float,
    x1: float,
    y1: float,
    color: tuple[int, int, int],
    thickness: int = 2,
) -> None:
    """Draw an anti-aliased-free crisp line segment onto a uint8 RGB array."""
    h, w, _ = img.shape
    steps = max(2, int(math.ceil(math.hypot(x1 - x0, y1 - y0) * 1.5)))
    xs = np.rint(np.linspace(x0, x1, steps)).astype(np.int32)
    ys = np.rint(np.linspace(y0, y1, steps)).astype(np.int32)
    col = np.array(color, dtype=np.uint8)
    r = max(0, thickness // 2)
    for dy in range(-r, r + 1):
        for dx in range(-r, r + 1):
            px = xs + dx
            py = ys + dy
            ok = (px >= 0) & (px < w) & (py >= 0) & (py < h)
            img[py[ok], px[ok]] = col


def render_ortho_reference_panel(
    world_aabb: Sequence[float],
    cache_dir: Path,
    cE: float,
    cN: float,
    out_path: Path,
    footprint_xz: Sequence[tuple[float, float]] | None = None,
    size: tuple[int, int] = (640, 360),
    pad_m: float = 18.0,
    header_text: str = "SWISSIMAGE 10cm",
) -> Path:
    """
    Crop the real SWISSIMAGE 10cm orthophoto around `world_aabb` (`[xmin, ymin, zmin, xmax, ymax, zmax]`),
    aspect-matched to `size=(width, height)` with North = up (-Z), optionally draw `footprint_xz`
    outline in cyan, and write a contiguous RGB PNG via `imagecodecs.png_encode`.
    """
    out_path = Path(out_path)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_w, out_h = int(size[0]), int(size[1])

    xmin, _, zmin, xmax, _, zmax = [float(v) for v in world_aabb]
    cx = 0.5 * (xmin + xmax)
    cz = 0.5 * (zmin + zmax)
    half_x = max(6.0, 0.5 * (xmax - xmin) + pad_m)
    half_z = max(6.0, 0.5 * (zmax - zmin) + pad_m)

    aspect = float(out_w) / float(max(1, out_h))
    if half_x / half_z < aspect:
        half_x = half_z * aspect
    else:
        half_z = half_x / aspect

    x0_w, x1_w = cx - half_x, cx + half_x
    z0_w, z1_w = cz - half_z, cz + half_z

    # Arena X = East - cE, Arena Z = cN - North  =>  North up means z0_w (min Z) is top row (max N)
    e_min, n_max = world_xz_to_lv95(x0_w, z0_w, cE, cN)
    e_max, n_min = world_xz_to_lv95(x1_w, z1_w, cE, cN)

    # Pixel coordinates in global 0.1m grid anchored at (e_min, n_max)
    src_w = max(2, int(round((e_max - e_min) / 0.1)))
    src_h = max(2, int(round((n_max - n_min) / 0.1)))
    mosaic = np.full((src_h, src_w, 3), 24, dtype=np.uint8)

    ek0 = int(math.floor(e_min / 1000.0))
    ek1 = int(math.floor((e_max - 1e-6) / 1000.0))
    nk0 = int(math.floor(n_min / 1000.0))
    nk1 = int(math.floor((n_max - 1e-6) / 1000.0))

    for ek in range(ek0, ek1 + 1):
        for nk in range(nk0, nk1 + 1):
            tpath = swissimage_tile_path(cache_dir, ek, nk)
            if not tpath.exists():
                continue
            te0 = ek * 1000.0
            te1 = (ek + 1) * 1000.0
            tn0 = nk * 1000.0
            tn1 = (nk + 1) * 1000.0

            ov_e0 = max(e_min, te0)
            ov_e1 = min(e_max, te1)
            ov_n0 = max(n_min, tn0)
            ov_n1 = min(n_max, tn1)
            if ov_e1 <= ov_e0 or ov_n1 <= ov_n0:
                continue

            tc0 = max(0, min(10000, int(round((ov_e0 - te0) / 0.1))))
            tc1 = max(0, min(10000, int(round((ov_e1 - te0) / 0.1))))
            tr0 = max(0, min(10000, int(round((tn1 - ov_n1) / 0.1))))
            tr1 = max(0, min(10000, int(round((tn1 - ov_n0) / 0.1))))

            mc0 = max(0, min(src_w, int(round((ov_e0 - e_min) / 0.1))))
            mr0 = max(0, min(src_h, int(round((n_max - ov_n1) / 0.1))))

            crop = _read_tiled_geotiff_crop(tpath, tr0, tr1, tc0, tc1)
            ch = min(crop.shape[0], src_h - mr0)
            cw = min(crop.shape[1], src_w - mc0)
            if ch > 0 and cw > 0:
                mosaic[mr0 : mr0 + ch, mc0 : mc0 + cw] = crop[:ch, :cw]

    # Bilinear resample mosaic -> (out_h, out_w, 3) via pure numpy
    ys = np.linspace(0.0, max(0.0, src_h - 1.0), out_h, dtype=np.float32)
    xs = np.linspace(0.0, max(0.0, src_w - 1.0), out_w, dtype=np.float32)
    y0_i = np.floor(ys).astype(np.int32)
    x0_i = np.floor(xs).astype(np.int32)
    y1_i = np.minimum(y0_i + 1, src_h - 1)
    x1_i = np.minimum(x0_i + 1, src_w - 1)
    wy = (ys - y0_i)[:, None, None]
    wx = (xs - x0_i)[None, :, None]

    c00 = mosaic[y0_i[:, None], x0_i[None, :]].astype(np.float32)
    c10 = mosaic[y0_i[:, None], x1_i[None, :]].astype(np.float32)
    c01 = mosaic[y1_i[:, None], x0_i[None, :]].astype(np.float32)
    c11 = mosaic[y1_i[:, None], x1_i[None, :]].astype(np.float32)
    panel_f = (c00 * (1.0 - wx) + c10 * wx) * (1.0 - wy) + (c01 * (1.0 - wx) + c11 * wx) * wy
    panel = np.ascontiguousarray(np.clip(np.rint(panel_f), 0, 255).astype(np.uint8))

    # Optional footprint outline in bright cyan
    if footprint_xz and len(footprint_xz) >= 3:
        pts_px: list[tuple[float, float]] = []
        for fx, fz in footprint_xz:
            px = (float(fx) - x0_w) / max(1e-6, x1_w - x0_w) * (out_w - 1)
            py = (float(fz) - z0_w) / max(1e-6, z1_w - z0_w) * (out_h - 1)
            pts_px.append((px, py))
        for i in range(len(pts_px)):
            ax, ay = pts_px[i]
            bx, by = pts_px[(i + 1) % len(pts_px)]
            _draw_segment_numpy(panel, ax, ay, bx, by, color=(0, 240, 255), thickness=2)
    else:
        # Draw world AABB outline in amber so target building is unmistakably framed
        bx0 = (xmin - x0_w) / max(1e-6, x1_w - x0_w) * (out_w - 1)
        bx1 = (xmax - x0_w) / max(1e-6, x1_w - x0_w) * (out_w - 1)
        bz0 = (zmin - z0_w) / max(1e-6, z1_w - z0_w) * (out_h - 1)
        bz1 = (zmax - z0_w) / max(1e-6, z1_w - z0_w) * (out_h - 1)
        amber = (255, 196, 48)
        _draw_segment_numpy(panel, bx0, bz0, bx1, bz0, amber, thickness=2)
        _draw_segment_numpy(panel, bx1, bz0, bx1, bz1, amber, thickness=2)
        _draw_segment_numpy(panel, bx1, bz1, bx0, bz1, amber, thickness=2)
        _draw_segment_numpy(panel, bx0, bz1, bx0, bz0, amber, thickness=2)

    if header_text:
        bar_w = min(out_w - 8, max(96, len(header_text) * 6 + 16))
        panel[6:24, 6 : 6 + bar_w] = (14, 18, 24)
        draw_text_numpy(panel, 12, 11, header_text, color=(130, 240, 255), scale=1)

    out_path.write_bytes(imagecodecs.png_encode(np.ascontiguousarray(panel, dtype=np.uint8)))
    return out_path
