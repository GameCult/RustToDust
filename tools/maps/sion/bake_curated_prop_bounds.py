#!/usr/bin/env python3
"""
Bake local-space AABB bounds for all curated Sion prop & landmark GLBs under assets/kits/sion/.

Reads only the glTF 2.0 JSON chunk (POSITION accessor min/max, transformed through
scene node hierarchy) and writes assets/kits/sion/curated_prop_bounds.json:
  {
    "version": 1,
    "bounds": {
      "<relGlbPath>": { "minY": ..., "maxY": ..., "hx": ..., "hz": ... },
      ...
    }
  }

Runtime Core/Server never opens .glb files; it loads this ~12 KiB manifest instead.
"""

from __future__ import annotations

import json
import math
import os
import struct
import sys
from pathlib import Path
from typing import Dict, List, Optional, Tuple


GLB_MAGIC = 0x46546C67  # 'glTF'
GLB_VERSION_2 = 2
CHUNK_TYPE_JSON = 0x4E4F534A  # 'JSON'


def mat4_identity() -> List[float]:
    return [
        1.0, 0.0, 0.0, 0.0,
        0.0, 1.0, 0.0, 0.0,
        0.0, 0.0, 1.0, 0.0,
        0.0, 0.0, 0.0, 1.0,
    ]


def mat4_mul(a: List[float], b: List[float]) -> List[float]:
    # Column-major 4x4 multiplication (glTF convention): out = a * b
    out = [0.0] * 16
    for col in range(4):
        b0 = b[col * 4 + 0]
        b1 = b[col * 4 + 1]
        b2 = b[col * 4 + 2]
        b3 = b[col * 4 + 3]
        for row in range(4):
            out[col * 4 + row] = (
                a[0 * 4 + row] * b0
                + a[1 * 4 + row] * b1
                + a[2 * 4 + row] * b2
                + a[3 * 4 + row] * b3
            )
    return out


def mat4_from_trs(
    t: Tuple[float, float, float],
    q: Tuple[float, float, float, float],
    s: Tuple[float, float, float],
) -> List[float]:
    qx, qy, qz, qw = q
    sx, sy, sz = s
    tx, ty, tz = t

    x2 = qx + qx
    y2 = qy + qy
    z2 = qz + qz
    xx = qx * x2
    xy = qx * y2
    xz = qx * z2
    yy = qy * y2
    yz = qy * z2
    zz = qz * z2
    wx = qw * x2
    wy = qw * y2
    wz = qw * z2

    return [
        (1.0 - (yy + zz)) * sx,
        (xy + wz) * sx,
        (xz - wy) * sx,
        0.0,
        (xy - wz) * sy,
        (1.0 - (xx + zz)) * sy,
        (yz + wx) * sy,
        0.0,
        (xz + wy) * sz,
        (yz - wx) * sz,
        (1.0 - (xx + yy)) * sz,
        0.0,
        tx,
        ty,
        tz,
        1.0,
    ]


def node_local_matrix(node: dict) -> List[float]:
    if "matrix" in node and len(node["matrix"]) == 16:
        return [float(v) for v in node["matrix"]]
    t = tuple(float(v) for v in node.get("translation", (0.0, 0.0, 0.0)))
    q = tuple(float(v) for v in node.get("rotation", (0.0, 0.0, 0.0, 1.0)))
    s = tuple(float(v) for v in node.get("scale", (1.0, 1.0, 1.0)))
    return mat4_from_trs(t, q, s)


def transform_point(m: List[float], x: float, y: float, z: float) -> Tuple[float, float, float]:
    return (
        m[0] * x + m[4] * y + m[8] * z + m[12],
        m[1] * x + m[5] * y + m[9] * z + m[13],
        m[2] * x + m[6] * y + m[10] * z + m[14],
    )


def extract_glb_bounds(glb_path: Path) -> Optional[Dict[str, float]]:
    data = glb_path.read_bytes()
    if len(data) < 20:
        return None
    magic, version, total_len = struct.unpack_from("<III", data, 0)
    if magic != GLB_MAGIC or version != GLB_VERSION_2 or total_len > len(data):
        return None

    offset = 12
    gltf_json: Optional[dict] = None
    while offset + 8 <= total_len:
        chunk_len, chunk_type = struct.unpack_from("<II", data, offset)
        offset += 8
        if offset + chunk_len > total_len:
            break
        if chunk_type == CHUNK_TYPE_JSON:
            raw_json = data[offset : offset + chunk_len].decode("utf-8").rstrip("\x00 ")
            gltf_json = json.loads(raw_json)
            break
        offset += chunk_len

    if gltf_json is None:
        return None

    accessors = gltf_json.get("accessors", [])
    meshes = gltf_json.get("meshes", [])
    nodes = gltf_json.get("nodes", [])

    min_x = math.inf
    min_y = math.inf
    min_z = math.inf
    max_x = -math.inf
    max_y = -math.inf
    max_z = -math.inf

    def accumulate_mesh(mesh_idx: int, world_m: List[float]) -> None:
        nonlocal min_x, min_y, min_z, max_x, max_y, max_z
        if mesh_idx < 0 or mesh_idx >= len(meshes):
            return
        mesh = meshes[mesh_idx]
        for prim in mesh.get("primitives", []):
            attrs = prim.get("attributes", {})
            pos_idx = attrs.get("POSITION")
            if pos_idx is None or pos_idx < 0 or pos_idx >= len(accessors):
                continue
            acc = accessors[pos_idx]
            lo = acc.get("min")
            hi = acc.get("max")
            if not lo or not hi or len(lo) < 3 or len(hi) < 3:
                continue
            xs = (float(lo[0]), float(hi[0]))
            ys = (float(lo[1]), float(hi[1]))
            zs = (float(lo[2]), float(hi[2]))
            for cx in xs:
                for cy in ys:
                    for cz in zs:
                        wx, wy, wz = transform_point(world_m, cx, cy, cz)
                        if wx < min_x:
                            min_x = wx
                        if wy < min_y:
                            min_y = wy
                        if wz < min_z:
                            min_z = wz
                        if wx > max_x:
                            max_x = wx
                        if wy > max_y:
                            max_y = wy
                        if wz > max_z:
                            max_z = wz

    def walk_node(node_idx: int, parent_m: List[float]) -> None:
        if node_idx < 0 or node_idx >= len(nodes):
            return
        node = nodes[node_idx]
        world_m = mat4_mul(parent_m, node_local_matrix(node))
        if "mesh" in node:
            accumulate_mesh(int(node["mesh"]), world_m)
        for child_idx in node.get("children", []):
            walk_node(int(child_idx), world_m)

    scenes = gltf_json.get("scenes", [])
    if scenes:
        scene_idx = int(gltf_json.get("scene", 0))
        scene = scenes[scene_idx] if 0 <= scene_idx < len(scenes) else scenes[0]
        for root_idx in scene.get("nodes", []):
            walk_node(int(root_idx), mat4_identity())
    elif nodes:
        child_set = {int(c) for n in nodes for c in n.get("children", [])}
        for idx in range(len(nodes)):
            if idx not in child_set:
                walk_node(idx, mat4_identity())
    else:
        for mesh_idx in range(len(meshes)):
            accumulate_mesh(mesh_idx, mat4_identity())

    if not math.isfinite(min_x):
        return None

    hx = max(abs(min_x), abs(max_x), 0.5 * (max_x - min_x))
    hz = max(abs(min_z), abs(max_z), 0.5 * (max_z - min_z))
    return {
        "minY": round(min_y, 4),
        "maxY": round(max_y, 4),
        "hx": round(hx, 4),
        "hz": round(hz, 4),
    }


def main() -> int:
    repo_root = Path(__file__).resolve().parents[3]
    kits_dir = repo_root / "assets" / "kits" / "sion"
    if not kits_dir.is_dir():
        print(f"ERROR: kits dir not found: {kits_dir}", file=sys.stderr)
        return 1

    glb_files = sorted(kits_dir.rglob("*.glb"))
    bounds: Dict[str, Dict[str, float]] = {}
    failed: List[str] = []

    for glb_path in glb_files:
        rel = glb_path.relative_to(kits_dir).as_posix()
        b = extract_glb_bounds(glb_path)
        if b is None:
            failed.append(rel)
            continue
        bounds[rel] = b

    out_path = kits_dir / "curated_prop_bounds.json"
    payload = {
        "version": 1,
        "bounds": bounds,
    }
    text = json.dumps(payload, indent=2, sort_keys=False) + "\n"
    out_path.write_text(text, encoding="utf-8")

    print(
        f"Baked {len(bounds)} GLB bounds ({len(failed)} failed) -> "
        f"{out_path.relative_to(repo_root).as_posix()} ({len(text.encode('utf-8'))} bytes)"
    )
    if failed:
        print("FAILED GLBs:", failed, file=sys.stderr)
        return 1
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
