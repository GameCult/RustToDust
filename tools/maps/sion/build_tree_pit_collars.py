"""Deterministic Blender 5.3.1 generator for Sion Street Tree-Pit Curb Collars.

Generates two watertight, closed 2-manifold glTF 2.0 (.glb) tree-pit collars and
places them around urban Sion street/plaza/sidewalk trees sitting directly on
paved RSTR decks or Old Town cobble aprons (zero edits to streets_sion.rstr or
SionCuratedPropsRenderer.cs):
  1. sion_tree_pit_curb_round.glb  - 12-segment dressed Valais granite circular curb
                                     ring with recessed dark loam/bark-mulch soil bed
                                     and contact-AO skirt (Old Town cobbles & plazas)
  2. sion_tree_pit_curb_square.glb - 1.64m square dressed granite curb frame with
                                     beveled lip, corner joints, recessed mulch bed,
                                     and contact-AO skirt (boulevards & sidewalks)

Usage:
  "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
      --background --factory-startup \\
      --python tools/maps/sion/build_tree_pit_collars.py
"""
from __future__ import annotations

import argparse
import json
import math
import struct
import sys
import zlib
from pathlib import Path
from typing import Sequence

import numpy as np

try:
    import bmesh
    import bpy
    from mathutils import Vector
    HAS_BPY = True
except ImportError:
    HAS_BPY = False
    bmesh = bpy = Vector = None


MAT_SPECS: dict[str, tuple[tuple[float, float, float, float], float, float]] = {
    "granite_curb_light": ((0.38, 0.37, 0.35, 1.0), 0.02, 0.82),   # Dressed Valais grey granite curb block
    "granite_curb_warm":  ((0.35, 0.33, 0.30, 1.0), 0.02, 0.84),   # Slightly weathered warm porphyry-granite variant
    "soil_mulch_dark":    ((0.065, 0.048, 0.034, 1.0), 0.00, 0.96),# Recessed dark moist Valais soil & bark mulch
    "soil_mulch_clod":    ((0.095, 0.070, 0.048, 1.0), 0.00, 0.94),# Bark chips / gravel aggregate flecks
    "wet_stone_ao":       ((0.09, 0.088, 0.085, 1.0), 0.02, 0.68), # Grounded dark contact-AO outer rim
}


def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def _make_mats() -> dict[str, bpy.types.Material]:
    out: dict[str, bpy.types.Material] = {}
    for name, (col, met, rgh) in MAT_SPECS.items():
        mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        bsdf = next(n for n in mat.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
        bsdf.inputs["Base Color"].default_value = col
        bsdf.inputs["Metallic"].default_value = met
        bsdf.inputs["Roughness"].default_value = rgh
        mat.use_backface_culling = True
        out[name] = mat
    return out


class KitBuilder:
    def __init__(self, name: str, mats: dict[str, bpy.types.Material]):
        self.name = name
        self.mats = mats
        self.mat_order: list[str] = []
        self.mat_idx: dict[str, int] = {}
        self.bm = bmesh.new()
        self.uv = self.bm.loops.layers.uv.new("UVMap")

    def _mi(self, m: str) -> int:
        if m not in self.mat_idx:
            self.mat_idx[m] = len(self.mat_order)
            self.mat_order.append(m)
        return self.mat_idx[m]

    def add_face(self, pts: Sequence[tuple[float, float, float]], mat: str):
        bvs = [self.bm.verts.new(g2b(p)) for p in pts]
        try:
            f = self.bm.faces.new(bvs)
        except ValueError:
            return
        f.material_index = self._mi(mat)
        f.smooth = False
        for lp, p in zip(f.loops, pts):
            lp[self.uv].uv = (p[0] + p[2], p[1])

    def add_box(self, x0: float, x1: float, y0: float, y1: float, z0: float, z1: float, mat: str):
        p = [
            (x0, y0, z0), (x1, y0, z0), (x1, y0, z1), (x0, y0, z1),
            (x0, y1, z0), (x1, y1, z0), (x1, y1, z1), (x0, y1, z1),
        ]
        for q in (
            (p[0], p[1], p[2], p[3]),
            (p[7], p[6], p[5], p[4]),
            (p[0], p[4], p[5], p[1]),
            (p[2], p[6], p[7], p[3]),
            (p[3], p[7], p[4], p[0]),
            (p[1], p[5], p[6], p[2]),
        ):
            self.add_face(q, mat)

    def add_cyl(self, cx: float, cz: float, y0: float, y1: float, r0: float, r1: float, segs: int, mat: str):
        bot = [(cx + r0 * math.cos(2 * math.pi * i / segs), y0, cz + r0 * math.sin(2 * math.pi * i / segs)) for i in range(segs)]
        top = [(cx + r1 * math.cos(2 * math.pi * i / segs), y1, cz + r1 * math.sin(2 * math.pi * i / segs)) for i in range(segs)]
        self.add_face(list(reversed(bot)), mat)
        self.add_face(top, mat)
        for i in range(segs):
            j = (i + 1) % segs
            self.add_face((bot[i], bot[j], top[j], top[i]), mat)

    def add_arc_block(self, a0: float, a1: float, r_in: float, r_out: float, y0: float, y1: float, bevel: float, mat: str):
        """Closed 2-manifold dressed stone curb arc segment with subtle beveled top edge."""
        ca0, sa0 = math.cos(a0), math.sin(a0)
        ca1, sa1 = math.cos(a1), math.sin(a1)
        ym = y1 - bevel
        # 8-vertex inner/outer ring at y0, ym, and beveled top at y1
        p_in0 = (r_in * ca0, y0, r_in * sa0)
        p_out0 = (r_out * ca0, y0, r_out * sa0)
        p_out1 = (r_out * ca1, y0, r_out * sa1)
        p_in1 = (r_in * ca1, y0, r_in * sa1)

        m_in0 = (r_in * ca0, ym, r_in * sa0)
        m_out0 = (r_out * ca0, ym, r_out * sa0)
        m_out1 = (r_out * ca1, ym, r_out * sa1)
        m_in1 = (r_in * ca1, ym, r_in * sa1)

        t_in0 = ((r_in + bevel) * ca0, y1, (r_in + bevel) * sa0)
        t_out0 = ((r_out - bevel) * ca0, y1, (r_out - bevel) * sa0)
        t_out1 = ((r_out - bevel) * ca1, y1, (r_out - bevel) * sa1)
        t_in1 = ((r_in + bevel) * ca1, y1, (r_in + bevel) * sa1)

        # Bottom
        self.add_face((p_in0, p_out0, p_out1, p_in1), mat)
        # Outer wall + top bevel
        self.add_face((p_out0, m_out0, m_out1, p_out1), mat)
        self.add_face((m_out0, t_out0, t_out1, m_out1), mat)
        # Inner wall + top bevel
        self.add_face((p_in1, m_in1, m_in0, p_in0), mat)
        self.add_face((m_in1, t_in1, t_in0, m_in0), mat)
        # Top cap
        self.add_face((t_in0, t_in1, t_out1, t_out0), mat)
        # End caps (a0 and a1)
        self.add_face((p_in0, m_in0, m_out0, p_out0), mat)
        self.add_face((m_in0, t_in0, t_out0, m_out0), mat)
        self.add_face((p_out1, m_out1, m_in1, p_in1), mat)
        self.add_face((m_out1, t_out1, t_in1, m_in1), mat)

    def export(self, out_dir: Path) -> tuple[Path, int, int]:
        bmesh.ops.remove_doubles(self.bm, verts=self.bm.verts, dist=0.0005)
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces)
        mesh = bpy.data.meshes.new(self.name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for m in self.mat_order:
            mesh.materials.append(self.mats[m])
        tris = sum(max(len(p.vertices) - 2, 1) for p in mesh.polygons)
        obj = bpy.data.objects.new(self.name, mesh)
        bpy.context.collection.objects.link(obj)
        bpy.ops.object.select_all(action="DESELECT")
        obj.select_set(True)
        bpy.context.view_layer.objects.active = obj
        glb = out_dir / f"{self.name}.glb"
        bpy.ops.export_scene.gltf(
            filepath=str(glb),
            export_format="GLB",
            use_selection=True,
            export_yup=True,
            export_apply=True,
            export_texcoords=True,
            export_normals=True,
            export_materials="EXPORT",
        )
        data = bytearray(glb.read_bytes())
        magic, ver, _ = struct.unpack_from("<III", data, 0)
        jlen, jtype = struct.unpack_from("<II", data, 12)
        gltf = json.loads(bytes(data[20 : 20 + jlen]).rstrip(b" \x00").decode("utf-8"))
        for mat in gltf.get("materials", []):
            mat["doubleSided"] = False
        new_json = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
        new_json += b" " * ((4 - (len(new_json) % 4)) % 4)
        bin_chunk = bytes(data[20 + jlen :])
        out = struct.pack("<III", magic, ver, 20 + len(new_json) + len(bin_chunk)) + struct.pack("<II", len(new_json), jtype) + new_json + bin_chunk
        glb.write_bytes(out)
        bpy.data.objects.remove(obj, do_unlink=True)
        bpy.data.meshes.remove(mesh)
        return glb, len(out), tris


def build_tree_pit_round(mats: dict[str, bpy.types.Material]) -> KitBuilder:
    kb = KitBuilder("sion_tree_pit_curb_round", mats)
    # Dark grounded contact-AO base skirt (sunk -0.06..+0.008m so slopes never float)
    kb.add_cyl(0.0, 0.0, -0.06, 0.008, 0.89, 0.86, 16, "wet_stone_ao")
    # Recessed dark organic mulch/soil bed inside curb ring
    kb.add_cyl(0.0, 0.0, -0.05, 0.016, 0.69, 0.67, 16, "soil_mulch_dark")
    # Gentle root-collar soil mound toward center
    kb.add_cyl(0.0, 0.0, 0.012, 0.036, 0.44, 0.24, 12, "soil_mulch_dark")
    # Scattered bark mulch / gravel aggregate flecks inside soil bed
    for i in range(8):
        ang = i * (math.tau / 8.0) + 0.35
        rr = 0.38 + 0.14 * ((i % 3) * 0.5)
        cx, cz = rr * math.cos(ang), rr * math.sin(ang)
        kb.add_box(cx - 0.045, cx + 0.045, 0.010, 0.030 + 0.006 * (i % 2), cz - 0.035, cz + 0.035, "soil_mulch_clod")

    # 12 dressed Valais granite curb stone segments with subtle 3-deg mortar gaps
    segs = 12
    gap = 0.025
    for i in range(segs):
        a0 = i * (math.tau / segs) + gap
        a1 = (i + 1) * (math.tau / segs) - gap
        mat = "granite_curb_light" if (i % 3 != 1) else "granite_curb_warm"
        kb.add_arc_block(a0, a1, r_in=0.64, r_out=0.84, y0=-0.05, y1=0.078, bevel=0.016, mat=mat)
    return kb


def build_tree_pit_square(mats: dict[str, bpy.types.Material]) -> KitBuilder:
    kb = KitBuilder("sion_tree_pit_curb_square", mats)
    # Dark grounded contact-AO outer rim
    kb.add_box(-0.88, 0.88, -0.06, 0.008, -0.88, 0.88, "wet_stone_ao")
    # Recessed dark soil & bark-mulch bed
    kb.add_box(-0.70, 0.70, -0.05, 0.016, -0.70, 0.70, "soil_mulch_dark")
    kb.add_cyl(0.0, 0.0, 0.012, 0.034, 0.46, 0.24, 12, "soil_mulch_dark")
    # Bark-mulch aggregate texture flecks inside bed
    for i in range(10):
        ang = i * (math.tau / 10.0) + 0.2
        rr = 0.36 + 0.16 * ((i % 3) * 0.5)
        cx, cz = rr * math.cos(ang), rr * math.sin(ang)
        kb.add_box(cx - 0.048, cx + 0.048, 0.010, 0.030 + 0.005 * (i % 2), cz - 0.038, cz + 0.038, "soil_mulch_clod")

    # 4 dressed Valais granite border curbs (split into 2 stones per side with visible joints)
    # North/South bars along X in [-0.82, +0.82], Z in [0.68, 0.82] and [-0.82, -0.68]
    for sz_sign in (-1.0, 1.0):
        z0 = 0.68 if sz_sign > 0 else -0.82
        z1 = 0.82 if sz_sign > 0 else -0.68
        kb.add_box(-0.82, -0.012, -0.05, 0.072, z0, z1, "granite_curb_light")
        kb.add_box(0.012, 0.82, -0.05, 0.072, z0, z1, "granite_curb_warm")
    # West/East bars along Z in [-0.668, +0.668]
    for sx_sign in (-1.0, 1.0):
        x0 = 0.68 if sx_sign > 0 else -0.82
        x1 = 0.82 if sx_sign > 0 else -0.68
        kb.add_box(x0, x1, -0.05, 0.072, -0.668, -0.012, "granite_curb_warm")
        kb.add_box(x0, x1, -0.05, 0.072, 0.012, 0.668, "granite_curb_light")
    return kb


def generate_placements(repo_root: Path, out_dir: Path) -> None:
    from PIL import Image
    sion = repo_root / "assets" / "maps" / "sion"
    mask = np.array(Image.open(sion / "terrain_surface_mask.png").convert("RGBA"))
    mh, mw, _ = mask.shape

    def sample_mask(wx: float, wz: float) -> np.ndarray:
        u = np.clip((wx + 1536.0) / 3072.0, 0.0, 0.9999)
        v = np.clip((wz + 1536.0) / 3072.0, 0.0, 0.9999)
        return mask[int(v * (mh - 1)), int(u * (mw - 1))] / 255.0

    rstr = (sion / "streets_sion.rstr").read_bytes()
    dir_entries = [struct.unpack("<7I", rstr[40 + i * 28 : 40 + (i + 1) * 28]) for i in range(256)]
    tile_cache: dict[int, tuple | None] = {}

    def load_tile(tx: int, tz: int):
        idx = tz * 16 + tx
        if idx in tile_cache:
            return tile_cache[idx]
        off, clen, ulen, rv, ri, cv, ci = dir_entries[idx]
        if clen == 0:
            tile_cache[idx] = None
            return None
        p = zlib.decompress(rstr[off : off + clen])
        ox, oy, oz, sx, sy, sz = struct.unpack("<6f", p[:24])
        arr = np.frombuffer(
            p[24 : 24 + rv * 16],
            dtype=np.dtype([
                ("qx", "<i2"), ("qy", "<i2"), ("qz", "<i2"), ("nx", "i1"), ("ny", "i1"),
                ("qu", "<i2"), ("qv", "<i2"), ("surf", "u1"), ("feat", "u1"), ("ao", "u1"), ("hw", "u1"),
            ]),
        )
        pos = np.stack([ox + arr["qx"] * sx, oy + arr["qy"] * sy, oz + arr["qz"] * sz], axis=-1)
        tris = np.frombuffer(p[24 + rv * 16 : 24 + rv * 16 + ri * 2], dtype="<u2").reshape(-1, 3)
        px = pos[tris, 0]
        py = pos[tris, 1]
        pz = pos[tris, 2]
        res = (px, py, pz, px.min(axis=1), px.max(axis=1), pz.min(axis=1), pz.max(axis=1), arr["surf"][tris[:, 0]], arr["feat"][tris[:, 0]])
        tile_cache[idx] = res
        return res

    def sample_rstr(wx: float, wz: float) -> tuple[float, int, int] | None:
        tx = max(0, min(15, int(math.floor((wx + 1536.0) / 192.0))))
        tz = max(0, min(15, int(math.floor((wz + 1536.0) / 192.0))))
        t = load_tile(tx, tz)
        if t is None:
            return None
        px, py, pz, minx, maxx, minz, maxz, t_surf, t_feat = t
        cand = np.where((minx <= wx) & (maxx >= wx) & (minz <= wz) & (maxz >= wz))[0]
        best = None
        for ci in cand:
            if (t_feat[ci] & 64) != 0 or t_surf[ci] == 3:
                continue
            x0, x1, x2 = px[ci]
            z0, z1, z2 = pz[ci]
            denom = (z1 - z2) * (x0 - x2) + (x2 - x1) * (z0 - z2)
            if abs(denom) < 1e-8:
                continue
            w0 = ((z1 - z2) * (wx - x2) + (x2 - x1) * (wz - z2)) / denom
            w1 = ((z2 - z0) * (wx - x2) + (x0 - x2) * (wz - z2)) / denom
            w2 = 1.0 - w0 - w1
            if w0 >= -1e-4 and w1 >= -1e-4 and w2 >= -1e-4:
                y = float(w0 * py[ci, 0] + w1 * py[ci, 1] + w2 * py[ci, 2])
                if best is None or y > best[0]:
                    best = (y, int(t_surf[ci]), int(t_feat[ci]))
        return best

    def overlaps_carriageway(wx: float, wz: float, rad: float) -> bool:
        pts = [(wx, wz)] + [
            (wx + math.cos(k * (math.pi * 0.25)) * rad, wz + math.sin(k * (math.pi * 0.25)) * rad)
            for k in range(8)
        ]
        for px, pz in pts:
            s = sample_rstr(px, pz)
            if s is None:
                continue
            if s[1] in (0, 5, 6, 7) or (s[2] & 151) != 0:
                return True
        return False

    existing_props: list[tuple[float, float]] = []
    kits_dir = repo_root / "assets" / "kits" / "sion"
    for p in sorted(kits_dir.rglob("placements.json")):
        if p.parent == out_dir:
            continue
        j = json.loads(p.read_text(encoding="utf-8"))
        for item in j.get("placements", []):
            a = item.get("asset", "").lower()
            if any(k in a for k in ("grate", "planter", "tree", "fountain", "bench")):
                existing_props.append((float(item["x"]), float(item["z"])))

    tdata = (sion / "trees_sion.bin").read_bytes()
    _, _, count, _ = struct.unpack("<4sIII", tdata[:16])

    placements = []
    for i in range(count):
        tid, _tx, _tz, x, y, z, yaw, _h, r, _sp, _var = struct.unpack("<HBBffffffBB", tdata[16 + i * 30 : 16 + (i + 1) * 30])
        if not (-900.0 <= x <= 900.0 and -650.0 <= z <= 650.0 and y < 60.0):
            continue
        # Exclude Cathedral courtyard lawn/rose & Palais raised balustrade garden
        if -275.0 <= x <= -255.0 and -225.0 <= z <= -212.0:
            continue
        if -361.0 <= x <= -340.0 and -152.0 <= z <= -119.0:
            continue
        m = sample_mask(x, z)
        if m[2] < 0.45 or m[1] >= 0.25 or m[0] >= 0.25:
            continue
        if any(math.hypot(x - px, z - pz) < 1.3 for px, pz in existing_props):
            continue

        res = sample_rstr(x, z)
        pit_scale = round(float(max(0.84, min(1.32, r / 0.27))), 3)
        grounding = None
        scls = 2
        if res is not None:
            dy, scls, sfeat = res
            if abs(dy - y) <= 1.25 and scls in (1, 2, 4) and not overlaps_carriageway(x, z, 0.72 * pit_scale):
                grounding = "street"
        elif (tid == 8262 or (m[2] >= 0.48 and -310.0 <= x <= -130.0 and -470.0 <= z <= -180.0)) and not overlaps_carriageway(x, z, 0.72 * pit_scale):
            grounding = "terrain"
            scls = 1

        if grounding is None:
            continue

        asset = "sion_tree_pit_curb_round" if scls == 1 else "sion_tree_pit_curb_square"
        placements.append({
            "kit": "props/tree_pit_collars",
            "asset": asset,
            "x": round(float(x), 3),
            "z": round(float(z), 3),
            "yOffset": 0.0,
            "yawDeg": round(float(math.degrees(yaw)) % 360.0, 1) if scls == 1 else 0.0,
            "scale": pit_scale,
            "alignToSlope": grounding == "street",
            "cullDistM": 220.0,
            "shadow": True,
            "grounding": grounding,
            "note": f"Recessed granite/mulch tree-pit collar around SionTree #{tid}",
        })

    manifest = {
        "version": 1,
        "zone": "tree_pit_collars",
        "notes": "Recessed Valais granite curb & dark bark-mulch tree-pit collars for paved urban street/plaza trees.",
        "count": len(placements),
        "placements": placements,
    }
    (out_dir / "placements.json").write_text(json.dumps(manifest, indent=2) + "\n", encoding="utf-8")
    print(f"[TreePitCollars] Wrote {len(placements)} placements -> {out_dir / 'placements.json'}")


def main() -> None:
    argv = sys.argv[sys.argv.index("--") + 1 :] if "--" in sys.argv else sys.argv[1:]
    parser = argparse.ArgumentParser()
    parser.add_argument("--glbs-only", action="store_true")
    parser.add_argument("--placements-only", action="store_true")
    args = parser.parse_args(argv)

    repo_root = Path(__file__).resolve().parents[3]
    out_dir = repo_root / "assets" / "kits" / "sion" / "props" / "tree_pit_collars"
    out_dir.mkdir(parents=True, exist_ok=True)

    if not args.placements_only:
        if not HAS_BPY:
            raise RuntimeError("Run inside Blender (--glbs-only) to build .glb meshes")
        bpy.ops.wm.read_factory_settings(use_empty=True)
        mats = _make_mats()
        for builder in (build_tree_pit_round(mats), build_tree_pit_square(mats)):
            glb, sz, tris = builder.export(out_dir)
            print(f"  [GLB] {glb.name}: {sz:,d} B, {tris} tris")

    if not args.glbs_only:
        generate_placements(repo_root, out_dir)


if __name__ == "__main__":
    main()
