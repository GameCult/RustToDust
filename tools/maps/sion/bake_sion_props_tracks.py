#!/usr/bin/env python3
"""
Standalone RDTK v1 (tracks_sion.rdtk) & RDPR v1 (props_sion.rdpr) baker for Sion.

Split cleanly from the planar street deck baker (`bake_sion_streets_planar.py`)
so street geometry and hillside track/prop placement evolve independently.
"""

from __future__ import annotations

import argparse
import json
import math
import os
from pathlib import Path
import struct
import sys
import zlib

import numpy as np
import pyogrio
import pyogrio.raw
import shapely
from shapely import affinity, box as shp_box, wkb as shp_wkb
from shapely.geometry import LineString, Point, Polygon
from shapely.strtree import STRtree

sys.path.insert(0, str(Path(__file__).resolve().parent))
import bake_sion  # noqa: E402
import sion_overrides  # noqa: E402
from bake_sion_streets_planar import ROAD_SPECS, _is_old_town_xz, _iter_lines, _iter_polys  # noqa: E402

ARENA_SIZE_M = bake_sion.ARENA_SIZE_M
HALF_EXTENT_M = bake_sion.HALF_EXTENT_M
TILE_GRID = bake_sion.TILE_GRID
TILE_SIZE_M = bake_sion.TILE_SIZE_M

# RDPR propKind enum (matches C# SionPropCatalog + WorldPropRenderer)
PROP_VINE_TRELLIS_4M = 0
PROP_LA_POSTE_MAILBOX = 1
PROP_POSTAUTO_SHELTER = 2
PROP_STREET_LANTERN = 3
PROP_VALAIS_FLAG_13 = 4
PROP_SION_FLAG_2 = 5


def _sample_hm_scalar(hm: np.ndarray, x: float, z: float) -> float:
    return float(bake_sion.sample_heightmap(hm, np.array([x]), np.array([z]))[0])


def _load_rstr_deck_tiles(rstr_path: Path) -> dict[tuple[int, int], tuple[np.ndarray, np.ndarray, np.ndarray]]:
    """Decode non-curb horizontal RSTR deck triangles per tile for exact prop ground snapping."""
    out: dict[tuple[int, int], tuple[np.ndarray, np.ndarray, np.ndarray]] = {}
    if not rstr_path.exists():
        return out
    raw = rstr_path.read_bytes()
    magic, ver, tgrid = struct.unpack_from("<4sII", raw, 0)
    if magic != b"RSTR" or ver != 1 or tgrid != TILE_GRID:
        return out
    vdtype = np.dtype({
        "names": ["qx", "qy", "qz", "nx", "ny", "qu", "qv", "c0", "c1", "c2", "c3"],
        "formats": ["<i2", "<i2", "<i2", "i1", "i1", "<i2", "<i2", "u1", "u1", "u1", "u1"],
        "itemsize": 16,
    })
    for tz in range(TILE_GRID):
        for tx in range(TILE_GRID):
            off, clen, ulen, rv, ri, cv, ci = struct.unpack_from("<7I", raw, 40 + (tz * TILE_GRID + tx) * 28)
            if clen == 0 or ri < 3:
                continue
            payload = zlib.decompress(raw[off : off + clen])
            origin = np.frombuffer(payload, dtype="<f4", count=3, offset=0).astype(np.float64)
            scale = np.frombuffer(payload, dtype="<f4", count=3, offset=12).astype(np.float64)
            rverts = np.frombuffer(payload, dtype=vdtype, count=rv, offset=24)
            ridx = np.frombuffer(payload, dtype="<u2", count=ri, offset=24 + rv * 16).reshape(-1, 3)
            # Exclude vertical curb/retaining wall faces (surf==3) and outer skirts (feat & 0x40)
            c0 = rverts["c0"][ridx[:, 0]]
            c1 = rverts["c1"][ridx[:, 0]]
            keep = (c0 != 3) & ((c1 & 0x40) == 0)
            if not np.any(keep):
                continue
            ridx = ridx[keep]
            pos = origin[None, :] + np.stack([rverts["qx"], rverts["qy"], rverts["qz"]], axis=1).astype(np.float64) * scale[None, :]
            tris = pos[ridx]
            out[(tx, tz)] = (tris[:, 0], tris[:, 1], tris[:, 2])
    return out


def _sample_deck_or_ground_y(
    x: float,
    z: float,
    hm: np.ndarray,
    rstr_decks: dict[tuple[int, int], tuple[np.ndarray, np.ndarray, np.ndarray]],
    deck_mask: np.ndarray | None,
    h_urban: np.ndarray | None,
) -> float:
    """Sample exact RSTR deck surface height when on an urban deck, falling back to h_urban_05m then DEM."""
    tx = max(0, min(TILE_GRID - 1, int(math.floor((x + HALF_EXTENT_M) / TILE_SIZE_M))))
    tz = max(0, min(TILE_GRID - 1, int(math.floor((z + HALF_EXTENT_M) / TILE_SIZE_M))))
    tile = rstr_decks.get((tx, tz))
    if tile is not None:
        a, b, c = tile
        mnx = np.minimum(np.minimum(a[:, 0], b[:, 0]), c[:, 0])
        mxx = np.maximum(np.maximum(a[:, 0], b[:, 0]), c[:, 0])
        mnz = np.minimum(np.minimum(a[:, 2], b[:, 2]), c[:, 2])
        mxz = np.maximum(np.maximum(a[:, 2], b[:, 2]), c[:, 2])
        cand = (mnx <= x) & (x <= mxx) & (mnz <= z) & (z <= mxz)
        if np.any(cand):
            ac, bc, cc = a[cand], b[cand], c[cand]
            v0x, v0z = bc[:, 0] - ac[:, 0], bc[:, 2] - ac[:, 2]
            v1x, v1z = cc[:, 0] - ac[:, 0], cc[:, 2] - ac[:, 2]
            den = v0x * v1z - v0z * v1x
            ok = np.abs(den) > 1e-6
            if np.any(ok):
                dx, dz = x - ac[ok, 0], z - ac[ok, 2]
                inv_d = 1.0 / den[ok]
                u = (dx * v1z[ok] - dz * v1x[ok]) * inv_d
                v = (v0x[ok] * dz - v0z[ok] * dx) * inv_d
                ins = (u >= -1e-4) & (v >= -1e-4) & (u + v <= 1.0 + 1e-4)
                if np.any(ins):
                    ys = ac[ok, 1][ins] + u[ins] * (bc[ok, 1][ins] - ac[ok, 1][ins]) + v[ins] * (cc[ok, 1][ins] - ac[ok, 1][ins])
                    return float(np.max(ys))
    if deck_mask is not None and h_urban is not None:
        ix = max(0, min(deck_mask.shape[1] - 1, int((x + HALF_EXTENT_M) * 2.0)))
        iz = max(0, min(deck_mask.shape[0] - 1, int((z + HALF_EXTENT_M) * 2.0)))
        if bool(deck_mask[iz, ix]):
            return float(h_urban[iz, ix])
    return _sample_hm_scalar(hm, x, z)


def _resample_polyline(pts: np.ndarray, max_step: float) -> np.ndarray:
    if len(pts) < 2:
        return pts
    out = [pts[0]]
    for i in range(len(pts) - 1):
        a, b = pts[i], pts[i + 1]
        d = float(np.hypot(b[0] - a[0], b[1] - a[1]))
        if d < 1e-4:
            continue
        n = max(1, int(math.ceil(d / max_step)))
        for k in range(1, n + 1):
            out.append(a + (b - a) * (k / n))
    return np.asarray(out, dtype=np.float64)


def _read_cga_landmarks(cga_bin_path: Path):
    raw = cga_bin_path.read_bytes()
    magic, ver, bldg_cnt, zone_cnt, _ = struct.unpack_from("<4sIIII", raw, 0)
    assert magic == b"RCGB" and ver in (1, 2)
    body = zlib.decompress(raw[64:])
    str_off = bldg_cnt * 64 + zone_cnt * 44
    str_len = struct.unpack_from("<I", body, str_off)[0]
    str_bytes = body[str_off + 4 : str_off + 4 + str_len]

    landmarks: dict[str, tuple[float, float, float, float, float, float]] = {}
    padded_boxes: list[Polygon] = []
    raw_boxes: list[Polygon] = []
    for i in range(bldg_cnt):
        off = i * 64
        bmin = struct.unpack_from("<3f", body, off + 16)
        bmax = struct.unpack_from("<3f", body, off + 28)
        noff, nlen = struct.unpack_from("<IH", body, off + 56)
        name = str_bytes[noff : noff + nlen].decode("utf-8", "replace") if noff != 0xFFFFFFFF else ""
        if name:
            landmarks[name] = (*bmin, *bmax)
        if not name.startswith("Pont de Chandoline"):
            padded_boxes.append(shp_box(bmin[0] - 0.5, bmin[2] - 0.5, bmax[0] + 0.5, bmax[2] + 0.5))
            raw_boxes.append(shp_box(bmin[0], bmin[2], bmax[0], bmax[2]))
    return landmarks, padded_boxes, raw_boxes


def _rcga_mesh_top_at(out_dir: Path, fx: float, fz: float) -> float:
    tx_f = max(0, min(TILE_GRID - 1, int(math.floor((fx + HALF_EXTENT_M) / TILE_SIZE_M))))
    tz_f = max(0, min(TILE_GRID - 1, int(math.floor((fz + HALF_EXTENT_M) / TILE_SIZE_M))))
    rpath = out_dir / "tiles" / f"city_{tx_f}_{tz_f}.rcga"
    if not rpath.exists():
        raise RuntimeError(f"Missing RCGA tile {rpath.name} for hero flag at ({fx:.2f}, {fz:.2f})")
    rdata = rpath.read_bytes()
    rpayload = zlib.decompress(rdata[24:])
    rb_cnt = struct.unpack_from("<I", rdata, 16)[0]
    ro = 0
    hdrs = []
    tot_s = 0
    for _ in range(rb_cnt):
        h = struct.unpack_from("<HBB3f3fII", rpayload, ro)
        ro += 36
        hdrs.append(h)
        tot_s += h[1]
    shs = [struct.unpack_from("<4I", rpayload, ro + i * 16) for i in range(tot_s)]
    ro += tot_s * 16
    sp = 0
    best_y: float | None = None
    for h in hdrs:
        zc = h[1]
        orig = np.array(h[3:6], dtype=np.float64)
        sc = np.array(h[6:9], dtype=np.float64)
        for _zi in range(zc):
            rv_c, ri_c, cv_c, ci_c = shs[sp]
            sp += 1
            ro += rv_c * 16 + ri_c * 2
            cv = np.frombuffer(rpayload, dtype="<i2", count=cv_c * 8, offset=ro).reshape(cv_c, 8)[:, :3]
            ro += cv_c * 16
            ci = np.frombuffer(rpayload, dtype="<u2", count=ci_c, offset=ro)
            ro += ci_c * 2
            pos = orig[None, :] + cv.astype(np.float64) * sc[None, :]
            if fx < float(pos[:, 0].min()) - 0.05 or fx > float(pos[:, 0].max()) + 0.05:
                continue
            if fz < float(pos[:, 2].min()) - 0.05 or fz > float(pos[:, 2].max()) + 0.05:
                continue
            tris = pos[ci.reshape(-1, 3)]
            a, b, c = tris[:, 0], tris[:, 1], tris[:, 2]
            v0x, v0z = b[:, 0] - a[:, 0], b[:, 2] - a[:, 2]
            v1x, v1z = c[:, 0] - a[:, 0], c[:, 2] - a[:, 2]
            denom = v0x * v1z - v0z * v1x
            valid = np.abs(denom) > 1e-8
            if not np.any(valid):
                continue
            dx, dz = fx - a[valid, 0], fz - a[valid, 2]
            inv_d = 1.0 / denom[valid]
            u = (dx * v1z[valid] - dz * v1x[valid]) * inv_d
            v = (v0x[valid] * dz - v0z[valid] * dx) * inv_d
            inside = (u >= -1e-4) & (v >= -1e-4) & (u + v <= 1.0 + 1e-4)
            if np.any(inside):
                ys = a[valid, 1][inside] + u[inside] * (b[valid, 1][inside] - a[valid, 1][inside]) + v[inside] * (c[valid, 1][inside] - a[valid, 1][inside])
                hy = float(np.max(ys))
                if best_y is None or hy > best_y:
                    best_y = hy
    if best_y is None:
        raise RuntimeError(f"Hero flag at ({fx:.2f}, {fz:.2f}) missed RCGA collision in tile ({tx_f}, {tz_f})")
    return best_y - 0.05


def main() -> None:
    parser = argparse.ArgumentParser(description="Bake Sion tracks_sion.rdtk (RDTK v1) and props_sion.rdpr (RDPR v1).")
    parser.add_argument("--repo-root", default=str(Path(__file__).resolve().parents[3]))
    parser.add_argument("--cache-dir", default=os.path.join(os.environ.get("TEMP", "/tmp"), "sion-cache"))
    args = parser.parse_args()

    repo_root = Path(args.repo_root).resolve()
    rdpr_overrides = sion_overrides.load_prop_overrides(repo_root, layer="rdpr")
    out_dir = repo_root / "assets" / "maps" / "sion"
    cache_dir = Path(args.cache_dir)
    tlm_gdb = cache_dir / "swissTLM3D_2026_LV95_LN02.gdb"

    meta = json.loads((out_dir / "metadata.json").read_text(encoding="utf-8"))
    cE, cN = float(meta["centerE"]), float(meta["centerN"])
    bbox = (cE - HALF_EXTENT_M, cN - HALF_EXTENT_M, cE + HALF_EXTENT_M, cN + HALF_EXTENT_M)
    arena_box = shp_box(-HALF_EXTENT_M, -HALF_EXTENT_M, HALF_EXTENT_M, HALF_EXTENT_M)
    hm = bake_sion.load_heightmap_u16z(out_dir / meta.get("heightmapFile", "heightmap_05m.u16z"))
    rstr_decks = _load_rstr_deck_tiles(out_dir / "streets_sion.rstr")
    cut2_npz = cache_dir / "swisssurface3d" / "cut2_urban_deck_mask.npz"
    deck_mask = h_urban = None
    if cut2_npz.exists():
        _d2 = np.load(cut2_npz)
        deck_mask = _d2["deck_mask"].astype(bool)
        h_urban = _d2["h_urban_05m"].astype(np.float32)

    # Water alpha mask (2048x2048) for water exclusion on civic props
    water_mask = None
    sm_path = out_dir / meta.get("surfaceMaskTexture", "terrain_surface_mask.png")
    if sm_path.exists():
        import imagecodecs as _ic
        sm_img = _ic.imread(str(sm_path))
        if sm_img.ndim == 3 and sm_img.shape[2] >= 4:
            water_mask = sm_img[:, :, 3] >= 64

    def _in_water(x: float, z: float) -> bool:
        if water_mask is None:
            return False
        h_m, w_m = water_mask.shape
        ix = max(0, min(w_m - 1, int((x + HALF_EXTENT_M) / ARENA_SIZE_M * w_m)))
        iz = max(0, min(h_m - 1, int((z + HALF_EXTENT_M) / ARENA_SIZE_M * h_m)))
        return bool(water_mask[iz, ix])

    def _prop_y(x: float, z: float) -> float:
        return _sample_deck_or_ground_y(x, z, hm, rstr_decks, deck_mask, h_urban)

    landmarks, bldg_boxes, raw_bldg_boxes = _read_cga_landmarks(out_dir / "buildings_cga.bin")
    bldg_tree = STRtree(bldg_boxes)
    raw_bldg_tree = STRtree(raw_bldg_boxes)

    # Vineyards
    m_na, _, wkb_na, tbl_na = pyogrio.raw.read(str(tlm_gdb), layer="TLM_NUTZUNGSAREAL", bbox=bbox, columns=["OBJEKTART"])
    io_na = list(m_na["fields"]).index("OBJEKTART")
    reben_polys: list[Polygon] = []
    for i in range(len(wkb_na)):
        if int(tbl_na[io_na][i]) == 17:
            for sub in _iter_polys(shapely.force_2d(affinity.affine_transform(shp_wkb.loads(wkb_na[i]), [1.0, 0.0, 0.0, -1.0, -cE, cN])).buffer(0).intersection(arena_box)):
                if sub.area > 50.0:
                    reben_polys.append(sub)
    reben_tree = STRtree(reben_polys) if reben_polys else None

    # Bus stops
    m_hs, _, wkb_hs, tbl_hs = pyogrio.raw.read(str(tlm_gdb), layer="TLM_HALTESTELLE", bbox=bbox, columns=["OBJEKTART", "NAME"])
    io_hs = list(m_hs["fields"]).index("OBJEKTART")
    bus_stops: list[tuple[float, float]] = []
    for i in range(len(wkb_hs)):
        pt = shapely.force_2d(shp_wkb.loads(wkb_hs[i]))
        x, z = float(pt.x - cE), float(-(pt.y - cN))
        if abs(x) <= HALF_EXTENT_M - 4.0 and abs(z) <= HALF_EXTENT_M - 4.0 and int(tbl_hs[io_hs][i]) == 1:
            bus_stops.append((x, z))

    # Roads for track brushes & clearance
    m_st, _, wkb_st, tbl_st = pyogrio.raw.read(
        str(tlm_gdb), layer="TLM_STRASSE", bbox=bbox,
        columns=["OBJEKTART", "KUNSTBAUTE", "BELAGSART", "STRASSENNAME", "NAME"],
    )
    fs = list(m_st["fields"])
    io_st, ik_st, ib_st, isn_st, in_st = (fs.index(c) for c in ("OBJEKTART", "KUNSTBAUTE", "BELAGSART", "STRASSENNAME", "NAME"))
    track_records: list[tuple[int, int, np.ndarray]] = []
    road_track_geoms: list[LineString] = []
    road_carriageway_geoms: list[tuple[LineString, float, float]] = []
    lantern_candidates: list[tuple[float, float, float, float]] = []
    mailbox_candidates: list[tuple[float, float, float, float]] = []

    for i in range(len(wkb_st)):
        obj, kun, bel = int(tbl_st[io_st][i]), int(tbl_st[ik_st][i]), int(tbl_st[ib_st][i])
        name = str(tbl_st[isn_st][i] or tbl_st[in_st][i] or "")
        if kun == 1000 or kun == 900:
            continue
        is_bridge = 200 <= kun <= 600
        g = shp_wkb.loads(wkb_st[i])
        for seg in _iter_lines(shapely.force_2d(affinity.affine_transform(g, [1.0, 0.0, 0.0, -1.0, -cE, cN])).intersection(arena_box)):
            if seg.length < 1.5:
                continue
            hw = ROAD_SPECS[obj][0] if obj in ROAD_SPECS else 1.5
            sw = ROAD_SPECS[obj][1] if obj in ROAD_SPECS else 0.0
            road_track_geoms.append(seg)
            road_carriageway_geoms.append((seg, hw, sw))
            mid_pt = seg.interpolate(0.5, normalized=True)
            ot = _is_old_town_xz(float(mid_pt.x), float(mid_pt.y), name)
            if not is_bridge and bel == 200 and not ot:
                track_records.append((obj, bel, np.asarray(seg.coords, dtype=np.float64)))
            elif not is_bridge and obj in (15, 16) and not ot:
                my = _sample_hm_scalar(hm, float(mid_pt.x), float(mid_pt.y))
                in_reben = bool(reben_tree is not None and any(reben_polys[int(idx)].contains(mid_pt) for idx in reben_tree.query(mid_pt)))
                if in_reben or my > 14.0:
                    track_records.append((obj, bel, np.asarray(seg.coords, dtype=np.float64)))
            elif not is_bridge and bel == 100 and obj in (8, 20, 9) and seg.length >= 26.0:
                s_l = 12.0
                while s_l < seg.length - 8.0:
                    p = seg.interpolate(s_l)
                    pa = seg.interpolate(max(0.0, s_l - 0.5))
                    pb = seg.interpolate(min(seg.length, s_l + 0.5))
                    dx, dz = float(pb.x - pa.x), float(pb.y - pa.y)
                    dl = max(1e-6, math.hypot(dx, dz))
                    nx, nz = -dz / dl, dx / dl
                    off = hw + max(0.5, 0.5 * sw)
                    lx, lz = float(p.x + nx * off), float(p.y + nz * off)
                    pt_l = Point(lx, lz)
                    if not any(bldg_boxes[int(bi)].contains(pt_l) for bi in bldg_tree.query(pt_l)) and not _in_water(lx, lz):
                        yaw = math.atan2(-nx, -nz)
                        lantern_candidates.append((lx, 0.0, lz, yaw))
                        if len(mailbox_candidates) < 60 and int(s_l) % 100 < 20:
                            mailbox_candidates.append((lx, 0.0, lz, yaw))
                    s_l += 28.0

    # Export RDTK v1
    rdtk_recs = bytearray()
    track_count = 0
    for obj, bel, coords in track_records:
        sc = np.asarray(LineString(coords).simplify(1.2, preserve_topology=True).coords, dtype=np.float64)
        pts = _resample_polyline(sc, 16.0)
        if len(pts) < 2:
            continue
        if bel == 200:
            half_w = 2.45 if obj in (10, 11) else (1.95 if obj == 15 else 1.55)
            col_r, col_g, col_b, rough, grade_w = 0.50, 0.43, 0.34, 0.94, 0.90
        else:
            half_w = 1.65 if obj == 15 else 1.35
            col_r, col_g, col_b, rough, grade_w = 0.58, 0.55, 0.50, 0.88, 0.85
        for i in range(len(pts) - 1):
            p0, p1 = pts[i], pts[i + 1]
            dx, dz = float(p1[0] - p0[0]), float(p1[1] - p0[1])
            seg_l = math.hypot(dx, dz)
            if seg_l < 0.8:
                continue
            cx, cz = 0.5 * float(p0[0] + p1[0]), 0.5 * float(p0[1] + p1[1])
            if abs(cx) > HALF_EXTENT_M or abs(cz) > HALF_EXTENT_M:
                continue
            rdtk_recs.extend(struct.pack("<11f", cx, cz, math.atan2(dz, dx), 0.5 * seg_l, half_w, 0.04, col_r, col_g, col_b, rough, grade_w))
            track_count += 1
    rdtk_hdr = struct.pack("<4sIIffI", b"RDTK", 1, track_count, 1.85, 0.22, zlib.crc32(rdtk_recs) & 0xFFFFFFFF)
    rdtk_path = out_dir / "tracks_sion.rdtk"
    rdtk_path.write_bytes(rdtk_hdr + bytes(rdtk_recs))
    print(f"[RDTK] {rdtk_path.name}: {rdtk_path.stat().st_size / 1024:.1f} KiB | trackBrushes={track_count:,}")

    # Export RDPR v1
    props: list[tuple[int, int, int, int, float, float, float, float, float]] = []

    def add_prop(kind: int, x: float, y: float, z: float, yaw: float, scale: float = 1.0, vflags: int = 0) -> None:
        if abs(x) >= HALF_EXTENT_M - 1.0 or abs(z) >= HALF_EXTENT_M - 1.0:
            return
        tx = max(0, min(TILE_GRID - 1, int(math.floor((x + HALF_EXTENT_M) / TILE_SIZE_M))))
        tz = max(0, min(TILE_GRID - 1, int(math.floor((z + HALF_EXTENT_M) / TILE_SIZE_M))))
        props.append((kind, tx, tz, vflags & 0xFF, float(x), float(y), float(z), float(yaw), float(scale)))

    road_tree = STRtree(road_track_geoms) if road_track_geoms else None
    union_reben = shapely.unary_union(reben_polys) if reben_polys else Polygon()
    trellis_count = 0
    if not union_reben.is_empty:
        minx, minz, maxx, maxz = union_reben.bounds
        gz, row_i = minz + 3.0, 0
        while gz <= maxz - 3.0:
            gx = minx + (3.0 if (row_i % 2 == 0) else 8.0)
            while gx <= maxx - 2.0:
                pt = Point(gx, gz)
                if union_reben.contains(pt):
                    clear_b = not any(bldg_boxes[int(bi)].distance(pt) < 2.2 for bi in bldg_tree.query(pt.buffer(2.4)))
                    clear_r = road_tree is None or not any(road_track_geoms[int(ri)].distance(pt) < 3.0 for ri in road_tree.query(pt.buffer(3.2)))
                    if clear_b and clear_r:
                        h_c = _sample_hm_scalar(hm, gx, gz)
                        gx_d = _sample_hm_scalar(hm, gx + 1.0, gz) - h_c
                        gz_d = _sample_hm_scalar(hm, gx, gz + 1.0) - h_c
                        slope = math.hypot(gx_d, gz_d)
                        if slope < 0.90:
                            yaw = math.atan2(-gx_d, -gz_d) if slope > 0.04 else 0.35
                            ux, uz = math.cos(yaw), -math.sin(yaw)
                            end_clr = max(abs(h_c - _sample_hm_scalar(hm, gx - 1.85 * ux, gz - 1.85 * uz)),
                                          abs(h_c - _sample_hm_scalar(hm, gx + 1.85 * ux, gz + 1.85 * uz)))
                            t_scale = 1.0 if end_clr <= 0.35 else 0.65
                            if t_scale == 1.0 or max(abs(h_c - _sample_hm_scalar(hm, gx - 1.2 * ux, gz - 1.2 * uz)),
                                                     abs(h_c - _sample_hm_scalar(hm, gx + 1.2 * ux, gz + 1.2 * uz))) <= 0.35:
                                add_prop(PROP_VINE_TRELLIS_4M, gx, h_c, gz, yaw, scale=t_scale, vflags=(trellis_count * 37 + row_i) & 0xFF)
                                trellis_count += 1
                gx += 10.0
            gz += 9.0
            row_i += 1

    cw_tree = STRtree([g for g, _hw, _sw in road_carriageway_geoms]) if road_carriageway_geoms else None
    max_cw_hw = max((hw_v for _g, hw_v, _sw in road_carriageway_geoms), default=6.5)

    def _clear_of_carriageway(geom, extra_pad: float = 0.35) -> bool:
        if cw_tree is None:
            return True
        return not any(
            road_carriageway_geoms[int(ri)][0].distance(geom) < road_carriageway_geoms[int(ri)][1] + extra_pad
            for ri in cw_tree.query(geom.buffer(max_cw_hw + extra_pad + 0.5))
        )

    def _shelter_footprint_poly(bx: float, bz: float, yaw: float) -> Polygon:
        # Rotated PostAutoShelter bounding footprint from WorldPropRenderer.BuildShelterMesh():
        # plinth lx in [-1.69, 1.69], lz in [-0.68, 0.64]; canopy header lz <= +0.85; totem lx <= +2.00.
        cy, sy = math.cos(yaw), math.sin(yaw)
        return Polygon([
            (bx + lx * cy + lz * sy, bz - lx * sy + lz * cy)
            for lx, lz in ((-1.70, -0.70), (2.00, -0.70), (2.00, 0.85), (-1.70, 0.85))
        ])

    def _snap_bus_stop_to_sidewalk(bx: float, bz: float) -> tuple[float, float, float] | None:
        pt_orig = Point(bx, bz)
        if cw_tree is None:
            return None if _in_water(bx, bz) else (bx, bz, 0.0)
        cand_idxs = [int(ri) for ri in cw_tree.query(pt_orig.buffer(25.0))]
        if not cand_idxs:
            if _in_water(bx, bz):
                return None
            sh_poly0 = _shelter_footprint_poly(bx, bz, 0.0)
            return (bx, bz, 0.0) if _clear_of_carriageway(sh_poly0, extra_pad=0.15) else None
        best_ri = min(cand_idxs, key=lambda ri: road_carriageway_geoms[ri][0].distance(pt_orig))
        seg, hw, sw = road_carriageway_geoms[best_ri]
        s_proj = float(seg.project(pt_orig))
        p_proj = seg.interpolate(s_proj)
        pa = seg.interpolate(max(0.0, s_proj - 0.5))
        pb = seg.interpolate(min(seg.length, s_proj + 0.5))
        dx, dz = float(pb.x - pa.x), float(pb.y - pa.y)
        dl = max(1e-6, math.hypot(dx, dz))
        nx0, nz0 = -dz / dl, dx / dl
        pref_side = 1.0 if ((bx - float(p_proj.x)) * nx0 + (bz - float(p_proj.y)) * nz0) >= 0.0 else -1.0
        off_base = hw + max(1.05, 0.5 * sw)

        for ds in (0.0, 3.0, -3.0, 6.0, -6.0, 9.0, -9.0):
            s_cur = max(0.5, min(max(0.5, seg.length - 0.5), s_proj + ds))
            pc = seg.interpolate(s_cur)
            pa_c = seg.interpolate(max(0.0, s_cur - 0.5))
            pb_c = seg.interpolate(min(seg.length, s_cur + 0.5))
            cdx, cdz = float(pb_c.x - pa_c.x), float(pb_c.y - pa_c.y)
            cdl = max(1e-6, math.hypot(cdx, cdz))
            nx_c, nz_c = -cdz / cdl, cdx / cdl
            for side in (pref_side, -pref_side):
                for pad_extra in (0.0, 0.35, 0.75, 1.25, 1.85):
                    off = off_base + pad_extra
                    sx = float(pc.x) + side * nx_c * off
                    sz = float(pc.y) + side * nz_c * off
                    if abs(sx) >= HALF_EXTENT_M - 1.0 or abs(sz) >= HALF_EXTENT_M - 1.0:
                        continue
                    if _in_water(sx, sz):
                        continue
                    yaw = math.atan2(-side * nx_c, -side * nz_c)
                    sh_poly = _shelter_footprint_poly(sx, sz, yaw)
                    pt_c = Point(sx, sz)
                    if any(raw_bldg_boxes[int(bi)].distance(pt_c) < 0.65 for bi in raw_bldg_tree.query(pt_c.buffer(0.75))):
                        continue
                    if not _clear_of_carriageway(sh_poly, extra_pad=0.15):
                        continue
                    return sx, sz, yaw
        return None

    shelters_emitted = 0
    for bx, bz in bus_stops:
        snapped = _snap_bus_stop_to_sidewalk(bx, bz)
        if snapped is None:
            continue
        sx, sz, syaw = snapped
        if not _clear_of_carriageway(_shelter_footprint_poly(sx, sz, syaw), extra_pad=0.15):
            raise RuntimeError(f"PostAutoShelter at ({sx:.2f}, {sz:.2f}) overlaps carriageway!")
        add_prop(PROP_POSTAUTO_SHELTER, sx, _prop_y(sx, sz), sz, syaw, 1.0)
        shelters_emitted += 1
    mb_kept = 0
    for mx, _my, mz, yaw in mailbox_candidates:
        if mb_kept >= 55:
            break
        pt_m = Point(mx, mz)
        if _in_water(mx, mz) or not _clear_of_carriageway(pt_m, extra_pad=0.25):
            continue
        add_prop(PROP_LA_POSTE_MAILBOX, mx, _prop_y(mx, mz), mz, yaw, 1.0)
        mb_kept += 1
    for i, (lx, _ly, lz, yaw) in enumerate(lantern_candidates):
        if len(lantern_candidates) > 880 and (i % 5 == 4):
            continue
        pt_l = Point(lx, lz)
        if _in_water(lx, lz) or not _clear_of_carriageway(pt_l, extra_pad=0.20):
            continue
        add_prop(PROP_STREET_LANTERN, lx, _prop_y(lx, lz), lz, yaw, 1.0)

    def _find_open_spot(cx: float, cz: float) -> tuple[float, float, float]:
        for rad in (0.0, 2.0, 4.0, 6.0, 8.0, 10.0, 12.0, 15.0, 18.0):
            angs = (0.0,) if rad == 0.0 else tuple(k * math.pi / 8.0 for k in range(16))
            for ang in angs:
                cand_x, cand_z = cx + rad * math.cos(ang), cz + rad * math.sin(ang)
                cpt = Point(cand_x, cand_z)
                if _in_water(cand_x, cand_z):
                    continue
                if any(raw_bldg_boxes[int(bi)].distance(cpt) < 1.1 for bi in raw_bldg_tree.query(cpt.buffer(1.1))):
                    continue
                if cw_tree is not None and any(road_carriageway_geoms[int(ri)][0].distance(cpt) < road_carriageway_geoms[int(ri)][1] + 0.85 for ri in cw_tree.query(cpt.buffer(7.5))):
                    continue
                return cand_x, _prop_y(cand_x, cand_z), cand_z
        return cx, _prop_y(cx, cz), cz

    gb = landmarks["Guérite Brûlefer"]
    for fkind, fx, fy, fz, fyaw, fscale, fvflags in (
        (PROP_VALAIS_FLAG_13, float(gb[0] + 0.32), float(gb[4] - 0.22), float(gb[5] - 0.32), -3.0 * math.pi / 4.0, 1.15, 0x80),
        (PROP_VALAIS_FLAG_13, 349.02, _rcga_mesh_top_at(out_dir, 349.02, -487.97), -487.97, 0.40, 1.35, 0),
        (PROP_SION_FLAG_2,    323.50, _rcga_mesh_top_at(out_dir, 323.50, -524.00), -524.00, 0.20, 1.25, 0),
        (PROP_VALAIS_FLAG_13, 112.64, _rcga_mesh_top_at(out_dir, 112.64, -207.24), -207.24, 0.50, 1.30, 0),
        (PROP_SION_FLAG_2,    142.00, _rcga_mesh_top_at(out_dir, 142.00, -224.00), -224.00, 0.10, 1.20, 0),
        (PROP_SION_FLAG_2,   -161.40, _rcga_mesh_top_at(out_dir, -161.40, -319.90), -319.90, 1.57, 1.15, 0),
        (PROP_VALAIS_FLAG_13, 985.00, _rcga_mesh_top_at(out_dir, 985.00, -115.00), -115.00, 0.55, 1.30, 0),
    ):
        add_prop(fkind, fx, fy, fz, fyaw, scale=fscale, vflags=fvflags)

    for fkind, cx, cz, fyaw, fscale in (
        (PROP_VALAIS_FLAG_13, -179.0, -270.0, 1.57, 1.10),
        (PROP_SION_FLAG_2,    -174.0, -190.0, 1.57, 1.10),
        (PROP_VALAIS_FLAG_13, -345.0, -125.0, 0.00, 1.25),
        (PROP_SION_FLAG_2,    -325.0, -125.0, 0.00, 1.25),
        (PROP_VALAIS_FLAG_13, -282.8,  458.0, 0.00, 1.25),
        (PROP_SION_FLAG_2,    -268.0,  458.0, 0.00, 1.25),
        (PROP_SION_FLAG_2,     -55.0,   15.0, 0.00, 1.15),
    ):
        fx, fy, fz = _find_open_spot(cx, cz)
        add_prop(fkind, fx, fy, fz, fyaw, scale=fscale)

    if rdpr_overrides:
        props = sion_overrides.apply_rdpr_prop_overrides(props, rdpr_overrides, _prop_y, TILE_GRID, HALF_EXTENT_M, TILE_SIZE_M)
        print(f"[RDPR] Applied {len(rdpr_overrides)} RDPR prop override(s) from overrides/props/")

    # Hard invariant: 0 rotated PROP_POSTAUTO_SHELTER footprints overlapping any carriageway polygon
    shelter_cw_overlaps = [
        (px, pz)
        for kind, _tx, _tz, _vf, px, _py, pz, pyaw, _sc in props
        if kind == PROP_POSTAUTO_SHELTER
        and not _clear_of_carriageway(_shelter_footprint_poly(px, pz, pyaw), extra_pad=0.15)
    ]
    if shelter_cw_overlaps:
        raise RuntimeError(
            f"RDPR carriageway invariant FAILED: {len(shelter_cw_overlaps)} PROP_POSTAUTO_SHELTER(s) overlap carriageway: "
            f"{shelter_cw_overlaps[:5]}"
        )
    print(f"[RDPR Verify] PROP_POSTAUTO_SHELTER count={shelters_emitted}, carriageway_overlaps=0")

    prop_buf = bytearray()
    for kind, tx, tz, vflags, px, py, pz, pyaw, pscale in props:
        prop_buf.extend(struct.pack("<4B5f", kind, tx, tz, vflags, px, py, pz, pyaw, pscale))
    comp_props = zlib.compress(bytes(prop_buf), level=9)
    rdpr_hdr = struct.pack("<4sIIIII", b"RDPR", 1, 6, len(props), len(comp_props), zlib.crc32(prop_buf) & 0xFFFFFFFF)
    rdpr_path = out_dir / "props_sion.rdpr"
    rdpr_path.write_bytes(rdpr_hdr + comp_props)
    print(f"[RDPR] {rdpr_path.name}: {rdpr_path.stat().st_size / 1024:.1f} KiB | totalProps={len(props):,} (trellis={trellis_count:,})")


if __name__ == "__main__":
    main()
