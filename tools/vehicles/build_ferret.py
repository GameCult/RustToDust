"""Build the Ferret (Light Tracked Scout Tankette) chassis GLB, manifest.json, and preview."""
from __future__ import annotations

import math
import sys
from pathlib import Path

import bmesh
from mathutils import Matrix

sys.path.insert(0, str(Path(__file__).resolve().parent))
import vehicle_common as vc  # noqa: E402


def _build_track_pod(name: str, side: float, parent) -> None:
    """Build one wide articulated steel track pod with roadwheels, drive sprockets, and track shoes."""
    pod_x = side * 0.86
    pod = vc.make_empty(name, parent=parent, location=(pod_x, 0.0, 0.0))

    # Track loop keypoints in (y, z): front idler -> bottom roadwheels -> rear sprocket -> top return
    # Ground at z = 0.0 (track shoe thickness ~0.04 -> wheel bottom at z = 0.04)
    rw_r = 0.25
    rw_z = rw_r + 0.04
    rw_ys = (-0.90, -0.30, 0.30, 0.90)
    idler_y, idler_z, idler_r = -1.48, 0.46, 0.22
    sproc_y, sproc_z, sproc_r = 1.46, 0.48, 0.23
    track_w = 0.40

    # Roadwheels (4) + Front Idler + Rear Drive Sprocket
    for i, ry in enumerate(rw_ys):
        vc.make_tube_part(
            f"{name}_rw_tire_{i}", rw_r, rw_r, track_w * 0.82, segments=16,
            mat_name="rubber_dark", parent=pod, location=(-track_w * 0.41, ry, rw_z), rotation_deg=(0.0, 90.0, 0.0),
        )
        vc.make_tube_part(
            f"{name}_rw_hub_{i}", rw_r * 0.66, rw_r * 0.66, track_w * 0.88, segments=12,
            mat_name="olive_armor", parent=pod, location=(-track_w * 0.44, ry, rw_z), rotation_deg=(0.0, 90.0, 0.0),
        )
    vc.make_tube_part(
        f"{name}_idler", idler_r, idler_r, track_w * 0.78, segments=14,
        mat_name="gunmetal", parent=pod, location=(-track_w * 0.39, idler_y, idler_z), rotation_deg=(0.0, 90.0, 0.0),
    )
    vc.make_tube_part(
        f"{name}_sprocket", sproc_r, sproc_r, track_w * 0.82, segments=14,
        mat_name="gunmetal", parent=pod, location=(-track_w * 0.41, sproc_y, sproc_z), rotation_deg=(0.0, 90.0, 0.0),
    )

    # Track belt loop + articulated grouser shoes sampled evenly around closed perimeter
    # Build loop path points in (y, z)
    loop_yz: list[tuple[float, float]] = []
    # Front idler arc (from top-front down to bottom-front)
    for k in range(7):
        ang = math.radians(95.0 + 145.0 * (k / 6.0))
        loop_yz.append((idler_y + math.cos(ang) * (idler_r + 0.025), idler_z + math.sin(ang) * (idler_r + 0.025)))
    # Bottom run across roadwheels
    loop_yz.append((-0.90, 0.02))
    loop_yz.append((0.90, 0.02))
    # Rear sprocket arc (from bottom-rear up to top-rear)
    for k in range(7):
        ang = math.radians(-65.0 + 145.0 * (k / 6.0))
        loop_yz.append((sproc_y + math.cos(ang) * (sproc_r + 0.025), sproc_z + math.sin(ang) * (sproc_r + 0.025)))
    # Top return run
    loop_yz.append((0.40, 0.73))
    loop_yz.append((-0.40, 0.73))

    # Continuous inner track band via core.sweep (with up=+X, outline's h spans X and w spans thickness)
    path_3d = [[0.0, y, z] for (y, z) in loop_yz]
    vc.make_swept_profile(
        f"{name}_track_band",
        "box",
        0.030,
        track_w * 0.92,
        0.030,
        path_3d,
        up=[1.0, 0.0, 0.0],
        mat_name="rubber_dark",
        parent=pod,
        closed=True,
    )

    # Articulated steel grouser shoes along loop
    # Compute cumulative arc length
    pts = loop_yz + [loop_yz[0]]
    segs = [math.hypot(pts[i + 1][0] - pts[i][0], pts[i + 1][1] - pts[i][1]) for i in range(len(loop_yz))]
    total_len = sum(segs)
    n_shoes = 38

    def build_shoes(bm: bmesh.types.BMesh) -> None:
        for s_idx in range(n_shoes):
            target_d = total_d = (s_idx / n_shoes) * total_len
            acc = 0.0
            for i, sl in enumerate(segs):
                if acc + sl >= target_d or i == len(segs) - 1:
                    t = (target_d - acc) / max(sl, 1e-6)
                    y0, z0 = pts[i]
                    y1, z1 = pts[i + 1]
                    py = y0 + (y1 - y0) * t
                    pz = z0 + (z1 - z0) * t
                    ang = math.atan2(z1 - z0, y1 - y0)
                    # Normal pointing outward from loop (y, z)
                    m = (
                        Matrix.Translation((0.0, py, pz))
                        @ Matrix.Rotation(ang, 4, "X")
                        @ Matrix.Diagonal((track_w, 0.085, 0.026, 1.0))
                    )
                    bmesh.ops.create_cube(bm, size=1.0, matrix=m)
                    break
                acc += sl

    vc.make_bmesh_object(f"{name}_shoes", build_shoes, "gunmetal", parent=pod)

    # Armored track fender & upper side skirt (Brokkr plate.v0 slab)
    vc.make_box(f"{name}_fender_top", (track_w + 0.06, 3.24, 0.055), "olive_armor", parent=pod, location=(0.0, -0.02, 0.79), bevel=0.008)
    vc.make_box(f"{name}_fender_front", (track_w + 0.06, 0.34, 0.055), "olive_armor", parent=pod, location=(0.0, -1.72, 0.68), rotation_deg=(36.0, 0.0, 0.0), bevel=0.008)
    vc.make_box(f"{name}_fender_rear", (track_w + 0.06, 0.32, 0.055), "olive_armor", parent=pod, location=(0.0, 1.66, 0.68), rotation_deg=(-36.0, 0.0, 0.0), bevel=0.008)

    # Outer bolted track skirt covering upper roadwheels
    skirt_pts = [
        [side * 0.22, -1.36, 0.78],
        [side * 0.22, 1.36, 0.78],
        [side * 0.22, 1.18, 0.36],
        [side * 0.22, -1.16, 0.36],
    ]
    vc.make_box(
        f"{name}_skirt",
        (0.045, 2.52, 0.40),
        "olive_armor",
        parent=pod,
        location=(side * (track_w * 0.5 + 0.025), 0.0, 0.58),
        bevel=0.008,
    )


def build_ferret() -> dict:
    vc.reset_scene()
    vc.ensure_materials()

    root = vc.make_empty("FerretRoot")
    chassis = vc.make_empty("Chassis", parent=root)

    # --- 1. Lower Tub & Wedge Glacis Hull (Brokkr plate.v0 convex hull) ---
    vc.make_box("lower_tub", (1.28, 3.06, 0.44), "gunmetal", parent=chassis, location=(0.0, -0.04, 0.46), bevel=0.012)

    hull_pts = [
        [-0.64, -1.68, 0.46], [0.64, -1.68, 0.46],
        [0.68, -1.68, 0.64], [-0.68, -1.68, 0.64],
        [-0.68, -0.78, 1.04], [0.68, -0.78, 1.04],
        [-0.68, 0.66, 1.04], [0.68, 0.66, 1.04],
        [-0.64, 1.66, 0.80], [0.64, 1.66, 0.80],
        [-0.64, 1.66, 0.50], [0.64, 1.66, 0.50],
    ]
    plates_doc = {
        "schema": "brokkr.plates.v0",
        "plates": [
            {
                "name": "ferret_hull",
                "mat": "olive_armor",
                "bevel": 0.014,
                "sides": "one",
                "mirror": False,
                "points": hull_pts,
                "clad": {
                    "mat": "olive_armor",
                    "facets": [{"n": [0.0, -0.45, 0.89], "cos": 0.90}],
                    "min_area": 0.12,
                    "lifts": [0.008, 0.014],
                    "inset": 0.05,
                    "gap": 0.016,
                    "split": 0.90,
                    "seed": 601,
                    "bolt_r": 0.012,
                    "bolt_mat": "gunmetal",
                    "bevel": 0.004,
                },
            },
            # Sloped upper hull sponson cheek plates
            {
                "name": "ferret_sponson",
                "mat": "olive_armor",
                "bevel": 0.008,
                "sides": "both",
                "mirror": False,
                "slab": {
                    "at": [0.76, 0.14, 0.90],
                    "normal": [0.85, 0.0, 0.52],
                    "up": [0.0, 0.0, 1.0],
                    "right": [0.0, -1.0, 0.0],
                    "outline": [[-0.94, -0.14], [0.94, -0.14], [0.76, 0.14], [-0.78, 0.14]],
                    "thick": 0.05,
                    "taper": 0.014,
                    "back": 0.92,
                },
                "fits": [
                    {"kind": "bolts", "inset": 0.02, "spacing": 0.30, "mat": "gunmetal", "params": "r=0.012"},
                ],
            },
        ],
    }
    vc.make_plates(plates_doc, parent=chassis)

    # Headlights, tow shackles, and flank cylindrical mufflers
    for side in (-1.0, 1.0):
        tag = "L" if side > 0 else "R"
        vc.make_box(f"headlight_{tag}", (0.12, 0.12, 0.10), "gunmetal", parent=chassis, location=(side * 0.82, -1.52, 0.88), bevel=0.008)
        vc.make_box(f"tow_shackle_{tag}", (0.06, 0.10, 0.10), "signal_orange", parent=chassis, location=(side * 0.42, -1.72, 0.56), bevel=0.005)
        # Side exhaust muffler + copper pipes
        vc.make_tube_part(
            f"muffler_{tag}", 0.085, 0.085, 0.62, segments=12,
            mat_name="gunmetal", parent=chassis, location=(side * 0.80, 0.72, 0.92), rotation_deg=(-90.0, 0.0, 0.0),
        )
        vc.make_swept_tube(
            f"muffler_pipe_{tag}",
            [[side * 0.62, 0.64, 0.92], [side * 0.80, 0.72, 0.92], [side * 0.80, 1.44, 0.90]],
            0.032, segments=8, mat_name="copper_rad", parent=chassis, fillet_r=0.03,
        )

    # --- 2. Wide Articulated Track Pods ---
    _build_track_pod("track_pod_L", 1.0, chassis)
    _build_track_pod("track_pod_R", -1.0, chassis)

    # --- 3. Low Octagonal Turret (joint.turret_yaw) ---
    turret_pivot = vc.make_empty("joint.turret_yaw", parent=chassis, location=(0.0, -0.18, 1.04))
    vc.tag_joint(turret_pivot, "joint.turret_yaw", [0.0, 1.0, 0.0], -180.0, 180.0)
    joints_manifest = [{"id": "joint.turret_yaw", "axis": [0.0, 1.0, 0.0], "min": -180.0, "max": 180.0}]

    # Turret ring race
    vc.make_tube_part("turret_race", 0.54, 0.58, 0.07, segments=20, mat_name="gunmetal", parent=turret_pivot, location=(0.0, 0.0, 0.0))

    turret_pts = [
        [-0.46, -0.52, 0.06], [0.46, -0.52, 0.06],
        [0.54, -0.10, 0.06], [0.48, 0.56, 0.06],
        [-0.48, 0.56, 0.06], [-0.54, -0.10, 0.06],
        [-0.36, -0.40, 0.42], [0.36, -0.40, 0.42],
        [0.42, -0.06, 0.42], [0.38, 0.46, 0.42],
        [-0.38, 0.46, 0.42], [-0.42, -0.06, 0.42],
    ]
    turret_doc = {
        "schema": "brokkr.plates.v0",
        "plates": [
            {
                "name": "ferret_turret_shell",
                "mat": "olive_armor",
                "bevel": 0.012,
                "sides": "one",
                "mirror": False,
                "points": turret_pts,
            },
        ],
    }
    vc.make_plates(turret_doc, parent=turret_pivot)

    # Commander hatch & front optic prism + cheek pylon shelf
    vc.make_tube_part("commander_cupola", 0.17, 0.18, 0.08, segments=12, mat_name="olive_armor", parent=turret_pivot, location=(-0.16, 0.14, 0.42))
    vc.make_box("turret_optic", (0.14, 0.16, 0.10), "smoked_glass", parent=turret_pivot, location=(0.18, -0.26, 0.45), bevel=0.006)
    vc.make_box("turret_mantlet_collar", (0.28, 0.16, 0.22), "gunmetal", parent=turret_pivot, location=(0.0, -0.50, 0.24), bevel=0.008)
    vc.make_box("cheek_pylon_shelf", (0.24, 0.34, 0.08), "gunmetal", parent=turret_pivot, location=(0.56, 0.02, 0.22), bevel=0.006)

    # --- 4. Visible Exterior Hardpoints (3x4 Dorsal Grid) ---
    # 1) Front wedge glacis armor stud rail
    vc.add_hardpoint_slot(
        "hp.armor.glacis",
        "armor",
        parent=chassis,
        location=(0.0, -1.24, 0.85),
        rotation_deg=(66.0, 0.0, 0.0),
        size=(1.12, 0.34, 0.08),
        plinth_depth=0.03,
    )
    # 2) Main turret weapon collar
    vc.add_hardpoint_slot(
        "hp.weapon.turret",
        "weapon",
        parent=turret_pivot,
        location=(0.0, -0.02, 0.43),
        rotation_deg=(0.0, 0.0, 0.0),
        size=(0.62, 0.62, 0.10),
    )
    # 3) Turret cheek pod weapon collar (on left +X cheek pylon shelf)
    vc.add_hardpoint_slot(
        "hp.weapon.pod",
        "weapon",
        parent=turret_pivot,
        location=(0.58, 0.02, 0.27),
        rotation_deg=(0.0, 0.0, 0.0),
        size=(0.34, 0.34, 0.07),
    )
    # 4) Rear engine bay frame (sloped deck surface at y=0.82 is z=1.00)
    vc.add_hardpoint_slot(
        "hp.engine.rear",
        "engine",
        parent=chassis,
        location=(0.0, 0.82, 0.99),
        rotation_deg=(-13.5, 0.0, 0.0),
        size=(0.86, 0.66, 0.13),
        plinth_depth=0.04,
    )
    # 5) Rear deck copper radiator louver bay (sloped deck surface at y=1.42 is z=0.858)
    vc.add_hardpoint_slot(
        "hp.radiator.deck",
        "radiator",
        parent=chassis,
        location=(0.0, 1.42, 0.845),
        rotation_deg=(-13.5, 0.0, 0.0),
        size=(0.88, 0.44, 0.09),
        plinth_depth=0.04,
    )

    # --- 5. Export GLB, Manifest & Preview ---
    glb_path = vc.ASSETS_VEHICLES_DIR / "ferret" / "ferret.glb"
    manifest_path = vc.ASSETS_VEHICLES_DIR / "ferret" / "manifest.json"
    preview_path = vc.PREVIEWS_DIR / "ferret_preview.png"

    tri_count, bounds = vc.export_vehicle_glb(glb_path, root=root)
    vc.write_manifest(
        manifest_path,
        vehicle_id="ferret",
        name="Ferret",
        vehicle_class="Light Tracked Scout Tankette",
        grid_width=3,
        grid_height=4,
        mask=[
            "###",
            "###",
            "###",
            "###",
        ],
        hardpoints=[
            {"id": "hp.armor.glacis", "kind": "armor", "x": 0, "y": 0, "w": 3, "h": 1, "modelNodeId": "hp.armor.glacis"},
            {"id": "hp.weapon.pod", "kind": "weapon", "x": 0, "y": 1, "w": 1, "h": 1, "modelNodeId": "hp.weapon.pod"},
            {"id": "hp.weapon.turret", "kind": "weapon", "x": 1, "y": 1, "w": 1, "h": 2, "modelNodeId": "hp.weapon.turret"},
            {"id": "hp.engine.rear", "kind": "engine", "x": 2, "y": 2, "w": 1, "h": 2, "modelNodeId": "hp.engine.rear"},
            {"id": "hp.radiator.deck", "kind": "radiator", "x": 1, "y": 3, "w": 1, "h": 1, "modelNodeId": "hp.radiator.deck"},
        ],
        joints=joints_manifest,
        bounds=bounds,
        tri_count=tri_count,
    )
    vc.render_four_panel_preview(preview_path)
    print(f"[ferret] tris={tri_count} bounds={bounds} glb={glb_path}")
    return {"id": "ferret", "tris": tri_count, "bounds": bounds}


if __name__ == "__main__":
    build_ferret()
