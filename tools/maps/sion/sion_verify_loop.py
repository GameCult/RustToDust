#!/usr/bin/env python3
"""
End-to-end Sion verification loop orchestrator:
  1. Runs `lidar_fit_audit.py --v2-out` (or loads an existing `--audit-json`)
  2. Generates collision-aware 360° camera plans from `worst_buildings` + `worst_street_tiles`
  3. Invokes `capture_daemon_views.py` / `arenabench render-batch` against `--renderer-daemon`
  4. Stitches 3x2 contact sheets and emits `CriticPacket` directories (`contact_sheet.png` + `attribution.json`)
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from typing import Any

# Ensure sibling imports work whether executed directly or as a module
_THIS_DIR = Path(__file__).resolve().parent
if str(_THIS_DIR) not in sys.path:
    sys.path.insert(0, str(_THIS_DIR))

import numpy as np
from capture_daemon_views import (
    build_building_360_plan,
    build_street_corridor_plan,
    invoke_render_batch,
    load_all_building_aabbs,
    load_heightmap_sampler,
    stitch_contact_sheet_3x2,
)


def _aabb_distance_xz(a: list[float], b: list[float]) -> float:
    dx = max(0.0, max(a[0] - b[3], b[0] - a[3]))
    dz = max(0.0, max(a[2] - b[5], b[2] - a[5]))
    return (dx * dx + dz * dz) ** 0.5


def run_verify_loop(
    sion_dir: Path,
    out_dir: Path,
    renderer_daemon: str,
    indexed_dir: Path | None = None,
    audit_json: Path | None = None,
    renderer_rpk: str | None = None,
    allow_insecure_loopback: bool = False,
    max_buildings: int = 10,
    max_streets: int = 4,
    width: int = 640,
    height: int = 360,
    seed: int = 42,
    arenabench_dll: Path | None = None,
) -> dict[str, Any]:
    repo_root = Path(__file__).resolve().parents[3]
    out_dir.mkdir(parents=True, exist_ok=True)

    # 1) Load or run bidirectional LiDAR audit v2
    if audit_json is not None and audit_json.exists():
        print(f"[VerifyLoop] Using existing v2 audit: {audit_json}", flush=True)
        audit = json.loads(audit_json.read_text(encoding="utf-8"))
        v2_path = audit_json
    else:
        if indexed_dir is None:
            raise ValueError("Either --audit-json (existing) or --indexed-dir must be provided.")
        from lidar_fit_audit import run_audit
        v2_path = out_dir / "lidar_audit_v2.json"
        audit = run_audit(
            sion_dir=sion_dir,
            indexed_dir=indexed_dir,
            out_json=None,
            v2_out=v2_path,
            top_k=max(25, max_buildings),
            top_k_streets=max(16, max_streets),
        )

    worst_buildings = audit.get("worst_buildings", [])[:max_buildings]
    worst_streets = audit.get("worst_street_tiles", [])[:max_streets]

    # Load ALL building AABBs from buildings_cga.bin for full neighbor collision clamping
    cga_bin_path = sion_dir / "buildings_cga.bin"
    if cga_bin_path.exists():
        all_bldg_entries = load_all_building_aabbs(cga_bin_path)
    else:
        all_bldg_entries = [
            (int(b["building_id"]), b["world_aabb"])
            for b in audit.get("worst_buildings", [])
            if "world_aabb" in b
        ]

    # Always load heightmap_05m.u16z so every building & street camera is clamped above terrain
    hm_path = sion_dir / "heightmap_05m.u16z"
    ground_y_fn = load_heightmap_sampler(hm_path) if hm_path.exists() else None

    # 2) Build camera plans and manifest
    all_poses: list[dict[str, Any]] = []
    packet_specs: list[dict[str, Any]] = []
    packets_root = out_dir / "packets"
    packets_root.mkdir(parents=True, exist_ok=True)

    for rank, b in enumerate(worst_buildings, start=1):
        bid = int(b["building_id"])
        pkt_dir = packets_root / f"building_{bid}"
        frames_dir = pkt_dir / "frames"
        frames_dir.mkdir(parents=True, exist_ok=True)

        my_aabb = b["world_aabb"]
        neighbors = [
            nb_aabb
            for nb_id, nb_aabb in all_bldg_entries
            if nb_id != bid and _aabb_distance_xz(my_aabb, nb_aabb) <= 65.0
        ]

        poses = build_building_360_plan(
            target_id=f"bldg_{bid}",
            world_aabb=my_aabb,
            neighbor_aabbs=neighbors,
            worst_face_normal=b.get("worst_face_normal", [0.0, 0.0, 1.0]),
            include_street_level=True,
            out_dir=frames_dir,
            ground_y_fn=ground_y_fn,
        )
        all_poses.extend(poses)
        header = (
            f"#{rank} bldg={bid} tile={b['tile_xy']} | "
            f"r2s={b['roof_r2s_rms_cm']:.0f}cm s2r={b['roof_s2r_rms_cm']:.0f}cm(>75:{b['roof_s2r_gt75_pct']:.0f}%) | "
            f"wall={b['wall_hit_pct']:.0f}% p95={b['wall_p95_cm']:.0f}cm | "
            f"open={b['open_edge_count']} inv={b['inward_tri_count']} [{','.join(b['error_codes'])}]"
        )
        packet_specs.append({
            "kind": "building",
            "id": f"building_{bid}",
            "rank": rank,
            "pkt_dir": pkt_dir,
            "header": header,
            "poses": poses,
            "attribution": b,
        })

    for rank, st in enumerate(worst_streets, start=1):
        tx, tz = int(st["tile_xy"][0]), int(st["tile_xy"][1])
        wx, wz = float(st["worst_xz"][0]), float(st["worst_xz"][1])
        pkt_dir = packets_root / f"street_tile_{tx}_{tz}"
        frames_dir = pkt_dir / "frames"
        frames_dir.mkdir(parents=True, exist_ok=True)

        gy = float(ground_y_fn(wx, wz)) if ground_y_fn is not None else 0.0

        poses = build_street_corridor_plan(
            tile_xy=(tx, tz),
            worst_xz=(wx, wz),
            ground_y=gy,
            eye_height_m=1.65,
            out_dir=frames_dir,
        )
        all_poses.extend(poses)
        header = (
            f"#{rank} street=({tx},{tz}) dorito={st['dorito_area_m2']:.1f}m2 "
            f"max={st['max_protrusion_cm']:.0f}cm | s2r={st['street_s2r_rms_cm']:.0f}cm "
            f"r2s={st['street_r2s_rms_cm']:.0f}cm [{','.join(st['error_codes'])}]"
        )
        packet_specs.append({
            "kind": "street_tile",
            "id": f"street_tile_{tx}_{tz}",
            "rank": rank,
            "pkt_dir": pkt_dir,
            "header": header,
            "poses": poses,
            "attribution": st,
        })

    if not all_poses:
        raise RuntimeError("No targets selected for capture (worst_buildings and worst_street_tiles empty).")

    manifest_path = out_dir / "capture_manifest.json"
    manifest = {
        "map": "sion",
        "seed": seed,
        "width": width,
        "height": height,
        "poses": [
            {
                "id": p["id"],
                "pos": p["pos"],
                "look_at": p["look_at"],
                "fov_deg": p["fov_deg"],
                "out_path": p["out_path"],
            }
            for p in all_poses
        ],
    }
    manifest_path.write_text(json.dumps(manifest, indent=2), encoding="utf-8")
    print(f"[VerifyLoop] Wrote {len(all_poses)} camera poses across {len(packet_specs)} targets to {manifest_path}", flush=True)

    # 3) Batch-capture all views over one warm renderer daemon
    invoke_render_batch(
        manifest_path=manifest_path,
        renderer_daemon=renderer_daemon,
        repo_root=repo_root,
        renderer_rpk=renderer_rpk,
        allow_insecure_loopback=allow_insecure_loopback,
        arenabench_dll=arenabench_dll,
    )

    # 4) Stitch contact sheets and emit CriticPacket directories
    emitted_packets: list[dict[str, Any]] = []
    for spec in packet_specs:
        pkt_dir: Path = spec["pkt_dir"]
        poses = spec["poses"]
        frame_paths = [Path(p["out_path"]) for p in poses]
        labels = [p["label"] for p in poses]
        sheet_path = pkt_dir / "contact_sheet.png"
        stitch_contact_sheet_3x2(frame_paths, labels, sheet_path, header_text=spec["header"])

        attr_payload = {
            "packet_id": spec["id"],
            "kind": spec["kind"],
            "rank": spec["rank"],
            "contact_sheet": str(sheet_path.resolve()),
            "audit_source": str(v2_path.resolve()),
            "metrics": spec["attribution"],
            "poses": poses,
        }
        attr_path = pkt_dir / "attribution.json"
        attr_path.write_text(json.dumps(attr_payload, indent=2), encoding="utf-8")
        emitted_packets.append({
            "packet_id": spec["id"],
            "kind": spec["kind"],
            "rank": spec["rank"],
            "contact_sheet": str(sheet_path.resolve()),
            "attribution": str(attr_path.resolve()),
        })
        print(f"[VerifyLoop] Emitted CriticPacket: {pkt_dir}", flush=True)

    summary = {
        "audit_json": str(v2_path.resolve()),
        "manifest_json": str(manifest_path.resolve()),
        "global_summary": audit.get("global_summary", {}),
        "packets": emitted_packets,
    }
    summary_path = out_dir / "verify_summary.json"
    summary_path.write_text(json.dumps(summary, indent=2), encoding="utf-8")
    print(f"[VerifyLoop] Complete! Summary -> {summary_path}", flush=True)
    return summary


def main() -> int:
    ap = argparse.ArgumentParser(description="Orchestrate Sion bidirectional LiDAR audit + 360° CultNet daemon CriticPackets.")
    ap.add_argument("--sion-dir", type=Path, default=Path(__file__).resolve().parents[3] / "assets" / "maps" / "sion")
    ap.add_argument("--indexed-dir", type=Path, default=None, help="Path to swisssurface3d/indexed_pts_v1/ (if running audit).")
    ap.add_argument("--audit-json", type=Path, default=None, help="Existing lidar_audit_v2.json to reuse.")
    ap.add_argument("--out-dir", type=Path, required=True, help="Output directory for packets and summary.")
    ap.add_argument("--renderer-daemon", type=str, required=True, help="host:port[@64-hex-rpk]")
    ap.add_argument("--renderer-rpk", type=str, default=None)
    ap.add_argument("--allow-insecure-loopback", action="store_true")
    ap.add_argument("--max-buildings", type=int, default=10)
    ap.add_argument("--max-streets", type=int, default=4)
    ap.add_argument("--width", type=int, default=640)
    ap.add_argument("--height", type=int, default=360)
    ap.add_argument("--seed", type=int, default=42)
    ap.add_argument("--arenabench-dll", type=Path, default=None)
    args = ap.parse_args()

    run_verify_loop(
        sion_dir=args.sion_dir,
        out_dir=args.out_dir,
        renderer_daemon=args.renderer_daemon,
        indexed_dir=args.indexed_dir,
        audit_json=args.audit_json,
        renderer_rpk=args.renderer_rpk,
        allow_insecure_loopback=args.allow_insecure_loopback,
        max_buildings=args.max_buildings,
        max_streets=args.max_streets,
        width=args.width,
        height=args.height,
        seed=args.seed,
        arenabench_dll=args.arenabench_dll,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
