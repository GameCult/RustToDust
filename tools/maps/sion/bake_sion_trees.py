#!/usr/bin/env python3
"""
Offline Swisstopo + Ville de Sion ecological tree placement baker for RustToDust.
Consumes:
  - Ville de Sion REST cadastre/arbres_remarquables/MapServer/0 (cached JSON)
  - Swisstopo TLM_EINZELBAUM + TLM_BODENBEDECKUNG (Wald/Gebueschwald/Gehoelz) + TLM_NUTZUNGSAREAL (Obstanlage)
  - WSL/BAFU 0.5 m LiDAR NFI VHM (ch.bafu.landesforstinventar-vegetationshoehenmodell_lidar_2022, COG HTTP range crop)
  - WSL/BAFU 10 m waldmischungsgrad + BAFU uferbestockung (COG HTTP range crop)
  - assets/maps/sion/heightmap_05m.u16z, buildings_manifest.json, terrain_surface_mask.png, metadata.json

Exports:
  - assets/maps/sion/trees_sion.bin (RDTR v1 binary, <= 6,500 instances, 0 wild beech)
"""

from __future__ import annotations

import argparse
import hashlib
import io
import json
import math
import os
import struct
import subprocess
import sys
import urllib.request
import zipfile
import zlib
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
import sion_overrides  # noqa: E402

import numpy as np
try:
    import imagecodecs
except ImportError:
    imagecodecs = None
try:
    import pyogrio.raw
except ImportError:
    pyogrio = None
try:
    from scipy.ndimage import map_coordinates, maximum_filter
except ImportError:
    map_coordinates = None
    maximum_filter = None
try:
    from shapely import box as shp_box, wkb as shp_wkb
    from shapely.geometry import Point
    from shapely.strtree import STRtree
except ImportError:
    shp_box = shp_wkb = Point = STRtree = None
try:
    import tifffile
except ImportError:
    tifffile = None
from PIL import Image

ARENA_SIZE_M = 3072.0
HALF_EXTENT_M = 1536.0
TILE_GRID = 16
TILE_SIZE_M = ARENA_SIZE_M / TILE_GRID  # 192.0m
MAX_TREES = 24000

# Canonical species IDs matching RustToDust.Core.SionTreeSpecies (0..9, 0 wild beech!)
SP_PINUS_SYLVESTRIS = 0
SP_QUERCUS_PUBESCENS = 1
SP_POPULUS_NIGRA = 2
SP_PLATANUS_ACERIFOLIA = 3
SP_BETULA_PENDULA = 4
SP_PICEA_ABIES = 5
SP_MALUS_ORCHARD = 6
SP_SEQUOIADENDRON = 7
SP_CEDRUS = 8
SP_PLATANUS_MONUMENTAL = 9

SPECIES_NAMES = {
    0: "PinusSylvestris",
    1: "QuercusPubescens",
    2: "PopulusNigra",
    3: "PlatanusAcerifolia",
    4: "BetulaPendula",
    5: "PiceaAbies",
    6: "MalusOrchard",
    7: "Sequoiadendron",
    8: "Cedrus",
    9: "PlatanusMonumental",
}

TLM_ZIP_URL = "https://data.geo.admin.ch/ch.swisstopo.swisstlm3d/swisstlm3d_2026-02/swisstlm3d_2026-02_2056_5728.gdb.zip"
VHM_2022_URL = "https://data.geo.admin.ch/ch.bafu.landesforstinventar-vegetationshoehenmodell_lidar/landesforstinventar-vegetationshoehenmodell_lidar_2022/landesforstinventar-vegetationshoehenmodell_lidar_2022_2056.tif"
WALDMISCH_URL = "https://data.geo.admin.ch/ch.bafu.landesforstinventar-waldmischungsgrad/landesforstinventar-waldmischungsgrad/landesforstinventar-waldmischungsgrad_2056.tif"
UFER_URL = "https://data.geo.admin.ch/ch.bafu.gewaesser-uferbestockung_vegetation/gewaesser-uferbestockung_vegetation/gewaesser-uferbestockung_vegetation_2056.tif"
ARBRES_URL = "https://arcgis.sion.ch/server/rest/services/cadastre/arbres_remarquables/MapServer/0/query?where=1%3D1&outFields=*&returnGeometry=true&outSR=2056&f=json"


class HttpRangeFile(io.RawIOBase):
    def __init__(self, url: str) -> None:
        self.url = url
        req = urllib.request.Request(url, method="HEAD", headers={"User-Agent": "RustToDust-TreeBaker/1.0"})
        with urllib.request.urlopen(req, timeout=20) as r:
            self.length = int(r.headers["Content-Length"])
        self.pos = 0

    def readable(self) -> bool:
        return True

    def seekable(self) -> bool:
        return True

    def seek(self, offset: int, whence: int = io.SEEK_SET) -> int:
        if whence == io.SEEK_SET:
            self.pos = offset
        elif whence == io.SEEK_CUR:
            self.pos += offset
        elif whence == io.SEEK_END:
            self.pos = self.length + offset
        return self.pos

    def tell(self) -> int:
        return self.pos

    def read(self, size: int = -1) -> bytes:
        if size is None or size < 0:
            size = self.length - self.pos
        if size <= 0 or self.pos >= self.length:
            return b""
        end = min(self.length - 1, self.pos + size - 1)
        req = urllib.request.Request(
            self.url,
            headers={"Range": f"bytes={self.pos}-{end}", "User-Agent": "RustToDust-TreeBaker/1.0"},
        )
        with urllib.request.urlopen(req, timeout=30) as r:
            data = r.read()
        self.pos += len(data)
        return data


def read_cog_window(
    url: str,
    cache_npz: Path,
    e0: float,
    n0: float,
    e1: float,
    n1: float,
    fill_val: float = 0.0,
) -> tuple[np.ndarray, float, float, float, float]:
    """Read & cache an LV95 bbox crop from a nationwide COG GeoTIFF via HTTP range requests."""
    if cache_npz.exists():
        d = np.load(cache_npz)
        return d["arr"], float(d["ox"]), float(d["ny"]), float(d["sx"]), float(d["sy"])

    print(f"  [COG crop] {url.split('/')[-1]} -> {cache_npz.name}")
    f = HttpRangeFile(url)
    with tifffile.TiffFile(f) as tf:
        p = tf.pages[0]
        scale = p.tags["ModelPixelScaleTag"].value
        tie = p.tags["ModelTiepointTag"].value
        ox, oy = float(tie[3]), float(tie[4])
        sx, sy = float(scale[0]), float(scale[1])
        tw, th = int(p.tilewidth), int(p.tilelength)
        img_h, img_w = int(p.shape[0]), int(p.shape[1])

        c0 = max(0, int(math.floor((e0 - ox) / sx)))
        c1 = min(img_w - 1, int(math.ceil((e1 - ox) / sx)))
        r0 = max(0, int(math.floor((oy - n1) / sy)))
        r1 = min(img_h - 1, int(math.ceil((oy - n0) / sy)))

        out_h = r1 - r0 + 1
        out_w = c1 - c0 + 1
        arr = np.full((out_h, out_w), fill_val, dtype=np.float32)

        tiles_across = (img_w + tw - 1) // tw
        tr0, tr1 = r0 // th, r1 // th
        tc0, tc1 = c0 // tw, c1 // tw

        offsets = p.dataoffsets
        bytecounts = p.databytecounts

        for tr in range(tr0, tr1 + 1):
            for tc in range(tc0, tc1 + 1):
                idx = tr * tiles_across + tc
                bc = int(bytecounts[idx])
                bo = int(offsets[idx])
                if bc <= 0 or bo <= 0:
                    continue
                f.seek(bo)
                raw = f.read(bc)
                decoded = np.squeeze(np.asarray(p.decode(raw, idx)[0]))
                if decoded.ndim != 2:
                    decoded = decoded.reshape((th, tw))
                tile_r0 = tr * th
                tile_c0 = tc * tw
                ir0 = max(r0, tile_r0)
                ir1 = min(r1 + 1, tile_r0 + decoded.shape[0])
                ic0 = max(c0, tile_c0)
                ic1 = min(c1 + 1, tile_c0 + decoded.shape[1])
                patch = decoded[ir0 - tile_r0 : ir1 - tile_r0, ic0 - tile_c0 : ic1 - tile_c0].astype(np.float32)
                # Replace NaN / huge nodata sentinels with fill_val
                bad = ~np.isfinite(patch) | (patch < -100.0) | (patch > 5000.0)
                if np.any(bad):
                    patch = np.where(bad, fill_val, patch)
                arr[ir0 - r0 : ir1 - r0, ic0 - c0 : ic1 - c0] = patch

        crop_ox = ox + c0 * sx
        crop_ny = oy - r0 * sy
        cache_npz.parent.mkdir(parents=True, exist_ok=True)
        np.savez_compressed(cache_npz, arr=arr, ox=crop_ox, ny=crop_ny, sx=sx, sy=sy)
        return arr, crop_ox, crop_ny, sx, sy


def ensure_tlm_gdb(cache_dir: Path) -> Path:
    gdb_dir = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
    if gdb_dir.exists():
        return gdb_dir
    zip_path = cache_dir / "swisstlm3d_2026-02_2056_5728.gdb.zip"
    if not zip_path.exists():
        print(f"  [TLM download] {TLM_ZIP_URL}")
        subprocess.run(["curl", "-fsSL", "-o", str(zip_path), TLM_ZIP_URL], check=True)
    print("  [TLM extract] swissTLM3D_2026_LV95_LN02.gdb...")
    with zipfile.ZipFile(zip_path) as zf:
        for info in zf.infolist():
            rel = info.filename.replace("\\", "/")
            if rel.endswith("/"):
                continue
            target = cache_dir / rel
            target.parent.mkdir(parents=True, exist_ok=True)
            with zf.open(info) as src, open(target, "wb") as dst:
                dst.write(src.read())
    return gdb_dir


def load_heightmap_u16z(path: Path) -> tuple[np.ndarray, int]:
    raw_file = path.read_bytes()
    magic, ver, grid_res, min_y, scale, raw_bytes = struct.unpack("<4sIIffI", raw_file[:24])
    assert magic == b"RDHM" and ver == 2, f"Bad RDHM header in {path}"
    decompressed = zlib.decompress(raw_file[24:])
    assert len(decompressed) == raw_bytes
    zz = np.frombuffer(decompressed, dtype="<u2").reshape((grid_res, grid_res)).astype(np.int32)
    diff = ((zz >> 1) ^ -(zz & 1)).astype(np.int16).astype(np.int32)
    col0 = np.cumsum(diff[:, 0], dtype=np.int64) & 0xFFFF
    q = np.empty((grid_res, grid_res), dtype=np.uint16)
    q[:, 0] = col0.astype(np.uint16)
    row_cs = np.cumsum(diff[:, 1:], axis=1, dtype=np.int64)
    q[:, 1:] = ((col0[:, None] + row_cs) & 0xFFFF).astype(np.uint16)
    hm = min_y + q.astype(np.float32) * scale
    return hm, grid_res


def sample_bilinear(grid: np.ndarray, wx: float, wz: float) -> float:
    res = grid.shape[0]
    fx = np.clip((wx + HALF_EXTENT_M) / ARENA_SIZE_M * (res - 1), 0.0, res - 1.0001)
    fz = np.clip((wz + HALF_EXTENT_M) / ARENA_SIZE_M * (res - 1), 0.0, res - 1.0001)
    ix = int(fx)
    iz = int(fz)
    tx = fx - ix
    tz = fz - iz
    h00 = float(grid[iz, ix])
    h10 = float(grid[iz, ix + 1])
    h01 = float(grid[iz + 1, ix])
    h11 = float(grid[iz + 1, ix + 1])
    return (h00 * (1 - tx) + h10 * tx) * (1 - tz) + (h01 * (1 - tx) + h11 * tx) * tz


def sample_cog(arr: np.ndarray, ox: float, ny: float, sx: float, sy: float, e: float, n: float) -> float:
    col = int(round((e - ox) / sx))
    row = int(round((ny - n) / sy))
    if 0 <= row < arr.shape[0] and 0 <= col < arr.shape[1]:
        return float(arr[row, col])
    return 0.0


def sample_cog_max(arr: np.ndarray, ox: float, ny: float, sx: float, sy: float, e: float, n: float, rad_px: int = 4) -> float:
    col = int(round((e - ox) / sx))
    row = int(round((ny - n) / sy))
    r0 = max(0, row - rad_px)
    r1 = min(arr.shape[0], row + rad_px + 1)
    c0 = max(0, col - rad_px)
    c1 = min(arr.shape[1], col + rad_px + 1)
    if r0 >= r1 or c0 >= c1:
        return 0.0
    return float(arr[r0:r1, c0:c1].max())


def load_arbres_remarquables(cache_dir: Path, script_dir: Path) -> list[dict]:
    repo_json = script_dir / "arbres_remarquables_sion.json"
    cache_json = cache_dir / "arbres_remarquables.json"
    if repo_json.exists():
        data = json.loads(repo_json.read_text(encoding="utf-8"))
    elif cache_json.exists():
        data = json.loads(cache_json.read_text(encoding="utf-8"))
    else:
        req = urllib.request.Request(ARBRES_URL, headers={"User-Agent": "RustToDust-TreeBaker/1.0"})
        with urllib.request.urlopen(req, timeout=20) as r:
            raw = r.read()
        cache_json.write_bytes(raw)
        data = json.loads(raw)
    return data.get("features", [])


def map_remarkable_species(nom_latin: str) -> tuple[int, float, float]:
    """Map Ville de Sion arbres_remarquables Latin name -> (speciesId, minHeightM, trunkRadiusM). Never beech."""
    low = nom_latin.lower()
    if "sequoiadendron" in low:
        return SP_SEQUOIADENDRON, 28.0, 0.88
    if "cedrus" in low:
        return SP_CEDRUS, 20.0, 0.68
    if "platanus" in low:
        return SP_PLATANUS_MONUMENTAL, 22.0, 0.72
    if "aesculus" in low:
        return SP_PLATANUS_MONUMENTAL, 17.5, 0.56
    if "pinus" in low:
        return SP_PINUS_SYLVESTRIS, 17.0, 0.44
    if "quercus" in low:
        return SP_QUERCUS_PUBESCENS, 15.0, 0.48
    if "betula" in low:
        return SP_BETULA_PENDULA, 13.5, 0.28
    if "abies" in low or "taxus" in low or "picea" in low:
        return SP_PICEA_ABIES, 12.0, 0.36
    return SP_PLATANUS_ACERIFOLIA, 16.0, 0.45


def morton2d(x: int, y: int) -> int:
    def part1by1(n: int) -> int:
        n &= 0xFFFF
        n = (n | (n << 8)) & 0x00FF00FF
        n = (n | (n << 4)) & 0x0F0F0F0F
        n = (n | (n << 2)) & 0x33333333
        n = (n | (n << 1)) & 0x55555555
        return n
    return part1by1(x) | (part1by1(y) << 1)


def deterministic_rng(e: float, n: float) -> float:
    h = hashlib.blake2b(f"{e:.2f},{n:.2f}".encode(), digest_size=4).digest()
    return int.from_bytes(h, "little") / 4294967296.0


def classify_species(
    wx: float,
    wz: float,
    e: float,
    n: float,
    ground_y: float,
    slope: float,
    conifer_pct: float,
    is_riparian: bool,
    is_orchard: bool,
    rock_mask: float,
    u: float,
) -> tuple[int, float]:
    """Assign authentic Sion species (NO wild beech!) and realistic trunk radius."""
    if is_orchard:
        return SP_MALUS_ORCHARD, 0.14 + 0.06 * u

    if is_riparian:
        if u < 0.68:
            return SP_POPULUS_NIGRA, 0.32 + 0.14 * u
        return SP_BETULA_PENDULA, 0.18 + 0.08 * u

    # Dry rocky hills (Valere, Tourbillon, south-facing limestone slopes)
    in_valere_tourbillon = (-350.0 <= wx <= 550.0) and (-450.0 <= wz <= 250.0) and ground_y > 22.0
    if in_valere_tourbillon or rock_mask > 0.30 or (slope > 0.24 and ground_y < 110.0):
        if conifer_pct >= 55.0 or (u < 0.44 and ground_y > 35.0):
            return SP_PINUS_SYLVESTRIS, 0.28 + 0.12 * u
        return SP_QUERCUS_PUBESCENS, 0.26 + 0.14 * u

    # Higher slopes / ravines -> PinusSylvestris + PiceaAbies
    if ground_y > 90.0 or conifer_pct >= 55.0:
        if conifer_pct >= 72.0 or (ground_y > 125.0 and u < 0.62):
            return SP_PICEA_ABIES, 0.27 + 0.13 * u
        return SP_PINUS_SYLVESTRIS, 0.28 + 0.12 * u

    # Valley floor / urban parks & avenues (Planta, Old Town, Vissigen, Ronquoz)
    if ground_y < 18.0:
        if u < 0.46:
            return SP_PLATANUS_ACERIFOLIA, 0.32 + 0.14 * u
        if u < 0.76:
            return SP_POPULUS_NIGRA, 0.29 + 0.12 * u
        if u < 0.92:
            return SP_BETULA_PENDULA, 0.17 + 0.08 * u
        return SP_PINUS_SYLVESTRIS, 0.28 + 0.08 * u

    # Mid-slopes / vineyards & hedgerows
    if u < 0.45:
        return SP_QUERCUS_PUBESCENS, 0.26 + 0.12 * u
    if u < 0.78:
        return SP_PINUS_SYLVESTRIS, 0.28 + 0.11 * u
    return SP_BETULA_PENDULA, 0.17 + 0.08 * u


def load_existing_trees_bin(path: Path) -> list[dict]:
    """Load existing RDTR v1 trees_sion.bin placements as immutable base."""
    raw = path.read_bytes()
    if len(raw) < 16 or raw[:4] != b"RDTR":
        raise RuntimeError(f"Invalid RDTR binary: {path}")
    _, ver, count, _ = struct.unpack("<4sIII", raw[:16])
    if ver != 1 or len(raw) != 16 + count * 30:
        raise RuntimeError(f"Unexpected RDTR v{ver} length in {path}")
    out: list[dict] = []
    off = 16
    for _ in range(count):
        _tid, tx, tz, x, y, z, yaw, h, r, sp, var = struct.unpack("<HBBffffffBB", raw[off : off + 30])
        off += 30
        out.append({
            "tx": tx,
            "tz": tz,
            "x": x,
            "y": y,
            "z": z,
            "yaw": yaw,
            "height": h,
            "radius": r,
            "species": sp,
            "variant": var,
        })
    return out


def edge_feather_keep(wx: float, wz: float, gy: float, u: float) -> bool:
    """Organically feather tree density near the +-1536m arena perimeter (1270..1536m) with multi-scale noise."""
    edge_dist = HALF_EXTENT_M - max(abs(wx), abs(wz))
    if edge_dist >= 265.0:
        return True
    if edge_dist <= 10.0:
        return False
    # Deterministic multi-frequency meandering treeline contour (zero straight box wall!)
    n1 = 0.5 + 0.5 * math.sin(wx * 0.0085 + wz * 0.0062 + 1.3) * math.cos(wx * 0.0051 - wz * 0.0093 + 0.7)
    n2 = 0.5 + 0.5 * math.sin(wx * 0.023 - wz * 0.019 + 2.1) * math.cos(wx * 0.017 + wz * 0.027 + 0.4)
    n_edge = 0.65 * n1 + 0.35 * n2
    # Warped distance to edge: some forest tongues reach closer to 1536m while glades pull back to ~1280m
    elev_bias = max(-25.0, min(35.0, (gy - 40.0) * 0.25))
    eff_dist = edge_dist + (n_edge - 0.5) * 210.0 + elev_bias
    t = max(0.0, min(1.0, (eff_dist - 16.0) / 185.0))
    keep_prob = t * t * (3.0 - 2.0 * t)
    h = deterministic_rng(wx * 1.13 + 91.7, wz * 1.17 - 43.2)
    return h < keep_prob


def run_local_alpine_fill(
    sion_dir: Path,
    hm: np.ndarray,
    slope_grid: np.ndarray,
    rock_grid: np.ndarray,
    asphalt_grid: np.ndarray,
    water_grid: np.ndarray,
    is_blocked_xz,
    placed: list[dict],
    too_close,
    add_tree,
    sample_safe_max,
    target_trees: int = 18500,
) -> int:
    """Fast local offline alpine hillside & woodland fill pass using terrain_veg_density.png (0 network calls)."""
    veg_path = sion_dir / "terrain_veg_density.png"
    veg_rgba = imagecodecs.png_decode(veg_path.read_bytes()).astype(np.float32) / 255.0
    veg_grid = veg_rgba[..., :3].max(axis=-1) if veg_rgba.ndim == 3 else veg_rgba

    SLOPE_MAX = math.tan(math.radians(29.5))
    added = 0
    step_m = 6.2
    candidates: list[tuple[float, float, float, float]] = []

    row_idx = 0
    wz = -HALF_EXTENT_M + 14.0
    while wz <= HALF_EXTENT_M - 14.0:
        x_off = (step_m * 0.5) if (row_idx & 1) else 0.0
        wx = -HALF_EXTENT_M + 14.0 + x_off
        while wx <= HALF_EXTENT_M - 14.0:
            vd = sample_bilinear(veg_grid, wx, wz)
            gy = sample_bilinear(hm, wx, wz)
            if vd >= 0.26 or (gy > 32.0 and vd >= 0.16):
                u = deterministic_rng(wx + 2594150.0, 1120050.0 - wz)
                jx = wx + (u - 0.5) * 2.4
                jz = wz + (deterministic_rng(wx + 2594157.1, 1120046.7 - wz) - 0.5) * 2.4
                if abs(jx) < HALF_EXTENT_M - 10.0 and abs(jz) < HALF_EXTENT_M - 10.0:
                    if edge_feather_keep(jx, jz, gy, u):
                        candidates.append((-vd, u, jx, jz))
            wx += step_m
        wz += step_m * 0.866
        row_idx += 1

    # Densest alpine forest & woodland slopes first
    candidates.sort(key=lambda item: (item[0], item[2], item[3]))
    cap = min(MAX_TREES, target_trees)

    for neg_vd, u, wx, wz in candidates:
        if len(placed) >= cap:
            break
        gy = sample_bilinear(hm, wx, wz)
        in_oldtown = (-650.0 <= wx <= 120.0) and (-360.0 <= wz <= 240.0) and (gy < 24.0)
        min_sp = 7.6 if in_oldtown else 5.8
        if too_close(wx, wz, min_sp):
            continue
        if is_blocked_xz(wx, wz, pad=True, pad_m=4.2):
            continue
        if sample_safe_max(water_grid, wx, wz) >= 0.22:
            continue
        if sample_safe_max(asphalt_grid, wx, wz) >= 0.18:
            continue
        rock = sample_safe_max(rock_grid, wx, wz)
        slope = sample_safe_max(slope_grid, wx, wz)
        if rock >= 0.34 or slope > SLOPE_MAX:
            continue
        vd = -neg_vd
        # Authentic Valais ecological zoning (0 wild beech!)
        in_vt = (-380.0 <= wx <= 580.0) and (-480.0 <= wz <= 280.0) and (gy > 18.0)
        if gy > 110.0:
            sp = SP_PICEA_ABIES if u < 0.62 else SP_PINUS_SYLVESTRIS
            h = 11.0 + 13.0 * u
            rad = 0.26 + 0.18 * u
        elif in_vt or gy > 36.0 or rock > 0.22:
            if u < 0.48:
                sp = SP_PINUS_SYLVESTRIS
            elif u < 0.86:
                sp = SP_QUERCUS_PUBESCENS
            else:
                sp = SP_PICEA_ABIES
            h = 9.0 + 11.0 * u
            rad = 0.24 + 0.16 * u
        elif gy < 16.0:
            if u < 0.52:
                sp = SP_POPULUS_NIGRA
                h = 11.5 + 10.5 * u
                rad = 0.28 + 0.15 * u
            elif u < 0.84:
                sp = SP_QUERCUS_PUBESCENS
                h = 10.0 + 8.5 * u
                rad = 0.26 + 0.14 * u
            else:
                sp = SP_MALUS_ORCHARD
                h = 5.2 + 2.4 * u
                rad = 0.15 + 0.06 * u
        else:
            sp = SP_QUERCUS_PUBESCENS if u < 0.56 else SP_PINUS_SYLVESTRIS
            h = 9.5 + 9.5 * u
            rad = 0.25 + 0.14 * u

        h = max(4.2, min(36.0, h * (0.88 + 0.22 * vd)))
        rad = max(0.12, min(1.10, rad))
        if sp in (SP_PINUS_SYLVESTRIS, SP_QUERCUS_PUBESCENS, SP_POPULUS_NIGRA, SP_PICEA_ABIES) and h >= 9.0 and u < 0.55:
            var = 2
        else:
            var = 0 if (int(u * 1000) & 1) == 0 else 1

        add_tree(wx, wz, h, rad, sp, var, u * math.tau)
        added += 1

    print(f"  [LocalAlpineFill] Added {added:,d} hillside/woodland trees (total={len(placed):,d})")
    return added


# Cycle 2 + Cycle 3 camera safety bubbles (wx, wz, min_clear_radius_m) so hillside/courtyard
# garden fill never drops a stem directly in front of any calibrated reference camera.
CAMERA_CLEAR_ZONES = (
    (39.15, -218.68, 18.0),     # valere_majorie_clear
    (-401.62, -75.56, 20.0),    # place_de_la_planta
    (241.35, -512.00, 24.0),    # tourbillon_path
    (-595.40, -1168.80, 28.0),  # valere_tourbillon_hills_clear
    (-370.40, 414.94, 18.0),    # av_de_france
    (-174.40, -345.31, 16.0),   # rue_du_grand_pont
    (-245.18, -208.03, 14.0),   # cathedral_exterior
    (104.40, -349.51, 20.0),    # rue_des_chateaux
    (294.42, -486.57, 26.0),    # sion_oldtown_overview
    (83.56, -218.03, 18.0),     # sion_oldtown_east_view
    (-195.58, 295.37, 20.0),    # valere_basilica_approach
    (-266.73, 94.87, 14.0),     # place_du_midi
    (540.50, 377.76, 24.0),     # pont_rhone_dixence
)


def _in_camera_clear_zone(wx: float, wz: float) -> bool:
    for cx, cz, rad in CAMERA_CLEAR_ZONES:
        if (wx - cx) ** 2 + (wz - cz) ** 2 < rad * rad:
            return True
    return False


def run_hillside_mansion_canopy_pass(
    placed: list[dict],
    bldg_records: list[dict],
    hm: np.ndarray,
    slope_grid: np.ndarray,
    rock_grid: np.ndarray,
    asphalt_grid: np.ndarray,
    water_grid: np.ndarray,
    is_blocked_xz,
    target_total: int = 22200,
) -> list[dict]:
    """
    Cycle 3 Daria Rule 4 — Dress bare Clavau / northern hillside mansions & villa slopes
    (visible in valere_majorie_clear, sion_oldtown_east_view, valere_tourbillon_hills_clear,
    and sion_oldtown_overview) with realistic 3-tone Valais garden/courtyard/slope clusters:
      - ~35% dark evergreen conifers (PiceaAbies / PinusSylvestris)
      - ~40% warm golden-ochre broadleaves (QuercusPubescens / PlatanusAcerifolia)
      - ~25% bare silvery-grey winter crowns (BetulaPendula -> arch 6)
    Strictly building-collision-free, off roads/water/sheer cliffs, and clear of all cameras.
    Idempotent via spatial proximity deduplication.
    """
    cell_m = 8.0
    grid_buckets: dict[tuple[int, int], list[tuple[float, float]]] = {}
    for t in placed:
        cx = int(math.floor(t["x"] / cell_m))
        cz = int(math.floor(t["z"] / cell_m))
        grid_buckets.setdefault((cx, cz), []).append((t["x"], t["z"]))

    def too_close(wx: float, wz: float, min_dist: float) -> bool:
        cx = int(math.floor(wx / cell_m))
        cz = int(math.floor(wz / cell_m))
        r_cells = int(math.ceil(min_dist / cell_m))
        md2 = min_dist * min_dist
        for dz in range(-r_cells, r_cells + 1):
            for dx in range(-r_cells, r_cells + 1):
                pts = grid_buckets.get((cx + dx, cz + dz))
                if not pts:
                    continue
                for px, pz in pts:
                    if (px - wx) ** 2 + (pz - wz) ** 2 < md2:
                        return True
        return False

    def sample_safe_max(grid: np.ndarray, wx: float, wz: float) -> float:
        gh, gw = grid.shape
        fx = max(0.0, min(gw - 1.00001, (wx + HALF_EXTENT_M) / ARENA_SIZE_M * (gw - 1)))
        fz = max(0.0, min(gh - 1.00001, (wz + HALF_EXTENT_M) / ARENA_SIZE_M * (gh - 1)))
        nr = min(gh - 1, int(round(fz)))
        nc = min(gw - 1, int(round(fx)))
        return max(sample_bilinear(grid, wx, wz), float(grid[nr, nc]))

    def pick_valais_garden_species(wx: float, wz: float, gy: float, u: float) -> tuple[int, float, float, int]:
        u2 = deterministic_rng(wx * 1.37 + 19.3, wz * 0.89 - 41.7)
        if u < 0.35:
            # Dark evergreen conifer (spruce spire or Scots pine)
            sp = SP_PICEA_ABIES if u2 < 0.58 else SP_PINUS_SYLVESTRIS
            h = 10.5 + 8.0 * u2
            rad = 0.24 + 0.14 * u2
            var = 2 if (h >= 11.5 and u2 < 0.55) else (0 if (int(u2 * 1000) & 1) == 0 else 1)
        elif u < 0.75:
            # Warm golden-ochre broadleaf (downy oak or boulevard plane)
            sp = SP_QUERCUS_PUBESCENS if u2 < 0.78 else SP_PLATANUS_ACERIFOLIA
            h = 8.8 + 7.2 * u2
            rad = 0.24 + 0.14 * u2
            var = 2 if (sp == SP_QUERCUS_PUBESCENS and h >= 11.0 and u2 < 0.45) else (0 if (int(u2 * 1000) & 1) == 0 else 1)
        else:
            # Bare silvery-grey winter deciduous crown (BetulaPendula -> arch 6 in ClusterLodRenderer)
            sp = SP_BETULA_PENDULA
            h = 9.0 + 6.5 * u2
            rad = 0.18 + 0.09 * u2
            var = 0 if (int(u2 * 1000) & 1) == 0 else 1
        if gy > 95.0 and sp == SP_PLATANUS_ACERIFOLIA:
            sp = SP_QUERCUS_PUBESCENS
        return sp, h, rad, var

    def add_garden_tree(wx: float, wz: float, h: float, rad: float, sp: int, var: int, yaw: float) -> None:
        tx = max(0, min(TILE_GRID - 1, int(math.floor((wx + HALF_EXTENT_M) / TILE_SIZE_M))))
        tz = max(0, min(TILE_GRID - 1, int(math.floor((wz + HALF_EXTENT_M) / TILE_SIZE_M))))
        y = sample_bilinear(hm, wx, wz)
        placed.append({
            "tx": tx, "tz": tz, "x": wx, "y": y, "z": wz,
            "yaw": yaw, "height": h, "radius": rad,
            "species": sp, "variant": var,
        })
        cx = int(math.floor(wx / cell_m))
        cz = int(math.floor(wz / cell_m))
        grid_buckets.setdefault((cx, cz), []).append((wx, wz))

    cap = min(MAX_TREES - 120, target_total)
    SLOPE_MAX_GARDEN = math.tan(math.radians(32.5))
    SLOPE_MAX_SLOPE = math.tan(math.radians(30.5))

    # Pass A: Courtyard & garden clusters tightly hugging Clavau / northern hillside mansions
    garden_added = 0
    hillside_bldgs: list[tuple[float, float, float, float, float]] = []
    for b in bldg_records:
        cx, _, cz = b["center"]
        hx, _, hz = b["size"][0] * 0.5, b["size"][1] * 0.5, b["size"][2] * 0.5
        if not (-1200.0 <= cx <= 550.0 and -1250.0 <= cz <= -210.0):
            continue
        gy = sample_bilinear(hm, cx, cz)
        if gy < 20.0:
            continue
        # Exclude Valere / Tourbillon castle crag buildings themselves
        if 20.0 <= cx <= 350.0 and -520.0 <= cz <= -140.0 and gy > 60.0:
            continue
        hillside_bldgs.append((cx, cz, hx, hz, gy))

    # Deterministic order: prioritize the valere_majorie_clear & sion_oldtown_east_view hillside first
    hillside_bldgs.sort(key=lambda it: (it[1], it[0]))
    for cx, cz, hx, hz, gy in hillside_bldgs:
        if len(placed) >= cap:
            break
        base_r = math.hypot(hx, hz)
        base_ang = deterministic_rng(cx, cz) * math.tau
        placed_for_bldg = 0
        max_for_bldg = 3 if gy >= 32.0 else 2
        for k in range(7):
            if placed_for_bldg >= max_for_bldg or len(placed) >= cap:
                break
            ang = base_ang + k * (math.tau / 7.0) + (deterministic_rng(cx + k * 4.3, cz - k * 2.9) - 0.5) * 0.32
            dist = base_r + 2.8 + 6.5 * deterministic_rng(cx - k * 3.1, cz + k * 5.7)
            wx = cx + math.cos(ang) * dist
            wz = cz + math.sin(ang) * dist
            if abs(wx) >= HALF_EXTENT_M - 12.0 or abs(wz) >= HALF_EXTENT_M - 12.0:
                continue
            if _in_camera_clear_zone(wx, wz):
                continue
            if too_close(wx, wz, 5.0):
                continue
            if is_blocked_xz(wx, wz, pad=True, pad_m=1.6):
                continue
            if sample_safe_max(water_grid, wx, wz) >= 0.18:
                continue
            if sample_safe_max(asphalt_grid, wx, wz) >= 0.62:
                continue
            if sample_safe_max(rock_grid, wx, wz) >= 0.38:
                continue
            if sample_safe_max(slope_grid, wx, wz) > SLOPE_MAX_GARDEN:
                continue
            tgy = sample_bilinear(hm, wx, wz)
            u = deterministic_rng(wx + 2594150.0, 1120050.0 - wz)
            sp, h, rad, var = pick_valais_garden_species(wx, wz, tgy, u)
            add_garden_tree(wx, wz, h, rad, sp, var, u * math.tau)
            garden_added += 1
            placed_for_bldg += 1

    # Pass B: Fill bare sandy slope-lawn pockets between hillside villas (Z in [-1150, -280], X in [-1050, 450])
    slope_added = 0
    step_m = 10.5
    row_idx = 0
    wz = -1140.0
    while wz <= -280.0 and len(placed) < cap:
        x_off = (step_m * 0.5) if (row_idx & 1) else 0.0
        wx = -1040.0 + x_off
        while wx <= 440.0 and len(placed) < cap:
            u = deterministic_rng(wx + 2594150.0, 1120050.0 - wz)
            jx = wx + (u - 0.5) * 4.2
            jz = wz + (deterministic_rng(wx + 17.3, wz - 23.1) - 0.5) * 4.2
            gy = sample_bilinear(hm, jx, jz)
            # Stay strictly on residential/villa hillside belt (exclude Valere/Tourbillon castle rock crags)
            in_vt_crag = (20.0 <= jx <= 350.0) and (-520.0 <= jz <= -140.0) and (gy > 60.0)
            if (26.0 <= gy <= 190.0) and not in_vt_crag and not _in_camera_clear_zone(jx, jz):
                # Organic clumping wave so slopes have natural glades & garden groves rather than uniform grids
                clump = 0.5 + 0.5 * math.sin(jx * 0.031 + jz * 0.023) * math.cos(jx * 0.019 - jz * 0.029)
                if clump >= 0.34 and not too_close(jx, jz, 6.8):
                    if not is_blocked_xz(jx, jz, pad=True, pad_m=2.0):
                        if (sample_safe_max(water_grid, jx, jz) < 0.18
                                and sample_safe_max(asphalt_grid, jx, jz) < 0.62
                                and sample_safe_max(rock_grid, jx, jz) < 0.36
                                and sample_safe_max(slope_grid, jx, jz) <= SLOPE_MAX_SLOPE):
                            sp, h, rad, var = pick_valais_garden_species(jx, jz, gy, u)
                            add_garden_tree(jx, jz, h, rad, sp, var, u * math.tau)
                            slope_added += 1
            wx += step_m
        wz += step_m * 0.866
        row_idx += 1

    print(
        f"  [HillsideMansionCanopy] Added {garden_added:,d} mansion garden/courtyard trees + "
        f"{slope_added:,d} slope-lawn pocket trees (total={len(placed):,d}/{cap:,d})"
    )
    return placed


def apply_sion_lookdev_tree_curation(
    placed: list[dict],
    hm: np.ndarray,
    is_blocked_xz,
) -> list[dict]:
    """
    Cycle 2 + Cycle 3 photo-registered lookdev curation (LDV-L1..LDV-L4, C3-F2B):
      - LDV-L1 (valere_majorie_clear): convert the 3 foreground Valere-slope conifers
        to golden-autumn QuercusPubescens broadleaves matching refs/valere_majorie.jpg.
      - LDV-L2 (tourbillon_path): prune the vista-blocking upper-ridge spruce stems
        obstructing the open Tourbillon path sightline to Sion & Mont d'Orge.
      - LDV-L3 / LDV-L4 / C3-F2B: place authentic photo-registered landmark framing trees
        strictly outside building footprints:
          * Palais du Gouvernement (place_de_la_planta): 12 dense overlapping dark purple-burgundy
            ornamental plums + 2 tall prominent Italian cypresses flanking the central balcony +
            lush left/right green broadleaf framing groves.
          * Avenue de France: 6 golden-autumn boulevard plane trees + 1 left Italian cypress.
          * Cathedral Notre-Dame de Sion: 1 upright dark-green Italian cypress beside the
            nave/transept buttress + 1 blooming pink Valais rose bush + 1 far-left broadleaf crown.
          * Pont Rhone Dixence (Cycle 3): riparian willow/poplar treelines on both embankments +
            iconic tall Lombardy poplar on the right bank matching refs/pont_rhone_dixence.jpg.
          * Place du Midi (Cycle 3): far-left urban broadleaf framing tree + left Manor courtyard tree.
          * Rue des Chateaux (Cycle 3): upper-right hillside cypresses & broadleaf peeking over roofline.
    """
    # 1. LDV-L2: Prune Tourbillon path upper-ridge sightline-blocking stems
    #    (camera at (241.35, 157.70, -512.0) looking WSW toward Sion & Mont d'Orge)
    #    + Cycle 5: Feather distant southern mountainside scatter seam behind Valere (Z>920, Y>26)
    pruned_tourbillon = 0
    converted_valere = 0
    feathered_south = 0
    converted_south_conifer = 0
    kept: list[dict] = []
    for t in placed:
        wx, wy, wz = t["x"], t["y"], t["z"]
        # Narrow upper-ridge sightline corridor directly in front of Tourbillon path camera
        if (185.0 <= wx <= 230.0) and (-520.0 <= wz <= -476.0) and (wy >= 140.0):
            pruned_tourbillon += 1
            continue
        # Cycle 5 (valere_tourbillon_hills_clear): Smoothly feather & conifer-blend the distant southern
        # mountainside behind Valere (Z>920, Y>26) so it never forms an isolated pale-green speckled patch
        # that stops abruptly against the outer Alps backdrop at Z=1536m.
        if wz > 920.0 and wy > 26.0:
            n_contour = (
                0.55 * math.sin(wx * 0.0065 + wz * 0.0042 + 1.1)
                + 0.45 * math.cos(wx * 0.0155 - wz * 0.0110 + 0.6)
            )
            eff_z = wz + n_contour * 130.0
            eff_y = wy + n_contour * 28.0
            # Fade density smoothly from 100% at eff_z=960m down to 0% by eff_z=1320m (or eff_y=145m)
            t_z = max(0.0, min(1.0, (1320.0 - eff_z) / 360.0))
            t_y = max(0.0, min(1.0, (148.0 - eff_y) / 118.0))
            keep_p = (t_z * t_z * (3.0 - 2.0 * t_z)) * (t_y * t_y * (3.0 - 2.0 * t_y))
            if deterministic_rng(wx * 1.31 + 17.4, wz * 0.97 - 63.8) > keep_p:
                feathered_south += 1
                continue
            if t["species"] not in (SP_PICEA_ABIES, SP_CEDRUS, SP_SEQUOIADENDRON):
                t = dict(t)
                t["species"] = SP_PICEA_ABIES
                t["height"] = min(t["height"], 13.5)
                converted_south_conifer += 1
        # LDV-L1: Convert the 3 foreground conifers in valere_majorie_clear into golden-autumn broadleaves
        if ((abs(wx - 32.06) < 2.0 and abs(wz - (-216.02)) < 2.0)
                or (abs(wx - 21.86) < 2.0 and abs(wz - (-226.80)) < 2.0)
                or (abs(wx - 7.41) < 2.0 and abs(wz - (-216.62)) < 2.0)):
            t = dict(t)
            t["species"] = SP_QUERCUS_PUBESCENS
            t["variant"] = 0
            if abs(wx - 21.86) < 2.0 and abs(wz - (-226.80)) < 2.0:
                t["height"] = 21.8
            converted_valere += 1
        # Idempotent cleanup of prior curated Palais balustrade terrace trees before Cycle 3 re-placement
        if (-360.5 <= wx <= -340.5) and (-151.0 <= wz <= -119.5):
            continue
        kept.append(t)

    # 2. LDV-L3, LDV-L4 & Cycle 3: Curated photo-registered landmark framing trees (idempotent by proximity)
    #    Tuple: (wx, wz, height_m, radius_m, species, variant, yaw_rad)
    CURATED_LANDMARK_TREES = [
        # --- Place de la Planta (Palais du Gouvernement balustrade & framing, Cycle 5 denser rounded plums + clear pediment) ---
        # 13 organically varied dark purple-burgundy ornamental plums (Prunus cerasifera 'Nigra')
        # lush low rounded heights (7.2..9.8m) hugging the balustrade so the 2nd/3rd floors & gold pediment breathe
        (-356.2, -145.4,  8.0, 0.26, SP_QUERCUS_PUBESCENS, 0, 0.42),
        (-354.9, -142.8,  9.5, 0.34, SP_QUERCUS_PUBESCENS, 1, 1.87),
        (-353.6, -140.2,  8.4, 0.28, SP_QUERCUS_PUBESCENS, 0, 3.15),
        (-352.3, -137.8,  9.8, 0.35, SP_QUERCUS_PUBESCENS, 1, 4.62),
        (-351.2, -135.4,  8.8, 0.30, SP_QUERCUS_PUBESCENS, 0, 5.74),
        (-350.0, -132.8,  9.6, 0.34, SP_QUERCUS_PUBESCENS, 1, 1.12),
        (-348.8, -130.2,  8.5, 0.29, SP_QUERCUS_PUBESCENS, 0, 2.58),
        (-347.8, -127.6,  9.4, 0.33, SP_QUERCUS_PUBESCENS, 1, 4.05),
        (-347.6, -125.0,  7.8, 0.25, SP_QUERCUS_PUBESCENS, 0, 5.31),
        (-346.4, -123.2,  9.1, 0.32, SP_QUERCUS_PUBESCENS, 1, 0.78),
        (-344.6, -121.6,  7.6, 0.26, SP_QUERCUS_PUBESCENS, 0, 2.24),
        # Second inner-front stagger plums with lower varied crowns to close balustrade gaps organically
        (-352.6, -141.6,  7.2, 0.24, SP_QUERCUS_PUBESCENS, 1, 3.71),
        (-349.0, -131.6,  8.0, 0.28, SP_QUERCUS_PUBESCENS, 0, 5.09),
        # Twin Italian cypresses cleanly flanking the 2nd-floor central balcony BELOW the cornice & gold pediment (routed to arch 8)
        (-350.2, -138.4, 11.2, 0.22, SP_PICEA_ABIES, 0, 0.8),
        (-347.8, -133.4, 11.5, 0.22, SP_PICEA_ABIES, 1, 2.3),
        # Far-left and far-right lush green broadleaf framing groves (matching refs/place_de_la_planta.jpg)
        (-364.0, -162.0, 14.8, 0.40, SP_QUERCUS_PUBESCENS, 0, 1.2),
        (-361.2, -156.5, 13.2, 0.36, SP_QUERCUS_PUBESCENS, 1, 2.8),
        (-334.0, -102.0, 11.4, 0.32, SP_QUERCUS_PUBESCENS, 1, 3.9),
        (-337.2, -108.5, 10.6, 0.30, SP_QUERCUS_PUBESCENS, 0, 5.2),
        # --- Avenue de France (lush overlapping golden-autumn boulevard plane row + left Italian cypress) ---
        # Left tall upright Italian cypress behind roundabout & clear of traffic light (routed to arch 8)
        (-455.0,  417.5, 11.2, 0.22, SP_PICEA_ABIES, 0, 1.1),
        # 7 golden-autumn boulevard plane trees (routed to arch 10) forming a full continuous avenue canopy
        (-426.0,  402.0, 11.6, 0.32, SP_PLATANUS_ACERIFOLIA, 0, 0.5),
        (-440.0,  403.0, 12.2, 0.34, SP_PLATANUS_ACERIFOLIA, 1, 1.9),
        (-453.0,  399.5, 12.6, 0.35, SP_PLATANUS_ACERIFOLIA, 0, 3.2),
        (-460.0,  397.5, 12.4, 0.34, SP_PLATANUS_ACERIFOLIA, 1, 2.5),
        (-467.0,  395.5, 13.0, 0.35, SP_PLATANUS_ACERIFOLIA, 1, 4.4),
        (-482.0,  391.0, 12.4, 0.33, SP_PLATANUS_ACERIFOLIA, 0, 5.6),
        (-497.0,  387.5, 11.8, 0.31, SP_PLATANUS_ACERIFOLIA, 1, 0.9),
        # --- Cathedral Notre-Dame de Sion (iconic buttress cypress + pink rose bush + left broadleaf, LDV-L4A) ---
        # Tall lush dark-green Italian cypress beside nave/transept buttress (routed to arch 8, low skirt)
        (-258.5, -220.5, 11.2, 0.22, SP_PICEA_ABIES, 0, 2.1),
        # Blooming pink Valais rose bush beside the left crucifix shrine (routed to compact shrub arch 4, scaled to ~1.35m in ClusterLodRenderer)
        (-268.5, -217.2,  4.2, 0.14, SP_QUERCUS_PUBESCENS, 0, 1.4),
        # Far-left overhanging summer-green broadleaf crown next to bell tower
        (-277.0, -209.0, 14.8, 0.38, SP_QUERCUS_PUBESCENS, 0, 4.2),
        # --- Pont Rhone Dixence (Cycle 3: riparian willow/poplar banks + iconic right-bank Lombardy poplar) ---
        # Right bank lush riparian willow/alder/poplar treeline (matching refs/pont_rhone_dixence.jpg)
        ( 494.5,  398.6,  9.4, 0.24, SP_POPULUS_NIGRA, 0, 0.7),
        ( 477.3,  423.3, 10.6, 0.27, SP_POPULUS_NIGRA, 1, 2.1),
        ( 460.2,  448.0, 11.2, 0.29, SP_POPULUS_NIGRA, 0, 3.5),
        ( 441.4,  471.5, 12.4, 0.31, SP_POPULUS_NIGRA, 1, 4.8),
        # Iconic tall right-bank Lombardy poplar rising above industrial roof
        ( 421.2,  493.7, 22.8, 0.44, SP_POPULUS_NIGRA, 0, 1.4),
        ( 402.0,  516.8, 11.8, 0.29, SP_POPULUS_NIGRA, 1, 2.9),
        ( 385.3,  541.8, 10.4, 0.26, SP_POPULUS_NIGRA, 0, 5.1),
        # Left bank riparian willow/poplar reinforcement toward Pont de Chandoline
        ( 516.4,  454.5, 12.5, 0.32, SP_POPULUS_NIGRA, 1, 1.6),
        ( 499.2,  479.2, 13.8, 0.34, SP_POPULUS_NIGRA, 0, 3.2),
        ( 464.9,  528.6, 14.2, 0.35, SP_POPULUS_NIGRA, 1, 4.6),
        ( 430.6,  578.0, 12.0, 0.30, SP_POPULUS_NIGRA, 0, 0.4),
        # --- Rue des Chateaux (Cycle 3: upper-right hillside cypress & broadleaf peeking over stone roof) ---
        (  90.0, -364.0, 12.4, 0.23, SP_PICEA_ABIES,         0, 0.9),
        (  85.0, -364.0, 13.8, 0.24, SP_PICEA_ABIES,         1, 2.4),
        (  78.0, -365.0, 10.8, 0.28, SP_QUERCUS_PUBESCENS,   0, 4.1),
    ]

    added_curated = 0
    for wx, wz, h, rad, sp, var, yaw in CURATED_LANDMARK_TREES:
        if is_blocked_xz(wx, wz, pad=False, pad_m=0.0):
            print(f"  [Curate] WARNING: skipped blocked landmark tree at ({wx:.1f}, {wz:.1f})")
            continue
        # Idempotent: replace any existing tree within 1.5m of this exact curated spot
        kept = [t for t in kept if (t["x"] - wx) ** 2 + (t["z"] - wz) ** 2 >= 2.25]
        tx = max(0, min(TILE_GRID - 1, int(math.floor((wx + HALF_EXTENT_M) / TILE_SIZE_M))))
        tz = max(0, min(TILE_GRID - 1, int(math.floor((wz + HALF_EXTENT_M) / TILE_SIZE_M))))
        y = sample_bilinear(hm, wx, wz)
        kept.append({
            "tx": tx, "tz": tz, "x": wx, "y": y, "z": wz,
            "yaw": yaw, "height": h, "radius": rad,
            "species": sp, "variant": var,
        })
        added_curated += 1

    print(
        f"  [LookdevCurate] Pruned {pruned_tourbillon} Tourbillon sightline stems, "
        f"feathered {feathered_south} / conifer-blended {converted_south_conifer} south-slope trees, "
        f"converted {converted_valere} Valere foreground conifers->broadleaf, "
        f"placed {added_curated} LDV-L3 landmark framing trees (total={len(kept):,d})"
    )
    return kept


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("--cache-dir", type=Path, default=Path.home() / "nibu-ci" / "sion-cache")
    parser.add_argument("--sion-dir", type=Path, default=Path(__file__).resolve().parents[3] / "assets" / "maps" / "sion")
    parser.add_argument("--local-alpine-fill", action="store_true",
                        help="Preserve existing trees_sion.bin and run fast offline alpine hillside fill (0 network downloads)")
    parser.add_argument("--curate-only", action="store_true",
                        help="Apply deterministic Cycle 2 lookdev pruning & landmark framing curation to existing trees_sion.bin")
    parser.add_argument("--check-freshness", action="store_true",
                        help="Verify trees_sion.bin is not older than active overrides/foliage/*.json and exit")
    parser.add_argument("--target-trees", type=int, default=19500)
    args = parser.parse_args()

    script_dir = Path(__file__).resolve().parent
    sion_dir: Path = args.sion_dir
    repo_root = sion_dir.parent.parent.parent
    if args.check_freshness:
        sion_overrides.check_overrides_freshness(repo_root)
        print("[TreeBaker] Overrides freshness check PASS")
        return
    foliage_overrides = sion_overrides.load_foliage_overrides(repo_root)
    if foliage_overrides:
        print(f"[TreeBaker] Loaded {len(foliage_overrides)} foliage override(s) from overrides/foliage/")
    cache_dir: Path = args.cache_dir
    cache_dir.mkdir(parents=True, exist_ok=True)

    meta = json.loads((sion_dir / "metadata.json").read_text(encoding="utf-8"))
    cE = float(meta["centerE"])
    cN = float(meta["centerN"])
    e0, e1 = cE - HALF_EXTENT_M, cE + HALF_EXTENT_M
    n0, n1 = cN - HALF_EXTENT_M, cN + HALF_EXTENT_M
    bbox = (e0, n0, e1, n1)

    print("[TreeBaker] Loading heightmap_05m.u16z, buildings_manifest.json & terrain_surface_mask.png...")
    hm, hm_res = load_heightmap_u16z(sion_dir / "heightmap_05m.u16z")
    grad_z, grad_x = np.gradient(hm, 0.5)
    slope_grid = np.hypot(grad_x, grad_z).astype(np.float32)

    if imagecodecs is not None:
        mask_rgba = imagecodecs.png_decode((sion_dir / "terrain_surface_mask.png").read_bytes()).astype(np.float32) / 255.0
    else:
        mask_rgba = np.asarray(Image.open(sion_dir / "terrain_surface_mask.png").convert("RGBA"), dtype=np.float32) / 255.0
    rock_grid = mask_rgba[..., 0]
    asphalt_grid = mask_rgba[..., 2]
    water_grid = mask_rgba[..., 3]

    bldg_data = json.loads((sion_dir / "buildings_manifest.json").read_text(encoding="utf-8"))
    if STRtree is not None:
        bldg_boxes = []
        for b in bldg_data["buildings"]:
            cx, _, cz = b["center"]
            hx, _, hz = b["size"][0] * 0.5, b["size"][1] * 0.5, b["size"][2] * 0.5
            bldg_boxes.append(shp_box(cx - hx, cz - hz, cx + hx, cz + hz))
        bldg_tree = STRtree(bldg_boxes)

        def is_blocked_xz(wx: float, wz: float, pad: bool = True, pad_m: float = 1.2) -> bool:
            if abs(wx) >= HALF_EXTENT_M - 3.0 or abs(wz) >= HALF_EXTENT_M - 3.0:
                return True
            if sample_bilinear(water_grid, wx, wz) >= 0.40:
                return True
            query_geom = shp_box(wx - pad_m, wz - pad_m, wx + pad_m, wz + pad_m) if pad else Point(wx, wz)
            hits = bldg_tree.query(query_geom, predicate="intersects")
            return len(hits) > 0
    else:
        bldg_arr = np.array(
            [[b["center"][0] - b["size"][0] * 0.5, b["center"][2] - b["size"][2] * 0.5,
              b["center"][0] + b["size"][0] * 0.5, b["center"][2] + b["size"][2] * 0.5]
             for b in bldg_data["buildings"]],
            dtype=np.float32,
        )

        def is_blocked_xz(wx: float, wz: float, pad: bool = True, pad_m: float = 1.2) -> bool:
            if abs(wx) >= HALF_EXTENT_M - 3.0 or abs(wz) >= HALF_EXTENT_M - 3.0:
                return True
            if sample_bilinear(water_grid, wx, wz) >= 0.40:
                return True
            pm = pad_m if pad else 0.0
            return bool(np.any(
                (bldg_arr[:, 0] <= wx + pm) & (bldg_arr[:, 2] >= wx - pm) &
                (bldg_arr[:, 1] <= wz + pm) & (bldg_arr[:, 3] >= wz - pm)
            ))

    if args.curate_only:
        out_path = sion_dir / "trees_sion.bin"
        base_trees = load_existing_trees_bin(out_path)
        print(f"[TreeBaker] --curate-only: loaded {len(base_trees):,d} base trees from {out_path.name}")
        placed = run_hillside_mansion_canopy_pass(
            base_trees, bldg_data["buildings"], hm, slope_grid, rock_grid, asphalt_grid, water_grid,
            is_blocked_xz, target_total=min(MAX_TREES - 120, max(args.target_trees, 22200)),
        )
        placed = apply_sion_lookdev_tree_curation(placed, hm, is_blocked_xz)
        if foliage_overrides:
            placed = sion_overrides.apply_foliage_overrides(
                placed, foliage_overrides, lambda wx, wz: sample_bilinear(hm, wx, wz),
                TILE_GRID, HALF_EXTENT_M, TILE_SIZE_M,
            )
            print(f"[TreeBaker] Applied {len(foliage_overrides)} foliage override(s) (non-destructive post-curation)")
        placed.sort(key=lambda t: (
            t["tx"], t["tz"],
            morton2d(
                max(0, min(65535, int((t["x"] + HALF_EXTENT_M) / ARENA_SIZE_M * 65535))),
                max(0, min(65535, int((t["z"] + HALF_EXTENT_M) / ARENA_SIZE_M * 65535))),
            ),
            t["x"], t["z"],
        ))
        assert len(placed) <= MAX_TREES, f"Exceeded {MAX_TREES}: {len(placed)}"
        assert all(0 <= t["species"] <= 9 for t in placed), "Invalid species ID"
        header = struct.pack("<4sIII", b"RDTR", 1, len(placed), 0)
        chunks = [header]
        sp_counts = [0] * 10
        for tree_id, t in enumerate(placed):
            sp_counts[t["species"]] += 1
            chunks.append(struct.pack(
                "<HBBffffffBB",
                tree_id, t["tx"], t["tz"], t["x"], t["y"], t["z"],
                t["yaw"], t["height"], t["radius"], t["species"], t["variant"],
            ))
        out_bytes = b"".join(chunks)
        out_path.write_bytes(out_bytes)
        print(f"[TreeBaker] Wrote {out_path} ({len(out_bytes):,} bytes, {len(placed):,d} trees)")
        for sid, cnt in enumerate(sp_counts):
            print(f"  Species {sid} ({SPECIES_NAMES[sid]}): {cnt}")
        return

    if args.local_alpine_fill:
        out_path = sion_dir / "trees_sion.bin"
        base_trees = load_existing_trees_bin(out_path)
        print(f"[TreeBaker] --local-alpine-fill: loaded {len(base_trees):,d} base trees from {out_path.name}")
        placed: list[dict] = []
        cell_m = 8.0
        grid_buckets: dict[tuple[int, int], list[tuple[float, float]]] = {}

        def too_close_local(wx: float, wz: float, min_dist: float) -> bool:
            cx = int(math.floor(wx / cell_m))
            cz = int(math.floor(wz / cell_m))
            r_cells = int(math.ceil(min_dist / cell_m))
            md2 = min_dist * min_dist
            for dz in range(-r_cells, r_cells + 1):
                for dx in range(-r_cells, r_cells + 1):
                    pts = grid_buckets.get((cx + dx, cz + dz))
                    if not pts:
                        continue
                    for px, pz in pts:
                        if (px - wx) ** 2 + (pz - wz) ** 2 < md2:
                            return True
            return False

        def add_tree_local(wx: float, wz: float, height_m: float, radius_m: float, species: int, variant: int, yaw: float) -> None:
            tx = max(0, min(TILE_GRID - 1, int(math.floor((wx + HALF_EXTENT_M) / TILE_SIZE_M))))
            tz = max(0, min(TILE_GRID - 1, int(math.floor((wz + HALF_EXTENT_M) / TILE_SIZE_M))))
            y = sample_bilinear(hm, wx, wz)
            placed.append({
                "tx": tx, "tz": tz, "x": wx, "y": y, "z": wz,
                "yaw": yaw, "height": height_m, "radius": radius_m,
                "species": species, "variant": variant,
            })
            cx = int(math.floor(wx / cell_m))
            cz = int(math.floor(wz / cell_m))
            grid_buckets.setdefault((cx, cz), []).append((wx, wz))

        def sample_safe_max_local(grid: np.ndarray, wx: float, wz: float) -> float:
            gh, gw = grid.shape
            fx = max(0.0, min(gw - 1.00001, (wx + HALF_EXTENT_M) / ARENA_SIZE_M * (gw - 1)))
            fz = max(0.0, min(gh - 1.00001, (wz + HALF_EXTENT_M) / ARENA_SIZE_M * (gh - 1)))
            nr = min(gh - 1, int(round(fz)))
            nc = min(gw - 1, int(round(fx)))
            return max(sample_bilinear(grid, wx, wz), float(grid[nr, nc]))

        pruned_base = 0
        pruned_cliff = 0
        pruned_edge = 0
        pruned_urban = 0
        SLOPE_PRUNE = math.tan(math.radians(30.5))
        # Always preserve monumental / remarkable species (Sequoiadendron, Cedrus, PlatanusMonumental)
        MONUMENTAL_SPECIES = (SP_SEQUOIADENDRON, SP_CEDRUS, SP_PLATANUS_MONUMENTAL)
        for t in base_trees:
            wx, wz = t["x"], t["z"]
            is_mon = t["species"] in MONUMENTAL_SPECIES
            if is_blocked_xz(wx, wz, pad=not is_mon, pad_m=3.6 if not is_mon else 0.0):
                pruned_base += 1
                continue
            if sample_safe_max_local(water_grid, wx, wz) >= 0.22:
                pruned_base += 1
                continue
            if not is_mon:
                gy = sample_bilinear(hm, wx, wz)
                rock = sample_safe_max_local(rock_grid, wx, wz)
                slope = sample_safe_max_local(slope_grid, wx, wz)
                if rock >= 0.34 or slope > SLOPE_PRUNE:
                    pruned_cliff += 1
                    continue
                if not edge_feather_keep(wx, wz, gy, deterministic_rng(wx, wz)):
                    pruned_edge += 1
                    continue
                in_oldtown = (-650.0 <= wx <= 120.0) and (-360.0 <= wz <= 240.0) and (gy < 24.0)
                if in_oldtown and too_close_local(wx, wz, 7.2):
                    pruned_urban += 1
                    continue
            placed.append(t)
            cx = int(math.floor(wx / cell_m))
            cz = int(math.floor(wz / cell_m))
            grid_buckets.setdefault((cx, cz), []).append((wx, wz))
        print(f"  [LocalAlpineFill] Kept {len(placed):,d}/{len(base_trees):,d} base trees "
              f"(pruned bldg/water={pruned_base}, cliff/rock={pruned_cliff}, edge={pruned_edge}, oldtown={pruned_urban})")

        run_local_alpine_fill(
            sion_dir, hm, slope_grid, rock_grid, asphalt_grid, water_grid,
            is_blocked_xz, placed, too_close_local, add_tree_local, sample_safe_max_local,
            target_trees=args.target_trees,
        )
        placed = run_hillside_mansion_canopy_pass(
            placed, bldg_data["buildings"], hm, slope_grid, rock_grid, asphalt_grid, water_grid,
            is_blocked_xz, target_total=min(MAX_TREES - 120, max(args.target_trees, 22200)),
        )
        placed = apply_sion_lookdev_tree_curation(placed, hm, is_blocked_xz)
        if foliage_overrides:
            placed = sion_overrides.apply_foliage_overrides(
                placed, foliage_overrides, lambda wx, wz: sample_bilinear(hm, wx, wz),
                TILE_GRID, HALF_EXTENT_M, TILE_SIZE_M,
            )
            print(f"[TreeBaker] Applied {len(foliage_overrides)} foliage override(s) (non-destructive post-curation)")

        placed.sort(key=lambda t: (
            t["tx"], t["tz"],
            morton2d(
                max(0, min(65535, int((t["x"] + HALF_EXTENT_M) / ARENA_SIZE_M * 65535))),
                max(0, min(65535, int((t["z"] + HALF_EXTENT_M) / ARENA_SIZE_M * 65535))),
            ),
            t["x"], t["z"],
        ))
        assert len(placed) <= MAX_TREES, f"Exceeded {MAX_TREES}: {len(placed)}"
        assert all(0 <= t["species"] <= 9 for t in placed), "Invalid species ID"

        header = struct.pack("<4sIII", b"RDTR", 1, len(placed), 0)
        chunks = [header]
        sp_counts = [0] * 10
        for tree_id, t in enumerate(placed):
            sp_counts[t["species"]] += 1
            chunks.append(struct.pack(
                "<HBBffffffBB",
                tree_id, t["tx"], t["tz"], t["x"], t["y"], t["z"],
                t["yaw"], t["height"], t["radius"], t["species"], t["variant"],
            ))
        out_bytes = b"".join(chunks)
        out_path.write_bytes(out_bytes)
        print(f"[TreeBaker] Wrote {out_path} ({len(out_bytes):,} bytes, {len(placed):,d} trees)")
        for sid, cnt in enumerate(sp_counts):
            print(f"  Species {sid} ({SPECIES_NAMES[sid]}): {cnt}")
        return

    print("[TreeBaker] Fetching/caching Swisstopo COGs (VHM 2022, waldmischungsgrad, uferbestockung)...")
    vhm_arr, vhm_ox, vhm_ny, vhm_sx, vhm_sy = read_cog_window(VHM_2022_URL, cache_dir / "sion_vhm_2022.npz", e0, n0, e1, n1, 0.0)
    wmg_arr, wmg_ox, wmg_ny, wmg_sx, wmg_sy = read_cog_window(WALDMISCH_URL, cache_dir / "sion_waldmisch.npz", e0, n0, e1, n1, 50.0)
    ufer_arr, ufer_ox, ufer_ny, ufer_sx, ufer_sy = read_cog_window(UFER_URL, cache_dir / "sion_ufer.npz", e0, n0, e1, n1, 0.0)

    print("[TreeBaker] Reading swissTLM3D TLM_EINZELBAUM, TLM_BODENBEDECKUNG & TLM_NUTZUNGSAREAL...")
    gdb_path = ensure_tlm_gdb(cache_dir)
    _, _, ein_geoms, _ = pyogrio.raw.read(str(gdb_path), layer="TLM_EINZELBAUM", bbox=bbox)

    bb_meta, _, bb_geoms, bb_fields = pyogrio.raw.read(str(gdb_path), layer="TLM_BODENBEDECKUNG", bbox=bbox)
    bb_obj_idx = list(bb_meta["fields"]).index("OBJEKTART")
    forest_polys = []
    water_polys = []
    for g_bytes, obj in zip(bb_geoms, bb_fields[bb_obj_idx]):
        if obj in (12, 13, 6, 14):  # Wald, Wald offen, Gebueschwald, Gehoelz
            forest_polys.append(shp_wkb.loads(g_bytes))
        elif obj in (5, 10):  # Fliessgewaesser, Stehendes Gewaesser (Cut 13f-3b fix: was (1,2) Fels!)
            water_polys.append(shp_wkb.loads(g_bytes))
    forest_tree = STRtree(forest_polys) if forest_polys else None
    tlm_water_tree = STRtree(water_polys) if water_polys else None

    na_meta, _, na_geoms, na_fields = pyogrio.raw.read(str(gdb_path), layer="TLM_NUTZUNGSAREAL", bbox=bbox)
    na_obj_idx = list(na_meta["fields"]).index("OBJEKTART")
    orchard_polys = []
    park_polys = []
    for g_bytes, obj in zip(na_geoms, na_fields[na_obj_idx]):
        if obj == 15:  # Obstanlage
            orchard_polys.append(shp_wkb.loads(g_bytes))
        elif obj in (16, 6):  # Oeff. Parkareal, Friedhof
            park_polys.append(shp_wkb.loads(g_bytes))
    orchard_tree = STRtree(orchard_polys) if orchard_polys else None
    park_tree = STRtree(park_polys) if park_polys else None

    st_meta, _, st_geoms, st_fields = pyogrio.raw.read(
        str(gdb_path), layer="TLM_STRASSE", bbox=bbox, columns=["OBJEKTART", "KUNSTBAUTE"]
    )
    st_obj_idx = list(st_meta["fields"]).index("OBJEKTART")
    st_kun_idx = list(st_meta["fields"]).index("KUNSTBAUTE")
    arterial_lines = []
    for g_bytes, obj, kun in zip(st_geoms, st_fields[st_obj_idx], st_fields[st_kun_idx]):
        if int(kun) == 1000:
            continue
        if int(obj) in (0, 1, 2, 6, 8, 20):  # A9 Autobahn, Ausfahrt/Einfahrt, Route d'Aproz & major arterials
            arterial_lines.append(shp_wkb.loads(g_bytes))
    arterial_tree = STRtree(arterial_lines) if arterial_lines else None

    def is_in_tlm_water(e: float, n: float) -> bool:
        if tlm_water_tree is None:
            return False
        return len(tlm_water_tree.query(Point(e, n), predicate="intersects")) > 0

    def is_in_orchard(e: float, n: float) -> bool:
        if orchard_tree is None:
            return False
        return len(orchard_tree.query(Point(e, n), predicate="intersects")) > 0

    def is_in_park(e: float, n: float) -> bool:
        if park_tree is None:
            return False
        return len(park_tree.query(Point(e, n), predicate="intersects")) > 0

    def is_near_arterial(e: float, n: float, dist_m: float = 26.0) -> bool:
        if arterial_tree is None:
            return False
        return len(arterial_tree.query(shp_box(e - dist_m, n - dist_m, e + dist_m, n + dist_m), predicate="intersects")) > 0

    placed: list[dict] = []
    # Spatial hash grid (cell = 8m) for fast min-spacing deduplication
    cell_m = 8.0
    grid_buckets: dict[tuple[int, int], list[tuple[float, float]]] = {}

    def too_close(wx: float, wz: float, min_dist: float) -> bool:
        cx = int(math.floor(wx / cell_m))
        cz = int(math.floor(wz / cell_m))
        r_cells = int(math.ceil(min_dist / cell_m))
        md2 = min_dist * min_dist
        for dz in range(-r_cells, r_cells + 1):
            for dx in range(-r_cells, r_cells + 1):
                pts = grid_buckets.get((cx + dx, cz + dz))
                if not pts:
                    continue
                for px, pz in pts:
                    if (px - wx) ** 2 + (pz - wz) ** 2 < md2:
                        return True
        return False

    def add_tree(wx: float, wz: float, height_m: float, radius_m: float, species: int, variant: int, yaw: float) -> None:
        tx = max(0, min(TILE_GRID - 1, int(math.floor((wx + HALF_EXTENT_M) / TILE_SIZE_M))))
        tz = max(0, min(TILE_GRID - 1, int(math.floor((wz + HALF_EXTENT_M) / TILE_SIZE_M))))
        y = sample_bilinear(hm, wx, wz)
        placed.append({
            "tx": tx,
            "tz": tz,
            "x": wx,
            "y": y,
            "z": wz,
            "yaw": yaw,
            "height": height_m,
            "radius": radius_m,
            "species": species,
            "variant": variant,
        })
        cx = int(math.floor(wx / cell_m))
        cz = int(math.floor(wz / cell_m))
        grid_buckets.setdefault((cx, cz), []).append((wx, wz))

    def sample_safe_max(grid: np.ndarray, wx: float, wz: float) -> float:
        gh, gw = grid.shape
        fx = max(0.0, min(gw - 1.00001, (wx + HALF_EXTENT_M) / ARENA_SIZE_M * (gw - 1)))
        fz = max(0.0, min(gh - 1.00001, (wz + HALF_EXTENT_M) / ARENA_SIZE_M * (gh - 1)))
        nr = min(gh - 1, int(round(fz)))
        nc = min(gw - 1, int(round(fx)))
        return max(sample_bilinear(grid, wx, wz), float(grid[nr, nc]))

    SLOPE_MAX_COPSE = math.tan(math.radians(34.5))
    SLOPE_MAX_SOLO = math.tan(math.radians(35.5))
    SLOPE_MAX_REMARK = math.tan(math.radians(45.0))

    # 1. Ville de Sion Arbres Remarquables (exact coordinates, off road asphalt and sheer cliffs!)
    arbres = load_arbres_remarquables(cache_dir, script_dir)
    remark_count = 0
    for feat in arbres:
        geom = feat.get("geometry") or {}
        attrs = feat.get("attributes") or {}
        e = float(geom.get("x", 0.0))
        n = float(geom.get("y", 0.0))
        if not (e0 + 4.0 <= e <= e1 - 4.0 and n0 + 4.0 <= n <= n1 - 4.0):
            continue
        wx = e - cE
        wz = cN - n
        if is_blocked_xz(wx, wz, pad=False) or is_in_tlm_water(e, n):
            continue
        if sample_safe_max(asphalt_grid, wx, wz) >= 0.65 or sample_safe_max(slope_grid, wx, wz) > SLOPE_MAX_REMARK:
            continue
        sp, min_h, rad = map_remarkable_species(str(attrs.get("nom_latin", "")))
        vhm_h = sample_cog_max(vhm_arr, vhm_ox, vhm_ny, vhm_sx, vhm_sy, e, n, rad_px=5)
        h = max(min_h, min(36.0, vhm_h if vhm_h >= 4.5 else min_h))
        u = deterministic_rng(e, n)
        add_tree(wx, wz, h, rad, sp, 0, u * math.tau)
        remark_count += 1
    print(f"  Placed {remark_count} Ville de Sion arbres remarquables inside arena")

    # 2. TLM_EINZELBAUM (isolated, avenue & hedgerow trees >= 5m; off road asphalt, rock, and >36deg cliffs)
    ein_candidates: list[tuple[float, float, float, float, float]] = []
    for g_bytes in ein_geoms:
        pt = shp_wkb.loads(g_bytes)
        e, n = float(pt.x), float(pt.y)
        if not (e0 + 4.0 <= e <= e1 - 4.0 and n0 + 4.0 <= n <= n1 - 4.0):
            continue
        wx = e - cE
        wz = cN - n
        if is_blocked_xz(wx, wz, pad=True) or is_in_tlm_water(e, n):
            continue
        if sample_safe_max(asphalt_grid, wx, wz) >= 0.35 or sample_safe_max(rock_grid, wx, wz) >= 0.48:
            continue
        if sample_safe_max(slope_grid, wx, wz) > SLOPE_MAX_SOLO:
            continue
        vhm_h = sample_cog_max(vhm_arr, vhm_ox, vhm_ny, vhm_sx, vhm_sy, e, n, rad_px=4)
        ein_candidates.append((e, n, wx, wz, vhm_h))

    # Prioritize orchard trees and dominant canopy heights deterministically across the valley
    ein_candidates.sort(key=lambda item: (0 if is_in_orchard(item[0], item[1]) else 1, -item[4], item[0], item[1]))
    ein_count = 0
    ein_cap = 1500
    for e, n, wx, wz, vhm_h in ein_candidates:
        if len(placed) >= MAX_TREES or ein_count >= ein_cap:
            break
        if too_close(wx, wz, 9.5):
            continue
        u = deterministic_rng(e, n)
        ground_y = sample_bilinear(hm, wx, wz)
        slope = sample_bilinear(slope_grid, wx, wz)
        rock = sample_bilinear(rock_grid, wx, wz)
        conifer = sample_cog(wmg_arr, wmg_ox, wmg_ny, wmg_sx, wmg_sy, e, n)
        ufer = sample_cog(ufer_arr, ufer_ox, ufer_ny, ufer_sx, ufer_sy, e, n)
        is_rip = (1.0 <= ufer <= 105.0) and ((int(round(ufer)) % 100) == 1)
        is_orch = is_in_orchard(e, n)
        sp, rad = classify_species(wx, wz, e, n, ground_y, slope, conifer, is_rip, is_orch, rock, u)
        h = vhm_h if 4.5 <= vhm_h <= 32.0 else (5.5 + 1.8 * u if sp == SP_MALUS_ORCHARD else 10.5 + 8.0 * u)
        if sp == SP_MALUS_ORCHARD:
            h = min(h, 7.5)
        var = 0 if ((int(round(e * 10)) + int(round(n * 10))) & 1) == 0 else 1
        add_tree(wx, wz, h, rad, sp, var, u * math.tau)
        ein_count += 1
    print(f"  Placed {ein_count} TLM_EINZELBAUM trees (from {len(ein_candidates)} valid points, cap={ein_cap})")

    # 3. MW5-style overlapping variant=2 copses (5.5-7.5m spacing) across forests, Valere/Tourbillon slopes,
    #    Rhone riparian belts, A9/Route d'Aproz embankments & large urban parks
    COPSE_SPECIES = (SP_PINUS_SYLVESTRIS, SP_QUERCUS_PUBESCENS, SP_POPULUS_NIGRA, SP_PICEA_ABIES)

    def resolve_copse_species_and_variant(
        wx: float, wz: float, e: float, n: float, ground_y: float, slope: float,
        conifer: float, is_rip: bool, is_orch: bool, is_park: bool, is_embankment: bool, rock: float, u: float,
        h_m: float = 12.0,
    ) -> tuple[int, float, int]:
        if is_orch:
            return SP_MALUS_ORCHARD, 0.14 + 0.06 * u, (0 if u < 0.5 else 1)
        if h_m < 8.5:
            sp, rad = classify_species(wx, wz, e, n, ground_y, slope, conifer, is_rip, False, rock, u)
            return sp, rad, (0 if u < 0.5 else 1)
        sp, rad = classify_species(wx, wz, e, n, ground_y, slope, conifer, is_rip, False, rock, u)
        if sp not in COPSE_SPECIES:
            if is_rip or is_embankment or ground_y < 18.0:
                sp = SP_POPULUS_NIGRA if u < 0.52 else SP_QUERCUS_PUBESCENS
                rad = 0.28 + 0.12 * u
            elif ground_y > 85.0 or conifer >= 55.0:
                sp = SP_PICEA_ABIES if u < 0.50 else SP_PINUS_SYLVESTRIS
                rad = 0.28 + 0.12 * u
            else:
                sp = SP_QUERCUS_PUBESCENS if u < 0.55 else SP_PINUS_SYLVESTRIS
                rad = 0.27 + 0.12 * u
        if is_park and sp == SP_PINUS_SYLVESTRIS and ground_y < 20.0:
            sp = SP_QUERCUS_PUBESCENS
        return sp, rad, 2

    # 3a. 0.5 m LiDAR NFI VHM canopy maxima (window 11 px = 5.5m)
    vhm_clean = np.where((vhm_arr >= 4.0) & (vhm_arr <= 38.0), vhm_arr, 0.0)
    local_max = maximum_filter(vhm_clean, size=11)
    peaks = np.argwhere((vhm_clean >= 4.0) & (vhm_clean == local_max))
    peak_heights = vhm_clean[peaks[:, 0], peaks[:, 1]]
    order = np.argsort(-peak_heights)

    forest_count = 0
    copse_count = 0
    for idx in order:
        if len(placed) >= MAX_TREES:
            break
        r, c = int(peaks[idx, 0]), int(peaks[idx, 1])
        h = float(peak_heights[idx])
        e = vhm_ox + c * vhm_sx
        n = vhm_ny - r * vhm_sy
        if not (e0 + 4.0 <= e <= e1 - 4.0 and n0 + 4.0 <= n <= n1 - 4.0):
            continue
        wx = e - cE
        wz = cN - n
        if is_blocked_xz(wx, wz, pad=True, pad_m=3.0) or is_in_tlm_water(e, n):
            continue
        if sample_safe_max(asphalt_grid, wx, wz) >= 0.28:
            continue

        ground_y = sample_bilinear(hm, wx, wz)
        rock = sample_safe_max(rock_grid, wx, wz)
        slope_chk = sample_safe_max(slope_grid, wx, wz)
        if rock >= 0.48 or slope_chk > SLOPE_MAX_COPSE:
            continue

        ufer = sample_cog(ufer_arr, ufer_ox, ufer_ny, ufer_sx, ufer_sy, e, n)
        in_forest = forest_tree is not None and len(forest_tree.query(Point(e, n), predicate="intersects")) > 0
        is_rip = (1.0 <= ufer <= 105.0) and ((int(round(ufer)) % 100) == 1)
        is_orch = is_in_orchard(e, n)
        is_park = is_in_park(e, n)
        in_vt = (-380.0 <= wx <= 580.0) and (-480.0 <= wz <= 280.0) and (ground_y > 16.0)
        is_embank = is_near_arterial(e, n, 26.0) and not is_orch
        if not (in_forest or is_rip or is_orch or is_park or in_vt or is_embank):
            continue

        min_sp = 5.65 if (in_forest or in_vt or is_rip or is_embank) else 6.1
        if too_close(wx, wz, min_sp):
            continue

        u = deterministic_rng(e, n)
        slope = sample_bilinear(slope_grid, wx, wz)
        conifer = sample_cog(wmg_arr, wmg_ox, wmg_ny, wmg_sx, wmg_sy, e, n)
        sp, rad, var = resolve_copse_species_and_variant(
            wx, wz, e, n, ground_y, slope, conifer, is_rip and not in_forest, is_orch, is_park, is_embank, rock, u, h_m=h
        )
        add_tree(wx, wz, h, rad, sp, var, u * math.tau)
        forest_count += 1
        if var == 2:
            copse_count += 1
            # Grow tight MW5 copse neighbors (6.1-6.8m spacing) around valid forest/slope/riparian/embankment anchors
            if in_forest or in_vt or is_rip or is_embank:
                base_ang = u * math.tau
                for k in range(3):
                    if len(placed) >= MAX_TREES:
                        break
                    ang = base_ang + k * (math.tau / 3.0) + (deterministic_rng(e + k * 3.1, n) - 0.5) * 0.35
                    dist_m = 6.1 + 0.7 * deterministic_rng(e, n + k * 5.7)
                    nx_m = wx + math.cos(ang) * dist_m
                    nz_m = wz + math.sin(ang) * dist_m
                    ne = cE + nx_m
                    nn = cN - nz_m
                    if not (e0 + 4.0 <= ne <= e1 - 4.0 and n0 + 4.0 <= nn <= n1 - 4.0):
                        continue
                    if too_close(nx_m, nz_m, 5.65) or is_blocked_xz(nx_m, nz_m, pad=True, pad_m=3.0) or is_in_tlm_water(ne, nn):
                        continue
                    if sample_safe_max(asphalt_grid, nx_m, nz_m) >= 0.28:
                        continue
                    ngy = sample_bilinear(hm, nx_m, nz_m)
                    nrock = sample_safe_max(rock_grid, nx_m, nz_m)
                    nslope_chk = sample_safe_max(slope_grid, nx_m, nz_m)
                    if nrock >= 0.48 or nslope_chk > SLOPE_MAX_COPSE:
                        continue
                    n_forest = forest_tree is not None and len(forest_tree.query(Point(ne, nn), predicate="intersects")) > 0
                    n_vt = (-380.0 <= nx_m <= 580.0) and (-480.0 <= nz_m <= 280.0) and (ngy > 16.0)
                    n_ufer = sample_cog(ufer_arr, ufer_ox, ufer_ny, ufer_sx, ufer_sy, ne, nn)
                    n_rip = (1.0 <= n_ufer <= 105.0) and ((int(round(n_ufer)) % 100) == 1)
                    n_embank = is_near_arterial(ne, nn, 26.0) and not is_in_orchard(ne, nn)
                    if not (n_forest or n_vt or n_rip or n_embank):
                        continue
                    nu = deterministic_rng(ne, nn)
                    nvhm = sample_cog_max(vhm_arr, vhm_ox, vhm_ny, vhm_sx, vhm_sy, ne, nn, rad_px=3)
                    nh = max(8.5, min(28.0, nvhm)) if nvhm >= 4.5 else max(8.5, h * (0.85 + 0.25 * nu))
                    nslope = sample_bilinear(slope_grid, nx_m, nz_m)
                    ncon = sample_cog(wmg_arr, wmg_ox, wmg_ny, wmg_sx, wmg_sy, ne, nn)
                    nsp, nrad, nvar = resolve_copse_species_and_variant(
                        nx_m, nz_m, ne, nn, ngy, nslope, ncon, n_rip and not n_forest, False, False, n_embank, nrock, nu, h_m=nh
                    )
                    add_tree(nx_m, nz_m, nh, nrad, nsp, nvar, nu * math.tau)
                    forest_count += 1
                    if nvar == 2:
                        copse_count += 1

    # 3b. Deterministic 6.2m woodland/slope infill inside forest polygons, Valere/Tourbillon flanks, embankments & parks
    if len(placed) < MAX_TREES:
        infill_candidates: list[tuple[int, int, int, float, float, float, float, float, bool, bool, bool, bool]] = []
        step_m = 6.2
        row_idx = 0
        wz = -HALF_EXTENT_M + 12.0
        while wz <= HALF_EXTENT_M - 12.0:
            x_off = (step_m * 0.5) if (row_idx & 1) else 0.0
            wx = -HALF_EXTENT_M + 12.0 + x_off
            col_idx = 0
            while wx <= HALF_EXTENT_M - 12.0:
                e = cE + wx
                n = cN - wz
                if not is_blocked_xz(wx, wz, pad=True, pad_m=3.0) and not is_in_tlm_water(e, n):
                    if sample_safe_max(asphalt_grid, wx, wz) < 0.28 and sample_safe_max(rock_grid, wx, wz) < 0.48 and sample_safe_max(slope_grid, wx, wz) <= SLOPE_MAX_COPSE:
                        in_forest = forest_tree is not None and len(forest_tree.query(Point(e, n), predicate="intersects")) > 0
                        ground_y = sample_bilinear(hm, wx, wz)
                        in_vt = (-380.0 <= wx <= 580.0) and (-480.0 <= wz <= 280.0) and (ground_y > 18.0)
                        is_park = is_in_park(e, n)
                        ufer = sample_cog(ufer_arr, ufer_ox, ufer_ny, ufer_sx, ufer_sy, e, n)
                        is_rip = (1.0 <= ufer <= 105.0) and ((int(round(ufer)) % 100) == 1)
                        is_embank = is_near_arterial(e, n, 26.0) and not is_in_orchard(e, n)
                        if in_forest or in_vt or is_park or is_rip or is_embank:
                            u = deterministic_rng(e, n)
                            prio = 0 if (in_vt or in_forest) else 1
                            infill_candidates.append((prio, row_idx, col_idx, u, wx, wz, e, n, in_forest, is_park, is_rip, is_embank))
                wx += step_m
                col_idx += 1
            wz += step_m * 0.866
            row_idx += 1

        infill_candidates.sort(key=lambda it: (it[0], it[1], it[2]))
        for _prio, _ri, _ci, u, wx, wz, e, n, in_forest, is_park, is_rip, is_embank in infill_candidates:
            if len(placed) >= MAX_TREES:
                break
            jx = wx + (u - 0.5) * 0.75
            jz = wz + (deterministic_rng(e + 7.1, n - 3.3) - 0.5) * 0.75
            if too_close(jx, jz, 5.65):
                continue
            if is_blocked_xz(jx, jz, pad=True, pad_m=3.0) or is_in_tlm_water(cE + jx, cN - jz):
                continue
            if sample_safe_max(asphalt_grid, jx, jz) >= 0.28 or sample_safe_max(rock_grid, jx, jz) >= 0.48 or sample_safe_max(slope_grid, jx, jz) > SLOPE_MAX_COPSE:
                continue
            je = cE + jx
            jn = cN - jz
            ground_y = sample_bilinear(hm, jx, jz)
            slope = sample_bilinear(slope_grid, jx, jz)
            rock = sample_bilinear(rock_grid, jx, jz)
            conifer = sample_cog(wmg_arr, wmg_ox, wmg_ny, wmg_sx, wmg_sy, je, jn)
            vhm_h = sample_cog_max(vhm_arr, vhm_ox, vhm_ny, vhm_sx, vhm_sy, je, jn, rad_px=4)
            h = max(8.5, min(28.0, vhm_h)) if vhm_h >= 4.5 else (11.5 + 7.0 * u)
            sp, rad, var = resolve_copse_species_and_variant(
                jx, jz, je, jn, ground_y, slope, conifer, is_rip and not in_forest, False, is_park, is_embank, rock, u, h_m=h
            )
            add_tree(jx, jz, h, rad, sp, var, u * math.tau)
            forest_count += 1
            if var == 2:
                copse_count += 1

    print(f"  Placed {forest_count} forest/slope/park/embankment trees ({copse_count} variant=2 copses, total={len(placed)})")
    placed = run_hillside_mansion_canopy_pass(
        placed, bldg_data["buildings"], hm, slope_grid, rock_grid, asphalt_grid, water_grid,
        is_blocked_xz, target_total=min(MAX_TREES - 120, max(args.target_trees, 22200)),
    )
    placed = apply_sion_lookdev_tree_curation(placed, hm, is_blocked_xz)
    if foliage_overrides:
        placed = sion_overrides.apply_foliage_overrides(
            placed, foliage_overrides, lambda wx, wz: sample_bilinear(hm, wx, wz),
            TILE_GRID, HALF_EXTENT_M, TILE_SIZE_M,
        )
        print(f"[TreeBaker] Applied {len(foliage_overrides)} foliage override(s) (non-destructive post-curation)")

    # Sort deterministically by (Tx, Tz, MortonIdx)
    placed.sort(key=lambda t: (
        t["tx"],
        t["tz"],
        morton2d(
            max(0, min(65535, int((t["x"] + HALF_EXTENT_M) / ARENA_SIZE_M * 65535))),
            max(0, min(65535, int((t["z"] + HALF_EXTENT_M) / ARENA_SIZE_M * 65535))),
        ),
        t["x"],
        t["z"],
    ))

    assert len(placed) <= MAX_TREES, f"Exceeded {MAX_TREES}: {len(placed)}"
    assert all(0 <= t["species"] <= 9 for t in placed), "Invalid species ID"

    # Pack RDTR v1 binary
    header = struct.pack("<4sIII", b"RDTR", 1, len(placed), 0)
    chunks = [header]
    sp_counts = [0] * 10
    for tree_id, t in enumerate(placed):
        sp_counts[t["species"]] += 1
        chunks.append(struct.pack(
            "<HBBffffffBB",
            tree_id,
            t["tx"],
            t["tz"],
            t["x"],
            t["y"],
            t["z"],
            t["yaw"],
            t["height"],
            t["radius"],
            t["species"],
            t["variant"],
        ))
    out_path = sion_dir / "trees_sion.bin"
    out_bytes = b"".join(chunks)
    out_path.write_bytes(out_bytes)

    print(f"[TreeBaker] Wrote {out_path} ({len(out_bytes):,} bytes, {len(placed)} trees)")
    for sid, cnt in enumerate(sp_counts):
        print(f"  Species {sid} ({SPECIES_NAMES[sid]}): {cnt}")


if __name__ == "__main__":
    main()
