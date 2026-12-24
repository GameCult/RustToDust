#!/usr/bin/env python3
"""
Offline Sion, Switzerland real-world map baker for RustToDust.
Fetches swissALTI3D DEM + swissBUILDINGS3D 3.0 LOD2 from Swisstopo STAC
(plus Swisstopo TLM WMS surface masks), caches raw downloads in $TEMP/sion-cache,
and bakes a 3072m x 3072m (6x6 grid of 512m tiles) playable arena:
  - assets/maps/sion/heightmap.f32 (1025x1025 float32, 3.0m grid, 3072m x 3072m)
  - assets/maps/sion/terrain_surface.png (2048x2048 RGB surface albedo)
  - assets/maps/sion/metadata.json
  - assets/maps/sion/buildings_manifest.json
  - assets/maps/sion/tiles/lod2_<tx>_<tz>.glb (semantic LOD2 per non-empty tile)
  - assets/maps/sion/tiles/lod1_<tx>_<tz>.glb (procedural LOD1 per non-empty tile)
  - assets/maps/sion/tiles/col_<tx>_<tz>.bin  (packed RCOL v1 collision trimesh)
"""

from __future__ import annotations

import argparse
import base64
import concurrent.futures
import ctypes
import ctypes.util
import glob
import hashlib
import io
import json
import math
import os
import re
import struct
import sys
import time
import urllib.parse
import urllib.request
import zipfile
import zlib
from collections import Counter, defaultdict
from pathlib import Path

import imagecodecs
import numpy as np
import pygltflib
import pyogrio
import pyproj
import shapely
from scipy.ndimage import (
    binary_closing,
    binary_dilation,
    binary_opening,
    distance_transform_edt,
    find_objects,
    gaussian_filter,
    label,
    map_coordinates,
    maximum_filter1d,
    zoom,
)
from shapely.geometry import Polygon, box
from shapely.ops import unary_union
import tifffile

# ---------------------------------------------------------------------------
# Arena & Swisstopo constants
# ---------------------------------------------------------------------------
ARENA_SIZE_M = 3072.0
HALF_EXTENT_M = 1536.0
GRID_RES = 6145
CELL_SIZE_M = ARENA_SIZE_M / (GRID_RES - 1)  # 0.5m exact
TILE_GRID = 16
TILE_SIZE_M = ARENA_SIZE_M / TILE_GRID  # 192.0m exact
BUILDING_TILE_GRID = 6
BUILDING_TILE_SIZE_M = ARENA_SIZE_M / BUILDING_TILE_GRID  # 512.0m legacy until Cut 13b

SURFACE_TEX_RES = 4096
SURFACE_MASK_RES = 2048

OUTER_SIZE_M = 49152.0
OUTER_HALF_M = 24576.0
OUTER_GRID_RES = 1537
OUTER_CELL_SIZE_M = OUTER_SIZE_M / (OUTER_GRID_RES - 1)  # 32.0m exact
OUTER_MASK_RES = 1536
OUTER_OVERVIEW_RES_M = 4.0
OUTER_TILE_OVERVIEW_PX = 250
OUTER_HEIGHTMAP_SCALE = 0.25

# Centered around Valere & Tourbillon twin citadels to frame:
#   - Valere & Tourbillon fortress hills
#   - Full Sion Old Town
#   - Railway & industrial yards (south-west / central)
#   - Rhone river corridor + highway bridges (south/east-to-west)
#   - Terraced alpine hillsides & vineyards (north/east/south)
DEFAULT_CENTER_E = 2594150.0
DEFAULT_CENTER_N = 1120050.0

STAC_ALTI_URL = "https://data.geo.admin.ch/api/stac/v0.9/collections/ch.swisstopo.swissalti3d/items"
STAC_BLDG_URL = "https://data.geo.admin.ch/api/stac/v0.9/collections/ch.swisstopo.swissbuildings3d_3_0/items"
WMS_BASE_URL = "https://wms.geo.admin.ch/"

SKIRT_DEPTH_M = 4.0
MAX_LOD1_TRIS = 275_000
MAX_TILES_GLB_BYTES = 28_000_000
MAX_SURFACE_PNG_BYTES = 14_000_000
MAX_TOTAL_ASSETS_BYTES = 256 * 1024 * 1024  # 256 MiB (Hybrid RCGA + LOD2 + Brokkr kits)
MAX_RCGA_AND_LOD2_BYTES = 128 * 1024 * 1024  # 128 MiB (Hybrid RCGA + LOD2)
MAX_SINGLE_TILE_RCGA_BYTES = 2 * 1024 * 1024  # 2 MiB/tile streaming ceiling

sys.path.insert(0, str(Path(__file__).resolve().parent))
import cga_builder  # noqa: E402
import mine_swisssurface3d  # noqa: E402


# ---------------------------------------------------------------------------
# GDAL / OGR ctypes wrapper (cross-platform: pyogrio bundled DLL / SO or system GDAL)
# ---------------------------------------------------------------------------
class OgrReader:
    def __init__(self) -> None:
        libs_dir = os.path.abspath(os.path.join(os.path.dirname(pyogrio.__file__), "..", "pyogrio.libs"))
        lib_path: str | None = None
        if os.name == "nt":
            if os.path.isdir(libs_dir):
                os.add_dll_directory(libs_dir)
                dlls = sorted(glob.glob(os.path.join(libs_dir, "gdal-*.dll")))
                if dlls:
                    lib_path = dlls[0]
        else:
            if os.path.isdir(libs_dir):
                sos = sorted(glob.glob(os.path.join(libs_dir, "libgdal*.so*")))
                if sos:
                    lib_path = sos[0]
            if lib_path is None:
                lib_path = ctypes.util.find_library("gdal")
        if not lib_path:
            raise RuntimeError(f"Could not locate GDAL shared library in {libs_dir} or system library path")
        g = ctypes.CDLL(lib_path)
        g.GDALAllRegister()
        g.GDALOpenEx.argtypes = [ctypes.c_char_p, ctypes.c_uint, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p]
        g.GDALOpenEx.restype = ctypes.c_void_p
        g.GDALClose.argtypes = [ctypes.c_void_p]
        g.GDALDatasetGetLayerByName.argtypes = [ctypes.c_void_p, ctypes.c_char_p]
        g.GDALDatasetGetLayerByName.restype = ctypes.c_void_p
        g.OGR_L_SetSpatialFilterRect.argtypes = [
            ctypes.c_void_p, ctypes.c_double, ctypes.c_double, ctypes.c_double, ctypes.c_double
        ]
        g.OGR_L_GetNextFeature.argtypes = [ctypes.c_void_p]
        g.OGR_L_GetNextFeature.restype = ctypes.c_void_p
        g.OGR_F_Destroy.argtypes = [ctypes.c_void_p]
        g.OGR_F_GetFieldIndex.argtypes = [ctypes.c_void_p, ctypes.c_char_p]
        g.OGR_F_GetFieldIndex.restype = ctypes.c_int
        g.OGR_F_GetFieldAsString.argtypes = [ctypes.c_void_p, ctypes.c_int]
        g.OGR_F_GetFieldAsString.restype = ctypes.c_char_p
        g.OGR_F_GetFieldAsDouble.argtypes = [ctypes.c_void_p, ctypes.c_int]
        g.OGR_F_GetFieldAsDouble.restype = ctypes.c_double
        g.OGR_F_GetGeometryRef.argtypes = [ctypes.c_void_p]
        g.OGR_F_GetGeometryRef.restype = ctypes.c_void_p
        g.OGR_G_WkbSize.argtypes = [ctypes.c_void_p]
        g.OGR_G_WkbSize.restype = ctypes.c_int
        g.OGR_G_ExportToIsoWkb.argtypes = [ctypes.c_void_p, ctypes.c_int, ctypes.c_char_p]
        g.OGR_G_ExportToIsoWkb.restype = ctypes.c_int
        self.g = g

    def read_layer(
        self,
        gdb_path: str,
        layer_name: str,
        bbox: tuple[float, float, float, float],
        fields: list[str],
    ) -> list[tuple[dict[str, str | float], list[np.ndarray]]]:
        ds = self.g.GDALOpenEx(gdb_path.encode("utf-8"), 0x04, None, None, None)
        if not ds:
            raise RuntimeError(f"Failed to open GDB: {gdb_path}")
        try:
            lyr = self.g.GDALDatasetGetLayerByName(ds, layer_name.encode("utf-8"))
            if not lyr:
                raise RuntimeError(f"Layer {layer_name} not found in {gdb_path}")
            self.g.OGR_L_SetSpatialFilterRect(lyr, *bbox)
            out = []
            field_indices: dict[str, int] | None = None
            while True:
                feat = self.g.OGR_L_GetNextFeature(lyr)
                if not feat:
                    break
                try:
                    if field_indices is None:
                        field_indices = {
                            fn: self.g.OGR_F_GetFieldIndex(feat, fn.encode("utf-8")) for fn in fields
                        }
                    attrs: dict[str, str | float] = {}
                    for fn, idx in field_indices.items():
                        if idx < 0:
                            attrs[fn] = ""
                        elif fn in ("DACH_MIN", "DACH_MAX", "GELAENDEPUNKT", "GESAMTHOEHE"):
                            attrs[fn] = float(self.g.OGR_F_GetFieldAsDouble(feat, idx))
                        else:
                            raw = self.g.OGR_F_GetFieldAsString(feat, idx)
                            attrs[fn] = raw.decode("utf-8", "replace") if raw else ""
                    geom = self.g.OGR_F_GetGeometryRef(feat)
                    if not geom:
                        continue
                    sz = self.g.OGR_G_WkbSize(geom)
                    if sz <= 0:
                        continue
                    buf = ctypes.create_string_buffer(sz)
                    self.g.OGR_G_ExportToIsoWkb(geom, 1, buf)
                    faces = parse_iso_wkb_outer_rings(buf.raw)
                    if faces:
                        out.append((attrs, faces))
                finally:
                    self.g.OGR_F_Destroy(feat)
            return out
        finally:
            self.g.GDALClose(ds)


def parse_iso_wkb_outer_rings(wkb: bytes) -> list[np.ndarray]:
    """Parse ISO WKB (TINZ / PolyhedralSurfaceZ / MultiPolygonZ / PolygonZ / TriangleZ) -> outer ring arrays (N,3)."""
    faces: list[np.ndarray] = []
    mv = memoryview(wkb)

    def read_geom(p: int) -> int:
        bo = wkb[p]
        endian = "<" if bo == 1 else ">"
        (wt,) = struct.unpack_from(endian + "I", wkb, p + 1)
        p += 5
        has_z = (wt // 1000) in (1, 3) or (wt & 0x80000000) != 0
        base = wt % 1000 if wt < 4000 else (wt & 0xFF)
        dims = 3 if has_z else 2
        if base in (3, 17):  # Polygon or Triangle
            (nrings,) = struct.unpack_from(endian + "I", wkb, p)
            p += 4
            for ri in range(nrings):
                (npts,) = struct.unpack_from(endian + "I", wkb, p)
                p += 4
                pts = np.frombuffer(mv[p : p + npts * dims * 8], dtype=endian + "f8").reshape(npts, dims)
                p += npts * dims * 8
                if ri == 0 and npts >= 3:
                    if dims == 2:
                        pts = np.column_stack([pts, np.zeros(npts, dtype=np.float64)])
                    # Strip closing duplicate point if present
                    if np.allclose(pts[0], pts[-1], atol=1e-7) and len(pts) > 3:
                        pts = pts[:-1]
                    if len(pts) >= 3:
                        faces.append(pts.copy())
        elif base in (6, 7, 15, 16):  # MultiPolygon, GeometryCollection, PolyhedralSurface, TIN
            (ngeoms,) = struct.unpack_from(endian + "I", wkb, p)
            p += 4
            for _ in range(ngeoms):
                p = read_geom(p)
        else:
            raise ValueError(f"Unsupported ISO WKB geometry type: {wt}")
        return p

    read_geom(0)
    return faces


# ---------------------------------------------------------------------------
# STAC query & download cache
# ---------------------------------------------------------------------------
def download_cached(url: str, dest: Path) -> Path:
    dest.parent.mkdir(parents=True, exist_ok=True)
    if dest.exists() and dest.stat().st_size > 0:
        return dest
    tmp = dest.with_suffix(dest.suffix + ".part")
    print(f"  [STAC download] {url} -> {dest.name}")
    urllib.request.urlretrieve(url, str(tmp))
    tmp.replace(dest)
    return dest


def fetch_stac_items(base_url: str, wgs84_bbox: tuple[float, float, float, float]) -> list[dict]:
    bbox_str = ",".join(f"{v:.6f}" for v in wgs84_bbox)
    items: list[dict] = []
    url: str | None = f"{base_url}?bbox={bbox_str}&limit=100"
    while url:
        with urllib.request.urlopen(url, timeout=30) as resp:
            data = json.loads(resp.read().decode("utf-8"))
        items.extend(data.get("features", []))
        url = None
        for link in data.get("links", []):
            if link.get("rel") == "next":
                url = link.get("href")
                break
    return items


def acquire_swisstopo_buildings(
    cache_dir: Path, e0: float, n0: float, e1: float, n1: float
) -> tuple[list[Path], list[str]]:
    tr = pyproj.Transformer.from_crs("EPSG:2056", "EPSG:4326", always_xy=True)
    lon0, lat0 = tr.transform(e0 - 20.0, n0 - 20.0)
    lon1, lat1 = tr.transform(e1 + 20.0, n1 + 20.0)
    wgs_bbox = (lon0, lat0, lon1, lat1)

    bldg_items = fetch_stac_items(STAC_BLDG_URL, wgs_bbox)
    best_sheets: dict[str, tuple[int, str, str, str]] = {}
    for item in bldg_items:
        m = re.match(r"swissbuildings3d_3_0_(\d{4})_(\d{4}-\d{2})$", item["id"])
        if not m:
            continue
        yr, sheet = int(m.group(1)), m.group(2)
        for asset_name, asset in item.get("assets", {}).items():
            if asset_name.endswith(".gdb.zip"):
                prev = best_sheets.get(sheet)
                if prev is None or yr > prev[0]:
                    best_sheets[sheet] = (yr, item["id"], asset_name, asset["href"])

    if not best_sheets:
        raise RuntimeError("No per-sheet swissBUILDINGS3D 3.0 GDB assets returned from STAC")

    gdb_paths: list[Path] = []
    stac_ids: list[str] = []
    for sheet, (_, item_id, fname, href) in sorted(best_sheets.items()):
        zip_path = download_cached(href, cache_dir / fname)
        stac_ids.append(item_id)
        with zipfile.ZipFile(zip_path) as zf:
            gdb_roots = {name.split("/")[0] for name in zf.namelist() if ".gdb/" in name}
            for root in sorted(gdb_roots):
                gdb_dir = cache_dir / root
                if not gdb_dir.exists():
                    print(f"  [Extract GDB] {fname} -> {root}")
                    zf.extractall(cache_dir)
                gdb_paths.append(gdb_dir)

    return gdb_paths, stac_ids


def acquire_swisstopo_data(
    cache_dir: Path, e0: float, n0: float, e1: float, n1: float
) -> tuple[dict[tuple[int, int], Path], list[Path], list[str]]:
    tr = pyproj.Transformer.from_crs("EPSG:2056", "EPSG:4326", always_xy=True)
    lon0, lat0 = tr.transform(e0 - 20.0, n0 - 20.0)
    lon1, lat1 = tr.transform(e1 + 20.0, n1 + 20.0)
    wgs_bbox = (lon0, lat0, lon1, lat1)

    # 1. swissALTI3D: pick latest year per 1km tile intersecting [e0, e1] x [n0, n1]
    alti_items = fetch_stac_items(STAC_ALTI_URL, wgs_bbox)
    req_ekm = range(int(math.floor(e0 / 1000.0)), int(math.floor((e1 - 1e-6) / 1000.0)) + 1)
    req_nkm = range(int(math.floor(n0 / 1000.0)), int(math.floor((n1 - 1e-6) / 1000.0)) + 1)
    needed_tiles = {(ek, nk) for ek in req_ekm for nk in req_nkm}

    best_alti: dict[tuple[int, int], tuple[int, str, str, str]] = {}
    for item in alti_items:
        m = re.match(r"swissalti3d_(\d{4})_(\d{4})-(\d{4})$", item["id"])
        if not m:
            continue
        yr, ek, nk = int(m.group(1)), int(m.group(2)), int(m.group(3))
        if (ek, nk) not in needed_tiles:
            continue
        for asset_name, asset in item.get("assets", {}).items():
            if "_0.5_2056_5728.tif" in asset_name:
                prev = best_alti.get((ek, nk))
                if prev is None or yr > prev[0]:
                    best_alti[(ek, nk)] = (yr, item["id"], asset_name, asset["href"])

    if len(best_alti) != len(needed_tiles):
        missing = needed_tiles - set(best_alti.keys())
        raise RuntimeError(f"Missing swissALTI3D tiles for bbox: {missing}")

    tif_paths: dict[tuple[int, int], Path] = {}
    stac_ids: list[str] = []
    for key, (_, item_id, fname, href) in sorted(best_alti.items()):
        tif_paths[key] = download_cached(href, cache_dir / fname)
        stac_ids.append(item_id)

    # 2. swissBUILDINGS3D 3.0
    gdb_paths, bldg_stac = acquire_swisstopo_buildings(cache_dir, e0, n0, e1, n1)
    stac_ids.extend(bldg_stac)
    return tif_paths, gdb_paths, stac_ids


# ---------------------------------------------------------------------------
# DEM stitching, heightmap resampling & surface albedo synthesis
# ---------------------------------------------------------------------------
def sample_mosaic_grid(
    mosaic: np.ndarray, e_origin: float, n_top: float, center_e: float, center_n: float, res: int
) -> np.ndarray:
    pixel_m = 0.5
    step_m = ARENA_SIZE_M / (res - 1)
    xs = -HALF_EXTENT_M + np.arange(res, dtype=np.float64) * step_m
    zs = -HALF_EXTENT_M + np.arange(res, dtype=np.float64) * step_m
    e_grid = center_e + xs
    n_grid = center_n - zs
    col_1d = (e_grid - e_origin) / pixel_m - 0.5
    row_1d = (n_top - n_grid) / pixel_m - 0.5
    row_coords, col_coords = np.meshgrid(row_1d, col_1d, indexing="ij")
    return map_coordinates(mosaic, [row_coords, col_coords], order=1, mode="nearest").astype(np.float32)


def _sample_hm_asl(hm_asl: np.ndarray, x: np.ndarray | float, z: np.ndarray | float) -> np.ndarray | float:
    fx = np.clip((np.asarray(x, dtype=np.float64) + HALF_EXTENT_M) / CELL_SIZE_M, 0.0, GRID_RES - 1.00001)
    fz = np.clip((np.asarray(z, dtype=np.float64) + HALF_EXTENT_M) / CELL_SIZE_M, 0.0, GRID_RES - 1.00001)
    ix = np.floor(fx).astype(np.int32)
    iz = np.floor(fz).astype(np.int32)
    tx = fx - ix
    tz = fz - iz
    h00 = hm_asl[iz, ix]
    h10 = hm_asl[iz, ix + 1]
    h01 = hm_asl[iz + 1, ix]
    h11 = hm_asl[iz + 1, ix + 1]
    return (h00 * (1.0 - tx) + h10 * tx) * (1.0 - tz) + (h01 * (1.0 - tx) + h11 * tx) * tz


def _rasterize_trench_lines(lines: list, res: int, px_m: float, half_m: float) -> np.ndarray:
    arr = np.zeros((res, res), dtype=bool)
    for ls in lines:
        c = np.asarray(ls.coords, dtype=np.float64)
        for k in range(len(c) - 1):
            ax, az = float(c[k, 0]), float(c[k, 1])
            bx, bz = float(c[k + 1, 0]), float(c[k + 1, 1])
            seg_l = math.hypot(bx - ax, bz - az)
            n_st = max(2, int(math.ceil(seg_l / (px_m * 0.5))) + 1)
            ts = np.linspace(0.0, 1.0, n_st)
            px = np.round((ax + ts * (bx - ax) + half_m) / px_m).astype(np.int32)
            pz = np.round((az + ts * (bz - az) + half_m) / px_m).astype(np.int32)
            ok = (px >= 0) & (px < res) & (pz >= 0) & (pz < res)
            arr[pz[ok], px[ok]] = True
    return arr


def _snap_and_merge_lines(lines: list, tol: float = 0.25) -> list:
    import shapely
    import shapely.ops

    if not lines:
        return []
    pts = []
    for ls in lines:
        c = np.asarray(ls.coords, dtype=np.float64)
        if len(c) >= 2:
            pts.append(c[0])
            pts.append(c[-1])
    if not pts:
        return []
    pts_arr = np.asarray(pts, dtype=np.float64)
    snapped = []
    for ls in lines:
        c = np.asarray(ls.coords, dtype=np.float64).copy()
        if len(c) < 2:
            continue
        for end_i in (0, -1):
            d2 = np.sum((pts_arr - c[end_i]) ** 2, axis=1)
            near = pts_arr[d2 <= tol * tol]
            if len(near) > 1:
                c[end_i] = near.mean(axis=0)
        snapped.append(shapely.LineString(c))
    merged = shapely.ops.linemerge(snapped)
    return list(merged.geoms) if hasattr(merged, "geoms") else [merged]


def _fill_polyline_sags(
    hm_asl: np.ndarray,
    lines: list,
    water_05: np.ndarray,
    sag_thresh: float = 1.1,
    half_w_core: float = 7.5,
    feather: float = 5.0,
    win: int = 105,
    ext_m: float = 30.0,
) -> int:
    n_fills = 0
    n_ext = int(round(ext_m))
    hw = win // 2
    for ls in lines:
        c = np.asarray(ls.coords, dtype=np.float64)
        if len(c) < 2:
            continue
        diffs = np.diff(c, axis=0)
        lens = np.hypot(diffs[:, 0], diffs[:, 1])
        cum = np.concatenate([[0.0], np.cumsum(lens)])
        tot = float(cum[-1])
        if tot < 1.0:
            continue
        s = np.linspace(0.0, tot, max(2, int(math.ceil(tot)) + 1))
        pts = np.column_stack([np.interp(s, cum, c[:, 0]), np.interp(s, cum, c[:, 1])])
        ns = len(pts)

        t0 = pts[0] - pts[min(ns - 1, 3)]
        t0 /= max(1e-6, float(np.hypot(t0[0], t0[1])))
        t1 = pts[-1] - pts[max(0, ns - 4)]
        t1 /= max(1e-6, float(np.hypot(t1[0], t1[1])))
        ext_pre = np.array([pts[0] + t0 * k for k in range(n_ext, 0, -1)], dtype=np.float64)
        ext_post = np.array([pts[-1] + t1 * k for k in range(1, n_ext + 1)], dtype=np.float64)
        pts_ext = np.vstack([ext_pre, pts, ext_post])
        s_ext = np.concatenate([
            np.arange(-n_ext, 0, dtype=np.float64),
            s,
            s[-1] + np.arange(1, n_ext + 1, dtype=np.float64),
        ])
        h_ext = _sample_hm_asl(hm_asl, pts_ext[:, 0], pts_ext[:, 1])
        n_tot = len(h_ext)
        lmax = np.array([h_ext[max(0, k - hw) : k + 1].max() for k in range(n_tot)], dtype=np.float64)
        rmax = np.array([h_ext[k : min(n_tot, k + hw + 1)].max() for k in range(n_tot)], dtype=np.float64)
        sag = np.minimum(lmax, rmax) - h_ext

        active = sag >= 0.15
        i = 0
        while i < n_tot:
            if not active[i]:
                i += 1
                continue
            j = i
            while j + 1 < n_tot and active[j + 1]:
                j += 1
            orig_i0 = max(i, n_ext)
            orig_i1 = min(j, n_ext + ns - 1)
            if orig_i1 >= orig_i0 and float(sag[orig_i0 : orig_i1 + 1].max()) >= sag_thresh:
                a0 = max(0, i - 1) if i <= n_ext + 3 else max(n_ext, i - 1)
                a1 = min(n_tot - 1, j + 1) if j >= n_ext + ns - 4 else min(n_ext + ns - 1, j + 1)
                ix_w = np.clip(np.round((pts_ext[orig_i0 : orig_i1 + 1, 0] + HALF_EXTENT_M) / CELL_SIZE_M).astype(int), 0, GRID_RES - 1)
                iz_w = np.clip(np.round((pts_ext[orig_i0 : orig_i1 + 1, 1] + HALF_EXTENT_M) / CELL_SIZE_M).astype(int), 0, GRID_RES - 1)
                if float(np.mean(water_05[iz_w, ix_w])) <= 0.15:
                    h0, h1 = float(h_ext[a0]), float(h_ext[a1])
                    s0, s1 = float(s_ext[a0]), float(s_ext[a1])
                    seg_pts = pts_ext[orig_i0 : orig_i1 + 1]
                    seg_s = s_ext[orig_i0 : orig_i1 + 1]
                    pad_m = half_w_core + feather + 1.0
                    minx, maxx = float(seg_pts[:, 0].min()) - pad_m, float(seg_pts[:, 0].max()) + pad_m
                    minz, maxz = float(seg_pts[:, 1].min()) - pad_m, float(seg_pts[:, 1].max()) + pad_m
                    cx0 = max(1, int(math.floor((minx + HALF_EXTENT_M) / CELL_SIZE_M)))
                    cx1 = min(GRID_RES - 2, int(math.ceil((maxx + HALF_EXTENT_M) / CELL_SIZE_M)))
                    cz0 = max(1, int(math.floor((minz + HALF_EXTENT_M) / CELL_SIZE_M)))
                    cz1 = min(GRID_RES - 2, int(math.ceil((maxz + HALF_EXTENT_M) / CELL_SIZE_M)))
                    if cx1 >= cx0 and cz1 >= cz0:
                        gx = -HALF_EXTENT_M + np.arange(cx0, cx1 + 1, dtype=np.float64) * CELL_SIZE_M
                        gz = -HALF_EXTENT_M + np.arange(cz0, cz1 + 1, dtype=np.float64) * CELL_SIZE_M
                        gxx, gzz = np.meshgrid(gx, gz)
                        best_d2 = np.full(gxx.shape, 1e12, dtype=np.float64)
                        best_s = np.zeros(gxx.shape, dtype=np.float64)
                        for k in range(len(seg_pts) - 1):
                            ax, az = float(seg_pts[k, 0]), float(seg_pts[k, 1])
                            bx, bz = float(seg_pts[k + 1, 0]), float(seg_pts[k + 1, 1])
                            dx, dz = bx - ax, bz - az
                            l2 = dx * dx + dz * dz
                            if l2 < 1e-8:
                                continue
                            t = np.clip(((gxx - ax) * dx + (gzz - az) * dz) / l2, 0.0, 1.0)
                            d2 = (gxx - (ax + t * dx)) ** 2 + (gzz - (az + t * dz)) ** 2
                            better = d2 < best_d2
                            best_d2[better] = d2[better]
                            best_s[better] = seg_s[k] + t[better] * (seg_s[k + 1] - seg_s[k])
                        dist = np.sqrt(best_d2)
                        tot_w = half_w_core + feather
                        in_w = (dist < tot_w) & (~water_05[cz0 : cz1 + 1, cx0 : cx1 + 1])
                        if np.any(in_w):
                            u = np.clip((dist - half_w_core) / feather, 0.0, 1.0)
                            w_lat = 1.0 - u * u * (3.0 - 2.0 * u)
                            ts = np.clip((best_s - s0) / max(1e-6, s1 - s0), 0.0, 1.0)
                            h_chord = h0 + ts * (h1 - h0)
                            sub = hm_asl[cz0 : cz1 + 1, cx0 : cx1 + 1]
                            h_blend = sub * (1.0 - w_lat) + h_chord * w_lat
                            raise_m = in_w & (h_blend > sub + 0.01)
                            if np.any(raise_m):
                                sub[raise_m] = h_blend[raise_m].astype(np.float32)
                                n_fills += 1
            i = j + 1
    return n_fills


def _pit_4dir(arr: np.ndarray, r: int, mode: str = "min") -> np.ndarray:
    sz = 2 * r + 1
    n = maximum_filter1d(arr, size=sz, axis=0, origin=-r)
    s = maximum_filter1d(arr, size=sz, axis=0, origin=r)
    w = maximum_filter1d(arr, size=sz, axis=1, origin=-r)
    e = maximum_filter1d(arr, size=sz, axis=1, origin=r)
    ns, we = np.minimum(n, s), np.minimum(w, e)
    return (np.minimum(ns, we) if mode == "min" else np.maximum(ns, we)) - arr


def _pit_8dir_max(arr: np.ndarray, radii: tuple[int, ...] = (4, 8, 12)) -> np.ndarray:
    h, w = arr.shape
    max_r = max(radii)
    dirs = ((-1, 0), (1, 0), (0, -1), (0, 1), (-1, -1), (-1, 1), (1, -1), (1, 1))
    dir_max = [np.full_like(arr, -1e9) for _ in dirs]
    best = np.full_like(arr, -1e9)
    for k in range(1, max_r + 1):
        for di, (dr, dc) in enumerate(dirs):
            r0_dst = max(0, -k * dr)
            r1_dst = h - max(0, k * dr)
            c0_dst = max(0, -k * dc)
            c1_dst = w - max(0, k * dc)
            r0_src = r0_dst + k * dr
            r1_src = r1_dst + k * dr
            c0_src = c0_dst + k * dc
            c1_src = c1_dst + k * dc
            if r1_dst > r0_dst and c1_dst > c0_dst:
                dir_max[di][r0_dst:r1_dst, c0_dst:c1_dst] = np.maximum(
                    dir_max[di][r0_dst:r1_dst, c0_dst:c1_dst],
                    arr[r0_src:r1_src, c0_src:c1_src],
                )
        if k in radii:
            ring_min = dir_max[0]
            for di in range(1, 8):
                ring_min = np.minimum(ring_min, dir_max[di])
            best = np.maximum(best, ring_min - arr)
    return best


def _compute_water_masks(
    dem_asl: np.ndarray,
    base_elev: float,
    wms_masks: dict[str, np.ndarray] | None,
    tlm_gdb: Path | None,
    out_dir: Path | None,
    center_e: float,
    center_n: float,
    res: int,
    elev_cap_wms: float = 25.0,
) -> tuple[np.ndarray, np.ndarray, np.ndarray]:
    """
    Single shared water authority at grid resolution `res`:
      1. wms_tlm_color cyan extraction (elev < base_elev + elev_cap_wms)
      2. TLM_BODENBEDECKUNG OBJEKTART in {5, 10} (Fliessgewaesser / Stehendes Gewaesser)
      3. TLM_FLIESSGEWAESSER VERLAUF==100 open stream corridors (OBJ != 0 bed <= 2.3m)
    Returns (water_mask, open_stream_bed_mask, open_stream_dist_m).
    """
    import pyogrio.raw
    import shapely
    import shapely.affinity
    import shapely.wkb

    px_m = ARENA_SIZE_M / float(res - 1)
    water_mask = np.zeros((res, res), dtype=bool)
    elev_rel = dem_asl - base_elev

    if wms_masks and "tlm_color" in wms_masks:
        c_rgb = wms_masks["tlm_color"][..., :3].astype(np.int16)
        cyan = (c_rgb[..., 2] - c_rgb[..., 0] > 55) & (c_rgb[..., 2] > 200) & (c_rgb[..., 1] > 170) & (c_rgb[..., 0] < 180)
        w_src = binary_closing(cyan, structure=np.ones((9, 9)))
        if w_src.shape[0] != res:
            s_idx = np.arange(res, dtype=np.float64) * ((w_src.shape[0] - 1) / float(res - 1))
            rr, cc = np.meshgrid(s_idx, s_idx, indexing="ij")
            w_wms = map_coordinates(w_src.astype(np.uint8), [rr, cc], order=0, mode="nearest") > 0
        else:
            w_wms = w_src
        water_mask |= w_wms & (elev_rel < elev_cap_wms)
    elif tlm_gdb is None and out_dir is not None and (out_dir / "terrain_surface_mask.png").exists():
        sm = imagecodecs.png_decode((out_dir / "terrain_surface_mask.png").read_bytes())
        w_sm = sm[..., 3] > 80
        s_idx = np.arange(res, dtype=np.float64) * ((sm.shape[0] - 1) / float(res - 1))
        rr, cc = np.meshgrid(s_idx, s_idx, indexing="ij")
        water_mask |= map_coordinates(w_sm.astype(np.uint8), [rr, cc], order=0, mode="nearest") > 0

    open_stream_bed = np.zeros((res, res), dtype=bool)
    open_stream_dist_m = np.full((res, res), 1e6, dtype=np.float32)

    if tlm_gdb is not None and tlm_gdb.exists():
        bbox = (center_e - HALF_EXTENT_M - 80.0, center_n - HALF_EXTENT_M - 80.0, center_e + HALF_EXTENT_M + 80.0, center_n + HALF_EXTENT_M + 80.0)
        _, _, bb_g, bb_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_BODENBEDECKUNG", bbox=bbox, columns=["OBJEKTART"])
        bb_arr = np.zeros((res, res), dtype=np.float32)
        _rasterize_polygons_into(
            bb_g, bb_f[0], bb_arr, center_e, center_n, HALF_EXTENT_M, res, px_m,
            {5: 1.0, 10: 1.0}, mode="max",
        )
        water_mask |= (bb_arr > 0.5)

        _, _, fg_g, fg_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_FLIESSGEWAESSER", bbox=bbox, columns=["OBJEKTART", "VERLAUF", "NAME"])
        canal_lines = []
        for g_bytes, obj_raw, ver_raw, nm_raw in zip(fg_g, fg_f[0], fg_f[1], fg_f[2]):
            if int(ver_raw) == 100 and int(obj_raw) != 0 and bool(nm_raw and str(nm_raw).strip()):
                gm = shapely.affinity.affine_transform(
                    shapely.force_2d(shapely.wkb.loads(g_bytes)),
                    [1.0, 0.0, 0.0, -1.0, -center_e, center_n],
                )
                for p in (list(gm.geoms) if hasattr(gm, "geoms") else [gm]):
                    if isinstance(p, shapely.LineString):
                        canal_lines.append(p)
        if canal_lines:
            stream_px = _rasterize_trench_lines(canal_lines, res, px_m, HALF_EXTENT_M)
            open_stream_dist_m = (distance_transform_edt(~stream_px) * px_m).astype(np.float32)
            open_stream_bed = open_stream_dist_m <= 2.3
            water_mask |= open_stream_bed

    return water_mask, open_stream_bed, open_stream_dist_m


def fill_bare_earth_trenches(
    hm_asl: np.ndarray,
    cache_dir: Path,
    out_dir: Path,
    center_e: float,
    center_n: float,
    base_elev: float,
    wms_masks: dict[str, np.ndarray] | None = None,
) -> tuple[np.ndarray, np.ndarray]:
    """
    Fill artificial bare-earth DEM trenches (stripped rail/road culverts, STUFE < 0 underpasses,
    and sheer basement lightwells) while keeping Valere, Tourbillon, Clavau, Rhone, La Borgne,
    open La Sionne (ver=100), A9 medians, and +-1536m borders untouched.
    """
    import pyogrio.raw
    import shapely
    import shapely.affinity
    import shapely.wkb

    t0 = time.perf_counter()
    hm_orig = hm_asl.copy()
    hm_filled = hm_asl.copy()

    tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
    if not tlm_gdb.exists():
        zip_path = cache_dir / "swisstlm3d_2026-02_2056_5728.gdb.zip"
        if zip_path.exists():
            with zipfile.ZipFile(zip_path, "r") as zf:
                zf.extractall(cache_dir)
    if not tlm_gdb.exists():
        raise RuntimeError(f"swissTLM3D GDB missing at {tlm_gdb}; run cache setup first.")

    # 1. Unified flowing water mask (wms_tlm_color cyan + TLM_BODENBEDECKUNG + TLM_FLIESSGEWAESSER VERLAUF==100)
    water_05, open_stream_bed_05, open_stream_dist_05 = _compute_water_masks(
        hm_orig, base_elev, wms_masks, tlm_gdb, out_dir, center_e, center_n, GRID_RES
    )
    wide_water_05 = water_05 & (~open_stream_bed_05)
    water_1m = water_05[::2, ::2]

    # 2. Read swissTLM3D layers
    bbox = (center_e - HALF_EXTENT_M - 80.0, center_n - HALF_EXTENT_M - 80.0, center_e + HALF_EXTENT_M + 80.0, center_n + HALF_EXTENT_M + 80.0)

    def _to_xz(g_bytes):
        g = shapely.force_2d(shapely.wkb.loads(g_bytes))
        return shapely.affinity.affine_transform(g, [1.0, 0.0, 0.0, -1.0, -center_e, center_n])

    _, _, eb_g, eb_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_EISENBAHN", bbox=bbox, columns=["KUNSTBAUTE"])
    _, _, st_g, st_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_STRASSE", bbox=bbox, columns=["OBJEKTART", "KUNSTBAUTE", "STUFE"])
    _, _, fg_g, fg_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_FLIESSGEWAESSER", bbox=bbox, columns=["VERLAUF", "NAME"])

    stream_open_lines = []
    for g, v, nm in zip(fg_g, fg_f[0], fg_f[1]):
        if int(v) == 100 and bool(nm and str(nm).strip()):
            gm = _to_xz(g)
            for p in (list(gm.geoms) if hasattr(gm, "geoms") else [gm]):
                if isinstance(p, shapely.LineString):
                    stream_open_lines.append(p)
    res_1m = (GRID_RES + 1) // 2  # 3073 @ 1.0 m/px
    m_open_stream_1m = (open_stream_dist_05[::2, ::2] <= 10.0) | (
        distance_transform_edt(~_rasterize_trench_lines(stream_open_lines, res_1m, 1.0, HALF_EXTENT_M)) <= 10.0
    )
    stream_open_buf_4m = shapely.ops.unary_union([s.buffer(4.0) for s in stream_open_lines]) if stream_open_lines else None

    # Pass 1: Longitudinal chord fill along non-tunnel rail corridors and dry non-water KUNSTBAUTE=200 road culverts
    rail_lines = []
    for g, kun in zip(eb_g, eb_f[0]):
        if int(kun) == 1000:
            continue
        gm = _to_xz(g)
        for p in (list(gm.geoms) if hasattr(gm, "geoms") else [gm]):
            if isinstance(p, shapely.LineString) and p.length >= 1.0:
                rail_lines.append(p)
    rail_merged = _snap_and_merge_lines(rail_lines, tol=0.25)
    n_rail = _fill_polyline_sags(hm_filled, rail_merged, water_05, sag_thresh=1.1, half_w_core=7.5, feather=5.0, win=105, ext_m=30.0)

    road_k200 = []
    road_k200_urban_canal = []
    stf_neg = []
    a9_lines = []
    urban_canal_objs = {8, 20, 9, 10, 11, 12}
    for g, obj, kun, stf in zip(st_g, st_f[0], st_f[1], st_f[2]):
        gm = _to_xz(g)
        for p in (list(gm.geoms) if hasattr(gm, "geoms") else [gm]):
            if not isinstance(p, shapely.LineString):
                continue
            if int(kun) == 200 and p.length <= 28.0:
                c = np.asarray(p.coords, dtype=np.float64)
                is_dry_culvert = (stream_open_buf_4m is None) or (not stream_open_buf_4m.intersects(p))
                max_rel_h = float(np.max(_sample_hm_asl(hm_filled, c[:, 0], c[:, 1]) - base_elev))
                if is_dry_culvert and max_rel_h < 120.0:
                    road_k200.append(p)
                elif (not is_dry_culvert) and int(obj) in urban_canal_objs and max_rel_h < 60.0:
                    road_k200_urban_canal.append(p)
            if int(stf) < 0 and int(kun) != 1000:
                stf_neg.append(p)
            if int(obj) == 2 and int(stf) >= 0:
                a9_lines.append(p)
    n_k200 = _fill_polyline_sags(hm_filled, road_k200, water_05, sag_thresh=1.2, half_w_core=5.0, feather=3.5, win=95, ext_m=25.0)
    if road_k200_urban_canal:
        n_k200 += _fill_polyline_sags(
            hm_filled, road_k200_urban_canal, wide_water_05, sag_thresh=0.45, half_w_core=4.5, feather=2.5, win=65, ext_m=18.0
        )

    def _solve_laplace_mask(m1: np.ndarray) -> int:
        s_u = np.arange(GRID_RES, dtype=np.float64) * 0.5
        r_u, c_u = np.meshgrid(s_u, s_u, indexing="ij")
        m05 = (map_coordinates(m1.astype(np.uint8), [r_u, c_u], order=0, mode="nearest") > 0) & (~water_05)
        m05[0, :] = False
        m05[-1, :] = False
        m05[:, 0] = False
        m05[:, -1] = False
        if not np.any(m05):
            return 0
        _, idx = distance_transform_edt(m05, return_indices=True)
        hm_filled[m05] = hm_filled[idx[0][m05], idx[1][m05]]
        comp_lbl, n_c = label(m05)
        slices = find_objects(comp_lbl)
        omega = 1.85
        for cid, sl in enumerate(slices, 1):
            if sl is None:
                continue
            r0, r1 = max(1, sl[0].start - 1), min(GRID_RES - 1, sl[0].stop + 1)
            c0, c1 = max(1, sl[1].start - 1), min(GRID_RES - 1, sl[1].stop + 1)
            sub = hm_filled[r0 - 1 : r1 + 1, c0 - 1 : c1 + 1]
            orig_sub = hm_orig[r0 - 1 : r1 + 1, c0 - 1 : c1 + 1]
            msub = comp_lbl[r0 - 1 : r1 + 1, c0 - 1 : c1 + 1] == cid
            rr, cc_i = np.ogrid[0 : sub.shape[0], 0 : sub.shape[1]]
            par = (rr + cc_i) & 1
            m_red = msub[1:-1, 1:-1] & (par[1:-1, 1:-1] == 0)
            m_blk = msub[1:-1, 1:-1] & (par[1:-1, 1:-1] == 1)
            for _ in range(240):
                avg_r = 0.25 * (sub[:-2, 1:-1] + sub[2:, 1:-1] + sub[1:-1, :-2] + sub[1:-1, 2:])
                upd_r = np.maximum(orig_sub[1:-1, 1:-1], sub[1:-1, 1:-1] + omega * (avg_r - sub[1:-1, 1:-1]))
                sub[1:-1, 1:-1][m_red] = upd_r[m_red]
                avg_b = 0.25 * (sub[:-2, 1:-1] + sub[2:, 1:-1] + sub[1:-1, :-2] + sub[1:-1, 2:])
                upd_b = np.maximum(orig_sub[1:-1, 1:-1], sub[1:-1, 1:-1] + omega * (avg_b - sub[1:-1, 1:-1]))
                sub[1:-1, 1:-1][m_blk] = upd_b[m_blk]
        return n_c

    # Pass 2a: Bounded harmonic Laplace inpainting for STUFE < 0 underpasses
    hm1 = hm_filled[::2, ::2]
    trough24 = _pit_4dir(hm1, 24, mode="max")
    dist_stf = distance_transform_edt(~_rasterize_trench_lines(stf_neg, res_1m, 1.0, HALF_EXTENT_M))
    under_cand = (dist_stf <= 55.0) & (trough24 >= 0.65)
    under_seed = (dist_stf <= 18.0) & (trough24 >= 1.2) & (~water_1m)
    ulbl, _ = label(under_cand)
    u_keep = np.isin(ulbl, np.unique(ulbl[under_seed & (ulbl > 0)]))
    under_roi = binary_dilation(u_keep, iterations=2)
    n_under_comp = _solve_laplace_mask(under_roi)

    # Pass 2b: Unified 8-dir enclosed vertical shaft & lightwell detection across all elevations
    hm1_post = hm_filled[::2, ::2]
    pit4_15 = _pit_4dir(hm1_post, 15, mode="min")
    min_8dir = _pit_8dir_max(hm1_post, radii=(4, 8, 12))
    gy1, gx1 = np.gradient(hm1_post, 1.0)
    slope1 = np.hypot(gx1, gy1)
    a9_excl = distance_transform_edt(~_rasterize_trench_lines(a9_lines, res_1m, 1.0, HALF_EXTENT_M)) <= 25.0
    lw_cand = ((min_8dir >= 1.2) | (pit4_15 >= 1.2)) & (~water_1m) & (~m_open_stream_1m) & (~a9_excl)
    lw_seed_deep = lw_cand & (min_8dir >= 5.0)
    lw_seed_lw = lw_cand & (pit4_15 >= 2.2) & (slope1 >= 1.0)
    llbl, _ = label(lw_cand)
    lsz = np.bincount(llbl.ravel())
    deep_lbls = {int(l) for l in np.unique(llbl[lw_seed_deep & (llbl > 0)]) if 1 <= lsz[l] <= 600}
    lw_lbls = {int(l) for l in np.unique(llbl[lw_seed_lw & (llbl > 0)]) if 6 <= lsz[l] <= 600}
    lw_keep = np.isin(llbl, sorted(deep_lbls | lw_lbls))
    iso_lw = binary_dilation(lw_keep, iterations=2) & (~water_1m) & (~m_open_stream_1m)
    n_lw_comp = _solve_laplace_mask(iso_lw)
    n_comp = n_under_comp + n_lw_comp

    fill_mask_05 = (hm_filled - hm_orig) > 0.25
    fill_mask_2048 = (fill_mask_05[:-1, :-1].reshape(2048, 3, 2048, 3).max(axis=(1, 3)).astype(np.uint8) * 255)
    mask_cache_path = cache_dir / "trench_fill_mask_2048.png"
    mask_cache_path.write_bytes(imagecodecs.png_encode(fill_mask_2048, level=6))

    filled_px = int(fill_mask_05.sum())
    max_fill = float((hm_filled - hm_orig).max())
    print(
        f"[Sion TrenchFill] rail_chords={n_rail}, road_k200_chords={n_k200}, laplace_comps={n_comp}, "
        f"filled_cells(>0.25m)={filled_px:,}, max_raise={max_fill:.2f}m in {time.perf_counter() - t0:.2f}s "
        f"(mask -> {mask_cache_path})"
    )
    return hm_filled.astype(np.float32), fill_mask_05


def condition_urban_plazas_and_roads(
    hm_asl: np.ndarray,
    cache_dir: Path,
    out_dir: Path,
    center_e: float,
    center_n: float,
    wms_masks: dict[str, np.ndarray] | None = None,
) -> np.ndarray:
    """
    Systemically condition bare-earth DEM across urban plazas/parking aprons and paved surface roads:
      Pass A: 6-step IRLS tilted planes on SwissTLM3D TLM_VERKEHRSAREAL (OBJEKTART in {5,8,10}) +
              TLM_VERKEHRSBAUTE_PLY (OBJEKTART==4) polygons >= 250 m2, feathered 6m with outer-slope,
              jump, and 1m TLM_GEBAEUDE_FOOTPRINT threshold guards.
      Pass B: Snapped (0.25m) 1.5m-resampled graph over paved surface TLM_STRASSE segments with
              35th-pct cross-track sampling, 160-step bi-Laplacian-damped longitudinal solve, and
              class-prioritized carriageway blending (hw + sw*0.5, 4.5m feather) with steep-wall,
              side-cut, and 1m building guards.
    """
    import pyogrio.raw
    import shapely
    import shapely.wkb

    t0 = time.perf_counter()
    tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
    if not tlm_gdb.exists():
        zip_path = cache_dir / "swisstlm3d_2026-02_2056_5728.gdb.zip"
        if zip_path.exists():
            with zipfile.ZipFile(zip_path, "r") as zf:
                zf.extractall(cache_dir)
    if not tlm_gdb.exists():
        raise RuntimeError(f"swissTLM3D GDB missing at {tlm_gdb}; run cache setup first.")

    hm_orig = hm_asl.astype(np.float64, copy=True)
    hm = hm_orig.copy()
    gy0, gx0 = np.gradient(hm_orig, CELL_SIZE_M)
    slope0 = np.hypot(gx0, gy0)

    e_min = center_e - HALF_EXTENT_M
    n_max = center_n + HALF_EXTENT_M
    grid_e = e_min + np.arange(GRID_RES, dtype=np.float64) * CELL_SIZE_M
    grid_n = n_max - np.arange(GRID_RES, dtype=np.float64) * CELL_SIZE_M

    # 1. Flowing water mask (shared _compute_water_masks authority)
    base_elev_est = round(float(np.percentile(hm_orig, 5.0)), 2)
    water_05, open_stream_bed_05, _ = _compute_water_masks(
        hm_orig.astype(np.float32), base_elev_est, wms_masks, tlm_gdb, out_dir, center_e, center_n, GRID_RES
    )
    wide_water_05 = water_05 & (~open_stream_bed_05)

    # 2. Building footprint mask & 1m threshold distance field
    bbox = (e_min - 30.0, center_n - HALF_EXTENT_M - 30.0, center_e + HALF_EXTENT_M + 30.0, n_max + 30.0)
    _, _, gf_g, _ = pyogrio.raw.read(str(tlm_gdb), layer="TLM_GEBAEUDE_FOOTPRINT", bbox=bbox, columns=[])
    bldg_05 = np.zeros((GRID_RES, GRID_RES), dtype=bool)
    for g_bytes in gf_g:
        geom = shapely.force_2d(shapely.wkb.loads(g_bytes))
        for p in (list(geom.geoms) if hasattr(geom, "geoms") else [geom]):
            if p.is_empty:
                continue
            bx0, by0, bx1, by1 = p.bounds
            ix0 = max(0, int(math.floor((bx0 - e_min) / CELL_SIZE_M)))
            ix1 = min(GRID_RES - 1, int(math.ceil((bx1 - e_min) / CELL_SIZE_M)))
            iz0 = max(0, int(math.floor((n_max - by1) / CELL_SIZE_M)))
            iz1 = min(GRID_RES - 1, int(math.ceil((n_max - by0) / CELL_SIZE_M)))
            if ix1 < ix0 or iz1 < iz0:
                continue
            ge, gn = np.meshgrid(grid_e[ix0 : ix1 + 1], grid_n[iz0 : iz1 + 1])
            bldg_05[iz0 : iz1 + 1, ix0 : ix1 + 1] |= shapely.contains_xy(p, ge.ravel(), gn.ravel()).reshape(ge.shape)
    bldg_dist_05 = distance_transform_edt(~bldg_05) * CELL_SIZE_M

    # ------------------------------------------------------------------
    # Pass A: Urban Plazas & Parking Aprons (6-step IRLS tilted planes)
    # ------------------------------------------------------------------
    import pyogrio
    avail_layers = {str(row[0]) for row in pyogrio.list_layers(str(tlm_gdb))}
    plaza_polys = []
    if "TLM_VERKEHRSAREAL" in avail_layers:
        m_vk, _, vk_g, vk_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_VERKEHRSAREAL", bbox=bbox, columns=["OBJEKTART"])
        vk_obj = vk_f[list(m_vk["fields"]).index("OBJEKTART")]
        for g_bytes, raw_obj in zip(vk_g, vk_obj):
            if g_bytes is None or raw_obj is None:
                continue
            if int(raw_obj) in {5, 8, 10}:
                geom = shapely.force_2d(shapely.wkb.loads(g_bytes))
                if geom is None or geom.is_empty:
                    continue
                for p in (list(geom.geoms) if hasattr(geom, "geoms") else [geom]):
                    if p is not None and not p.is_empty and p.area >= 250.0:
                        plaza_polys.append(p)
    if "TLM_VERKEHRSBAUTE_PLY" in avail_layers:
        m_vkb, _, vkb_g, vkb_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_VERKEHRSBAUTE_PLY", bbox=bbox, columns=["OBJEKTART"])
        vkb_obj = vkb_f[list(m_vkb["fields"]).index("OBJEKTART")]
        for g_bytes, raw_obj in zip(vkb_g, vkb_obj):
            if g_bytes is None or raw_obj is None:
                continue
            if int(raw_obj) == 4:
                geom = shapely.force_2d(shapely.wkb.loads(g_bytes))
                if geom is None or geom.is_empty:
                    continue
                for p in (list(geom.geoms) if hasattr(geom, "geoms") else [geom]):
                    if p is not None and not p.is_empty and p.area >= 250.0:
                        plaza_polys.append(p)

    plaza_core_05 = np.zeros((GRID_RES, GRID_RES), dtype=bool)
    n_plaza_fit = 0
    plaza_feather_m = 6.0

    for p in plaza_polys:
        bx0, by0, bx1, by1 = p.bounds
        pad = plaza_feather_m + 1.0
        ix0 = max(1, int(math.floor((bx0 - pad - e_min) / CELL_SIZE_M)))
        ix1 = min(GRID_RES - 2, int(math.ceil((bx1 + pad - e_min) / CELL_SIZE_M)))
        iz0 = max(1, int(math.floor((n_max - (by1 + pad)) / CELL_SIZE_M)))
        iz1 = min(GRID_RES - 2, int(math.ceil((n_max - (by0 - pad)) / CELL_SIZE_M)))
        if ix1 < ix0 or iz1 < iz0:
            continue

        ge, gn = np.meshgrid(grid_e[ix0 : ix1 + 1], grid_n[iz0 : iz1 + 1])
        poly_in = shapely.contains_xy(p, ge.ravel(), gn.ravel()).reshape(ge.shape)
        w_sub = water_05[iz0 : iz1 + 1, ix0 : ix1 + 1]
        bd_sub = bldg_dist_05[iz0 : iz1 + 1, ix0 : ix1 + 1]
        fit_m = poly_in & (~w_sub) & (bd_sub > 1.0)
        if int(fit_m.sum()) < 200:
            continue

        hm_sub = hm[iz0 : iz1 + 1, ix0 : ix1 + 1]
        fe = ge[fit_m]
        fn = gn[fit_m]
        fz = hm_sub[fit_m]
        e_bar = float(fe.mean())
        n_bar = float(fn.mean())
        dx = fe - e_bar
        dn = fn - n_bar
        A = np.column_stack([dx, dn, np.ones_like(dx)])

        # 6-step IRLS tilted plane fit with asymmetric residual band [-0.28, +0.16]m
        wts = np.ones(len(fz), dtype=np.float64)
        coef = np.zeros(3, dtype=np.float64)
        for _ in range(6):
            sw = np.sqrt(wts)
            coef, _, _, _ = np.linalg.lstsq(A * sw[:, None], fz * sw, rcond=None)
            res = fz - (A @ coef)
            in_band = (res >= -0.28) & (res <= 0.16)
            wts = np.where(
                in_band,
                1.0 / (1.0 + (res / 0.08) ** 2),
                0.015 / (1.0 + (res / 0.12) ** 2),
            )

        res = fz - (A @ coef)
        inlier = (res >= -0.28) & (res <= 0.16)
        inlier_frac = float(inlier.mean())
        slope_plane = math.hypot(float(coef[0]), float(coef[1]))
        if slope_plane > 0.08 or inlier_frac < 0.35:
            continue
        rms_in = float(np.sqrt(np.mean(res[inlier] ** 2)))
        if rms_in > 0.18:
            continue

        # Final unweighted OLS refit on inliers to lock exact plane
        coef, _, _, _ = np.linalg.lstsq(A[inlier], fz[inlier], rcond=None)
        if math.hypot(float(coef[0]), float(coef[1])) > 0.08:
            continue

        z_plane = coef[0] * (ge - e_bar) + coef[1] * (gn - n_bar) + coef[2]
        dist_out = distance_transform_edt(~poly_in) * CELL_SIZE_M
        u = np.clip(dist_out / plaza_feather_m, 0.0, 1.0)
        w = 1.0 - u * u * (3.0 - 2.0 * u)

        # Outer slope & jump guards outside the polygon
        outer = dist_out > 0.0
        s0_sub = slope0[iz0 : iz1 + 1, ix0 : ix1 + 1]
        jump = np.abs(z_plane - hm_sub)
        w = np.where(outer, w * np.clip((0.35 - s0_sub) / 0.20, 0.0, 1.0) * np.clip((0.85 - jump) / 0.55, 0.0, 1.0), w)
        w[w_sub] = 0.0
        w[bldg_05[iz0 : iz1 + 1, ix0 : ix1 + 1]] = 0.0

        delta = w * (z_plane - hm_sub)
        # Soft building-threshold guard: preserve building plinths without creating a 0.20m step-trench
        near_b = (bd_sub <= 0.65) & (~bldg_05[iz0 : iz1 + 1, ix0 : ix1 + 1])
        if np.any(near_b):
            hm_orig_sub = hm_orig[iz0 : iz1 + 1, ix0 : ix1 + 1]
            tot_d = (hm_sub + delta) - hm_orig_sub
            clamped_d = np.clip(tot_d, -0.45, 0.45)
            delta = np.where(near_b, (hm_orig_sub + clamped_d) - hm_sub, delta)

        hm[iz0 : iz1 + 1, ix0 : ix1 + 1] = hm_sub + delta
        plaza_core_05[iz0 : iz1 + 1, ix0 : ix1 + 1] |= fit_m
        n_plaza_fit += 1

    # ------------------------------------------------------------------
    # Pass B: Paved Surface Roads (snapped graph + bi-Laplacian solve)
    # ------------------------------------------------------------------
    road_specs = {
        2: (5.5, 0.0),
        0: (4.6, 0.0),
        1: (4.6, 0.0),
        6: (4.2, 0.0),
        8: (5.0, 1.65),
        20: (4.0, 1.45),
        9: (3.0, 1.25),
        10: (2.2, 0.90),
        11: (1.6, 0.0),
        12: (5.2, 1.40),
        4: (1.8, 0.0),
        15: (1.5, 0.0),
        16: (1.2, 0.0),
    }
    excl_kun = {200, 450, 900, 1000, 1100, 1200}

    # Urban settlement mask & vineyard exclusion so paved climbing lanes (obj 15/16) bench Old Town
    # (Rue des Chateaux / Place de la Majorie) without disturbing Clavau dry-stone footpaths.
    _, _, sn_g, sn_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_SIEDLUNGSNAME", bbox=bbox, columns=["OBJEKTART"])
    sied_polys = [
        p
        for g_b, o_r in zip(sn_g, sn_f[0])
        if int(o_r) in {2, 3}
        for p in (lambda gm: list(gm.geoms) if hasattr(gm, "geoms") else [gm])(shapely.force_2d(shapely.wkb.loads(g_b)))
        if not p.is_empty
    ]
    _, _, na_g_b, na_f_b = pyogrio.raw.read(str(tlm_gdb), layer="TLM_NUTZUNGSAREAL", bbox=bbox, columns=["OBJEKTART"])
    reben_polys = [
        p
        for g_b, o_r in zip(na_g_b, na_f_b[0])
        if int(o_r) == 17
        for p in (lambda gm: list(gm.geoms) if hasattr(gm, "geoms") else [gm])(shapely.force_2d(shapely.wkb.loads(g_b)))
        if not p.is_empty
    ]
    sied_tree = shapely.STRtree(sied_polys) if sied_polys else None
    reben_tree = shapely.STRtree(reben_polys) if reben_polys else None

    m_st, _, st_g, st_f = pyogrio.raw.read(
        str(tlm_gdb), layer="TLM_STRASSE", bbox=bbox, columns=["OBJEKTART", "KUNSTBAUTE", "BELAGSART", "STUFE"]
    )
    st_idx = {str(name): i for i, name in enumerate(m_st["fields"])}
    st_obj = st_f[st_idx["OBJEKTART"]]
    st_kun = st_f[st_idx["KUNSTBAUTE"]]
    st_bel = st_f[st_idx["BELAGSART"]]
    st_stf = st_f[st_idx["STUFE"]]

    def _snap_key(x_m: float, z_m: float) -> tuple[int, int]:
        return (int(round(x_m * 4.0)), int(round(z_m * 4.0)))

    excl_anchor_keys: set[tuple[int, int]] = set()
    raw_road_segs: list[tuple[np.ndarray, float, float, int, bool]] = []
    urban_canal_bridge_objs = {8, 20, 9, 10, 11, 12}

    for g_bytes, o_raw, k_raw, b_raw, s_raw in zip(st_g, st_obj, st_kun, st_bel, st_stf):
        obj = int(o_raw)
        kun = int(k_raw)
        bel = int(b_raw)
        stf = int(s_raw)
        geom = shapely.force_2d(shapely.wkb.loads(g_bytes))
        parts = list(geom.geoms) if hasattr(geom, "geoms") else [geom]
        is_excl = (kun in excl_kun) or (stf != 0)
        for ls in parts:
            if not isinstance(ls, shapely.LineString):
                continue
            coords = np.asarray(ls.coords, dtype=np.float64)
            if len(coords) < 2:
                continue
            xz = np.column_stack([coords[:, 0] - center_e, center_n - coords[:, 1]])
            # Allow short urban culverted canal crossings (kun==200 over narrow open_stream_bed, NOT wide rivers)
            # to participate in the roadbed grade solve so streets bridge continuously over La Sionne.
            is_urban_canal_bridge = False
            if kun == 200 and stf == 0 and obj in urban_canal_bridge_objs and ls.length <= 28.0:
                ix_chk = np.clip(np.round((xz[:, 0] + HALF_EXTENT_M) / CELL_SIZE_M).astype(np.int32), 0, GRID_RES - 1)
                iz_chk = np.clip(np.round((xz[:, 1] + HALF_EXTENT_M) / CELL_SIZE_M).astype(np.int32), 0, GRID_RES - 1)
                if not np.any(wide_water_05[iz_chk, ix_chk]):
                    is_urban_canal_bridge = True
                    is_excl = False
            if is_excl:
                excl_anchor_keys.add(_snap_key(float(xz[0, 0]), float(xz[0, 1])))
                excl_anchor_keys.add(_snap_key(float(xz[-1, 0]), float(xz[-1, 1])))
                continue
            if obj in {15, 16}:
                if bel != 100:
                    continue
                mid_lv = ls.interpolate(0.5, normalized=True)
                in_sied = bool(sied_tree is not None and any(sied_polys[int(si)].contains(mid_lv) for si in sied_tree.query(mid_lv)))
                in_reben = bool(reben_tree is not None and any(reben_polys[int(ri)].contains(mid_lv) for ri in reben_tree.query(mid_lv)))
                if not in_sied or in_reben:
                    continue
            elif not (bel == 100 or obj == 4 or is_urban_canal_bridge):
                continue
            spec = road_specs.get(obj)
            if spec is None:
                continue
            hw_m, sw_m = spec
            raw_road_segs.append((xz, hw_m, sw_m, obj, is_urban_canal_bridge))

    # Build 0.25m-snapped, 1.5m-resampled graph
    node_key_to_id: dict[tuple[int, int], int] = {}
    node_x: list[float] = []
    node_z: list[float] = []
    node_samples: list[list[float]] = []
    node_pinned: list[bool] = []
    seg_chains: list[tuple[list[int], float, float, int, bool]] = []

    def _get_or_add_node(x_m: float, z_m: float, snap: bool) -> int:
        if snap:
            key = _snap_key(x_m, z_m)
            nid = node_key_to_id.get(key)
            if nid is not None:
                return nid
            nid = len(node_x)
            node_key_to_id[key] = nid
            node_x.append(key[0] * 0.25)
            node_z.append(key[1] * 0.25)
            node_samples.append([])
            node_pinned.append(key in excl_anchor_keys)
            return nid
        nid = len(node_x)
        node_x.append(x_m)
        node_z.append(z_m)
        node_samples.append([])
        node_pinned.append(False)
        return nid

    hm_f32_post_a = hm.astype(np.float32)
    cross_offsets = np.linspace(-1.0, 1.0, 7, dtype=np.float64)

    for xz, hw_m, sw_m, _obj, is_canal_br in raw_road_segs:
        diffs = np.diff(xz, axis=0)
        lens = np.hypot(diffs[:, 0], diffs[:, 1])
        keep = np.concatenate([[True], lens > 1e-4])
        xz = xz[keep]
        if len(xz) < 2:
            continue
        diffs = np.diff(xz, axis=0)
        cum = np.concatenate([[0.0], np.cumsum(np.hypot(diffs[:, 0], diffs[:, 1]))])
        tot = float(cum[-1])
        if tot < 0.5:
            continue
        n_pts = max(2, int(round(tot / 1.5)) + 1)
        s_vals = np.linspace(0.0, tot, n_pts)
        px = np.interp(s_vals, cum, xz[:, 0])
        pz = np.interp(s_vals, cum, xz[:, 1])

        span = min(2.2, 0.45 * hw_m)
        h_end_a = float(_sample_hm_asl(hm_f32_post_a, np.array([px[0]]), np.array([pz[0]]))[0])
        h_end_b = float(_sample_hm_asl(hm_f32_post_a, np.array([px[-1]]), np.array([pz[-1]]))[0])
        chain: list[int] = []
        for k in range(n_pts):
            if is_canal_br and 0 < k < n_pts - 1:
                t_br = float(s_vals[k]) / max(1e-6, tot)
                h_rob = h_end_a + t_br * (h_end_b - h_end_a)
            else:
                k0 = max(0, k - 1)
                k1 = min(n_pts - 1, k + 1)
                tx = px[k1] - px[k0]
                tz = pz[k1] - pz[k0]
                tlen = math.hypot(tx, tz)
                if tlen > 1e-6:
                    nx, nz = -tz / tlen, tx / tlen
                else:
                    nx, nz = 0.0, 1.0
                sx = px[k] + cross_offsets * span * nx
                sz = pz[k] + cross_offsets * span * nz
                hs = _sample_hm_asl(hm_f32_post_a, sx, sz)
                cross_slope = abs(float(hs[-1] - hs[0])) / max(0.5, 2.0 * span)
                pct = 35.0 + 15.0 * float(np.clip((cross_slope - 0.06) / 0.10, 0.0, 1.0))
                h_rob = float(np.percentile(hs, pct))
            nid = _get_or_add_node(float(px[k]), float(pz[k]), snap=(k == 0 or k == n_pts - 1))
            node_samples[nid].append(h_rob)
            if not chain or chain[-1] != nid:
                chain.append(nid)
        if len(chain) >= 2:
            seg_chains.append((chain, hw_m, sw_m, _obj, is_canal_br))

    n_nodes = len(node_x)
    n_road_edges = 0
    if n_nodes > 0 and seg_chains:
        nx_arr = np.asarray(node_x, dtype=np.float64)
        nz_arr = np.asarray(node_z, dtype=np.float64)
        h0 = np.array([float(np.median(s)) for s in node_samples], dtype=np.float64)
        pinned = np.asarray(node_pinned, dtype=bool)

        # Pin arena borders, plaza cores, and wide rivers (allow urban culverted canal crossings to solve smoothly)
        pinned |= (np.abs(nx_arr) >= HALF_EXTENT_M - 6.0) | (np.abs(nz_arr) >= HALF_EXTENT_M - 6.0)
        ix_n = np.clip(np.round((nx_arr + HALF_EXTENT_M) / CELL_SIZE_M).astype(np.int32), 0, GRID_RES - 1)
        iz_n = np.clip(np.round((nz_arr + HALF_EXTENT_M) / CELL_SIZE_M).astype(np.int32), 0, GRID_RES - 1)
        pinned |= plaza_core_05[iz_n, ix_n] | wide_water_05[iz_n, ix_n]

        # Build undirected adjacency edge lists
        edge_u_list: list[int] = []
        edge_v_list: list[int] = []
        for chain, _, _, _, _ in seg_chains:
            for k in range(len(chain) - 1):
                u_id, v_id = chain[k], chain[k + 1]
                if u_id != v_id:
                    edge_u_list.append(u_id)
                    edge_v_list.append(v_id)
        eu = np.asarray(edge_u_list, dtype=np.int32)
        ev = np.asarray(edge_v_list, dtype=np.int32)
        n_road_edges = len(eu)
        deg = np.zeros(n_nodes, dtype=np.float64)
        np.add.at(deg, eu, 1.0)
        np.add.at(deg, ev, 1.0)
        inv_deg = np.where(deg > 0.0, 1.0 / np.maximum(deg, 1.0), 0.0)
        is_interior = deg >= 2.0

        # 160-step bi-Laplacian-damped longitudinal solve (alpha=0.008, lam=0.5, |dH|<=0.55m)
        h_sol = h0.copy()
        alpha = 0.008
        lam = 0.5
        for _ in range(160):
            nbr_sum = np.zeros(n_nodes, dtype=np.float64)
            np.add.at(nbr_sum, eu, h_sol[ev])
            np.add.at(nbr_sum, ev, h_sol[eu])
            lap = np.where(is_interior, nbr_sum * inv_deg - h_sol, 0.0)

            lap_nbr = np.zeros(n_nodes, dtype=np.float64)
            np.add.at(lap_nbr, eu, lap[ev])
            np.add.at(lap_nbr, ev, lap[eu])
            bilap = np.where(deg > 0.0, lap_nbr * inv_deg - lap, 0.0)

            h_sol = h_sol - (0.25 * lam) * bilap - alpha * (h_sol - h0)
            h_sol = np.clip(h_sol, h0 - 0.55, h0 + 0.55)
            h_sol[pinned] = h0[pinned]

        # Blend class-prioritized carriageways (core_hw = hw + sw*0.5, 4.5m feather)
        road_feather_m = 4.5
        best_pri = np.full((GRID_RES, GRID_RES), -1.0, dtype=np.float32)
        best_dist = np.full((GRID_RES, GRID_RES), 1e6, dtype=np.float32)
        best_core = np.zeros((GRID_RES, GRID_RES), dtype=np.float32)
        best_h = np.zeros((GRID_RES, GRID_RES), dtype=np.float32)
        best_climb = np.zeros((GRID_RES, GRID_RES), dtype=bool)
        best_canal_br = np.zeros((GRID_RES, GRID_RES), dtype=bool)
        best_urban_deck = np.zeros((GRID_RES, GRID_RES), dtype=bool)

        # Sort by core width ascending so higher-class roads overwrite lower-class ones cleanly
        seg_chains.sort(key=lambda item: item[1] + item[2] * 0.5)
        for chain, hw_m, sw_m, seg_obj, is_canal_br in seg_chains:
            is_climb_obj = seg_obj in {15, 16}
            is_urban_obj = seg_obj in {8, 20, 9, 10, 11, 12}
            core_hw = hw_m + sw_m * 0.5
            tot_w = core_hw + road_feather_m
            pri = float(core_hw)
            for k in range(len(chain) - 1):
                u_id, v_id = chain[k], chain[k + 1]
                ax, az = float(nx_arr[u_id]), float(nz_arr[u_id])
                bx, bz = float(nx_arr[v_id]), float(nz_arr[v_id])
                hu, hv = float(h_sol[u_id]), float(h_sol[v_id])
                ix0 = max(1, int(math.floor((min(ax, bx) - tot_w + HALF_EXTENT_M) / CELL_SIZE_M)))
                ix1 = min(GRID_RES - 2, int(math.ceil((max(ax, bx) + tot_w + HALF_EXTENT_M) / CELL_SIZE_M)))
                iz0 = max(1, int(math.floor((min(az, bz) - tot_w + HALF_EXTENT_M) / CELL_SIZE_M)))
                iz1 = min(GRID_RES - 2, int(math.ceil((max(az, bz) + tot_w + HALF_EXTENT_M) / CELL_SIZE_M)))
                if ix1 < ix0 or iz1 < iz0:
                    continue
                gx = -HALF_EXTENT_M + np.arange(ix0, ix1 + 1, dtype=np.float64)[None, :] * CELL_SIZE_M
                gz = -HALF_EXTENT_M + np.arange(iz0, iz1 + 1, dtype=np.float64)[:, None] * CELL_SIZE_M
                dx, dz = bx - ax, bz - az
                l2 = dx * dx + dz * dz
                if l2 < 1e-8:
                    t = np.zeros((iz1 - iz0 + 1, ix1 - ix0 + 1), dtype=np.float64)
                    dist = np.hypot(gx - ax, gz - az)
                else:
                    t = np.clip(((gx - ax) * dx + (gz - az) * dz) / l2, 0.0, 1.0)
                    dist = np.hypot(gx - (ax + t * dx), gz - (az + t * dz))
                in_r = dist < tot_w
                if not np.any(in_r):
                    continue
                sub_pri = best_pri[iz0 : iz1 + 1, ix0 : ix1 + 1]
                sub_dist = best_dist[iz0 : iz1 + 1, ix0 : ix1 + 1]
                sub_core = best_core[iz0 : iz1 + 1, ix0 : ix1 + 1]
                sub_h = best_h[iz0 : iz1 + 1, ix0 : ix1 + 1]
                sub_climb = best_climb[iz0 : iz1 + 1, ix0 : ix1 + 1]
                sub_cbr = best_canal_br[iz0 : iz1 + 1, ix0 : ix1 + 1]
                sub_ud = best_urban_deck[iz0 : iz1 + 1, ix0 : ix1 + 1]

                in_core = dist <= core_hw
                prev_in_core = (sub_pri >= 0.0) & (sub_dist <= sub_core)
                # Core beats feather; higher priority wins in core; closest wins on tie
                win = in_r & (
                    (sub_pri < 0.0)
                    | (in_core & (~prev_in_core))
                    | (in_core & prev_in_core & ((pri > sub_pri + 1e-4) | ((np.abs(pri - sub_pri) <= 1e-4) & (dist < sub_dist))))
                    | ((~in_core) & (~prev_in_core) & ((dist - core_hw) < (sub_dist - sub_core)))
                )
                if np.any(win):
                    h_edge = (hu + t * (hv - hu)).astype(np.float32)
                    sub_pri[win] = pri
                    sub_dist[win] = dist[win].astype(np.float32)
                    sub_core[win] = core_hw
                    sub_h[win] = h_edge[win]
                    sub_climb[win] = is_climb_obj
                    sub_cbr[win] = is_canal_br
                    sub_ud[win] = is_urban_obj & in_core[win]

        # Allow urban roads & culverted canal crossings to condition across narrow open_stream_bed (La Sionne culvert),
        # while always keeping wide rivers (Rhone / La Borgne) untouched.
        eff_water_05 = np.where(best_canal_br | best_urban_deck, wide_water_05, water_05)
        active = (best_pri >= 0.0) & (~plaza_core_05) & (~eff_water_05) & (~bldg_05)
        if np.any(active):
            hm_before_b = hm.copy()
            water_dist_05 = distance_transform_edt(~eff_water_05) * CELL_SIZE_M
            u = np.clip((best_dist[active] - best_core[active]) / road_feather_m, 0.0, 1.0)
            w = 1.0 - u * u * (3.0 - 2.0 * u)
            outer = best_dist[active] > best_core[active]
            s0_a = slope0[active]
            hm_a = hm[active]
            dh_a = best_h[active] - hm_a
            iz_act, ix_act = np.where(active)
            gx_act = -HALF_EXTENT_M + ix_act.astype(np.float64) * CELL_SIZE_M
            gz_act = -HALF_EXTENT_M + iz_act.astype(np.float64) * CELL_SIZE_M
            in_old_town_climb = (gx_act >= -120.0) & (gx_act <= 150.0) & (gz_act >= -345.0) & (gz_act <= -150.0)
            is_climb_bench = best_climb[active] | in_old_town_climb | (gz_act <= -380.0)
            is_urban_core = best_urban_deck[active] | best_canal_br[active]
            # Full longitudinal grade leveling inside urban road cores & culverted canal crossings
            # so zero LiDAR cross-slope noise or canal trench steps survive across roads/junctions.
            water_guard = np.where(best_canal_br[active], 1.0, np.clip(water_dist_05[active] / 2.0, 0.0, 1.0))
            outer_dh_guard = np.clip((2.60 - np.abs(dh_a)) / 0.80, 0.0, 1.0)
            outer_slope_guard = np.clip((0.85 - s0_a) / 0.30, 0.0, 1.0)
            valley_dh_guard = np.clip((0.90 - np.abs(dh_a)) / 0.45, 0.0, 1.0)
            valley_slope_guard = np.clip((0.32 - s0_a) / 0.14, 0.0, 1.0)
            valley_outer_slope = np.clip((0.40 - s0_a) / 0.22, 0.0, 1.0)
            core_w = np.where(
                is_urban_core | is_climb_bench,
                w * water_guard,
                w * valley_dh_guard * valley_slope_guard * water_guard,
            )
            outer_w = np.where(
                is_climb_bench,
                w * outer_dh_guard * outer_slope_guard * water_guard,
                w * valley_dh_guard * valley_slope_guard * valley_outer_slope * water_guard,
            )
            w = np.where(outer, outer_w, core_w)
            delta_b = np.zeros_like(hm)
            delta_b[active] = w * dh_a
            # Soft building-edge guard (0..0.65m): avoid 0.20m shelf trenches inside narrow canyons
            near_b = (bldg_dist_05 <= 0.65) & (~bldg_05)
            if np.any(near_b):
                tot_pre = (hm_before_b[near_b] + delta_b[near_b]) - hm_orig[near_b]
                delta_b[near_b] = (hm_orig[near_b] + np.clip(tot_pre, -0.45, 0.45)) - hm_before_b[near_b]
            # Mild 0.6m Gaussian smoothing on Pass B delta prevents sharp 1-cell steps at mask/guard edges
            delta_b = gaussian_filter(delta_b, sigma=1.2)
            delta_b[plaza_core_05 | eff_water_05 | bldg_05] = 0.0
            hm = hm_before_b + delta_b
            if np.any(near_b):
                tot_d = np.clip(hm[near_b] - hm_orig[near_b], -0.45, 0.45)
                hm[near_b] = hm_orig[near_b] + tot_d

        # Physics DEM parity recess: lower bare-earth DEM cleanly by 5 cm beneath urban road & plaza decks
        # (feathered over 1.5 m outside deck cores, never touching buildings or wide rivers) so bare terrain
        # never pokes through smooth RSTR decks while TerrainField stays step-free (<= 5 cm delta).
        deck_recess_core = (plaza_core_05 | best_urban_deck | best_canal_br) & (~bldg_05) & (~wide_water_05)
        if np.any(deck_recess_core):
            dist_recess = distance_transform_edt(~deck_recess_core) * CELL_SIZE_M
            u_rec = np.clip(dist_recess / 1.5, 0.0, 1.0)
            w_rec = (1.0 - u_rec * u_rec * (3.0 - 2.0 * u_rec)) * (~bldg_05) * (~wide_water_05)
            hm -= 0.05 * w_rec

    # Keep arena border untouched
    hm[0, :] = hm_orig[0, :]
    hm[-1, :] = hm_orig[-1, :]
    hm[:, 0] = hm_orig[:, 0]
    hm[:, -1] = hm_orig[:, -1]

    diff_abs = np.abs(hm - hm_orig)
    touched = int((diff_abs > 0.01).sum())
    perim_mask = (bldg_dist_05 <= 1.0) & (~bldg_05)
    perim_over = int((diff_abs[perim_mask] > 0.30).sum()) if np.any(perim_mask) else 0
    print(
        f"[Sion DEM Condition] plazas_fit={n_plaza_fit}/{len(plaza_polys)}, road_nodes={n_nodes:,}, "
        f"road_edges={n_road_edges:,}, touched_cells(>1cm)={touched:,}, max_delta={float(diff_abs.max()):.2f}m, "
        f"bldg_perim(>0.30m)={perim_over} in {time.perf_counter() - t0:.2f}s"
    )
    return hm.astype(np.float32)


def build_heightmap(
    tif_paths: dict[tuple[int, int], Path],
    center_e: float,
    center_n: float,
    cache_dir: Path | None = None,
    out_dir: Path | None = None,
    wms_masks: dict[str, np.ndarray] | None = None,
) -> tuple[np.ndarray, np.ndarray, float, float, float]:
    ekms = sorted({k[0] for k in tif_paths})
    nkms = sorted({k[1] for k in tif_paths}, reverse=True)  # north-to-south rows
    tile_px = 2000
    mosaic = np.zeros((len(nkms) * tile_px, len(ekms) * tile_px), dtype=np.float32)

    for ni, nk in enumerate(nkms):
        for ei, ek in enumerate(ekms):
            arr = tifffile.imread(str(tif_paths[(ek, nk)]))
            if arr.shape != (tile_px, tile_px):
                raise RuntimeError(f"Unexpected DEM tile shape {arr.shape} in {tif_paths[(ek, nk)]}")
            mosaic[ni * tile_px : (ni + 1) * tile_px, ei * tile_px : (ei + 1) * tile_px] = arr

    e_origin = ekms[0] * 1000.0
    n_top = (nkms[0] + 1) * 1000.0

    # Grid coordinates in RustToDust:
    # row iz (0..6144): Z = -1536 + iz * 0.5 (North -> South), N = center_n - Z
    # col ix (0..6144): X = -1536 + ix * 0.5 (West -> East),   E = center_e + X
    hm_asl = sample_mosaic_grid(mosaic, e_origin, n_top, center_e, center_n, GRID_RES)

    # Anchor valley floor near y = 0m using 5th percentile BEFORE trench fill!
    base_elev = round(float(np.percentile(hm_asl, 5.0)), 2)

    if cache_dir is not None and out_dir is not None:
        hm_asl, _ = fill_bare_earth_trenches(
            hm_asl, cache_dir, out_dir, center_e, center_n, base_elev, wms_masks=wms_masks
        )
        hm_asl = condition_urban_plazas_and_roads(
            hm_asl, cache_dir, out_dir, center_e, center_n, wms_masks=wms_masks
        )

    step_s = (GRID_RES - 1) / float(SURFACE_TEX_RES - 1)
    s_idx = np.arange(SURFACE_TEX_RES, dtype=np.float64) * step_s
    rs, cs = np.meshgrid(s_idx, s_idx, indexing="ij")
    surf_dem_asl = map_coordinates(hm_asl, [rs, cs], order=1, mode="nearest").astype(np.float32)

    hm_rel = (hm_asl - base_elev).astype(np.float32)
    return hm_rel, surf_dem_asl, base_elev, float(hm_rel.min()), float(hm_rel.max())


def export_heightmap_u16z(
    hm: np.ndarray,
    out_path: Path,
    fixed_scale: float | None = None,
    zlib_level: int = 6,
) -> tuple[float, float, str]:
    """
    Export quantized heightmap as rdhm_v2 (.u16z):
      Header (24 bytes LE):
        magic="RDHM", uint32 version=2, uint32 gridRes,
        float32 minY, float32 scale, uint32 rawByteCount
      Payload:
        zlib-compressed row-wise zig-zag int16 spatial prediction residuals of uint16[gridRes*gridRes].
    """
    min_y = float(np.float32(hm.min()))
    max_y = float(np.float32(hm.max()))
    if fixed_scale is not None:
        scale = float(np.float32(fixed_scale))
        if (max_y - min_y) / scale > 65535.0:
            raise RuntimeError(
                f"Height range [{min_y:.2f}, {max_y:.2f}] exceeds uint16 capacity at fixed_scale={scale}"
            )
    else:
        scale = float(np.float32(max(1e-6, (max_y - min_y) / 65535.0)))
    q = np.clip(np.round((hm.astype(np.float64) - min_y) / scale), 0, 65535).astype(np.uint16)

    pred = np.empty_like(q)
    pred[0, 0] = 0
    pred[1:, 0] = q[:-1, 0]
    pred[:, 1:] = q[:, :-1]

    diff = (q.astype(np.int32) - pred.astype(np.int32)).astype(np.int16)
    d32 = diff.astype(np.int32)
    zz = (((d32 << 1) ^ (d32 >> 15)) & 0xFFFF).astype(np.uint16)
    raw_bytes = np.ascontiguousarray(zz, dtype="<u2").tobytes()
    compressed = zlib.compress(raw_bytes, level=zlib_level)
    header = struct.pack("<4sIIffI", b"RDHM", 2, int(hm.shape[0]), min_y, scale, len(raw_bytes))
    payload = header + compressed
    out_path.write_bytes(payload)
    dem_hash = hashlib.sha256(payload).hexdigest()
    return min_y, scale, dem_hash


def load_heightmap_u16z(in_path: Path) -> np.ndarray:
    """Decode rdhm_v2 (.u16z) back into float32 (gridRes, gridRes) array."""
    raw = in_path.read_bytes()
    magic, ver, grid_res, min_y, scale, _raw_len = struct.unpack_from("<4sIIffI", raw, 0)
    if magic != b"RDHM" or ver != 2:
        raise RuntimeError(f"Unsupported heightmap format in {in_path}")
    payload = zlib.decompress(raw[24:])
    zz = np.frombuffer(payload, dtype="<u2").reshape(grid_res, grid_res)
    diff = ((zz.astype(np.int32) >> 1) ^ -(zz.astype(np.int32) & 1)).astype(np.int64)
    col0 = np.cumsum(diff[:, 0]) & 0xFFFF
    q = np.empty((grid_res, grid_res), dtype=np.int64)
    q[:, 0] = col0
    q[:, 1:] = (col0[:, None] + np.cumsum(diff[:, 1:], axis=1)) & 0xFFFF
    return (min_y + q.astype(np.float32) * scale).astype(np.float32)


class _HttpRangeFile(io.RawIOBase):
    def __init__(self, url: str) -> None:
        self.url = url
        for attempt in range(4):
            try:
                req = urllib.request.Request(url, method="HEAD", headers={"User-Agent": "RustToDust-SionBaker/1.0"})
                with urllib.request.urlopen(req, timeout=20) as r:
                    self.length = int(r.headers["Content-Length"])
                break
            except Exception:
                if attempt == 3:
                    raise
                time.sleep(0.5 * (attempt + 1))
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
        for attempt in range(4):
            try:
                req = urllib.request.Request(
                    self.url,
                    headers={"Range": f"bytes={self.pos}-{end}", "User-Agent": "RustToDust-SionBaker/1.0"},
                )
                with urllib.request.urlopen(req, timeout=30) as r:
                    data = r.read()
                self.pos += len(data)
                return data
            except Exception:
                if attempt == 3:
                    raise
                time.sleep(0.5 * (attempt + 1))
        return b""


def _fetch_stac_alti_4m_catalog(wgs_bbox: tuple[float, float, float, float]) -> dict[tuple[int, int], str]:
    bbox_str = f"{wgs_bbox[0]:.6f},{wgs_bbox[1]:.6f},{wgs_bbox[2]:.6f},{wgs_bbox[3]:.6f}"
    url: str | None = f"{STAC_ALTI_URL}?bbox={urllib.parse.quote(bbox_str)}&limit=100"
    best: dict[tuple[int, int], tuple[int, str]] = {}
    pages = 0
    while url:
        req = urllib.request.Request(url, headers={"User-Agent": "RustToDust-SionBaker/1.0"})
        with urllib.request.urlopen(req, timeout=30) as r:
            data = json.loads(r.read().decode("utf-8"))
        for item in data.get("features", []):
            m = re.match(r"swissalti3d_(\d{4})_(\d{4})-(\d{4})$", item["id"])
            if not m:
                continue
            yr, ek, nk = int(m.group(1)), int(m.group(2)), int(m.group(3))
            for asset_name, asset in item.get("assets", {}).items():
                if "_2_2056_5728.tif" in asset_name:
                    prev = best.get((ek, nk))
                    if prev is None or yr > prev[0]:
                        best[(ek, nk)] = (yr, asset["href"])
        next_url = None
        for link in data.get("links", []):
            if link.get("rel") == "next":
                next_url = link.get("href")
                break
        url = next_url
        pages += 1
        if pages > 80:
            break
    return {k: v[1] for k, v in best.items()}


def _fetch_tile_page1(ek: int, nk: int, href: str, tile_cache_dir: Path) -> None:
    npy_path = tile_cache_dir / f"{ek}_{nk}_4m.npy"
    if npy_path.exists():
        arr = np.load(npy_path)
        if arr.shape == (OUTER_TILE_OVERVIEW_PX, OUTER_TILE_OVERVIEW_PX):
            return
    for attempt in range(4):
        try:
            with _HttpRangeFile(href) as f:
                with tifffile.TiffFile(f) as tif:
                    idx = 1 if len(tif.pages) > 1 else 0
                    arr = tif.pages[idx].asarray().astype(np.float32)
            break
        except Exception:
            if attempt == 3:
                raise
            time.sleep(0.5 * (attempt + 1))
    if arr.shape != (OUTER_TILE_OVERVIEW_PX, OUTER_TILE_OVERVIEW_PX):
        arr = zoom(arr, (OUTER_TILE_OVERVIEW_PX / arr.shape[0], OUTER_TILE_OVERVIEW_PX / arr.shape[1]), order=1).astype(np.float32)
    tmp_path = tile_cache_dir / f".tmp_{ek}_{nk}.npy"
    np.save(tmp_path, arr)
    tmp_path.replace(npy_path)


def acquire_outer_dem_mosaic(
    cache_dir: Path, center_e: float, center_n: float
) -> tuple[np.ndarray, float, float]:
    e0 = center_e - OUTER_HALF_M - 200.0
    e1 = center_e + OUTER_HALF_M + 200.0
    n0 = center_n - OUTER_HALF_M - 200.0
    n1 = center_n + OUTER_HALF_M + 200.0

    ek_min = int(math.floor(e0 / 1000.0))
    ek_max = int(math.floor((e1 - 1e-6) / 1000.0))
    nk_min = int(math.floor(n0 / 1000.0))
    nk_max = int(math.floor((n1 - 1e-6) / 1000.0))

    needed = [(ek, nk) for ek in range(ek_min, ek_max + 1) for nk in range(nk_min, nk_max + 1)]
    tile_cache_dir = cache_dir / "alpine_4m"
    tile_cache_dir.mkdir(parents=True, exist_ok=True)

    missing = [(ek, nk) for (ek, nk) in needed if not (tile_cache_dir / f"{ek}_{nk}_4m.npy").exists()]
    if missing:
        tr = pyproj.Transformer.from_crs("EPSG:2056", "EPSG:4326", always_xy=True)
        lon0, lat0 = tr.transform(e0, n0)
        lon1, lat1 = tr.transform(e1, n1)
        print(f"[Sion Outer] Querying swissALTI3D STAC for {len(needed)} 1km tiles ({len(missing)} uncached)...")
        catalog = _fetch_stac_alti_4m_catalog((lon0, lat0, lon1, lat1))
        tasks = [(ek, nk, catalog[(ek, nk)]) for (ek, nk) in missing if (ek, nk) in catalog]
        with concurrent.futures.ThreadPoolExecutor(max_workers=6) as pool:
            futs = [pool.submit(_fetch_tile_page1, ek, nk, href, tile_cache_dir) for (ek, nk, href) in tasks]
            done = 0
            for fut in concurrent.futures.as_completed(futs):
                fut.result()
                done += 1
                if done % 200 == 0 or done == len(futs):
                    print(f"  fetched {done}/{len(futs)} 4m DEM overviews")

    cols = ek_max - ek_min + 1
    rows = nk_max - nk_min + 1
    mosaic = np.full((rows * OUTER_TILE_OVERVIEW_PX, cols * OUTER_TILE_OVERVIEW_PX), np.nan, dtype=np.float32)

    valid_count = 0
    for ek in range(ek_min, ek_max + 1):
        for nk in range(nk_min, nk_max + 1):
            p = tile_cache_dir / f"{ek}_{nk}_4m.npy"
            if p.exists():
                arr = np.load(p)
                r0 = (nk_max - nk) * OUTER_TILE_OVERVIEW_PX
                c0 = (ek - ek_min) * OUTER_TILE_OVERVIEW_PX
                mosaic[r0 : r0 + OUTER_TILE_OVERVIEW_PX, c0 : c0 + OUTER_TILE_OVERVIEW_PX] = arr
                valid_count += 1

    print(f"[Sion Outer] Loaded {valid_count}/{len(needed)} 4m tiles into {mosaic.shape[1]}x{mosaic.shape[0]} mosaic")
    if np.isnan(mosaic).any():
        from scipy.ndimage import distance_transform_edt
        mask = np.isnan(mosaic)
        _, idx = distance_transform_edt(mask, return_indices=True)
        mosaic[mask] = mosaic[idx[0][mask], idx[1][mask]]

    e_origin = ek_min * 1000.0
    n_top = (nk_max + 1) * 1000.0
    return mosaic, e_origin, n_top


def _rasterize_polygons_into(
    geoms_wkb,
    values,
    target: np.ndarray,
    center_e: float,
    center_n: float,
    half_m: float,
    res: int,
    px_m: float,
    value_map: dict[int, float],
    mode: str = "max",
) -> None:
    import shapely.wkb
    grid_e = center_e - half_m + (np.arange(res, dtype=np.float64) + 0.5) * px_m
    grid_n = center_n + half_m - (np.arange(res, dtype=np.float64) + 0.5) * px_m
    e_min = center_e - half_m
    n_max = center_n + half_m
    min_small_area = px_m * px_m * 0.25

    for g_bytes, raw_val in zip(geoms_wkb, values):
        code = int(raw_val)
        w = value_map.get(code)
        if w is None:
            continue
        geom = shapely.wkb.loads(g_bytes)
        parts = list(geom.geoms) if hasattr(geom, "geoms") else [geom]
        for p in parts:
            if p.is_empty:
                continue
            minx, miny, maxx, maxy = p.bounds
            ix0 = max(0, int((minx - e_min) / px_m))
            ix1 = min(res - 1, int((maxx - e_min) / px_m))
            iz0 = max(0, int((n_max - maxy) / px_m))
            iz1 = min(res - 1, int((n_max - miny) / px_m))
            if ix1 < ix0 or iz1 < iz0:
                continue
            if ix0 == ix1 and iz0 == iz1:
                if p.area >= min_small_area:
                    if mode == "max":
                        if w > target[iz0, ix0]:
                            target[iz0, ix0] = w
                    else:
                        target[iz0, ix0] = w
            else:
                xs = grid_e[ix0 : ix1 + 1]
                zs = grid_n[iz0 : iz1 + 1]
                gx, gz = np.meshgrid(xs, zs)
                hit = shapely.contains_xy(p, gx.ravel(), gz.ravel()).reshape(gz.shape)
                sub = target[iz0 : iz1 + 1, ix0 : ix1 + 1]
                if mode == "max":
                    sub[hit] = np.maximum(sub[hit], w)
                else:
                    sub[hit] = w


def _rasterize_lines_into(
    geoms_wkb,
    values,
    target: np.ndarray,
    center_e: float,
    center_n: float,
    half_m: float,
    res: int,
    px_m: float,
    value_map: dict[int, float],
    step_m: float = 16.0,
) -> None:
    import shapely.wkb
    e_min = center_e - half_m
    n_max = center_n + half_m
    inv_px = 1.0 / px_m

    for g_bytes, raw_val in zip(geoms_wkb, values):
        w = value_map.get(int(raw_val))
        if w is None:
            continue
        geom = shapely.wkb.loads(g_bytes)
        parts = list(geom.geoms) if hasattr(geom, "geoms") else [geom]
        for ls in parts:
            coords = np.asarray(ls.coords, dtype=np.float64)
            if len(coords) < 2:
                continue
            p0 = coords[:-1, :2]
            p1 = coords[1:, :2]
            segs = p1 - p0
            lens = np.hypot(segs[:, 0], segs[:, 1])
            for k in range(len(lens)):
                seg_len = float(lens[k])
                n_pts = max(2, int(math.ceil(seg_len / step_m)) + 1)
                ts = np.linspace(0.0, 1.0, n_pts, dtype=np.float64)
                es = p0[k, 0] + ts * segs[k, 0]
                ns = p0[k, 1] + ts * segs[k, 1]
                ixs = np.floor((es - e_min) * inv_px).astype(np.int32)
                izs = np.floor((n_max - ns) * inv_px).astype(np.int32)
                valid = (ixs >= 0) & (ixs < res) & (izs >= 0) & (izs < res)
                if np.any(valid):
                    target[izs[valid], ixs[valid]] = np.maximum(target[izs[valid], ixs[valid]], w)


def _rasterize_road_lines_into(
    geoms_wkb,
    obj_vals,
    kun_vals,
    bel_vals,
    road_mask: np.ndarray,
    sidewalk_mask: np.ndarray,
    center_e: float,
    center_n: float,
    half_m: float,
    res: int,
    px_m: float,
) -> None:
    """Rasterize swissTLM3D TLM_STRASSE paved carriageways & sidewalk aprons aligned with RSTR."""
    import shapely.wkb

    road_specs = {
        2: (5.5, 0.0),
        0: (4.6, 0.0),
        1: (4.6, 0.0),
        6: (4.2, 0.0),
        8: (5.0, 1.65),
        20: (4.0, 1.45),
        9: (3.0, 1.25),
        10: (2.2, 0.90),
        11: (1.6, 0.0),
        12: (5.2, 1.40),
        4: (1.8, 0.0),
    }
    e_min = center_e - half_m
    n_max = center_n + half_m
    inv_px = 1.0 / px_m

    for g_bytes, obj_raw, kun_raw, bel_raw in zip(geoms_wkb, obj_vals, kun_vals, bel_vals):
        obj = int(obj_raw)
        kun = int(kun_raw)
        bel = int(bel_raw)
        if kun == 1000 or (200 <= kun <= 600) or bel == 200:
            continue
        spec = road_specs.get(obj)
        if spec is None:
            continue
        hw_m, sw_m = spec
        total_sw_m = hw_m + sw_m + (0.65 if sw_m > 0.0 else 0.0)
        geom = shapely.wkb.loads(g_bytes)
        parts = list(geom.geoms) if hasattr(geom, "geoms") else [geom]
        for ls in parts:
            coords = np.asarray(ls.coords, dtype=np.float64)
            if len(coords) < 2:
                continue
            for k in range(len(coords) - 1):
                ax, az = float(coords[k, 0] - e_min), float(n_max - coords[k, 1])
                bx, bz = float(coords[k + 1, 0] - e_min), float(n_max - coords[k + 1, 1])
                pad_m = total_sw_m + px_m
                ix0 = max(0, int(math.floor((min(ax, bx) - pad_m) * inv_px)))
                ix1 = min(res - 1, int(math.ceil((max(ax, bx) + pad_m) * inv_px)))
                iz0 = max(0, int(math.floor((min(az, bz) - pad_m) * inv_px)))
                iz1 = min(res - 1, int(math.ceil((max(az, bz) + pad_m) * inv_px)))
                if ix1 < ix0 or iz1 < iz0:
                    continue
                gx = (np.arange(ix0, ix1 + 1, dtype=np.float64)[None, :] + 0.5) * px_m
                gz = (np.arange(iz0, iz1 + 1, dtype=np.float64)[:, None] + 0.5) * px_m
                dx, dz = bx - ax, bz - az
                len2 = dx * dx + dz * dz
                if len2 < 1e-8:
                    dist2 = (gx - ax) ** 2 + (gz - az) ** 2
                else:
                    t = np.clip(((gx - ax) * dx + (gz - az) * dz) / len2, 0.0, 1.0)
                    px_c = ax + t * dx
                    pz_c = az + t * dz
                    dist2 = (gx - px_c) ** 2 + (gz - pz_c) ** 2
                road_mask[iz0 : iz1 + 1, ix0 : ix1 + 1] |= dist2 <= (hw_m + 0.35) ** 2
                if sw_m > 0.0:
                    sidewalk_mask[iz0 : iz1 + 1, ix0 : ix1 + 1] |= dist2 <= (total_sw_m) ** 2


def bake_outer_terrain(
    out_dir: Path,
    cache_dir: Path,
    center_e: float,
    center_n: float,
    base_elev: float,
    hm_inner: np.ndarray,
) -> dict:
    """
    Bake 49.152 km x 49.152 km outer DEM (heightmap_outer.u16z, 1537x1537 @ 32m/px, 0.25m step)
    and swissTLM3D landcover mask (terrain_outer_mask.png, 1536x1536 RGBA8), feathering the
    central +-1536m seamlessly onto hm_inner and terrain_surface_mask.png.
    """
    import pyogrio.raw

    mosaic, e_origin, n_top = acquire_outer_dem_mosaic(cache_dir, center_e, center_n)

    coords = -OUTER_HALF_M + np.arange(OUTER_GRID_RES, dtype=np.float64) * OUTER_CELL_SIZE_M
    xs, zs = np.meshgrid(coords, coords)
    e_pts = center_e + xs
    n_pts = center_n - zs
    col_coords = (e_pts - e_origin) / OUTER_OVERVIEW_RES_M - 0.5
    row_coords = (n_top - n_pts) / OUTER_OVERVIEW_RES_M - 0.5
    outer_dem_asl = map_coordinates(mosaic, [row_coords, col_coords], order=1, mode="nearest").astype(np.float32)
    outer_hm_rel = (outer_dem_asl - base_elev).astype(np.float32)

    # Feather central +-1536m cleanly onto hm_05m (which shares exact 32m multiples on grid!)
    in_res = hm_inner.shape[0]
    in_step = ARENA_SIZE_M / (in_res - 1)
    in_cx = np.clip((xs + HALF_EXTENT_M) / in_step, 0.0, float(in_res - 1))
    in_cz = np.clip((zs + HALF_EXTENT_M) / in_step, 0.0, float(in_res - 1))
    inner_sampled = map_coordinates(hm_inner, [in_cz, in_cx], order=1, mode="nearest").astype(np.float32)

    cheb = np.maximum(np.abs(xs), np.abs(zs))
    feather_w = np.clip((cheb - HALF_EXTENT_M) / 128.0, 0.0, 1.0).astype(np.float32)
    feather_w = feather_w * feather_w * (3.0 - 2.0 * feather_w)
    blended_hm = (inner_sampled * (1.0 - feather_w) + outer_hm_rel * feather_w).astype(np.float32)

    outer_hm_path = out_dir / "heightmap_outer.u16z"
    outer_min_y, outer_scale, outer_hash = export_heightmap_u16z(
        blended_hm, outer_hm_path, fixed_scale=OUTER_HEIGHTMAP_SCALE, zlib_level=9
    )
    print(
        f"[Sion Outer] Wrote {outer_hm_path.name}: {blended_hm.shape}, {outer_hm_path.stat().st_size:,} B "
        f"({outer_hm_path.stat().st_size / (1024 * 1024):.2f} MiB), "
        f"Y=[{blended_hm.min():.2f}, {blended_hm.max():.2f}]m (scale={outer_scale:.3f}m, sha={outer_hash[:12]}...)"
    )

    # Build 1536x1536 RGBA8 outer mask from swissTLM3D across 49.152 km
    tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
    if not tlm_gdb.exists():
        zip_path = cache_dir / "swisstlm3d_2026-02_2056_5728.gdb.zip"
        if zip_path.exists():
            with zipfile.ZipFile(zip_path, "r") as zf:
                zf.extractall(cache_dir)
    if not tlm_gdb.exists():
        raise RuntimeError(f"swissTLM3D GDB missing at {tlm_gdb}; run Sion baker cache setup first.")

    px_m = OUTER_SIZE_M / OUTER_MASK_RES  # 32.0m
    m_coords = -OUTER_HALF_M + (np.arange(OUTER_MASK_RES, dtype=np.float64) + 0.5) * px_m
    mxs, mzs = np.meshgrid(m_coords, m_coords)
    me_pts = center_e + mxs
    mn_pts = center_n - mzs
    m_col = (me_pts - e_origin) / OUTER_OVERVIEW_RES_M - 0.5
    m_row = (n_top - mn_pts) / OUTER_OVERVIEW_RES_M - 0.5
    mask_dem_asl = map_coordinates(mosaic, [m_row, m_col], order=1, mode="nearest").astype(np.float32)

    dem_smooth = gaussian_filter(mask_dem_asl, sigma=0.65)
    gy, gx = np.gradient(dem_smooth, px_m)
    slope = np.hypot(gx, gy)
    normal_y = 1.0 / np.sqrt(1.0 + slope * slope)

    rock = np.zeros((OUTER_MASK_RES, OUTER_MASK_RES), dtype=np.float32)
    veg = np.zeros((OUTER_MASK_RES, OUTER_MASK_RES), dtype=np.float32)
    urban = np.zeros((OUTER_MASK_RES, OUTER_MASK_RES), dtype=np.float32)
    water = np.zeros((OUTER_MASK_RES, OUTER_MASK_RES), dtype=np.float32)
    snow = np.zeros((OUTER_MASK_RES, OUTER_MASK_RES), dtype=np.float32)

    bbox = (center_e - OUTER_HALF_M, center_n - OUTER_HALF_M, center_e + OUTER_HALF_M, center_n + OUTER_HALF_M)

    print("[Sion Outer] Rasterizing swissTLM3D 49.152km layers into 1536x1536 outer mask...")
    _, _, bb_geoms, bb_flds = pyogrio.raw.read(str(tlm_gdb), layer="TLM_BODENBEDECKUNG", bbox=bbox, columns=["OBJEKTART"])
    _rasterize_polygons_into(
        bb_geoms, bb_flds[0], rock, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {1: 1.0, 2: 0.88, 3: 0.80, 7: 0.55, 8: 0.55}, mode="max"
    )
    _rasterize_polygons_into(
        bb_geoms, bb_flds[0], veg, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {12: 1.0, 13: 0.86, 6: 0.88, 14: 0.85}, mode="max"
    )
    wald_outer = veg.copy()
    _rasterize_polygons_into(
        bb_geoms, bb_flds[0], water, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {5: 1.0, 10: 1.0}, mode="max"
    )
    _rasterize_polygons_into(
        bb_geoms, bb_flds[0], snow, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {9: 1.0, 15: 0.95}, mode="max"
    )

    _, _, na_geoms, na_flds = pyogrio.raw.read(str(tlm_gdb), layer="TLM_NUTZUNGSAREAL", bbox=bbox, columns=["OBJEKTART"])
    _rasterize_polygons_into(
        na_geoms, na_flds[0], veg, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {17: 0.45, 15: 0.42, 16: 0.34, 18: 0.30}, mode="max"
    )
    na_urban = np.zeros((OUTER_MASK_RES, OUTER_MASK_RES), dtype=np.float32)
    _rasterize_polygons_into(
        na_geoms, na_flds[0], na_urban, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {0: 0.75, 4: 0.75, 5: 0.75, 9: 0.75, 10: 0.75, 14: 0.75, 19: 0.75, 21: 0.75, 23: 0.75, 25: 0.75}, mode="max"
    )

    _, _, sn_geoms, sn_flds = pyogrio.raw.read(str(tlm_gdb), layer="TLM_SIEDLUNGSNAME", bbox=bbox, columns=["OBJEKTART"])
    sn_urban = np.zeros((OUTER_MASK_RES, OUTER_MASK_RES), dtype=np.float32)
    _rasterize_polygons_into(
        sn_geoms, sn_flds[0], sn_urban, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {0: 0.55, 1: 0.55, 2: 0.55, 3: 0.55}, mode="max"
    )
    # Gate TLM_SIEDLUNGSNAME and broad TLM_NUTZUNGSAREAL settlement blocks out of forest/vegetated zones
    # and the inner-border meadow skirt so suburban lawns/meadows around +-1536m are never washed town-grey.
    m_cheb_outer = np.maximum(np.abs(mxs), np.abs(mzs))
    sn_gate = (veg < 0.18) & (wald_outer < 0.25) & (water < 0.15) & (m_cheb_outer >= HALF_EXTENT_M + 320.0)
    urban = np.maximum(urban, np.where(sn_gate, np.maximum(na_urban, sn_urban), 0.0))

    _, _, vk_geoms, vk_flds = pyogrio.raw.read(str(tlm_gdb), layer="TLM_VERKEHRSAREAL", bbox=bbox, columns=["OBJEKTART"])
    _rasterize_polygons_into(
        vk_geoms, vk_flds[0], urban, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {5: 0.90, 6: 0.90, 7: 0.90, 8: 0.90, 10: 0.85}, mode="max"
    )
    _, _, vkb_geoms, vkb_flds = pyogrio.raw.read(str(tlm_gdb), layer="TLM_VERKEHRSBAUTE_PLY", bbox=bbox, columns=["OBJEKTART"])
    _rasterize_polygons_into(
        vkb_geoms, vkb_flds[0], urban, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {4: 0.90, 6: 0.92}, mode="max"
    )

    _, _, st_geoms, st_flds = pyogrio.raw.read(str(tlm_gdb), layer="TLM_STRASSE", bbox=bbox, columns=["OBJEKTART"])
    _rasterize_lines_into(
        st_geoms, st_flds[0], urban, center_e, center_n, OUTER_HALF_M, OUTER_MASK_RES, px_m,
        {0: 0.85, 1: 0.90, 2: 0.95, 3: 0.85, 4: 0.80, 8: 0.85, 20: 0.88},
        step_m=16.0,
    )

    # Steep rock cliff boost & residual alpine pasture below treeline (~1950m ASL)
    slope_rock = np.clip((0.90 - normal_y) / 0.18, 0.0, 1.0)
    rock = np.clip(np.maximum(rock, slope_rock * 0.92), 0.0, 1.0)

    pasture_alt = np.clip((1980.0 - mask_dem_asl) / 260.0, 0.0, 1.0)
    pasture = pasture_alt * np.clip(1.0 - rock * 1.1, 0.0, 1.0) * np.clip(1.0 - urban, 0.0, 1.0) * np.clip(1.0 - water, 0.0, 1.0)
    veg = np.clip(np.maximum(veg, pasture * 0.28), 0.0, 1.0)
    veg = np.clip(veg * (1.0 - water * 0.95) * (1.0 - np.clip(snow, 0.0, 1.0) * 0.90), 0.0, 1.0)

    # Natural snowline & north-facing couloirs above 2100m ASL combined with TLM glaciers/snowfields
    fbm_snow = smooth_fbm_2d(OUTER_MASK_RES, seed=2100)
    north_aspect = np.clip(gy * 0.55, -0.25, 0.40)
    alt_snow = np.clip((mask_dem_asl + north_aspect * 320.0 - 2080.0 + (fbm_snow - 0.5) * 220.0) / 260.0, 0.0, 1.0)
    snow_hold = np.clip((normal_y - 0.55) / 0.22, 0.0, 1.0)
    snow = np.clip(np.maximum(snow, alt_snow * snow_hold), 0.0, 1.0)

    # Pack A: 128 neutral; < 128 water (down to 0); > 128 snow/glacier (up to 255). Prevents bilinear snow-water bleed!
    a_float = np.full((OUTER_MASK_RES, OUTER_MASK_RES), 128.0, dtype=np.float32)
    a_float -= np.clip(water, 0.0, 1.0) * 128.0
    a_float += np.clip(snow, 0.0, 1.0) * 127.0 * np.clip(1.0 - water, 0.0, 1.0)

    # Feather central +-1536m against terrain_surface_mask.png if present (keep valley meadow G <= 0.45 so it stays out of conifer band!)
    inner_mask_path = out_dir / "terrain_surface_mask.png"
    if inner_mask_path.exists():
        in_m = imagecodecs.png_decode(inner_mask_path.read_bytes()).astype(np.float32) / 255.0
        ih, iw = in_m.shape[:2]
        ix_in = np.clip((mxs + HALF_EXTENT_M) / ARENA_SIZE_M * (iw - 1), 0.0, iw - 1.0)
        iz_in = np.clip((mzs + HALF_EXTENT_M) / ARENA_SIZE_M * (ih - 1), 0.0, ih - 1.0)
        in_r = map_coordinates(in_m[..., 0], [iz_in, ix_in], order=1, mode="nearest")
        in_g_raw = map_coordinates(in_m[..., 1], [iz_in, ix_in], order=1, mode="nearest")
        # Preserve dense forest (Wald) G >= 0.85 across the +-1536m border so dense_forest never drops out;
        # only cap non-forest meadow/vineyard G at 0.45 so open pasture stays out of the conifer band.
        is_forest_px = (wald_outer >= 0.68) & (in_g_raw >= 0.35)
        in_g = np.where(is_forest_px, np.maximum(wald_outer, in_g_raw), in_g_raw * 0.45)
        in_b = map_coordinates(in_m[..., 2], [iz_in, ix_in], order=1, mode="nearest")
        in_a_wat = map_coordinates(in_m[..., 3], [iz_in, ix_in], order=1, mode="nearest")
        in_a_packed = 128.0 - np.clip(in_a_wat, 0.0, 1.0) * 128.0

        m_cheb = np.maximum(np.abs(mxs), np.abs(mzs))
        m_w = np.clip(1.0 - (m_cheb - HALF_EXTENT_M) / 160.0, 0.0, 1.0)
        rock = rock * (1.0 - m_w) + in_r * m_w
        veg = veg * (1.0 - m_w) + in_g * m_w
        urban = urban * (1.0 - m_w) + in_b * m_w
        a_float = a_float * (1.0 - m_w) + in_a_packed * m_w

    rgba = np.stack(
        [
            np.clip(np.round(rock * 63.0) * 4, 0, 252),
            np.clip(np.round(veg * 63.0) * 4, 0, 252),
            np.clip(np.round(urban * 63.0) * 4, 0, 252),
            np.clip(np.round(a_float / 4.0) * 4, 0, 252),
        ],
        axis=-1,
    ).astype(np.uint8)
    outer_mask_path = out_dir / "terrain_outer_mask.png"
    outer_mask_bytes = imagecodecs.png_encode(rgba, level=9)
    outer_mask_path.write_bytes(outer_mask_bytes)
    print(
        f"[Sion Outer] Wrote {outer_mask_path.name}: {OUTER_MASK_RES}x{OUTER_MASK_RES} RGBA8, "
        f"{len(outer_mask_bytes):,} B ({len(outer_mask_bytes) / (1024 * 1024):.2f} MiB)"
    )

    return {
        "outerSizeMeters": OUTER_SIZE_M,
        "outerGridRes": OUTER_GRID_RES,
        "outerCellSizeMeters": OUTER_CELL_SIZE_M,
        "outerHeightmapFile": "heightmap_outer.u16z",
        "outerHeightmapFormat": "rdhm_v2_u16_zigzag_zlib",
        "outerHeightmapMinY": outer_min_y,
        "outerHeightmapScale": outer_scale,
        "outerMaskTexture": "terrain_outer_mask.png",
        "outerMaskTextureSize": OUTER_MASK_RES,
        "outerMaskFormat": "png_rgba_rock_veg_urban_watersnow128",
    }


def reblend_outer_from_existing(out_dir: Path, hm_inner: np.ndarray) -> dict:
    """Re-blend inner +-1536m heightmap into existing heightmap_outer.u16z without fetching alpine_4m STAC."""
    outer_hm_path = out_dir / "heightmap_outer.u16z"
    outer_mask_path = out_dir / "terrain_outer_mask.png"
    if not (outer_hm_path.exists() and outer_mask_path.exists()):
        raise RuntimeError("Existing outer terrain files missing; cannot use --skip-outer.")
    existing_outer = load_heightmap_u16z(outer_hm_path)
    coords = -OUTER_HALF_M + np.arange(OUTER_GRID_RES, dtype=np.float64) * OUTER_CELL_SIZE_M
    xs, zs = np.meshgrid(coords, coords)
    in_res = hm_inner.shape[0]
    in_step = ARENA_SIZE_M / (in_res - 1)
    in_cx = np.clip((xs + HALF_EXTENT_M) / in_step, 0.0, float(in_res - 1))
    in_cz = np.clip((zs + HALF_EXTENT_M) / in_step, 0.0, float(in_res - 1))
    inner_sampled = map_coordinates(hm_inner, [in_cz, in_cx], order=1, mode="nearest").astype(np.float32)
    cheb = np.maximum(np.abs(xs), np.abs(zs))
    blended_hm = np.where(cheb < HALF_EXTENT_M, inner_sampled, existing_outer).astype(np.float32)
    outer_min_y, outer_scale, outer_hash = export_heightmap_u16z(
        blended_hm, outer_hm_path, fixed_scale=OUTER_HEIGHTMAP_SCALE, zlib_level=9
    )
    print(
        f"[Sion Outer] Re-blended inner core into {outer_hm_path.name}: "
        f"{outer_hm_path.stat().st_size:,} B (sha={outer_hash[:12]}...)"
    )
    return {
        "outerSizeMeters": OUTER_SIZE_M,
        "outerGridRes": OUTER_GRID_RES,
        "outerCellSizeMeters": OUTER_CELL_SIZE_M,
        "outerHeightmapFile": "heightmap_outer.u16z",
        "outerHeightmapFormat": "rdhm_v2_u16_zigzag_zlib",
        "outerHeightmapMinY": outer_min_y,
        "outerHeightmapScale": outer_scale,
        "outerMaskTexture": "terrain_outer_mask.png",
        "outerMaskTextureSize": OUTER_MASK_RES,
        "outerMaskFormat": "png_rgba_rock_veg_urban_watersnow128",
    }


def acquire_wms_masks(
    cache_dir: Path, e0: float, n0: float, e1: float, n1: float, res: int = SURFACE_TEX_RES
) -> dict[str, np.ndarray]:
    """Fetch and cache Swisstopo label-free TLM WMS layers for water, roads, rail, and forest."""
    bbox_key = f"{int(round(e0))}_{int(round(n0))}_{int(round(e1))}_{int(round(n1))}_{res}"
    specs = {
        "tlm_color": ("ch.swisstopo.swisstlm3d-karte-farbe", "FALSE"),
        "roads": ("ch.swisstopo.swisstlm3d-strassen", "TRUE"),
        "rail": ("ch.swisstopo.swisstlm3d-eisenbahnnetz", "TRUE"),
        "forest": ("ch.swisstopo.swisstlm3d-wald", "TRUE"),
    }
    out: dict[str, np.ndarray] = {}
    for key, (layer, transparent) in specs.items():
        dest = cache_dir / f"wms_{key}_{bbox_key}.png"
        if not (dest.exists() and dest.stat().st_size > 0):
            url = (
                f"{WMS_BASE_URL}?SERVICE=WMS&VERSION=1.3.0&REQUEST=GetMap"
                f"&LAYERS={layer}&STYLES=default&CRS=EPSG:2056"
                f"&BBOX={e0:.1f},{n0:.1f},{e1:.1f},{n1:.1f}"
                f"&WIDTH={res}&HEIGHT={res}&FORMAT=image/png&TRANSPARENT={transparent}"
            )
            print(f"  [WMS fetch] {layer} -> {dest.name}")
            req = urllib.request.Request(url, headers={"User-Agent": "RustToDust-SionBaker/1.0"})
            tmp = dest.with_suffix(".png.part")
            try:
                with urllib.request.urlopen(req, timeout=45) as resp:
                    tmp.write_bytes(resp.read())
                tmp.replace(dest)
            except Exception:
                if res > 2048:
                    fallback = acquire_wms_masks(cache_dir, e0, n0, e1, n1, 2048)
                    return {
                        k: zoom(v, (res / v.shape[0], res / v.shape[1], 1), order=1)
                        for k, v in fallback.items()
                    }
                raise
        out[key] = imagecodecs.png_decode(dest.read_bytes())
    return out


def rasterize_triangles_xz(tris_list: list[np.ndarray], res: int) -> np.ndarray:
    """Rasterize 3D (N, 3, 3) triangles projected to (X, Z) onto a (res, res) boolean mask."""
    mask = np.zeros((res, res), dtype=bool)
    if not tris_list:
        return mask
    tris = np.asarray(tris_list, dtype=np.float64)
    scale = (res - 1) / ARENA_SIZE_M
    px = (tris[:, :, 0] + HALF_EXTENT_M) * scale
    pz = (tris[:, :, 2] + HALF_EXTENT_M) * scale

    for i in range(len(tris)):
        x0, x1, x2 = px[i, 0], px[i, 1], px[i, 2]
        y0, y1, y2 = pz[i, 0], pz[i, 1], pz[i, 2]
        area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0)
        if abs(area) < 0.25:
            continue
        if area < 0.0:
            x1, x2 = x2, x1
            y1, y2 = y2, y1
        ix0 = max(0, int(math.floor(min(x0, x1, x2))))
        ix1 = min(res - 1, int(math.ceil(max(x0, x1, x2))))
        iy0 = max(0, int(math.floor(min(y0, y1, y2))))
        iy1 = min(res - 1, int(math.ceil(max(y0, y1, y2))))
        if ix1 < ix0 or iy1 < iy0:
            continue
        gx = np.arange(ix0, ix1 + 1, dtype=np.float64)[None, :] + 0.5
        gy = np.arange(iy0, iy1 + 1, dtype=np.float64)[:, None] + 0.5
        e0 = (x1 - x0) * (gy - y0) - (y1 - y0) * (gx - x0)
        e1 = (x2 - x1) * (gy - y1) - (y2 - y1) * (gx - x1)
        e2 = (x0 - x2) * (gy - y2) - (y0 - y2) * (gx - x2)
        inside = (e0 >= -0.05) & (e1 >= -0.05) & (e2 >= -0.05)
        mask[iy0 : iy1 + 1, ix0 : ix1 + 1] |= inside
    return mask


def smooth_fbm_2d(res: int, seed: int = 42) -> np.ndarray:
    """Deterministic multi-octave smooth value noise in [0, 1] without high-frequency PNG-bloating grain."""
    rng = np.random.default_rng(seed)
    acc = np.zeros((res, res), dtype=np.float32)
    weights = [(16, 0.45), (48, 0.30), (128, 0.17), (320, 0.08)]
    for grid_n, w in weights:
        coarse = rng.random((grid_n, grid_n), dtype=np.float32)
        up = zoom(coarse, res / grid_n, order=1)[:res, :res]
        if up.shape != (res, res):
            pad = np.zeros((res, res), dtype=np.float32)
            pad[: up.shape[0], : up.shape[1]] = up
            up = pad
        acc += up * w
    acc = (acc - acc.min()) / max(1e-6, float(acc.max() - acc.min()))
    return acc


def build_terrain_surface_texture(
    dem_asl: np.ndarray,
    base_elev: float,
    wms_masks: dict[str, np.ndarray] | None,
    fp_res_tris: list[np.ndarray],
    fp_ind_tris: list[np.ndarray],
    fp_fort_tris: list[np.ndarray],
    tlm_gdb: Path | None = None,
    center_e: float = DEFAULT_CENTER_E,
    center_n: float = DEFAULT_CENTER_N,
) -> tuple[bytes, bytes]:
    """
    Synthesize 4096x4096 RGB surface albedo PNG and 2048x2048 RGBA8 surface class mask PNG
    (R=rock_cliff, G=grass_vineyard, B=urban_paving/asphalt, A=water_channel).
    """
    res = dem_asl.shape[0]
    px_m = ARENA_SIZE_M / (res - 1)  # 0.75m/px @ 4096
    elev_rel = dem_asl - base_elev

    # DEM slope & aspect (row increases South, col increases East)
    dem_smooth = gaussian_filter(dem_asl, sigma=0.75)
    gy, gx = np.gradient(dem_smooth, px_m)
    slope = np.hypot(gx, gy)
    normal_y = 1.0 / np.sqrt(1.0 + slope * slope)

    fbm = smooth_fbm_2d(res, seed=2056)
    fbm2 = smooth_fbm_2d(res, seed=1120)

    # 1. Vibrant Section 6.5 Valais meadow / hillside emerald & terraced vineyards
    hill_t = np.clip((elev_rel - 10.0) / 85.0, 0.0, 1.0)
    valley_col = np.array([0.18, 0.38, 0.11], dtype=np.float32)
    hill_col = np.array([0.14, 0.32, 0.09], dtype=np.float32)
    rgb = valley_col * (1.0 - hill_t[..., None]) + hill_col * hill_t[..., None]
    rgb += (fbm[..., None] - 0.5) * np.array([0.05, 0.07, 0.03], dtype=np.float32)

    # Load swissTLM3D urban, green, vineyard & road layers inside the 3km arena
    parking_mask = np.zeros((res, res), dtype=bool)
    plaza_mask = np.zeros((res, res), dtype=bool)
    civic_yard_mask = np.zeros((res, res), dtype=bool)
    fort_yard_mask = np.zeros((res, res), dtype=bool)
    urban_green_mask = np.zeros((res, res), dtype=bool)
    reben_mask = np.zeros((res, res), dtype=bool)
    siedlung_mask = np.zeros((res, res), dtype=bool)
    tlm_forest_mask = np.zeros((res, res), dtype=bool)
    tlm_road_mask = np.zeros((res, res), dtype=bool)
    tlm_road_sw_mask = np.zeros((res, res), dtype=bool)
    runway_mask = np.zeros((res, res), dtype=bool)

    if tlm_gdb is not None and tlm_gdb.exists():
        import pyogrio.raw
        bbox = (center_e - HALF_EXTENT_M, center_n - HALF_EXTENT_M, center_e + HALF_EXTENT_M, center_n + HALF_EXTENT_M)

        def _poly_bool(geoms, vals, codes: set[int]) -> np.ndarray:
            arr = np.zeros((res, res), dtype=np.float32)
            _rasterize_polygons_into(
                geoms, vals, arr, center_e, center_n, HALF_EXTENT_M, res, px_m,
                {c: 1.0 for c in codes}, mode="max",
            )
            return arr > 0.5

        _, _, vk_g, vk_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_VERKEHRSAREAL", bbox=bbox, columns=["OBJEKTART"])
        parking_mask = _poly_bool(vk_g, vk_f[0], {5, 6, 7, 10})
        plaza_mask = _poly_bool(vk_g, vk_f[0], {8})

        _, _, vkb_g, vkb_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_VERKEHRSBAUTE_PLY", bbox=bbox, columns=["OBJEKTART"])
        runway_mask = _poly_bool(vkb_g, vkb_f[0], {6})
        plaza_mask |= _poly_bool(vkb_g, vkb_f[0], {4})

        _, _, na_g, na_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_NUTZUNGSAREAL", bbox=bbox, columns=["OBJEKTART"])
        civic_yard_mask = _poly_bool(na_g, na_f[0], {0, 4, 5, 9, 10, 14, 19, 21, 23, 25})
        fort_yard_mask = _poly_bool(na_g, na_f[0], {7, 11})
        urban_green_mask = _poly_bool(na_g, na_f[0], {6, 15, 16, 17, 18})
        reben_mask = _poly_bool(na_g, na_f[0], {17})

        _, _, sp_g, sp_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_SPORTBAUTE_PLY", bbox=bbox, columns=["OBJEKTART"])
        sports_turf = _poly_bool(sp_g, sp_f[0], {0})
        urban_green_mask |= sports_turf

        _, _, sn_g, sn_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_SIEDLUNGSNAME", bbox=bbox, columns=["OBJEKTART"])
        siedlung_mask = _poly_bool(sn_g, sn_f[0], {2, 3})

        _, _, bb_g, bb_f = pyogrio.raw.read(str(tlm_gdb), layer="TLM_BODENBEDECKUNG", bbox=bbox, columns=["OBJEKTART"])
        tlm_forest_mask = _poly_bool(bb_g, bb_f[0], {6, 12, 13, 14})
        urban_green_mask |= tlm_forest_mask

        m_st, _, st_g, st_f = pyogrio.raw.read(
            str(tlm_gdb), layer="TLM_STRASSE", bbox=bbox, columns=["OBJEKTART", "KUNSTBAUTE", "BELAGSART"]
        )
        st_idx = {str(name): i for i, name in enumerate(m_st["fields"])}
        _rasterize_road_lines_into(
            st_g, st_f[st_idx["OBJEKTART"]], st_f[st_idx["KUNSTBAUTE"]], st_f[st_idx["BELAGSART"]],
            tlm_road_mask, tlm_road_sw_mask,
            center_e, center_n, HALF_EXTENT_M, res, px_m,
        )

    # Terraced Vineyard Ground Enhancement (TLM_NUTZUNGSAREAL == 17 Reben)
    terrace_wave = 0.5 + 0.5 * np.sin(dem_asl * 1.45 + fbm2 * 1.6)
    vine_loam = np.array([0.12, 0.21, 0.08], dtype=np.float32)
    vine_strip = np.array([0.25, 0.45, 0.12], dtype=np.float32)
    if np.any(reben_mask):
        reben_soft = gaussian_filter(reben_mask.astype(np.float32), sigma=1.2)
        vine_tex = vine_loam * (1.0 - terrace_wave[..., None]) + vine_strip * terrace_wave[..., None]
        vine_tex += (fbm[..., None] - 0.5) * 0.035
        rgb = rgb * (1.0 - reben_soft[..., None] * 0.92) + vine_tex * (reben_soft[..., None] * 0.92)
    else:
        south_facing = np.clip((-gy - 0.05) / 0.35, 0.0, 1.0)
        vine_band = np.clip((elev_rel - 14.0) / 18.0, 0.0, 1.0) * np.clip((260.0 - elev_rel) / 60.0, 0.0, 1.0)
        vine_slope = np.clip((slope - 0.10) / 0.18, 0.0, 1.0) * np.clip((0.68 - slope) / 0.25, 0.0, 1.0)
        vine_w = south_facing * vine_band * vine_slope * (0.30 + 0.60 * terrace_wave)
        vine_tex = vine_loam * (1.0 - terrace_wave[..., None]) + vine_strip * terrace_wave[..., None]
        rgb = rgb * (1.0 - vine_w[..., None] * 0.80) + vine_tex * (vine_w[..., None] * 0.80)

    # Forest floor tint from TLM Wald + WMS Wald (Section 6.5 deep emerald)
    forest_mask = tlm_forest_mask.copy()
    if wms_masks and "forest" in wms_masks:
        forest_mask |= wms_masks["forest"][..., 3] > 60
    if np.any(forest_mask):
        forest_soft = gaussian_filter(forest_mask.astype(np.float32), sigma=2.0)
        forest_col = np.array([0.06, 0.19, 0.06], dtype=np.float32) + (fbm2[..., None] - 0.5) * 0.03
        rgb = rgb * (1.0 - forest_soft[..., None] * 0.84) + forest_col * (forest_soft[..., None] * 0.84)

    # 2. Constructed Sion Urban Ground Plane (yards, plazas, parking, sidewalks & courtyards)
    mask_res = rasterize_triangles_xz(fp_res_tris, res)
    mask_ind = rasterize_triangles_xz(fp_ind_tris, res)
    mask_fort = rasterize_triangles_xz(fp_fort_tris, res)
    all_bldg_mask = mask_res | mask_ind | mask_fort

    # Widened concrete sidewalk aprons (10-14 px inside urban quarters, tighter outside)
    in_urban = siedlung_mask & (~urban_green_mask)
    apron_urban = binary_dilation(mask_res | mask_fort, iterations=11) | binary_dilation(mask_ind, iterations=13)
    apron_rural = binary_dilation(all_bldg_mask, iterations=5)
    apron_mask = ((apron_urban & in_urban) | (apron_rural & (~urban_green_mask))) & (normal_y > 0.85)

    # Enclosed courtyard infill inside non-park urban blocks between streets & buildings
    courtyard_seed = (apron_mask | tlm_road_sw_mask | tlm_road_mask) & in_urban
    courtyard_mask = binary_closing(courtyard_seed, structure=np.ones((21, 21))) & in_urban & (normal_y > 0.86)

    # Paved concrete/stone urban yards (schools, barracks, commercial/civic, plazas, courtyards)
    sidewalk_courtyard_bool = (
        apron_mask | courtyard_mask | tlm_road_sw_mask | plaza_mask | (civic_yard_mask & (~urban_green_mask))
    ) & (normal_y > 0.82)
    sidewalk_soft = gaussian_filter(sidewalk_courtyard_bool.astype(np.float32), sigma=1.1)

    # Concrete sidewalk / light granite plaza ~(138, 135, 130) sRGB; civic yards ~(124, 123, 120)
    sidewalk_col = np.array([0.541, 0.529, 0.510], dtype=np.float32) + (fbm[..., None] - 0.5) * 0.035
    civic_col = np.array([0.486, 0.482, 0.471], dtype=np.float32) + (fbm2[..., None] - 0.5) * 0.03
    yard_t = gaussian_filter((civic_yard_mask & (~apron_mask) & (~plaza_mask)).astype(np.float32), sigma=1.2)
    paver_col = sidewalk_col * (1.0 - yard_t[..., None]) + civic_col * yard_t[..., None]
    rgb = rgb * (1.0 - sidewalk_soft[..., None] * 0.94) + paver_col * (sidewalk_soft[..., None] * 0.94)

    # Stone-paver plazas (TLM_VERKEHRSAREAL == 8, e.g. Planta / Midi) ~(136, 134, 128) sRGB
    if np.any(plaza_mask):
        plaza_soft = gaussian_filter(plaza_mask.astype(np.float32), sigma=0.9)
        plaza_col = np.array([0.533, 0.525, 0.502], dtype=np.float32) + (fbm[..., None] - 0.5) * 0.025
        rgb = rgb * (1.0 - plaza_soft[..., None] * 0.95) + plaza_col * (plaza_soft[..., None] * 0.95)

    # Historic fortress courtyards (Valere / Tourbillon TLM_NUTZUNGSAREAL == 7, 11)
    if np.any(fort_yard_mask):
        fort_y_soft = gaussian_filter((fort_yard_mask & (normal_y > 0.78)).astype(np.float32), sigma=1.2)
        fort_col = np.array([0.44, 0.41, 0.36], dtype=np.float32) + (fbm[..., None] - 0.5) * 0.03
        rgb = rgb * (1.0 - fort_y_soft[..., None] * 0.85) + fort_col * (fort_y_soft[..., None] * 0.85)

    # Paved airport runways & taxiways (TLM_VERKEHRSBAUTE_PLY == 6)
    runway_soft = np.zeros((res, res), dtype=np.float32)
    if np.any(runway_mask):
        runway_soft = gaussian_filter(runway_mask.astype(np.float32), sigma=0.7)
        runway_col = np.array([0.30, 0.31, 0.33], dtype=np.float32) + (fbm2[..., None] - 0.5) * 0.025
        rgb = rgb * (1.0 - runway_soft[..., None] * 0.95) + runway_col * (runway_soft[..., None] * 0.95)

    # Parking bays (TLM_VERKEHRSAREAL 5, 6, 7, 10) ~(84, 86, 90) sRGB + subtle bay line modulation
    parking_soft = np.zeros((res, res), dtype=np.float32)
    if np.any(parking_mask):
        parking_soft = gaussian_filter(parking_mask.astype(np.float32), sigma=0.8)
        coord_m = np.arange(res, dtype=np.float32) * px_m
        bay_x = (np.abs(np.sin(coord_m * (math.pi / 2.5))) > 0.94).astype(np.float32)[None, :]
        bay_z = (np.abs(np.sin(coord_m * (math.pi / 5.0))) > 0.96).astype(np.float32)[:, None]
        bay_lines = np.clip(np.maximum(bay_x, bay_z), 0.0, 1.0) * 0.045
        park_col = np.array([0.329, 0.337, 0.353], dtype=np.float32) + bay_lines[..., None]
        rgb = rgb * (1.0 - parking_soft[..., None] * 0.95) + park_col * (parking_soft[..., None] * 0.95)

    # 3. Railway yard ballast corridor
    rail_ch = np.zeros((res, res), dtype=np.float32)
    if wms_masks and "rail" in wms_masks:
        rail_alpha = wms_masks["rail"][..., 3] > 50
        rail_corridor = binary_dilation(rail_alpha, iterations=4)
        rail_ch = gaussian_filter(rail_corridor.astype(np.float32), sigma=1.2)
        rail_col = np.array([0.31, 0.29, 0.27], dtype=np.float32)
        rgb = rgb * (1.0 - rail_ch[..., None] * 0.85) + rail_col * (rail_ch[..., None] * 0.85)

    # 4. Steep alpine limestone cliff faces (Valere / Tourbillon / escarpments; shielded under forest polygons matching outer shader)
    forest_shield = forest_soft if np.any(forest_mask) else 0.0
    cliff_t = np.clip((0.88 - normal_y) / (0.88 - 0.72), 0.0, 1.0) * (1.0 - forest_shield * 0.85)
    strata = 0.5 + 0.5 * np.sin(dem_asl * 0.85 + fbm * 3.0)
    cliff_col = (
        np.array([0.46, 0.45, 0.43], dtype=np.float32)
        + (strata[..., None] - 0.5) * np.array([0.07, 0.07, 0.06], dtype=np.float32)
        + (fbm2[..., None] - 0.5) * 0.04
    )
    rgb = rgb * (1.0 - cliff_t[..., None]) + cliff_col * cliff_t[..., None]

    # 5. Shared water authority + dressed Valais stone bank walls on VERLAUF==100 canals (La Sionne)
    water_mask, open_stream_bed, open_stream_dist_m = _compute_water_masks(
        dem_asl, base_elev, wms_masks, tlm_gdb, None, center_e, center_n, res
    )
    bank_wall_mask = (~water_mask) & (open_stream_dist_m <= 6.2) & (normal_y < 0.90)
    bank_wall_t = gaussian_filter(bank_wall_mask.astype(np.float32), sigma=0.55) if np.any(bank_wall_mask) else np.zeros((res, res), dtype=np.float32)

    # 6. Crisp RSTR-aligned cool dark charcoal roadways ~(52, 54, 58) sRGB with zero grass bleed
    road_total = np.zeros((res, res), dtype=np.float32)
    if np.any(tlm_road_mask):
        road_total = np.maximum(road_total, gaussian_filter(tlm_road_mask.astype(np.float32), sigma=0.35))
    if wms_masks and "roads" in wms_masks:
        r_rgba = wms_masks["roads"]
        r_alpha = r_rgba[..., 3] > 80
        wms_road_soft = gaussian_filter(r_alpha.astype(np.float32), sigma=0.45)
        road_total = np.maximum(road_total, wms_road_soft)
    road_total = np.clip(road_total, 0.0, 1.0)

    # Zero asphalt/sidewalk/building bleed inside water channels & stone canal walls
    water_ch = np.clip(
        np.maximum(water_mask.astype(np.float32), gaussian_filter(water_mask.astype(np.float32), sigma=0.55)),
        0.0, 1.0,
    ) if np.any(water_mask) else np.zeros((res, res), dtype=np.float32)
    canal_keepout = np.clip(np.maximum(water_ch, bank_wall_t), 0.0, 1.0)
    road_total = road_total * (1.0 - canal_keepout)
    sidewalk_soft = sidewalk_soft * (1.0 - canal_keepout)

    road_charcoal = np.array([0.204, 0.212, 0.227], dtype=np.float32)
    rgb = rgb * (1.0 - road_total[..., None] * 0.96) + road_charcoal * (road_total[..., None] * 0.96)

    if np.any(bank_wall_mask):
        ashlar = 0.5 + 0.5 * np.sin(dem_asl * 3.8 + fbm * 2.4)
        stone_wall_col = (
            np.array([0.43, 0.41, 0.38], dtype=np.float32)
            + (ashlar[..., None] - 0.5) * np.array([0.07, 0.06, 0.05], dtype=np.float32)
            + (fbm2[..., None] - 0.5) * 0.03
        )
        rgb = rgb * (1.0 - bank_wall_t[..., None] * 0.94) + stone_wall_col * (bank_wall_t[..., None] * 0.94)

    if np.any(water_mask):
        bank_mask = binary_dilation(water_mask, iterations=4) & (~water_mask) & (~bank_wall_mask)
        bank_soft = gaussian_filter(bank_mask.astype(np.float32), sigma=1.0) * (1.0 - road_total) * (1.0 - bank_wall_t)
        bank_col = np.array([0.44, 0.42, 0.37], dtype=np.float32)
        rgb = rgb * (1.0 - bank_soft[..., None] * 0.80) + bank_col * (bank_soft[..., None] * 0.80)

        water_col = np.array([0.13, 0.27, 0.34], dtype=np.float32) + (fbm[..., None] - 0.5) * 0.03
        rgb = rgb * (1.0 - water_ch[..., None] * 0.97) + water_col * (water_ch[..., None] * 0.97)

    # Darken slightly under exact building footprints for subtle ambient grounding
    bldg_under = all_bldg_mask & (normal_y > 0.75) & (~water_mask) & (~bank_wall_mask)
    rgb[bldg_under] *= 0.88

    # Build 2048x2048 RGBA8 surface class mask:
    # R = rock_cliff (includes dressed Valais stone canal walls)
    # G = vegetated green (grass / park / forest / vineyard; 0 on urban paving / road / bldg / water / canal walls)
    # B = urban paving vs road asphalt (0 inside water & stone canal walls)
    # A = water_channel (crisp 255 inside open waterways & La Sionne canal)
    bldg_excl = binary_dilation(all_bldg_mask & (normal_y > 0.72), iterations=1).astype(np.float32) * (1.0 - canal_keepout)
    asphalt_road = np.clip(np.maximum(bldg_excl, np.maximum(road_total, np.maximum(parking_soft, np.maximum(runway_soft, rail_ch)))) * (1.0 - canal_keepout), 0.0, 1.0)
    urban_paving = np.clip(np.maximum(sidewalk_soft, fort_y_soft if np.any(fort_yard_mask) else 0.0) * (1.0 - asphalt_road) * (1.0 - canal_keepout), 0.0, 1.0)
    rock_cliff = np.clip(np.maximum(cliff_t, bank_wall_t), 0.0, 1.0)
    step = max(1, res // SURFACE_MASK_RES)
    def _ds(arr: np.ndarray) -> np.ndarray:
        return arr.reshape(SURFACE_MASK_RES, step, SURFACE_MASK_RES, step).mean(axis=(1, 3)) if step > 1 else arr
    rock_ds = _ds(rock_cliff)
    water_ds = _ds(water_ch)
    asph_ds = _ds(asphalt_road)
    pav_ds = _ds(urban_paving)
    bldg_ds = _ds(bldg_excl)
    canal_ds = _ds(canal_keepout)
    is_asph_ds = asph_ds >= 0.45
    is_pav_ds = (pav_ds >= 0.45) & (~is_asph_ds)
    asph_b_ds = np.where(is_asph_ds, np.clip(0.80 + 0.14 * asph_ds, 0.80, 0.94), asph_ds * 0.40)
    pav_b_ds = np.where(is_pav_ds, np.clip(pav_ds * 0.48, 0.34, 0.48), pav_ds * 0.30)
    b_ds = np.clip(np.maximum(asph_b_ds, pav_b_ds) * (1.0 - np.clip(canal_ds * 1.4, 0.0, 1.0)), 0.0, 1.0)
    g_ds = np.clip((1.0 - rock_ds) * (1.0 - water_ds) * (1.0 - np.maximum(asph_ds, pav_ds)) * (1.0 - bldg_ds) * (1.0 - canal_ds), 0.0, 1.0)
    g_ds[is_asph_ds | is_pav_ds] = 0.0
    mask_ds = np.stack([rock_ds, g_ds, b_ds, water_ds], axis=-1)
    mask_u8 = np.clip(np.round(mask_ds * 255.0), 0, 255).astype(np.uint8)
    mask_png_bytes = imagecodecs.png_encode(mask_u8, level=9)
    if len(mask_png_bytes) > 2_500_000:
        mask_u8 = (mask_u8 & 0xFC)
        mask_png_bytes = imagecodecs.png_encode(mask_u8, level=9)

    rgb_u8 = np.clip(np.round(rgb * 255.0), 0, 255).astype(np.uint8)
    png_bytes = imagecodecs.png_encode(rgb_u8, level=9)
    if len(png_bytes) >= MAX_SURFACE_PNG_BYTES:
        # Mild bit-depth quantization (7-bit per channel) preserves smooth gradients while halving PNG size
        rgb_u8 = (rgb_u8 & 0xFE)
        png_bytes = imagecodecs.png_encode(rgb_u8, level=9)
    if len(png_bytes) >= MAX_SURFACE_PNG_BYTES:
        rgb_u8 = (rgb_u8 & 0xFC)
        png_bytes = imagecodecs.png_encode(rgb_u8, level=9)
    return png_bytes, mask_png_bytes


def sample_heightmap(hm: np.ndarray, x: np.ndarray | float, z: np.ndarray | float) -> np.ndarray | float:
    fx = np.clip((np.asarray(x) + HALF_EXTENT_M) / CELL_SIZE_M, 0.0, GRID_RES - 1.00001)
    fz = np.clip((np.asarray(z) + HALF_EXTENT_M) / CELL_SIZE_M, 0.0, GRID_RES - 1.00001)
    ix = np.floor(fx).astype(np.int32)
    iz = np.floor(fz).astype(np.int32)
    tx = fx - ix
    tz = fz - iz
    h00 = hm[iz, ix]
    h10 = hm[iz, ix + 1]
    h01 = hm[iz + 1, ix]
    h11 = hm[iz + 1, ix + 1]
    return (h00 * (1.0 - tx) + h10 * tx) * (1.0 - tz) + (h01 * (1.0 - tx) + h11 * tx) * tz


# ---------------------------------------------------------------------------
# Coordinate conversion & geometry utilities
# ---------------------------------------------------------------------------
def enz_to_rtd(pts: np.ndarray, center_e: float, center_n: float, base_elev: float) -> np.ndarray:
    """EPSG:2056 (E, N, Z) -> RustToDust right-handed glTF (X=E-cE, Y=Z-base, Z=-(N-cN)). det=+1."""
    out = np.empty_like(pts, dtype=np.float64)
    out[:, 0] = pts[:, 0] - center_e
    out[:, 1] = pts[:, 2] - base_elev
    out[:, 2] = -(pts[:, 1] - center_n)
    return out


def newell_normal(pts: np.ndarray) -> np.ndarray:
    p0 = pts
    p1 = np.roll(pts, -1, axis=0)
    n = np.array(
        [
            np.sum((p0[:, 1] - p1[:, 1]) * (p0[:, 2] + p1[:, 2])),
            np.sum((p0[:, 2] - p1[:, 2]) * (p0[:, 0] + p1[:, 0])),
            np.sum((p0[:, 0] - p1[:, 0]) * (p0[:, 1] + p1[:, 1])),
        ],
        dtype=np.float64,
    )
    length = float(np.linalg.norm(n))
    return n / length if length > 1e-12 else np.array([0.0, 1.0, 0.0], dtype=np.float64)


def triangulate_polygon_3d(pts: np.ndarray) -> np.ndarray:
    """Triangulate a 3D simple polygon (N, 3) into (M, 3, 3) triangles preserving winding."""
    n_pts = len(pts)
    if n_pts == 3:
        return pts[None, :, :]
    if n_pts == 4:
        # Check convexity via normal consistency, split along shorter diagonal
        d02 = np.sum((pts[2] - pts[0]) ** 2)
        d13 = np.sum((pts[3] - pts[1]) ** 2)
        if d02 <= d13:
            return np.stack([pts[[0, 1, 2]], pts[[0, 2, 3]]], axis=0)
        return np.stack([pts[[1, 2, 3]], pts[[1, 3, 0]]], axis=0)

    # Project onto dominant plane for ear-clipping
    normal = newell_normal(pts)
    ref = np.array([1.0, 0.0, 0.0]) if abs(normal[0]) < 0.8 else np.array([0.0, 1.0, 0.0])
    u = np.cross(normal, ref)
    u /= np.linalg.norm(u)
    v = np.cross(normal, u)
    pts2 = np.column_stack([pts @ u, pts @ v])

    # Ensure CCW in 2D for ear-clipping test, track if flipped
    area2 = 0.0
    for i in range(n_pts):
        j = (i + 1) % n_pts
        area2 += pts2[i, 0] * pts2[j, 1] - pts2[j, 0] * pts2[i, 1]
    order = list(range(n_pts))
    if area2 < 0:
        order.reverse()

    tris_idx: list[tuple[int, int, int]] = []
    idx = list(order)
    guard = 0
    while len(idx) > 3 and guard < n_pts * n_pts:
        guard += 1
        ear_found = False
        m = len(idx)
        for k in range(m):
            ia, ib, ic = idx[(k - 1) % m], idx[k], idx[(k + 1) % m]
            a, b, c = pts2[ia], pts2[ib], pts2[ic]
            cross = (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0])
            if cross <= 1e-10:
                continue
            # Check if any other point lies inside triangle (a, b, c)
            inside = False
            for o in idx:
                if o in (ia, ib, ic):
                    continue
                p = pts2[o]
                c1 = (b[0] - a[0]) * (p[1] - a[1]) - (b[1] - a[1]) * (p[0] - a[0])
                c2 = (c[0] - b[0]) * (p[1] - b[1]) - (c[1] - b[1]) * (p[0] - b[0])
                c3 = (a[0] - c[0]) * (p[1] - c[1]) - (a[1] - c[1]) * (p[0] - c[0])
                if c1 >= -1e-9 and c2 >= -1e-9 and c3 >= -1e-9:
                    inside = True
                    break
            if not inside:
                tris_idx.append((ia, ib, ic) if area2 >= 0 else (ia, ic, ib))
                del idx[k]
                ear_found = True
                break
        if not ear_found:
            break
    if len(idx) == 3:
        ia, ib, ic = idx
        tris_idx.append((ia, ib, ic) if area2 >= 0 else (ia, ic, ib))
    if not tris_idx:
        # Fallback fan
        tris_idx = [(0, k, k + 1) for k in range(1, n_pts - 1)]
    return pts[np.array(tris_idx, dtype=np.int32)]


def rays_inside_solid(
    points: np.ndarray, normals: np.ndarray, solid_tris: np.ndarray, eps: float = 0.03
) -> np.ndarray:
    """
    For each query (point + eps*normal), test 3 rays against closed solid_tris (K,3,3) via Moller-Trumbore.
    Returns boolean mask: True if point+eps*normal is INSIDE solid (meaning normal points INWARD and must flip).
    """
    if len(solid_tris) < 4 or len(points) == 0:
        return np.zeros(len(points), dtype=bool)
    v0 = solid_tris[:, 0, :]  # (K, 3)
    e1 = solid_tris[:, 1, :] - v0
    e2 = solid_tris[:, 2, :] - v0
    origins = points + normals * eps  # (M, 3)

    ray_dirs = np.array(
        [
            [0.37139068, 0.21899573, 0.90226797],
            [-0.81239412, 0.41502134, 0.40984511],
            [0.29510421, -0.88142173, 0.36901342],
        ],
        dtype=np.float64,
    )

    votes = np.zeros(len(points), dtype=np.int32)
    # Process in chunks to keep peak memory tiny even for Basilique de Valere
    chunk = 256
    for d in ray_dirs:
        pvec = np.cross(d[None, :], e2)  # (K, 3)
        det = np.sum(e1 * pvec, axis=1)  # (K,)
        valid = np.abs(det) > 1e-10
        inv_det = np.zeros_like(det)
        inv_det[valid] = 1.0 / det[valid]
        q_e1 = e1[valid]
        q_e2 = e2[valid]
        q_v0 = v0[valid]
        q_pvec = pvec[valid]
        q_inv = inv_det[valid]
        if len(q_v0) == 0:
            continue
        for s in range(0, len(origins), chunk):
            orig = origins[s : s + chunk]  # (C, 3)
            tvec = orig[:, None, :] - q_v0[None, :, :]  # (C, K', 3)
            u = np.sum(tvec * q_pvec[None, :, :], axis=2) * q_inv[None, :]
            m = (u >= 0.0) & (u <= 1.0)
            qvec = np.cross(tvec, q_e1[None, :, :])
            v = np.sum(d[None, None, :] * qvec, axis=2) * q_inv[None, :]
            m &= (v >= 0.0) & (u + v <= 1.0)
            t = np.sum(q_e2[None, :, :] * qvec, axis=2) * q_inv[None, :]
            m &= t > 1e-5
            hits = m.sum(axis=1)
            votes[s : s + chunk] += (hits % 2).astype(np.int32)
    return votes >= 2


# ---------------------------------------------------------------------------
# Building extraction, classification, orientation & skirt generation
# ---------------------------------------------------------------------------
def classify_building(
    objektart: str, name: str, pts_enz: np.ndarray, roof_faces_rtd: list[np.ndarray]
) -> str:
    nl = name.lower()
    if objektart in ("Sakrales Gebaeude", "Kapelle", "Sakraler Turm", "Mauer gross"):
        return "fortress"
    if any(k in nl for k in ("valère", "valere", "tourbillon", "basilique", "château", "chateau", "cathédral")):
        return "fortress"
    # Fortress hilltop zone (Valere & Tourbillon ridges)
    ce = float(pts_enz[:, 0].mean())
    cn = float(pts_enz[:, 1].mean())
    min_z = float(pts_enz[:, 2].min())
    if 2594180.0 <= ce <= 2594650.0 and 1120180.0 <= cn <= 1120660.0 and min_z > 545.0:
        return "fortress"

    if objektart in ("Hochhaus", "Offenes Gebaeude", "Flugdach", "Unterirdisches Gebaeude", "Im Bau", "Lagertank", "Treibhaus"):
        return "industrial"

    # Large flat-roofed industrial/commercial blocks in the valley flats
    dx = float(pts_enz[:, 0].max() - pts_enz[:, 0].min())
    dn = float(pts_enz[:, 1].max() - pts_enz[:, 1].min())
    area_box = dx * dn
    if area_box > 750.0 and min_z < 508.0 and roof_faces_rtd:
        # Weighted average roof slope
        flat_area = 0.0
        total_area = 0.0
        for rf in roof_faces_rtd:
            n = newell_normal(rf)
            a = 0.5 * float(np.linalg.norm(np.cross(rf[1] - rf[0], rf[-1] - rf[0])))
            total_area += a
            if abs(n[1]) > 0.985:  # < ~10 deg
                flat_area += a
        if total_area > 1.0 and (flat_area / total_area) > 0.75:
            return "industrial"

    return "residential"


def orient_faces_outward(
    faces_rtd: list[np.ndarray],
    solid_tris_rtd: np.ndarray | None,
    layer_kind: str,
    bldg_center_rtd: np.ndarray,
) -> list[np.ndarray]:
    if not faces_rtd:
        return []
    centers = np.array([f.mean(axis=0) for f in faces_rtd], dtype=np.float64)
    normals = np.array([newell_normal(f) for f in faces_rtd], dtype=np.float64)

    if layer_kind == "Roof":
        # Roof shells are open surfaces: non-vertical roof slopes must face UP (+Y).
        flip = normals[:, 1] < -0.05
        # Near-vertical dormer cheeks/fascia: face away from building horizontal center
        vert = np.abs(normals[:, 1]) <= 0.05
        if np.any(vert):
            d_xz = centers[vert][:, [0, 2]] - bldg_center_rtd[[0, 2]]
            dot = np.sum(d_xz * normals[vert][:, [0, 2]], axis=1)
            flip[vert] = dot < 0
    elif layer_kind == "Floor":
        # Floor caps face DOWN (-Y) unless steep step risers
        flip = normals[:, 1] > 0.05
        vert = np.abs(normals[:, 1]) <= 0.05
        if np.any(vert) and solid_tris_rtd is not None and len(solid_tris_rtd) >= 4:
            flip[vert] = rays_inside_solid(centers[vert], normals[vert], solid_tris_rtd, eps=0.025)
    else:
        # Wall faces: exact 3D solid parity against Building_solid when closed, else centroid fallback
        if solid_tris_rtd is not None and len(solid_tris_rtd) >= 8:
            flip = rays_inside_solid(centers, normals, solid_tris_rtd, eps=0.025)
        else:
            d_xz = centers[:, [0, 2]] - bldg_center_rtd[[0, 2]]
            flip = np.sum(d_xz * normals[:, [0, 2]], axis=1) < 0

    oriented = []
    for i, f in enumerate(faces_rtd):
        oriented.append(f[::-1].copy() if flip[i] else f)
    return oriented


def build_foundation_skirt_tris(
    wall_tris: np.ndarray,
    floor_faces: list[np.ndarray],
    hm: np.ndarray,
    min_y: float,
    simplify_tol: float = 0.0,
) -> np.ndarray:
    """
    Build -4.0m downward perimeter skirt quads from the building's base footprint / bottom wall edges
    so no building floats on steep terrain slopes.
    """
    if len(wall_tris) == 0:
        return np.zeros((0, 3, 3), dtype=np.float64)

    # Sample terrain height across the building's XZ extent (corners + center)
    pts_all = wall_tris.reshape(-1, 3)
    x0, z0 = float(pts_all[:, 0].min()), float(pts_all[:, 2].min())
    x1, z1 = float(pts_all[:, 0].max()), float(pts_all[:, 2].max())
    gx = np.linspace(x0, x1, 5)
    gz = np.linspace(z0, z1, 5)
    mx, mz = np.meshgrid(gx, gz)
    terrain_vals = sample_heightmap(hm, mx, mz)
    terrain_min_y = float(np.min(terrain_vals))
    # If building base already sits >= 0.45m below the lowest terrain sample across its footprint,
    # no downward skirt is needed.
    if min_y <= terrain_min_y - 0.45:
        return np.zeros((0, 3, 3), dtype=np.float64)
    skirt_bottom_y = min(min_y, terrain_min_y) - SKIRT_DEPTH_M

    skirt_tris: list[np.ndarray] = []

    # Primary method: extrude outer boundary of Floor polygons (projected to XZ, matching floor edge Y)
    if floor_faces:
        polys_2d = []
        floor_verts = []
        for ff in floor_faces:
            floor_verts.append(ff)
            p2 = Polygon(ff[:, [0, 2]])
            if not p2.is_valid:
                p2 = p2.buffer(0)
            if not p2.is_empty and p2.area > 0.05:
                polys_2d.append(p2)
        if polys_2d:
            fv = np.vstack(floor_verts)
            merged = unary_union(polys_2d)
            geoms = list(merged.geoms) if hasattr(merged, "geoms") else [merged]
            for poly in geoms:
                if not isinstance(poly, Polygon) or poly.is_empty:
                    continue
                if simplify_tol > 0.0:
                    poly = poly.simplify(simplify_tol, preserve_topology=True)
                    if not isinstance(poly, Polygon) or poly.is_empty:
                        continue
                # Ensure exterior ring is CCW in (X, Z) -> in right-handed (X, Y, Z),
                # wait: for vertical wall from p0->p1 down to bottom, if cross(p1-p0, down) points OUTWARD:
                # let tangent t = (dx, 0, dz), down = (0, -1, 0).
                # t x down = (dz, 0, -dx). In (X, Z), (dz, -dx) is right-hand normal to (dx, dz)!
                # A CCW polygon in (X, Z) has interior on LEFT and exterior on RIGHT (+dz, -dx)!
                ring = shapely.geometry.polygon.orient(poly, sign=1.0).exterior.coords
                coords = list(ring)
                for k in range(len(coords) - 1):
                    ax, az = coords[k]
                    bx, bz = coords[k + 1]
                    if (ax - bx) ** 2 + (az - bz) ** 2 < 1e-4:
                        continue
                    # Nearest floor vertex Y so stepped hillside floors anchor seamlessly
                    da = (fv[:, 0] - ax) ** 2 + (fv[:, 2] - az) ** 2
                    db = (fv[:, 0] - bx) ** 2 + (fv[:, 2] - bz) ** 2
                    ya = float(fv[int(np.argmin(da)), 1]) + 0.05
                    yb = float(fv[int(np.argmin(db)), 1]) + 0.05
                    p0 = np.array([ax, ya, az])
                    p1 = np.array([bx, yb, bz])
                    p0b = np.array([ax, skirt_bottom_y, az])
                    p1b = np.array([bx, skirt_bottom_y, bz])
                    # Outward normal: cross(p1-p0, p0b-p0) = (dx, dy, dz) x (0, -H, 0) = (dz*H, 0, -dx*H)
                    skirt_tris.append(np.stack([p0, p1, p1b], axis=0))
                    skirt_tris.append(np.stack([p0, p1b, p0b], axis=0))

    # Fallback for Floor-less structures (e.g. Mauer gross retaining walls):
    # extrude lowest boundary edges of wall_tris straight down
    if not skirt_tris:
        # Quantize vertices to 2mm to match directed edges
        def qkey(v: np.ndarray) -> tuple[int, int, int]:
            return (int(round(v[0] * 500)), int(round(v[1] * 500)), int(round(v[2] * 500)))

        directed: dict[tuple[tuple[int, int, int], tuple[int, int, int]], tuple[np.ndarray, np.ndarray]] = {}
        for tri in wall_tris:
            for e in ((0, 1), (1, 2), (2, 0)):
                va, vb = tri[e[0]], tri[e[1]]
                ka, kb = qkey(va), qkey(vb)
                if (kb, ka) in directed:
                    del directed[(kb, ka)]
                else:
                    directed[(ka, kb)] = (va, vb)
        y_thresh = min_y + 1.5
        for va, vb in directed.values():
            if va[1] <= y_thresh and vb[1] <= y_thresh and ((va[0] - vb[0]) ** 2 + (va[2] - vb[2]) ** 2) > 0.04:
                # Wall triangle has (va -> vb) on its boundary; in an outward-wound wall, bottom edge runs
                # left-to-right when viewed from outside -> (va -> vb) x down points INWARD, so reverse!
                p0, p1 = vb, va
                p0b = np.array([p0[0], skirt_bottom_y, p0[2]])
                p1b = np.array([p1[0], skirt_bottom_y, p1[2]])
                skirt_tris.append(np.stack([p0, p1, p1b], axis=0))
                skirt_tris.append(np.stack([p0, p1b, p0b], axis=0))

    return np.array(skirt_tris, dtype=np.float64) if skirt_tris else np.zeros((0, 3, 3), dtype=np.float64)


# ---------------------------------------------------------------------------
# Procedural LOD1 generator (from semantic LOD2 Wall & Roof faces)
# ---------------------------------------------------------------------------
def append_box_face_outward(
    out_tris: list[np.ndarray],
    origin: np.ndarray,
    u_axis: np.ndarray,
    v_axis: np.ndarray,
    n_axis: np.ndarray,
    u0: float,
    u1: float,
    v0: float,
    v1: float,
    d0: float,
    d1: float,
    include_back: bool = False,
) -> None:
    """Append an axis-aligned prism in local (u, v, n) frame with outward CCW triangles."""
    def pt(u: float, v: float, d: float) -> np.ndarray:
        return origin + u * u_axis + v * v_axis + d * n_axis

    p000, p100, p110, p010 = pt(u0, v0, d0), pt(u1, v0, d0), pt(u1, v1, d0), pt(u0, v1, d0)
    p001, p101, p111, p011 = pt(u0, v0, d1), pt(u1, v0, d1), pt(u1, v1, d1), pt(u0, v1, d1)
    # Front (+n)
    out_tris.append(np.stack([p001, p101, p111], axis=0))
    out_tris.append(np.stack([p001, p111, p011], axis=0))
    if include_back:
        out_tris.append(np.stack([p000, p110, p100], axis=0))
        out_tris.append(np.stack([p000, p010, p110], axis=0))
    # Left (-u), Right (+u), Bottom (-v), Top (+v)
    out_tris.append(np.stack([p000, p001, p011], axis=0))
    out_tris.append(np.stack([p000, p011, p010], axis=0))
    out_tris.append(np.stack([p101, p100, p110], axis=0))
    out_tris.append(np.stack([p101, p110, p111], axis=0))
    out_tris.append(np.stack([p000, p100, p101], axis=0))
    out_tris.append(np.stack([p000, p101, p001], axis=0))
    out_tris.append(np.stack([p011, p111, p110], axis=0))
    out_tris.append(np.stack([p011, p110, p010], axis=0))


def append_lean_ledge(
    out_tris: list[np.ndarray],
    origin: np.ndarray,
    u_axis: np.ndarray,
    v_axis: np.ndarray,
    n_axis: np.ndarray,
    u0: float,
    u1: float,
    v0: float,
    v1: float,
    depth: float,
    top_bevel: bool = True,
) -> None:
    """Append a lean 4-tri architectural ledge (front face + top or bottom bevel)."""
    def pt(u: float, v: float, d: float) -> np.ndarray:
        return origin + u * u_axis + v * v_axis + d * n_axis

    f00, f10, f11, f01 = pt(u0, v0, depth), pt(u1, v0, depth), pt(u1, v1, depth), pt(u0, v1, depth)
    out_tris.append(np.stack([f00, f10, f11], axis=0))
    out_tris.append(np.stack([f00, f11, f01], axis=0))
    if top_bevel:
        b01, b11 = pt(u0, v1, 0.0), pt(u1, v1, 0.0)
        out_tris.append(np.stack([f01, f11, b11], axis=0))
        out_tris.append(np.stack([f01, b11, b01], axis=0))
    else:
        b00, b10 = pt(u0, v0, 0.0), pt(u1, v0, 0.0)
        out_tris.append(np.stack([b00, b10, f10], axis=0))
        out_tris.append(np.stack([b00, f10, f00], axis=0))


def append_quad_outward(
    out_tris: list[np.ndarray],
    origin: np.ndarray,
    u_axis: np.ndarray,
    v_axis: np.ndarray,
    n_axis: np.ndarray,
    u0: float,
    u1: float,
    v0: float,
    v1: float,
    d: float,
) -> None:
    p00 = origin + u0 * u_axis + v0 * v_axis + d * n_axis
    p10 = origin + u1 * u_axis + v0 * v_axis + d * n_axis
    p11 = origin + u1 * u_axis + v1 * v_axis + d * n_axis
    p01 = origin + u0 * u_axis + v1 * v_axis + d * n_axis
    out_tris.append(np.stack([p00, p10, p11], axis=0))
    out_tris.append(np.stack([p00, p11, p01], axis=0))


def merge_coplanar_faces(
    faces: list[np.ndarray], n_quant: float = 40.0, d_quant: float = 5.0, min_area: float = 0.2
) -> list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, Polygon]]:
    """
    Merge coplanar connected faces into clean planar 2D shapely polygons with local (origin, u_axis, v_axis, n_axis).
    Returns list of (origin, u_axis, v_axis, n_axis, poly_2d).
    """
    if not faces:
        return []
    # Quantize plane key: normal rounded + plane offset d
    groups: dict[tuple[int, int, int, int], list[tuple[np.ndarray, np.ndarray]]] = defaultdict(list)
    for f in faces:
        n = newell_normal(f)
        d = float(np.dot(n, f[0]))
        key = (
            int(round(n[0] * n_quant)),
            int(round(n[1] * n_quant)),
            int(round(n[2] * n_quant)),
            int(round(d * d_quant)),
        )
        groups[key].append((f, n))

    merged_planes = []
    up = np.array([0.0, 1.0, 0.0], dtype=np.float64)
    for items in groups.values():
        n_avg = np.mean([it[1] for it in items], axis=0)
        ln = float(np.linalg.norm(n_avg))
        if ln < 1e-8:
            continue
        n_axis = n_avg / ln
        origin = items[0][0][0]
        if abs(n_axis[1]) < 0.9:
            u_axis = np.cross(up, n_axis)
            u_axis /= np.linalg.norm(u_axis)
            v_axis = np.cross(n_axis, u_axis)
        else:
            u_axis = np.cross(np.array([0.0, 0.0, -1.0]), n_axis)
            u_axis /= np.linalg.norm(u_axis)
            v_axis = np.cross(n_axis, u_axis)

        polys = []
        for f, _ in items:
            rel = f - origin
            pts2 = np.column_stack([rel @ u_axis, rel @ v_axis])
            p = Polygon(pts2)
            if not p.is_valid:
                p = p.buffer(0)
            if not p.is_empty and p.area > 0.02:
                polys.append(p)
        if not polys:
            continue
        u = unary_union(polys)
        geoms = list(u.geoms) if hasattr(u, "geoms") else [u]
        for g in geoms:
            if isinstance(g, Polygon) and g.area > min_area:
                merged_planes.append((origin, u_axis, v_axis, n_axis, g))
    return merged_planes


def triangulate_planar_polygon(
    origin: np.ndarray,
    u_axis: np.ndarray,
    v_axis: np.ndarray,
    poly: Polygon,
    simplify_tol: float = 0.08,
) -> list[np.ndarray]:
    """Triangulate a 2D shapely Polygon (with holes) in (u, v) and lift to 3D with +n_axis winding."""
    use_tol = simplify_tol if (simplify_tol > 0.0 and poly.area >= 1.0 and len(poly.exterior.coords) > 4) else 0.0
    p = poly.simplify(use_tol, preserve_topology=True) if use_tol > 0.0 else poly
    if p.is_empty or p.area < 0.05:
        p = poly
    geoms = list(p.geoms) if hasattr(p, "geoms") else [p]
    tris_3d: list[np.ndarray] = []
    for g in geoms:
        if not isinstance(g, Polygon) or g.is_empty or g.area < 0.02:
            continue
        cdt = shapely.constrained_delaunay_triangles(g)
        for tri_poly in cdt.geoms:
            coords = list(tri_poly.exterior.coords)
            if len(coords) < 4:
                continue
            a, b, c = coords[0], coords[1], coords[2]
            if (b[0] - a[0]) * (c[1] - a[1]) - (b[1] - a[1]) * (c[0] - a[0]) < 0.0:
                b, c = c, b
            p0 = origin + a[0] * u_axis + a[1] * v_axis
            p1 = origin + b[0] * u_axis + b[1] * v_axis
            p2 = origin + c[0] * u_axis + c[1] * v_axis
            tris_3d.append(np.stack([p0, p1, p2], axis=0))
    return tris_3d


def prepare_lod1_building(
    bldg_uuid: str,
    arch_style: str,
    objektart: str,
    in_core: bool,
    wall_faces: list[np.ndarray],
    roof_faces: list[np.ndarray],
    wall_tris_raw: np.ndarray,
    roof_tris_raw: np.ndarray,
    skirt_tris_simp: np.ndarray,
) -> tuple:
    """Precompute simplified coplanar planes, clean LOD2/COL & LOD1 shells, and roof trim once per building."""
    if arch_style == "fortress":
        wall_planes = merge_coplanar_faces(wall_faces, n_quant=40.0, d_quant=5.0, min_area=0.2)
        roof_planes = merge_coplanar_faces(roof_faces, n_quant=40.0, d_quant=5.0, min_area=0.2)
        l1_wtol, l1_rtol = 0.08, 0.06
        l2_wtol, l2_rtol, l2_min = 0.08, 0.06, 0.2
    else:
        wall_planes = merge_coplanar_faces(wall_faces, n_quant=14.0, d_quant=2.0, min_area=0.8)
        roof_planes = merge_coplanar_faces(roof_faces, n_quant=20.0, d_quant=3.0, min_area=0.6)
        l1_wtol, l1_rtol = 0.38, 0.28
        l2_wtol, l2_rtol, l2_min = 0.78, 0.58, 1.6

    lod1_wall_tris: list[np.ndarray] = []
    lod2_wall_tris: list[np.ndarray] = []
    if wall_planes:
        for origin, u_axis, v_axis, _, poly in wall_planes:
            lod1_wall_tris.extend(triangulate_planar_polygon(origin, u_axis, v_axis, poly, simplify_tol=l1_wtol))
            if poly.area >= l2_min:
                lod2_wall_tris.extend(triangulate_planar_polygon(origin, u_axis, v_axis, poly, simplify_tol=l2_wtol))
    if not lod1_wall_tris and len(wall_tris_raw) > 0:
        lod1_wall_tris = list(wall_tris_raw)
    if not lod2_wall_tris:
        lod2_wall_tris = lod1_wall_tris

    lod1_roof_tris: list[np.ndarray] = []
    lod2_roof_tris: list[np.ndarray] = []
    if roof_planes:
        for origin, u_axis, v_axis, _, poly in roof_planes:
            lod1_roof_tris.extend(triangulate_planar_polygon(origin, u_axis, v_axis, poly, simplify_tol=l1_rtol))
            if poly.area >= l2_min:
                lod2_roof_tris.extend(triangulate_planar_polygon(origin, u_axis, v_axis, poly, simplify_tol=l2_rtol))
    if not lod1_roof_tris and len(roof_tris_raw) > 0:
        lod1_roof_tris = list(roof_tris_raw)
    if not lod2_roof_tris:
        lod2_roof_tris = lod1_roof_tris

    # Precompute roof eaves overhang (~0.35m), ridge caps, and chimneys once
    roof_mat = {"fortress": "roof_fortress", "industrial": "roof_industrial", "residential": "roof_terracotta"}[arch_style]
    roof_detail_mats: dict[str, list[np.ndarray]] = defaultdict(list)
    if roof_planes:
        all_roof_xz = []
        for origin, u_axis, v_axis, n_axis, poly in roof_planes:
            pts2 = np.array(poly.exterior.coords)
            pts3 = origin + pts2[:, 0:1] * u_axis + pts2[:, 1:2] * v_axis
            pxz = Polygon(pts3[:, [0, 2]])
            if not pxz.is_valid:
                pxz = pxz.buffer(0)
            if not pxz.is_empty:
                all_roof_xz.append(pxz)
        roof_union_xz = unary_union(all_roof_xz) if all_roof_xz else None
        ext_boundary = roof_union_xz.boundary if roof_union_xz is not None else None

        ridge_edges: list[tuple[np.ndarray, np.ndarray]] = []
        pitched_planes: list[tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray, Polygon]] = []
        min_roof_area = 12.0 if arch_style == "fortress" else (24.0 if in_core else 42.0)

        for origin, u_axis, v_axis, n_axis, poly in roof_planes:
            slope_cos = float(abs(n_axis[1]))
            if 0.15 < slope_cos < 0.993 and ext_boundary is not None and poly.area > min_roof_area:
                pitched_planes.append((origin, u_axis, v_axis, n_axis, poly))
                simp = shapely.geometry.polygon.orient(poly, sign=1.0).simplify(0.45, preserve_topology=True)
                if isinstance(simp, Polygon) and not simp.is_empty:
                    c2 = np.array(simp.exterior.coords)
                    c3 = origin + c2[:, 0:1] * u_axis + c2[:, 1:2] * v_axis
                    for k in range(len(c2) - 1):
                        p0_3, p1_3 = c3[k], c3[k + 1]
                        elen = float(np.linalg.norm(p1_3 - p0_3))
                        if elen < 2.4:
                            continue
                        mid_xz = shapely.geometry.Point(0.5 * (p0_3[0] + p1_3[0]), 0.5 * (p0_3[2] + p1_3[2]))
                        if ext_boundary.distance(mid_xz) < 0.30:
                            du, dv = c2[k + 1, 0] - c2[k, 0], c2[k + 1, 1] - c2[k, 1]
                            out2 = np.array([dv, -du], dtype=np.float64)
                            ln2 = float(np.linalg.norm(out2))
                            if ln2 < 1e-6:
                                continue
                            out2 /= ln2
                            out3 = out2[0] * u_axis + out2[1] * v_axis
                            if out3[1] <= 0.15:
                                e0 = p0_3 + out3 * 0.35
                                e1 = p1_3 + out3 * 0.35
                                roof_detail_mats[roof_mat].append(np.stack([p0_3, e0, e1], axis=0))
                                roof_detail_mats[roof_mat].append(np.stack([p0_3, e1, p1_3], axis=0))
                        elif 0.5 * (p0_3[1] + p1_3[1]) > float(c3[:, 1].mean()) + 0.4 and elen > 3.2:
                            ridge_edges.append((p0_3, p1_3))

        seen_ridges: list[tuple[np.ndarray, np.ndarray]] = []
        for a, b in ridge_edges:
            mid = 0.5 * (a + b)
            if any(np.linalg.norm(mid - 0.5 * (sa + sb)) < 0.8 for sa, sb in seen_ridges):
                continue
            seen_ridges.append((a, b))
            d_ab = b - a
            rlen = float(np.linalg.norm(d_ab))
            ru = d_ab / rlen
            rn = np.cross(np.array([0.0, 1.0, 0.0]), ru)
            ln = float(np.linalg.norm(rn))
            if ln < 1e-4:
                continue
            rn /= ln
            peak = np.array([0.0, 0.15, 0.0])
            a_l, a_r = a - rn * 0.15, a + rn * 0.15
            b_l, b_r = b - rn * 0.15, b + rn * 0.15
            a_p, b_p = a + peak, b + peak
            roof_detail_mats[roof_mat].append(np.stack([a_l, b_l, b_p], axis=0))
            roof_detail_mats[roof_mat].append(np.stack([a_l, b_p, a_p], axis=0))
            roof_detail_mats[roof_mat].append(np.stack([a_r, a_p, b_p], axis=0))
            roof_detail_mats[roof_mat].append(np.stack([a_r, b_p, b_r], axis=0))

        if arch_style == "residential" and pitched_planes:
            h_byte = hashlib.blake2b(bldg_uuid.encode("utf-8"), digest_size=1).digest()[0]
            if h_byte % 4 == 0:
                origin, u_axis, v_axis, n_axis, poly = max(pitched_planes, key=lambda it: it[4].area)
                if poly.area > 55.0:
                    rp = poly.representative_point()
                    c3 = origin + rp.x * u_axis + rp.y * v_axis
                    cy = float(c3[1])
                    up_v = np.array([0.0, 1.0, 0.0])
                    cu = np.array([1.0, 0.0, 0.0])
                    cz = np.array([0.0, 0.0, 1.0])
                    append_box_face_outward(
                        roof_detail_mats["stone_trim"], np.array([c3[0], cy - 0.4, c3[2]]),
                        cu, up_v, cz, -0.32, 0.32, 0.0, 1.45, -0.32, 0.32, include_back=False,
                    )
                    append_box_face_outward(
                        roof_detail_mats["stone_trim"], np.array([c3[0], cy + 1.05, c3[2]]),
                        cu, up_v, cz, -0.40, 0.40, 0.0, 0.14, -0.40, 0.40, include_back=False,
                    )

    return (
        bldg_uuid,
        arch_style,
        objektart,
        in_core,
        wall_planes,
        lod1_wall_tris,
        lod1_roof_tris,
        lod2_wall_tris,
        lod2_roof_tris,
        list(skirt_tris_simp) if len(skirt_tris_simp) > 0 else [],
        dict(roof_detail_mats),
    )


def generate_lod1_building(
    prepared: tuple,
    bay_scale: float = 1.0,
) -> dict[str, list[np.ndarray]]:
    """
    Derive procedural LOD1 architectural geometry from precomputed semantic Wall & Roof planes:
      - Subdivides vertical walls (>3.5m tall, >3.0m wide) into realistic floor bays & architectural openings
      - Attaches precomputed pitched roof eaves overhang (~0.35m), ridge caps, and chimneys
    Returns dict mapping material key -> list of (3,3) triangle arrays.
    """
    (
        _bldg_uuid,
        arch_style,
        objektart,
        in_core,
        wall_planes,
        lod1_wall_tris,
        lod1_roof_tris,
        _lod2_wall_tris,
        _lod2_roof_tris,
        skirt_tris,
        roof_detail_mats,
    ) = prepared
    out: dict[str, list[np.ndarray]] = defaultdict(list)

    wall_mat = {
        "fortress": "wall_fortress",
        "industrial": "wall_industrial",
        "residential": "wall_plaster",
    }[arch_style]
    roof_mat = {
        "fortress": "roof_fortress",
        "industrial": "roof_industrial",
        "residential": "roof_terracotta",
    }[arch_style]
    trim_mat = "stone_trim" if arch_style != "industrial" else "concrete_trim"

    if lod1_wall_tris:
        out[wall_mat].extend(lod1_wall_tris)
    if skirt_tris:
        out["foundation_stone"].extend(skirt_tris)

    # 1. Procedural facade detailing from merged vertical semantic Wall panels
    # Prioritize Old Town core & fortress landmarks with rich window bays, while scaling outer suburbs cleanly
    local_scale = (bay_scale * 0.72) if in_core else (bay_scale * 1.65)
    area_thresh = (14.0 * (local_scale ** 1.15)) if in_core else (34.0 * (bay_scale ** 1.55))
    eff_bay_scale = min(max(1.0, local_scale), 2.4)
    for origin, u_axis, v_axis, n_axis, poly in wall_planes:
        if abs(n_axis[1]) > 0.25:
            continue  # non-vertical wall slope
        umin, vmin, umax, vmax = poly.bounds
        w = umax - umin
        h = vmax - vmin
        # Always detail fortress hero walls (>14m2); prioritize larger facades first on residential/industrial
        min_area = 14.0 if arch_style == "fortress" else area_thresh
        if h <= 3.5 or w <= 3.2 or poly.area < min_area:
            continue

        if arch_style == "fortress":
            if objektart == "Mauer gross":
                if w >= 6.0:
                    n_but = max(2, min(7, int(w / (8.0 * eff_bay_scale)) + 1))
                    for bi in range(n_but):
                        bu = umin + 0.6 + (w - 1.2) * (bi / max(1, n_but - 1))
                        if poly.contains(box(bu - 0.25, vmin + 0.2, bu + 0.25, vmax - 0.2)):
                            append_lean_ledge(
                                out[trim_mat], origin, u_axis, v_axis, n_axis,
                                bu - 0.24, bu + 0.24, vmin, vmax - 0.1, 0.34, top_bevel=True,
                            )
                if poly.contains(box(umin + 0.2, vmax - 0.35, umax - 0.2, vmax - 0.05)):
                    append_quad_outward(
                        out[trim_mat], origin, u_axis, v_axis, n_axis,
                        umin - 0.06, umax + 0.06, vmax - 0.24, vmax + 0.04, 0.18,
                    )
            else:
                if w >= 7.5:
                    n_but = max(2, min(7, int(w / (8.0 * eff_bay_scale)) + 1))
                    for bi in range(n_but):
                        bu = umin + 0.45 + (w - 0.9) * (bi / max(1, n_but - 1))
                        if poly.contains(box(bu - 0.25, vmin + 0.3, bu + 0.25, vmax - 0.3)):
                            append_lean_ledge(
                                out[trim_mat], origin, u_axis, v_axis, n_axis,
                                bu - 0.22, bu + 0.22, vmin, vmax - 0.15, 0.32, top_bevel=True,
                            )
                bay_w = 3.2 * eff_bay_scale
                story_h = 3.8
                nx = max(1, int((w - 1.2) / bay_w))
                ny = max(1, int((h - 1.0) / story_h))
                step_u = (w - 1.2) / nx
                step_v = (h - 1.0) / ny
                for iy in range(ny):
                    vc = vmin + 0.6 + (iy + 0.52) * step_v
                    win_h = min(2.1, step_v * 0.56)
                    win_w = 0.58
                    for ix in range(nx):
                        uc = umin + 0.6 + (ix + 0.5) * step_u
                        if poly.contains(box(uc - 0.45, vc - win_h * 0.5 - 0.2, uc + 0.45, vc + win_h * 0.5 + 0.2)):
                            append_quad_outward(
                                out["window_glass"], origin, u_axis, v_axis, n_axis,
                                uc - win_w * 0.5, uc + win_w * 0.5, vc - win_h * 0.5, vc + win_h * 0.5, 0.03,
                            )
                            append_quad_outward(
                                out[trim_mat], origin, u_axis, v_axis, n_axis,
                                uc - win_w * 0.72, uc + win_w * 0.72, vc - win_h * 0.5 - 0.16, vc - win_h * 0.5, 0.14,
                            )
                            append_quad_outward(
                                out[trim_mat], origin, u_axis, v_axis, n_axis,
                                uc - win_w * 0.72, uc + win_w * 0.72, vc + win_h * 0.5, vc + win_h * 0.5 + 0.18, 0.14,
                            )

        elif arch_style == "industrial":
            story_h = 3.5
            ny = max(1, int((h - 0.6) / story_h))
            step_v = (h - 0.5) / ny
            if w >= 6.0:
                door_step = 6.2 * eff_bay_scale
                nd = max(1, int((w - 1.4) / door_step))
                du = (w - 1.4) / nd
                for ix in range(nd):
                    uc = umin + 0.7 + (ix + 0.5) * du
                    dw = min(3.4, du * 0.62)
                    dh = min(3.0, step_v * 0.82)
                    if poly.contains(box(uc - dw * 0.5 - 0.15, vmin + 0.05, uc + dw * 0.5 + 0.15, vmin + dh + 0.2)):
                        append_quad_outward(
                            out["industrial_door"], origin, u_axis, v_axis, n_axis,
                            uc - dw * 0.5, uc + dw * 0.5, vmin + 0.05, vmin + dh, 0.03,
                        )
                        append_quad_outward(
                            out[trim_mat], origin, u_axis, v_axis, n_axis,
                            uc - dw * 0.54, uc + dw * 0.54, vmin + dh, vmin + dh + 0.18, 0.14,
                        )
            for iy in range(1 if w >= 6.0 and ny > 1 else 0, ny):
                vc = vmin + 0.3 + (iy + 0.62) * step_v
                ch = min(0.95, step_v * 0.34)
                cw = w - 1.2
                if cw >= 2.2 and poly.contains(box(umin + 0.5, vc - ch * 0.5 - 0.1, umax - 0.5, vc + ch * 0.5 + 0.1)):
                    append_quad_outward(
                        out["window_glass"], origin, u_axis, v_axis, n_axis,
                        umin + 0.6, umax - 0.6, vc - ch * 0.5, vc + ch * 0.5, 0.03,
                    )
                    append_quad_outward(
                        out[trim_mat], origin, u_axis, v_axis, n_axis,
                        umin + 0.55, umax - 0.55, vc - ch * 0.5 - 0.11, vc - ch * 0.5, 0.12,
                    )

        else:
            # Residential / Old Town / Civic: ~3.1m stories, ~2.4m-3.4m multi-bay windows
            story_h = 3.1
            bay_w = 2.4 * eff_bay_scale
            ny = max(1, int((h - 0.5) / story_h))
            nx = max(1, int((w - 0.7) / bay_w))
            step_v = (h - 0.4) / ny
            step_u = (w - 0.6) / nx

            # Subtle horizontal floor belt-courses on multi-story main facades
            if ny >= 3 and w >= 7.0:
                for iy in range(1, ny):
                    bv = vmin + 0.2 + iy * step_v
                    if poly.contains(box(umin + 0.25, bv - 0.08, umax - 0.25, bv + 0.08)):
                        append_quad_outward(
                            out[trim_mat], origin, u_axis, v_axis, n_axis,
                            umin + 0.05, umax - 0.05, bv - 0.07, bv + 0.07, 0.08,
                        )

            win_w = min(1.15, step_u * 0.48)
            win_h = min(1.48, step_v * 0.52)
            has_lintel = w >= 7.0 and bay_scale <= 1.25
            for iy in range(ny):
                vc = vmin + 0.25 + (iy + 0.52) * step_v
                for ix in range(nx):
                    uc = umin + 0.3 + (ix + 0.5) * step_u
                    if poly.contains(
                        box(uc - win_w * 0.62, vc - win_h * 0.55 - 0.14, uc + win_w * 0.62, vc + win_h * 0.55 + 0.14)
                    ):
                        append_quad_outward(
                            out["window_glass"], origin, u_axis, v_axis, n_axis,
                            uc - win_w * 0.5, uc + win_w * 0.5, vc - win_h * 0.5, vc + win_h * 0.5, 0.03,
                        )
                        append_quad_outward(
                            out[trim_mat], origin, u_axis, v_axis, n_axis,
                            uc - win_w * 0.58, uc + win_w * 0.58, vc - win_h * 0.5 - 0.13, vc - win_h * 0.5, 0.13,
                        )
                        if has_lintel:
                            append_quad_outward(
                                out[trim_mat], origin, u_axis, v_axis, n_axis,
                                uc - win_w * 0.56, uc + win_w * 0.56, vc + win_h * 0.5, vc + win_h * 0.5 + 0.11, 0.09,
                            )

    # 2. Precomputed Roof detailing: eaves overhang (~0.35m), ridge caps, chimneys
    if lod1_roof_tris:
        out[roof_mat].extend(lod1_roof_tris)
    for mk, tlist in roof_detail_mats.items():
        if tlist:
            out[mk].extend(tlist)

    return out


# ---------------------------------------------------------------------------
# Fast GLB exporter (indexed flat-shaded per material)
# ---------------------------------------------------------------------------
MATERIAL_SPECS: dict[str, tuple[tuple[float, float, float, float], float, float]] = {
    # name: ((r, g, b, a), metallic, roughness)
    "roof_terracotta": ((0.50, 0.16, 0.09, 1.0), 0.02, 0.74),
    "roof_fortress": ((0.19, 0.21, 0.24, 1.0), 0.05, 0.78),
    "roof_industrial": ((0.29, 0.32, 0.35, 1.0), 0.12, 0.80),
    "wall_plaster": ((0.76, 0.67, 0.55, 1.0), 0.00, 0.86),
    "wall_fortress": ((0.35, 0.31, 0.26, 1.0), 0.02, 0.90),
    "wall_industrial": ((0.48, 0.48, 0.46, 1.0), 0.08, 0.84),
    "foundation_stone": ((0.22, 0.20, 0.18, 1.0), 0.02, 0.93),
    "stone_trim": ((0.52, 0.48, 0.42, 1.0), 0.02, 0.86),
    "concrete_trim": ((0.42, 0.43, 0.44, 1.0), 0.06, 0.85),
    "window_glass": ((0.04, 0.07, 0.11, 1.0), 0.25, 0.12),
    "industrial_door": ((0.16, 0.19, 0.22, 1.0), 0.45, 0.55),
}


def export_glb(mat_tris: dict[str, list[np.ndarray]], out_path: Path, mesh_name: str) -> tuple[int, int]:
    out_path.parent.mkdir(parents=True, exist_ok=True)
    blob = bytearray()
    buffer_views = []
    accessors = []
    materials = []
    primitives = []

    total_tris = 0
    for mat_idx, (mat_name, tri_list) in enumerate(sorted(mat_tris.items())):
        if not tri_list:
            continue
        tris = np.asarray(tri_list, dtype=np.float32)  # (N, 3, 3)
        # Filter degenerate triangles
        e1 = tris[:, 1] - tris[:, 0]
        e2 = tris[:, 2] - tris[:, 0]
        cross = np.cross(e1, e2)
        nlen = np.linalg.norm(cross, axis=1)
        valid = nlen > 1e-6
        tris = tris[valid]
        if len(tris) == 0:
            continue
        n_face = (cross[valid] / nlen[valid, None]).astype(np.float32)

        total_tris += len(tris)
        raw_verts = tris.reshape(-1, 3)  # (N*3, 3)
        raw_norms = np.repeat(n_face, 3, axis=0)  # (N*3, 3)

        # Deduplicate vertices sharing identical (position, hard-surface normal)
        q_pos = np.round(raw_verts * 2000.0).astype(np.int64)
        q_nrm = np.round(raw_norms * 250.0).astype(np.int64)
        keys = np.ascontiguousarray(np.hstack([q_pos, q_nrm])).view(
            np.dtype((np.void, 6 * 8))
        ).ravel()
        _, uniq_idx, inv_idx = np.unique(keys, return_index=True, return_inverse=True)
        verts = np.ascontiguousarray(raw_verts[uniq_idx], dtype=np.float32)
        norms = np.ascontiguousarray(raw_norms[uniq_idx], dtype=np.float32)
        if len(verts) < 65535:
            indices = inv_idx.astype(np.uint16)
            idx_comp_type = pygltflib.UNSIGNED_SHORT
            idx_elem_bytes = 2
        else:
            indices = inv_idx.astype(np.uint32)
            idx_comp_type = pygltflib.UNSIGNED_INT
            idx_elem_bytes = 4

        # Position buffer view
        while len(blob) % 4 != 0:
            blob.append(0)
        pos_off = len(blob)
        blob.extend(verts.tobytes())
        pos_bv = len(buffer_views)
        buffer_views.append(pygltflib.BufferView(buffer=0, byteOffset=pos_off, byteLength=len(verts) * 12, target=pygltflib.ARRAY_BUFFER))
        pos_acc = len(accessors)
        accessors.append(
            pygltflib.Accessor(
                bufferView=pos_bv,
                componentType=pygltflib.FLOAT,
                count=len(verts),
                type=pygltflib.VEC3,
                min=verts.min(axis=0).tolist(),
                max=verts.max(axis=0).tolist(),
            )
        )

        # Normal buffer view
        nrm_off = len(blob)
        blob.extend(norms.tobytes())
        nrm_bv = len(buffer_views)
        buffer_views.append(pygltflib.BufferView(buffer=0, byteOffset=nrm_off, byteLength=len(norms) * 12, target=pygltflib.ARRAY_BUFFER))
        nrm_acc = len(accessors)
        accessors.append(
            pygltflib.Accessor(
                bufferView=nrm_bv,
                componentType=pygltflib.FLOAT,
                count=len(norms),
                type=pygltflib.VEC3,
            )
        )

        # Index buffer view
        while len(blob) % 4 != 0:
            blob.append(0)
        idx_off = len(blob)
        blob.extend(indices.tobytes())
        idx_bv = len(buffer_views)
        buffer_views.append(
            pygltflib.BufferView(
                buffer=0, byteOffset=idx_off, byteLength=len(indices) * idx_elem_bytes, target=pygltflib.ELEMENT_ARRAY_BUFFER
            )
        )
        idx_acc = len(accessors)
        accessors.append(
            pygltflib.Accessor(
                bufferView=idx_bv,
                componentType=idx_comp_type,
                count=len(indices),
                type=pygltflib.SCALAR,
            )
        )

        col, met, rough = MATERIAL_SPECS[mat_name]
        m_id = len(materials)
        materials.append(
            pygltflib.Material(
                name=mat_name,
                pbrMetallicRoughness=pygltflib.PbrMetallicRoughness(
                    baseColorFactor=list(col),
                    metallicFactor=met,
                    roughnessFactor=rough,
                ),
            )
        )
        primitives.append(
            pygltflib.Primitive(
                attributes=pygltflib.Attributes(POSITION=pos_acc, NORMAL=nrm_acc),
                indices=idx_acc,
                material=m_id,
            )
        )

    gltf = pygltflib.GLTF2(
        asset=pygltflib.Asset(version="2.0", generator="RustToDust Sion Map Baker"),
        scene=0,
        scenes=[pygltflib.Scene(nodes=[0])],
        nodes=[pygltflib.Node(mesh=0, name=mesh_name)],
        meshes=[pygltflib.Mesh(name=mesh_name, primitives=primitives)],
        materials=materials,
        buffers=[pygltflib.Buffer(byteLength=len(blob))],
        bufferViews=buffer_views,
        accessors=accessors,
    )
    gltf.set_binary_blob(bytes(blob))
    gltf.save_binary(str(out_path))
    return total_tris, out_path.stat().st_size


def export_collision_bin(
    tris_list: list[np.ndarray], out_path: Path, tx: int, tz: int
) -> tuple[int, int, int, list[float], list[float]]:
    """
    Export compact RCOL v1 binary static collision trimesh for Ymir.AddStaticMesh:
      Header (48 bytes LE):
        magic[4] = b"RCOL", uint32 version = 1, int32 tx, int32 tz,
        uint32 vertexCount, uint32 indexCount,
        float32[3] boundsMin, float32[3] boundsMax
      Payload:
        float32[vertexCount * 3] positions (X, Y, Z in arena glTF space)
        int32[indexCount] triangle indices (CCW outward)
    """
    out_path.parent.mkdir(parents=True, exist_ok=True)
    if not tris_list:
        raise RuntimeError(f"Cannot export empty collision bin for tile ({tx}, {tz})")

    tris = np.asarray(tris_list, dtype=np.float32)
    e1 = tris[:, 1] - tris[:, 0]
    e2 = tris[:, 2] - tris[:, 0]
    cross = np.cross(e1, e2)
    valid = np.linalg.norm(cross, axis=1) > 1e-5
    tris = tris[valid]
    if len(tris) == 0:
        raise RuntimeError(f"All collision triangles degenerate for tile ({tx}, {tz})")

    raw_verts = tris.reshape(-1, 3)
    # Position-only deduplication at 2mm grid (collision has no per-face normals)
    q_pos = np.round(raw_verts * 500.0).astype(np.int64)
    keys = np.ascontiguousarray(q_pos).view(np.dtype((np.void, 3 * 8))).ravel()
    _, uniq_idx, inv_idx = np.unique(keys, return_index=True, return_inverse=True)
    verts = np.ascontiguousarray(raw_verts[uniq_idx], dtype="<f4")
    indices = np.ascontiguousarray(inv_idx, dtype="<i4")

    # Drop degenerate indexed triangles after vertex snapping
    tri_idx = indices.reshape(-1, 3)
    non_deg = (tri_idx[:, 0] != tri_idx[:, 1]) & (tri_idx[:, 1] != tri_idx[:, 2]) & (tri_idx[:, 0] != tri_idx[:, 2])
    indices = np.ascontiguousarray(tri_idx[non_deg].ravel(), dtype="<i4")

    bmin = verts.min(axis=0).astype(float).tolist()
    bmax = verts.max(axis=0).astype(float).tolist()
    v_count = int(len(verts))
    i_count = int(len(indices))
    header = struct.pack(
        "<4sIiiII3f3f",
        b"RCOL",
        1,
        tx,
        tz,
        v_count,
        i_count,
        bmin[0], bmin[1], bmin[2],
        bmax[0], bmax[1], bmax[2],
    )
    out_path.write_bytes(header + verts.tobytes() + indices.tobytes())
    return v_count, i_count // 3, out_path.stat().st_size, [round(v, 3) for v in bmin], [round(v, 3) for v in bmax]


def _read_swissbuildings_records(
    gdb_paths: list[Path],
    e0: float,
    n0: float,
    e1: float,
    n1: float,
) -> list[tuple[str, dict, list[np.ndarray], list[np.ndarray], list[np.ndarray], list[np.ndarray]]]:
    print("[Sion Baker] Reading swissBUILDINGS3D 3.0 layers (Building_solid, Wall, Roof, Floor)...")
    reader = OgrReader()
    bbox = (e0, n0, e1, n1)
    fields = ["UUID", "OBJEKTART", "NAME_KOMPLETT", "DACH_MIN", "DACH_MAX", "GELAENDEPUNKT", "EGID"]

    solids_by_uuid: dict[str, tuple[dict, list[np.ndarray]]] = {}
    walls_by_uuid: dict[str, tuple[dict, list[np.ndarray]]] = {}
    floors_by_uuid: dict[str, tuple[dict, list[np.ndarray]]] = {}
    roofs_list: list[tuple[dict, list[np.ndarray]]] = []

    for gdb in gdb_paths:
        for attrs, faces in reader.read_layer(str(gdb), "Building_solid", bbox, fields):
            u = str(attrs.get("UUID", ""))
            if u and u not in solids_by_uuid:
                solids_by_uuid[u] = (attrs, faces)
        for attrs, faces in reader.read_layer(str(gdb), "Wall", bbox, fields):
            u = str(attrs.get("UUID", ""))
            if u and u not in walls_by_uuid:
                walls_by_uuid[u] = (attrs, faces)
        for attrs, faces in reader.read_layer(str(gdb), "Floor", bbox, fields):
            u = str(attrs.get("UUID", ""))
            if u and u not in floors_by_uuid:
                floors_by_uuid[u] = (attrs, faces)
        for attrs, faces in reader.read_layer(str(gdb), "Roof", bbox, fields):
            roofs_list.append((attrs, faces))

    roofs_by_uuid: dict[str, list[list[np.ndarray]]] = defaultdict(list)
    bldg_egids: dict[str, str] = {}
    bldg_boxes: list[tuple[str, float, float, float, float]] = []
    for u, (attrs, faces) in walls_by_uuid.items():
        pts = np.vstack(faces)
        bldg_boxes.append((u, float(pts[:, 0].min()), float(pts[:, 1].min()), float(pts[:, 0].max()), float(pts[:, 1].max())))
        egid = str(attrs.get("EGID", "")).strip()
        if egid:
            bldg_egids[egid] = u

    standalone_roofs: list[tuple[str, dict, list[np.ndarray]]] = []
    seen_roof_sigs: set[tuple[int, int, int]] = set()
    for idx_r, (attrs, faces) in enumerate(roofs_list):
        pts = np.vstack(faces)
        sig = (int(round(pts[:, 0].mean() * 10)), int(round(pts[:, 1].mean() * 10)), len(faces))
        if sig in seen_roof_sigs:
            continue
        seen_roof_sigs.add(sig)
        u = str(attrs.get("UUID", "")).strip()
        if u and u in walls_by_uuid:
            roofs_by_uuid[u].append(faces)
            continue
        egid = str(attrs.get("EGID", "")).strip()
        if egid and egid in bldg_egids:
            roofs_by_uuid[bldg_egids[egid]].append(faces)
            continue
        rx, ry = float(pts[:, 0].mean()), float(pts[:, 1].mean())
        rx0, ry0, rx1, ry1 = float(pts[:, 0].min()), float(pts[:, 1].min()), float(pts[:, 0].max()), float(pts[:, 1].max())
        r_area = max(0.1, (rx1 - rx0) * (ry1 - ry0))
        matched_u = None
        swallowed_candidate = False
        best_overlap = 0.0
        for bu, bx0, by0, bx1, by1 in bldg_boxes:
            if bx0 - 0.5 <= rx <= bx1 + 0.5 and by0 - 0.5 <= ry <= by1 + 0.5:
                b_area = max(0.1, (bx1 - bx0) * (by1 - by0))
                ix0, iy0 = max(rx0, bx0), max(ry0, by0)
                ix1, iy1 = min(rx1, bx1), min(ry1, by1)
                i_area = max(0.0, ix1 - ix0) * max(0.0, iy1 - iy0)
                ov_r = i_area / r_area
                # Cut 43f: Never swallow a giant/mismatched orphan roof (e.g. Old Town {5061F63A-...},
                # 13,666 m^2, overlap=0.12, ratio=8.6x) into a smaller neighboring wall-building.
                if ov_r >= 0.70 and (r_area / b_area) <= 1.80 and ov_r > best_overlap:
                    best_overlap = ov_r
                    matched_u = bu
                else:
                    swallowed_candidate = True
        if matched_u:
            roofs_by_uuid[matched_u].append(faces)
        else:
            r_attrs = dict(attrs)
            if swallowed_candidate:
                r_attrs["_rescued_orphan"] = True
            standalone_roofs.append((u or f"roof_{idx_r:04d}", r_attrs, faces))

    print(
        f"  Raw extracted: {len(walls_by_uuid)} wall-buildings, "
        f"{len(roofs_by_uuid)} matched roofs, {len(standalone_roofs)} roof-only structures"
    )

    all_records: list[tuple[str, dict, list[np.ndarray], list[np.ndarray], list[np.ndarray], list[np.ndarray]]] = []
    for u, (attrs, w_faces) in walls_by_uuid.items():
        r_faces = [f for grp in roofs_by_uuid.get(u, []) for f in grp]
        fl_faces = floors_by_uuid[u][1] if u in floors_by_uuid else []
        s_faces = solids_by_uuid[u][1] if u in solids_by_uuid else []
        all_records.append((u, attrs, w_faces, r_faces, fl_faces, s_faces))
    for u, attrs, r_faces in standalone_roofs:
        all_records.append((u, attrs, [], r_faces, [], []))
    return all_records


def _load_tlm_cut13e1_features(
    cache_dir: Path,
    cE: float,
    cN: float,
    base_elev: float,
    e0: float,
    n0: float,
    e1: float,
    n1: float,
) -> dict:
    """Load Pont de Chandoline, Stade pitch, Gare Perrons, Rail & Reben polygons from cached swissTLM3D GDB."""
    import pyogrio.raw
    import shapely.wkb
    from shapely.affinity import affine_transform

    tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
    if not tlm_gdb.exists():
        zip_path = cache_dir / "swisstlm3d_2026-02_2056_5728.gdb.zip"
        if zip_path.exists():
            with zipfile.ZipFile(zip_path, "r") as zf:
                zf.extractall(cache_dir)
    if not tlm_gdb.exists():
        print(f"  [Sion CGA warning] swissTLM3D GDB not found at {tlm_gdb}; skipping TLM procedural landmarks")
        return {"chandoline_lanes": [], "stade_pitch": None, "perrons": [], "rails": [], "reben": []}

    bbox = (e0, n0, e1, n1)
    arena_box = box(-HALF_EXTENT_M, -HALF_EXTENT_M, HALF_EXTENT_M, HALF_EXTENT_M)

    # 1. Pont de Chandoline A9 carriageways
    _, _, wkb_st, tbl_st = pyogrio.raw.read(
        str(tlm_gdb), layer="TLM_STRASSE", bbox=bbox, columns=["OBJEKTART", "KUNSTBAUTE", "NAME"]
    )
    chandoline_lanes: list[np.ndarray] = []
    for i in range(len(wkb_st)):
        if int(tbl_st[0][i]) == 2 and int(tbl_st[1][i]) == 200:
            nm = str(tbl_st[2][i] or "")
            g = shapely.wkb.loads(wkb_st[i])
            for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
                coords = np.asarray(sub.coords, dtype=np.float64)
                rtd = np.column_stack([coords[:, 0] - cE, coords[:, 2] - base_elev, -(coords[:, 1] - cN)])
                if "chandoline" in nm.lower() or (0.0 <= float(rtd[:, 0].mean()) <= 400.0 and 700.0 <= float(rtd[:, 2].mean()) <= 950.0):
                    chandoline_lanes.append(rtd)

    # 2. Stade de Tourbillon pitch polygon
    _, _, wkb_sp, tbl_sp = pyogrio.raw.read(str(tlm_gdb), layer="TLM_SPORTBAUTE_PLY", bbox=bbox, columns=["OBJEKTART"])
    stade_pitch = None
    for i in range(len(wkb_sp)):
        g = shapely.wkb.loads(wkb_sp[i])
        for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
            p_rtd = shapely.force_2d(affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0)
            c = p_rtd.centroid
            if 950.0 <= c.x <= 1080.0 and -220.0 <= c.y <= -100.0 and p_rtd.area >= 5000.0:
                stade_pitch = p_rtd
                break

    # 3. Gare SBB Perrons
    _, _, wkb_vk, tbl_vk = pyogrio.raw.read(str(tlm_gdb), layer="TLM_VERKEHRSBAUTE_PLY", bbox=bbox, columns=["OBJEKTART"])
    perrons: list[Polygon] = []
    for i in range(len(wkb_vk)):
        if int(tbl_vk[0][i]) == 4:
            g = shapely.wkb.loads(wkb_vk[i])
            for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
                p_rtd = shapely.force_2d(affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0).intersection(arena_box)
                if isinstance(p_rtd, Polygon) and p_rtd.area > 50.0:
                    perrons.append(p_rtd)

    # 4. SBB Rail corridor
    _, _, wkb_eb, tbl_eb = pyogrio.raw.read(str(tlm_gdb), layer="TLM_EISENBAHN", bbox=bbox, columns=["KUNSTBAUTE"])
    rails: list[np.ndarray] = []
    for i in range(len(wkb_eb)):
        if int(tbl_eb[0][i]) != 1000:
            g = shapely.wkb.loads(wkb_eb[i])
            for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
                coords = np.asarray(sub.coords, dtype=np.float64)
                rails.append(np.column_stack([coords[:, 0] - cE, coords[:, 2] - base_elev, -(coords[:, 1] - cN)]))

    # 5. Reben vineyards (OBJEKTART=17)
    _, _, wkb_na, tbl_na = pyogrio.raw.read(str(tlm_gdb), layer="TLM_NUTZUNGSAREAL", bbox=bbox, columns=["OBJEKTART"])
    reben: list[Polygon] = []
    for i in range(len(wkb_na)):
        if int(tbl_na[0][i]) == 17:
            g = shapely.wkb.loads(wkb_na[i])
            for sub in (list(g.geoms) if hasattr(g, "geoms") else [g]):
                p_rtd = shapely.force_2d(affine_transform(sub, [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0).intersection(arena_box)
                if not p_rtd.is_empty and p_rtd.area > 50.0:
                    if hasattr(p_rtd, "geoms"):
                        reben.extend([gg for gg in p_rtd.geoms if isinstance(gg, Polygon) and gg.area > 50.0])
                    elif isinstance(p_rtd, Polygon):
                        reben.append(p_rtd)

    print(
        f"[Sion TLM] Loaded Chandoline={len(chandoline_lanes)} lanes, StadePitch={'yes' if stade_pitch else 'no'}, "
        f"Perrons={len(perrons)}, Rails={len(rails)}, Reben={len(reben)}"
    )
    return {
        "chandoline_lanes": chandoline_lanes,
        "stade_pitch": stade_pitch,
        "perrons": perrons,
        "rails": rails,
        "reben": reben,
    }


class _IndexedClass6Store:
    """Fast 2D grid-indexed Class 6 (+ optional Class 1 wall) raw swissSURFACE3D LiDAR query store."""

    def __init__(self, indexed_dir: Path, cell_m: float = 16.0) -> None:
        self.cell_m = float(cell_m)
        self.grid_res = int(math.ceil(ARENA_SIZE_M / self.cell_m))
        self.buckets: list[np.ndarray | None] = [None] * (self.grid_res * self.grid_res)
        self.c1_buckets: list[np.ndarray | None] = [None] * (self.grid_res * self.grid_res)
        self.total_pts = 0
        self.total_c1_pts = 0
        manifest_path = indexed_dir / "manifest.json"
        if not manifest_path.exists():
            return
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        c6_chunks: dict[int, list[np.ndarray]] = defaultdict(list)
        c1_chunks: dict[int, list[np.ndarray]] = defaultdict(list)

        def _append_pts(pts: np.ndarray, chunks: dict[int, list[np.ndarray]]) -> int:
            if len(pts) == 0:
                return 0
            m = (
                (pts[:, 0] >= -HALF_EXTENT_M) & (pts[:, 0] < HALF_EXTENT_M)
                & (pts[:, 2] >= -HALF_EXTENT_M) & (pts[:, 2] < HALF_EXTENT_M)
            )
            pts = pts[m]
            if len(pts) == 0:
                return 0
            cx = np.clip(np.floor((pts[:, 0] + HALF_EXTENT_M) / self.cell_m).astype(np.int32), 0, self.grid_res - 1)
            cz = np.clip(np.floor((pts[:, 2] + HALF_EXTENT_M) / self.cell_m).astype(np.int32), 0, self.grid_res - 1)
            cid = cz * self.grid_res + cx
            order = np.argsort(cid, kind="mergesort")
            cid_s = cid[order]
            pts_s = pts[order]
            chg = np.empty(len(cid_s), dtype=bool)
            chg[0] = True
            chg[1:] = cid_s[1:] != cid_s[:-1]
            starts = np.nonzero(chg)[0]
            ends = np.append(starts[1:], len(cid_s))
            for s, e in zip(starts.tolist(), ends.tolist()):
                chunks[int(cid_s[s])].append(np.ascontiguousarray(pts_s[s:e], dtype=np.float32))
            return len(pts)

        for tinfo in manifest.get("tiles", []):
            npz_path = indexed_dir / tinfo["indexed_file"]
            if not npz_path.exists():
                continue
            with np.load(npz_path, allow_pickle=False) as data:
                self.total_pts += _append_pts(data["c6_xyz"], c6_chunks)
                if "c1_xyz" in data:
                    self.total_c1_pts += _append_pts(data["c1_xyz"], c1_chunks)
                elif "wall_xyz" in data and "wall_cls" in data:
                    m_c1 = data["wall_cls"] == 1
                    if np.any(m_c1):
                        self.total_c1_pts += _append_pts(data["wall_xyz"][m_c1], c1_chunks)

        for k, parts in c6_chunks.items():
            self.buckets[k] = parts[0] if len(parts) == 1 else np.vstack(parts)
        for k, parts in c1_chunks.items():
            self.c1_buckets[k] = parts[0] if len(parts) == 1 else np.vstack(parts)

    def _query_buckets(
        self,
        buckets: list[np.ndarray | None],
        x0: float,
        z0: float,
        x1: float,
        z1: float,
        cx0: int,
        cx1: int,
        cz0: int,
        cz1: int,
    ) -> np.ndarray:
        parts: list[np.ndarray] = []
        for cz in range(cz0, cz1 + 1):
            row = cz * self.grid_res
            for cx in range(cx0, cx1 + 1):
                arr = buckets[row + cx]
                if arr is not None:
                    parts.append(arr)
        if not parts:
            return np.empty((0, 3), dtype=np.float32)
        cand = parts[0] if len(parts) == 1 else np.vstack(parts)
        m = (cand[:, 0] >= x0) & (cand[:, 0] <= x1) & (cand[:, 2] >= z0) & (cand[:, 2] <= z1)
        return cand[m]

    def query_bbox(
        self,
        xmin: float,
        zmin: float,
        xmax: float,
        zmax: float,
        pad_m: float = 1.2,
        include_class1: bool = False,
    ) -> np.ndarray:
        if self.total_pts == 0 and (not include_class1 or self.total_c1_pts == 0):
            return np.empty((0, 3), dtype=np.float32)
        x0, z0 = xmin - pad_m, zmin - pad_m
        x1, z1 = xmax + pad_m, zmax + pad_m
        cx0 = max(0, min(self.grid_res - 1, int(math.floor((x0 + HALF_EXTENT_M) / self.cell_m))))
        cx1 = max(0, min(self.grid_res - 1, int(math.floor((x1 + HALF_EXTENT_M) / self.cell_m))))
        cz0 = max(0, min(self.grid_res - 1, int(math.floor((z0 + HALF_EXTENT_M) / self.cell_m))))
        cz1 = max(0, min(self.grid_res - 1, int(math.floor((z1 + HALF_EXTENT_M) / self.cell_m))))
        c6_pts = (
            self._query_buckets(self.buckets, x0, z0, x1, z1, cx0, cx1, cz0, cz1)
            if self.total_pts > 0
            else np.empty((0, 3), dtype=np.float32)
        )
        if not include_class1 or self.total_c1_pts == 0:
            return c6_pts
        c1_pts = self._query_buckets(self.c1_buckets, x0, z0, x1, z1, cx0, cx1, cz0, cz1)
        if len(c6_pts) == 0:
            return c1_pts
        if len(c1_pts) == 0:
            return c6_pts
        return np.vstack((c6_pts, c1_pts))


_RSTR_VERT_DTYPE = np.dtype({
    "names": ["qx", "qy", "qz", "nx", "ny", "qu", "qv", "c0", "c1", "c2", "c3"],
    "formats": ["<i2", "<i2", "<i2", "i1", "i1", "<u2", "<u2", "u1", "u1", "u1", "u1"],
    "itemsize": 16,
})


class RstrGroundSampler:
    """Fast 4m spatial-grid sampler over non-skirt planar deck triangles of streets_sion.rstr."""

    def __init__(self, rstr_path: Path, hm: np.ndarray) -> None:
        self.hm = hm
        self.bucket_m = 4.0
        self.bucket_res = max(1, int(round(TILE_SIZE_M / self.bucket_m)))
        self._tile_tris: dict[tuple[int, int], tuple[np.ndarray, np.ndarray, np.ndarray]] = {}
        self._buckets: dict[tuple[int, int], dict[tuple[int, int], list[int]]] = {}

        if not rstr_path.exists():
            print(f"[Sion CGA] Warning: {rstr_path} missing; RstrGroundSampler using heightmap fallback only.")
            return

        raw = rstr_path.read_bytes()
        if len(raw) < 40:
            return
        magic, ver, tgrid, _pop = struct.unpack_from("<4sIII", raw, 0)
        if magic != b"RSTR" or ver != 1 or tgrid != TILE_GRID:
            raise RuntimeError(f"Unsupported RSTR header in {rstr_path}")

        t0 = time.perf_counter()
        tri_total = 0
        dir_off = 40
        for tz in range(TILE_GRID):
            for tx in range(TILE_GRID):
                off, clen, ulen, rv, ri, _cv, _ci = struct.unpack_from("<7I", raw, dir_off)
                dir_off += 28
                if clen == 0 or ri < 3:
                    continue
                pay = zlib.decompress(raw[off : off + clen])
                if len(pay) != ulen:
                    raise RuntimeError(f"RSTR tile ({tx},{tz}) len mismatch")
                ox, oy, oz, sx, sy, sz = struct.unpack_from("<6f", pay, 0)
                va = np.frombuffer(pay, dtype=_RSTR_VERT_DTYPE, count=rv, offset=24)
                tris = np.frombuffer(pay, dtype="<u2", count=ri, offset=24 + rv * 16).reshape(-1, 3)

                pos = np.empty((rv, 3), dtype=np.float64)
                pos[:, 0] = ox + va["qx"].astype(np.float64) * sx
                pos[:, 1] = oy + va["qy"].astype(np.float64) * sy
                pos[:, 2] = oz + va["qz"].astype(np.float64) * sz

                feat = va["c1"]
                surf = va["c0"]
                is_skirt = ((feat[tris[:, 0]] | feat[tris[:, 1]] | feat[tris[:, 2]]) & 0x40) != 0
                is_curb = surf[tris[:, 0]] == 3  # exclude SURF_GRANITE_CURB (curbs & retaining walls)
                v0 = pos[tris[:, 0]]
                v1 = pos[tris[:, 1]]
                v2 = pos[tris[:, 2]]
                cr = np.cross(v1 - v0, v2 - v0)
                nl = np.linalg.norm(cr, axis=1)
                keep = (~is_skirt) & (~is_curb) & (nl > 1e-5) & (np.abs(cr[:, 1]) / np.maximum(1e-5, nl) >= 0.35)
                if not np.any(keep):
                    continue

                v0 = v0[keep]
                v1 = v1[keep]
                v2 = v2[keep]
                self._tile_tris[(tx, tz)] = (v0, v1, v2)
                tri_total += len(v0)

                x_base = -HALF_EXTENT_M + tx * TILE_SIZE_M
                z_base = -HALF_EXTENT_M + tz * TILE_SIZE_M
                minx = np.minimum(np.minimum(v0[:, 0], v1[:, 0]), v2[:, 0])
                maxx = np.maximum(np.maximum(v0[:, 0], v1[:, 0]), v2[:, 0])
                minz = np.minimum(np.minimum(v0[:, 2], v1[:, 2]), v2[:, 2])
                maxz = np.maximum(np.maximum(v0[:, 2], v1[:, 2]), v2[:, 2])
                bx0 = np.clip(np.floor((minx - x_base) / self.bucket_m).astype(np.int32), 0, self.bucket_res - 1)
                bx1 = np.clip(np.floor((maxx - x_base) / self.bucket_m).astype(np.int32), 0, self.bucket_res - 1)
                bz0 = np.clip(np.floor((minz - z_base) / self.bucket_m).astype(np.int32), 0, self.bucket_res - 1)
                bz1 = np.clip(np.floor((maxz - z_base) / self.bucket_m).astype(np.int32), 0, self.bucket_res - 1)

                grid: dict[tuple[int, int], list[int]] = {}
                for ti in range(len(v0)):
                    for bz in range(int(bz0[ti]), int(bz1[ti]) + 1):
                        for bx in range(int(bx0[ti]), int(bx1[ti]) + 1):
                            grid.setdefault((bx, bz), []).append(ti)
                self._buckets[(tx, tz)] = grid

        print(
            f"[Sion CGA] Indexed {tri_total:,} non-skirt RSTR deck tris across "
            f"{len(self._buckets)} tiles in {time.perf_counter() - t0:.2f}s",
            flush=True,
        )

    def sample_point(self, x: float, z: float) -> float | None:
        tx = int(math.floor((x + HALF_EXTENT_M) / TILE_SIZE_M))
        tz = int(math.floor((z + HALF_EXTENT_M) / TILE_SIZE_M))
        grid = self._buckets.get((tx, tz))
        if grid is None:
            return None
        bx = max(0, min(self.bucket_res - 1, int(math.floor((x - (-HALF_EXTENT_M + tx * TILE_SIZE_M)) / self.bucket_m))))
        bz = max(0, min(self.bucket_res - 1, int(math.floor((z - (-HALF_EXTENT_M + tz * TILE_SIZE_M)) / self.bucket_m))))
        cands = grid.get((bx, bz))
        if not cands:
            return None
        v0, v1, v2 = self._tile_tris[(tx, tz)]
        best_y: float | None = None
        for ti in cands:
            ax, ay, az = float(v0[ti, 0]), float(v0[ti, 1]), float(v0[ti, 2])
            bx_, by_, bz_ = float(v1[ti, 0]), float(v1[ti, 1]), float(v1[ti, 2])
            cx_, cy_, cz_ = float(v2[ti, 0]), float(v2[ti, 1]), float(v2[ti, 2])
            v0x, v0z = bx_ - ax, bz_ - az
            v1x, v1z = cx_ - ax, cz_ - az
            den = v0x * v1z - v0z * v1x
            if abs(den) < 1e-8:
                continue
            dx, dz = x - ax, z - az
            u = (dx * v1z - dz * v1x) / den
            v = (v0x * dz - v0z * dx) / den
            if u >= -1e-3 and v >= -1e-3 and u + v <= 1.001:
                y = ay + u * (by_ - ay) + v * (cy_ - ay)
                if best_y is None or y > best_y:
                    best_y = float(y)
        return best_y

    def sample_edge_outward(
        self,
        sa_xz: np.ndarray | tuple[float, float],
        sb_xz: np.ndarray | tuple[float, float],
        n_out_xz: np.ndarray | tuple[float, float],
    ) -> tuple[float, float, float, bool]:
        ax, az = float(sa_xz[0]), float(sa_xz[1])
        bx, bz = float(sb_xz[0]), float(sb_xz[1])
        nx, nz = float(n_out_xz[0]), float(n_out_xz[1])
        nlen = math.hypot(nx, nz)
        if nlen > 1e-8:
            nx /= nlen
            nz /= nlen

        vals: list[float] = []
        rstr_hits = 0
        for u in (0.10, 0.30, 0.50, 0.70, 0.90):
            ux = ax + (bx - ax) * u
            uz = az + (bz - az) * u
            hit_y: float | None = None
            for d in (0.35, 0.55, 0.85, 1.25):
                hit_y = self.sample_point(ux + nx * d, uz + nz * d)
                if hit_y is not None:
                    rstr_hits += 1
                    break
            if hit_y is None:
                hit_y = float(sample_heightmap(self.hm, ux + nx * 0.50, uz + nz * 0.50))
            vals.append(hit_y)

        return (
            float(min(vals)),
            float(max(vals)),
            float(np.median(vals)),
            rstr_hits > 0,
        )


def _reconstruct_orphan_roof_buildings(
    orphan_records: list[tuple[str, dict, list[np.ndarray]]],
    existing_wall_polys_enz: list[tuple[Polygon, tuple[float, float, float, float]]],
    hm: np.ndarray,
    cache_dir: Path,
    cE: float,
    cN: float,
    base_elev: float,
    e0: float,
    n0: float,
    e1: float,
    n1: float,
    c6_store: _IndexedClass6Store | None,
    start_bid: int,
    tile_slot_counter: Counter[tuple[int, int]],
    lidar_constraints: dict,
    sample_ground_edge_fn=None,
) -> list[tuple[cga_builder.CgaBuildingResult, float | None]]:
    """
    Cut 43f: Reconstruct real walled buildings for large/non-canopy orphan swissBUILDINGS3D
    Roof-only records (specifically restoring the missing Rue du Grand-Pont Old Town block
    {5061F63A-EF16-43E3-880E-8A18B6573F2C}, 13,666 m^2 / 806 roof faces, omitted by SB3D Wall!).
    Splits superblock orphan roofs along authoritative TLM_GEBAEUDE_FOOTPRINT polygons with
    strict 2D polygon deduplication against both all baseline buildings (0..3172) and already-
    emitted orphan buildings (0 pairwise overlaps > 1 m^2).
    """
    import pyogrio.raw

    tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
    if not tlm_gdb.exists() or not orphan_records:
        return []

    _, _, wkbs_t, flds_t = pyogrio.raw.read(
        str(tlm_gdb),
        layer="TLM_GEBAEUDE_FOOTPRINT",
        bbox=(e0, n0, e1, n1),
        columns=["UUID", "OBJEKTART"],
    )
    tlm_polys: list[tuple[str, Polygon, tuple[float, float, float, float]]] = []
    for i, w in enumerate(wkbs_t):
        g = shapely.from_wkb(w)
        if g is None or g.is_empty:
            continue
        p = shapely.force_2d(g)
        geoms = list(p.geoms) if hasattr(p, "geoms") else [p]
        for pg in geoms:
            if not isinstance(pg, Polygon) or pg.area < 20.0:
                continue
            pg_v = pg.buffer(0) if not pg.is_valid else pg
            if isinstance(pg_v, Polygon) and pg_v.area >= 20.0:
                tlm_polys.append((str(flds_t[0][i] or ""), pg_v, pg_v.bounds))

    def _overlaps_any(cand_pg: Polygon, cand_b: tuple[float, float, float, float], pool: list[tuple[Polygon, tuple[float, float, float, float]]]) -> bool:
        for ep, eb in pool:
            if eb[2] < cand_b[0] or eb[0] > cand_b[2] or eb[3] < cand_b[1] or eb[1] > cand_b[3]:
                continue
            inter_a = float(cand_pg.intersection(ep).area)
            if inter_a > 1.0 or (inter_a / max(1e-6, min(cand_pg.area, ep.area))) > 0.15:
                return True
        return False

    # Pass 1: Gather all candidate TLM footprints covered by orphan roofs that do NOT overlap
    # any existing baseline building polygon (exact 2D polygon check regardless of AABB size).
    all_candidates: list[tuple[str, str, Polygon, tuple[float, float, float, float], list[np.ndarray]]] = []
    for u, attrs, r_faces_enz in orphan_records:
        objektart = str(attrs.get("OBJEKTART", "") or "Gebaeude Einzelhaus")
        if objektart in ("Offenes Gebaeude", "Flugdach", "Unterirdisches Gebaeude") or not r_faces_enz:
            continue
        all_r_enz = np.vstack(r_faces_enz)
        rx0, ry0 = float(all_r_enz[:, 0].min()), float(all_r_enz[:, 1].min())
        rx1, ry1 = float(all_r_enz[:, 0].max()), float(all_r_enz[:, 1].max())
        r_area = (rx1 - rx0) * (ry1 - ry0)
        if r_area < 40.0 or len(r_faces_enz) < 4:
            continue

        r_face_polys: list[tuple[Polygon, np.ndarray, tuple[float, float, float, float]]] = []
        for f in r_faces_enz:
            if len(f) < 3:
                continue
            fp2 = Polygon(f[:, :2])
            if not fp2.is_valid:
                fp2 = fp2.buffer(0)
            if not fp2.is_empty and fp2.area >= 0.05:
                r_face_polys.append((fp2, f, fp2.bounds))

        for tu, tpg, tb in tlm_polys:
            if tb[2] < rx0 or tb[0] > rx1 or tb[3] < ry0 or tb[1] > ry1:
                continue
            if tpg.area < 25.0:
                continue
            if _overlaps_any(tpg, tb, existing_wall_polys_enz):
                continue
            t_buf = tpg.buffer(1.2, join_style="bevel")
            cand_r = [
                (rf_p, rf_arr)
                for rf_p, rf_arr, rb in r_face_polys
                if not (rb[2] < tb[0] - 1.2 or rb[0] > tb[2] + 1.2 or rb[3] < tb[1] - 1.2 or rb[1] > tb[3] + 1.2)
                and t_buf.intersects(rf_p)
            ]
            if not cand_r:
                continue
            cov_r = sum(rf_p.intersection(tpg).area for rf_p, _ in cand_r)
            if cov_r < max(12.0, 0.35 * tpg.area):
                continue
            all_candidates.append((u, tu, tpg, tb, [arr for _, arr in cand_r]))

    # Pass 2: Deduplicate overlapping orphan footprints across all orphan records.
    # Larger authoritative footprints win cleanly; sort tie-breaks deterministically by centroid.
    all_candidates.sort(key=lambda item: (-item[2].area, round(item[2].centroid.x, 2), round(item[2].centroid.y, 2)))
    dedup_candidates: list[tuple[str, str, Polygon, list[np.ndarray]]] = []
    emitted_polys: list[tuple[Polygon, tuple[float, float, float, float]]] = []
    for u, tu, tpg, tb, sub_r_enz in all_candidates:
        if _overlaps_any(tpg, tb, emitted_polys):
            continue
        emitted_polys.append((tpg, tb))
        dedup_candidates.append((u, tu, tpg, sub_r_enz))

    # Re-sort deterministically by centroid for reproducible BuildingId ordering
    dedup_candidates.sort(key=lambda item: (round(item[2].centroid.x, 2), round(item[2].centroid.y, 2)))

    results: list[tuple[cga_builder.CgaBuildingResult, float | None]] = []
    emitted_final_polys: list[tuple[Polygon, tuple[float, float, float, float]]] = []
    next_bid = start_bid
    for idx_m, (u, tu, tpg, sub_r_enz) in enumerate(dedup_candidates):
        ext_xy = np.asarray(tpg.exterior.coords, dtype=np.float64)
        if len(ext_xy) < 4:
            continue
        rx_arr = ext_xy[:, 0] - cE
        rz_arr = -(ext_xy[:, 1] - cN)
        g_y_rtd = sample_heightmap(hm, rx_arr, rz_arr)
        g_min_asl = float(np.min(g_y_rtd)) + base_elev
        r_all_z = np.vstack(sub_r_enz)[:, 2]
        eave_asl = max(g_min_asl + 3.2, float(np.percentile(r_all_z, 15)))
        fl_enz = np.column_stack([ext_xy[:, 0], ext_xy[:, 1], np.full(len(ext_xy), g_min_asl, dtype=np.float64)])
        w_enz_syn: list[np.ndarray] = []
        for k in range(len(ext_xy) - 1):
            p0x, p0y = float(ext_xy[k, 0]), float(ext_xy[k, 1])
            p1x, p1y = float(ext_xy[k + 1, 0]), float(ext_xy[k + 1, 1])
            if math.hypot(p1x - p0x, p1y - p0y) < 0.15:
                continue
            w_enz_syn.append(np.array([
                [p0x, p0y, g_min_asl],
                [p1x, p1y, g_min_asl],
                [p1x, p1y, eave_asl],
                [p0x, p0y, eave_asl],
                [p0x, p0y, g_min_asl],
            ], dtype=np.float64))
        if not w_enz_syn:
            continue

        w_rtd = [enz_to_rtd(f, cE, cN, base_elev) for f in w_enz_syn]
        r_rtd = [enz_to_rtd(f, cE, cN, base_elev) for f in sub_r_enz]
        fl_rtd = [enz_to_rtd(fl_enz, cE, cN, base_elev)]
        all_rtd_pts = np.vstack(w_rtd + r_rtd + fl_rtd)
        b_ctr = all_rtd_pts.mean(axis=0)
        r_oriented = orient_faces_outward(r_rtd, None, "Roof", b_ctr)

        b_c6 = None
        if c6_store is not None:
            b_c6 = c6_store.query_bbox(
                float(all_rtd_pts[:, 0].min()), float(all_rtd_pts[:, 2].min()),
                float(all_rtd_pts[:, 0].max()), float(all_rtd_pts[:, 2].max()),
                pad_m=1.2,
            )
        res = cga_builder.build_cga_building(
            building_id=next_bid,
            egid=0,
            uuid=tu or f"{u}_{idx_m:03d}",
            name="",
            objektart="Gebaeude Einzelhaus",
            pts_enz=np.vstack(w_enz_syn + sub_r_enz),
            w_rtd=w_rtd,
            r_rtd=r_oriented,
            fl_rtd=fl_rtd,
            s_rtd=[],
            sample_terrain_fn=lambda xs, zs: sample_heightmap(hm, xs, zs),
            tx=0,
            tz=0,
            local_slot=0,
            lidar_constraints=lidar_constraints,
            lidar_c6_pts=b_c6,
            sample_ground_edge_fn=sample_ground_edge_fn,
        )
        # Final check against actual baked plinth top polygon (sanitized footprints can expand slightly)
        if res.zones:
            p0_pts = res.zones[0].col_tris.reshape(-1, 3)
            pl_enz_x = p0_pts[:, 0] + cE
            pl_enz_y = -p0_pts[:, 2] + cN
            p_hull = shapely.geometry.MultiPoint(np.column_stack([pl_enz_x, pl_enz_y])).convex_hull
            if isinstance(p_hull, Polygon) and p_hull.area > 0.5:
                ph_b = p_hull.bounds
                if _overlaps_any(p_hull, ph_b, existing_wall_polys_enz) or _overlaps_any(p_hull, ph_b, emitted_final_polys):
                    continue
                emitted_final_polys.append((p_hull, ph_b))
        final_center = 0.5 * (res.bounds_min + res.bounds_max)
        tx = max(0, min(TILE_GRID - 1, int(math.floor((float(final_center[0]) + HALF_EXTENT_M) / TILE_SIZE_M))))
        tz = max(0, min(TILE_GRID - 1, int(math.floor((float(final_center[2]) + HALF_EXTENT_M) / TILE_SIZE_M))))
        slot = tile_slot_counter[(tx, tz)]
        tile_slot_counter[(tx, tz)] += 1
        res.tx = tx
        res.tz = tz
        res.local_slot = slot
        next_bid += 1
        raw_lim = float(all_rtd_pts[:, 1].max())
        if b_c6 is not None and len(b_c6) >= 8:
            raw_lim = max(raw_lim, float(b_c6[:, 1].max()))
        results.append((res, raw_lim))

    return results


def bake_cga_city(
    all_records: list[tuple[str, dict, list[np.ndarray], list[np.ndarray], list[np.ndarray], list[np.ndarray]]],
    hm: np.ndarray,
    out_dir: Path,
    tiles_dir: Path,
    cE: float,
    cN: float,
    base_elev: float,
    e0: float,
    n0: float,
    e1: float,
    n1: float,
    cache_dir: Path | None = None,
) -> tuple[str, list[dict], str]:
    """
    Build watertight CGA zone decompositions for all buildings inside the 3km arena,
    export tiles/city_<tx>_<tz>.rcga + tiles/city_lod2_<tx>_<tz>.glb + buildings_cga.bin,
    and run automated watertightness & SupportMask DAG verification.
    """
    for stale in tiles_dir.glob("city_*.rcga"):
        stale.unlink()
    for stale in tiles_dir.glob("city_lod2_*.glb"):
        stale.unlink()

    rstr_sampler = RstrGroundSampler(out_dir / "streets_sion.rstr", hm)

    filtered: list[tuple[tuple[str, str], str, dict, list[np.ndarray], list[np.ndarray], list[np.ndarray], list[np.ndarray]]] = []
    for u, attrs, w_faces_enz, r_faces_enz, fl_faces_enz, s_faces_enz in all_records:
        all_enz = np.vstack(w_faces_enz + r_faces_enz + fl_faces_enz)
        cx_enz, cy_enz = float(all_enz[:, 0].mean()), float(all_enz[:, 1].mean())
        if not (e0 + 2.0 <= cx_enz <= e1 - 2.0 and n0 + 2.0 <= cy_enz <= n1 - 2.0):
            continue
        egid_str = str(attrs.get("EGID", "")).strip()
        sort_key = (egid_str.zfill(12) if egid_str.isdigit() else "~" + egid_str, u)
        filtered.append((sort_key, u, attrs, w_faces_enz, r_faces_enz, fl_faces_enz, s_faces_enz))

    filtered.sort(key=lambda item: item[0])

    # Move ONLY newly rescued orphan roofs (previously swallowed by neighbor bboxes, tagged _rescued_orphan)
    # out of `filtered` to be reconstructed and appended at the end, keeping every baseline BuildingId
    # (including Valere=451, sion_2077=935, bid=405) 100% unchanged.
    filtered_main = []
    orphan_roof_records: list[tuple[str, dict, list[np.ndarray]]] = []
    for item in filtered:
        _sk, _u, _attrs, _wf, _rf, _flf, _sf = item
        if _attrs.get("_rescued_orphan") and not _wf and _rf:
            orphan_roof_records.append((_u, _attrs, _rf))
        else:
            filtered_main.append(item)
    filtered = filtered_main

    tile_buildings: dict[tuple[int, int], list[cga_builder.CgaBuildingResult]] = defaultdict(list)
    tile_slot_counter: Counter[tuple[int, int]] = Counter()
    all_cga_buildings: list[cga_builder.CgaBuildingResult] = []
    micro_counts: Counter[int] = Counter()
    raw_max_y_by_bid: dict[int, float] = {}

    lidar_constraints = mine_swisssurface3d.ensure_landmark_constraints(cache_dir)

    c6_store: _IndexedClass6Store | None = None
    if cache_dir is not None:
        indexed_dir = cache_dir / "swisssurface3d" / "indexed_pts_v1"
        if (indexed_dir / "manifest.json").exists():
            t_c6 = time.perf_counter()
            c6_store = _IndexedClass6Store(indexed_dir, cell_m=16.0)
            print(
                f"[Sion CGA] Indexed {c6_store.total_pts:,} Class 6 + {c6_store.total_c1_pts:,} Class 1 LiDAR points "
                f"from {indexed_dir.name} in {time.perf_counter() - t_c6:.1f}s",
                flush=True,
            )

    t_build_loop = time.perf_counter()
    existing_wall_polys_enz: list[tuple[Polygon, tuple[float, float, float, float]]] = []

    for bldg_id, (_sk, u, attrs, w_faces_enz, r_faces_enz, fl_faces_enz, s_faces_enz) in enumerate(filtered):
        if bldg_id > 0 and bldg_id % 250 == 0:
            print(f"  [Sion CGA] Built {bldg_id}/{len(filtered)} buildings ({time.perf_counter() - t_build_loop:.1f}s)...", flush=True)
        all_enz = np.vstack(w_faces_enz + r_faces_enz + fl_faces_enz)
        objektart = str(attrs.get("OBJEKTART", "") or "Gebaeude Einzelhaus")
        name = str(attrs.get("NAME_KOMPLETT", "") or "")
        egid_raw = str(attrs.get("EGID", "")).strip()
        egid_int = int(egid_raw) if egid_raw.isdigit() else 0

        if w_faces_enz:
            if fl_faces_enz:
                fl_p_list = []
                for ff in fl_faces_enz:
                    if len(ff) >= 3:
                        fp_e = Polygon(ff[:, :2])
                        if not fp_e.is_valid:
                            fp_e = fp_e.buffer(0)
                        if not fp_e.is_empty and fp_e.area > 0.1:
                            fl_p_list.append(fp_e)
                if fl_p_list:
                    ep_u = unary_union(fl_p_list)
                    ep_geoms = list(ep_u.geoms) if hasattr(ep_u, "geoms") else [ep_u]
                    for ep_g in ep_geoms:
                        if isinstance(ep_g, Polygon) and ep_g.area > 0.5:
                            existing_wall_polys_enz.append((ep_g, ep_g.bounds))
            else:
                w_enz_pts = np.vstack(w_faces_enz)
                ep_h = shapely.geometry.MultiPoint(w_enz_pts[:, :2]).convex_hull
                if isinstance(ep_h, Polygon) and ep_h.area > 0.5:
                    existing_wall_polys_enz.append((ep_h, ep_h.bounds))

        w_rtd = [enz_to_rtd(f, cE, cN, base_elev) for f in w_faces_enz]
        r_rtd = [enz_to_rtd(f, cE, cN, base_elev) for f in r_faces_enz]
        fl_rtd = [enz_to_rtd(f, cE, cN, base_elev) for f in fl_faces_enz]
        s_rtd = [enz_to_rtd(f, cE, cN, base_elev) for f in s_faces_enz]

        all_rtd_pts = np.vstack(w_rtd + r_rtd + fl_rtd)

        # Emit 0-zone empty-mesh slot for wall-less 0-height Offenes Gebaeude / Flugdach canopies
        # so they vanish from render/collision/LOD2 while preserving contiguous bldg_id slots (0..N-1).
        raw_min_y = float(all_rtd_pts[:, 1].min())
        raw_max_y = float(all_rtd_pts[:, 1].max())
        if (
            objektart in ("Offenes Gebaeude", "Flugdach")
            and not w_faces_enz
            and (raw_max_y - raw_min_y) < 1.2
            and u.upper() not in cga_builder.HERO_LANDMARK_UUIDS
        ):
            b_min = all_rtd_pts.min(axis=0).astype(np.float32)
            b_max = all_rtd_pts.max(axis=0).astype(np.float32)
            b_ctr = 0.5 * (b_min + b_max)
            tx = max(0, min(TILE_GRID - 1, int(math.floor((float(b_ctr[0]) + HALF_EXTENT_M) / TILE_SIZE_M))))
            tz = max(0, min(TILE_GRID - 1, int(math.floor((float(b_ctr[2]) + HALF_EXTENT_M) / TILE_SIZE_M))))
            slot = tile_slot_counter[(tx, tz)]
            tile_slot_counter[(tx, tz)] += 1
            empty_res = cga_builder.CgaBuildingResult(
                building_id=bldg_id,
                egid=egid_int,
                uuid=u,
                name=name,
                objektart=objektart,
                micro_zone=cga_builder.MICRO_RONQUOZ,
                arch_style=cga_builder.ARCH_INDUSTRIAL,
                tx=tx,
                tz=tz,
                local_slot=slot,
                bounds_min=b_min,
                bounds_max=b_max,
                ground_y=float(b_min[1]),
                roof_y=float(b_max[1]),
                ground_anchored_mask=0,
                zones=[],
                lod2_tris=np.zeros((0, 3, 3), dtype=np.float32),
                lod2_mats=np.zeros((0,), dtype=np.uint8),
                lod2_solids=[],
            )
            all_cga_buildings.append(empty_res)
            tile_buildings[(tx, tz)].append(empty_res)
            micro_counts[empty_res.micro_zone] += 1
            continue

        # Orient raw roofs outward when needed
        s_tris = np.concatenate([triangulate_polygon_3d(f) for f in s_rtd], axis=0) if s_rtd else None
        bldg_center = all_rtd_pts.mean(axis=0)
        r_oriented = orient_faces_outward(r_rtd, s_tris, "Roof", bldg_center)

        # Query raw Class 6 LiDAR points inside this building's XZ envelope for Cut 43f roof fitting
        b_c6 = None
        if c6_store is not None:
            b_c6 = c6_store.query_bbox(
                float(all_rtd_pts[:, 0].min()),
                float(all_rtd_pts[:, 2].min()),
                float(all_rtd_pts[:, 0].max()),
                float(all_rtd_pts[:, 2].max()),
                pad_m=1.2,
            )

        res = cga_builder.build_cga_building(
            building_id=bldg_id,
            egid=egid_int,
            uuid=u,
            name=name,
            objektart=objektart,
            pts_enz=all_enz,
            w_rtd=w_rtd,
            r_rtd=r_oriented,
            fl_rtd=fl_rtd,
            s_rtd=s_rtd,
            sample_terrain_fn=lambda xs, zs: sample_heightmap(hm, xs, zs),
            tx=0,
            tz=0,
            local_slot=0,
            lidar_constraints=lidar_constraints,
            lidar_c6_pts=b_c6,
            sample_ground_edge_fn=rstr_sampler.sample_edge_outward,
        )
        final_center = 0.5 * (res.bounds_min + res.bounds_max)
        tx = max(0, min(TILE_GRID - 1, int(math.floor((float(final_center[0]) + HALF_EXTENT_M) / TILE_SIZE_M))))
        tz = max(0, min(TILE_GRID - 1, int(math.floor((float(final_center[2]) + HALF_EXTENT_M) / TILE_SIZE_M))))
        slot = tile_slot_counter[(tx, tz)]
        tile_slot_counter[(tx, tz)] += 1
        res.tx = tx
        res.tz = tz
        res.local_slot = slot
        all_cga_buildings.append(res)
        tile_buildings[(tx, tz)].append(res)
        micro_counts[res.micro_zone] += 1
        if r_rtd and u.upper() not in cga_builder.HERO_LANDMARK_UUIDS:
            raw_y_max = float(np.vstack(w_rtd + r_rtd + fl_rtd + s_rtd)[:, 1].max())
            if b_c6 is not None and len(b_c6) >= 16:
                raw_y_max = max(raw_y_max, float(b_c6[:, 1].max()))
            if not (res.micro_zone == cga_builder.MICRO_CLAVAU and res.roof_y > raw_y_max + 0.75):
                raw_max_y_by_bid[bldg_id] = raw_y_max

    # Synthesize Cut 13e-1 TLM procedural landmarks, bridge, stadium extras & Clavau dry-stone walls
    if cache_dir is not None:
        tlm_data = _load_tlm_cut13e1_features(cache_dir, cE, cN, base_elev, e0, n0, e1, n1)
        sample_fn = lambda xs, zs: sample_heightmap(hm, xs, zs)
        existing_fps = [
            box(float(b.bounds_min[0]), float(b.bounds_min[2]), float(b.bounds_max[0]), float(b.bounds_max[2]))
            for b in all_cga_buildings
        ]
        extra_builders = [
            cga_builder.build_pont_de_chandoline(
                tlm_data["chandoline_lanes"], sample_fn, len(all_cga_buildings), tile_slot_counter
            ),
        ]
        # Append in sequence so building_id remains contiguous [0 .. N-1]
        for eb in extra_builders:
            for item in eb:
                item.building_id = len(all_cga_buildings)
                all_cga_buildings.append(item)
                tile_buildings[(item.tx, item.tz)].append(item)
                micro_counts[item.micro_zone] += 1

        for item in cga_builder.build_stade_extras(
            tlm_data["stade_pitch"], sample_fn, len(all_cga_buildings), tile_slot_counter
        ):
            item.building_id = len(all_cga_buildings)
            all_cga_buildings.append(item)
            tile_buildings[(item.tx, item.tz)].append(item)
            micro_counts[item.micro_zone] += 1

        for item in cga_builder.build_gare_perrons_and_catenary(
            tlm_data["perrons"], tlm_data["rails"], sample_fn, len(all_cga_buildings), tile_slot_counter
        ):
            item.building_id = len(all_cga_buildings)
            all_cga_buildings.append(item)
            tile_buildings[(item.tx, item.tz)].append(item)
            micro_counts[item.micro_zone] += 1

        for item in cga_builder.build_clavau_drystone_walls(
            tlm_data["reben"], hm, existing_fps, sample_fn, len(all_cga_buildings), tile_slot_counter
        ):
            item.building_id = len(all_cga_buildings)
            all_cga_buildings.append(item)
            tile_buildings[(item.tx, item.tz)].append(item)
            micro_counts[item.micro_zone] += 1

        print(f"  [Sion CGA] Main loop finished: {len(filtered)} buildings in {time.perf_counter() - t_build_loop:.1f}s", flush=True)
        # Cut 43f: Restore missing walled buildings from orphan swissBUILDINGS3D Roof-only records
        # (e.g. Rue du Grand-Pont Old Town block {5061F63A-...}) using TLM_GEBAEUDE_FOOTPRINT.
        if orphan_roof_records:
            t_orph = time.perf_counter()
            # Add procedural extra building footprints (0..3172) to exact polygon collision pool
            for b_ex in all_cga_buildings:
                if b_ex.zones and b_ex.building_id >= len(filtered):
                    p0_ex = b_ex.zones[0].col_tris.reshape(-1, 3)
                    if len(p0_ex) >= 3:
                        ex_xy = np.column_stack([p0_ex[:, 0] + cE, -p0_ex[:, 2] + cN])
                        ex_h = shapely.geometry.MultiPoint(ex_xy).convex_hull
                        if isinstance(ex_h, Polygon) and ex_h.area > 0.5:
                            existing_wall_polys_enz.append((ex_h, ex_h.bounds))
            restored_items = _reconstruct_orphan_roof_buildings(
                orphan_roof_records, existing_wall_polys_enz, hm, cache_dir,
                cE, cN, base_elev, e0, n0, e1, n1,
                c6_store, len(all_cga_buildings), tile_slot_counter, lidar_constraints,
                sample_ground_edge_fn=rstr_sampler.sample_edge_outward,
            )
            print(f"[Sion CGA] Restored {len(restored_items)} walled buildings from {len(orphan_roof_records)} orphan roof record(s) in {time.perf_counter() - t_orph:.1f}s", flush=True)
            for item, raw_lim in restored_items:
                item.building_id = len(all_cga_buildings)
                all_cga_buildings.append(item)
                tile_buildings[(item.tx, item.tz)].append(item)
                micro_counts[item.micro_zone] += 1
                if raw_lim is not None:
                    raw_max_y_by_bid[item.building_id] = raw_lim

    print(
        f"[Sion CGA] Built {len(all_cga_buildings)} watertight CGA buildings across "
        f"{len(tile_buildings)}/{TILE_GRID*TILE_GRID} 192m tiles | microZones={dict(sorted(micro_counts.items()))}"
    )

    replaced_landmark_bids: set[int] = set()
    landmarks_root = out_dir.parent.parent / "kits" / "sion" / "landmarks"
    if landmarks_root.is_dir():
        for manifest_path in sorted(landmarks_root.glob("*/placements.json")):
            try:
                m_doc = json.loads(manifest_path.read_text(encoding="utf-8"))
                bids = m_doc.get("replaces_cga_bids") or []
                placements = m_doc.get("placements") or []
                if bids and placements:
                    replaced_landmark_bids.update(int(b) for b in bids)
            except Exception:
                pass

    rcga_hashes: list[bytes] = []
    cga_tile_entries: list[dict] = []
    for (tx, tz), bldgs in sorted(tile_buildings.items()):
        rcga_path = tiles_dir / f"city_{tx}_{tz}.rcga"
        lod2_path = tiles_dir / f"city_lod2_{tx}_{tz}.glb"
        r_bytes, r_tris, c_tris = cga_builder.export_rcga_tile(tx, tz, bldgs, rcga_path)
        if r_bytes > MAX_SINGLE_TILE_RCGA_BYTES:
            raise RuntimeError(
                f"RCGA tile city_{tx}_{tz}.rcga exceeds {MAX_SINGLE_TILE_RCGA_BYTES // (1024 * 1024)} MiB "
                f"streaming ceiling: {r_bytes:,} bytes > {MAX_SINGLE_TILE_RCGA_BYTES:,}"
            )
        l2_tris, l2_bytes = cga_builder.export_city_lod2_glb(
            tx, tz, bldgs, lod2_path, skip_bids=replaced_landmark_bids or None
        )
        rcga_hashes.append(hashlib.sha256(rcga_path.read_bytes()).digest())

        bmins = np.vstack([b.bounds_min for b in bldgs]).min(axis=0)
        bmaxs = np.vstack([b.bounds_max for b in bldgs]).max(axis=0)
        tile_cx = -HALF_EXTENT_M + (tx + 0.5) * TILE_SIZE_M
        tile_cz = -HALF_EXTENT_M + (tz + 0.5) * TILE_SIZE_M
        cga_tile_entries.append({
            "tx": tx,
            "tz": tz,
            "rcga": f"tiles/city_{tx}_{tz}.rcga",
            "lod2": f"tiles/city_lod2_{tx}_{tz}.glb",
            "buildingCount": len(bldgs),
            "renderTris": int(r_tris),
            "colTris": int(c_tris),
            "rcgaBytes": int(r_bytes),
            "lod2Tris": int(l2_tris),
            "lod2Bytes": int(l2_bytes),
            "center": [round(tile_cx, 2), 0.0, round(tile_cz, 2)],
            "boundsMin": [round(float(v), 3) for v in bmins],
            "boundsMax": [round(float(v), 3) for v in bmaxs],
        })

    cga_bin_path = out_dir / "buildings_cga.bin"
    fingerprint, bin_bytes = cga_builder.export_buildings_cga_bin(all_cga_buildings, rcga_hashes, cga_bin_path)
    print(f"[Sion CGA] Exported buildings_cga.bin ({bin_bytes:,} bytes, fingerprint={fingerprint[:16]}...)")

    audit = cga_builder.verify_rcga_outputs(out_dir, raw_max_y_by_bid=raw_max_y_by_bid)
    print(
        f"[Sion CGA Verify] buildings={audit['verified_buildings']}, zones={audit['zones']}, "
        f"renderTris={audit['render_tris']:,}, colTris={audit['col_tris']:,}, "
        f"open={audit['open_boundary_edges']}, nonManifold={audit['non_manifold_edges']}, "
        f"deg={audit['degenerate_tris']}, cycles={audit['support_dag_cycles']}, "
        f"unreachable={audit['ground_unreachable']}, "
        f"rcga={audit['rcga_bytes']/1e6:.2f} MB, lod2={audit['lod2_bytes']/1e6:.2f} MB, "
        f"maxTileRcga={audit['max_rcga_tile_bytes']/1048576:.2f} MiB (<= {MAX_SINGLE_TILE_RCGA_BYTES / 1048576:.1f} MiB), "
        f"combined={audit['combined_bytes']/1048576:.2f} MiB (<= {MAX_RCGA_AND_LOD2_BYTES / 1048576:.0f} MiB)"
    )
    raw_roof_arr = np.array([raw_max_y_by_bid.get(i, np.nan) for i in range(len(all_cga_buildings))], dtype="<f4")
    raw_roof_b64 = base64.b64encode(zlib.compress(raw_roof_arr.tobytes(), level=9)).decode("ascii")
    return fingerprint, cga_tile_entries, raw_roof_b64


# ---------------------------------------------------------------------------
# Main pipeline
# ---------------------------------------------------------------------------
def main() -> None:
    parser = argparse.ArgumentParser(description="Bake Sion, Switzerland 3km tiled map assets for RustToDust.")
    parser.add_argument("--repo-root", default=str(Path(__file__).resolve().parents[3]))
    parser.add_argument("--cache-dir", default=os.path.join(os.environ.get("TEMP", "/tmp"), "sion-cache"))
    parser.add_argument("--center-e", type=float, default=DEFAULT_CENTER_E)
    parser.add_argument("--center-n", type=float, default=DEFAULT_CENTER_N)
    parser.add_argument("--terrain-only", action="store_true", help="Re-bake 0.5m DEM, outer 49km DEM/mask, surface, mask & metadata.json while preserving existing tiles/ & buildings_manifest.json")
    parser.add_argument("--surface-only", action="store_true", help="Re-bake terrain_surface.png, terrain_surface_mask.png & terrain_outer_mask.png from existing heightmap_05m.u16z + swissTLM3D")
    parser.add_argument("--outer-only", action="store_true", help="Bake 49.152km outer DEM (heightmap_outer.u16z), terrain_outer_mask.png & outer* metadata fields only")
    parser.add_argument("--lidar-only", action="store_true", help="Mine swissSURFACE3D LiDAR into terrain_leadr_inner.u16z, terrain_veg_density.png & cached Cut 18b constraints")
    parser.add_argument("--lidar-force", action="store_true", help="Recompute cached per-tile LiDAR intermediates during --lidar-only")
    parser.add_argument("--cga-only", action="store_true", help="Re-bake Cut 13b CGA city (buildings_cga.bin, city_*.rcga, city_lod2_*.glb) preserving existing DEM & legacy tiles")
    parser.add_argument("--verify-rcga", action="store_true", help="Mechanically verify buildings_cga.bin + city_*.rcga + city_lod2_*.glb and exit")
    parser.add_argument("--skip-outer", action="store_true", help="Re-blend inner core into existing heightmap_outer.u16z without fetching alpine_4m STAC")
    parser.add_argument("--clean-legacy", action="store_true", help="Remove legacy lod1/lod2/col tiles (Cut 13c+)")
    args = parser.parse_args()

    repo_root = Path(args.repo_root).resolve()
    out_dir = repo_root / "assets" / "maps" / "sion"
    tiles_dir = out_dir / "tiles"
    out_dir.mkdir(parents=True, exist_ok=True)
    tiles_dir.mkdir(parents=True, exist_ok=True)
    cache_dir = Path(args.cache_dir)
    cache_dir.mkdir(parents=True, exist_ok=True)

    if args.verify_rcga:
        audit = cga_builder.verify_rcga_outputs(out_dir)
        print(json.dumps(audit, indent=2))
        return

    cE, cN = args.center_e, args.center_n
    e0, n0, e1, n1 = cE - HALF_EXTENT_M, cN - HALF_EXTENT_M, cE + HALF_EXTENT_M, cN + HALF_EXTENT_M

    if args.lidar_only:
        meta_path = out_dir / "metadata.json"
        existing_meta = json.loads(meta_path.read_text(encoding="utf-8"))
        base_elev = float(existing_meta["baseElevationM"])
        hm = load_heightmap_u16z(out_dir / existing_meta.get("heightmapFile", "heightmap_05m.u16z"))
        # Minify buildings_manifest.json losslessly (-0.50 MiB) if pretty-printed
        manifest_path = out_dir / "buildings_manifest.json"
        if manifest_path.exists():
            raw_m = manifest_path.read_text(encoding="utf-8")
            compact_m = json.dumps(json.loads(raw_m), separators=(",", ":"), ensure_ascii=False)
            if len(compact_m.encode("utf-8")) < len(raw_m.encode("utf-8")):
                manifest_path.write_text(compact_m, encoding="utf-8")
                print(
                    f"[Sion Baker] Minified buildings_manifest.json: "
                    f"{len(raw_m.encode('utf-8')):,} B -> {len(compact_m.encode('utf-8')):,} B"
                )
        lidar_meta = mine_swisssurface3d.bake_swisssurface3d(
            out_dir, cache_dir, hm, cE, cN, base_elev,
            ring_half_m=HALF_EXTENT_M, force_recompute=args.lidar_force,
        )
        existing_meta = json.loads(meta_path.read_text(encoding="utf-8"))
        existing_meta.update(lidar_meta)
        meta_path.write_text(json.dumps(existing_meta, indent=2), encoding="utf-8")
        total_assets_bytes = sum(p.stat().st_size for p in out_dir.rglob("*") if p.is_file())
        print(
            f"[Sion Baker] LiDAR-only complete | Total assets/maps/sion = "
            f"{total_assets_bytes / 1048576:.2f} MiB ({total_assets_bytes:,} B / {MAX_TOTAL_ASSETS_BYTES / 1048576:.0f} MiB limit)"
        )
        if total_assets_bytes > MAX_TOTAL_ASSETS_BYTES:
            raise RuntimeError(f"Total asset budget exceeded: {total_assets_bytes} bytes > {MAX_TOTAL_ASSETS_BYTES}")
        return

    if args.surface_only:
        meta_path = out_dir / "metadata.json"
        existing_meta = json.loads(meta_path.read_text(encoding="utf-8"))
        base_elev = float(existing_meta["baseElevationM"])
        hm = load_heightmap_u16z(out_dir / existing_meta.get("heightmapFile", "heightmap_05m.u16z"))
        hm_res = hm.shape[0]
        step_s = (hm_res - 1) / float(SURFACE_TEX_RES - 1)
        s_idx = np.arange(SURFACE_TEX_RES, dtype=np.float64) * step_s
        rs, cs = np.meshgrid(s_idx, s_idx, indexing="ij")
        surf_dem_asl = (map_coordinates(hm, [rs, cs], order=1, mode="nearest") + base_elev).astype(np.float32)

        wms_masks = None
        try:
            wms_masks = acquire_wms_masks(cache_dir, e0, n0, e1, n1, SURFACE_TEX_RES)
        except Exception as exc:
            print(f"  [WMS warning] Falling back without WMS ({exc})")

        fp_res_tris: list[np.ndarray] = []
        fp_ind_tris: list[np.ndarray] = []
        fp_fort_tris: list[np.ndarray] = []
        gdb_paths, _ = acquire_swisstopo_buildings(cache_dir, e0, n0, e1, n1)
        all_records = _read_swissbuildings_records(gdb_paths, e0, n0, e1, n1)
        for _u, attrs, w_faces_enz, r_faces_enz, fl_faces_enz, _s_faces_enz in all_records:
            all_enz = np.vstack(w_faces_enz + r_faces_enz + fl_faces_enz)
            cx_enz, cy_enz = float(all_enz[:, 0].mean()), float(all_enz[:, 1].mean())
            if not (e0 + 2.0 <= cx_enz <= e1 - 2.0 and n0 + 2.0 <= cy_enz <= n1 - 2.0):
                continue
            objektart = str(attrs.get("OBJEKTART", "") or "Gebaeude Einzelhaus")
            name = str(attrs.get("NAME_KOMPLETT", "") or "")
            r_rtd = [enz_to_rtd(f, cE, cN, base_elev) for f in r_faces_enz]
            arch_style = classify_building(objektart, name, all_enz, r_rtd)
            for rf in r_rtd:
                if len(rf) >= 3:
                    tris = triangulate_polygon_3d(rf)
                    if arch_style == "fortress":
                        fp_fort_tris.extend(tris)
                    elif arch_style == "industrial":
                        fp_ind_tris.extend(tris)
                    else:
                        fp_res_tris.extend(tris)

        tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
        print(f"[Sion Baker] Re-baking {SURFACE_TEX_RES}x{SURFACE_TEX_RES} terrain_surface.png + {SURFACE_MASK_RES}x{SURFACE_MASK_RES} terrain_surface_mask.png...")
        surf_png, mask_png = build_terrain_surface_texture(
            surf_dem_asl, base_elev, wms_masks, fp_res_tris, fp_ind_tris, fp_fort_tris,
            tlm_gdb=tlm_gdb, center_e=cE, center_n=cN,
        )
        (out_dir / "terrain_surface.png").write_bytes(surf_png)
        (out_dir / "terrain_surface_mask.png").write_bytes(mask_png)
        print(f"  terrain_surface.png: {len(surf_png):,} B ({len(surf_png)/1e6:.2f} MB)")
        print(f"  terrain_surface_mask.png: {len(mask_png):,} B ({len(mask_png)/1e6:.2f} MB)")
        outer_meta = reblend_outer_from_existing(out_dir, hm) if args.skip_outer else bake_outer_terrain(out_dir, cache_dir, cE, cN, base_elev, hm)
        existing_meta.update(outer_meta)
        meta_path.write_text(json.dumps(existing_meta, indent=2), encoding="utf-8")
        total_assets_bytes = sum(p.stat().st_size for p in out_dir.rglob("*") if p.is_file())
        print(f"[Sion Baker] Surface-only complete | Total assets/maps/sion = {total_assets_bytes/(1024*1024):.2f} MiB ({total_assets_bytes:,} B)")
        if total_assets_bytes >= MAX_TOTAL_ASSETS_BYTES:
            raise RuntimeError(f"Total asset budget exceeded: {total_assets_bytes} bytes >= {MAX_TOTAL_ASSETS_BYTES}")
        return

    if args.outer_only:
        meta_path = out_dir / "metadata.json"
        existing_meta = json.loads(meta_path.read_text(encoding="utf-8"))
        base_elev = float(existing_meta["baseElevationM"])
        hm = load_heightmap_u16z(out_dir / existing_meta.get("heightmapFile", "heightmap_05m.u16z"))
        outer_meta = reblend_outer_from_existing(out_dir, hm) if args.skip_outer else bake_outer_terrain(out_dir, cache_dir, cE, cN, base_elev, hm)
        existing_meta.update(outer_meta)
        meta_path.write_text(json.dumps(existing_meta, indent=2), encoding="utf-8")
        total_assets_bytes = sum(p.stat().st_size for p in out_dir.rglob("*") if p.is_file())
        print(
            f"[Sion Baker] Outer-only complete | Total assets/maps/sion = {total_assets_bytes / (1024 * 1024):.2f} MiB "
            f"({total_assets_bytes:,} B / {MAX_TOTAL_ASSETS_BYTES / (1024 * 1024):.0f} MiB limit)"
        )
        if total_assets_bytes >= MAX_TOTAL_ASSETS_BYTES:
            raise RuntimeError(f"Total asset budget exceeded: {total_assets_bytes} bytes >= {MAX_TOTAL_ASSETS_BYTES}")
        return

    if args.cga_only:
        meta_path = out_dir / "metadata.json"
        existing_meta = json.loads(meta_path.read_text(encoding="utf-8"))
        base_elev = float(existing_meta["baseElevationM"])
        hm = load_heightmap_u16z(out_dir / existing_meta.get("heightmapFile", "heightmap_05m.u16z"))
        gdb_paths, _ = acquire_swisstopo_buildings(cache_dir, e0, n0, e1, n1)
        all_records = _read_swissbuildings_records(gdb_paths, e0, n0, e1, n1)
        fingerprint, cga_tiles, raw_roof_b64 = bake_cga_city(all_records, hm, out_dir, tiles_dir, cE, cN, base_elev, e0, n0, e1, n1, cache_dir=cache_dir)
        existing_meta["cgaCatalogFile"] = "buildings_cga.bin"
        existing_meta["cgaCatalogVersion"] = cga_builder.RCGB_VERSION
        existing_meta["cgaAssetFingerprint"] = f"rcga:{fingerprint}"
        existing_meta["cgaRawRoofYB64"] = raw_roof_b64
        existing_meta["cgaTileGrid"] = TILE_GRID
        existing_meta["cgaTileSizeMeters"] = TILE_SIZE_M
        existing_meta["rcgaFormat"] = {
            "magic": "RCGA",
            "version": 1,
            "vertexStrideBytes": 16,
            "vertexLayout": "int16[3] qpos, int8[2] octNormal, uint16[2] uv, uint8[4] color0(ZoneIndex, MaterialPaletteId, EdgeWearAO, BldgLocalSlot)",
            "uvScale": 1.0 / cga_builder.UV_QUANT_SCALE,
        }
        existing_meta["cgaTileCount"] = len(cga_tiles)
        existing_meta["cgaTiles"] = cga_tiles
        meta_path.write_text(json.dumps(existing_meta, indent=2), encoding="utf-8")
        total_assets_bytes = sum(p.stat().st_size for p in out_dir.rglob("*") if p.is_file())
        print(f"[Sion Baker] CGA-only complete | Total assets/maps/sion = {total_assets_bytes/1048576:.2f} MiB ({total_assets_bytes:,} B)")
        if total_assets_bytes > MAX_TOTAL_ASSETS_BYTES:
            raise RuntimeError(f"Total asset budget exceeded: {total_assets_bytes} bytes > {MAX_TOTAL_ASSETS_BYTES}")
        return

    # Cut obsolete single-monolith GLBs & legacy float32 heightmap
    for obsolete in ("sion_lod2.glb", "sion_lod1.glb", "heightmap.f32"):
        obs_path = out_dir / obsolete
        if obs_path.exists():
            obs_path.unlink()
            print(f"[Sion Baker] Removed obsolete {obs_path.name}")
    if args.clean_legacy and not args.terrain_only:
        for stale in tiles_dir.iterdir():
            if stale.is_file():
                stale.unlink()

    cE, cN = args.center_e, args.center_n
    e0, n0, e1, n1 = cE - HALF_EXTENT_M, cN - HALF_EXTENT_M, cE + HALF_EXTENT_M, cN + HALF_EXTENT_M

    print(
        f"[Sion Baker] Arena {ARENA_SIZE_M:.0f}m x {ARENA_SIZE_M:.0f}m (terrain {TILE_GRID}x{TILE_GRID} @ {TILE_SIZE_M:.0f}m, "
        f"bldg {BUILDING_TILE_GRID}x{BUILDING_TILE_GRID} @ {BUILDING_TILE_SIZE_M:.0f}m) "
        f"EPSG:2056 center=({cE:.1f}, {cN:.1f}) bbox=[{e0:.1f}..{e1:.1f}, {n0:.1f}..{n1:.1f}]"
    )
    tif_paths, gdb_paths, stac_ids = acquire_swisstopo_data(cache_dir, e0, n0, e1, n1)

    wms_masks: dict[str, np.ndarray] | None = None
    try:
        wms_masks = acquire_wms_masks(cache_dir, e0, n0, e1, n1, SURFACE_TEX_RES)
    except Exception as exc:
        print(f"  [WMS warning] Falling back to DEM-only river/road synthesis ({exc})")

    print(f"[Sion Baker] Stitching & resampling swissALTI3D 0.5m to {GRID_RES}x{GRID_RES}...")
    hm, surf_dem_asl, base_elev, min_y, max_y = build_heightmap(
        tif_paths, cE, cN, cache_dir=cache_dir, out_dir=out_dir, wms_masks=wms_masks
    )
    hm_path = out_dir / "heightmap_05m.u16z"
    hm_min_y, hm_scale, dem_hash = export_heightmap_u16z(hm, hm_path)
    print(
        f"  heightmap_05m.u16z: {hm.shape}, {hm_path.stat().st_size:,} bytes, "
        f"baseElevationM={base_elev:.2f}m, Y=[{min_y:.2f}, {max_y:.2f}]m (scale={hm_scale:.6f}m/step, sha256={dem_hash[:12]}...)"
    )

    if args.terrain_only:
        meta_path = out_dir / "metadata.json"
        existing_meta = json.loads(meta_path.read_text(encoding="utf-8")) if meta_path.exists() else {}
        manifest_path = out_dir / "buildings_manifest.json"
        manifest_data = json.loads(manifest_path.read_text(encoding="utf-8"))
        fp_res_tris: list[np.ndarray] = []
        fp_ind_tris: list[np.ndarray] = []
        fp_fort_tris: list[np.ndarray] = []
        for b in manifest_data.get("buildings", []):
            cx, cz = float(b["center"][0]), float(b["center"][2])
            hx, hz = float(b["size"][0]) * 0.5, float(b["size"][2]) * 0.5
            gy = float(b.get("groundY", 0.0))
            p0 = np.array([cx - hx, gy, cz - hz])
            p1 = np.array([cx + hx, gy, cz - hz])
            p2 = np.array([cx + hx, gy, cz + hz])
            p3 = np.array([cx - hx, gy, cz + hz])
            t1 = np.stack([p0, p1, p2], axis=0)
            t2 = np.stack([p0, p2, p3], axis=0)
            st = b.get("archStyle", "residential")
            if st == "fortress":
                fp_fort_tris.extend((t1, t2))
            elif st == "industrial":
                fp_ind_tris.extend((t1, t2))
            else:
                fp_res_tris.extend((t1, t2))

        tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
        print(f"[Sion Baker] Synthesizing {SURFACE_TEX_RES}x{SURFACE_TEX_RES} terrain_surface.png + {SURFACE_MASK_RES}x{SURFACE_MASK_RES} terrain_surface_mask.png...")
        surf_png, mask_png = build_terrain_surface_texture(
            surf_dem_asl, base_elev, wms_masks, fp_res_tris, fp_ind_tris, fp_fort_tris,
            tlm_gdb=tlm_gdb, center_e=cE, center_n=cN,
        )
        surf_path = out_dir / "terrain_surface.png"
        surf_path.write_bytes(surf_png)
        mask_path = out_dir / "terrain_surface_mask.png"
        mask_path.write_bytes(mask_png)
        print(f"  terrain_surface.png: {len(surf_png):,} bytes ({len(surf_png)/1e6:.2f} MB)")
        print(f"  terrain_surface_mask.png: {len(mask_png):,} bytes ({len(mask_png)/1e6:.2f} MB)")

        meta = {
            "name": "Sion, Valais, Switzerland",
            "attribution": "Federal Office of Topography swisstopo",
            "sources": [
                "ch.swisstopo.swissalti3d (0.5m DTM, Open Government Data)",
                "ch.swisstopo.swissbuildings3d_3_0 (LOD2 3D Buildings, Open Government Data)",
            ],
            "stacItems": stac_ids,
            "demAssetHash": dem_hash,
            "crs": "EPSG:2056",
            "originE": e0,
            "originN": n0,
            "centerE": cE,
            "centerN": cN,
            "baseElevationM": base_elev,
            "minY": round(min_y, 3),
            "maxY": round(max_y, 3),
            "reliefM": round(max_y - min_y, 3),
            "sizeMeters": ARENA_SIZE_M,
            "tileGrid": TILE_GRID,
            "tileSizeMeters": TILE_SIZE_M,
            "buildingTileGrid": BUILDING_TILE_GRID,
            "buildingTileSizeMeters": BUILDING_TILE_SIZE_M,
            "gridRes": GRID_RES,
            "cellSizeMeters": CELL_SIZE_M,
            "heightmapFile": "heightmap_05m.u16z",
            "heightmapFormat": "rdhm_v2_u16_zigzag_zlib",
            "heightmapMinY": hm_min_y,
            "heightmapScale": hm_scale,
            "surfaceTexture": "terrain_surface.png",
            "surfaceTextureSize": SURFACE_TEX_RES,
            "surfaceTextureFormat": "png_rgb_north_to_south_west_to_east",
            "surfaceMaskTexture": "terrain_surface_mask.png",
            "surfaceMaskTextureSize": SURFACE_MASK_RES,
            "surfaceMaskFormat": "png_rgba_rock_grass_asphalt_water",
            "collisionFormat": existing_meta.get("collisionFormat", {}),
            "rowOrder": "north_to_south_z_neg_to_pos",
            "colOrder": "west_to_east_x_neg_to_pos",
            "coordinateTransform": {
                "X": "E - centerE (East = +X)",
                "Y": "Z_asl - baseElevationM (Up = +Y)",
                "Z": "-(N - centerN) (North = -Z)",
            },
            "tileCount": existing_meta.get("tileCount", len(existing_meta.get("tiles", []))),
            "tiles": existing_meta.get("tiles", []),
        }
        outer_meta = reblend_outer_from_existing(out_dir, hm) if args.skip_outer else bake_outer_terrain(out_dir, cache_dir, cE, cN, base_elev, hm)
        existing_meta.update(meta)
        existing_meta.update(outer_meta)
        meta_path.write_text(json.dumps(existing_meta, indent=2), encoding="utf-8")
        total_assets_bytes = sum(p.stat().st_size for p in out_dir.rglob("*") if p.is_file())
        print(f"[Sion Baker] Terrain-only complete | Total assets/maps/sion = {total_assets_bytes/(1024*1024):.2f} MiB (< {MAX_TOTAL_ASSETS_BYTES/(1024*1024):.0f} MiB limit)")
        if total_assets_bytes >= MAX_TOTAL_ASSETS_BYTES:
            raise RuntimeError(f"Total asset budget exceeded: {total_assets_bytes} bytes >= {MAX_TOTAL_ASSETS_BYTES}")
        return

    all_records = _read_swissbuildings_records(gdb_paths, e0, n0, e1, n1)

    # Spatial 6x6 tile buckets
    tile_lod2_mats: dict[tuple[int, int], dict[str, list[np.ndarray]]] = defaultdict(lambda: defaultdict(list))
    tile_col_tris: dict[tuple[int, int], list[np.ndarray]] = defaultdict(list)
    tile_lod1_prepared: dict[tuple[int, int], list[tuple]] = defaultdict(list)
    tile_bldg_counts: Counter[tuple[int, int]] = Counter()

    fp_res_tris: list[np.ndarray] = []
    fp_ind_tris: list[np.ndarray] = []
    fp_fort_tris: list[np.ndarray] = []

    manifest_entries: list[dict] = []
    class_counts: Counter[str] = Counter()

    bldg_seq = 0
    for u, attrs, w_faces_enz, r_faces_enz, fl_faces_enz, s_faces_enz in all_records:
        all_enz = np.vstack(w_faces_enz + r_faces_enz + fl_faces_enz)
        cx_enz, cy_enz = float(all_enz[:, 0].mean()), float(all_enz[:, 1].mean())
        # Keep buildings whose centroid falls inside the 3072x3072 arena (with 2m edge margin)
        if not (e0 + 2.0 <= cx_enz <= e1 - 2.0 and n0 + 2.0 <= cy_enz <= n1 - 2.0):
            continue

        bldg_seq += 1
        bid = f"sion_{bldg_seq:04d}"
        objektart = str(attrs.get("OBJEKTART", "") or "Gebaeude Einzelhaus")
        name = str(attrs.get("NAME_KOMPLETT", "") or "")
        class_counts[objektart] += 1

        w_rtd = [enz_to_rtd(f, cE, cN, base_elev) for f in w_faces_enz]
        r_rtd = [enz_to_rtd(f, cE, cN, base_elev) for f in r_faces_enz]
        fl_rtd = [enz_to_rtd(f, cE, cN, base_elev) for f in fl_faces_enz]
        s_rtd = [enz_to_rtd(f, cE, cN, base_elev) for f in s_faces_enz]

        solid_tris = np.concatenate([triangulate_polygon_3d(f) for f in s_rtd], axis=0) if s_rtd else None
        all_rtd_pts = np.vstack(w_rtd + r_rtd + fl_rtd)
        bldg_center = all_rtd_pts.mean(axis=0)
        bmin = all_rtd_pts.min(axis=0)
        bmax = all_rtd_pts.max(axis=0)
        box_center = (bmin + bmax) * 0.5

        tx = max(0, min(BUILDING_TILE_GRID - 1, int(math.floor((float(box_center[0]) + HALF_EXTENT_M) / BUILDING_TILE_SIZE_M))))
        tz = max(0, min(BUILDING_TILE_GRID - 1, int(math.floor((float(box_center[2]) + HALF_EXTENT_M) / BUILDING_TILE_SIZE_M))))
        tkey = (tx, tz)
        tile_bldg_counts[tkey] += 1

        w_oriented = orient_faces_outward(w_rtd, solid_tris, "Wall", bldg_center)
        r_oriented = orient_faces_outward(r_rtd, solid_tris, "Roof", bldg_center)
        fl_oriented = orient_faces_outward(fl_rtd, solid_tris, "Floor", bldg_center)

        arch_style = classify_building(objektart, name, all_enz, r_oriented)
        wall_mat = {"fortress": "wall_fortress", "industrial": "wall_industrial", "residential": "wall_plaster"}[arch_style]
        roof_mat = {"fortress": "roof_fortress", "industrial": "roof_industrial", "residential": "roof_terracotta"}[arch_style]

        wall_tris = np.concatenate([triangulate_polygon_3d(f) for f in w_oriented], axis=0) if w_oriented else np.zeros((0, 3, 3))
        roof_tris = np.concatenate([triangulate_polygon_3d(f) for f in r_oriented], axis=0) if r_oriented else np.zeros((0, 3, 3))

        min_bldg_y = float(all_rtd_pts[:, 1].min())
        max_bldg_y = float(all_rtd_pts[:, 1].max())
        skirt_tol = 0.35 if arch_style == "fortress" else 0.85
        skirt_tris_simp = build_foundation_skirt_tris(wall_tris, fl_oriented, hm, min_bldg_y, simplify_tol=skirt_tol)
        in_core = (arch_style == "fortress") or (math.hypot(float(box_center[0]), float(box_center[2])) < 680.0)

        prep = prepare_lod1_building(u, arch_style, objektart, in_core, w_oriented, r_oriented, wall_tris, roof_tris, skirt_tris_simp)
        tile_lod1_prepared[tkey].append(prep)

        # Clean coplanar LOD2 hull (walls + roofs + simplified foundation skirt; omits buried downward floor caps)
        clean_walls = prep[7]
        clean_roofs = prep[8]
        clean_skirts = prep[9]

        # Footprint triangles for terrain_surface.png plaza masks
        if clean_roofs:
            if arch_style == "fortress":
                fp_fort_tris.extend(clean_roofs)
            elif arch_style == "industrial":
                fp_ind_tris.extend(clean_roofs)
            else:
                fp_res_tris.extend(clean_roofs)

        if clean_walls:
            tile_lod2_mats[tkey][wall_mat].extend(clean_walls)
            tile_col_tris[tkey].extend(clean_walls)
        if clean_roofs:
            tile_lod2_mats[tkey][roof_mat].extend(clean_roofs)
            tile_col_tris[tkey].extend(clean_roofs)
        if clean_skirts:
            tile_lod2_mats[tkey]["foundation_stone"].extend(clean_skirts)

        manifest_entries.append(
            {
                "id": bid,
                "uuid": u,
                "name": name,
                "class": objektart,
                "archStyle": arch_style,
                "tile": [tx, tz],
                "center": [round(float(v), 3) for v in box_center],
                "size": [round(float(v), 3) for v in (bmax - bmin)],
                "groundY": round(min_bldg_y, 3),
                "roofY": round(max_bldg_y, 3),
                "wallCount": int(len(clean_walls)),
                "roofCount": int(len(clean_roofs)),
            }
        )

    # Bake 4096x4096 terrain_surface.png albedo + 2048x2048 terrain_surface_mask.png
    print(f"[Sion Baker] Synthesizing {SURFACE_TEX_RES}x{SURFACE_TEX_RES} terrain_surface.png + {SURFACE_MASK_RES}x{SURFACE_MASK_RES} terrain_surface_mask.png...")
    tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"
    surf_png, mask_png = build_terrain_surface_texture(
        surf_dem_asl, base_elev, wms_masks, fp_res_tris, fp_ind_tris, fp_fort_tris,
        tlm_gdb=tlm_gdb, center_e=cE, center_n=cN,
    )
    surf_path = out_dir / "terrain_surface.png"
    surf_path.write_bytes(surf_png)
    mask_path = out_dir / "terrain_surface_mask.png"
    mask_path.write_bytes(mask_png)
    print(f"  terrain_surface.png: {len(surf_png):,} bytes ({len(surf_png)/1e6:.2f} MB)")
    print(f"  terrain_surface_mask.png: {len(mask_png):,} bytes ({len(mask_png)/1e6:.2f} MB)")
    if len(surf_png) >= MAX_SURFACE_PNG_BYTES:
        raise RuntimeError(f"terrain_surface.png exceeded budget: {len(surf_png)} bytes")

    # Export per-tile LOD2 GLBs & RCOL v1 collision bins
    non_empty_tiles = sorted(tile_bldg_counts.keys())
    tile_stats: dict[tuple[int, int], dict] = {}
    total_lod2_tris = 0
    total_lod2_bytes = 0
    total_col_tris = 0
    total_col_bytes = 0

    for tkey in non_empty_tiles:
        tx, tz = tkey
        lod2_path = tiles_dir / f"lod2_{tx}_{tz}.glb"
        col_path = tiles_dir / f"col_{tx}_{tz}.bin"
        l2_tris, l2_bytes = export_glb(tile_lod2_mats[tkey], lod2_path, f"Sion_LOD2_{tx}_{tz}")
        c_verts, c_tris, c_bytes, bmin, bmax = export_collision_bin(tile_col_tris[tkey], col_path, tx, tz)
        total_lod2_tris += l2_tris
        total_lod2_bytes += l2_bytes
        total_col_tris += c_tris
        total_col_bytes += c_bytes
        tile_cx = -HALF_EXTENT_M + (tx + 0.5) * BUILDING_TILE_SIZE_M
        tile_cz = -HALF_EXTENT_M + (tz + 0.5) * BUILDING_TILE_SIZE_M
        tile_stats[tkey] = {
            "tx": tx,
            "tz": tz,
            "lod2": f"tiles/lod2_{tx}_{tz}.glb",
            "lod1": f"tiles/lod1_{tx}_{tz}.glb",
            "collision": f"tiles/col_{tx}_{tz}.bin",
            "buildingCount": int(tile_bldg_counts[tkey]),
            "lod2Tris": int(l2_tris),
            "lod2Bytes": int(l2_bytes),
            "colVerts": int(c_verts),
            "colTris": int(c_tris),
            "colBytes": int(c_bytes),
            "center": [round(tile_cx, 2), 0.0, round(tile_cz, 2)],
            "boundsMin": bmin,
            "boundsMax": bmax,
        }

    print(
        f"[Sion Baker] Exported {len(non_empty_tiles)}/{TILE_GRID*TILE_GRID} non-empty LOD2+COL tiles: "
        f"LOD2={total_lod2_tris:,} tris ({total_lod2_bytes/1e6:.2f} MB), "
        f"COL={total_col_tris:,} tris ({total_col_bytes/1e6:.2f} MB)"
    )

    # Adaptive procedural LOD1 across all tiles so combined GLB footprint stays strictly < 28 MB
    bay_scale = 1.0
    all_preps = [p for tkey in non_empty_tiles for p in tile_lod1_prepared[tkey]]
    for attempt in range(16):
        est_tris = 0
        for prep in all_preps:
            per_mat = generate_lod1_building(prep, bay_scale=bay_scale)
            est_tris += sum(len(v) for v in per_mat.values())
        print(f"  LOD1 global pass (bay_scale={bay_scale:.2f}): {est_tris:,} raw tris")
        if est_tris <= MAX_LOD1_TRIS:
            break
        bay_scale *= max(1.16, math.sqrt(est_tris / (MAX_LOD1_TRIS * 0.90)))

    total_lod1_tris = 0
    total_lod1_bytes = 0
    for tkey in non_empty_tiles:
        tx, tz = tkey
        t_mats: dict[str, list[np.ndarray]] = defaultdict(list)
        for prep in tile_lod1_prepared[tkey]:
            per_mat = generate_lod1_building(prep, bay_scale=bay_scale)
            for mk, tlist in per_mat.items():
                t_mats[mk].extend(tlist)
        lod1_path = tiles_dir / f"lod1_{tx}_{tz}.glb"
        l1_tris, l1_bytes = export_glb(t_mats, lod1_path, f"Sion_LOD1_{tx}_{tz}")
        total_lod1_tris += l1_tris
        total_lod1_bytes += l1_bytes
        tile_stats[tkey]["lod1Tris"] = int(l1_tris)
        tile_stats[tkey]["lod1Bytes"] = int(l1_bytes)

    print(
        f"[Sion Baker] Exported {len(non_empty_tiles)} LOD1 tiles (bay_scale={bay_scale:.2f}): "
        f"{total_lod1_tris:,} tris ({total_lod1_bytes/1e6:.2f} MB)"
    )

    manifest = {
        "map": "sion",
        "coordinateSystem": "rusttodust_arena_gltf",
        "attribution": "Federal Office of Topography swisstopo",
        "sizeMeters": ARENA_SIZE_M,
        "tileGrid": BUILDING_TILE_GRID,
        "tileSizeMeters": BUILDING_TILE_SIZE_M,
        "count": len(manifest_entries),
        "classes": dict(class_counts.most_common()),
        "buildings": manifest_entries,
    }
    manifest_path = out_dir / "buildings_manifest.json"
    manifest_path.write_text(json.dumps(manifest, separators=(",", ":"), ensure_ascii=False), encoding="utf-8")

    cga_fingerprint, cga_tiles, cga_raw_roof_b64 = bake_cga_city(all_records, hm, out_dir, tiles_dir, cE, cN, base_elev, e0, n0, e1, n1, cache_dir=cache_dir)

    meta = {
        "name": "Sion, Valais, Switzerland",
        "attribution": "Federal Office of Topography swisstopo",
        "sources": [
            "ch.swisstopo.swissalti3d (0.5m DTM, Open Government Data)",
            "ch.swisstopo.swissbuildings3d_3_0 (LOD2 3D Buildings, Open Government Data)",
        ],
        "stacItems": stac_ids,
        "demAssetHash": dem_hash,
        "crs": "EPSG:2056",
        "originE": e0,
        "originN": n0,
        "centerE": cE,
        "centerN": cN,
        "baseElevationM": base_elev,
        "minY": round(min_y, 3),
        "maxY": round(max_y, 3),
        "reliefM": round(max_y - min_y, 3),
        "sizeMeters": ARENA_SIZE_M,
        "tileGrid": TILE_GRID,
        "tileSizeMeters": TILE_SIZE_M,
        "buildingTileGrid": BUILDING_TILE_GRID,
        "buildingTileSizeMeters": BUILDING_TILE_SIZE_M,
        "gridRes": GRID_RES,
        "cellSizeMeters": CELL_SIZE_M,
        "heightmapFile": "heightmap_05m.u16z",
        "heightmapFormat": "rdhm_v2_u16_zigzag_zlib",
        "heightmapMinY": hm_min_y,
        "heightmapScale": hm_scale,
        "surfaceTexture": "terrain_surface.png",
        "surfaceTextureSize": SURFACE_TEX_RES,
        "surfaceTextureFormat": "png_rgb_north_to_south_west_to_east",
        "surfaceMaskTexture": "terrain_surface_mask.png",
        "surfaceMaskTextureSize": SURFACE_MASK_RES,
        "surfaceMaskFormat": "png_rgba_rock_grass_asphalt_water",
        "collisionFormat": {
            "magic": "RCOL",
            "version": 1,
            "headerBytes": 48,
            "headerLayout": "magic[4], uint32 version, int32 tx, int32 tz, uint32 vertexCount, uint32 indexCount, float32[3] boundsMin, float32[3] boundsMax",
            "vertexLayout": "float32[vertexCount * 3] (X, Y, Z in arena glTF space)",
            "indexLayout": "int32[indexCount] (CCW outward triangles)",
        },
        "rowOrder": "north_to_south_z_neg_to_pos",
        "colOrder": "west_to_east_x_neg_to_pos",
        "coordinateTransform": {
            "X": "E - centerE (East = +X)",
            "Y": "Z_asl - baseElevationM (Up = +Y)",
            "Z": "-(N - centerN) (North = -Z)",
        },
        "tileCount": len(non_empty_tiles),
        "tiles": [tile_stats[k] for k in non_empty_tiles],
        "cgaCatalogFile": "buildings_cga.bin",
        "cgaAssetFingerprint": f"rcga:{cga_fingerprint}",
        "cgaRawRoofYB64": cga_raw_roof_b64,
        "cgaTileGrid": TILE_GRID,
        "cgaTileSizeMeters": TILE_SIZE_M,
        "rcgaFormat": {
            "magic": "RCGA",
            "version": 1,
            "vertexStrideBytes": 16,
            "vertexLayout": "int16[3] qpos, int8[2] octNormal, uint16[2] uv, uint8[4] color0(ZoneIndex, MaterialPaletteId, EdgeWearAO, BldgLocalSlot)",
            "uvScale": 1.0 / cga_builder.UV_QUANT_SCALE,
        },
        "cgaTileCount": len(cga_tiles),
        "cgaTiles": cga_tiles,
    }
    outer_meta = bake_outer_terrain(out_dir, cache_dir, cE, cN, base_elev, hm)
    meta_path = out_dir / "metadata.json"
    existing_full_meta = json.loads(meta_path.read_text(encoding="utf-8")) if meta_path.exists() else {}
    existing_full_meta.update(meta)
    existing_full_meta.update(outer_meta)
    meta_path.write_text(json.dumps(existing_full_meta, indent=2), encoding="utf-8")

    combined_glb_bytes = total_lod1_bytes + total_lod2_bytes
    total_assets_bytes = sum(p.stat().st_size for p in out_dir.rglob("*") if p.is_file())
    print(
        f"[Sion Baker] Summary: {len(manifest_entries)} buildings across {len(non_empty_tiles)} tiles | "
        f"LOD1+LOD2 GLBs = {combined_glb_bytes/1e6:.2f} MB (< 28 MB limit) | "
        f"Total assets/maps/sion = {total_assets_bytes/1048576:.2f} MiB (<= {MAX_TOTAL_ASSETS_BYTES/1048576:.0f} MiB limit)"
    )
    if combined_glb_bytes >= MAX_TILES_GLB_BYTES:
        raise RuntimeError(f"Combined tile GLB budget exceeded: {combined_glb_bytes} bytes >= {MAX_TILES_GLB_BYTES}")
    if total_assets_bytes >= MAX_TOTAL_ASSETS_BYTES:
        raise RuntimeError(f"Total asset budget exceeded: {total_assets_bytes} bytes >= {MAX_TOTAL_ASSETS_BYTES}")


if __name__ == "__main__":
    main()
