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
import os
import struct
import sys
import zlib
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
    stitch_contact_sheet_grid,
)
import ortho_reference

_DEFAULT_CENTER_E = 2594150.0
_DEFAULT_CENTER_N = 1120050.0
_MICRO_ZONE_NAMES = {
    0: "OldTown",
    1: "Clavau",
    2: "Vissigen",
    3: "Ronquoz",
    4: "Suburban",
    5: "Fortress",
    6: "Civic",
    7: "ModernCommercial",
}
_PINNED_DISTRICTS: list[tuple[str, int, tuple[float, float]]] = [
    ("gare_av_france", 7, (-140.0, 260.0)),
    ("vissigen", 2, (-520.0, 120.0)),
    ("old_town_grand_pont", 0, (-20.0, -40.0)),
    ("ronquoz", 3, (-420.0, 560.0)),
]


def _load_cga_building_meta_map(cga_bin_path: Path) -> dict[int, dict[str, Any]]:
    """Read micro_zone, world_aabb, packed_roof_rgb555 per building_id from RCGB v2."""
    if not cga_bin_path.exists():
        return {}
    raw = cga_bin_path.read_bytes()
    magic, ver, bldg_cnt, _tzc, _tgrid, _tsize, _sha, flags, uncomp_len = struct.unpack_from("<4sIIIIf32sII", raw, 0)
    if magic != b"RCGB" or ver < 1:
        return {}
    body = zlib.decompress(raw[64:]) if (flags & 1) else raw[64:]
    if len(body) != uncomp_len:
        return {}
    out: dict[int, dict[str, Any]] = {}
    off = 0
    for _ in range(bldg_cnt):
        vals = struct.unpack_from("<HBBBBBBI I 3f 3f ff Q IHH", body, off)
        bid = int(vals[0])
        tx, tz = int(vals[1]), int(vals[2])
        mz = int(vals[4])
        packed_rgb = int(vals[20])
        out[bid] = {
            "building_id": bid,
            "tile_xy": [tx, tz],
            "micro_zone_id": mz,
            "micro_zone": _MICRO_ZONE_NAMES.get(mz, f"Zone{mz}"),
            "world_aabb": [
                float(vals[9]), float(vals[10]), float(vals[11]),
                float(vals[12]), float(vals[13]), float(vals[14]),
            ],
            "packed_roof_rgb555": packed_rgb,
            "roof_rgb_sampled": list(ortho_reference.unpack_roof_rgb555(packed_rgb))
            if (packed_rgb & 0x8000) else None,
        }
        off += 64
    return out


def _infer_facade_style_name(micro_zone_id: int, wall_pal: int | None) -> str:
    wp = -1 if wall_pal is None else int(wall_pal)
    if wp in (9, 20, 23):
        return "IndustrialSteel"
    if wp in (7, 8):
        return "VissigenConcrete"
    if wp in (0, 1, 10, 19, 25, 26) or micro_zone_id == 0:
        return "HeritageOldTown"
    return "SwissCrepis"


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
    pin_districts: bool = False,
    cache_dir: Path | None = None,
) -> dict[str, Any]:
    repo_root = Path(__file__).resolve().parents[3]
    out_dir.mkdir(parents=True, exist_ok=True)
    if cache_dir is None:
        cache_dir = Path(os.environ.get("TEMP", "/tmp")) / "sion-cache"

    # Load arena center (cE, cN) from metadata.json if available
    cE, cN = _DEFAULT_CENTER_E, _DEFAULT_CENTER_N
    meta_path = sion_dir / "metadata.json"
    if meta_path.exists():
        try:
            meta_doc = json.loads(meta_path.read_text(encoding="utf-8"))
            lv95 = meta_doc.get("centerLv95") or meta_doc.get("lv95Center")
            if isinstance(lv95, list) and len(lv95) >= 2:
                cE, cN = float(lv95[0]), float(lv95[1])
        except Exception:
            pass

    # Load building manifest metadata (roofPal, wallPal, roofRgb)
    manifest_by_bid: dict[int, dict[str, Any]] = {}
    bldg_manifest_path = sion_dir / "buildings_manifest.json"
    if bldg_manifest_path.exists():
        try:
            bm_doc = json.loads(bldg_manifest_path.read_text(encoding="utf-8"))
            for entry in bm_doc.get("buildings", []):
                manifest_by_bid[int(entry["buildingId"])] = entry
        except Exception:
            pass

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

    # Load ALL building AABBs & metadata from buildings_cga.bin for full neighbor clamping & district pinning
    cga_bin_path = sion_dir / "buildings_cga.bin"
    cga_meta_map = _load_cga_building_meta_map(cga_bin_path)
    if cga_bin_path.exists():
        all_bldg_entries = load_all_building_aabbs(cga_bin_path)
    else:
        all_bldg_entries = [
            (int(b["building_id"]), b["world_aabb"])
            for b in audit.get("worst_buildings", [])
            if "world_aabb" in b
        ]

    # Optionally append 1 representative building per pinned Sion district
    selected_buildings: list[dict[str, Any]] = list(worst_buildings)
    if pin_districts and cga_meta_map:
        seen_bids = {int(b["building_id"]) for b in selected_buildings}
        for dist_tag, target_mz, (ref_x, ref_z) in _PINNED_DISTRICTS:
            best_bid: int | None = None
            best_d2 = float("inf")
            for bid, cm in cga_meta_map.items():
                if bid in seen_bids or cm["micro_zone_id"] != target_mz:
                    continue
                aabb = cm["world_aabb"]
                span_x = aabb[3] - aabb[0]
                span_z = aabb[5] - aabb[2]
                h_m = aabb[4] - aabb[1]
                if span_x < 6.0 or span_z < 6.0 or h_m < 4.5:
                    continue
                cx = 0.5 * (aabb[0] + aabb[3])
                cz = 0.5 * (aabb[2] + aabb[5])
                d2 = (cx - ref_x) ** 2 + (cz - ref_z) ** 2
                if d2 < best_d2:
                    best_d2 = d2
                    best_bid = bid
            if best_bid is not None:
                seen_bids.add(best_bid)
                cm = cga_meta_map[best_bid]
                selected_buildings.append({
                    "building_id": best_bid,
                    "tile_xy": cm["tile_xy"],
                    "world_aabb": cm["world_aabb"],
                    "pinned_district": dist_tag,
                    "roof_r2s_rms_cm": 0.0,
                    "roof_s2r_rms_cm": 0.0,
                    "roof_s2r_gt75_pct": 0.0,
                    "wall_hit_pct": 100.0,
                    "wall_p95_cm": 0.0,
                    "open_edge_count": 0,
                    "inward_tri_count": 0,
                    "error_codes": [f"PIN_{dist_tag.upper()}"],
                })

    # Always load heightmap_05m.u16z so every building & street camera is clamped above terrain
    hm_path = sion_dir / "heightmap_05m.u16z"
    ground_y_fn = load_heightmap_sampler(hm_path) if hm_path.exists() else None

    # 2) Build camera plans and manifest
    all_poses: list[dict[str, Any]] = []
    packet_specs: list[dict[str, Any]] = []
    packets_root = out_dir / "packets"
    packets_root.mkdir(parents=True, exist_ok=True)

    for rank, b in enumerate(selected_buildings, start=1):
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
            include_top_down=True,
            out_dir=frames_dir,
            ground_y_fn=ground_y_fn,
        )
        all_poses.extend(poses)
        cm = cga_meta_map.get(bid, {})
        bm_entry = manifest_by_bid.get(bid, {})
        mz_id = int(cm.get("micro_zone_id", -1))
        mz_name = cm.get("micro_zone", "Unknown")
        wall_pal = bm_entry.get("wallPal")
        roof_pal = bm_entry.get("roofPal")
        roof_rgb_sampled = bm_entry.get("roofRgb") or cm.get("roof_rgb_sampled")
        facade_style = _infer_facade_style_name(mz_id, wall_pal)
        ortho_ref_path = frames_dir / f"bldg_{bid}_ortho_ref.png"
        ortho_reference.render_ortho_reference_panel(
            world_aabb=my_aabb,
            cache_dir=cache_dir,
            cE=cE,
            cN=cN,
            out_path=ortho_ref_path,
            size=(width, height),
            pad_m=18.0,
            header_text="SWISSIMAGE 10cm",
        )
        header = (
            f"#{rank} bldg={bid} [{mz_name}/{facade_style}] wp={wall_pal} rp={roof_pal} "
            f"r2s={b['roof_r2s_rms_cm']:.0f}cm s2r={b['roof_s2r_rms_cm']:.0f}cm | "
            f"wall={b['wall_hit_pct']:.0f}% [{','.join(b['error_codes'])}]"
        )
        packet_specs.append({
            "kind": "building",
            "id": f"building_{bid}",
            "rank": rank,
            "pkt_dir": pkt_dir,
            "header": header,
            "poses": poses,
            "ortho_ref_png": ortho_ref_path,
            "roof_rgb_sampled": roof_rgb_sampled,
            "roof_pal": roof_pal,
            "wall_pal": wall_pal,
            "micro_zone": mz_name,
            "facade_style": facade_style,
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
            include_top_down=True,
            out_dir=frames_dir,
        )
        all_poses.extend(poses)
        ortho_ref_path = frames_dir / f"street_{tx}_{tz}_ortho_ref.png"
        ortho_reference.render_ortho_reference_panel(
            world_aabb=[wx - 12.0, gy, wz - 12.0, wx + 12.0, gy + 10.0, wz + 12.0],
            cache_dir=cache_dir,
            cE=cE,
            cN=cN,
            out_path=ortho_ref_path,
            size=(width, height),
            pad_m=18.0,
            header_text="SWISSIMAGE 10cm",
        )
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
            "ortho_ref_png": ortho_ref_path,
            "roof_rgb_sampled": None,
            "roof_pal": None,
            "wall_pal": None,
            "micro_zone": "Street",
            "facade_style": None,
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

    # 4) Stitch 4x2 contact sheets and emit CriticPacket directories
    emitted_packets: list[dict[str, Any]] = []
    for spec in packet_specs:
        pkt_dir: Path = spec["pkt_dir"]
        poses = spec["poses"]
        frame_paths = [Path(p["out_path"]) for p in poses]
        labels = [p["label"] for p in poses]
        ortho_ref_path: Path = spec["ortho_ref_png"]
        if ortho_ref_path.exists():
            frame_paths.append(ortho_ref_path)
            labels.append("SWISSIMAGE 10cm")
        sheet_path = pkt_dir / "contact_sheet.png"
        stitch_contact_sheet_grid(frame_paths, labels, sheet_path, header_text=spec["header"], cols=4, rows=2)

        attr_payload = {
            "packet_id": spec["id"],
            "kind": spec["kind"],
            "rank": spec["rank"],
            "contact_sheet": str(sheet_path.resolve()),
            "ortho_ref_png": str(ortho_ref_path.resolve()),
            "roof_rgb_sampled": spec["roof_rgb_sampled"],
            "roof_pal": spec["roof_pal"],
            "wall_pal": spec["wall_pal"],
            "micro_zone": spec["micro_zone"],
            "facade_style": spec["facade_style"],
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
            "ortho_ref_png": str(ortho_ref_path.resolve()),
            "roof_rgb_sampled": spec["roof_rgb_sampled"],
            "roof_pal": spec["roof_pal"],
            "wall_pal": spec["wall_pal"],
            "micro_zone": spec["micro_zone"],
            "facade_style": spec["facade_style"],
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
    ap.add_argument("--pin-districts", action="store_true", help="Pin 1 representative building each from Gare/Av. de France, Vissigen, Old Town Grand-Pont, and Ronquoz.")
    ap.add_argument("--cache-dir", type=Path, default=None, help="Raw Sion cache directory (containing swissimage_10cm/).")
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
        pin_districts=args.pin_districts,
        cache_dir=args.cache_dir,
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
