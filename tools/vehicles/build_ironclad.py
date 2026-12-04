"""Build the Ironclad (Medium Tracked Battle Tank) chassis GLB, manifest.json, and preview."""
from __future__ import annotations

import math
import sys
from pathlib import Path

import bmesh
from mathutils import Matrix

sys.path.insert(0, str(Path(__file__).resolve().parent))
import vehicle_common as vc  # noqa: E402


def _build_mbt_track_pod(name: str, side: float, parent) -> None:
    """Build one wide MBT track assembly with 5 double roadwheels, idler, sprocket, shoes, and bolted side skirt."""
    pod_x = side * 1.12
    pod = vc.make_empty(name, parent=parent, location=(pod_x, 0.0, 0.0))

    rw_r = 0.28
    rw_z = rw_r + 0.045
    rw_ys = (-1.28, -0.64, 0.0, 0.64, 1.28)
    idler_y, idler_z, idler_r = -1.94, 0.56, 0.25
    sproc_y, sproc_z, sproc_r = 1.92, 0.58, 0.26
    track_w = 0.48

    # Roadwheels (5) + 3 return rollers + Front Idler + Rear Drive Sprocket
    for i, ry in enumerate(rw_ys):
        vc.make_tube_part(
            f"{name}_rw_tire_{i}", rw_r, rw_r, track_w * 0.84, segments=16,
            mat_name="rubber_dark", parent=pod, location=(-track_w * 0.42, ry, rw_z), rotation_deg=(0.0, 90.0, 0.0),
        )
        vc.make_tube_part(
            f"{name}_rw_dish_{i}", rw_r * 0.68, rw_r * 0.68, track_w * 0.90, segments=12,
            mat_name="olive_armor", parent=pod, location=(-track_w * 0.45, ry, rw_z), rotation_deg=(0.0, 90.0, 0.0),
        )
        vc.make_tube_part(
            f"{name}_rw_cap_{i}", rw_r * 0.28, rw_r * 0.28, track_w * 0.94, segments=10,
            mat_name="gunmetal", parent=pod, location=(-track_w * 0.47, ry, rw_z), rotation_deg=(0.0, 90.0, 0.0),
        )
    for j, rry in enumerate((-0.96, 0.0, 0.96)):
        vc.make_tube_part(
            f"{name}_ret_{j}", 0.09, 0.09, track_w * 0.68, segments=10,
            mat_name="gunmetal", parent=pod, location=(-track_w * 0.34, rry, 0.78), rotation_deg=(0.0, 90.0, 0.0),
        )
    vc.make_tube_part(
        f"{name}_idler", idler_r, idler_r, track_w * 0.80, segments=14,
        mat_name="gunmetal", parent=pod, location=(-track_w * 0.40, idler_y, idler_z), rotation_deg=(0.0, 90.0, 0.0),
    )
    vc.make_tube_part(
        f"{name}_sprocket", sproc_r, sproc_r, track_w * 0.84, segments=14,
        mat_name="gunmetal", parent=pod, location=(-track_w * 0.42, sproc_y, sproc_z), rotation_deg=(0.0, 90.0, 0.0),
    )

    # Track loop polyline in (y, z)
    loop_yz: list[tuple[float, float]] = []
    for k in range(7):
        ang = math.radians(95.0 + 145.0 * (k / 6.0))
        loop_yz.append((idler_y + math.cos(ang) * (idler_r + 0.03), idler_z + math.sin(ang) * (idler_r + 0.03)))
    loop_yz.append((-1.28, 0.025))
    loop_yz.append((1.28, 0.025))
    for k in range(7):
        ang = math.radians(-65.0 + 145.0 * (k / 6.0))
        loop_yz.append((sproc_y + math.cos(ang) * (sproc_r + 0.03), sproc_z + math.sin(ang) * (sproc_r + 0.03)))
    loop_yz.append((0.60, 0.89))
    loop_yz.append((-0.60, 0.89))

    path_3d = [[0.0, y, z] for (y, z) in loop_yz]
    vc.make_swept_profile(
        f"{name}_track_band",
        "box",
        0.034,
        track_w * 0.92,
        0.034,
        path_3d,
        up=[1.0, 0.0, 0.0],
        mat_name="rubber_dark",
        parent=pod,
        closed=True,
    )

    # Articulated steel grouser shoes
    pts = loop_yz + [loop_yz[0]]
    segs = [math.hypot(pts[i + 1][0] - pts[i][0], pts[i + 1][1] - pts[i][1]) for i in range(len(loop_yz))]
    total_len = sum(segs)
    n_shoes = 46

    def build_shoes(bm: bmesh.types.BMesh) -> None:
        for s_idx in range(n_shoes):
            target_d = (s_idx / n_shoes) * total_len
            acc = 0.0
            for i, sl in enumerate(segs):
                if acc + sl >= target_d or i == len(segs) - 1:
                    t = (target_d - acc) / max(sl, 1e-6)
                    y0, z0 = pts[i]
                    y1, z1 = pts[i + 1]
                    py = y0 + (y1 - y0) * t
                    pz = z0 + (z1 - z0) * t
                    ang = math.atan2(z1 - z0, y1 - y0)
                    m = (
                        Matrix.Translation((0.0, py, pz))
                        @ Matrix.Rotation(ang, 4, "X")
                        @ Matrix.Diagonal((track_w, 0.095, 0.030, 1.0))
                    )
                    bmesh.ops.create_cube(bm, size=1.0, matrix=m)
                    break
                acc += sl

    vc.make_bmesh_object(f"{name}_shoes", build_shoes, "gunmetal", parent=pod)

    # Full-length top track fender + front/rear mudflaps
    vc.make_box(f"{name}_fender_top", (track_w + 0.08, 4.18, 0.065), "olive_armor", parent=pod, location=(0.0, -0.02, 0.96), bevel=0.01)
    vc.make_box(f"{name}_fender_front", (track_w + 0.08, 0.36, 0.06), "olive_armor", parent=pod, location=(0.0, -2.20, 0.84), rotation_deg=(38.0, 0.0, 0.0), bevel=0.008)
    vc.make_box(f"{name}_fender_rear", (track_w + 0.08, 0.34, 0.06), "olive_armor", parent=pod, location=(0.0, 2.16, 0.84), rotation_deg=(-38.0, 0.0, 0.0), bevel=0.008)


def build_ironclad() -> dict:
    vc.reset_scene()
    vc.ensure_materials()

    root = vc.make_empty("IroncladRoot")
    chassis = vc.make_empty("Chassis", parent=root)

    # --- 1. Lower Armored Tub & Welded Angular MBT Hull (Brokkr plate.v0) ---
    vc.make_box("lower_tub", (1.74, 4.10, 0.52), "gunmetal", parent=chassis, location=(0.0, -0.02, 0.56), bevel=0.014)

    hull_pts = [
        [-0.87, -2.26, 0.52], [0.87, -2.26, 0.52],
        [-0.90, -2.24, 0.74], [0.90, -2.24, 0.74],
        [-0.92, -1.16, 1.16], [0.92, -1.16, 1.16],
        [-0.92, 0.96, 1.16], [0.92, 0.96, 1.16],
        [-0.88, 2.18, 0.96], [0.88, 2.18, 0.96],
        [-0.86, 2.16, 0.54], [0.86, 2.16, 0.54],
    ]
    plates_doc = {
        "schema": "brokkr.plates.v0",
        "plates": [
            {
                "name": "ironclad_hull",
                "mat": "olive_armor",
                "bevel": 0.015,
                "sides": "one",
                "mirror": False,
                "points": hull_pts,
                "clad": {
                    "mat": "olive_armor",
                    "facets": [{"n": [0.0, -0.36, 0.93], "cos": 0.88}],
                    "min_area": 0.16,
                    "lifts": [0.008, 0.014],
                    "inset": 0.06,
                    "gap": 0.018,
                    "split": 0.88,
                    "seed": 701,
                    "bolt_r": 0.013,
                    "bolt_mat": "gunmetal",
                    "bevel": 0.004,
                },
            },
            # Heavy bolted forward/mid track skirts (leaves rear flank clear for radiator bays)
            {
                "name": "ironclad_track_skirt",
                "mat": "olive_armor",
                "bevel": 0.008,
                "sides": "both",
                "mirror": False,
                "slab": {
                    "at": [1.39, -0.44, 0.68],
                    "normal": [1.0, 0.0, 0.0],
                    "up": [0.0, 0.0, 1.0],
                    "right": [0.0, -1.0, 0.0],
                    "outline": [[-1.34, -0.26], [1.44, -0.26], [1.26, 0.28], [-1.34, 0.28]],
                    "thick": 0.048,
                    "taper": 0.010,
                    "back": 0.92,
                },
                "clad": {
                    "mat": "olive_armor",
                    "facets": "outer",
                    "min_area": 0.10,
                    "lifts": [0.008, 0.014],
                    "inset": 0.04,
                    "gap": 0.016,
                    "split": 0.72,
                    "seed": 702,
                    "bolt_r": 0.013,
                    "bolt_mat": "gunmetal",
                    "bevel": 0.004,
                },
                "fits": [
                    {"kind": "bolts", "inset": 0.025, "spacing": 0.34, "mat": "gunmetal", "params": "r=0.013"},
                ],
            },
            # Sloped upper hull sponson shoulders
            {
                "name": "ironclad_sponson",
                "mat": "olive_armor",
                "bevel": 0.008,
                "sides": "both",
                "mirror": False,
                "slab": {
                    "at": [1.08, 0.16, 1.04],
                    "normal": [0.76, 0.0, 0.65],
                    "up": [-0.65, 0.0, 0.76],
                    "right": [0.0, -1.0, 0.0],
                    "outline": [[-1.72, -0.18], [1.72, -0.18], [1.56, 0.18], [-1.56, 0.18]],
                    "thick": 0.05,
                    "taper": 0.014,
                    "back": 0.92,
                },
                "fits": [
                    {"kind": "bolts", "inset": 0.02, "spacing": 0.36, "mat": "gunmetal", "params": "r=0.012"},
                ],
            },
        ],
    }
    vc.make_plates(plates_doc, parent=chassis)

    # Rear flank armored housings for radiator bays + driver periscope + headlights + tow shackles
    vc.make_box("driver_periscope", (0.42, 0.14, 0.09), "smoked_glass", parent=chassis, location=(-0.30, -1.32, 1.18), bevel=0.005)
    for side in (-1.0, 1.0):
        tag = "L" if side > 0 else "R"
        vc.make_box(f"headlight_box_{tag}", (0.18, 0.14, 0.12), "gunmetal", parent=chassis, location=(side * 1.08, -2.06, 1.04), bevel=0.008)
        vc.make_box(f"headlight_lens_{tag}", (0.12, 0.04, 0.07), "smoked_glass", parent=chassis, location=(side * 1.08, -2.13, 1.04), bevel=0.003)
        vc.make_box(f"tow_shackle_{tag}", (0.07, 0.12, 0.12), "signal_orange", parent=chassis, location=(side * 0.56, -2.28, 0.62), bevel=0.006)
        # Rear flank radiator mounting box + exhaust armor box
        vc.make_box(f"rear_rad_housing_{tag}", (0.18, 1.04, 0.50), "olive_armor", parent=chassis, location=(side * 1.28, 1.36, 0.78), bevel=0.01)
        vc.make_box(f"rear_exhaust_box_{tag}", (0.42, 0.34, 0.24), "gunmetal", parent=chassis, location=(side * 0.62, 2.08, 0.86), bevel=0.01)
        vc.make_swept_tube(
            f"exhaust_pipe_{tag}",
            [[side * 0.62, 2.12, 0.86], [side * 0.72, 2.26, 0.88], [side * 0.72, 2.34, 0.78]],
            0.042,
            segments=10,
            mat_name="copper_rad",
            parent=chassis,
            fillet_r=0.03,
        )
        # External cylindrical stern fuel drums (signature Ironclad silhouette; tank extends along local +Z)
        vc.make_kit_part(
            f"stern_fuel_drum_{tag}",
            "mechanical",
            "tank",
            {"radius": 0.17, "length": 0.76, "segments": 14},
            mat_name="olive_armor",
            parent=chassis,
            location=(side * 0.06, 2.24, 1.04),
            rotation_deg=(0.0, side * 90.0, 0.0),
        )

    # --- 2. Wide Articulated MBT Track Pods ---
    _build_mbt_track_pod("track_pod_L", 1.0, chassis)
    _build_mbt_track_pod("track_pod_R", -1.0, chassis)

    # --- 3. Faceted Central MBT Turret (joint.turret_yaw) ---
    turret_pivot = vc.make_empty("joint.turret_yaw", parent=chassis, location=(0.0, -0.18, 1.16))
    vc.tag_joint(turret_pivot, "joint.turret_yaw", [0.0, 1.0, 0.0], -180.0, 180.0)
    joints_manifest = [{"id": "joint.turret_yaw", "axis": [0.0, 1.0, 0.0], "min": -180.0, "max": 180.0}]

    vc.make_tube_part("turret_race", 0.76, 0.82, 0.08, segments=24, mat_name="gunmetal", parent=turret_pivot)

    turret_pts = [
        [-0.58, -0.84, 0.08], [0.58, -0.84, 0.08],
        [0.86, -0.20, 0.08], [0.76, 0.88, 0.08],
        [-0.76, 0.88, 0.08], [-0.86, -0.20, 0.08],
        [-0.46, -0.60, 0.50], [0.46, -0.60, 0.50],
        [0.64, -0.10, 0.50], [0.58, 0.76, 0.50],
        [-0.58, 0.76, 0.50], [-0.64, -0.10, 0.50],
    ]
    turret_doc = {
        "schema": "brokkr.plates.v0",
        "plates": [
            {
                "name": "ironclad_turret_shell",
                "mat": "olive_armor",
                "bevel": 0.014,
                "sides": "one",
                "mirror": False,
                "points": turret_pts,
            },
            {
                "name": "ironclad_turret_cheek",
                "mat": "olive_armor",
                "bevel": 0.008,
                "sides": "both",
                "mirror": False,
                "slab": {
                    "at": [0.62, -0.52, 0.28],
                    "normal": [0.64, -0.68, 0.35],
                    "up": [-0.24, 0.25, 0.94],
                    "right": [-0.73, -0.68, 0.0],
                    "outline": [[-0.28, -0.16], [0.28, -0.16], [0.22, 0.16], [-0.22, 0.16]],
                    "thick": 0.05,
                    "taper": 0.012,
                    "back": 0.92,
                },
                "fits": [
                    {"kind": "bolts", "inset": 0.02, "spacing": 0.20, "mat": "gunmetal", "params": "r=0.011"},
                ],
            },
        ],
    }
    vc.make_plates(turret_doc, parent=turret_pivot)

    # Turret mantlet, bustle rack, commander cupola, CITV optic, smoke dischargers & coax bracket
    vc.make_box("turret_mantlet", (0.52, 0.24, 0.26), "gunmetal", parent=turret_pivot, location=(0.0, -0.82, 0.28), bevel=0.01)
    vc.make_box("turret_bustle", (1.10, 0.44, 0.32), "olive_armor", parent=turret_pivot, location=(0.0, 0.98, 0.32), bevel=0.01)
    vc.make_tube_part("commander_cupola", 0.17, 0.19, 0.09, segments=14, mat_name="olive_armor", parent=turret_pivot, location=(-0.36, 0.46, 0.50))
    vc.make_box("turret_citv_pod", (0.18, 0.20, 0.16), "gunmetal", parent=turret_pivot, location=(0.34, -0.32, 0.56), bevel=0.008)
    vc.make_box("turret_citv_lens", (0.12, 0.05, 0.09), "smoked_glass", parent=turret_pivot, location=(0.34, -0.42, 0.57), bevel=0.004)
    vc.make_box("coax_bracket", (0.36, 0.42, 0.10), "gunmetal", parent=turret_pivot, location=(0.64, -0.22, 0.34), bevel=0.008)
    for side in (-1.0, 1.0):
        tag = "L" if side > 0 else "R"
        for k in range(3):
            vc.make_tube_part(
                f"smoke_tube_{tag}_{k}", 0.030, 0.030, 0.17, segments=8,
                mat_name="gunmetal", parent=turret_pivot,
                location=(side * 0.80, 0.36 + k * 0.10, 0.30), rotation_deg=(-58.0, 0.0, side * 22.0),
            )

    # --- 4. Visible Exterior Hardpoints (4x5 Dorsal Grid) ---
    # 1) hp.armor.front (0,0, 4x1)
    vc.add_hardpoint_slot(
        "hp.armor.front",
        "armor",
        parent=chassis,
        location=(0.0, -1.72, 0.94),
        rotation_deg=(68.0, 0.0, 0.0),
        size=(1.46, 0.36, 0.09),
        plinth_depth=0.04,
    )
    # 2) hp.weapon.main (1,1, 2x2)
    vc.add_hardpoint_slot(
        "hp.weapon.main",
        "weapon",
        parent=turret_pivot,
        location=(0.0, -0.02, 0.51),
        rotation_deg=(0.0, 0.0, 0.0),
        size=(0.82, 0.82, 0.11),
    )
    # 3) hp.weapon.coax (0,1, 1x1) on left turret cheek bracket
    vc.add_hardpoint_slot(
        "hp.weapon.coax",
        "weapon",
        parent=turret_pivot,
        location=(0.66, -0.22, 0.39),
        rotation_deg=(0.0, 0.0, 0.0),
        size=(0.38, 0.38, 0.08),
    )
    # 4) hp.armor.skirts (3,1, 1x2) on right (-X) track skirt
    vc.add_hardpoint_slot(
        "hp.armor.skirts",
        "armor",
        parent=chassis,
        location=(-1.42, -0.38, 0.68),
        rotation_deg=(90.0, 0.0, -90.0),
        size=(1.28, 0.32, 0.09),
    )
    # 5) hp.engine.rear (1,3, 2x2)
    vc.add_hardpoint_slot(
        "hp.engine.rear",
        "engine",
        parent=chassis,
        location=(0.0, 1.48, 1.08),
        rotation_deg=(-9.0, 0.0, 0.0),
        size=(1.08, 0.92, 0.13),
    )
    # 6 & 7) hp.radiator.l (0,3, 1x2) & hp.radiator.r (3,3, 1x2)
    vc.add_hardpoint_slot(
        "hp.radiator.l",
        "radiator",
        parent=chassis,
        location=(1.36, 1.36, 0.78),
        rotation_deg=(90.0, 0.0, 90.0),
        size=(0.94, 0.44, 0.12),
    )
    vc.add_hardpoint_slot(
        "hp.radiator.r",
        "radiator",
        parent=chassis,
        location=(-1.36, 1.36, 0.78),
        rotation_deg=(90.0, 0.0, -90.0),
        size=(0.94, 0.44, 0.12),
    )

    # --- 5. Export GLB, Manifest & Preview ---
    glb_path = vc.ASSETS_VEHICLES_DIR / "ironclad" / "ironclad.glb"
    manifest_path = vc.ASSETS_VEHICLES_DIR / "ironclad" / "manifest.json"
    preview_path = vc.PREVIEWS_DIR / "ironclad_preview.png"

    tri_count, bounds = vc.export_vehicle_glb(glb_path, root=root)
    vc.write_manifest(
        manifest_path,
        vehicle_id="ironclad",
        name="Ironclad",
        vehicle_class="Medium Tracked Battle Tank",
        grid_width=4,
        grid_height=5,
        mask=[
            "####",
            "####",
            "####",
            "####",
            "####",
        ],
        hardpoints=[
            {"id": "hp.armor.front", "kind": "armor", "x": 0, "y": 0, "w": 4, "h": 1, "modelNodeId": "hp.armor.front"},
            {"id": "hp.weapon.coax", "kind": "weapon", "x": 0, "y": 1, "w": 1, "h": 1, "modelNodeId": "hp.weapon.coax"},
            {"id": "hp.weapon.main", "kind": "weapon", "x": 1, "y": 1, "w": 2, "h": 2, "modelNodeId": "hp.weapon.main"},
            {"id": "hp.armor.skirts", "kind": "armor", "x": 3, "y": 1, "w": 1, "h": 2, "modelNodeId": "hp.armor.skirts"},
            {"id": "hp.radiator.l", "kind": "radiator", "x": 0, "y": 3, "w": 1, "h": 2, "modelNodeId": "hp.radiator.l"},
            {"id": "hp.engine.rear", "kind": "engine", "x": 1, "y": 3, "w": 2, "h": 2, "modelNodeId": "hp.engine.rear"},
            {"id": "hp.radiator.r", "kind": "radiator", "x": 3, "y": 3, "w": 1, "h": 2, "modelNodeId": "hp.radiator.r"},
        ],
        joints=joints_manifest,
        bounds=bounds,
        tri_count=tri_count,
    )
    vc.render_four_panel_preview(preview_path)
    print(f"[ironclad] tris={tri_count} bounds={bounds} glb={glb_path}")
    return {"id": "ironclad", "tris": tri_count, "bounds": bounds}


if __name__ == "__main__":
    build_ironclad()
