"""Build the Hornet (Light Ducted-Fan VTOL Gunship) chassis GLB, manifest.json, and preview."""
from __future__ import annotations

import math
import sys
from pathlib import Path

import bmesh
from mathutils import Matrix

sys.path.insert(0, str(Path(__file__).resolve().parent))
import vehicle_common as vc  # noqa: E402


def _build_ducted_nacelle(name: str, side: float, parent, joints_manifest: list[dict]) -> None:
    """Build a pivoting armored ducted-fan nacelle with inner copper thrust collar and spinning rotor."""
    nacelle_id = f"joint.nacelle_{'l' if side > 0 else 'r'}"
    nacelle_pivot = vc.make_empty(
        nacelle_id,
        parent=parent,
        location=(side * 1.18, 0.10, 1.32),
        rotation_deg=(-18.0, 0.0, 0.0),
    )
    vc.tag_joint(nacelle_pivot, nacelle_id, [1.0, 0.0, 0.0], -45.0, 75.0)
    joints_manifest.append({"id": nacelle_id, "axis": [1.0, 0.0, 0.0], "min": -45.0, "max": 75.0})

    # Upper olive-drab armored duct shroud (CCW in (r, z) for core.lathe)
    shroud_prof = [
        [0.34, -0.06],
        [0.44, -0.06],
        [0.47, 0.02],
        [0.47, 0.22],
        [0.43, 0.28],
        [0.35, 0.28],
        [0.33, 0.20],
        [0.34, -0.06],
    ]
    vc.make_lathe_part(
        f"{name}_shroud",
        shroud_prof[:-1],
        segments=22,
        loop=True,
        smooth=True,
        mat_name="olive_armor",
        parent=nacelle_pivot,
    )
    # Lower copper thermal exhaust skirt
    skirt_prof = [
        [0.33, -0.20],
        [0.41, -0.20],
        [0.44, -0.06],
        [0.34, -0.06],
    ]
    vc.make_lathe_part(
        f"{name}_skirt",
        skirt_prof,
        segments=22,
        loop=True,
        smooth=True,
        mat_name="copper_rad",
        parent=nacelle_pivot,
    )
    # Stator cross vanes + hinge yoke collar
    for ang_deg in (0.0, 90.0):
        vc.make_box(
            f"{name}_stator_{int(ang_deg)}",
            (0.68, 0.04, 0.06),
            "gunmetal",
            parent=nacelle_pivot,
            location=(0.0, 0.0, -0.08),
            rotation_deg=(0.0, 0.0, ang_deg),
            bevel=0.004,
        )
    vc.make_box(
        f"{name}_hinge_lug",
        (0.16, 0.22, 0.16),
        "gunmetal",
        parent=nacelle_pivot,
        location=(-side * 0.44, 0.0, 0.08),
        bevel=0.008,
    )

    # Spinning rotor hub + 4 pitched fan blades (about glTF +Y = Blender +Z)
    rotor_id = f"joint.rotor_{'l' if side > 0 else 'r'}"
    rotor_pivot = vc.make_empty(rotor_id, parent=nacelle_pivot, location=(0.0, 0.0, 0.04))
    vc.tag_joint(rotor_pivot, rotor_id, [0.0, 1.0, 0.0], -360.0, 360.0)
    joints_manifest.append({"id": rotor_id, "axis": [0.0, 1.0, 0.0], "min": -360.0, "max": 360.0})

    spinner_prof = [
        [0.0, -0.04],
        [0.10, -0.04],
        [0.10, 0.06],
        [0.06, 0.16],
        [0.0, 0.22],
    ]
    vc.make_lathe_part(f"{name}_spinner", spinner_prof, segments=14, loop=False, smooth=True, mat_name="gunmetal", parent=rotor_pivot)

    def build_blades(bm: bmesh.types.BMesh) -> None:
        for i in range(4):
            a = i * math.pi * 0.5
            m = (
                Matrix.Rotation(a, 4, "Z")
                @ Matrix.Translation((0.20, 0.0, 0.02))
                @ Matrix.Rotation(math.radians(22.0), 4, "X")
                @ Matrix.Diagonal((0.24, 0.085, 0.014, 1.0))
            )
            bmesh.ops.create_cube(bm, size=1.0, matrix=m)

    vc.make_bmesh_object(f"{name}_blades", build_blades, "gunmetal", parent=rotor_pivot)


def build_hornet() -> dict:
    vc.reset_scene()
    vc.ensure_materials()

    root = vc.make_empty("HornetRoot")
    chassis = vc.make_empty("Chassis", parent=root)

    # --- 1. Rugged Steel Landing Skids (grounded at Z = 0) ---
    for side in (-1.0, 1.0):
        tag = "L" if side > 0 else "R"
        vc.make_swept_tube(
            f"skid_runner_{tag}",
            [
                [side * 0.72, -1.56, 0.16],
                [side * 0.72, -1.24, 0.032],
                [side * 0.72, 1.06, 0.032],
            ],
            0.032,
            segments=8,
            mat_name="gunmetal",
            parent=chassis,
            fillet_r=0.08,
        )
        # Front & rear diagonal skid struts up to fuselage belly
        for s_tag, sy_lo, sy_hi in (("f", -0.82, -0.68), ("r", 0.52, 0.44)):
            vc.make_swept_tube(
                f"skid_strut_{tag}_{s_tag}",
                [[side * 0.72, sy_lo, 0.04], [side * 0.40, sy_hi, 0.54]],
                0.026,
                segments=8,
                mat_name="gunmetal",
                parent=chassis,
                fillet_r=0.0,
            )

    # --- 2. Faceted Armored Cockpit & Fuselage Hull (Brokkr plate.v0) ---
    hull_pts = [
        [-0.28, -1.86, 0.56], [0.28, -1.86, 0.56],
        [-0.36, -1.78, 0.78], [0.36, -1.78, 0.78],
        [-0.58, -0.86, 0.46], [0.58, -0.86, 0.46],
        [-0.64, -0.64, 1.02], [0.64, -0.64, 1.02],
        [-0.64, 0.76, 1.02], [0.64, 0.76, 1.02],
        [-0.56, 0.88, 0.54], [0.56, 0.88, 0.54],
        [-0.44, 0.64, 1.44], [0.44, 0.64, 1.44],
        [-0.44, -0.26, 1.44], [0.44, -0.26, 1.44],
    ]
    canopy_pts = [
        [-0.34, -1.66, 0.78], [0.34, -1.66, 0.78],
        [-0.52, -0.88, 1.02], [0.52, -0.88, 1.02],
        [-0.42, -0.28, 1.40], [0.42, -0.28, 1.40],
        [-0.36, -0.88, 1.38], [0.36, -0.88, 1.38],
    ]
    plates_doc = {
        "schema": "brokkr.plates.v0",
        "plates": [
            {
                "name": "hornet_fuselage",
                "mat": "olive_armor",
                "bevel": 0.014,
                "sides": "one",
                "mirror": False,
                "points": hull_pts,
            },
            {
                "name": "hornet_canopy",
                "mat": "smoked_glass",
                "bevel": 0.008,
                "sides": "one",
                "mirror": False,
                "points": canopy_pts,
            },
            # Cheek armor skirts with bolts
            {
                "name": "hornet_cheek",
                "mat": "olive_armor",
                "bevel": 0.008,
                "sides": "both",
                "mirror": False,
                "slab": {
                    "at": [0.58, -0.62, 0.76],
                    "normal": [0.92, -0.28, 0.26],
                    "up": [0.0, 0.0, 1.0],
                    "right": [-0.28, -0.96, 0.0],
                    "outline": [[-0.56, -0.14], [0.52, -0.18], [0.48, 0.16], [-0.46, 0.14]],
                    "thick": 0.04,
                    "taper": 0.012,
                    "back": 0.90,
                },
                "fits": [
                    {"kind": "bolts", "inset": 0.02, "spacing": 0.24, "mat": "gunmetal", "params": "r=0.011"},
                ],
            },
        ],
    }
    vc.make_plates(plates_doc, parent=chassis)

    # Canopy structural armor ribs + nose EO/IR optics pod
    vc.make_swept_tube(
        "canopy_spine",
        [[0.0, -1.68, 0.78], [0.0, -0.90, 1.40], [0.0, -0.26, 1.44]],
        0.024, segments=6, mat_name="olive_armor", parent=chassis, fillet_r=0.04,
    )
    for side in (-1.0, 1.0):
        vc.make_swept_tube(
            f"canopy_rib_{'L' if side > 0 else 'R'}",
            [[side * 0.33, -1.65, 0.78], [side * 0.37, -0.89, 1.38], [side * 0.43, -0.28, 1.42]],
            0.020, segments=6, mat_name="olive_armor", parent=chassis, fillet_r=0.04,
        )
    vc.make_box("nose_optics_housing", (0.24, 0.20, 0.18), "gunmetal", parent=chassis, location=(0.0, -1.86, 0.66), bevel=0.01)
    vc.make_tube_part("nose_optics_lens", 0.065, 0.065, 0.06, segments=12, mat_name="smoked_glass", parent=chassis, location=(0.0, -1.94, 0.66), rotation_deg=(90.0, 0.0, 0.0))

    # Stub wings + nacelle outrigger arms
    for side in (-1.0, 1.0):
        tag = "L" if side > 0 else "R"
        vc.make_box(
            f"stub_wing_{tag}",
            (0.68, 0.56, 0.09),
            "olive_armor",
            parent=chassis,
            location=(side * 0.74, 0.14, 0.74),
            rotation_deg=(0.0, side * 8.0, side * -10.0),
            bevel=0.01,
        )
        vc.make_box(
            f"nacelle_arm_{tag}",
            (0.46, 0.30, 0.18),
            "gunmetal",
            parent=chassis,
            location=(side * 0.62, 0.10, 1.32),
            bevel=0.01,
        )

    # --- 3. Pivoting Ducted-Fan Nacelles + Hydraulic Tilt Actuators ---
    joints_manifest: list[dict] = []
    for side in (1.0, -1.0):
        tag = "L" if side > 0 else "R"
        _build_ducted_nacelle(f"nacelle_{tag}", side, chassis, joints_manifest)
        # Dual hydraulic tilt actuator from dorsal shoulder clevis out to nacelle hinge lug
        vc.make_box(f"tilt_clevis_{tag}", (0.10, 0.14, 0.10), "gunmetal", parent=chassis, location=(side * 0.44, -0.10, 1.38), bevel=0.005)
        vc.make_ram_span(
            f"tilt_actuator_{tag}",
            [side * 0.44, -0.10, 1.38],
            [side * 0.78, 0.08, 1.38],
            body_r=0.028,
            rod_r=0.015,
            parent=chassis,
            mat_barrel="gunmetal",
            mat_rod="copper_rad",
        )

    # --- 4. Skeletal Truss Tail Boom & V/T Tailfins ---
    # Rear boom mounting bulkhead + 3-chord space-frame tail boom anchored inside fuselage
    vc.make_box("tail_boom_collar", (0.44, 0.28, 0.42), "gunmetal", parent=chassis, location=(0.0, 0.74, 1.10), bevel=0.01)
    boom_top_l = [0.16, 0.62, 1.24]
    boom_top_r = [-0.16, 0.62, 1.24]
    boom_bot = [0.0, 0.62, 0.94]
    tail_top_l = [0.07, 2.38, 1.34]
    tail_top_r = [-0.07, 2.38, 1.34]
    tail_bot = [0.0, 2.38, 1.16]
    for cname, p0, p1 in [
        ("boom_tl", boom_top_l, tail_top_l),
        ("boom_tr", boom_top_r, tail_top_r),
        ("boom_bt", boom_bot, tail_bot),
    ]:
        vc.make_swept_tube(cname, [p0, p1], 0.020, segments=6, mat_name="gunmetal", parent=chassis, fillet_r=0.0)

    # Truss bay diagonals along the tail boom
    n_bays = 5
    def lerp3(a, b, t):
        return [a[k] + (b[k] - a[k]) * t for k in range(3)]

    for i in range(n_bays):
        t0 = i / n_bays
        t1 = (i + 1) / n_bays
        p_tl0, p_tr0, p_b0 = lerp3(boom_top_l, tail_top_l, t0), lerp3(boom_top_r, tail_top_r, t0), lerp3(boom_bot, tail_bot, t0)
        p_tl1, p_tr1, p_b1 = lerp3(boom_top_l, tail_top_l, t1), lerp3(boom_top_r, tail_top_r, t1), lerp3(boom_bot, tail_bot, t1)
        vc.make_swept_tube(f"boom_cross_{i}", [p_tl1, p_tr1, p_b1, p_tl1], 0.012, segments=6, mat_name="gunmetal", parent=chassis, fillet_r=0.0)
        vc.make_swept_tube(f"boom_diag_l_{i}", [p_tl0, p_b1], 0.011, segments=6, mat_name="gunmetal", parent=chassis, fillet_r=0.0)
        vc.make_swept_tube(f"boom_diag_r_{i}", [p_tr0, p_b1], 0.011, segments=6, mat_name="gunmetal", parent=chassis, fillet_r=0.0)

    # Swept-back V-tail stabilizers + ventral fin + tail hub
    vc.make_box("tail_fin_hub", (0.16, 0.24, 0.20), "gunmetal", parent=chassis, location=(0.0, 2.36, 1.26), bevel=0.008)
    for side in (-1.0, 1.0):
        vc.make_box(
            f"vtail_{'L' if side > 0 else 'R'}",
            (0.04, 0.34, 0.62),
            "olive_armor",
            parent=chassis,
            location=(side * 0.24, 2.40, 1.54),
            rotation_deg=(22.0, side * -38.0, 0.0),
            bevel=0.006,
        )
    vc.make_box("ventral_fin", (0.035, 0.26, 0.24), "olive_armor", parent=chassis, location=(0.0, 2.36, 1.04), rotation_deg=(22.0, 0.0, 0.0), bevel=0.006)

    # --- 5. Visible Exterior Hardpoints (4x4 Dorsal Grid) ---
    # 1) Chin gimbal collar (under nose, pointing +Z forward and -Y downward)
    vc.add_hardpoint_slot(
        "hp.weapon.chin",
        "weapon",
        parent=chassis,
        location=(0.0, -1.46, 0.525),
        rotation_deg=(5.7, 180.0, 0.0),
        size=(0.42, 0.42, 0.08),
        plinth_depth=0.04,
    )
    # 2 & 3) Stub-wing weapon pylons (under left/right wings)
    vc.add_hardpoint_slot(
        "hp.weapon.wing_l",
        "weapon",
        parent=chassis,
        location=(0.88, 0.14, 0.69),
        rotation_deg=(0.0, 180.0, 0.0),
        size=(0.34, 0.34, 0.07),
    )
    vc.add_hardpoint_slot(
        "hp.weapon.wing_r",
        "weapon",
        parent=chassis,
        location=(-0.88, 0.14, 0.69),
        rotation_deg=(0.0, 180.0, 0.0),
        size=(0.34, 0.34, 0.07),
    )
    # 4) Dorsal turbine core engine bay
    vc.add_hardpoint_slot(
        "hp.engine.core",
        "engine",
        parent=chassis,
        location=(0.0, 0.26, 1.44),
        rotation_deg=(0.0, 0.0, 0.0),
        size=(0.74, 0.80, 0.13),
    )
    # 5 & 6) Twin copper-louvered nacelle root exhaust radiator bays
    vc.add_hardpoint_slot(
        "hp.radiator.nacelle_l",
        "radiator",
        parent=chassis,
        location=(0.54, -0.32, 1.23),
        rotation_deg=(72.0, 0.0, 34.0),
        size=(0.36, 0.32, 0.09),
        plinth_depth=0.04,
    )
    vc.add_hardpoint_slot(
        "hp.radiator.nacelle_r",
        "radiator",
        parent=chassis,
        location=(-0.54, -0.32, 1.23),
        rotation_deg=(72.0, 0.0, -34.0),
        size=(0.36, 0.32, 0.09),
        plinth_depth=0.04,
    )

    # --- 6. Export GLB, Manifest & Preview ---
    glb_path = vc.ASSETS_VEHICLES_DIR / "hornet" / "hornet.glb"
    manifest_path = vc.ASSETS_VEHICLES_DIR / "hornet" / "manifest.json"
    preview_path = vc.PREVIEWS_DIR / "hornet_preview.png"

    tri_count, bounds = vc.export_vehicle_glb(glb_path, root=root)
    vc.write_manifest(
        manifest_path,
        vehicle_id="hornet",
        name="Hornet",
        vehicle_class="Light Ducted-Fan VTOL Gunship",
        grid_width=4,
        grid_height=4,
        mask=[
            ".##.",
            "####",
            "####",
            ".##.",
        ],
        hardpoints=[
            {"id": "hp.weapon.chin", "kind": "weapon", "x": 1, "y": 0, "w": 1, "h": 2, "modelNodeId": "hp.weapon.chin"},
            {"id": "hp.radiator.nacelle_l", "kind": "radiator", "x": 0, "y": 1, "w": 1, "h": 1, "modelNodeId": "hp.radiator.nacelle_l"},
            {"id": "hp.radiator.nacelle_r", "kind": "radiator", "x": 3, "y": 1, "w": 1, "h": 1, "modelNodeId": "hp.radiator.nacelle_r"},
            {"id": "hp.weapon.wing_l", "kind": "weapon", "x": 0, "y": 2, "w": 1, "h": 1, "modelNodeId": "hp.weapon.wing_l"},
            {"id": "hp.engine.core", "kind": "engine", "x": 1, "y": 2, "w": 2, "h": 2, "modelNodeId": "hp.engine.core"},
            {"id": "hp.weapon.wing_r", "kind": "weapon", "x": 3, "y": 2, "w": 1, "h": 1, "modelNodeId": "hp.weapon.wing_r"},
        ],
        joints=joints_manifest,
        bounds=bounds,
        tri_count=tri_count,
    )
    vc.render_four_panel_preview(preview_path)
    print(f"[hornet] tris={tri_count} bounds={bounds} glb={glb_path}")
    return {"id": "hornet", "tris": tri_count, "bounds": bounds}


if __name__ == "__main__":
    build_hornet()
