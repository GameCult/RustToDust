#!/usr/bin/env python3
"""
sion_overrides.py — Declarative Bake-Time Nondestructive Override Loader & Validator

Supports bake-time overrides under assets/maps/sion/overrides/:
  - buildings/*.json : schema 1, actions {suppress, replace_glb, patch_roof, patch_palette}
  - props/*.json     : schema 1, actions {suppress, move, add} for curated JSON / RDPR props
  - foliage/*.json   : schema 1, actions {suppress, move, swap_arch, add} with scale,
                       y_offset_m, and terrain_snap for trees_sion.bin
  - ground/          : disabled in Cycle 6 Wave 1 (Urban TIN Cuts 2-4 landing in parallel)

All negative contracts are strictly enforced:
  1. Empty overrides/ dirs return [] so bakers produce byte-identical baseline outputs.
  2. Unknown target bid / unmatched target_xz / missing GLB / malformed schema -> loud exit.
  3. Duplicate bid, duplicate id, or colliding target_xz across files -> loud conflict error.
  4. Active overrides run AFTER base generators/curation and cannot be clobbered;
     check_overrides_freshness() fails loudly if baked .clod/.bin/.json is older than overrides.
"""

from __future__ import annotations

import hashlib
import json
import math
import pathlib
from dataclasses import dataclass
from typing import Any, Callable


class OverrideError(RuntimeError):
    """Base error for invalid or conflicting declarative overrides."""


class OverrideSchemaError(OverrideError):
    """Malformed JSON, unsupported schema version, or invalid field values."""


class OverrideTargetError(OverrideError):
    """Override references an unknown building ID or unmatched target XZ."""


class OverrideConflictError(OverrideError):
    """Duplicate ID, duplicate building ID, or colliding target XZ across override files."""


class StaleOverrideCacheError(OverrideError):
    """Baked binary/manifest is older than an active declarative override file."""


SPECIES_NAME_TO_ID: dict[str, int] = {
    "PinusSylvestris": 0,
    "QuercusPubescens": 1,
    "PopulusNigra": 2,
    "PlatanusAcerifolia": 3,
    "BetulaPendula": 4,
    "PiceaAbies": 5,
    "MalusOrchard": 6,
    "Sequoiadendron": 7,
    "Cedrus": 8,
    "PlatanusMonumental": 9,
}

BUILDING_ACTIONS = {"suppress", "replace_glb", "patch_roof", "patch_palette"}
BUILDING_ALLOWED_KEYS = {
    "bid", "action", "glb", "roof_y", "max_roof_span_y", "clamp_walls_to_roof", "roof_pal", "wall_pal", "notes", "ticket_id",
}

PROP_ACTIONS = {"suppress", "move", "add"}
PROP_ALLOWED_KEYS = {
    "id", "action", "layer", "target_xz", "radius_m", "new_xz",
    "kit", "asset", "group", "prop_kind", "x", "y", "z", "yawDeg", "yaw_deg",
    "yOffset", "y_offset_m", "scale", "alignToSlope", "cullDistM", "shadow", "notes", "ticket_id",
}

FOLIAGE_ACTIONS = {"suppress", "move", "swap_arch", "add"}
FOLIAGE_ALLOWED_KEYS = {
    "id", "action", "target_xz", "radius_m", "new_xz", "x", "z",
    "arch", "species", "variant", "scale", "y_offset_m", "terrain_snap",
    "height", "radius", "yaw", "notes", "ticket_id",
}


def overrides_root(repo_root: pathlib.Path) -> pathlib.Path:
    return repo_root / "assets" / "maps" / "sion" / "overrides"


def _is_finite_num(v: Any) -> bool:
    return isinstance(v, (int, float)) and not isinstance(v, bool) and math.isfinite(float(v))


def _parse_xz(val: Any, field: str, src: pathlib.Path) -> tuple[float, float]:
    if not isinstance(val, (list, tuple)) or len(val) != 2 or not (_is_finite_num(val[0]) and _is_finite_num(val[1])):
        raise OverrideSchemaError(f"{src}: '{field}' must be [x, z] finite numbers")
    return float(val[0]), float(val[1])


def _load_domain_entries(domain_dir: pathlib.Path) -> list[tuple[pathlib.Path, dict[str, Any]]]:
    if not domain_dir.is_dir():
        return []
    files = sorted(domain_dir.glob("*.json"))
    out: list[tuple[pathlib.Path, dict[str, Any]]] = []
    for fp in files:
        try:
            doc = json.loads(fp.read_text(encoding="utf-8"))
        except Exception as exc:
            raise OverrideSchemaError(f"{fp}: invalid JSON: {exc}") from exc
        if not isinstance(doc, dict):
            raise OverrideSchemaError(f"{fp}: top-level JSON value must be an object")
        if doc.get("schema") != 1:
            raise OverrideSchemaError(f"{fp}: 'schema' must be integer 1 (got {doc.get('schema')!r})")
        entries = doc.get("overrides")
        if not isinstance(entries, list):
            raise OverrideSchemaError(f"{fp}: 'overrides' must be a list")
        for idx, item in enumerate(entries):
            if not isinstance(item, dict):
                raise OverrideSchemaError(f"{fp}: overrides[{idx}] must be an object")
            out.append((fp, dict(item)))
    return out


def check_ground_overrides_disabled(repo_root: pathlib.Path) -> None:
    gdir = overrides_root(repo_root) / "ground"
    if not gdir.is_dir():
        return
    json_files = sorted(gdir.glob("*.json"))
    if json_files:
        raise OverrideSchemaError(
            f"Ground overrides are disabled in Cycle 6 Wave 1 pending Urban TIN Cuts 2-4: "
            f"remove {[p.name for p in json_files]} from {gdir}"
        )


def load_building_overrides(repo_root: pathlib.Path) -> list[dict[str, Any]]:
    check_ground_overrides_disabled(repo_root)
    raw_entries = _load_domain_entries(overrides_root(repo_root) / "buildings")
    seen_bids: dict[int, pathlib.Path] = {}
    validated: list[dict[str, Any]] = []

    for fp, item in raw_entries:
        unknown_keys = set(item.keys()) - BUILDING_ALLOWED_KEYS
        if unknown_keys:
            raise OverrideSchemaError(f"{fp}: unsupported building override key(s): {sorted(unknown_keys)}")

        bid = item.get("bid")
        if not isinstance(bid, int) or isinstance(bid, bool) or bid < 0:
            raise OverrideSchemaError(f"{fp}: 'bid' must be a non-negative integer (got {bid!r})")
        action = item.get("action")
        if action not in BUILDING_ACTIONS:
            raise OverrideSchemaError(f"{fp} bid={bid}: invalid action {action!r} (expected one of {sorted(BUILDING_ACTIONS)})")

        if bid in seen_bids:
            raise OverrideConflictError(
                f"Duplicate building override for bid={bid}: {seen_bids[bid].name} and {fp.name} "
                f"(conflicts must fail loudly; no last-writer-wins)"
            )
        seen_bids[bid] = fp

        if action == "replace_glb":
            glb = item.get("glb")
            if not isinstance(glb, str) or not glb.strip():
                raise OverrideSchemaError(f"{fp} bid={bid}: 'replace_glb' requires non-empty 'glb' path")
            glb_path = (repo_root / glb) if not pathlib.Path(glb).is_absolute() else pathlib.Path(glb)
            if not glb_path.exists():
                raise OverrideTargetError(f"{fp} bid={bid}: replacement GLB not found: {glb_path}")
        elif action == "patch_roof":
            has_field = any(k in item for k in ("roof_y", "max_roof_span_y", "clamp_walls_to_roof", "roof_pal"))
            if not has_field:
                raise OverrideSchemaError(f"{fp} bid={bid}: 'patch_roof' requires at least one of roof_y, max_roof_span_y, clamp_walls_to_roof, roof_pal")
            if "roof_y" in item and not _is_finite_num(item["roof_y"]):
                raise OverrideSchemaError(f"{fp} bid={bid}: 'roof_y' must be finite number")
            if "max_roof_span_y" in item and (not _is_finite_num(item["max_roof_span_y"]) or float(item["max_roof_span_y"]) < 0.0):
                raise OverrideSchemaError(f"{fp} bid={bid}: 'max_roof_span_y' must be >= 0")
            if "clamp_walls_to_roof" in item and not isinstance(item["clamp_walls_to_roof"], bool):
                raise OverrideSchemaError(f"{fp} bid={bid}: 'clamp_walls_to_roof' must be boolean")
            if "roof_pal" in item and (not isinstance(item["roof_pal"], int) or isinstance(item["roof_pal"], bool)):
                raise OverrideSchemaError(f"{fp} bid={bid}: 'roof_pal' must be int")
        elif action == "patch_palette":
            if "wall_pal" not in item and "roof_pal" not in item:
                raise OverrideSchemaError(f"{fp} bid={bid}: 'patch_palette' requires wall_pal and/or roof_pal")
            for k in ("wall_pal", "roof_pal"):
                if k in item and (not isinstance(item[k], int) or isinstance(item[k], bool)):
                    raise OverrideSchemaError(f"{fp} bid={bid}: '{k}' must be int")

        item["_source"] = str(fp)
        validated.append(item)

    return validated


def clamp_walls_to_roof(b: Any, max_wall_y: float) -> None:
    """Clamp wall/slab/core zone geometry AND constructive_segments y_top <= max_wall_y
    so CityKit facade bays never protrude above clamped roof seats.
    """
    import numpy as _np

    for z in b.zones:
        # ZONE_WALL_BAY=1, ZONE_FLOOR_SLAB=2, ZONE_INTERIOR_CORE=3
        if int(z.zone_kind) not in (1, 2, 3):
            continue
        if len(z.render_tris) > 0 and float(z.render_tris[:, :, 1].max()) > max_wall_y:
            z.render_tris[:, :, 1] = _np.minimum(z.render_tris[:, :, 1], max_wall_y)
            z.bounds_min[1] = float(z.render_tris[:, :, 1].min())
            z.bounds_max[1] = float(z.render_tris[:, :, 1].max())
        if len(z.col_tris) > 0 and float(z.col_tris[:, :, 1].max()) > max_wall_y:
            z.col_tris[:, :, 1] = _np.minimum(z.col_tris[:, :, 1], max_wall_y)
            if len(z.render_tris) == 0:
                z.bounds_min[1] = float(z.col_tris[:, :, 1].min())
                z.bounds_max[1] = float(z.col_tris[:, :, 1].max())

    if hasattr(b, "constructive_segments") and b.constructive_segments:
        clamped_segs = []
        for seg in b.constructive_segments:
            yb = float(seg.y_bot)
            yt = float(seg.y_top)
            if yt > max_wall_y:
                if max_wall_y - yb < 0.35:
                    continue
                seg.y_top = float(max_wall_y)
            clamped_segs.append(seg)
        b.constructive_segments = clamped_segs


def apply_building_overrides(
    buildings: list[Any],
    overrides: list[dict[str, Any]],
) -> set[int]:
    """
    Apply declarative building overrides in-place to CgaBuildingResult objects BEFORE
    tile/binary export. Returns set of overridden bid ints so downstream landmark sync
    or base passes cannot clobber them.
    """
    if not overrides:
        return set()

    by_bid = {int(b.building_id): b for b in buildings}
    overridden: set[int] = set()

    for ov in overrides:
        bid = int(ov["bid"])
        src = ov.get("_source", "<override>")
        b = by_bid.get(bid)
        if b is None:
            raise OverrideTargetError(f"{src}: unknown/nonexistent building bid={bid} (valid 0..{len(buildings)-1})")

        action = ov["action"]
        if action in ("suppress", "replace_glb"):
            ctr = 0.5 * (b.bounds_min + b.bounds_max)
            b.zones = []
            b.constructive_segments = []
            b.constructive_slabs = []
            b.ground_anchored_mask = 0
            b.bounds_min = ctr.copy()
            b.bounds_max = ctr.copy()
            b.roof_y = float(ctr[1])
            overridden.add(bid)
        elif action == "patch_roof":
            if "roof_pal" in ov:
                rpal = int(ov["roof_pal"])
                b.roof_pal = rpal
                for z in b.zones:
                    if int(z.zone_kind) == 4 and len(z.render_mats) > 0:
                        z.render_mats[:] = rpal
            target_ry = float(ov["roof_y"]) if "roof_y" in ov else None
            max_span = float(ov["max_roof_span_y"]) if "max_roof_span_y" in ov else None
            do_clamp_walls = bool(ov.get("clamp_walls_to_roof", False))

            # Collect supporting non-roof top elevation before mutating roof geometry so
            # patch_roof can never detach a roof slab from its wall ring.
            non_roof_tops = [
                float(z.bounds_max[1])
                for z in b.zones
                if int(z.zone_kind) in (0, 1, 2, 3) and len(z.render_tris) > 0
            ]
            max_support_y = max(non_roof_tops) if non_roof_tops else None

            roof_zs = [z for z in b.zones if int(z.zone_kind) == 4 and len(z.render_tris) > 0]
            if target_ry is not None and roof_zs:
                g_rmin = min(float(z.render_tris[:, :, 1].min()) for z in roof_zs)
                if target_ry < g_rmin + 0.05 and not do_clamp_walls:
                    raise OverrideSchemaError(
                        f"{src} bid={bid}: patch_roof roof_y={target_ry:.2f} is below roof seat "
                        f"{g_rmin:.2f} without clamp_walls_to_roof=true (would detach roof from wall ring)"
                    )

            if max_span is not None and roof_zs:
                g_rmin = min(float(z.render_tris[:, :, 1].min()) for z in roof_zs)
                g_rmax = max(float(z.render_tris[:, :, 1].max()) for z in roof_zs)
                if (g_rmax - g_rmin) > max_span and (g_rmax - g_rmin) > 1e-4:
                    scale_y = max_span / (g_rmax - g_rmin)
                    for z in b.zones:
                        if len(z.render_tris) > 0:
                            ry = z.render_tris[:, :, 1]
                            mask = ry > g_rmin
                            if mask.any():
                                ry[mask] = g_rmin + (ry[mask] - g_rmin) * scale_y
                            z.bounds_min[1] = float(z.render_tris[:, :, 1].min())
                            z.bounds_max[1] = float(z.render_tris[:, :, 1].max())
                        if len(z.col_tris) > 0 and z.col_tris is not z.render_tris:
                            cy = z.col_tris[:, :, 1]
                            cmask = cy > g_rmin
                            if cmask.any():
                                cy[cmask] = g_rmin + (cy[cmask] - g_rmin) * scale_y
                    for cs in getattr(b, "constructive_segments", []):
                        if cs.y_bot > g_rmin:
                            cs.y_bot = g_rmin + (cs.y_bot - g_rmin) * scale_y
                        if cs.y_top > g_rmin:
                            cs.y_top = g_rmin + (cs.y_top - g_rmin) * scale_y

            min_clamped_roof_seat: float | None = None
            for z in roof_zs:
                ys = z.render_tris[:, :, 1]
                cur_min = float(ys.min())
                cur_max = float(ys.max())
                cur_span = cur_max - cur_min

                if target_ry is not None and target_ry < cur_min + 0.05:
                    if not do_clamp_walls:
                        raise OverrideSchemaError(
                            f"{src} bid={bid}: patch_roof roof_y={target_ry:.2f} is below roof seat "
                            f"{cur_min:.2f} without clamp_walls_to_roof=true (would detach roof from wall ring)"
                        )
                    new_span = min(cur_span, max_span) if max_span is not None else cur_span
                    new_span = max(0.12, new_span)
                    new_min = target_ry - new_span
                    if new_min <= float(b.ground_y) + 0.35:
                        raise OverrideSchemaError(
                            f"{src} bid={bid}: patch_roof roof_y={target_ry:.2f} collapses roof below ground_y={b.ground_y:.2f}"
                        )
                    if cur_span > 1e-4:
                        scale_y = new_span / cur_span
                        z.render_tris[:, :, 1] = new_min + (z.render_tris[:, :, 1] - cur_min) * scale_y
                        if len(z.col_tris) > 0 and z.col_tris is not z.render_tris:
                            z.col_tris[:, :, 1] = new_min + (z.col_tris[:, :, 1] - cur_min) * scale_y
                    else:
                        dy = target_ry - cur_max
                        z.render_tris[:, :, 1] += dy
                        if len(z.col_tris) > 0 and z.col_tris is not z.render_tris:
                            z.col_tris[:, :, 1] += dy
                    cur_min = float(z.render_tris[:, :, 1].min())
                    min_clamped_roof_seat = cur_min if min_clamped_roof_seat is None else min(min_clamped_roof_seat, cur_min)
                elif target_ry is not None:
                    new_max = float(z.render_tris[:, :, 1].max())
                    if abs(new_max - cur_min) > 1e-4:
                        s_y = max(0.05, (target_ry - cur_min) / (new_max - cur_min))
                        z.render_tris[:, :, 1] = cur_min + (z.render_tris[:, :, 1] - cur_min) * s_y
                        if len(z.col_tris) > 0 and z.col_tris is not z.render_tris:
                            z.col_tris[:, :, 1] = cur_min + (z.col_tris[:, :, 1] - cur_min) * s_y
                    elif target_ry > cur_max + 0.28:
                        raise OverrideSchemaError(
                            f"{src} bid={bid}: patch_roof roof_y={target_ry:.2f} would detach flat roof slab "
                            f"at {cur_min:.2f} from wall ring"
                        )
                z.bounds_min[1] = float(z.render_tris[:, :, 1].min())
                z.bounds_max[1] = float(z.render_tris[:, :, 1].max())
                if max_support_y is not None and not do_clamp_walls and z.bounds_min[1] > max_support_y + 0.28:
                    raise OverrideSchemaError(
                        f"{src} bid={bid}: patch_roof left roof zone {z.zone_index} detached at "
                        f"min_y={z.bounds_min[1]:.2f} > wall_top={max_support_y:.2f} + 0.28m"
                    )

            if do_clamp_walls and roof_zs:
                if min_clamped_roof_seat is not None:
                    clamp_walls_to_roof(b, min_clamped_roof_seat)
                r_top = max(float(z.bounds_max[1]) for z in roof_zs)
                kept_zones = []
                old_to_new: dict[int, int] = {}
                for z in b.zones:
                    if int(z.zone_kind) != 4 and len(z.render_tris) > 0:
                        zmin_y = float(z.render_tris[:, :, 1].min())
                        if zmin_y >= r_top - 0.15:
                            continue
                        ry = z.render_tris[:, :, 1]
                        if float(ry.max()) > r_top:
                            ry[ry > r_top] = r_top
                            z.bounds_max[1] = float(ry.max())
                        if len(z.col_tris) > 0 and z.col_tris is not z.render_tris:
                            cy = z.col_tris[:, :, 1]
                            if float(cy.max()) > r_top:
                                cy[cy > r_top] = r_top
                    old_to_new[int(z.zone_index)] = len(kept_zones)
                    kept_zones.append(z)
                if len(kept_zones) != len(b.zones):
                    for z in kept_zones:
                        new_mask = 0
                        old_m = int(z.support_mask)
                        for o_i, n_i in old_to_new.items():
                            if (old_m >> o_i) & 1:
                                new_mask |= (1 << n_i)
                        z.support_mask = new_mask
                        z.zone_index = old_to_new[int(z.zone_index)]
                    new_gmask = 0
                    old_gm = int(b.ground_anchored_mask)
                    for o_i, n_i in old_to_new.items():
                        if (old_gm >> o_i) & 1:
                            new_gmask |= (1 << n_i)
                    b.ground_anchored_mask = new_gmask
                    if hasattr(b, "constructive_segments") and b.constructive_segments:
                        b.constructive_segments = [
                            cs for cs in b.constructive_segments if int(cs.zone_index) in old_to_new
                        ]
                        for cs in b.constructive_segments:
                            cs.zone_index = old_to_new[int(cs.zone_index)]
                    if hasattr(b, "constructive_slabs") and b.constructive_slabs:
                        b.constructive_slabs = [
                            csl for csl in b.constructive_slabs if int(csl.zone_index) in old_to_new
                        ]
                        for csl in b.constructive_slabs:
                            csl.zone_index = old_to_new[int(csl.zone_index)]
                b.zones = kept_zones

            if b.zones:
                b.bounds_max[1] = max(float(z.bounds_max[1]) for z in b.zones)
                roof_zs = [z for z in b.zones if int(z.zone_kind) == 4]
                if roof_zs:
                    b.roof_y = max(float(z.bounds_max[1]) for z in roof_zs)
            overridden.add(bid)
        elif action == "patch_palette":
            if "wall_pal" in ov:
                wpal = int(ov["wall_pal"])
                b.wall_pal = wpal
                for z in b.zones:
                    if int(z.zone_kind) == 2 and len(z.render_mats) > 0:
                        z.render_mats[:] = wpal
            if "roof_pal" in ov:
                rpal = int(ov["roof_pal"])
                b.roof_pal = rpal
                for z in b.zones:
                    if int(z.zone_kind) == 4 and len(z.render_mats) > 0:
                        z.render_mats[:] = rpal
            overridden.add(bid)

    return overridden


def load_prop_overrides(repo_root: pathlib.Path, layer: str | None = None) -> list[dict[str, Any]]:
    check_ground_overrides_disabled(repo_root)
    raw_entries = _load_domain_entries(overrides_root(repo_root) / "props")
    seen_ids: dict[str, pathlib.Path] = {}
    target_claims: list[tuple[float, float, float, str, pathlib.Path]] = []
    validated: list[dict[str, Any]] = []

    for fp, item in raw_entries:
        unknown_keys = set(item.keys()) - PROP_ALLOWED_KEYS
        if unknown_keys:
            raise OverrideSchemaError(f"{fp}: unsupported prop override key(s): {sorted(unknown_keys)}")

        oid = item.get("id")
        if not isinstance(oid, str) or not oid.strip():
            raise OverrideSchemaError(f"{fp}: prop override requires non-empty string 'id'")
        if oid in seen_ids:
            raise OverrideConflictError(f"Duplicate prop override id='{oid}' in {seen_ids[oid].name} and {fp.name}")
        seen_ids[oid] = fp

        action = item.get("action")
        if action not in PROP_ACTIONS:
            raise OverrideSchemaError(f"{fp} id={oid}: invalid prop action {action!r}")

        ov_layer = item.get("layer", "curated")
        if ov_layer not in ("curated", "rdpr"):
            raise OverrideSchemaError(f"{fp} id={oid}: 'layer' must be 'curated' or 'rdpr' (got {ov_layer!r})")

        if action in ("suppress", "move"):
            tx, tz = _parse_xz(item.get("target_xz"), "target_xz", fp)
            rad = float(item.get("radius_m", 2.5))
            if not _is_finite_num(rad) or rad <= 0.0:
                raise OverrideSchemaError(f"{fp} id={oid}: 'radius_m' must be > 0")
            for px, pz, prev_layer, prev_oid, prev_fp in target_claims:
                if prev_layer == ov_layer and math.hypot(tx - px, tz - pz) < 0.75:
                    raise OverrideConflictError(
                        f"Colliding prop override target_xz ({tx}, {tz}) between id='{prev_oid}' ({prev_fp.name}) and id='{oid}' ({fp.name})"
                    )
            target_claims.append((tx, tz, ov_layer, oid, fp))
            if action == "move":
                _parse_xz(item.get("new_xz"), "new_xz", fp)
        elif action == "add":
            if not (_is_finite_num(item.get("x")) and _is_finite_num(item.get("z"))):
                raise OverrideSchemaError(f"{fp} id={oid}: 'add' requires finite 'x' and 'z'")
            if ov_layer == "curated":
                for k in ("kit", "asset", "group"):
                    if not isinstance(item.get(k), str) or not str(item.get(k)).strip():
                        raise OverrideSchemaError(f"{fp} id={oid}: curated 'add' requires non-empty '{k}'")
            else:
                pk = item.get("prop_kind")
                if not isinstance(pk, int) or isinstance(pk, bool) or not (0 <= pk <= 5):
                    raise OverrideSchemaError(f"{fp} id={oid}: rdpr 'add' requires integer 'prop_kind' in 0..5")

        if layer is None or ov_layer == layer:
            item["_source"] = str(fp)
            validated.append(item)

    return validated


def apply_curated_prop_overrides(
    placements: list[dict[str, Any]],
    overrides: list[dict[str, Any]],
) -> list[dict[str, Any]]:
    if not overrides:
        return placements

    result = [dict(p) for p in placements]
    claimed_indices: dict[int, str] = {}

    for ov in overrides:
        oid = ov["id"]
        src = ov.get("_source", "<override>")
        action = ov["action"]
        if action in ("suppress", "move"):
            tx, tz = float(ov["target_xz"][0]), float(ov["target_xz"][1])
            rad = float(ov.get("radius_m", 2.5))
            req_asset = ov.get("asset")
            req_kit = ov.get("kit")
            cands = []
            for idx, p in enumerate(result):
                if p.get("_deleted"):
                    continue
                if req_kit and p.get("kit") != req_kit:
                    continue
                if req_asset and p.get("asset") != req_asset:
                    continue
                d = math.hypot(float(p["x"]) - tx, float(p["z"]) - tz)
                if d <= rad:
                    cands.append((d, idx))
            if not cands:
                raise OverrideTargetError(f"{src} id='{oid}': target_xz=[{tx}, {tz}] (r={rad}m) matched 0 curated props")
            cands.sort(key=lambda t: t[0])
            match_idx = cands[0][1]
            if match_idx in claimed_indices:
                raise OverrideConflictError(
                    f"Duplicate prop override target at curated[{match_idx}] between '{claimed_indices[match_idx]}' and '{oid}'"
                )
            claimed_indices[match_idx] = oid
            if action == "suppress":
                result[match_idx]["_deleted"] = True
            else:
                nx, nz = float(ov["new_xz"][0]), float(ov["new_xz"][1])
                result[match_idx]["x"] = round(nx, 3)
                result[match_idx]["z"] = round(nz, 3)
                if "y" in ov and _is_finite_num(ov["y"]):
                    result[match_idx]["y"] = round(float(ov["y"]), 3)
                if "yawDeg" in ov or "yaw_deg" in ov:
                    result[match_idx]["yawDeg"] = round(float(ov.get("yawDeg", ov.get("yaw_deg"))), 2)
                if "yOffset" in ov or "y_offset_m" in ov:
                    result[match_idx]["yOffset"] = round(float(ov.get("yOffset", ov.get("y_offset_m"))), 3)
                if "scale" in ov:
                    result[match_idx]["scale"] = round(float(ov["scale"]), 3)
        elif action == "add":
            result.append({
                "kit": ov["kit"],
                "asset": ov["asset"],
                "group": ov["group"],
                "x": round(float(ov["x"]), 3),
                "z": round(float(ov["z"]), 3),
                "yOffset": round(float(ov.get("yOffset", ov.get("y_offset_m", -0.02))), 3),
                "yawDeg": round(float(ov.get("yawDeg", ov.get("yaw_deg", 0.0))), 2),
                "scale": round(float(ov.get("scale", 1.0)), 3),
                "alignToSlope": bool(ov.get("alignToSlope", False)),
                "cullDistM": float(ov.get("cullDistM", 260.0)),
                "shadow": bool(ov.get("shadow", True)),
            })

    return [p for p in result if not p.get("_deleted")]


def apply_prop_pack_overrides(
    repo_root: pathlib.Path,
    overrides: list[dict[str, Any]],
) -> dict[str, int]:
    """
    Apply declarative overrides whose 'kit' targets assets/kits/sion/props/<pack>/placements.json.
    Idempotent via 'overrides_sha256' stamp so repeated runs of place_curated_props.py do not
    fail on already-suppressed entries, while still failing loudly on unknown targets or conflicts.
    """
    if not overrides:
        return {}

    by_kit: dict[str, list[dict[str, Any]]] = {}
    for ov in overrides:
        kit = str(ov.get("kit", "")).replace("\\", "/").strip("/")
        if not kit.startswith("props/"):
            continue
        by_kit.setdefault(kit, []).append(ov)

    applied_counts: dict[str, int] = {}
    kits_dir = repo_root / "assets" / "kits" / "sion"
    for kit, kit_ovs in sorted(by_kit.items()):
        manifest_path = kits_dir / kit / "placements.json"
        if not manifest_path.exists():
            raise OverrideTargetError(f"Prop pack manifest not found for kit='{kit}': {manifest_path}")
        doc = json.loads(manifest_path.read_text(encoding="utf-8"))
        placements = doc.get("placements")
        if not isinstance(placements, list):
            raise OverrideSchemaError(f"{manifest_path}: missing 'placements' list")

        # Deterministic hash of active overrides targeting this kit (excluding volatile _source)
        clean_ovs = [{k: v for k, v in o.items() if not k.startswith("_")} for o in kit_ovs]
        ov_sha = hashlib.sha256(json.dumps(clean_ovs, sort_keys=True).encode("utf-8")).hexdigest()[:16]
        if doc.get("overrides_sha256") == ov_sha:
            applied_counts[kit] = len(kit_ovs)
            continue

        updated = apply_curated_prop_overrides(placements, kit_ovs)
        doc["placements"] = updated
        if "count" in doc:
            doc["count"] = len(updated)
        doc["overrides_sha256"] = ov_sha
        manifest_path.write_text(json.dumps(doc, indent=2) + "\n", encoding="utf-8")
        applied_counts[kit] = len(kit_ovs)

    return applied_counts


def apply_rdpr_prop_overrides(
    props: list[tuple[int, int, int, int, float, float, float, float, float]],
    overrides: list[dict[str, Any]],
    sample_y_fn: Callable[[float, float], float],
    tile_grid: int = 16,
    half_extent_m: float = 1536.0,
    tile_size_m: float = 192.0,
) -> list[tuple[int, int, int, int, float, float, float, float, float]]:
    if not overrides:
        return props

    items: list[list[Any]] = [[*row, False] for row in props]
    claimed_indices: dict[int, str] = {}

    for ov in overrides:
        oid = ov["id"]
        src = ov.get("_source", "<override>")
        action = ov["action"]
        if action in ("suppress", "move"):
            tx, tz = float(ov["target_xz"][0]), float(ov["target_xz"][1])
            rad = float(ov.get("radius_m", 2.5))
            req_pk = ov.get("prop_kind")
            cands = []
            for idx, row in enumerate(items):
                if row[9]:
                    continue
                if req_pk is not None and int(row[0]) != int(req_pk):
                    continue
                d = math.hypot(float(row[4]) - tx, float(row[6]) - tz)
                if d <= rad:
                    cands.append((d, idx))
            if not cands:
                raise OverrideTargetError(f"{src} id='{oid}': target_xz=[{tx}, {tz}] (r={rad}m) matched 0 RDPR props")
            cands.sort(key=lambda t: t[0])
            match_idx = cands[0][1]
            if match_idx in claimed_indices:
                raise OverrideConflictError(
                    f"Duplicate prop override target at rdpr[{match_idx}] between '{claimed_indices[match_idx]}' and '{oid}'"
                )
            claimed_indices[match_idx] = oid
            if action == "suppress":
                items[match_idx][9] = True
            else:
                nx, nz = float(ov["new_xz"][0]), float(ov["new_xz"][1])
                ntx = max(0, min(tile_grid - 1, int(math.floor((nx + half_extent_m) / tile_size_m))))
                ntz = max(0, min(tile_grid - 1, int(math.floor((nz + half_extent_m) / tile_size_m))))
                ny = float(sample_y_fn(nx, nz)) + float(ov.get("y_offset_m", ov.get("yOffset", 0.0)))
                items[match_idx][1] = ntx
                items[match_idx][2] = ntz
                items[match_idx][4] = nx
                items[match_idx][5] = ny
                items[match_idx][6] = nz
                if "yawDeg" in ov or "yaw_deg" in ov:
                    items[match_idx][7] = math.radians(float(ov.get("yawDeg", ov.get("yaw_deg"))))
                if "scale" in ov:
                    items[match_idx][8] = float(ov["scale"])
        elif action == "add":
            nx, nz = float(ov["x"]), float(ov["z"])
            ntx = max(0, min(tile_grid - 1, int(math.floor((nx + half_extent_m) / tile_size_m))))
            ntz = max(0, min(tile_grid - 1, int(math.floor((nz + half_extent_m) / tile_size_m))))
            ny = float(sample_y_fn(nx, nz)) + float(ov.get("y_offset_m", ov.get("yOffset", 0.0)))
            yaw_rad = math.radians(float(ov.get("yawDeg", ov.get("yaw_deg", 0.0))))
            items.append([
                int(ov["prop_kind"]), ntx, ntz, 0,
                nx, ny, nz, yaw_rad, float(ov.get("scale", 1.0)), False,
            ])

    return [tuple(row[:9]) for row in items if not row[9]]


def _resolve_species_id(val: Any, src: pathlib.Path, oid: str) -> int:
    if isinstance(val, int) and not isinstance(val, bool) and 0 <= val <= 9:
        return val
    if isinstance(val, str) and val in SPECIES_NAME_TO_ID:
        return SPECIES_NAME_TO_ID[val]
    raise OverrideSchemaError(f"{src} id={oid}: invalid species/arch {val!r} (expected 0..9 or {sorted(SPECIES_NAME_TO_ID)})")


def load_foliage_overrides(repo_root: pathlib.Path) -> list[dict[str, Any]]:
    check_ground_overrides_disabled(repo_root)
    raw_entries = _load_domain_entries(overrides_root(repo_root) / "foliage")
    seen_ids: dict[str, pathlib.Path] = {}
    target_claims: list[tuple[float, float, str, pathlib.Path]] = []
    validated: list[dict[str, Any]] = []

    for fp, item in raw_entries:
        unknown_keys = set(item.keys()) - FOLIAGE_ALLOWED_KEYS
        if unknown_keys:
            raise OverrideSchemaError(f"{fp}: unsupported foliage override key(s): {sorted(unknown_keys)}")

        oid = item.get("id")
        if not isinstance(oid, str) or not oid.strip():
            raise OverrideSchemaError(f"{fp}: foliage override requires non-empty string 'id'")
        if oid in seen_ids:
            raise OverrideConflictError(f"Duplicate foliage override id='{oid}' in {seen_ids[oid].name} and {fp.name}")
        seen_ids[oid] = fp

        action = item.get("action")
        if action not in FOLIAGE_ACTIONS:
            raise OverrideSchemaError(f"{fp} id={oid}: invalid foliage action {action!r}")

        if "scale" in item and (not _is_finite_num(item["scale"]) or float(item["scale"]) <= 0.0):
            raise OverrideSchemaError(f"{fp} id={oid}: 'scale' must be finite > 0")
        if "y_offset_m" in item and not _is_finite_num(item["y_offset_m"]):
            raise OverrideSchemaError(f"{fp} id={oid}: 'y_offset_m' must be finite float")
        if "terrain_snap" in item and not isinstance(item["terrain_snap"], bool):
            raise OverrideSchemaError(f"{fp} id={oid}: 'terrain_snap' must be boolean")
        if "variant" in item and (not isinstance(item["variant"], int) or isinstance(item["variant"], bool) or not (0 <= item["variant"] <= 2)):
            raise OverrideSchemaError(f"{fp} id={oid}: 'variant' must be int in 0..2")
        if "arch" in item or "species" in item:
            sp_val = item.get("arch", item.get("species"))
            item["_resolved_species"] = _resolve_species_id(sp_val, fp, oid)

        if action in ("suppress", "move", "swap_arch"):
            tx, tz = _parse_xz(item.get("target_xz"), "target_xz", fp)
            rad = float(item.get("radius_m", 2.5))
            if not _is_finite_num(rad) or rad <= 0.0:
                raise OverrideSchemaError(f"{fp} id={oid}: 'radius_m' must be > 0")
            for px, pz, prev_oid, prev_fp in target_claims:
                if math.hypot(tx - px, tz - pz) < 0.75:
                    raise OverrideConflictError(
                        f"Colliding foliage override target_xz ({tx}, {tz}) between id='{prev_oid}' ({prev_fp.name}) and id='{oid}' ({fp.name})"
                    )
            target_claims.append((tx, tz, oid, fp))
            if action == "move":
                _parse_xz(item.get("new_xz"), "new_xz", fp)
            if action == "swap_arch" and "_resolved_species" not in item:
                raise OverrideSchemaError(f"{fp} id={oid}: 'swap_arch' requires 'arch' or 'species'")
        elif action == "add":
            if not (_is_finite_num(item.get("x")) and _is_finite_num(item.get("z"))):
                raise OverrideSchemaError(f"{fp} id={oid}: 'add' requires finite 'x' and 'z'")
            if "_resolved_species" not in item:
                raise OverrideSchemaError(f"{fp} id={oid}: 'add' requires 'arch' or 'species'")

        item["_source"] = str(fp)
        validated.append(item)

    return validated


def apply_foliage_overrides(
    trees: list[dict[str, Any]],
    overrides: list[dict[str, Any]],
    sample_hm_fn: Callable[[float, float], float],
    tile_grid: int = 16,
    half_extent_m: float = 1536.0,
    tile_size_m: float = 192.0,
) -> list[dict[str, Any]]:
    """
    Apply declarative foliage overrides AFTER base placement and AFTER lookdev curation
    so base generators/curators can never clobber an active override.
    Supports scale, y_offset_m, and terrain_snap (default True).
    """
    if not overrides:
        return trees

    result = [dict(t) for t in trees]
    claimed_indices: dict[int, str] = {}

    def _apply_geometry_fields(t: dict[str, Any], ov: dict[str, Any], x: float, z: float) -> None:
        t["x"] = x
        t["z"] = z
        t["tx"] = max(0, min(tile_grid - 1, int(math.floor((x + half_extent_m) / tile_size_m))))
        t["tz"] = max(0, min(tile_grid - 1, int(math.floor((z + half_extent_m) / tile_size_m))))
        terrain_snap = bool(ov.get("terrain_snap", True))
        base_y = float(sample_hm_fn(x, z)) if terrain_snap else float(t["y"])
        t["y"] = base_y + float(ov.get("y_offset_m", 0.0))
        if "_resolved_species" in ov:
            t["species"] = int(ov["_resolved_species"])
        if "variant" in ov:
            t["variant"] = int(ov["variant"])
        if "height" in ov:
            t["height"] = float(ov["height"])
        if "radius" in ov:
            t["radius"] = float(ov["radius"])
        if "scale" in ov:
            sc = float(ov["scale"])
            t["height"] = float(t["height"]) * sc
            t["radius"] = float(t["radius"]) * sc
        if "yaw" in ov:
            t["yaw"] = float(ov["yaw"])

    for ov in overrides:
        oid = ov["id"]
        src = ov.get("_source", "<override>")
        action = ov["action"]
        if action in ("suppress", "move", "swap_arch"):
            tx, tz = float(ov["target_xz"][0]), float(ov["target_xz"][1])
            rad = float(ov.get("radius_m", 2.5))
            cands = []
            for idx, t in enumerate(result):
                if t.get("_deleted"):
                    continue
                d = math.hypot(float(t["x"]) - tx, float(t["z"]) - tz)
                if d <= rad:
                    cands.append((d, idx))
            if not cands:
                raise OverrideTargetError(f"{src} id='{oid}': target_xz=[{tx}, {tz}] (r={rad}m) matched 0 trees")
            cands.sort(key=lambda pair: pair[0])
            match_idx = cands[0][1]
            if match_idx in claimed_indices:
                raise OverrideConflictError(
                    f"Duplicate foliage override target at tree[{match_idx}] between '{claimed_indices[match_idx]}' and '{oid}'"
                )
            claimed_indices[match_idx] = oid
            if action == "suppress":
                result[match_idx]["_deleted"] = True
            elif action == "move":
                nx, nz = float(ov["new_xz"][0]), float(ov["new_xz"][1])
                _apply_geometry_fields(result[match_idx], ov, nx, nz)
            else:  # swap_arch
                _apply_geometry_fields(result[match_idx], ov, float(result[match_idx]["x"]), float(result[match_idx]["z"]))
        elif action == "add":
            nx, nz = float(ov["x"]), float(ov["z"])
            sc = float(ov.get("scale", 1.0))
            base_y = float(sample_hm_fn(nx, nz)) if bool(ov.get("terrain_snap", True)) else 0.0
            result.append({
                "tx": max(0, min(tile_grid - 1, int(math.floor((nx + half_extent_m) / tile_size_m)))),
                "tz": max(0, min(tile_grid - 1, int(math.floor((nz + half_extent_m) / tile_size_m)))),
                "x": nx,
                "y": base_y + float(ov.get("y_offset_m", 0.0)),
                "z": nz,
                "yaw": float(ov.get("yaw", 0.0)),
                "height": float(ov.get("height", 12.0)) * sc,
                "radius": float(ov.get("radius", 0.28)) * sc,
                "species": int(ov["_resolved_species"]),
                "variant": int(ov.get("variant", 0)),
            })

    return [t for t in result if not t.get("_deleted")]


def check_overrides_freshness(repo_root: pathlib.Path) -> None:
    """
    Fail loudly if any baked binary/manifest (.clod, .bin, .rdpr, curated JSON) is older
    than active declarative override JSON files (prevents stale cache shadowing).
    """
    check_ground_overrides_disabled(repo_root)
    sion_dir = repo_root / "assets" / "maps" / "sion"
    ov_root = overrides_root(repo_root)
    if not ov_root.is_dir():
        return

    checks: list[tuple[str, list[pathlib.Path]]] = [
        ("buildings", [sion_dir / "buildings_cga.bin", sion_dir / "city_rcga.clod"]),
        ("foliage", [sion_dir / "trees_sion.bin"]),
        ("props", [repo_root / "assets" / "kits" / "sion" / "sion_curated_placements.json", sion_dir / "props_sion.rdpr"]),
    ]

    # Also check freshness of any props/<pack>/placements.json targeted by active prop overrides
    prop_dir = ov_root / "props"
    if prop_dir.is_dir() and any(prop_dir.glob("*.json")):
        for ov in load_prop_overrides(repo_root, layer="curated"):
            kit = str(ov.get("kit", "")).replace("\\", "/").strip("/")
            if kit.startswith("props/"):
                pack_json = repo_root / "assets" / "kits" / "sion" / kit / "placements.json"
                if pack_json not in checks[2][1]:
                    checks[2][1].append(pack_json)

    for sub, targets in checks:
        sdir = ov_root / sub
        if not sdir.is_dir():
            continue
        ov_files = sorted(sdir.glob("*.json"))
        if not ov_files:
            continue
        max_ov_mtime = max(p.stat().st_mtime for p in ov_files)
        for tgt in targets:
            if not tgt.exists():
                continue
            tgt_mtime = tgt.stat().st_mtime
            if tgt_mtime < max_ov_mtime:
                raise StaleOverrideCacheError(
                    f"STALE CACHE GUARD FAIL: {tgt} (mtime={tgt_mtime:.3f}) is older than overrides/{sub} "
                    f"(max_mtime={max_ov_mtime:.3f}). Re-bake before using stale .clod/.bin."
                )
