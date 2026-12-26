#!/usr/bin/env python3
"""Deterministic curated street-furniture placement generator for Sion (cut-47d).

Validates every placement against:
  1. Baked streets_sion.rstr triangle surface classes (no Asphalt, Rail, or lane markings).
  2. Baked RCGA building triangles (no interior/wall clipping; wall lamps snapped to walls).
  3. Existing props_sion.rdpr placements (no double-stacking on shelters/flags/lanterns).
  4. Pairwise footprint clearances between curated props.

Writes: assets/kits/sion/sion_curated_placements.json
"""

from __future__ import annotations

import json
import math
import pathlib
import struct
import sys
import zlib
from collections import Counter

REPO_ROOT = pathlib.Path(__file__).resolve().parents[4]
sys.path.insert(0, str(REPO_ROOT / "tools" / "maps" / "sion"))
import sion_overrides  # noqa: E402
SION_DIR = REPO_ROOT / "assets" / "maps" / "sion"
TILES_DIR = SION_DIR / "tiles"
KITS_DIR = REPO_ROOT / "assets" / "kits" / "sion"
OUT_JSON = KITS_DIR / "sion_curated_placements.json"

TILE_GRID = 16
TILE_SIZE = 192.0
ARENA_HALF = 1536.0

SURF_ASPHALT = 0
SURF_OLD_TOWN = 1
SURF_SIDEWALK = 2
SURF_CURB = 3
SURF_PLAZA = 4
SURF_RAIL_BALLAST = 5
SURF_RAIL_TIMBER = 6
SURF_STADIUM = 7
SURF_ROUNDABOUT = 8

FEAT_CROSSWALK_A = 1 << 0
FEAT_CROSSWALK_B = 1 << 1
FEAT_BUS_ZIGZAG = 1 << 2
FEAT_DASHED_CENTER = 1 << 4
FEAT_OUTER_SKIRT = 1 << 6
FEAT_ROUNDABOUT_MARK = 1 << 7

CARRIAGEWAY_FEAT_MASK = (
    FEAT_CROSSWALK_A | FEAT_CROSSWALK_B | FEAT_BUS_ZIGZAG | FEAT_DASHED_CENTER | FEAT_ROUNDABOUT_MARK
)
FORBIDDEN_SURFS = {SURF_ASPHALT, SURF_RAIL_BALLAST, SURF_RAIL_TIMBER, SURF_STADIUM}

# Approximate horizontal collision radii for clearance checks (meters)
PROP_RADIUS = {
    "civic_plaza_water_jet_basin": 1.55,
    "civic_plaza_theatres_fountain": 1.98,
    "civic_plaza_smartshuttle_totem": 0.42,
    "civic_plaza_cafe_set": 0.90,
    "civic_plaza_cafe_parasol": 0.35,  # pole footprint (canopy sits overhead at 2.1m+)
    "civic_plaza_planter_box": 0.54,
    "civic_plaza_curved_bench": 1.15,
    "civic_plaza_crosswalk_bollard": 0.14,
    "civic_plaza_streetlamp_goblet": 0.25,
    "civic_plaza_wall_lamp_bracket": 0.10,
    "civic_plaza_street_bin": 0.28,
    "civic_plaza_market_canopy": 1.58,
    "rhone_bus_shelter_4m": 2.25,
    "rhone_bus_stop_totem": 0.38,
    "rhone_embankment_parapet_4m": 0.35,
    "rhone_promenade_bench": 0.92,
    "rhone_trash_bin": 0.28,
    "rhone_promenade_lamp": 0.22,
    "rhone_milepost_sign": 0.28,
    "rhone_refuge_bollard": 0.35,
    "chateaux_alley_granite_bollard": 0.22,
    "chateaux_alley_drain_manhole": 0.45,
    "chateaux_alley_wall_lantern": 0.10,
    "chateaux_alley_iron_balustrade": 0.20,
}

WALL_MOUNTED = {"civic_plaza_wall_lamp_bracket", "chateaux_alley_wall_lantern"}
FLUSH_GROUND = {"chateaux_alley_drain_manhole"}
ALLOW_OVERLAP_PAIRS = {
    frozenset({"civic_plaza_cafe_set", "civic_plaza_cafe_parasol"}),
    frozenset({"rhone_embankment_parapet_4m", "rhone_embankment_parapet_4m"}),
    frozenset({"chateaux_alley_iron_balustrade", "chateaux_alley_iron_balustrade"}),
}


class RstrIndex:
    def __init__(self, path: pathlib.Path) -> None:
        self.raw = path.read_bytes()
        magic = self.raw[:4]
        if magic != b"RSTR":
            raise ValueError(f"Invalid RSTR magic: {magic!r}")
        self.entries = [
            struct.unpack_from("<IIIIIII", self.raw, 40 + i * 28)
            for i in range(TILE_GRID * TILE_GRID)
        ]
        self._cache: dict[tuple[int, int], tuple[list, tuple] | None] = {}

    def load_tile(self, tx: int, tz: int):
        key = (tx, tz)
        if key in self._cache:
            return self._cache[key]
        if not (0 <= tx < TILE_GRID and 0 <= tz < TILE_GRID):
            self._cache[key] = None
            return None
        off, clen, ulen, rv, ri, cv, ci = self.entries[tz * TILE_GRID + tx]
        if ri < 3:
            self._cache[key] = None
            return None
        p = zlib.decompress(self.raw[off : off + clen])
        ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", p, 0)
        verts = []
        pos_off = 24
        for i in range(rv):
            qx, qy, qz, nx, ny, qu, qv, surf, feat, ao, hwdm = struct.unpack_from(
                "<hhhbbhhBBBB", p, pos_off + i * 16
            )
            verts.append((ox + qx * sx, oy + qy * sy, oz + qz * sz, surf, feat))
        idxs = struct.unpack_from(f"<{ri}H", p, 24 + rv * 16)
        tris = []
        for i in range(0, ri, 3):
            v0, v1, v2 = verts[idxs[i]], verts[idxs[i + 1]], verts[idxs[i + 2]]
            if (v0[4] & FEAT_OUTER_SKIRT) or v0[3] == SURF_CURB:
                continue
            minx = min(v0[0], v1[0], v2[0])
            maxx = max(v0[0], v1[0], v2[0])
            minz = min(v0[2], v1[2], v2[2])
            maxz = max(v0[2], v1[2], v2[2])
            tris.append((minx, maxx, minz, maxz, v0, v1, v2))
        self._cache[key] = tris
        return tris

    def sample(self, x: float, z: float):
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

    def footprint_clear(self, x: float, z: float, radius: float) -> tuple[bool, str]:
        base = self.sample(x, z)
        if base is None:
            return False, "no_rstr_deck"
        if base[1] in FORBIDDEN_SURFS:
            return False, f"forbidden_surf_{base[1]}"
        if base[2] & CARRIAGEWAY_FEAT_MASK:
            return False, f"road_marking_feat_{base[2]}"
        # Also probe ring around footprint so large canopies/fountains/shelters never overhang driving lanes.
        check_r = max(0.0, radius - 0.15)
        if check_r >= 0.25:
            for k in range(8):
                ang = k * (math.pi * 0.25)
                px = x + math.cos(ang) * check_r
                pz = z + math.sin(ang) * check_r
                s = self.sample(px, pz)
                if s is not None:
                    if s[1] in FORBIDDEN_SURFS:
                        return False, f"edge_forbidden_surf_{s[1]}"
                    if s[2] & CARRIAGEWAY_FEAT_MASK:
                        return False, f"edge_road_marking_{s[2]}"
        return True, "ok"


class RcgaIndex:
    def __init__(self, tiles_dir: pathlib.Path) -> None:
        self.tiles_dir = tiles_dir
        self._cache: dict[tuple[int, int], tuple[list, list]] = {}

    def load_tile(self, tx: int, tz: int):
        key = (tx, tz)
        if key in self._cache:
            return self._cache[key]
        fp = self.tiles_dir / f"city_{tx}_{tz}.rcga"
        if not fp.exists():
            res = ([], [])
            self._cache[key] = res
            return res
        raw = fp.read_bytes()
        _, _, _, _, bcnt, _ = struct.unpack_from("<4sIIIII", raw, 0)
        p = zlib.decompress(raw[24:])
        off = 0
        bldgs = []
        total_slices = 0
        for _ in range(bcnt):
            bid, zcnt, lslot = struct.unpack_from("<HBB", p, off)
            ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", p, off + 4)
            fs = struct.unpack_from("<I", p, off + 28)[0]
            bldgs.append((bid, zcnt, (ox, oy, oz), (sx, sy, sz), fs))
            total_slices += zcnt
            off += 36
        slices = [struct.unpack_from("<IIII", p, off + i * 16) for i in range(total_slices)]
        off += total_slices * 16
        all_tris = []
        wall_tris = []
        for bid, zcnt, (ox, oy, oz), (sx, sy, sz), fs in bldgs:
            for s in range(fs, fs + zcnt):
                rvc, ric, cvc, cic = slices[s]
                verts = []
                for vi in range(rvc):
                    qx, qy, qz = struct.unpack_from("<hhh", p, off + vi * 16)
                    verts.append((ox + qx * sx, oy + qy * sy, oz + qz * sz))
                off += rvc * 16
                if ric >= 3:
                    idxs = struct.unpack_from(f"<{ric}H", p, off)
                    for k in range(0, ric, 3):
                        a, b, c = verts[idxs[k]], verts[idxs[k + 1]], verts[idxs[k + 2]]
                        minx = min(a[0], b[0], c[0])
                        maxx = max(a[0], b[0], c[0])
                        minz = min(a[2], b[2], c[2])
                        maxz = max(a[2], b[2], c[2])
                        miny = min(a[1], b[1], c[1])
                        maxy = max(a[1], b[1], c[1])
                        all_tris.append((minx, maxx, minz, maxz, a, b, c, bid))
                        ux, uy, uz = b[0] - a[0], b[1] - a[1], b[2] - a[2]
                        vx, vy, vz = c[0] - a[0], c[1] - a[1], c[2] - a[2]
                        nx = uy * vz - uz * vy
                        ny = uz * vx - ux * vz
                        nz = ux * vy - uy * vx
                        ln = math.sqrt(nx * nx + ny * ny + nz * nz)
                        if ln > 1e-4:
                            nx, ny, nz = nx / ln, ny / ln, nz / ln
                            if abs(ny) < 0.35 and (maxy - miny) > 0.8:
                                # Horizontal segment at wall midplane for clean lamp snapping
                                wall_tris.append((minx, maxx, miny, maxy, minz, maxz, a, b, c, (nx, ny, nz), bid))
                off += ric * 2 + cvc * 16 + cic * 2
        res = (all_tris, wall_tris)
        self._cache[key] = res
        return res

    def _tiles_near(self, x: float, z: float, pad: float):
        txs = set()
        for ox in (-pad, pad):
            for oz in (-pad, pad):
                txs.add((int(math.floor((x + ox + ARENA_HALF) / TILE_SIZE)),
                         int(math.floor((z + oz + ARENA_HALF) / TILE_SIZE))))
        return txs

    def point_inside_building(self, x: float, z: float, radius: float) -> bool:
        for tx, tz in self._tiles_near(x, z, radius + 2.0):
            all_tris, wall_tris = self.load_tile(tx, tz)
            # Check vertical triangle projection containment (buildings always have roof triangles)
            for minx, maxx, minz, maxz, a, b, c, _ in all_tris:
                if x + radius < minx or x - radius > maxx or z + radius < minz or z - radius > maxz:
                    continue
                v0x, v0z = b[0] - a[0], b[2] - a[2]
                v1x, v1z = c[0] - a[0], c[2] - a[2]
                den = v0x * v1z - v0z * v1x
                if abs(den) <= 1e-4:
                    continue
                # Test center and 4 cardinal footprint points
                for px, pz in ((x, z), (x + radius * 0.7, z), (x - radius * 0.7, z), (x, z + radius * 0.7), (x, z - radius * 0.7)):
                    dx, dz = px - a[0], pz - a[2]
                    u = (dx * v1z - dz * v1x) / den
                    v = (v0x * dz - v0z * dx) / den
                    if u >= -0.02 and v >= -0.02 and u + v <= 1.02:
                        return True
        return False

    def snap_to_nearest_wall(self, x: float, z: float, mount_y: float, max_dist: float = 16.0):
        best = None
        for tx, tz in self._tiles_near(x, z, max_dist):
            _, wall_tris = self.load_tile(tx, tz)
            for minx, maxx, miny, maxy, minz, maxz, a, b, c, n, bid in wall_tris:
                if not (miny <= mount_y <= maxy):
                    continue
                if x + max_dist < minx or x - max_dist > maxx or z + max_dist < minz or z - max_dist > maxz:
                    continue
                # Approximate horizontal intersection line by projecting edges crossing mount_y
                pts = []
                for p0, p1 in ((a, b), (b, c), (c, a)):
                    y0, y1 = p0[1], p1[1]
                    if (y0 - mount_y) * (y1 - mount_y) <= 0 and abs(y1 - y0) > 1e-4:
                        t = (mount_y - y0) / (y1 - y0)
                        if 0.0 <= t <= 1.0:
                            pts.append((p0[0] + t * (p1[0] - p0[0]), p0[2] + t * (p1[2] - p0[2])))
                if len(pts) < 2:
                    continue
                p0, p1 = pts[0], pts[1]
                ex, ez = p1[0] - p0[0], p1[1] - p0[1]
                elen = math.hypot(ex, ez)
                if elen < 1.0:
                    # Skip narrow end-caps/window jambs so lanterns mount flat on real wall faces
                    continue
                elen2 = elen * elen
                t = max(0.05, min(0.95, ((x - p0[0]) * ex + (z - p0[1]) * ez) / elen2))
                cx = p0[0] + t * ex
                cz = p0[1] + t * ez
                dx, dz = x - cx, z - cz
                dist = math.hypot(dx, dz)
                if dist <= max_dist and (best is None or dist < best[0]):
                    # Compute outward horizontal normal perpendicular to wall edge facing query point (x, z)
                    nx, nz = -ez / elen, ex / elen
                    if nx * dx + nz * dz < 0:
                        nx, nz = -nx, -nz
                    best = (dist, cx, cz, nx, nz, bid)
        return best


def load_rdpr_props(path: pathlib.Path):
    raw = path.read_bytes()
    _, _, _, icnt, cbytes = struct.unpack_from("<4sIIII", raw, 0)
    unp = zlib.decompress(raw[24 : 24 + cbytes])
    out = []
    for i in range(icnt):
        k, tx, tz, vf, x, y, z, yaw, sc = struct.unpack_from("<BBBBfffff", unp, i * 24)
        if k != 0:  # ignore vineyard trellis rows
            out.append((k, x, z))
    return out


def make(
    kit: str,
    asset: str,
    group: str,
    x: float,
    z: float,
    yaw_deg: float = 0.0,
    y_offset: float = -0.02,
    scale: float = 1.0,
    align_to_slope: bool = False,
    cull_dist_m: float = 260.0,
    shadow: bool = True,
):
    return {
        "kit": kit,
        "asset": asset,
        "group": group,
        "x": round(x, 3),
        "z": round(z, 3),
        "yOffset": round(y_offset, 3),
        "yawDeg": round(yaw_deg, 2),
        "scale": round(scale, 3),
        "alignToSlope": align_to_slope,
        "cullDistM": cull_dist_m,
        "shadow": shadow,
    }


def build_candidates(rstr: RstrIndex, rcga: RcgaIndex) -> list[dict]:
    items: list[dict] = []

    # ------------------------------------------------------------------
    # 1. Place du Midi (geotag cam at -50.45, 33.81 looking N yaw 3.4 deg)
    #    Existing rdpr flag at (-51.0, 15.0) - stay cleanly around it!
    # ------------------------------------------------------------------
    # Hero water-jet fountain centered in foreground of plaza, south of flag
    items.append(make("civic_plaza", "civic_plaza_water_jet_basin", "place_du_midi", -50.5, 21.0, 0.0, -0.02))
    # SmartShuttle transit totem on right edge facing camera/plaza (clear of crosswalk bollard line)
    items.append(make("civic_plaza", "civic_plaza_smartshuttle_totem", "place_du_midi", -43.8, 21.8, 18.0, -0.015))
    # Curved stone benches framing the basin (facing inward)
    items.append(make("civic_plaza", "civic_plaza_curved_bench", "place_du_midi", -54.0, 19.6, 58.0, -0.02))
    items.append(make("civic_plaza", "civic_plaza_curved_bench", "place_du_midi", -47.0, 19.6, -58.0, -0.02))
    items.append(make("civic_plaza", "civic_plaza_curved_bench", "place_du_midi", -50.5, 9.2, 0.0, -0.02))
    # West-side cafe terrace sets + parasols (matching SmartShuttle Sion photo!)
    for idx, (cx, cz, yaw) in enumerate([
        (-57.6, 15.2, 92.0),
        (-58.2, 11.4, 88.0),
        (-58.6, 7.6, 95.0),
        (-58.8, 3.8, 90.0),
    ]):
        items.append(make("civic_plaza", "civic_plaza_cafe_set", "place_du_midi", cx, cz, yaw, -0.005))
        if idx < 3:
            items.append(make("civic_plaza", "civic_plaza_cafe_parasol", "place_du_midi", cx, cz, yaw + 15.0, -0.005))
    # Planter boxes along plaza terrace & east edge
    for px, pz, yaw in [
        (-56.8, 18.0, 0.0),
        (-45.4, 15.0, 90.0),
        (-46.2, 8.2, 90.0),
        (-55.8, 1.0, 0.0),
    ]:
        items.append(make("civic_plaza", "civic_plaza_planter_box", "place_du_midi", px, pz, yaw, -0.01))
    # Street bins near seating & transit totem
    items.append(make("civic_plaza", "civic_plaza_street_bin", "place_du_midi", -44.6, 20.6, 0.0, -0.015, shadow=False))
    items.append(make("civic_plaza", "civic_plaza_street_bin", "place_du_midi", -56.4, 21.8, 0.0, -0.015, shadow=False))
    # Crosswalk bollards separating pedestrian plaza from southern road edge
    for bx, bz in [
        (-54.8, 24.4), (-52.4, 24.2), (-50.0, 24.0), (-47.6, 23.8), (-45.2, 23.6), (-42.8, 23.4),
    ]:
        items.append(make("civic_plaza", "civic_plaza_crosswalk_bollard", "place_du_midi", bx, bz, 0.0, -0.02, shadow=False))

    # ------------------------------------------------------------------
    # 2. Place des Theatres (geotag cam at -66.16, -227.87 looking ENE yaw 68 deg)
    # ------------------------------------------------------------------
    # Octagonal fountain placed in flat open courtyard center (clear of east building wall & terrain edge)
    items.append(make("civic_plaza", "civic_plaza_theatres_fountain", "place_des_theatres", -65.2, -231.5, 22.5, -0.03))
    items.append(make("civic_plaza", "civic_plaza_street_bin", "place_des_theatres", -68.8, -234.6, 30.0, -0.015, shadow=False))
    items.append(make("civic_plaza", "civic_plaza_street_bin", "place_des_theatres", -61.8, -230.2, -20.0, -0.015, shadow=False))
    items.append(make("civic_plaza", "civic_plaza_streetlamp_goblet", "place_des_theatres", -69.5, -236.2, 0.0, -0.02))
    items.append(make("civic_plaza", "civic_plaza_streetlamp_goblet", "place_des_theatres", -62.2, -225.4, 0.0, -0.02))

    # ------------------------------------------------------------------
    # 3. Rue de Lausanne & Place de la Planta perimeter
    #    Lausanne cam (-339.95, -62.28) yaw 70.8 deg ENE up diagonal canyon
    #    Planta cam (-407.98, -76.19) yaw 55 deg NE (keep center open!)
    # ------------------------------------------------------------------
    # Goblet streetlamps lining Rue de Lausanne & Planta junction
    for lx, lz in [
        (-334.0, -70.5), (-326.0, -73.0), (-318.0, -75.5),
        (-344.0, -72.0), (-352.0, -75.0), (-360.0, -78.0),
    ]:
        items.append(make("civic_plaza", "civic_plaza_streetlamp_goblet", "rue_de_lausanne", lx, lz, 0.0, -0.02))
    # Cafe terrace & planters on north/south edge of Lausanne/Planta junction
    for cx, cz, yaw in [
        (-332.5, -58.5, 72.0),
        (-328.8, -59.8, 72.0),
        (-325.0, -61.0, 72.0),
    ]:
        items.append(make("civic_plaza", "civic_plaza_cafe_set", "rue_de_lausanne", cx, cz, yaw, -0.005))
        items.append(make("civic_plaza", "civic_plaza_cafe_parasol", "rue_de_lausanne", cx, cz, yaw, -0.005))
    # Crosswalk bollards framing the Lausanne / Planta threshold
    for bx, bz in [
        (-339.0, -72.5), (-336.5, -73.3), (-334.0, -74.1),
        (-345.0, -63.0), (-342.5, -63.8), (-340.0, -64.6),
    ]:
        items.append(make("civic_plaza", "civic_plaza_crosswalk_bollard", "rue_de_lausanne", bx, bz, 0.0, -0.02, shadow=False))
    # Wall lamp brackets snapped to real Rue de Lausanne building facades
    for wx, wz in [(-324.0, -63.0), (-316.0, -65.0)]:
        d = rstr.sample(wx, wz)
        gy = d[0] if d else 27.5
        hit = rcga.snap_to_nearest_wall(wx, wz, gy + 3.2, max_dist=16.0)
        if hit:
            dist, cx, cz, nx, nz, bid = hit
            yaw = math.degrees(math.atan2(nx, nz))
            items.append(make("civic_plaza", "civic_plaza_wall_lamp_bracket", "rue_de_lausanne", cx + nx * 0.03, cz + nz * 0.03, yaw, 3.2, shadow=False))

    # Place de la Planta perimeter: market canopy row along NORTH edge (z ~ -101..-97),
    # cafe sets + planters along EAST/WEST terrace edges, leaving center sightlines completely clear!
    for idx, mx in enumerate([-401.0, -396.5, -392.0, -387.5, -383.0]):
        items.append(make("civic_plaza", "civic_plaza_market_canopy", "place_de_la_planta", mx, -98.5, 0.0, -0.06))
    for px, pz, yaw in [
        (-405.5, -98.5, 0.0),
        (-378.5, -98.5, 0.0),
        (-376.0, -86.0, 90.0),
        (-376.0, -80.0, 90.0),
        (-412.0, -88.0, 90.0),
        (-412.0, -82.0, 90.0),
    ]:
        items.append(make("civic_plaza", "civic_plaza_planter_box", "place_de_la_planta", px, pz, yaw, -0.01))
    for cx, cz, yaw in [
        (-378.5, -88.0, 180.0),
        (-378.5, -83.5, 180.0),
    ]:
        items.append(make("civic_plaza", "civic_plaza_cafe_set", "place_de_la_planta", cx, cz, yaw, -0.005))
        items.append(make("civic_plaza", "civic_plaza_cafe_parasol", "place_de_la_planta", cx, cz, yaw, -0.005))
    # Goblet lamps flanking Planta perimeter
    for lx, lz in [(-404.0, -94.0), (-380.0, -94.0), (-374.0, -76.0), (-413.0, -78.0)]:
        items.append(make("civic_plaza", "civic_plaza_streetlamp_goblet", "place_de_la_planta", lx, lz, 0.0, -0.02))

    # ------------------------------------------------------------------
    # 4. Promenade du Rhone (geotag cam 646.0, -202.0 looking SSW yaw 182 deg)
    #    West granite sidewalk S center follows x(z) = 651.5 + (z + 202) * 0.333
    #    Angle along sidewalk: dx/dz = +0.333 -> heading 161.6 / -18.4 deg!
    #    Keep strictly on S (SidewalkGranite), ZERO on Asphalt!
    # ------------------------------------------------------------------
    def rhone_x(z: float) -> float:
        return 651.5 + (z + 202.0) * 0.333

    # Vector pointing SSW (increasing Z -> decreasing X? Wait: earlier z=-220 had x=656, z=-160 had x=638 -> dx/dz = -0.30!)
    def rhone_x_fixed(z: float) -> float:
        return 651.0 + (z + 202.0) * (-0.30)

    prom_yaw = math.degrees(math.atan2(-0.30, 1.0))  # ~ -16.7 deg along SSW promenade
    # In Godot Basis(Up, yaw): local +Z = (sin(yaw), 0, cos(yaw)), local +X = (cos(yaw), 0, -sin(yaw)).
    # Shelter open front (+Z) & lamp arm (+Z) face EAST toward roadway (+0.958, +0.287) -> +73.3 deg!
    shelter_yaw = math.degrees(math.atan2(0.958, 0.287))  # +73.3 deg facing roadway
    river_facing_yaw = shelter_yaw + 180.0  # -106.7 deg facing west toward Rhone

    # Bus stops 1 & 2 on wide west granite promenade (strictly centered in S band!)
    for sz in (-196.0, -184.0):
        sx = rhone_x_fixed(sz) + 0.3
        items.append(make("rhone_embankment", "rhone_bus_shelter_4m", "promenade_du_rhone", sx, sz, shelter_yaw, -0.02))
        items.append(make("rhone_embankment", "rhone_bus_stop_totem", "promenade_du_rhone", sx + 1.05, sz - 3.0, shelter_yaw, -0.015))

    # Promenade benches, trash bins, lamps, milepost sign, refuge bollards
    for bz in (-203.0, -177.0, -170.0, -163.0):
        bx = rhone_x_fixed(bz) - 0.6
        items.append(make("rhone_embankment", "rhone_promenade_bench", "promenade_du_rhone", bx, bz, river_facing_yaw, -0.015))
    for tz in (-199.5, -188.5, -174.0):
        tx = rhone_x_fixed(tz) + 0.9
        items.append(make("rhone_embankment", "rhone_trash_bin", "promenade_du_rhone", tx, tz, shelter_yaw, -0.015, shadow=False))
    for lz in (-208.0, -198.0, -188.0, -178.0, -168.0, -158.0):
        lx = rhone_x_fixed(lz) - 1.5
        items.append(make("rhone_embankment", "rhone_promenade_lamp", "promenade_du_rhone", lx, lz, shelter_yaw, -0.02))
    items.append(make("rhone_embankment", "rhone_milepost_sign", "promenade_du_rhone", rhone_x_fixed(-205.5) - 1.5, -205.5, prom_yaw, -0.015, shadow=False))
    for rz in (-200.5, -191.5, -180.0, -165.0):
        rx = rhone_x_fixed(rz) + 2.2
        items.append(make("rhone_embankment", "rhone_refuge_bollard", "promenade_du_rhone", rx, rz, 0.0, -0.015, shadow=False))

    # Continuous 48m embankment parapet along the west (river-facing) edge of the promenade sidewalk
    # Each rhone_embankment_parapet_4m spans local X in [-2..+2], so rotate so local X runs along promenade tangent!
    # Using basis (Up, yaw): local +X = (cos(yaw), 0, -sin(yaw)). Want (-0.30, 1.0) norm = (-0.287, 0.958)
    parapet_yaw = math.degrees(math.atan2(-0.958, -0.287))
    for k in range(12):
        dist_m = -22.0 + k * 4.0
        pz = -186.0 + dist_m * 0.958
        px = rhone_x_fixed(pz) - 2.05
        items.append(make(
            "rhone_embankment", "rhone_embankment_parapet_4m", "promenade_du_rhone",
            px, pz, parapet_yaw, -0.03, cull_dist_m=900.0, shadow=True,
        ))

    # ------------------------------------------------------------------
    # 5. Rue des Chateaux / Rue du Tunnel
    #    Uphill cam (29.06, -337.95) yaw 78 deg ENE
    #    Downhill cam (60.0, -339.0) yaw 258 deg WSW
    #    Upper terrace PlazaPaves (102.0, -336.0) & Tunnel (110.0, -358.0)
    # ------------------------------------------------------------------
    # Granite bollards protecting lower lane bend & upper terrace curve
    for bx, bz in [
        (36.0, -335.2), (40.0, -335.6),
        (98.5, -340.5), (100.8, -339.0), (103.0, -337.6), (105.2, -336.2),
        (107.4, -348.0), (111.0, -349.5),
    ]:
        items.append(make("chateaux_alley", "chateaux_alley_granite_bollard", "rue_des_chateaux", bx, bz, 0.0, -0.05, shadow=False))

    # Circular drain manhole covers aligned FLUSH to exact cobble slope normal!
    for mx, mz in [
        (34.5, -338.2), (49.5, -338.5), (62.5, -339.2), (96.0, -338.0), (104.5, -344.5),
    ]:
        items.append(make("chateaux_alley", "chateaux_alley_drain_manhole", "rue_des_chateaux", mx, mz, 0.0, 0.008, align_to_slope=True, shadow=False))

    # Ornamental wrought-iron balustrade run along upper terrace edge (local X [-1.27..1.27], step 2.52m)
    for k in range(5):
        tx = 100.5 + k * 2.48
        tz = -331.2 - k * 0.45
        bal_yaw = math.degrees(math.atan2(0.45, 2.48))
        items.append(make(
            "chateaux_alley", "chateaux_alley_iron_balustrade", "rue_des_chateaux",
            tx, tz, bal_yaw, -0.03, cull_dist_m=900.0, shadow=True,
        ))

    # Wall-mounted wrought-iron hanging lanterns snapped tightly to real RCGA walls along Rue des Chateaux!
    for wx, wz in [(36.0, -338.0), (49.0, -338.5), (62.0, -339.0), (76.0, -340.0)]:
        d = rstr.sample(wx, wz)
        gy = d[0] if d else 66.0
        hit = rcga.snap_to_nearest_wall(wx, wz, gy + 3.0, max_dist=18.0)
        if hit:
            dist, cx, cz, nx, nz, bid = hit
            yaw = math.degrees(math.atan2(nx, nz))
            items.append(make(
                "chateaux_alley", "chateaux_alley_wall_lantern", "rue_des_chateaux",
                cx + nx * 0.03, cz + nz * 0.03, yaw, 3.0, shadow=False,
            ))

    return items


def validate_and_filter(candidates: list[dict], rstr: RstrIndex, rcga: RcgaIndex, rdpr_props: list) -> tuple[list[dict], list[dict]]:
    accepted: list[dict] = []
    rejected: list[dict] = []
    for item in candidates:
        asset = item["asset"]
        x, z = item["x"], item["z"]
        rad = PROP_RADIUS.get(asset, 0.5)

        if asset in WALL_MOUNTED:
            # Wall lamps intentionally sit 3cm off building wall face; verify GLB exists.
            glb = KITS_DIR / item["kit"] / f"{asset}.glb"
            if not glb.exists():
                rejected.append({**item, "reason": "missing_glb"})
                continue
            accepted.append(item)
            continue

        glb = KITS_DIR / item["kit"] / f"{asset}.glb"
        if not glb.exists():
            rejected.append({**item, "reason": "missing_glb"})
            continue

        ok, reason = rstr.footprint_clear(x, z, rad)
        if not ok:
            rejected.append({**item, "reason": reason})
            continue

        if rcga.point_inside_building(x, z, max(0.15, rad * 0.7)):
            rejected.append({**item, "reason": "inside_rcga_building"})
            continue

        # Check existing RDPR props (skip overlap with shelters/flags/mailboxes/lanterns)
        rdpr_hit = False
        for pk, px, pz in rdpr_props:
            min_d = 1.6 if pk == 2 else 1.0
            if math.hypot(px - x, pz - z) < (rad + min_d * 0.5):
                rdpr_hit = True
                break
        if rdpr_hit:
            rejected.append({**item, "reason": "overlaps_rdpr_prop"})
            continue

        # Check pairwise clearance against already accepted curated props
        pair_hit = None
        for other in accepted:
            oa = other["asset"]
            if oa in WALL_MOUNTED:
                continue
            if frozenset({asset, oa}) in ALLOW_OVERLAP_PAIRS:
                continue
            orad = PROP_RADIUS.get(oa, 0.5)
            d = math.hypot(other["x"] - x, other["z"] - z)
            if d < (rad + orad) * 0.85:
                pair_hit = f"overlaps_{oa}"
                break
        if pair_hit:
            rejected.append({**item, "reason": pair_hit})
            continue

        accepted.append(item)
    return accepted, rejected


def main() -> int:
    prop_overrides = sion_overrides.load_prop_overrides(REPO_ROOT, layer="curated")
    rstr = RstrIndex(SION_DIR / "streets_sion.rstr")
    rcga = RcgaIndex(TILES_DIR)
    rdpr = load_rdpr_props(SION_DIR / "props_sion.rdpr")

    candidates = build_candidates(rstr, rcga)
    accepted, rejected = validate_and_filter(candidates, rstr, rcga, rdpr)
    root_overrides = [ov for ov in prop_overrides if not str(ov.get("kit", "")).replace("\\", "/").strip("/").startswith("props/")]
    pack_overrides = [ov for ov in prop_overrides if str(ov.get("kit", "")).replace("\\", "/").strip("/").startswith("props/")]
    if root_overrides:
        accepted = sion_overrides.apply_curated_prop_overrides(accepted, root_overrides)
        print(f"Applied {len(root_overrides)} curated prop override(s) to sion_curated_placements.json")
    if pack_overrides:
        pack_counts = sion_overrides.apply_prop_pack_overrides(REPO_ROOT, pack_overrides)
        for kit, cnt in sorted(pack_counts.items()):
            print(f"Applied {cnt} prop pack override(s) to {kit}/placements.json")

    payload = {
        "version": 1,
        "notes": "Deterministic photo-matched Sion curated street furniture placements (cut-47d). Bridge overlays (passerelle_vissigen_detail, pont_chandoline_pylon_detail) intentionally omitted because no baked bridge decks exist in streets_sion.rstr.",
        "placements": accepted,
    }
    OUT_JSON.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")

    by_group = Counter(p["group"] for p in accepted)
    by_asset = Counter(p["asset"] for p in accepted)
    print(f"Wrote {len(accepted)} accepted placements ({len(rejected)} rejected) -> {OUT_JSON}")
    print("Per landmark:")
    for g, cnt in sorted(by_group.items()):
        print(f"  {g:24s} {cnt}")
    print("Per asset:")
    for a, cnt in sorted(by_asset.items()):
        print(f"  {a:36s} {cnt}")
    if rejected:
        print("Rejected:")
        for r in rejected:
            print(f"  [{r['group']}] {r['asset']} ({r['x']}, {r['z']}): {r['reason']}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
