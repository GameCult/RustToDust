#!/usr/bin/env python3
"""
CultNet Renderer Daemon 360° batch capture & 3x2 contact-sheet stitcher for Sion verification.

Computes collision-aware FreePose camera plans around buildings and street corridors,
executes a single batched `arenabench render-batch` invocation against a warm Godot
renderer daemon over CultNet QUIC, and stitches each target's 6 views into a labelled
3x2 PNG contact sheet.
"""

from __future__ import annotations

import argparse
import json
import math
import os
import struct
import subprocess
import sys
import zlib
from pathlib import Path
from typing import Any, Callable

import numpy as np

try:
    from PIL import Image, ImageDraw, ImageFont
    _HAS_PIL = True
except ImportError:
    _HAS_PIL = False

try:
    import imagecodecs
    _HAS_IMAGECODECS = True
except ImportError:
    _HAS_IMAGECODECS = False


# ---------------------------------------------------------------------------
# Collision-aware ray-AABB clamping
# ---------------------------------------------------------------------------
def _ray_aabb_first_hit(
    origin: np.ndarray,
    direction: np.ndarray,
    max_t: float,
    aabb: list[float] | tuple[float, ...],
    pad_m: float = 1.5,
) -> float | None:
    """
    Slab intersection for ray `origin + t * direction` (`t in (0.5, max_t]`) against
    padded AABB `[xmin, ymin, zmin, xmax, ymax, zmax]`. Returns entry `t` or `None`.
    """
    bmin = np.array([aabb[0] - pad_m, aabb[1] - pad_m, aabb[2] - pad_m], dtype=np.float64)
    bmax = np.array([aabb[3] + pad_m, aabb[4] + pad_m, aabb[5] + pad_m], dtype=np.float64)

    tmin = 0.5
    tmax = max_t
    for axis in range(3):
        d = float(direction[axis])
        o = float(origin[axis])
        if abs(d) < 1e-8:
            if o < bmin[axis] or o > bmax[axis]:
                return None
        else:
            inv_d = 1.0 / d
            t1 = (bmin[axis] - o) * inv_d
            t2 = (bmax[axis] - o) * inv_d
            if t1 > t2:
                t1, t2 = t2, t1
            tmin = max(tmin, t1)
            tmax = min(tmax, t2)
            if tmin > tmax:
                return None
    if 0.5 < tmin <= max_t:
        return float(tmin)
    return None


def _clamp_camera_clear_of_neighbors(
    look_at: np.ndarray,
    desired_pos: np.ndarray,
    neighbor_aabbs: list[list[float]],
    min_dist: float,
    floor_y: float,
    allow_elevate: bool = True,
) -> np.ndarray:
    """
    Clamp `desired_pos` along the ray from `look_at` so it never penetrates or sits behind
    any neighboring building AABB. If clamping would squeeze closer than `min_dist` and
    `allow_elevate` is True, lifts the camera above the occluding neighbor roof.
    """
    vec = desired_pos - look_at
    dist = float(np.linalg.norm(vec))
    if dist < 1e-4:
        return desired_pos.copy()
    ray_dir = vec / dist

    best_t: float | None = None
    blocking_ymax = floor_y
    for nb in neighbor_aabbs:
        t_hit = _ray_aabb_first_hit(look_at, ray_dir, dist, nb, pad_m=1.5)
        if t_hit is not None:
            if best_t is None or t_hit < best_t:
                best_t = t_hit
                blocking_ymax = max(blocking_ymax, float(nb[4]))

    pos = desired_pos.copy()
    if best_t is not None:
        safe_dist = best_t - 1.5
        if safe_dist >= min_dist:
            pos = look_at + ray_dir * safe_dist
        elif allow_elevate:
            pos = look_at + ray_dir * max(min_dist, safe_dist)
            pos[1] = max(pos[1], blocking_ymax + 3.0)
        else:
            pos = look_at + ray_dir * max(3.5, safe_dist)

    pos[1] = max(pos[1], floor_y)
    return pos


# ---------------------------------------------------------------------------
# Lightweight RDHM v2 heightmap & RCGB v2 building-AABB loaders (numpy-only)
# ---------------------------------------------------------------------------
_ARENA_SIZE_M = 3072.0
_HALF_EXTENT_M = 1536.0


def load_heightmap_sampler(hm_path: Path) -> Callable[[float, float], float]:
    """Load `heightmap_05m.u16z` (RDHM v2) and return a fast bilinear `(x, z) -> ground_y` callable."""
    raw = hm_path.read_bytes()
    magic, ver, grid_res, min_y, scale, _ = struct.unpack_from("<4sIIffI", raw, 0)
    if magic != b"RDHM" or ver != 2:
        raise RuntimeError(f"Unsupported heightmap format in {hm_path}")
    payload = zlib.decompress(raw[24:])
    zz = np.frombuffer(payload, dtype="<u2").reshape(grid_res, grid_res)
    diff = ((zz.astype(np.int32) >> 1) ^ -(zz.astype(np.int32) & 1)).astype(np.int64)
    col0 = np.cumsum(diff[:, 0]) & 0xFFFF
    q = np.empty((grid_res, grid_res), dtype=np.int64)
    q[:, 0] = col0
    q[:, 1:] = (col0[:, None] + np.cumsum(diff[:, 1:], axis=1)) & 0xFFFF
    hm = (min_y + q.astype(np.float32) * scale).astype(np.float32)
    cell_m = _ARENA_SIZE_M / (grid_res - 1)

    def _sample(x: float, z: float) -> float:
        fx = min(max((float(x) + _HALF_EXTENT_M) / cell_m, 0.0), grid_res - 1.0001)
        fz = min(max((float(z) + _HALF_EXTENT_M) / cell_m, 0.0), grid_res - 1.0001)
        ix = min(max(int(math.floor(fx)), 0), grid_res - 2)
        iz = min(max(int(math.floor(fz)), 0), grid_res - 2)
        tx = fx - ix
        tz = fz - iz
        h00 = float(hm[iz, ix])
        h10 = float(hm[iz, ix + 1])
        h01 = float(hm[iz + 1, ix])
        h11 = float(hm[iz + 1, ix + 1])
        return (h00 * (1.0 - tx) + h10 * tx) * (1.0 - tz) + (h01 * (1.0 - tx) + h11 * tx) * tz

    return _sample


def load_all_building_aabbs(cga_bin_path: Path) -> list[tuple[int, list[float]]]:
    """Load `(building_id, [xmin, ymin, zmin, xmax, ymax, zmax])` for every building in `buildings_cga.bin`."""
    raw = cga_bin_path.read_bytes()
    magic, ver, bldg_cnt, _tzc, _tgrid, _tsize, _sha, flags, uncomp_len = struct.unpack_from("<4sIIIIf32sII", raw, 0)
    if magic != b"RCGB" or ver < 1:
        raise RuntimeError(f"Unsupported RCGB header in {cga_bin_path}")
    body = zlib.decompress(raw[64:]) if (flags & 1) else raw[64:]
    if len(body) != uncomp_len:
        raise RuntimeError(f"RCGB body length mismatch in {cga_bin_path}")
    out: list[tuple[int, list[float]]] = []
    off = 0
    for _ in range(bldg_cnt):
        vals = struct.unpack_from("<HBBBBBBI I 3f 3f ff Q IHH", body, off)
        bid = int(vals[0])
        out.append((bid, [
            float(vals[9]), float(vals[10]), float(vals[11]),
            float(vals[12]), float(vals[13]), float(vals[14]),
        ]))
        off += 64
    return out


# ---------------------------------------------------------------------------
# Camera plan builders
# ---------------------------------------------------------------------------
def build_building_360_plan(
    target_id: str,
    world_aabb: list[float],
    neighbor_aabbs: list[list[float]] | None = None,
    worst_face_normal: list[float] | None = None,
    include_street_level: bool = True,
    include_top_down: bool = True,
    out_dir: Path | None = None,
    fov_deg: float = 58.0,
    ground_y_fn: Callable[[float, float], float] | None = None,
) -> list[dict[str, Any]]:
    """
    Compute 6 collision-aware FreePose views around a building:
      1. north (orbit -Z)
      2. east  (orbit +X)
      3. south (orbit +Z)
      4. west  (orbit -X)
      5. oblique_45 (elevated 45-deg roof overview)
      6. street_level (1.65m eye-height above terrain facing `worst_face_normal`, or opposite oblique if disabled)
    When `ground_y_fn` is provided (from `heightmap_05m.u16z`), clamps all orbit cameras to
    `>= ground_at_cam + 4.0m` and `street_level` to `max(ground_at_cam + 1.65, target_ground + 1.65)`
    looking at `target_ground + 4.5m` so plinth skirts (`<= terrain - 3.9m`) never put cameras underground.
    """
    xmin, ymin, zmin, xmax, ymax, zmax = [float(v) for v in world_aabb]
    cx = 0.5 * (xmin + xmax)
    cy = 0.5 * (ymin + ymax)
    cz = 0.5 * (zmin + zmax)
    hx = max(1.0, 0.5 * (xmax - xmin))
    hy = max(1.5, 0.5 * (ymax - ymin))
    hz = max(1.0, 0.5 * (zmax - zmin))
    r_xz = math.hypot(hx, hz)

    target_ground = float(ground_y_fn(cx, cz)) if ground_y_fn is not None else ymin
    neighbors = list(neighbor_aabbs or [])
    d_orbit = min(56.0, max(16.0, r_xz * 2.1 + 8.0))
    y_orbit = ymax + max(4.5, hy * 0.65)
    look_mid = np.array([cx, max(target_ground + 3.0, cy + hy * 0.10), cz], dtype=np.float64)
    min_orbit_dist = max(6.0, r_xz + 3.0)

    # Horizontal worst_face_normal for street-level view
    wn = np.array(worst_face_normal if worst_face_normal is not None else [0.0, 0.0, 1.0], dtype=np.float64)
    wn_xz = np.array([wn[0], 0.0, wn[2]], dtype=np.float64)
    wn_len = float(np.linalg.norm(wn_xz))
    if wn_len < 1e-4:
        wn_xz = np.array([0.0, 0.0, 1.0], dtype=np.float64)
    else:
        wn_xz /= wn_len

    views_spec: list[tuple[str, np.ndarray, np.ndarray, float, bool]] = [
        ("north", np.array([cx, y_orbit, cz - d_orbit], dtype=np.float64), look_mid, target_ground + 4.0, True),
        ("east", np.array([cx + d_orbit, y_orbit, cz], dtype=np.float64), look_mid, target_ground + 4.0, True),
        ("south", np.array([cx, y_orbit, cz + d_orbit], dtype=np.float64), look_mid, target_ground + 4.0, True),
        ("west", np.array([cx - d_orbit, y_orbit, cz], dtype=np.float64), look_mid, target_ground + 4.0, True),
        (
            "oblique_45",
            np.array([cx + d_orbit * 0.72, ymax + d_orbit * 0.78, cz + d_orbit * 0.72], dtype=np.float64),
            np.array([cx, ymax - hy * 0.15, cz], dtype=np.float64),
            ymax + 5.0,
            True,
        ),
    ]

    if include_street_level:
        d_street = min(32.0, max(10.0, r_xz + 7.5))
        sx = cx + wn_xz[0] * d_street
        sz = cz + wn_xz[2] * d_street
        ground_at_st = float(ground_y_fn(sx, sz)) if ground_y_fn is not None else target_ground
        eye_y = max(ground_at_st + 1.65, target_ground + 1.65)
        street_pos = np.array([sx, eye_y, sz], dtype=np.float64)
        street_look = np.array([cx, target_ground + 4.5, cz], dtype=np.float64)
        views_spec.append(("street_level", street_pos, street_look, eye_y, False))
    else:
        views_spec.append((
            "oblique_225",
            np.array([cx - d_orbit * 0.72, ymax + d_orbit * 0.78, cz - d_orbit * 0.72], dtype=np.float64),
            np.array([cx, ymax - hy * 0.15, cz], dtype=np.float64),
            ymax + 5.0,
            True,
        ))

    poses: list[dict[str, Any]] = []
    for label, desired_pos, look_at, floor_y, allow_elev in views_spec:
        clamped = _clamp_camera_clear_of_neighbors(
            look_at,
            desired_pos,
            neighbors,
            min_dist=min_orbit_dist if allow_elev else max(5.0, r_xz + 2.0),
            floor_y=floor_y,
            allow_elevate=allow_elev,
        )
        # Re-clamp final Y against actual terrain height at the post-clamp (cam_x, cam_z)
        if ground_y_fn is not None:
            ground_at_cam = float(ground_y_fn(clamped[0], clamped[2]))
            if label == "street_level":
                clamped[1] = max(clamped[1], ground_at_cam + 1.65, target_ground + 1.65)
            else:
                clamped[1] = max(clamped[1], ground_at_cam + 4.0)

        pose_id = f"{target_id}_{label}"
        out_path = str((out_dir / f"{pose_id}.png").resolve()) if out_dir is not None else f"{pose_id}.png"
        poses.append({
            "id": pose_id,
            "label": label,
            "pos": [round(float(clamped[0]), 3), round(float(clamped[1]), 3), round(float(clamped[2]), 3)],
            "look_at": [round(float(look_at[0]), 3), round(float(look_at[1]), 3), round(float(look_at[2]), 3)],
            "fov_deg": float(fov_deg),
            "out_path": out_path,
        })

    if include_top_down:
        # Directly above (cx, cz) with tiny +Z nudge so LookAt(up=+Y) keeps North (-Z) at top of frame
        td_height = ymax + max(34.0, r_xz * 2.5 + 16.0)
        td_pos = [round(float(cx), 3), round(float(td_height), 3), round(float(cz + 0.15), 3)]
        td_look = [round(float(cx), 3), round(float(ymax), 3), round(float(cz), 3)]
        pose_id = f"{target_id}_top_down_ortho"
        out_path = str((out_dir / f"{pose_id}.png").resolve()) if out_dir is not None else f"{pose_id}.png"
        poses.append({
            "id": pose_id,
            "label": "top_down_render",
            "pos": td_pos,
            "look_at": td_look,
            "fov_deg": float(fov_deg),
            "out_path": out_path,
        })
    return poses


def build_street_corridor_plan(
    tile_xy: list[int] | tuple[int, int],
    worst_xz: list[float] | tuple[float, float],
    ground_y: float = 0.0,
    eye_height_m: float = 1.65,
    include_top_down: bool = True,
    out_dir: Path | None = None,
    fov_deg: float = 58.0,
) -> list[dict[str, Any]]:
    """
    Compute 6 (or 7 with top_down_ortho) views for a street tile corridor / dorito site:
      4-direction street-level (N, E, S, W at `eye_height_m` above `ground_y`)
      + 2 elevated overviews (oblique_low + overview_high)
      + optional top_down_ortho directly above `worst_xz` (North = -Z up).
    """
    tx, tz = int(tile_xy[0]), int(tile_xy[1])
    wx, wz = float(worst_xz[0]), float(worst_xz[1])
    target_id = f"street_{tx}_{tz}"
    eye_y = float(ground_y) + float(eye_height_m)
    look_ground = [wx, float(ground_y) + 0.5, wz]
    d_st = 14.0

    specs = [
        ("street_north", [wx, eye_y, wz - d_st], look_ground),
        ("street_east", [wx + d_st, eye_y, wz], look_ground),
        ("street_south", [wx, eye_y, wz + d_st], look_ground),
        ("street_west", [wx - d_st, eye_y, wz], look_ground),
        ("overview_oblique", [wx + 18.0, float(ground_y) + 18.0, wz + 18.0], look_ground),
        ("overview_high", [wx - 12.0, float(ground_y) + 34.0, wz - 12.0], look_ground),
    ]
    if include_top_down:
        specs.append(("top_down_render", [wx, float(ground_y) + 42.0, wz + 0.15], look_ground))

    poses: list[dict[str, Any]] = []
    for label, pos, look in specs:
        pose_id = f"{target_id}_{label}"
        out_path = str((out_dir / f"{pose_id}.png").resolve()) if out_dir is not None else f"{pose_id}.png"
        poses.append({
            "id": pose_id,
            "label": label,
            "pos": [round(float(pos[0]), 3), round(float(pos[1]), 3), round(float(pos[2]), 3)],
            "look_at": [round(float(look[0]), 3), round(float(look[1]), 3), round(float(look[2]), 3)],
            "fov_deg": float(fov_deg),
            "out_path": out_path,
        })
    return poses


# ---------------------------------------------------------------------------
# Contact sheet stitcher (3x2 labelled PNG)
# ---------------------------------------------------------------------------
def _load_rgb_array(path: Path) -> np.ndarray:
    if _HAS_PIL:
        with Image.open(path) as im:
            return np.asarray(im.convert("RGB"), dtype=np.uint8)
    if _HAS_IMAGECODECS:
        arr = imagecodecs.png_decode(path.read_bytes())
        if arr.ndim == 2:
            return np.stack([arr, arr, arr], axis=-1)
        return arr[..., :3].astype(np.uint8)
    raise RuntimeError("Neither Pillow (PIL) nor imagecodecs is available to decode PNG frames.")


def stitch_contact_sheet_grid(
    frame_paths: list[Path],
    labels: list[str],
    out_path: Path,
    header_text: str = "",
    cols: int = 4,
    rows: int = 2,
) -> Path:
    """
    Stitch up to `cols * rows` PNG frames into a labelled contact sheet using pure numpy +
    `imagecodecs.png_encode` (with crisp 5x7 bitmap banners and zero Pillow dependency).
    """
    if not frame_paths:
        raise ValueError("stitch_contact_sheet_grid requires at least 1 frame.")

    out_path = Path(out_path)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    max_slots = max(1, int(cols) * int(rows))

    # Load all existing frames
    arrays = [_load_rgb_array(Path(p)) for p in frame_paths[:max_slots]]
    ph, pw, _ = arrays[0].shape
    banner_h = 26 if header_text else 0
    sheet_arr = np.full((banner_h + ph * rows, pw * cols, 3), 18, dtype=np.uint8)

    try:
        from ortho_reference import draw_text_numpy
    except ImportError:
        draw_text_numpy = None

    if header_text:
        sheet_arr[0:banner_h, :] = (24, 28, 36)
        if draw_text_numpy is not None:
            draw_text_numpy(sheet_arr, 8, 9, header_text, color=(240, 244, 248), scale=1)

    for idx, arr in enumerate(arrays):
        r = idx // cols
        c = idx % cols
        y0 = banner_h + r * ph
        x0 = c * pw
        h_use = min(ph, arr.shape[0])
        w_use = min(pw, arr.shape[1])
        sheet_arr[y0 : y0 + h_use, x0 : x0 + w_use] = arr[:h_use, :w_use]
        lbl = labels[idx] if idx < len(labels) else f"view_{idx}"
        if lbl and draw_text_numpy is not None:
            box_w = min(pw - 8, max(84, len(lbl) * 6 + 16))
            sheet_arr[y0 + 6 : y0 + 24, x0 + 6 : x0 + 6 + box_w] = (12, 14, 18)
            draw_text_numpy(sheet_arr, x0 + 12, y0 + 11, lbl, color=(255, 232, 140), scale=1)

    if _HAS_IMAGECODECS:
        out_path.write_bytes(imagecodecs.png_encode(np.ascontiguousarray(sheet_arr, dtype=np.uint8)))
    elif _HAS_PIL:
        Image.fromarray(sheet_arr, mode="RGB").save(out_path, format="PNG")
    else:
        raise RuntimeError("Neither imagecodecs nor Pillow is available to encode contact sheet PNG.")
    return out_path


def stitch_contact_sheet_3x2(
    frame_paths: list[Path],
    labels: list[str],
    out_path: Path,
    header_text: str = "",
) -> Path:
    """Compatibility wrapper for 3x2 contact sheets; delegates to `stitch_contact_sheet_grid`."""
    return stitch_contact_sheet_grid(frame_paths, labels, out_path, header_text=header_text, cols=3, rows=2)


# ---------------------------------------------------------------------------
# Invoke `arenabench render-batch`
# ---------------------------------------------------------------------------
def _find_arenabench_dll(repo_root: Path) -> Path | None:
    candidates = [
        repo_root / "src" / "RustToDust.ArenaBench" / "bin" / "Release" / "net8.0" / "RustToDust.ArenaBench.dll",
        repo_root / "src" / "RustToDust.ArenaBench" / "bin" / "Debug" / "net8.0" / "RustToDust.ArenaBench.dll",
    ]
    for c in candidates:
        if c.exists():
            return c
    return None


def invoke_render_batch(
    manifest_path: Path,
    renderer_daemon: str,
    repo_root: Path,
    renderer_rpk: str | None = None,
    allow_insecure_loopback: bool = False,
    arenabench_dll: Path | None = None,
    timeout_seconds: int = 120,
) -> None:
    """Invoke `arenabench render-batch` once against a warm Godot renderer daemon."""
    dll = arenabench_dll or _find_arenabench_dll(repo_root)
    if dll is not None and dll.exists():
        cmd = ["dotnet", "exec", str(dll), "render-batch"]
    else:
        csproj = repo_root / "src" / "RustToDust.ArenaBench" / "RustToDust.ArenaBench.csproj"
        cmd = ["dotnet", "run", "--no-build", "-c", "Release", "--project", str(csproj), "--", "render-batch"]

    cmd.extend([
        "--manifest", str(manifest_path),
        "--renderer-daemon", renderer_daemon,
        "--timeout-seconds", str(timeout_seconds),
    ])
    if renderer_rpk:
        cmd.extend(["--renderer-rpk", renderer_rpk])
    if allow_insecure_loopback:
        cmd.append("--allow-insecure-loopback")

    env = os.environ.copy()
    env.setdefault("RTD_USE_PACKAGED_DEPS", "true")
    print(f"[Capture] Running: {' '.join(cmd)}", flush=True)
    proc = subprocess.run(cmd, cwd=str(repo_root), env=env, check=False)
    if proc.returncode != 0:
        raise RuntimeError(f"arenabench render-batch failed with exit code {proc.returncode}")


def main() -> int:
    ap = argparse.ArgumentParser(description="Execute a capture manifest via arenabench render-batch and stitch 3x2 contact sheets.")
    ap.add_argument("--manifest", type=Path, required=True, help="Input capture_manifest.json.")
    ap.add_argument("--renderer-daemon", type=str, required=True, help="host:port[@64-hex-rpk]")
    ap.add_argument("--renderer-rpk", type=str, default=None)
    ap.add_argument("--allow-insecure-loopback", action="store_true")
    ap.add_argument("--arenabench-dll", type=Path, default=None)
    ap.add_argument("--stitch-groups", type=Path, default=None, help="Optional JSON mapping group_id -> {out_sheet, header, frame_paths, labels}.")
    args = ap.parse_args()

    repo_root = Path(__file__).resolve().parents[3]
    invoke_render_batch(
        args.manifest,
        args.renderer_daemon,
        repo_root,
        renderer_rpk=args.renderer_rpk,
        allow_insecure_loopback=args.allow_insecure_loopback,
        arenabench_dll=args.arenabench_dll,
    )

    if args.stitch_groups and args.stitch_groups.exists():
        groups = json.loads(args.stitch_groups.read_text(encoding="utf-8"))
        for gid, g in groups.items():
            sheet = stitch_contact_sheet_3x2(
                [Path(p) for p in g["frame_paths"]],
                g["labels"],
                Path(g["out_sheet"]),
                header_text=g.get("header", gid),
            )
            print(f"[Capture] Stitched {gid} -> {sheet}", flush=True)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
