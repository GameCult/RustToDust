#!/usr/bin/env python3
"""
Offline 45-Archetype Brokkr Building Kit .clod Baker (Cut 1: brickmap-clod-bake).

Reads the 45 unique Brokkr building kit GLBs (34 unique core slots across 5 kits,
deduplicating ModernCommercial WallWindowB/WallSolid, plus 11 optional pieces) in pure
Python with zero Blender dependency, resolves the 13 semantic materials via the exact
SionKitCatalog.SemanticMaterialMap, extracts COLOR_0.b edge_ao clamped to [0.25, 1.0]
(default 0.95) matching SionKitGlbDecoder.cs, writes temporary .rfol meshes + manifest,
and invokes clod_bake.exe --kit-pack to emit:
  - assets/maps/sion/city_kit.clod
  - assets/maps/sion/city_kit_meta.json
"""

from __future__ import annotations

import argparse
import json
import math
import struct
import subprocess
import tempfile
import time
from pathlib import Path

import numpy as np


GLB_MAGIC = 0x46546C67
GLB_VERSION = 2
CHUNK_JSON = 0x4E4F534A
CHUNK_BIN = 0x004E4942

COMP_UBYTE = 5121
COMP_USHORT = 5123
COMP_UINT = 5125
COMP_FLOAT = 5126

TYPE_COMPS = {
    "SCALAR": 1,
    "VEC2": 2,
    "VEC3": 3,
    "VEC4": 4,
}

COMP_DTYPE = {
    COMP_UBYTE: ("u1", 1),
    COMP_USHORT: ("<u2", 2),
    COMP_UINT: ("<u4", 4),
    COMP_FLOAT: ("<f4", 4),
}

# Exact mirror of SionKitCatalog.SemanticMaterialMap (src/RustToDust.Core/SionKitTypes.cs)
PAL_INSTANCE_WALL = 31
SEMANTIC_MATERIAL_MAP: dict[str, int] = {
    "wall_primary": 31,
    "shutter_primary": 30,
    "awning_primary": 29,
    "stone_trim": 10,
    "plinth_stone": 0,
    "concrete_slab": 8,
    "window_glass": 11,
    "frame_light": 18,
    "metal_dark": 24,
    "metal_galv": 20,
    "interior_plaster": 18,
    "hazard_yellow": 27,
    "rubber_black": 24,
}

# Exact 44-byte InputVertex layout matching tools/clod_bake/clod_bake.cpp
INPUT_VERTEX_DTYPE = np.dtype([
    ("pos", "<f4", (3,)),
    ("normal", "<f4", (3,)),
    ("uv", "<f4", (2,)),
    ("attr", "u1", (4,)),
    ("buildingId", "<u4"),
    ("packedRoofRgb555", "<u2"),
    ("reserved", "<u2"),
])
assert INPUT_VERTEX_DTYPE.itemsize == 44


def enumerate_unique_kit_archetypes() -> list[tuple[int, str, str]]:
    """Return all 45 unique (archetypeIdx, name, relativeGlbPath) entries matching SionKitCatalog."""
    kits = [
        "oldtown_heritage",
        "swiss_crepis",
        "vissigen_concrete",
        "ronquoz_industrial",
        "modern_commercial",
    ]
    roles = [
        "ground_shop",
        "wall_window_a",
        "wall_window_b",
        "wall_balcony",
        "wall_solid",
        "corner_pilaster",
        "cornice_eave",
    ]
    modern_commercial_stems = {
        "ground_shop": "modern_commercial_ground_arcade_glass",
        "wall_window_a": "modern_commercial_wall_curtain_glass",
        "wall_window_b": "modern_commercial_wall_precast_grid",
        "wall_balcony": "modern_commercial_wall_balcony_curved",
        "wall_solid": "modern_commercial_wall_precast_grid",
        "corner_pilaster": "modern_commercial_corner_chamfer_loggia",
        "cornice_eave": "modern_commercial_roof_parapet_louver",
    }
    optional_rel_paths = [
        "assets/kits/sion/oldtown_heritage/oldtown_heritage_ground_arch_no_awning.glb",
        "assets/kits/sion/oldtown_expansion/oldtown_heritage_eave_timber_bracket.glb",
        "assets/kits/sion/oldtown_expansion/oldtown_heritage_ground_arcade_colonnade.glb",
        "assets/kits/sion/oldtown_expansion/oldtown_heritage_ground_rusticated_arch.glb",
        "assets/kits/sion/oldtown_expansion/oldtown_heritage_roof_chimney_valais.glb",
        "assets/kits/sion/oldtown_expansion/oldtown_heritage_roof_dormer_lucarne.glb",
        "assets/kits/sion/oldtown_expansion/oldtown_heritage_wall_juliette_balcony.glb",
        "assets/kits/sion/ronquoz_expansion/ronquoz_industrial_clerestory_bay.glb",
        "assets/kits/sion/ronquoz_expansion/ronquoz_industrial_loading_canopy.glb",
        "assets/kits/sion/ronquoz_expansion/ronquoz_industrial_office_entry.glb",
        "assets/kits/sion/ronquoz_expansion/ronquoz_industrial_roof_hvac.glb",
    ]

    seen_paths: set[str] = set()
    archetypes: list[tuple[int, str, str]] = []

    for kit in kits:
        for role in roles:
            if kit == "modern_commercial":
                stem = modern_commercial_stems[role]
                rel = f"assets/kits/sion/modern_commercial/{stem}.glb"
            else:
                stem = f"{kit}_{role}"
                rel = f"assets/kits/sion/{kit}/{stem}.glb"
            if rel in seen_paths:
                continue
            seen_paths.add(rel)
            archetypes.append((len(archetypes), stem, rel))

    for rel in optional_rel_paths:
        if rel in seen_paths:
            raise RuntimeError(f"Duplicate optional kit path: {rel}")
        seen_paths.add(rel)
        stem = Path(rel).stem
        archetypes.append((len(archetypes), stem, rel))

    if len(archetypes) != 45:
        raise RuntimeError(f"Expected 45 unique Brokkr kit archetypes, got {len(archetypes)}")
    return archetypes


def quat_to_mat4(q_xyzw: list[float]) -> np.ndarray:
    x, y, z, w = float(q_xyzw[0]), float(q_xyzw[1]), float(q_xyzw[2]), float(q_xyzw[3])
    n = math.sqrt(x * x + y * y + z * z + w * w)
    if n > 1e-12:
        x /= n
        y /= n
        z /= n
        w /= n
    else:
        x, y, z, w = 0.0, 0.0, 0.0, 1.0
    xx, yy, zz = x * x, y * y, z * z
    xy, xz, yz = x * y, x * z, y * z
    wx, wy, wz = w * x, w * y, w * z
    return np.array([
        [1.0 - 2.0 * (yy + zz), 2.0 * (xy - wz),       2.0 * (xz + wy),       0.0],
        [2.0 * (xy + wz),       1.0 - 2.0 * (xx + zz), 2.0 * (yz - wx),       0.0],
        [2.0 * (xz - wy),       2.0 * (yz + wx),       1.0 - 2.0 * (xx + yy), 0.0],
        [0.0,                   0.0,                   0.0,                   1.0],
    ], dtype=np.float64)


def parse_node_local_matrix(node: dict) -> np.ndarray:
    if "matrix" in node:
        m = node["matrix"]
        if len(m) != 16:
            raise RuntimeError(f"glTF node matrix length {len(m)} != 16")
        return np.array(m, dtype=np.float64).reshape(4, 4).T

    mat = np.eye(4, dtype=np.float64)
    if "scale" in node:
        sx, sy, sz = (float(v) for v in node["scale"])
        mat = np.diag([sx, sy, sz, 1.0]) @ mat
    if "rotation" in node:
        mat = quat_to_mat4(node["rotation"]) @ mat
    if "translation" in node:
        tx, ty, tz = (float(v) for v in node["translation"])
        t_mat = np.eye(4, dtype=np.float64)
        t_mat[:3, 3] = [tx, ty, tz]
        mat = t_mat @ mat
    return mat


def read_accessor_array(
    acc: dict,
    buffer_views: list[dict],
    bin_bytes: bytes,
    source_name: str,
) -> np.ndarray:
    bv_idx = acc.get("bufferView", -1)
    if bv_idx < 0 or bv_idx >= len(buffer_views):
        raise RuntimeError(f"{source_name}: accessor bufferView {bv_idx} out of range")
    bv = buffer_views[bv_idx]
    comp_type = acc["componentType"]
    acc_type = acc["type"]
    count = int(acc["count"])
    if comp_type not in COMP_DTYPE or acc_type not in TYPE_COMPS:
        raise RuntimeError(f"{source_name}: unsupported accessor ({comp_type}, {acc_type})")

    dt_str, comp_bytes = COMP_DTYPE[comp_type]
    comps = TYPE_COMPS[acc_type]
    elem_bytes = comp_bytes * comps
    stride = int(bv.get("byteStride", 0)) or elem_bytes
    offset = int(bv.get("byteOffset", 0)) + int(acc.get("byteOffset", 0))
    if count == 0:
        return np.zeros((0, comps) if comps > 1 else (0,), dtype=dt_str)

    required = offset + (count - 1) * stride + elem_bytes
    if offset < 0 or required > len(bin_bytes):
        raise RuntimeError(f"{source_name}: accessor exceeds BIN bounds ({required} > {len(bin_bytes)})")

    if stride == elem_bytes:
        arr = np.frombuffer(bin_bytes, dtype=dt_str, count=count * comps, offset=offset)
        return arr.reshape((count, comps)) if comps > 1 else arr.copy()

    raw_bytes = np.frombuffer(bin_bytes, dtype=np.uint8, count=(count - 1) * stride + elem_bytes, offset=offset)
    strided = np.lib.stride_tricks.as_strided(
        raw_bytes,
        shape=(count, elem_bytes),
        strides=(stride, 1),
    )
    packed = np.ascontiguousarray(strided)
    arr = packed.view(dt_str)
    return arr.reshape((count, comps)) if comps > 1 else arr.copy()


def load_glb_grouped_by_kit_slot(
    glb_path: Path,
) -> dict[int, tuple[list[np.ndarray], list[np.ndarray], list[np.ndarray], list[np.ndarray], list[np.ndarray]]]:
    data = glb_path.read_bytes()
    source_name = glb_path.name
    if len(data) < 12:
        raise RuntimeError(f"{source_name}: GLB too small")
    magic, version, total_len = struct.unpack_from("<III", data, 0)
    if magic != GLB_MAGIC or version != GLB_VERSION or total_len > len(data):
        raise RuntimeError(f"{source_name}: invalid GLB header")

    json_bytes: bytes | None = None
    bin_bytes: bytes = b""
    cursor = 12
    while cursor + 8 <= total_len:
        chunk_len, chunk_type = struct.unpack_from("<II", data, cursor)
        cursor += 8
        if cursor + chunk_len > total_len:
            raise RuntimeError(f"{source_name}: truncated chunk")
        if chunk_type == CHUNK_JSON and json_bytes is None:
            json_bytes = data[cursor:cursor + chunk_len]
        elif chunk_type == CHUNK_BIN and not bin_bytes:
            bin_bytes = data[cursor:cursor + chunk_len]
        cursor += chunk_len

    if json_bytes is None:
        raise RuntimeError(f"{source_name}: missing JSON chunk")

    doc = json.loads(json_bytes.decode("utf-8"))
    buffer_views = doc.get("bufferViews", [])
    accessors = doc.get("accessors", [])
    materials = doc.get("materials", [])
    meshes = doc.get("meshes", [])
    nodes = doc.get("nodes", [])

    mat_slots: list[int] = []
    for mat in materials:
        mname = (mat.get("name") or "").strip().lower()
        mat_slots.append(SEMANTIC_MATERIAL_MAP.get(mname, PAL_INSTANCE_WALL))

    scenes = doc.get("scenes", [])
    if scenes:
        sc_idx = int(doc.get("scene", 0))
        root_nodes = [int(i) for i in scenes[sc_idx].get("nodes", [])]
    else:
        root_nodes = list(range(len(nodes)))

    grouped: dict[int, tuple[list[np.ndarray], list[np.ndarray], list[np.ndarray], list[np.ndarray], list[np.ndarray]]] = {}
    vert_counts: dict[int, int] = {}

    def walk(node_idx: int, parent_world: np.ndarray, depth: int) -> None:
        if depth > 64 or node_idx < 0 or node_idx >= len(nodes):
            raise RuntimeError(f"{source_name}: invalid node traversal at {node_idx}")
        node = nodes[node_idx]
        world = parent_world @ parse_node_local_matrix(node)

        mesh_idx = node.get("mesh", -1)
        if mesh_idx is not None and mesh_idx >= 0:
            lin = world[:3, :3]
            trans = world[:3, 3]
            is_identity = np.allclose(world, np.eye(4, dtype=np.float64), atol=1e-7)
            mirrored = float(np.linalg.det(lin)) < 0.0
            nrm_mat = np.eye(3, dtype=np.float64) if is_identity else np.linalg.inv(lin).T

            for prim in meshes[mesh_idx].get("primitives", []):
                mode = int(prim.get("mode", 4))
                if mode != 4:
                    raise RuntimeError(f"{source_name}: unsupported primitive mode {mode}")
                attrs = prim.get("attributes", {})
                if "POSITION" not in attrs:
                    continue

                pos_acc = accessors[attrs["POSITION"]]
                if pos_acc["componentType"] != COMP_FLOAT or pos_acc["type"] != "VEC3":
                    raise RuntimeError(f"{source_name}: POSITION must be float32 VEC3")
                pos = read_accessor_array(pos_acc, buffer_views, bin_bytes, source_name).astype(np.float32)
                n_verts = pos.shape[0]
                if n_verts == 0:
                    continue
                if not is_identity:
                    pos = (pos.astype(np.float64) @ lin.T + trans).astype(np.float32)

                if "NORMAL" in attrs:
                    nrm_acc = accessors[attrs["NORMAL"]]
                    nrm = read_accessor_array(nrm_acc, buffer_views, bin_bytes, source_name).astype(np.float64)
                    if not is_identity:
                        nrm = nrm @ nrm_mat.T
                    lens = np.linalg.norm(nrm, axis=1, keepdims=True)
                    nrm = np.where(lens > 1e-6, nrm / np.maximum(lens, 1e-6), np.array([[0.0, 0.0, 1.0]])).astype(np.float32)
                else:
                    nrm = np.tile(np.array([[0.0, 0.0, 1.0]], dtype=np.float32), (n_verts, 1))

                if "TEXCOORD_0" in attrs:
                    uv_acc = accessors[attrs["TEXCOORD_0"]]
                    uv_raw = read_accessor_array(uv_acc, buffer_views, bin_bytes, source_name)
                    if uv_acc["componentType"] == COMP_FLOAT:
                        uv = uv_raw.astype(np.float32)
                    elif uv_acc["componentType"] == COMP_UBYTE:
                        uv = (uv_raw.astype(np.float32) / 255.0)
                    elif uv_acc["componentType"] == COMP_USHORT:
                        uv = (uv_raw.astype(np.float32) / 65535.0)
                    else:
                        uv = np.zeros((n_verts, 2), dtype=np.float32)
                else:
                    uv = np.zeros((n_verts, 2), dtype=np.float32)

                # Edge AO in COLOR_0.b clamped to [0.25, 1.0] (default 0.95), matching SionKitGlbDecoder.cs:605-622
                if "COLOR_0" in attrs:
                    col_acc = accessors[attrs["COLOR_0"]]
                    col_raw = read_accessor_array(col_acc, buffer_views, bin_bytes, source_name)
                    if col_raw.ndim == 2 and col_raw.shape[1] >= 3:
                        b_col = col_raw[:, 2].astype(np.float32)
                        if col_acc["componentType"] == COMP_UBYTE:
                            ao = b_col / 255.0
                        elif col_acc["componentType"] == COMP_USHORT:
                            ao = b_col / 65535.0
                        elif col_acc["componentType"] == COMP_FLOAT:
                            ao = b_col
                        else:
                            ao = np.full(n_verts, 0.95, dtype=np.float32)
                        ao = np.clip(ao, 0.25, 1.0)
                    else:
                        ao = np.full(n_verts, 0.95, dtype=np.float32)
                else:
                    ao = np.full(n_verts, 0.95, dtype=np.float32)

                mat_idx = int(prim.get("material", -1))
                kit_slot = mat_slots[mat_idx] if 0 <= mat_idx < len(mat_slots) else PAL_INSTANCE_WALL

                attr = np.zeros((n_verts, 4), dtype=np.uint8)
                attr[:, 0] = np.uint8(kit_slot)
                attr[:, 1] = np.clip(np.round(ao * 255.0), 63, 255).astype(np.uint8)

                if "indices" in prim:
                    idx_acc = accessors[prim["indices"]]
                    idx = read_accessor_array(idx_acc, buffer_views, bin_bytes, source_name).astype(np.uint32).reshape(-1)
                else:
                    idx = np.arange(n_verts, dtype=np.uint32)

                tri_count = idx.size // 3
                if tri_count == 0:
                    continue
                idx = idx[: tri_count * 3].reshape(-1, 3)
                if mirrored:
                    idx = idx[:, [0, 2, 1]]
                idx_flat = idx.reshape(-1)

                if kit_slot not in grouped:
                    grouped[kit_slot] = ([], [], [], [], [])
                    vert_counts[kit_slot] = 0

                base_v = vert_counts[kit_slot]
                g_pos, g_nrm, g_uv, g_attr, g_idx = grouped[kit_slot]
                g_pos.append(pos)
                g_nrm.append(nrm)
                g_uv.append(uv)
                g_attr.append(attr)
                g_idx.append(idx_flat + np.uint32(base_v))
                vert_counts[kit_slot] = base_v + n_verts

        for child_idx in node.get("children", []):
            walk(int(child_idx), world, depth + 1)

    ident = np.eye(4, dtype=np.float64)
    for rn in root_nodes:
        walk(rn, ident, 0)

    return grouped


def build_rfol_bytes(
    pos_list: list[np.ndarray],
    nrm_list: list[np.ndarray],
    uv_list: list[np.ndarray],
    attr_list: list[np.ndarray],
    idx_list: list[np.ndarray],
    kit_slot: int,
) -> tuple[bytes, int, int]:
    pos = np.concatenate(pos_list, axis=0)
    nrm = np.concatenate(nrm_list, axis=0)
    uv = np.concatenate(uv_list, axis=0)
    attr = np.concatenate(attr_list, axis=0)
    idx = np.concatenate(idx_list, axis=0).astype(np.uint32, copy=False)

    verts = np.zeros(pos.shape[0], dtype=INPUT_VERTEX_DTYPE)
    verts["pos"] = pos
    verts["normal"] = nrm
    verts["uv"] = uv
    verts["attr"] = attr

    header = struct.pack("<IIB", verts.shape[0], idx.shape[0], kit_slot & 0xFF)
    return header + verts.tobytes() + idx.tobytes(), int(verts.shape[0]), int(idx.shape[0] // 3)


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument(
        "--clod-bake",
        type=Path,
        default=Path(r"F:\Temp\clod_bake_build\Release\clod_bake.exe"),
    )
    parser.add_argument(
        "--repo-root",
        type=Path,
        default=Path(__file__).resolve().parents[4],
    )
    args = parser.parse_args()

    t0 = time.perf_counter()
    repo_root: Path = args.repo_root
    sion_dir = repo_root / "assets" / "maps" / "sion"
    sion_dir.mkdir(parents=True, exist_ok=True)
    out_clod = sion_dir / "city_kit.clod"
    out_meta = sion_dir / "city_kit_meta.json"

    archetypes = enumerate_unique_kit_archetypes()
    total_lod0_tris = 0

    with tempfile.TemporaryDirectory(prefix="rtd_kit_pack_") as tmp:
        tmp_dir = Path(tmp)
        entries: list[dict] = []

        for arch_idx, name, rel_glb in archetypes:
            glb_path = repo_root / rel_glb
            if not glb_path.is_file():
                raise FileNotFoundError(f"Missing Brokkr kit GLB: {glb_path}")

            grouped = load_glb_grouped_by_kit_slot(glb_path)
            if not grouped:
                raise RuntimeError(f"Kit GLB produced zero triangles: {glb_path}")

            arch_tris = 0
            arch_verts = 0
            for kit_slot in sorted(grouped.keys()):
                pos_l, nrm_l, uv_l, attr_l, idx_l = grouped[kit_slot]
                rfol_bytes, v_cnt, t_cnt = build_rfol_bytes(pos_l, nrm_l, uv_l, attr_l, idx_l, kit_slot)
                rfol_path = tmp_dir / f"arch{arch_idx:02d}_slot{kit_slot:02d}.rfol"
                rfol_path.write_bytes(rfol_bytes)
                entries.append({
                    "archetypeIdx": arch_idx,
                    "name": name,
                    "relativeGlbPath": rel_glb,
                    "kitSlot": kit_slot,
                    "path": str(rfol_path),
                })
                arch_verts += v_cnt
                arch_tris += t_cnt

            total_lod0_tris += arch_tris
            print(f"  [KitGen] arch={arch_idx:2d} {name:42s}: mats={len(grouped):2d}, tris={arch_tris:5,d}, verts={arch_verts:5,d}")

        manifest_path = tmp_dir / "kit_manifest.json"
        manifest_path.write_text(json.dumps({"entries": entries}, indent=2), encoding="utf-8")

        print(f"[KitClod] Total LOD0 triangles across {len(archetypes)} archetypes: {total_lod0_tris:,d} ({len(entries)} material buckets). Invoking clod_bake...")
        cmd = [
            str(args.clod_bake),
            "--kit-pack", str(manifest_path),
            "-o", str(out_clod),
            "--meta-out", str(out_meta),
            "--partition-size", "16",
        ]
        subprocess.run(cmd, check=True)

    dt = time.perf_counter() - t0
    clod_bytes = out_clod.read_bytes()
    clod_sz = len(clod_bytes)
    magic, ver, flags, cl_cnt, pg_cnt, pin_cnt, pg_max, max_v, max_t, bx0, by0, bz0, bx1, by1, bz1, root_cnt, max_lod, vstride, mat_cnt = struct.unpack_from(
        "<IIIIIIIHHffffffIBBH", clod_bytes, 0
    )
    span_x = bx1 - bx0
    span_y = by1 - by0
    span_z = bz1 - bz0
    qstep_mm = (span_x / 65535.0 * 1000.0, span_y / 65535.0 * 1000.0, span_z / 65535.0 * 1000.0)
    meta = json.loads(out_meta.read_text(encoding="utf-8"))

    print(
        f"[KitClod] Done in {dt:.2f}s -> {out_clod} ({clod_sz:,d} B = {clod_sz / (1024 * 1024):.2f} MiB)\n"
        f"  archetypes={len(meta['archetypes'])}, clusters={cl_cnt} (roots={root_cnt}), maxLod={max_lod}, materials={mat_cnt}\n"
        f"  pages={pg_cnt} (pinned={pin_cnt}, budget headroom vs 1536 ClusterPageCache slots: {1536 - pg_cnt} free)\n"
        f"  bounds=({bx0:.4f}, {by0:.4f}, {bz0:.4f})..({bx1:.4f}, {by1:.4f}, {bz1:.4f})\n"
        f"  quantStepMm=({qstep_mm[0]:.5f}, {qstep_mm[1]:.5f}, {qstep_mm[2]:.5f}), maxQuantStepMm={max(qstep_mm):.5f}"
    )


if __name__ == "__main__":
    main()
