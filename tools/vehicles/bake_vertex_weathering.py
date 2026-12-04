"""Bake geometric weathering vertex attributes (COLOR_0) into Brokkr vehicle GLBs.

Writes COLOR_0 (VEC4 normalized UNSIGNED_BYTE) onto every mesh primitive:
  R = geometric cavity AO (0 = deep crevice, 1 = open exposed face)
  G = convex dihedral edge curvature (0 = flat, 1 = sharp exposed edge)
  B = connected-component per-island hash (0..1)
  A = normalized rest-pose height above minY (meters / 6.0, clamped 0..1)

Pure numpy + struct; runs in < 1s per vehicle and is idempotent on re-run.
Preserves all glTF nodes, transforms, materials, hardpoint anchors, joints, and bounds.

Usage:
  python tools/vehicles/bake_vertex_weathering.py paladin jackal
  python tools/vehicles/bake_vertex_weathering.py --all
"""
from __future__ import annotations

import argparse
import json
import math
import struct
import time
from pathlib import Path
from typing import Any

import numpy as np

REPO_ROOT = Path(__file__).resolve().parents[2]
VEHICLES_DIR = REPO_ROOT / "assets" / "vehicles"

ALL_VEHICLES = (
    "jackal", "mule", "ferret", "hornet", "mammoth", "ironclad", "anvil", "condor",
    "breaker", "paladin", "raptor", "manticore", "bastion", "spectre", "kestrel",
)


# ---------------------------------------------------------------------------
# glTF / GLB helpers
# ---------------------------------------------------------------------------

def _node_local_matrix(node: dict[str, Any]) -> np.ndarray:
    if "matrix" in node:
        return np.array(node["matrix"], dtype=np.float64).reshape(4, 4).T
    m = np.eye(4, dtype=np.float64)
    if "scale" in node:
        sx, sy, sz = node["scale"]
        m = m @ np.diag([sx, sy, sz, 1.0])
    if "rotation" in node:
        qx, qy, qz, qw = node["rotation"]
        xx, yy, zz = qx * qx, qy * qy, qz * qz
        xy, xz, yz = qx * qy, qx * qz, qy * qz
        wx, wy, wz = qw * qx, qw * qy, qw * qz
        r = np.array([
            [1 - 2 * (yy + zz), 2 * (xy - wz), 2 * (xz + wy), 0.0],
            [2 * (xy + wz), 1 - 2 * (xx + zz), 2 * (yz - wx), 0.0],
            [2 * (xz - wy), 2 * (yz + wx), 1 - 2 * (xx + yy), 0.0],
            [0.0, 0.0, 0.0, 1.0],
        ], dtype=np.float64)
        m = r @ m
    if "translation" in node:
        tx, ty, tz = node["translation"]
        m[:3, 3] = [tx, ty, tz]
    return m


def _read_accessor(
    accessors: list[dict[str, Any]],
    buffer_views: list[dict[str, Any]],
    bin_blob: bytes,
    acc_idx: int,
) -> np.ndarray:
    acc = accessors[acc_idx]
    bv = buffer_views[acc["bufferView"]]
    off = bv.get("byteOffset", 0) + acc.get("byteOffset", 0)
    count = acc["count"]
    ct = acc["componentType"]
    typ = acc["type"]
    if typ == "VEC3" and ct == 5126:
        stride = bv.get("byteStride", 12)
        if stride == 12:
            return np.frombuffer(bin_blob, dtype="<f4", count=count * 3, offset=off).reshape(count, 3).astype(np.float64)
        raw = np.frombuffer(bin_blob, dtype=np.uint8, count=count * stride, offset=off).reshape(count, stride)
        return raw[:, :12].view("<f4").reshape(count, 3).astype(np.float64)
    if typ == "SCALAR":
        dtype = {5121: np.uint8, 5123: "<u2", 5125: "<u4"}[ct]
        stride = bv.get("byteStride", np.dtype(dtype).itemsize)
        if stride == np.dtype(dtype).itemsize:
            return np.frombuffer(bin_blob, dtype=dtype, count=count, offset=off).astype(np.int64)
        item = np.dtype(dtype).itemsize
        raw = np.frombuffer(bin_blob, dtype=np.uint8, count=count * stride, offset=off).reshape(count, stride)
        return raw[:, :item].view(dtype).reshape(count).astype(np.int64)
    raise ValueError(f"Unsupported accessor type={typ} componentType={ct}")


def _splitmix64_hash(a: int, b: int, c: int) -> float:
    x = (a * 0x9E3779B97F4A7C15 + b * 0xBF58476D1CE4E5B9 + c * 0x94D049BB133111EB) & 0xFFFFFFFFFFFFFFFF
    x = ((x ^ (x >> 30)) * 0xBF58476D1CE4E5B9) & 0xFFFFFFFFFFFFFFFF
    x = ((x ^ (x >> 27)) * 0x94D049BB133111EB) & 0xFFFFFFFFFFFFFFFF
    x = x ^ (x >> 31)
    return float((x >> 40) & 0xFFFFFF) / float(0x1000000)


# ---------------------------------------------------------------------------
# Fast geometric operators (pure numpy)
# ---------------------------------------------------------------------------

def _weld_positions(pos: np.ndarray) -> tuple[np.ndarray, int]:
    """Quantize positions to 0.1 mm and return (weld_id_per_vert, unique_count)."""
    q = np.round(pos * 10000.0).astype(np.int64)
    # View rows as structured void for fast single-pass np.unique
    q_contig = np.ascontiguousarray(q)
    view = q_contig.view([("x", np.int64), ("y", np.int64), ("z", np.int64)]).ravel()
    _, inv = np.unique(view, return_inverse=True)
    return inv.astype(np.int64), int(inv.max()) + 1 if len(inv) else 0


def _connected_components(n_weld: int, tris_weld: np.ndarray) -> np.ndarray:
    """Fast union-find connected components on welded vertex indices."""
    parent = list(range(n_weld))

    def find(x: int) -> int:
        while parent[x] != x:
            parent[x] = parent[parent[x]]
            x = parent[x]
        return x

    for a, b, c in tris_weld.tolist():
        ra, rb, rc = find(a), find(b), find(c)
        if ra != rb:
            parent[rb] = ra
        if ra != rc:
            parent[rc] = ra

    roots = np.empty(n_weld, dtype=np.int64)
    root_map: dict[int, int] = {}
    nxt = 0
    for i in range(n_weld):
        r = find(i)
        cid = root_map.get(r)
        if cid is None:
            cid = nxt
            root_map[r] = cid
            nxt += 1
        roots[i] = cid
    return roots


def _dihedral_edge_and_crevice(
    pos: np.ndarray,
    nrm: np.ndarray,
    tris: np.ndarray,
    weld_id: np.ndarray,
    n_weld: int,
) -> tuple[np.ndarray, np.ndarray]:
    """Compute (convex_edge_curvature, local_concave_ao) per vertex."""
    edge_out = np.zeros(len(pos), dtype=np.float32)
    conc_ao = np.ones(len(pos), dtype=np.float32)
    if len(tris) == 0 or n_weld == 0:
        return edge_out, conc_ao

    v0 = pos[tris[:, 0]]
    v1 = pos[tris[:, 1]]
    v2 = pos[tris[:, 2]]
    fn_raw = np.cross(v1 - v0, v2 - v0)
    fn_len = np.linalg.norm(fn_raw, axis=1, keepdims=True)
    valid_tri = (fn_len[:, 0] > 1e-12)
    fn = np.divide(fn_raw, np.maximum(fn_len, 1e-12))
    fc = (v0 + v1 + v2) / 3.0

    wt = weld_id[tris]  # (T, 3)
    t_idx = np.arange(len(tris), dtype=np.int64)

    e0 = np.stack([np.minimum(wt[:, 0], wt[:, 1]), np.maximum(wt[:, 0], wt[:, 1]), t_idx], axis=1)
    e1 = np.stack([np.minimum(wt[:, 1], wt[:, 2]), np.maximum(wt[:, 1], wt[:, 2]), t_idx], axis=1)
    e2 = np.stack([np.minimum(wt[:, 2], wt[:, 0]), np.maximum(wt[:, 2], wt[:, 0]), t_idx], axis=1)
    edges = np.concatenate([e0, e1, e2], axis=0)
    # Remove degenerate edges
    edges = edges[edges[:, 0] != edges[:, 1]]
    if len(edges) == 0:
        return edge_out, conc_ao

    order = np.lexsort((edges[:, 1], edges[:, 0]))
    edges = edges[order]

    same = (edges[:-1, 0] == edges[1:, 0]) & (edges[:-1, 1] == edges[1:, 1])
    idx_a = edges[:-1, 2][same]
    idx_b = edges[1:, 2][same]
    eu = edges[:-1, 0][same]
    ev = edges[:-1, 1][same]

    both_valid = valid_tri[idx_a] & valid_tri[idx_b]
    idx_a, idx_b, eu, ev = idx_a[both_valid], idx_b[both_valid], eu[both_valid], ev[both_valid]

    weld_convex_sum = np.zeros(n_weld, dtype=np.float32)
    weld_convex_cnt = np.zeros(n_weld, dtype=np.float32)
    weld_convex_max = np.zeros(n_weld, dtype=np.float32)
    weld_concave = np.zeros(n_weld, dtype=np.float32)

    if len(idx_a) > 0:
        na = fn[idx_a]
        nb = fn[idx_b]
        dots = np.clip(np.sum(na * nb, axis=1), -1.0, 1.0)
        angles = np.arccos(dots)  # radians [0, pi]
        delta_c = fc[idx_b] - fc[idx_a]
        # Convex if triangle B center lies behind triangle A's front plane
        proj_a = np.sum(na * delta_c, axis=1)
        proj_b = np.sum(nb * (-delta_c), axis=1)
        sign_val = 0.5 * (proj_a + proj_b)

        is_convex = (sign_val < -1e-5) & (angles > 0.55)
        is_concave = (sign_val > 1e-5) & (angles > 0.28)

        convex_val = np.where(is_convex, np.clip((angles - 0.55) / 0.95, 0.0, 1.0), 0.0).astype(np.float32)
        concave_val = np.where(is_concave, np.clip((angles - 0.28) / 1.20, 0.0, 1.0), 0.0).astype(np.float32)

        np.add.at(weld_convex_sum, eu, convex_val)
        np.add.at(weld_convex_sum, ev, convex_val)
        np.add.at(weld_convex_cnt, eu, 1.0)
        np.add.at(weld_convex_cnt, ev, 1.0)
        np.maximum.at(weld_convex_max, eu, convex_val)
        np.maximum.at(weld_convex_max, ev, convex_val)
        np.maximum.at(weld_concave, eu, concave_val)
        np.maximum.at(weld_concave, ev, concave_val)

    weld_convex_mean = np.divide(weld_convex_sum, np.maximum(weld_convex_cnt, 1.0))
    weld_convex = 0.55 * weld_convex_mean + 0.45 * weld_convex_max
    edge_out = weld_convex[weld_id]
    conc_ao = np.clip(1.0 - 0.55 * weld_concave[weld_id], 0.35, 1.0).astype(np.float32)
    return edge_out, conc_ao


def _compute_voxel_ao(
    all_wpos: np.ndarray,
    all_wnrm: np.ndarray,
    sample_pts: np.ndarray,
) -> np.ndarray:
    """Fast 3D spatial occupancy ray-marched AO across the whole rest-pose vehicle."""
    if len(all_wpos) == 0 or len(sample_pts) == 0:
        return np.ones(len(all_wpos), dtype=np.float32)

    bmin = sample_pts.min(axis=0)
    bmax = sample_pts.max(axis=0)
    extent = np.maximum(bmax - bmin, 0.2)
    max_ext = float(extent.max())
    voxel = max(0.075, max_ext / 84.0)
    pad = voxel * 8.0
    origin = bmin - pad
    dims = np.ceil((extent + 2.0 * pad) / voxel).astype(np.int64)
    nx, ny, nz = int(dims[0]), int(dims[1]), int(dims[2])

    grid = np.zeros((nx, ny, nz), dtype=np.uint8)
    idx = np.floor((sample_pts - origin) / voxel).astype(np.int64)
    idx[:, 0] = np.clip(idx[:, 0], 0, nx - 1)
    idx[:, 1] = np.clip(idx[:, 1], 0, ny - 1)
    idx[:, 2] = np.clip(idx[:, 2], 0, nz - 1)
    grid[idx[:, 0], idx[:, 1], idx[:, 2]] = 1
    grid_flat = grid.ravel()
    sy = nz
    sx = ny * nz

    # 18 well-distributed unit ray directions (6 axial + 12 diagonal)
    raw_dirs = [
        (1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1),
        (1, 1, 0), (-1, 1, 0), (1, -1, 0), (-1, -1, 0),
        (1, 0, 1), (-1, 0, 1), (1, 0, -1), (-1, 0, -1),
        (0, 1, 1), (0, -1, 1), (0, 1, -1), (0, -1, -1),
    ]
    dirs = np.array(raw_dirs, dtype=np.float32)
    dirs /= np.linalg.norm(dirs, axis=1, keepdims=True)

    # Start rays slightly outside the vertex surface to prevent self-hit
    p0 = all_wpos.astype(np.float32) + all_wnrm.astype(np.float32) * (1.35 * voxel)
    steps = np.array([0.14, 0.25, 0.38, 0.54, 0.72], dtype=np.float32)
    step_weights = np.array([1.0, 0.85, 0.65, 0.45, 0.28], dtype=np.float32)

    nrm_f = all_wnrm.astype(np.float32)
    inv_vox = np.float32(1.0 / voxel)
    orig_f = origin.astype(np.float32)

    occ_acc = np.zeros(len(all_wpos), dtype=np.float32)
    weight_acc = np.zeros(len(all_wpos), dtype=np.float32)

    for d in dirs:
        cos_w = np.maximum(nrm_f @ d, 0.0)
        active = cos_w > 0.08
        if not np.any(active):
            continue
        w_act = cos_w[active]
        p_act = p0[active]
        hit_max = np.zeros(len(p_act), dtype=np.float32)

        for st, sw in zip(steps, step_weights):
            q = p_act + d * st
            gx = np.floor((q[:, 0] - orig_f[0]) * inv_vox).astype(np.int64)
            gy = np.floor((q[:, 1] - orig_f[1]) * inv_vox).astype(np.int64)
            gz = np.floor((q[:, 2] - orig_f[2]) * inv_vox).astype(np.int64)
            inside = (gx >= 0) & (gx < nx) & (gy >= 0) & (gy < ny) & (gz >= 0) & (gz < nz)
            if not np.any(inside):
                continue
            flat_i = np.where(inside, gx * sx + gy * sy + gz, 0)
            occ = grid_flat[flat_i] & inside
            hit_max = np.maximum(hit_max, occ.astype(np.float32) * sw)

        occ_acc[active] += hit_max * w_act
        weight_acc[active] += w_act

    raw_occ = np.divide(occ_acc, np.maximum(weight_acc, 1e-4))
    return np.clip(1.0 - raw_occ * 0.92, 0.06, 1.0).astype(np.float32)


# ---------------------------------------------------------------------------
# GLB baker
# ---------------------------------------------------------------------------

def bake_glb(glb_path: Path) -> dict[str, Any]:
    t0 = time.perf_counter()
    data = glb_path.read_bytes()
    magic, version, total_len = struct.unpack_from("<III", data, 0)
    if magic != 0x46546C67 or version != 2 or total_len != len(data):
        raise ValueError(f"Invalid GLB header in {glb_path}")
    json_len, json_type = struct.unpack_from("<II", data, 12)
    if json_type != 0x4E4F534A:
        raise ValueError(f"Expected JSON chunk in {glb_path}")
    gltf = json.loads(data[20 : 20 + json_len].decode("utf-8"))

    bin_off = 20 + json_len
    b_len, b_type = struct.unpack_from("<II", data, bin_off)
    if b_type != 0x004E4942:
        raise ValueError(f"Expected BIN chunk in {glb_path}")
    bin_blob = data[bin_off + 8 : bin_off + 8 + b_len]

    # Idempotency: if we previously baked COLOR_0 into this GLB, trim back to the base BIN/views/accessors
    extras = gltf.get("extras") or {}
    if "rtd.color0_base_bin_len" in extras:
        base_bin_len = int(extras["rtd.color0_base_bin_len"])
        base_bv_count = int(extras["rtd.color0_base_bv_count"])
        base_acc_count = int(extras["rtd.color0_base_acc_count"])
        bin_blob = bin_blob[:base_bin_len]
        gltf["bufferViews"] = gltf["bufferViews"][:base_bv_count]
        gltf["accessors"] = gltf["accessors"][:base_acc_count]
        for mesh in gltf.get("meshes", []):
            for prim in mesh.get("primitives", []):
                prim.get("attributes", {}).pop("COLOR_0", None)
    else:
        base_bin_len = len(bin_blob)
        base_bv_count = len(gltf.get("bufferViews", []))
        base_acc_count = len(gltf.get("accessors", []))

    nodes = gltf.get("nodes", [])
    meshes = gltf.get("meshes", [])
    accessors = gltf.get("accessors", [])
    buffer_views = gltf.get("bufferViews", [])
    scenes = gltf.get("scenes", [])
    root_indices = scenes[gltf.get("scene", 0)]["nodes"] if scenes else list(range(len(nodes)))

    # Map each mesh index to its first scene node's world matrix
    mesh_world: dict[int, np.ndarray] = {}

    def walk(node_idx: int, parent_mat: np.ndarray) -> None:
        node = nodes[node_idx]
        world = parent_mat @ _node_local_matrix(node)
        if "mesh" in node and node["mesh"] not in mesh_world:
            mesh_world[node["mesh"]] = world
        for c in node.get("children", []):
            walk(c, world)

    ident = np.eye(4, dtype=np.float64)
    for r_idx in root_indices:
        walk(r_idx, ident)

    # Pass 1: Read all primitives, compute rest-pose world positions/normals, edges, islands, and surface samples
    prim_records: list[dict[str, Any]] = []
    wpos_chunks: list[np.ndarray] = []
    wnrm_chunks: list[np.ndarray] = []
    sample_chunks: list[np.ndarray] = []
    global_min_y = math.inf
    vert_cursor = 0

    for m_idx, mesh in enumerate(meshes):
        wmat = mesh_world.get(m_idx, ident)
        rot_lin = wmat[:3, :3]
        det = float(np.linalg.det(rot_lin))
        nrm_mat = np.linalg.inv(rot_lin).T if abs(det) > 1e-12 else rot_lin

        for p_idx, prim in enumerate(mesh.get("primitives", [])):
            attrs = prim.get("attributes", {})
            if "POSITION" not in attrs:
                continue
            pos = _read_accessor(accessors, buffer_views, bin_blob, attrs["POSITION"])
            vcount = len(pos)
            if vcount == 0:
                continue
            if "NORMAL" in attrs:
                nrm = _read_accessor(accessors, buffer_views, bin_blob, attrs["NORMAL"])
            else:
                nrm = np.tile(np.array([0.0, 1.0, 0.0]), (vcount, 1))

            if prim.get("mode", 4) == 4:
                if "indices" in prim:
                    tris = _read_accessor(accessors, buffer_views, bin_blob, prim["indices"]).reshape(-1, 3)
                else:
                    tris = np.arange((vcount // 3) * 3, dtype=np.int64).reshape(-1, 3)
            else:
                tris = np.empty((0, 3), dtype=np.int64)

            wpos = pos @ rot_lin.T + wmat[:3, 3]
            wnrm = nrm @ nrm_mat.T
            wnrm_len = np.linalg.norm(wnrm, axis=1, keepdims=True)
            wnrm = np.divide(wnrm, np.maximum(wnrm_len, 1e-12))

            global_min_y = min(global_min_y, float(wpos[:, 1].min()))

            weld_id, n_weld = _weld_positions(pos)
            if len(tris) > 0 and n_weld > 0:
                comp_weld = _connected_components(n_weld, weld_id[tris])
                max_c = int(comp_weld.max()) + 1
                comp_hashes = np.array([_splitmix64_hash(m_idx, p_idx, c) for c in range(max_c)], dtype=np.float32)
                island_hash = comp_hashes[comp_weld[weld_id]]
            else:
                island_hash = np.full(vcount, _splitmix64_hash(m_idx, p_idx, 0), dtype=np.float32)

            edge_curv, local_conc_ao = _dihedral_edge_and_crevice(pos, nrm, tris, weld_id, n_weld)

            # Surface samples for voxel AO (vertices + face centroids + edge midpoints)
            sample_chunks.append(wpos)
            if len(tris) > 0:
                tv0, tv1, tv2 = wpos[tris[:, 0]], wpos[tris[:, 1]], wpos[tris[:, 2]]
                sample_chunks.append((tv0 + tv1 + tv2) / 3.0)
                sample_chunks.append((tv0 + tv1) * 0.5)
                sample_chunks.append((tv1 + tv2) * 0.5)
                sample_chunks.append((tv2 + tv0) * 0.5)

            wpos_chunks.append(wpos)
            wnrm_chunks.append(wnrm)
            prim_records.append({
                "prim": prim,
                "vcount": vcount,
                "vstart": vert_cursor,
                "edge": edge_curv,
                "local_ao": local_conc_ao,
                "island": island_hash,
            })
            vert_cursor += vcount

    if not prim_records:
        raise RuntimeError(f"No mesh primitives found in {glb_path}")

    all_wpos = np.concatenate(wpos_chunks, axis=0)
    all_wnrm = np.concatenate(wnrm_chunks, axis=0)
    all_samples = np.concatenate(sample_chunks, axis=0)

    # Pass 2: Global 3D voxel ambient occlusion
    voxel_ao = _compute_voxel_ao(all_wpos, all_wnrm, all_samples)
    rest_height = np.clip((all_wpos[:, 1] - global_min_y) / 6.0, 0.0, 1.0).astype(np.float32)

    # Pass 3: Append COLOR_0 bufferViews & accessors cleanly
    new_bin = bytearray(bin_blob)
    if len(new_bin) % 4 != 0:
        new_bin.extend(b"\x00" * (4 - (len(new_bin) % 4)))

    ao_vals = []
    edge_vals = []
    for rec in prim_records:
        s, n = rec["vstart"], rec["vcount"]
        ao = np.clip(voxel_ao[s : s + n] * rec["local_ao"], 0.0, 1.0)
        edge = rec["edge"]
        island = rec["island"]
        h = rest_height[s : s + n]
        ao_vals.append(ao)
        edge_vals.append(edge)

        rgba = np.stack([ao, edge, island, h], axis=1)
        rgba_u8 = np.clip(np.round(rgba * 255.0), 0, 255).astype(np.uint8)
        raw_bytes = rgba_u8.tobytes()

        byte_off = len(new_bin)
        new_bin.extend(raw_bytes)
        if len(new_bin) % 4 != 0:
            new_bin.extend(b"\x00" * (4 - (len(new_bin) % 4)))

        bv_idx = len(buffer_views)
        buffer_views.append({
            "buffer": 0,
            "byteOffset": byte_off,
            "byteLength": len(raw_bytes),
            "target": 34962,  # ARRAY_BUFFER
        })
        acc_idx = len(accessors)
        accessors.append({
            "bufferView": bv_idx,
            "byteOffset": 0,
            "componentType": 5121,  # UNSIGNED_BYTE
            "normalized": True,
            "count": n,
            "type": "VEC4",
        })
        rec["prim"]["attributes"]["COLOR_0"] = acc_idx

    gltf["buffers"][0]["byteLength"] = len(new_bin)
    gltf.setdefault("extras", {})
    gltf["extras"]["rtd.color0_base_bin_len"] = base_bin_len
    gltf["extras"]["rtd.color0_base_bv_count"] = base_bv_count
    gltf["extras"]["rtd.color0_base_acc_count"] = base_acc_count

    json_bytes = json.dumps(gltf, separators=(",", ":")).encode("utf-8")
    if len(json_bytes) % 4 != 0:
        json_bytes += b" " * (4 - (len(json_bytes) % 4))
    if len(new_bin) % 4 != 0:
        new_bin.extend(b"\x00" * (4 - (len(new_bin) % 4)))

    total_out = 12 + 8 + len(json_bytes) + 8 + len(new_bin)
    out = bytearray()
    out.extend(struct.pack("<III", 0x46546C67, 2, total_out))
    out.extend(struct.pack("<II", len(json_bytes), 0x4E4F534A))
    out.extend(json_bytes)
    out.extend(struct.pack("<II", len(new_bin), 0x004E4942))
    out.extend(new_bin)

    glb_path.write_bytes(bytes(out))
    elapsed = time.perf_counter() - t0
    all_ao = np.concatenate(ao_vals)
    all_edge = np.concatenate(edge_vals)
    return {
        "verts": vert_cursor,
        "prims": len(prim_records),
        "elapsed_s": elapsed,
        "ao_min": float(all_ao.min()),
        "ao_mean": float(all_ao.mean()),
        "edge_mean": float(all_edge.mean()),
        "edge_gt_03": float((all_edge > 0.3).mean()),
        "size_kib": len(out) / 1024.0,
    }


def main() -> int:
    parser = argparse.ArgumentParser(description="Bake COLOR_0 weathering attributes onto vehicle GLBs.")
    parser.add_argument("vehicles", nargs="*", help="Vehicle IDs to bake (e.g. paladin jackal).")
    parser.add_argument("--all", action="store_true", help="Bake all 15 vehicles.")
    args = parser.parse_args()

    targets = ALL_VEHICLES if args.all else (tuple(args.vehicles) if args.vehicles else ("paladin", "jackal"))
    for vid in targets:
        glb_path = VEHICLES_DIR / vid / f"{vid}.glb"
        if not glb_path.is_file():
            raise FileNotFoundError(f"Missing vehicle GLB: {glb_path}")
        stats = bake_glb(glb_path)
        print(
            f"Baked {vid:10s} | verts={stats['verts']:6d} | prims={stats['prims']:3d} "
            f"| {stats['elapsed_s']:.3f}s | ao=[{stats['ao_min']:.2f}, mean={stats['ao_mean']:.2f}] "
            f"| edge>0.3={stats['edge_gt_03']*100:.1f}% | {stats['size_kib']:.1f} KiB"
        )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
