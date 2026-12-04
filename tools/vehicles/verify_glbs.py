"""Validate all exported vehicle GLBs, manifests, hardpoint anchors, joints, bounds, and gear GLBs."""
from __future__ import annotations

import json
import math
import struct
import sys
from pathlib import Path
from typing import Any

import numpy as np

REPO_ROOT = Path(__file__).resolve().parents[2]
VEHICLES_DIR = REPO_ROOT / "assets" / "vehicles"
GEAR_DIR = REPO_ROOT / "assets" / "gear"

EXPECTED_VEHICLES = ("jackal", "mule", "ferret", "hornet", "mammoth", "ironclad", "anvil", "condor")
EXPECTED_GEAR = ("mg_762", "autocannon", "recoilless", "copper_rad", "gilded_lance", "gold_radiator")


def parse_glb_json(glb_path: Path) -> dict[str, Any]:
    data = glb_path.read_bytes()
    if len(data) < 20:
        raise AssertionError(f"{glb_path}: file too small ({len(data)} bytes)")
    magic, version, total_len = struct.unpack_from("<III", data, 0)
    if magic != 0x46546C67 or version != 2:
        raise AssertionError(f"{glb_path}: invalid GLB header magic={hex(magic)} version={version}")
    if total_len != len(data):
        raise AssertionError(f"{glb_path}: header length {total_len} != file size {len(data)}")
    chunk_len, chunk_type = struct.unpack_from("<II", data, 12)
    if chunk_type != 0x4E4F534A:
        raise AssertionError(f"{glb_path}: first chunk is not JSON ({hex(chunk_type)})")
    return json.loads(data[20 : 20 + chunk_len].decode("utf-8"))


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


def compute_glb_stats(gltf: dict[str, Any]) -> tuple[int, np.ndarray, np.ndarray]:
    nodes = gltf.get("nodes", [])
    meshes = gltf.get("meshes", [])
    accessors = gltf.get("accessors", [])
    scenes = gltf.get("scenes", [])
    root_indices = scenes[gltf.get("scene", 0)]["nodes"] if scenes else list(range(len(nodes)))

    tri_total = 0
    g_min = np.array([math.inf, math.inf, math.inf], dtype=np.float64)
    g_max = np.array([-math.inf, -math.inf, -math.inf], dtype=np.float64)

    def walk(node_idx: int, parent_mat: np.ndarray) -> None:
        nonlocal tri_total, g_min, g_max
        node = nodes[node_idx]
        world = parent_mat @ _node_local_matrix(node)
        if "mesh" in node:
            mesh = meshes[node["mesh"]]
            for prim in mesh.get("primitives", []):
                mode = prim.get("mode", 4)
                if mode == 4:
                    if "indices" in prim:
                        tri_total += accessors[prim["indices"]]["count"] // 3
                    elif "POSITION" in prim.get("attributes", {}):
                        tri_total += accessors[prim["attributes"]["POSITION"]]["count"] // 3
                pos_acc_idx = prim.get("attributes", {}).get("POSITION")
                if pos_acc_idx is not None:
                    acc = accessors[pos_acc_idx]
                    pmin = np.array(acc["min"], dtype=np.float64)
                    pmax = np.array(acc["max"], dtype=np.float64)
                    corners = np.array([
                        [x, y, z, 1.0]
                        for x in (pmin[0], pmax[0])
                        for y in (pmin[1], pmax[1])
                        for z in (pmin[2], pmax[2])
                    ], dtype=np.float64)
                    wc = (world @ corners.T).T[:, :3]
                    g_min = np.minimum(g_min, wc.min(axis=0))
                    g_max = np.maximum(g_max, wc.max(axis=0))
        for child_idx in node.get("children", []):
            walk(child_idx, world)

    ident = np.eye(4, dtype=np.float64)
    for r_idx in root_indices:
        walk(r_idx, ident)

    return tri_total, g_min, g_max


def validate_vehicle(vid: str) -> dict[str, Any]:
    vdir = VEHICLES_DIR / vid
    glb_path = vdir / f"{vid}.glb"
    manifest_path = vdir / "manifest.json"
    if not glb_path.is_file():
        raise AssertionError(f"Missing GLB: {glb_path}")
    if not manifest_path.is_file():
        raise AssertionError(f"Missing manifest: {manifest_path}")

    manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    gltf = parse_glb_json(glb_path)
    nodes = gltf.get("nodes", [])

    # 1. Check hardpoint grid bounds, mask activity, and zero overlaps
    gw, gh = int(manifest["gridWidth"]), int(manifest["gridHeight"])
    mask = manifest["mask"]
    if len(mask) != gw * gh:
        raise AssertionError(f"{vid}: mask length {len(mask)} != {gw * gh}")

    occupied: dict[tuple[int, int], str] = {}
    for hp in manifest["hardpoints"]:
        hx, hy, hw, hh = hp["x"], hp["y"], hp["w"], hp["h"]
        if not (0 <= hx and hx + hw <= gw and 0 <= hy and hy + hh <= gh):
            raise AssertionError(f"{vid}: hardpoint {hp['id']} out of grid bounds ({hx},{hy} {hw}x{hh} on {gw}x{gh})")
        for cy in range(hy, hy + hh):
            for cx in range(hx, hx + hw):
                if not mask[cy * gw + cx]:
                    raise AssertionError(f"{vid}: hardpoint {hp['id']} covers inactive cell ({cx},{cy})")
                if (cx, cy) in occupied:
                    raise AssertionError(f"{vid}: cell ({cx},{cy}) overlaps between {occupied[(cx, cy)]} and {hp['id']}")
                occupied[(cx, cy)] = hp["id"]

    # 2. Check every manifest hardpoint modelNodeId exists as a unique node with extras["rtd.id"] and extras["rtd.kind"]
    by_rtd_id: dict[str, list[dict]] = {}
    by_rtd_joint: dict[str, list[dict]] = {}
    for node in nodes:
        extras = node.get("extras") or {}
        if "rtd.id" in extras:
            by_rtd_id.setdefault(str(extras["rtd.id"]), []).append(node)
        if "rtd.joint" in extras:
            by_rtd_joint.setdefault(str(extras["rtd.joint"]), []).append(node)

    for hp in manifest["hardpoints"]:
        target_id = hp["modelNodeId"]
        matches = by_rtd_id.get(target_id, [])
        if len(matches) != 1:
            raise AssertionError(f"{vid}: hardpoint {target_id!r} matched {len(matches)} GLB nodes (expected 1)")
        node = matches[0]
        extras = node.get("extras", {})
        if extras.get("rtd.kind") != hp["kind"]:
            raise AssertionError(f"{vid}: node {target_id} rtd.kind={extras.get('rtd.kind')!r} != manifest {hp['kind']!r}")
        if node.get("name") != target_id:
            raise AssertionError(f"{vid}: node name {node.get('name')!r} != {target_id!r}")

    # 3. Check every manifest joint exists with rtd.joint, rtd.axis, rtd.min, rtd.max
    for j in manifest["joints"]:
        jid = j["id"]
        matches = by_rtd_joint.get(jid, [])
        if len(matches) != 1:
            raise AssertionError(f"{vid}: joint {jid!r} matched {len(matches)} GLB nodes (expected 1)")
        extras = matches[0].get("extras", {})
        for key in ("rtd.axis", "rtd.min", "rtd.max"):
            if key not in extras:
                raise AssertionError(f"{vid}: joint {jid!r} missing {key} in GLB extras")

    # 4. Check GLB triangle count & grounded +Y-up / +Z-forward bounds
    tri_total, g_min, g_max = compute_glb_stats(gltf)
    if not (1500 <= tri_total <= 35000):
        raise AssertionError(f"{vid}: tri count {tri_total} outside [1500, 35000]")
    if abs(tri_total - manifest["triCount"]) > 0:
        raise AssertionError(f"{vid}: GLB tri count {tri_total} != manifest triCount {manifest['triCount']}")
    if abs(float(g_min[1])) > 0.02:
        raise AssertionError(f"{vid}: GLB not grounded at minY=0 (got minY={g_min[1]:.4f})")
    size = g_max - g_min
    if not (1.2 <= size[0] <= 5.0 and 1.0 <= size[1] <= 3.5 and 2.5 <= size[2] <= 6.5):
        raise AssertionError(f"{vid}: implausible bounds size {size.tolist()}")

    return {
        "id": vid,
        "tris": tri_total,
        "bytes": glb_path.stat().st_size,
        "hardpoints": len(manifest["hardpoints"]),
        "joints": len(manifest["joints"]),
        "minY": round(float(g_min[1]), 4),
        "size": [round(float(v), 3) for v in size],
    }


def validate_gear(gid: str) -> dict[str, Any]:
    glb_path = GEAR_DIR / f"{gid}.glb"
    if not glb_path.is_file():
        raise AssertionError(f"Missing gear GLB: {glb_path}")
    gltf = parse_glb_json(glb_path)
    tri_total, g_min, g_max = compute_glb_stats(gltf)
    if tri_total <= 0 or tri_total > 10000:
        raise AssertionError(f"gear/{gid}: unexpected tri count {tri_total}")
    if abs(float(g_min[1])) > 0.02:
        raise AssertionError(f"gear/{gid}: not grounded at minY=0 (got {g_min[1]:.4f})")
    return {
        "id": gid,
        "tris": tri_total,
        "bytes": glb_path.stat().st_size,
        "size": [round(float(v), 3) for v in (g_max - g_min)],
    }


def main() -> int:
    v_reports = [validate_vehicle(v) for v in EXPECTED_VEHICLES]
    g_reports = [validate_gear(g) for g in EXPECTED_GEAR]
    print("=== VEHICLE GLB VALIDATION PASSED ===")
    for r in v_reports:
        print(f"  {r['id']:8s} | tris={r['tris']:5d} | size={r['size']} | minY={r['minY']} | hps={r['hardpoints']} | joints={r['joints']} | {r['bytes']/1024:.1f} KiB")
    print("=== GEAR GLB VALIDATION PASSED ===")
    for r in g_reports:
        print(f"  {r['id']:14s} | tris={r['tris']:4d} | size={r['size']} | {r['bytes']/1024:.1f} KiB")
    return 0


if __name__ == "__main__":
    sys.exit(main())
