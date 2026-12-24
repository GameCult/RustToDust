#!/usr/bin/env python3
"""
Offline 2-level sparse 8^3 + horizon prefiltered brickmap baker (.rbrk v2) for Sion Brokkr architectural kit GLBs.

Pure Python + NumPy (reads .glb directly, zero Blender overhead).
Voxelizes each kit piece at 2 cm resolution (0.02 m) with conservative closest-point-on-triangle
coverage (radius = 0.5 * sqrt(3) * voxel_size) so thin shutters, mullions, and ironwork never
pinhole, interpolates smooth vertex normals and COLOR_0.b AO, Cigolle-2014 octahedral-encodes
normals into uint8[2], packs occupied 8^3 bricks into a power-of-2 3D brick pool (mip 0/1/2:
2/4/8 cm), builds 16 cm coarse_vox_tex (mip 2 -> 1^3) plus 3 full-mip-chain linearly-filterable
prefiltered coarse 3D textures (normals+occ, semantic weights+AO, fixed PBR RGB+rough) down to
1x1x1 for horizon rendering, and writes ZLib-compressed .rbrk v2 alongside each .glb.
"""

from __future__ import annotations

import argparse
import glob
import json
import math
import struct
import zlib
from pathlib import Path
from typing import Dict, List, Tuple

import numpy as np

RBRK_MAGIC = b"RBRK"
RBRK_VERSION = 2
HEADER_STRUCT = struct.Struct("<4sI3f3ff3H3HIII2H")
assert HEADER_STRUCT.size == 64

# Exact linear RGB + roughness table matching get_palette_pbr() in client/sion_building_common.gdshaderinc:71-102.
PALETTE_PBR_RGB = np.array(
    [
        [0.0516, 0.0433, 0.0358],  # 0
        [0.1332, 0.1056, 0.0760],  # 1
        [0.5954, 0.3876, 0.1812],  # 2
        [0.7361, 0.6462, 0.5310],  # 3
        [0.4250, 0.1620, 0.0920],  # 4
        [0.3132, 0.3746, 0.2793],  # 5
        [0.6637, 0.5310, 0.3250],  # 6
        [0.3746, 0.3494, 0.3132],  # 7
        [0.1812, 0.1812, 0.1899],  # 8
        [0.1899, 0.2082, 0.2373],  # 9
        [0.2684, 0.2273, 0.1726],  # 10
        [0.0120, 0.0190, 0.0300],  # 11
        [0.0078, 0.0474, 0.0132],  # 12
        [0.2578, 0.0112, 0.0078],  # 13
        [0.0561, 0.0230, 0.0078],  # 14
        [0.1650, 0.0440, 0.0200],  # 15
        [0.0433, 0.0561, 0.0707],  # 16
        [0.0820, 0.0880, 0.0960],  # 17
        [0.5468, 0.5004, 0.4281],  # 18
        [0.0395, 0.0300, 0.0242],  # 19
        [0.2961, 0.3304, 0.3813],  # 20
        [0.5500, 0.6200, 0.7000],  # 21
        [0.0242, 0.1470, 0.0176],  # 22
        [0.5395, 0.5711, 0.6038],  # 23
        [0.0369, 0.0395, 0.0467],  # 24
        [0.1620, 0.1329, 0.0953],  # 25
        [0.4233, 0.3050, 0.1779],  # 26
        [0.9131, 0.5395, 0.0176],  # 27
        [0.0150, 0.0250, 0.0550],  # 28
    ],
    dtype=np.float64,
)
PALETTE_PBR_ROUGH = np.array(
    [
        0.92, 0.90, 0.87, 0.85, 0.86, 0.86, 0.86, 0.88, 0.87, 0.50,
        0.86, 0.07, 0.62, 0.62, 0.66, 0.78, 0.74, 0.86, 0.90, 0.95,
        0.42, 0.18, 0.88, 0.44, 0.82, 0.92, 0.82, 0.52, 0.22,
    ],
    dtype=np.float64,
)

GLB_MAGIC = 0x46546C67
GLB_VERSION = 2
CHUNK_JSON = 0x4E4F534A
CHUNK_BIN = 0x004E4942

COMP_UBYTE = 5121
COMP_USHORT = 5123
COMP_UINT = 5125
COMP_FLOAT = 5126

PAL_INSTANCE_WALL = 31
PAL_EMPTY = 255

SEMANTIC_MATERIAL_MAP: Dict[str, int] = {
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


def resolve_semantic_palette_id(name: str | None) -> int:
    if not name:
        return PAL_INSTANCE_WALL
    return SEMANTIC_MATERIAL_MAP.get(name.strip().lower(), PAL_INSTANCE_WALL)


def quat_to_mat4(q: List[float]) -> np.ndarray:
    x, y, z, w = q
    n = math.sqrt(x * x + y * y + z * z + w * w)
    if n > 1e-12:
        x, y, z, w = x / n, y / n, z / n, w / n
    xx, yy, zz = x * x, y * y, z * z
    xy, xz, yz = x * y, x * z, y * z
    wx, wy, wz = w * x, w * y, w * z
    return np.array(
        [
            [1.0 - 2.0 * (yy + zz), 2.0 * (xy - wz), 2.0 * (xz + wy), 0.0],
            [2.0 * (xy + wz), 1.0 - 2.0 * (xx + zz), 2.0 * (yz - wx), 0.0],
            [2.0 * (xz - wy), 2.0 * (yz + wx), 1.0 - 2.0 * (xx + yy), 0.0],
            [0.0, 0.0, 0.0, 1.0],
        ],
        dtype=np.float64,
    )


def node_local_matrix(node: dict) -> np.ndarray:
    if "matrix" in node:
        # glTF matrices are column-major
        return np.array(node["matrix"], dtype=np.float64).reshape((4, 4)).T
    mat = np.eye(4, dtype=np.float64)
    if "scale" in node:
        sx, sy, sz = node["scale"]
        mat = np.diag([sx, sy, sz, 1.0])
    if "rotation" in node:
        mat = quat_to_mat4(node["rotation"]) @ mat
    if "translation" in node:
        tx, ty, tz = node["translation"]
        t = np.eye(4, dtype=np.float64)
        t[:3, 3] = [tx, ty, tz]
        mat = t @ mat
    return mat


def read_accessor(
    root: dict,
    bin_data: bytes,
    acc_idx: int,
) -> np.ndarray:
    acc = root["accessors"][acc_idx]
    bv = root["bufferViews"][acc["bufferView"]]
    comp_type = acc["componentType"]
    acc_type = acc["type"]
    count = acc["count"]

    n_comps = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4}[acc_type]
    dtype_map = {
        COMP_UBYTE: np.dtype("<u1"),
        COMP_USHORT: np.dtype("<u2"),
        COMP_UINT: np.dtype("<u4"),
        COMP_FLOAT: np.dtype("<f4"),
    }
    dt = dtype_map[comp_type]
    elem_bytes = n_comps * dt.itemsize
    stride = bv.get("byteStride", 0) or elem_bytes
    offset = bv.get("byteOffset", 0) + acc.get("byteOffset", 0)

    if count == 0:
        return np.zeros((0, n_comps) if n_comps > 1 else (0,), dtype=dt)

    if stride == elem_bytes:
        arr = np.frombuffer(bin_data, dtype=dt, count=count * n_comps, offset=offset)
        if n_comps > 1:
            arr = arr.reshape((count, n_comps))
        return arr.copy()

    raw = np.frombuffer(bin_data, dtype=np.uint8, count=(count - 1) * stride + elem_bytes, offset=offset)
    rows = np.lib.stride_tricks.as_strided(
        raw,
        shape=(count, elem_bytes),
        strides=(stride, 1),
    )
    arr = np.ascontiguousarray(rows).view(dt)
    if n_comps > 1:
        arr = arr.reshape((count, n_comps))
    return arr.copy()


def decode_glb_triangles(
    glb_path: Path,
) -> Tuple[np.ndarray, np.ndarray, np.ndarray, np.ndarray]:
    """Return (tri_pos (T,3,3), tri_nrm (T,3,3), tri_ao (T,3), tri_mat (T,))."""
    data = glb_path.read_bytes()
    magic, ver, total_len = struct.unpack_from("<III", data, 0)
    if magic != GLB_MAGIC or ver != GLB_VERSION:
        raise ValueError(f"Invalid GLB header in {glb_path}")

    json_bytes = None
    bin_bytes = b""
    cursor = 12
    while cursor < total_len:
        clen, ctype = struct.unpack_from("<II", data, cursor)
        cursor += 8
        payload = data[cursor : cursor + clen]
        cursor += clen
        if ctype == CHUNK_JSON and json_bytes is None:
            json_bytes = payload
        elif ctype == CHUNK_BIN and not bin_bytes:
            bin_bytes = payload

    if json_bytes is None:
        raise ValueError(f"Missing JSON chunk in {glb_path}")
    root = json.loads(json_bytes.decode("utf-8"))

    mat_palettes = [
        resolve_semantic_palette_id(m.get("name"))
        for m in root.get("materials", [])
    ]
    nodes = root.get("nodes", [])
    meshes = root.get("meshes", [])
    scenes = root.get("scenes", [])
    if scenes:
        scene_idx = root.get("scene", 0)
        root_nodes = scenes[scene_idx].get("nodes", [])
    else:
        root_nodes = list(range(len(nodes)))

    all_pos: List[np.ndarray] = []
    all_nrm: List[np.ndarray] = []
    all_ao: List[np.ndarray] = []
    all_mat: List[np.ndarray] = []

    def walk(node_idx: int, parent_m: np.ndarray) -> None:
        node = nodes[node_idx]
        world_m = parent_m @ node_local_matrix(node)
        if "mesh" in node:
            mesh = meshes[node["mesh"]]
            rot3 = world_m[:3, :3]
            if not np.allclose(world_m, np.eye(4)):
                nrm_m = np.linalg.inv(rot3).T
            else:
                nrm_m = np.eye(3)

            for prim in mesh.get("primitives", []):
                attrs = prim.get("attributes", {})
                if "POSITION" not in attrs:
                    continue
                pos = read_accessor(root, bin_bytes, attrs["POSITION"]).astype(np.float64)
                if not np.allclose(world_m, np.eye(4)):
                    pos = (pos @ world_m[:3, :3].T) + world_m[:3, 3]

                if "NORMAL" in attrs:
                    nrm = read_accessor(root, bin_bytes, attrs["NORMAL"]).astype(np.float64)
                    if not np.allclose(nrm_m, np.eye(3)):
                        nrm = nrm @ nrm_m.T
                    nlen = np.linalg.norm(nrm, axis=1, keepdims=True)
                    nrm = np.where(nlen > 1e-8, nrm / np.maximum(nlen, 1e-8), np.array([0.0, 0.0, 1.0]))
                else:
                    nrm = np.tile(np.array([0.0, 0.0, 1.0]), (len(pos), 1))

                if "COLOR_0" in attrs:
                    c0_acc = root["accessors"][attrs["COLOR_0"]]
                    c0 = read_accessor(root, bin_bytes, attrs["COLOR_0"]).astype(np.float64)
                    if c0_acc["componentType"] == COMP_UBYTE:
                        ao = c0[:, 2] / 255.0
                    elif c0_acc["componentType"] == COMP_USHORT:
                        ao = c0[:, 2] / 65535.0
                    else:
                        ao = c0[:, 2]
                    ao = np.clip(ao, 0.25, 1.0)
                else:
                    ao = np.full(len(pos), 0.95, dtype=np.float64)

                if "indices" in prim:
                    idx = read_accessor(root, bin_bytes, prim["indices"]).astype(np.int64).reshape(-1)
                else:
                    idx = np.arange(len(pos), dtype=np.int64)
                tri_count = len(idx) // 3
                if tri_count == 0:
                    continue
                idx = idx[: tri_count * 3].reshape((tri_count, 3))

                mat_idx = prim.get("material", -1)
                pal = mat_palettes[mat_idx] if 0 <= mat_idx < len(mat_palettes) else PAL_INSTANCE_WALL

                all_pos.append(pos[idx])
                all_nrm.append(nrm[idx])
                all_ao.append(ao[idx])
                all_mat.append(np.full(tri_count, pal, dtype=np.uint8))

        for child in node.get("children", []):
            walk(child, world_m)

    ident = np.eye(4, dtype=np.float64)
    for rn in root_nodes:
        walk(rn, ident)

    if not all_pos:
        raise ValueError(f"No triangles decoded from {glb_path}")

    return (
        np.concatenate(all_pos, axis=0),
        np.concatenate(all_nrm, axis=0),
        np.concatenate(all_ao, axis=0),
        np.concatenate(all_mat, axis=0),
    )


def oct_encode(normals: np.ndarray) -> np.ndarray:
    """Cigolle-2014 octahedral encode unit normals (..., 3) -> uint8 (..., 2)."""
    l1 = np.abs(normals[..., 0]) + np.abs(normals[..., 1]) + np.abs(normals[..., 2])
    l1 = np.maximum(l1, 1e-8)
    nx = normals[..., 0] / l1
    ny = normals[..., 1] / l1
    nz = normals[..., 2] / l1

    neg = nz < 0.0
    wx = (1.0 - np.abs(ny)) * np.where(nx >= 0.0, 1.0, -1.0)
    wy = (1.0 - np.abs(nx)) * np.where(ny >= 0.0, 1.0, -1.0)
    ex = np.where(neg, wx, nx)
    ey = np.where(neg, wy, ny)

    u = np.clip(np.round((ex * 0.5 + 0.5) * 255.0), 0, 255).astype(np.uint8)
    v = np.clip(np.round((ey * 0.5 + 0.5) * 255.0), 0, 255).astype(np.uint8)
    return np.stack([u, v], axis=-1)


def oct_decode(oct_u8: np.ndarray) -> np.ndarray:
    """Cigolle-2014 octahedral decode uint8 (..., 2) -> float64 unit normals (..., 3)."""
    f = (oct_u8.astype(np.float64) / 255.0) * 2.0 - 1.0
    fx = f[..., 0]
    fy = f[..., 1]
    nz = 1.0 - np.abs(fx) - np.abs(fy)
    t = np.maximum(-nz, 0.0)
    nx = fx + np.where(fx >= 0.0, -t, t)
    ny = fy + np.where(fy >= 0.0, -t, t)
    v = np.stack([nx, ny, nz], axis=-1)
    nlen = np.linalg.norm(v, axis=-1, keepdims=True)
    return v / np.maximum(nlen, 1e-8)


def closest_points_on_triangles(
    p: np.ndarray,
    a: np.ndarray,
    b: np.ndarray,
    c: np.ndarray,
) -> Tuple[np.ndarray, np.ndarray]:
    """
    Vectorized Ericson ClosestPtPointTriangle for N (point, triangle) pairs.
    Returns (dist_sq (N,), bary (N, 3)).
    """
    ab = b - a
    ac = c - a
    ap = p - a

    d1 = np.einsum("ij,ij->i", ab, ap)
    d2 = np.einsum("ij,ij->i", ac, ap)

    bp = p - b
    d3 = np.einsum("ij,ij->i", ab, bp)
    d4 = np.einsum("ij,ij->i", ac, bp)

    cp = p - c
    d5 = np.einsum("ij,ij->i", ab, cp)
    d6 = np.einsum("ij,ij->i", ac, cp)

    vc = d1 * d4 - d3 * d2
    vb = d5 * d2 - d1 * d6
    va = d3 * d6 - d5 * d4

    # Default face region
    denom = va + vb + vc
    safe_denom = np.where(np.abs(denom) > 1e-18, denom, 1.0)
    v_face = vb / safe_denom
    w_face = vc / safe_denom
    u_face = 1.0 - v_face - w_face

    u = u_face
    v = v_face
    w = w_face

    # Region BC edge
    m_bc = (va <= 0.0) & ((d4 - d3) >= 0.0) & ((d5 - d6) >= 0.0)
    denom_bc = (d4 - d3) + (d5 - d6)
    w_bc = np.where(np.abs(denom_bc) > 1e-18, (d4 - d3) / np.where(np.abs(denom_bc) > 1e-18, denom_bc, 1.0), 0.0)
    u = np.where(m_bc, 0.0, u)
    v = np.where(m_bc, 1.0 - w_bc, v)
    w = np.where(m_bc, w_bc, w)

    # Region AC edge
    m_ac = (vb <= 0.0) & (d2 >= 0.0) & (d6 <= 0.0)
    denom_ac = d2 - d6
    w_ac = np.where(np.abs(denom_ac) > 1e-18, d2 / np.where(np.abs(denom_ac) > 1e-18, denom_ac, 1.0), 0.0)
    u = np.where(m_ac, 1.0 - w_ac, u)
    v = np.where(m_ac, 0.0, v)
    w = np.where(m_ac, w_ac, w)

    # Region AB edge
    m_ab = (vc <= 0.0) & (d1 >= 0.0) & (d3 <= 0.0)
    denom_ab = d1 - d3
    v_ab = np.where(np.abs(denom_ab) > 1e-18, d1 / np.where(np.abs(denom_ab) > 1e-18, denom_ab, 1.0), 0.0)
    u = np.where(m_ab, 1.0 - v_ab, u)
    v = np.where(m_ab, v_ab, v)
    w = np.where(m_ab, 0.0, w)

    # Vertex C
    m_c = (d6 >= 0.0) & (d5 <= d6)
    u = np.where(m_c, 0.0, u)
    v = np.where(m_c, 0.0, v)
    w = np.where(m_c, 1.0, w)

    # Vertex B
    m_b = (d3 >= 0.0) & (d4 <= d3)
    u = np.where(m_b, 0.0, u)
    v = np.where(m_b, 1.0, v)
    w = np.where(m_b, 0.0, w)

    # Vertex A
    m_a = (d1 <= 0.0) & (d2 <= 0.0)
    u = np.where(m_a, 1.0, u)
    v = np.where(m_a, 0.0, v)
    w = np.where(m_a, 0.0, w)

    bary = np.stack([u, v, w], axis=-1)
    q = u[:, None] * a + v[:, None] * b + w[:, None] * c
    diff = p - q
    dist_sq = np.einsum("ij,ij->i", diff, diff)
    return dist_sq, bary


def choose_pot_pool_dims(occupied_count: int) -> Tuple[int, int, int]:
    """Minimal power-of-2 (Px, Py, Pz) with Px*Py*Pz >= max(1, occupied_count) and each <= 128."""
    dims = [1, 1, 1]
    target = max(1, occupied_count)
    while dims[0] * dims[1] * dims[2] < target:
        # Double smallest axis (< 128)
        idx = min((i for i in range(3) if dims[i] < 128), key=lambda i: dims[i])
        dims[idx] *= 2
    return dims[0], dims[1], dims[2]


def downsample_bricks_2x2x2(bricks: np.ndarray) -> np.ndarray:
    """
    Downsample occupied bricks (N, S, S, S, 4) -> (N, S//2, S//2, S//2, 4).
    - 2x2x2 majority vote on mat_id skipping 255 (tie-break: prefer detail != 31, else smallest mat_id)
    - vector-averaged Cigolle-2014 octahedral normal over occupied children
    - mean AO over occupied children
    """
    n, s, _, _, _ = bricks.shape
    hs = s // 2
    # Reshape into (N, hs, 2, hs, 2, hs, 2, 4) -> (N, hs, hs, hs, 8, 4)
    blocks = bricks.reshape(n, hs, 2, hs, 2, hs, 2, 4).transpose(0, 1, 3, 5, 2, 4, 6, 7).reshape(-1, 8, 4)

    mats = blocks[..., 3]  # (B, 8)
    occ = mats != PAL_EMPTY  # (B, 8)
    occ_count = np.sum(occ, axis=1)  # (B,)
    has_occ = occ_count > 0

    out = np.zeros((blocks.shape[0], 4), dtype=np.uint8)
    out[..., 3] = PAL_EMPTY

    if not np.any(has_occ):
        return out.reshape(n, hs, hs, hs, 4)

    occ_blocks = blocks[has_occ]  # (M, 8, 4)
    occ_mask = occ[has_occ]  # (M, 8)
    occ_mats = occ_blocks[..., 3]  # (M, 8)
    m_count = occ_blocks.shape[0]

    # Mean AO over occupied children
    ao_vals = np.where(occ_mask, occ_blocks[..., 2].astype(np.float64), 0.0)
    mean_ao = np.sum(ao_vals, axis=1) / np.sum(occ_mask, axis=1)
    ao_u8 = np.clip(np.round(mean_ao), 0, 255).astype(np.uint8)

    # Vector-averaged octahedral normal over occupied children
    normals = oct_decode(occ_blocks[..., :2])  # (M, 8, 3)
    normals = normals * occ_mask[..., None]
    sum_n = np.sum(normals, axis=1)  # (M, 3)
    n_len = np.linalg.norm(sum_n, axis=1, keepdims=True)
    first_idx = np.argmax(occ_mask, axis=1)
    fallback_n = normals[np.arange(m_count), first_idx]
    avg_n = np.where(n_len > 1e-6, sum_n / np.maximum(n_len, 1e-6), fallback_n)
    oct_u8 = oct_encode(avg_n)  # (M, 2)

    # Majority-vote mat_id (0..31) skipping 255; tie-break: prefer detail (!= 31) over wall (31), then smaller ID
    counts = np.zeros((m_count, 32), dtype=np.int32)
    for k in range(8):
        mk = occ_mask[:, k]
        vals = occ_mats[mk, k]
        # Clamp defensively to 0..31
        vals = np.minimum(vals, 31)
        np.add.at(counts, (np.nonzero(mk)[0], vals), 1)
    # Encode priority: primary = count, secondary = (mat != 31), tertiary = (31 - mat)
    priority = counts * 1000
    priority[:, :31] += 500
    priority += np.arange(31, -1, -1)[None, :]
    win_mat = np.argmax(priority, axis=1).astype(np.uint8)

    occ_out = np.empty((m_count, 4), dtype=np.uint8)
    occ_out[:, :2] = oct_u8
    occ_out[:, 2] = ao_u8
    occ_out[:, 3] = win_mat
    out[has_occ] = occ_out

    return out.reshape(n, hs, hs, hs, 4)


def dilate_coarse_normals_and_ao(
    nrm: np.ndarray,
    ao: np.ndarray,
    valid_mask: np.ndarray,
) -> Tuple[np.ndarray, np.ndarray]:
    """Flood-fill nearest occupied unit normals and AO into empty coarse cells (6-connected)."""
    filled = valid_mask.copy()
    out_nrm = nrm.copy()
    out_ao = ao.copy()
    if np.all(filled) or not np.any(filled):
        if not np.any(filled):
            out_nrm[...] = np.array([0.0, 0.0, 1.0], dtype=np.float64)
            out_ao[...] = 0.85
        return out_nrm, out_ao

    d, h, w = filled.shape
    while not np.all(filled):
        acc_n = np.zeros_like(out_nrm)
        acc_ao = np.zeros_like(out_ao)
        cnt = np.zeros((d, h, w), dtype=np.int32)

        if d > 1:
            m = filled[:-1, :, :]
            acc_n[1:, :, :] += np.where(m[..., None], out_nrm[:-1, :, :], 0.0)
            acc_ao[1:, :, :] += np.where(m, out_ao[:-1, :, :], 0.0)
            cnt[1:, :, :] += m
            m = filled[1:, :, :]
            acc_n[:-1, :, :] += np.where(m[..., None], out_nrm[1:, :, :], 0.0)
            acc_ao[:-1, :, :] += np.where(m, out_ao[1:, :, :], 0.0)
            cnt[:-1, :, :] += m
        if h > 1:
            m = filled[:, :-1, :]
            acc_n[:, 1:, :] += np.where(m[..., None], out_nrm[:, :-1, :], 0.0)
            acc_ao[:, 1:, :] += np.where(m, out_ao[:, :-1, :], 0.0)
            cnt[:, 1:, :] += m
            m = filled[:, 1:, :]
            acc_n[:, :-1, :] += np.where(m[..., None], out_nrm[:, 1:, :], 0.0)
            acc_ao[:, :-1, :] += np.where(m, out_ao[:, 1:, :], 0.0)
            cnt[:, :-1, :] += m
        if w > 1:
            m = filled[:, :, :-1]
            acc_n[:, :, 1:] += np.where(m[..., None], out_nrm[:, :, :-1], 0.0)
            acc_ao[:, :, 1:] += np.where(m, out_ao[:, :, :-1], 0.0)
            cnt[:, :, 1:] += m
            m = filled[:, :, 1:]
            acc_n[:, :, :-1] += np.where(m[..., None], out_nrm[:, :, 1:], 0.0)
            acc_ao[:, :, :-1] += np.where(m, out_ao[:, :, 1:], 0.0)
            cnt[:, :, :-1] += m

        newly = (~filled) & (cnt > 0)
        if not np.any(newly):
            break

        n_new = acc_n[newly]
        n_len = np.linalg.norm(n_new, axis=-1, keepdims=True)
        n_new = np.where(n_len > 1e-6, n_new / np.maximum(n_len, 1e-6), np.array([0.0, 0.0, 1.0]))
        out_nrm[newly] = n_new
        out_ao[newly] = acc_ao[newly] / cnt[newly]
        filled[newly] = True

    return out_nrm, out_ao


def _axis_buckets(size: int) -> List[slice]:
    """Partition an axis of length `size` into `max(1, size // 2)` contiguous slices (last bucket absorbs odd tail)."""
    if size <= 1:
        return [slice(0, 1)]
    new_size = size // 2
    buckets = [slice(2 * i, 2 * i + 2) for i in range(new_size - 1)]
    buckets.append(slice(2 * (new_size - 1), size))
    return buckets


def build_prefiltered_coarse_mips(
    bricks_all: np.ndarray,
) -> Tuple[List[np.ndarray], List[np.ndarray], List[np.ndarray]]:
    """
    Build full mip chains (mip 0 down to 1x1x1) for the 3 linearly-filterable prefiltered coarse 3D textures:
      - nrm_mips:     (nx*0.5+0.5, ny*0.5+0.5, nz*0.5+0.5, occ)
      - weights_mips: (w_wall, w_shutter, w_awning, mean_ao)
      - fixed_mips:   (fixed_r, fixed_g, fixed_b, fixed_rough)
    """
    cz_d, cy_d, cx_d = bricks_all.shape[:3]
    flat = bricks_all.reshape(cz_d, cy_d, cx_d, 512, 4)
    mats = flat[..., 3]  # (cz, cy, cx, 512)
    occ_mask = mats != PAL_EMPTY
    occ_counts = np.sum(occ_mask, axis=-1)  # (cz, cy, cx)
    has_occ = occ_counts > 0

    # Projected cross-sectional coverage of a 16cm (8x8x8) cell: a full 8x8 wall sheet = 1.0.
    occ_f = np.minimum(1.0, occ_counts.astype(np.float64) / 64.0)

    nrm_f = np.zeros((cz_d, cy_d, cx_d, 3), dtype=np.float64)
    ao_f = np.full((cz_d, cy_d, cx_d), 0.85, dtype=np.float64)
    w_sem_f = np.zeros((cz_d, cy_d, cx_d, 3), dtype=np.float64)  # wall, shutter, awning (occ-premultiplied)
    fixed_f = np.zeros((cz_d, cy_d, cx_d, 4), dtype=np.float64)  # r, g, b, rough (occ-premultiplied)

    if np.any(has_occ):
        occ_cells = flat[has_occ]  # (M, 512, 4)
        occ_m = occ_mask[has_occ]  # (M, 512)
        occ_cnt = occ_counts[has_occ].astype(np.float64)  # (M,)
        occ_val = occ_f[has_occ]  # (M,)
        occ_mats = occ_cells[..., 3]  # (M, 512)

        # Mean AO over occupied voxels
        ao_sum = np.sum(np.where(occ_m, occ_cells[..., 2].astype(np.float64) / 255.0, 0.0), axis=1)
        ao_f[has_occ] = np.clip(ao_sum / occ_cnt, 0.25, 1.0)

        # Vector-averaged Cartesian unit normal over occupied voxels
        dec_n = oct_decode(occ_cells[..., :2]) * occ_m[..., None]  # (M, 512, 3)
        sum_n = np.sum(dec_n, axis=1)
        n_len = np.linalg.norm(sum_n, axis=1, keepdims=True)
        first_idx = np.argmax(occ_m, axis=1)
        fallback_n = dec_n[np.arange(len(occ_cells)), first_idx]
        avg_n = np.where(n_len > 1e-6, sum_n / np.maximum(n_len, 1e-6), fallback_n)
        nrm_f[has_occ] = avg_n

        # Semantic slot fractions (occupancy-premultiplied)
        f_wall = np.sum(occ_m & (occ_mats == 31), axis=1) / occ_cnt
        f_shutter = np.sum(occ_m & (occ_mats == 30), axis=1) / occ_cnt
        f_awning = np.sum(occ_m & (occ_mats == 29), axis=1) / occ_cnt
        w_sem_f[has_occ, 0] = occ_val * f_wall
        w_sem_f[has_occ, 1] = occ_val * f_shutter
        w_sem_f[has_occ, 2] = occ_val * f_awning

        # Fixed materials (0..28): occupancy-premultiplied linear RGB + roughness
        is_fixed = occ_m & (occ_mats <= 28)
        safe_mats = np.where(is_fixed, np.minimum(occ_mats, 28), 0)
        vox_rgb = PALETTE_PBR_RGB[safe_mats] * is_fixed[..., None]  # (M, 512, 3)
        vox_rough = PALETTE_PBR_ROUGH[safe_mats] * is_fixed  # (M, 512)
        fixed_f[has_occ, :3] = (np.sum(vox_rgb, axis=1) / occ_cnt[:, None]) * occ_val[:, None]
        fixed_f[has_occ, 3] = (np.sum(vox_rough, axis=1) / occ_cnt) * occ_val

    nrm_f, ao_f = dilate_coarse_normals_and_ao(nrm_f, ao_f, has_occ)

    def pack_level(
        n_arr: np.ndarray,
        o_arr: np.ndarray,
        w_arr: np.ndarray,
        a_arr: np.ndarray,
        fx_arr: np.ndarray,
    ) -> Tuple[np.ndarray, np.ndarray, np.ndarray]:
        nrm_u8 = np.empty(o_arr.shape + (4,), dtype=np.uint8)
        nrm_u8[..., :3] = np.clip(np.round((n_arr * 0.5 + 0.5) * 255.0), 0, 255).astype(np.uint8)
        nrm_u8[..., 3] = np.clip(np.round(o_arr * 255.0), 0, 255).astype(np.uint8)

        wt_u8 = np.empty(o_arr.shape + (4,), dtype=np.uint8)
        wt_u8[..., :3] = np.clip(np.round(w_arr * 255.0), 0, 255).astype(np.uint8)
        wt_u8[..., 3] = np.clip(np.round(a_arr * 255.0), 0, 255).astype(np.uint8)

        fx_u8 = np.clip(np.round(fx_arr * 255.0), 0, 255).astype(np.uint8)
        return nrm_u8, wt_u8, fx_u8

    nrm_mips: List[np.ndarray] = []
    weights_mips: List[np.ndarray] = []
    fixed_mips: List[np.ndarray] = []

    cur_nrm, cur_occ, cur_w, cur_ao, cur_fx = nrm_f, occ_f, w_sem_f, ao_f, fixed_f
    n0, w0, fx0 = pack_level(cur_nrm, cur_occ, cur_w, cur_ao, cur_fx)
    nrm_mips.append(n0)
    weights_mips.append(w0)
    fixed_mips.append(fx0)

    while cur_occ.shape[0] > 1 or cur_occ.shape[1] > 1 or cur_occ.shape[2] > 1:
        zb = _axis_buckets(cur_occ.shape[0])
        yb = _axis_buckets(cur_occ.shape[1])
        xb = _axis_buckets(cur_occ.shape[2])
        nd, nh, nw = len(zb), len(yb), len(xb)

        nxt_occ = np.zeros((nd, nh, nw), dtype=np.float64)
        nxt_nrm = np.zeros((nd, nh, nw, 3), dtype=np.float64)
        nxt_ao = np.full((nd, nh, nw), 0.85, dtype=np.float64)
        nxt_w = np.zeros((nd, nh, nw, 3), dtype=np.float64)
        nxt_fx = np.zeros((nd, nh, nw, 4), dtype=np.float64)
        nxt_valid = np.zeros((nd, nh, nw), dtype=bool)

        for iz, sz in enumerate(zb):
            for iy, sy in enumerate(yb):
                for ix, sx in enumerate(xb):
                    sub_o = cur_occ[sz, sy, sx]
                    mean_o = float(np.mean(sub_o))
                    nxt_occ[iz, iy, ix] = mean_o
                    nxt_w[iz, iy, ix] = np.mean(cur_w[sz, sy, sx], axis=(0, 1, 2))
                    nxt_fx[iz, iy, ix] = np.mean(cur_fx[sz, sy, sx], axis=(0, 1, 2))
                    sum_o = float(np.sum(sub_o))
                    if sum_o > 1e-8:
                        nxt_valid[iz, iy, ix] = True
                        wn = np.sum(cur_nrm[sz, sy, sx] * sub_o[..., None], axis=(0, 1, 2))
                        wn_len = float(np.linalg.norm(wn))
                        if wn_len > 1e-6:
                            nxt_nrm[iz, iy, ix] = wn / wn_len
                        else:
                            un = np.mean(cur_nrm[sz, sy, sx], axis=(0, 1, 2))
                            un_len = float(np.linalg.norm(un))
                            nxt_nrm[iz, iy, ix] = un / un_len if un_len > 1e-6 else np.array([0.0, 0.0, 1.0])
                        nxt_ao[iz, iy, ix] = float(np.sum(cur_ao[sz, sy, sx] * sub_o)) / sum_o

        nxt_nrm, nxt_ao = dilate_coarse_normals_and_ao(nxt_nrm, nxt_ao, nxt_valid)
        cur_nrm, cur_occ, cur_w, cur_ao, cur_fx = nxt_nrm, nxt_occ, nxt_w, nxt_ao, nxt_fx
        nm, wm, fxm = pack_level(cur_nrm, cur_occ, cur_w, cur_ao, cur_fx)
        nrm_mips.append(nm)
        weights_mips.append(wm)
        fixed_mips.append(fxm)

    return nrm_mips, weights_mips, fixed_mips


def bake_glb_to_rbrk(glb_path: Path, rbrk_path: Path, voxel_size: float = 0.02) -> dict:
    tri_pos, tri_nrm, tri_ao, tri_mat = decode_glb_triangles(glb_path)

    raw_bmin = tri_pos.reshape(-1, 3).min(axis=0)
    raw_bmax = tri_pos.reshape(-1, 3).max(axis=0)

    bounds_min_f32 = (raw_bmin - 0.01).astype(np.float32)
    bounds_min = bounds_min_f32.astype(np.float64)
    padded_max = raw_bmax + 0.01
    brick_world = 8.0 * voxel_size
    coarse_dims = np.maximum(1, np.ceil((padded_max - bounds_min) / brick_world).astype(np.int32))
    grid_dims = coarse_dims * 8
    gx, gy, gz = int(grid_dims[0]), int(grid_dims[1]), int(grid_dims[2])
    cx_d, cy_d, cz_d = int(coarse_dims[0]), int(coarse_dims[1]), int(coarse_dims[2])

    bounds_max_f32 = (bounds_min_f32 + grid_dims.astype(np.float32) * np.float32(voxel_size)).astype(np.float32)

    # Conservative triangle-voxel overlap radius: 0.5 * sqrt(3) * voxel_size
    radius = 0.5 * math.sqrt(3.0) * voxel_size
    radius_sq = (radius + 1e-6) ** 2

    tri_min = tri_pos.min(axis=1) - radius
    tri_max = tri_pos.max(axis=1) + radius
    ijk_min = np.clip(np.floor((tri_min - bounds_min) / voxel_size).astype(np.int32), 0, grid_dims - 1)
    ijk_max = np.clip(np.floor((tri_max - bounds_min) / voxel_size).astype(np.int32), 0, grid_dims - 1)

    # Build candidate (tri_idx, vx, vy, vz) pairs across all triangles
    cand_tri_parts: List[np.ndarray] = []
    cand_vx_parts: List[np.ndarray] = []
    cand_vy_parts: List[np.ndarray] = []
    cand_vz_parts: List[np.ndarray] = []

    for ti in range(len(tri_pos)):
        x0, y0, z0 = ijk_min[ti]
        x1, y1, z1 = ijk_max[ti]
        xs = np.arange(x0, x1 + 1, dtype=np.int32)
        ys = np.arange(y0, y1 + 1, dtype=np.int32)
        zs = np.arange(z0, z1 + 1, dtype=np.int32)
        zz, yy, xx = np.meshgrid(zs, ys, xs, indexing="ij")
        cnt = xx.size
        cand_tri_parts.append(np.full(cnt, ti, dtype=np.int32))
        cand_vx_parts.append(xx.ravel())
        cand_vy_parts.append(yy.ravel())
        cand_vz_parts.append(zz.ravel())

    cand_tri = np.concatenate(cand_tri_parts)
    cand_vx = np.concatenate(cand_vx_parts)
    cand_vy = np.concatenate(cand_vy_parts)
    cand_vz = np.concatenate(cand_vz_parts)

    centers = np.stack(
        [
            bounds_min[0] + (cand_vx + 0.5) * voxel_size,
            bounds_min[1] + (cand_vy + 0.5) * voxel_size,
            bounds_min[2] + (cand_vz + 0.5) * voxel_size,
        ],
        axis=-1,
    )

    a = tri_pos[cand_tri, 0]
    b = tri_pos[cand_tri, 1]
    c = tri_pos[cand_tri, 2]
    dist_sq, bary = closest_points_on_triangles(centers, a, b, c)

    hit_mask = dist_sq <= radius_sq
    h_tri = cand_tri[hit_mask]
    h_vx = cand_vx[hit_mask]
    h_vy = cand_vy[hit_mask]
    h_vz = cand_vz[hit_mask]
    h_dist = np.sqrt(dist_sq[hit_mask])
    h_bary = bary[hit_mask]
    h_mat = tri_mat[h_tri]

    # Linear Z-major voxel index: (z * gy + y) * gx + x
    lin_idx = (h_vz.astype(np.int64) * gy + h_vy.astype(np.int64)) * gx + h_vx.astype(np.int64)
    total_voxels = gx * gy * gz

    # Two-tier distance tie-break:
    # Prefer detail materials (mat != 31) over wall_primary (mat == 31) within tie_eps = 1e-4 m
    tie_eps = 1e-4
    min_dist_all = np.full(total_voxels, np.inf, dtype=np.float64)
    np.minimum.at(min_dist_all, lin_idx, h_dist)

    is_detail = h_mat != PAL_INSTANCE_WALL
    min_dist_detail = np.full(total_voxels, np.inf, dtype=np.float64)
    if np.any(is_detail):
        np.minimum.at(min_dist_detail, lin_idx[is_detail], h_dist[is_detail])

    prefer_detail_at_voxel = min_dist_detail <= (min_dist_all + tie_eps)
    # Effective key for winning candidate per voxel:
    # If voxel prefers detail, detail candidates get priority; pick smallest dist among preferred tier
    tier_penalty = np.where(prefer_detail_at_voxel[lin_idx] & (~is_detail), 1.0, 0.0)
    eff_score = h_dist + tier_penalty

    best_score = np.full(total_voxels, np.inf, dtype=np.float64)
    np.minimum.at(best_score, lin_idx, eff_score)

    # Keep one deterministic winning candidate per hit voxel (exact match to best_score; last/first wins cleanly)
    winners_mask = eff_score <= (best_score[lin_idx] + 1e-12)
    w_lin = lin_idx[winners_mask]
    w_tri = h_tri[winners_mask]
    w_bary = h_bary[winners_mask]
    w_mat = h_mat[winners_mask]

    # Deduplicate if multiple candidates tied identically at 1e-12
    # Sort descending by detail preference then ascending by tri_idx so first unique wins deterministically
    order = np.lexsort((w_tri, (w_mat == PAL_INSTANCE_WALL).astype(np.int32), w_lin))
    w_lin = w_lin[order]
    w_tri = w_tri[order]
    w_bary = w_bary[order]
    w_mat = w_mat[order]
    _, first_pos = np.unique(w_lin, return_index=True)

    u_lin = w_lin[first_pos]
    u_tri = w_tri[first_pos]
    u_bary = w_bary[first_pos]
    u_mat = w_mat[first_pos]

    # Barycentrically interpolate smooth normal and COLOR_0.b AO
    interp_n = (
        u_bary[:, 0:1] * tri_nrm[u_tri, 0]
        + u_bary[:, 1:2] * tri_nrm[u_tri, 1]
        + u_bary[:, 2:3] * tri_nrm[u_tri, 2]
    )
    nlen = np.linalg.norm(interp_n, axis=1, keepdims=True)
    # Fallback to triangle face normal if interpolated vertex normal vanishes
    face_e1 = tri_pos[u_tri, 1] - tri_pos[u_tri, 0]
    face_e2 = tri_pos[u_tri, 2] - tri_pos[u_tri, 0]
    face_n = np.cross(face_e1, face_e2)
    flen = np.linalg.norm(face_n, axis=1, keepdims=True)
    face_n = np.where(flen > 1e-8, face_n / np.maximum(flen, 1e-8), np.array([0.0, 0.0, 1.0]))
    interp_n = np.where(nlen > 1e-6, interp_n / np.maximum(nlen, 1e-6), face_n)

    interp_ao = (
        u_bary[:, 0] * tri_ao[u_tri, 0]
        + u_bary[:, 1] * tri_ao[u_tri, 1]
        + u_bary[:, 2] * tri_ao[u_tri, 2]
    )
    interp_ao = np.clip(interp_ao, 0.25, 1.0)

    oct_u8 = oct_encode(interp_n)
    ao_u8 = np.clip(np.round(interp_ao * 255.0), 0, 255).astype(np.uint8)

    # Populate dense fine grid (gz, gy, gx, 4)
    fine = np.zeros((total_voxels, 4), dtype=np.uint8)
    fine[:, 3] = PAL_EMPTY
    fine[u_lin, :2] = oct_u8
    fine[u_lin, 2] = ao_u8
    fine[u_lin, 3] = u_mat
    fine = fine.reshape((gz, gy, gx, 4))

    # Extract 8^3 bricks: (cz_d, cy_d, cx_d, 8, 8, 8, 4)
    bricks_all = fine.reshape(cz_d, 8, cy_d, 8, cx_d, 8, 4).transpose(0, 2, 4, 1, 3, 5, 6)
    occ_coarse_mask = np.any(bricks_all[..., 3] != PAL_EMPTY, axis=(3, 4, 5))
    occ_coords = np.argwhere(occ_coarse_mask)  # Z-major order (cz, cy, cx)
    occupied_brick_count = int(len(occ_coords))

    px, py, pz = choose_pot_pool_dims(occupied_brick_count)
    coarse_grid = np.zeros((cz_d, cy_d, cx_d, 4), dtype=np.uint8)

    mip0 = np.zeros((pz * 8, py * 8, px * 8, 4), dtype=np.uint8)
    mip0[..., 3] = PAL_EMPTY
    mip1 = np.zeros((pz * 4, py * 4, px * 4, 4), dtype=np.uint8)
    mip1[..., 3] = PAL_EMPTY
    mip2 = np.zeros((pz * 2, py * 2, px * 2, 4), dtype=np.uint8)
    mip2[..., 3] = PAL_EMPTY

    coarse_vox = np.zeros((cz_d, cy_d, cx_d, 4), dtype=np.uint8)
    coarse_vox[..., 3] = PAL_EMPTY

    if occupied_brick_count > 0:
        occ_bricks_m0 = bricks_all[occ_coarse_mask]  # (N, 8, 8, 8, 4)
        occ_bricks_m1 = downsample_bricks_2x2x2(occ_bricks_m0)  # (N, 4, 4, 4, 4)
        occ_bricks_m2 = downsample_bricks_2x2x2(occ_bricks_m1)  # (N, 2, 2, 2, 4)
        occ_bricks_m3 = downsample_bricks_2x2x2(occ_bricks_m2)  # (N, 1, 1, 1, 4)

        idxs = np.arange(occupied_brick_count, dtype=np.int32)
        bxs = (idxs % px).astype(np.uint8)
        bys = ((idxs // px) % py).astype(np.uint8)
        bzs = (idxs // (px * py)).astype(np.uint8)

        coarse_grid[occ_coords[:, 0], occ_coords[:, 1], occ_coords[:, 2], 0] = bxs
        coarse_grid[occ_coords[:, 0], occ_coords[:, 1], occ_coords[:, 2], 1] = bys
        coarse_grid[occ_coords[:, 0], occ_coords[:, 1], occ_coords[:, 2], 2] = bzs
        coarse_grid[occ_coords[:, 0], occ_coords[:, 1], occ_coords[:, 2], 3] = 255
        coarse_vox[occ_coords[:, 0], occ_coords[:, 1], occ_coords[:, 2]] = occ_bricks_m3[:, 0, 0, 0, :]

        for i in range(occupied_brick_count):
            bx, by, bz = int(bxs[i]), int(bys[i]), int(bzs[i])
            mip0[bz * 8 : (bz + 1) * 8, by * 8 : (by + 1) * 8, bx * 8 : (bx + 1) * 8] = occ_bricks_m0[i]
            mip1[bz * 4 : (bz + 1) * 4, by * 4 : (by + 1) * 4, bx * 4 : (bx + 1) * 4] = occ_bricks_m1[i]
            mip2[bz * 2 : (bz + 1) * 2, by * 2 : (by + 1) * 2, bx * 2 : (bx + 1) * 2] = occ_bricks_m2[i]

    prefilt_nrm_mips, prefilt_weights_mips, prefilt_fixed_mips = build_prefiltered_coarse_mips(bricks_all)
    prefilt_nrm_bytes = b"".join(np.ascontiguousarray(m).tobytes() for m in prefilt_nrm_mips)
    prefilt_weights_bytes = b"".join(np.ascontiguousarray(m).tobytes() for m in prefilt_weights_mips)
    prefilt_fixed_bytes = b"".join(np.ascontiguousarray(m).tobytes() for m in prefilt_fixed_mips)

    raw_payload = (
        np.ascontiguousarray(coarse_grid).tobytes()
        + np.ascontiguousarray(mip0).tobytes()
        + np.ascontiguousarray(mip1).tobytes()
        + np.ascontiguousarray(mip2).tobytes()
        + np.ascontiguousarray(coarse_vox).tobytes()
        + prefilt_nrm_bytes
        + prefilt_weights_bytes
        + prefilt_fixed_bytes
    )
    compressed_payload = zlib.compress(raw_payload, level=6)

    header = HEADER_STRUCT.pack(
        RBRK_MAGIC,
        RBRK_VERSION,
        float(bounds_min_f32[0]),
        float(bounds_min_f32[1]),
        float(bounds_min_f32[2]),
        float(bounds_max_f32[0]),
        float(bounds_max_f32[1]),
        float(bounds_max_f32[2]),
        float(voxel_size),
        cx_d,
        cy_d,
        cz_d,
        px,
        py,
        pz,
        occupied_brick_count,
        3,  # mip_count
        1,  # flags: bit 0 = zlib
        0,
        0,
    )

    rbrk_path.write_bytes(header + compressed_payload)

    total_coarse = cx_d * cy_d * cz_d
    occupancy_pct = 100.0 * occupied_brick_count / max(1, total_coarse)
    vram_bytes = (
        coarse_grid.nbytes
        + mip0.nbytes
        + mip1.nbytes
        + mip2.nbytes
        + coarse_vox.nbytes
        + len(prefilt_nrm_bytes)
        + len(prefilt_weights_bytes)
        + len(prefilt_fixed_bytes)
    )
    vram_mb = vram_bytes / (1024.0 * 1024.0)
    disk_kb = (len(header) + len(compressed_payload)) / 1024.0
    return {
        "name": glb_path.name,
        "tris": len(tri_pos),
        "coarse_dims": (cx_d, cy_d, cz_d),
        "pool_bricks": (px, py, pz),
        "occupied_bricks": occupied_brick_count,
        "total_coarse": total_coarse,
        "occupancy_pct": occupancy_pct,
        "vram_mb": vram_mb,
        "disk_kb": disk_kb,
    }


KIT_FOLDERS = (
    "oldtown_heritage",
    "swiss_crepis",
    "vissigen_concrete",
    "ronquoz_industrial",
    "modern_commercial",
    "oldtown_expansion",
    "ronquoz_expansion",
)


def main() -> int:
    parser = argparse.ArgumentParser(description="Bake all 5 Sion Brokkr kit GLBs + expansion pieces to .rbrk brickmaps.")
    parser.add_argument(
        "--repo-root",
        type=Path,
        default=Path(__file__).resolve().parents[4],
        help="Repository root directory",
    )
    parser.add_argument("--voxel-size", type=float, default=0.02, help="Fine voxel size in meters (default 0.02)")
    args = parser.parse_args()

    kits_root = args.repo_root / "assets" / "kits" / "sion"
    seen_glbs: Dict[Path, Path] = {}
    for folder in KIT_FOLDERS:
        folder_dir = kits_root / folder
        if not folder_dir.is_dir():
            raise FileNotFoundError(f"Missing kit folder: {folder_dir}")
        for p in sorted(folder_dir.glob("*.glb")):
            if not p.name.endswith("_lod1.glb"):
                seen_glbs.setdefault(p.resolve(), p)
    glbs = sorted(seen_glbs.values(), key=lambda p: (p.parent.name, p.name))

    if not glbs:
        raise FileNotFoundError(f"No Brokkr kit GLBs found under {kits_root}")

    print(f"Baking {len(glbs)} Sion Brokkr kit GLBs across {len(KIT_FOLDERS)} folders at {args.voxel_size:.3f} m...")
    total_vram_mb = 0.0
    total_disk_kb = 0.0
    for glb_path in glbs:
        rbrk_path = glb_path.with_suffix(".rbrk")
        stats = bake_glb_to_rbrk(glb_path, rbrk_path, voxel_size=args.voxel_size)
        total_vram_mb += stats["vram_mb"]
        total_disk_kb += stats["disk_kb"]
        cx, cy, cz = stats["coarse_dims"]
        px, py, pz = stats["pool_bricks"]
        print(
            f"  {stats['name']:<48s} tris={stats['tris']:4d} "
            f"coarse={cx:2d}x{cy:2d}x{cz:2d} pool={px:2d}x{py:2d}x{pz:2d} "
            f"occ={stats['occupied_bricks']:4d}/{stats['total_coarse']:5d} ({stats['occupancy_pct']:5.1f}%) "
            f"vram={stats['vram_mb']:5.2f} MB disk={stats['disk_kb']:6.1f} KB"
        )
    total_disk_mb = total_disk_kb / 1024.0
    print(f"Total: {len(glbs)} .rbrk files | Disk={total_disk_kb:.1f} KB ({total_disk_mb:.2f} MB) | VRAM={total_vram_mb:.2f} MB")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
