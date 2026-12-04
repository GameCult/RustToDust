"""Build the 6 modular starter gear GLBs into assets/gear/."""
from __future__ import annotations

import math
import sys
from pathlib import Path

import bmesh
from mathutils import Matrix

sys.path.insert(0, str(Path(__file__).resolve().parent))
import vehicle_common as vc  # noqa: E402


def _export_gear(name: str, root) -> tuple[int, dict]:
    glb_path = vc.ASSETS_GEAR_DIR / f"{name}.glb"
    tris, bounds = vc.export_vehicle_glb(glb_path, root=root)
    print(f"[gear:{name}] tris={tris} bounds={bounds} glb={glb_path}")
    return tris, bounds


def build_mg_762() -> None:
    vc.reset_scene()
    vc.ensure_materials()
    root = vc.make_empty("GearRoot")
    # Pintle base + yoke + receiver + perforated barrel shroud + side ammo box + spade grips
    vc.make_tube_part("pintle_base", 0.14, 0.12, 0.06, segments=12, mat_name="gunmetal", parent=root)
    vc.make_box("cradle_yoke", (0.14, 0.18, 0.18), "gunmetal", parent=root, location=(0.0, 0.0, 0.15), bevel=0.006)
    vc.make_box("receiver", (0.12, 0.44, 0.14), "olive_armor", parent=root, location=(0.0, -0.04, 0.28), bevel=0.006)
    vc.make_tube_part("barrel_shroud", 0.032, 0.028, 0.48, segments=10, mat_name="gunmetal", parent=root, location=(0.0, -0.24, 0.29), rotation_deg=(90.0, 0.0, 0.0))
    vc.make_tube_part("barrel_inner", 0.014, 0.014, 0.68, segments=8, mat_name="gunmetal", parent=root, location=(0.0, -0.24, 0.29), rotation_deg=(90.0, 0.0, 0.0))
    vc.make_box("ammo_box", (0.14, 0.22, 0.16), "olive_armor", parent=root, location=(0.14, -0.02, 0.25), bevel=0.006)
    vc.make_box("ammo_latch", (0.04, 0.10, 0.04), "signal_orange", parent=root, location=(0.14, -0.02, 0.34), bevel=0.003)
    for side in (-1.0, 1.0):
        vc.make_tube_part(f"grip_{'L' if side > 0 else 'R'}", 0.012, 0.012, 0.10, segments=6, mat_name="rubber_dark", parent=root, location=(side * 0.06, 0.22, 0.23))
    _export_gear("mg_762", root)


def build_autocannon() -> None:
    vc.reset_scene()
    vc.ensure_materials()
    root = vc.make_empty("GearRoot")
    # Turret base ring + twin armored trunnion cheeks + dual 20mm barrels + twin ammo drums
    vc.make_tube_part("turret_collar", 0.26, 0.24, 0.08, segments=16, mat_name="gunmetal", parent=root)
    vc.make_box("gun_housing", (0.30, 0.46, 0.24), "olive_armor", parent=root, location=(0.0, 0.04, 0.20), bevel=0.010)
    for side in (-1.0, 1.0):
        tag = "L" if side > 0 else "R"
        vc.make_tube_part(f"barrel_jacket_{tag}", 0.036, 0.030, 0.42, segments=10, mat_name="gunmetal", parent=root, location=(side * 0.085, -0.18, 0.22), rotation_deg=(90.0, 0.0, 0.0))
        vc.make_tube_part(f"barrel_tube_{tag}", 0.018, 0.018, 0.88, segments=8, mat_name="gunmetal", parent=root, location=(side * 0.085, -0.18, 0.22), rotation_deg=(90.0, 0.0, 0.0))
        vc.make_tube_part(f"muzzle_brake_{tag}", 0.028, 0.028, 0.09, segments=8, mat_name="copper_rad", parent=root, location=(side * 0.085, -1.00, 0.22), rotation_deg=(90.0, 0.0, 0.0))
        vc.make_tube_part(f"ammo_drum_{tag}", 0.13, 0.13, 0.16, segments=14, mat_name="olive_armor", parent=root, location=(side * 0.22, 0.14, 0.24), rotation_deg=(0.0, 90.0 * side, 0.0))
    vc.make_box("optic_pod", (0.10, 0.14, 0.09), "smoked_glass", parent=root, location=(0.0, -0.08, 0.36), bevel=0.005)
    _export_gear("autocannon", root)


def build_recoilless() -> None:
    vc.reset_scene()
    vc.ensure_materials()
    root = vc.make_empty("GearRoot")
    # Pedestal + heavy long recoilless tube + flared rear venturi + top optic rail
    vc.make_tube_part("base_flange", 0.20, 0.18, 0.07, segments=14, mat_name="gunmetal", parent=root)
    vc.make_box("trunnion_post", (0.14, 0.20, 0.20), "gunmetal", parent=root, location=(0.0, 0.02, 0.16), bevel=0.008)
    tube_prof = [
        [0.055, -0.58],
        [0.085, -0.58],
        [0.095, -0.35],
        [0.095, 0.42],
        [0.072, 0.46],
        [0.072, 0.78],
        [0.088, 0.82],
        [0.062, 0.82],
        [0.055, 0.44],
    ]
    vc.make_lathe_part("launcher_tube", tube_prof, segments=16, loop=True, smooth=True, mat_name="olive_armor", parent=root, location=(0.0, 0.0, 0.32), rotation_deg=(-90.0, 0.0, 0.0))
    vc.make_box("breech_band", (0.20, 0.12, 0.20), "signal_orange", parent=root, location=(0.0, 0.26, 0.32), bevel=0.006)
    vc.make_tube_part("sight_tube", 0.028, 0.032, 0.22, segments=10, mat_name="gunmetal", parent=root, location=(0.11, -0.02, 0.36), rotation_deg=(90.0, 0.0, 0.0))
    _export_gear("recoilless", root)


def build_copper_rad() -> None:
    vc.reset_scene()
    vc.ensure_materials()
    root = vc.make_empty("GearRoot")
    # Industrial copper finned radiator bank + armored end tanks + coolant pipes + base flange
    vc.make_box("base_flange", (0.48, 0.42, 0.045), "gunmetal", parent=root, location=(0.0, 0.0, 0.0225), bevel=0.006)
    vc.make_kit_part(
        "copper_fins",
        "mechanical",
        "radiator_stack",
        {"fins": 10, "fin_w": 0.36, "fin_h": 0.24, "fin_t": 0.008, "pitch": 0.032, "segments": 10},
        mat_name="copper_rad",
        parent=root,
        location=(0.0, -0.145, 0.18),
        rotation_deg=(-90.0, 0.0, 0.0),
    )
    for side in (-1.0, 1.0):
        vc.make_box(f"end_tank_{'L' if side > 0 else 'R'}", (0.06, 0.38, 0.26), "gunmetal", parent=root, location=(side * 0.21, 0.0, 0.18), bevel=0.008)
        vc.make_swept_tube(f"coolant_pipe_{'L' if side > 0 else 'R'}", [[side * 0.21, 0.14, 0.26], [side * 0.21, 0.24, 0.18], [side * 0.16, 0.24, 0.06]], 0.018, segments=8, mat_name="copper_rad", parent=root, fillet_r=0.02)
    vc.make_box("top_cap_bar", (0.44, 0.06, 0.04), "signal_orange", parent=root, location=(0.0, -0.15, 0.31), bevel=0.004)
    _export_gear("copper_rad", root)


def build_gilded_lance() -> None:
    vc.reset_scene()
    vc.ensure_materials()
    root = vc.make_empty("GearRoot")
    # Imperial Tourist ornate gilded thermal lance with ivory cowl, gold flutes, and cyan condenser rings
    vc.make_tube_part("imperial_base", 0.24, 0.21, 0.08, segments=18, mat_name="imperial_gold", parent=root)
    vc.make_box("ivory_cowl", (0.28, 0.52, 0.22), "imperial_ivory", parent=root, location=(0.0, 0.02, 0.20), bevel=0.014)
    vc.make_box("gold_crest", (0.10, 0.44, 0.08), "imperial_gold", parent=root, location=(0.0, 0.02, 0.32), bevel=0.008)
    vc.make_tube_part("lance_core", 0.042, 0.026, 0.96, segments=14, mat_name="imperial_gold", parent=root, location=(0.0, -0.20, 0.22), rotation_deg=(90.0, 0.0, 0.0))
    for i, dy in enumerate((-0.42, -0.64, -0.86)):
        vc.make_tube_part(f"condenser_ring_{i}", 0.062 - i * 0.006, 0.062 - i * 0.006, 0.04, segments=14, mat_name="cyan_coil", parent=root, location=(0.0, dy, 0.22), rotation_deg=(90.0, 0.0, 0.0))
    _export_gear("gilded_lance", root)


def build_gold_radiator() -> None:
    vc.reset_scene()
    vc.ensure_materials()
    root = vc.make_empty("GearRoot")
    # Imperial Tourist ornate gilded louver array with ivory housing & cyan thermal core
    vc.make_box("imperial_flange", (0.48, 0.42, 0.045), "imperial_gold", parent=root, location=(0.0, 0.0, 0.0225), bevel=0.006)
    vc.make_box("ivory_shroud", (0.44, 0.38, 0.22), "imperial_ivory", parent=root, location=(0.0, 0.0, 0.155), bevel=0.012)
    vc.make_box("cyan_core", (0.34, 0.28, 0.16), "cyan_coil", parent=root, location=(0.0, 0.0, 0.16), bevel=0.004)
    def build_gold_vanes(bm: bmesh.types.BMesh) -> None:
        for i in range(7):
            y = -0.14 + 0.28 * (i / 6.0)
            m = Matrix.Translation((0.0, y, 0.265)) @ Matrix.Rotation(math.radians(20.0), 4, "X") @ Matrix.Diagonal((0.38, 0.022, 0.055, 1.0))
            bmesh.ops.create_cube(bm, size=1.0, matrix=m)
    vc.make_bmesh_object("gold_vanes", build_gold_vanes, "imperial_gold", parent=root)
    _export_gear("gold_radiator", root)


def build_all_gear() -> None:
    build_mg_762()
    build_autocannon()
    build_recoilless()
    build_copper_rad()
    build_gilded_lance()
    build_gold_radiator()


if __name__ == "__main__":
    build_all_gear()
