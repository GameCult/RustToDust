"""Build the 16 modular Brokkr procedural weapon sub-parts into assets/gear/parts/*.glb."""
from __future__ import annotations

import math
import sys
from pathlib import Path
from typing import Any

import bmesh
import bpy
from mathutils import Matrix

sys.path.insert(0, str(Path(__file__).resolve().parent))
import vehicle_common as vc  # noqa: E402
import bake_vertex_weathering as bvw  # noqa: E402

PARTS_DIR = vc.ASSETS_GEAR_DIR / "parts"

WEAPON_PART_PALETTE: dict[str, dict[str, Any]] = {
    "mfg_primary": {"hex": "#4e5740", "metallic": 0.35, "roughness": 0.50},
    "mfg_accent": {"hex": "#e8621a", "metallic": 0.38, "roughness": 0.40},
    "mfg_glow": {"hex": "#38e8ff", "metallic": 0.18, "roughness": 0.24, "emission": "#38e8ff", "emission_strength": 1.85},
}


def ensure_weapon_part_materials() -> None:
    vc.ensure_materials()
    for name, spec in WEAPON_PART_PALETTE.items():
        mat = bpy.data.materials.get(name)
        if mat is None:
            mat = bpy.data.materials.new(name=name)
        mat.use_nodes = True
        nt = mat.node_tree
        nt.nodes.clear()
        out = nt.nodes.new("ShaderNodeOutputMaterial")
        bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
        nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
        bsdf.inputs["Base Color"].default_value = vc.srgb_hex_to_linear(spec["hex"])
        bsdf.inputs["Metallic"].default_value = float(spec["metallic"])
        bsdf.inputs["Roughness"].default_value = float(spec["roughness"])
        if "emission" in spec:
            bsdf.inputs["Emission Color"].default_value = vc.srgb_hex_to_linear(spec["emission"])
            bsdf.inputs["Emission Strength"].default_value = float(spec.get("emission_strength", 1.0))


def _make_socket(name: str, socket_tag: str, parent: bpy.types.Object, location: tuple[float, float, float]) -> bpy.types.Object:
    emp = vc.make_empty(name, parent=parent, location=location, display_size=0.06)
    emp["rtd.socket"] = socket_tag
    return emp


def _export_part(name: str, slot: str, root: bpy.types.Object, ground: bool) -> None:
    root["rtd.part_slot"] = slot
    glb_path = PARTS_DIR / f"{name}.glb"
    tris, bounds = vc.export_vehicle_glb(glb_path, root=root if ground else None)
    stats = bvw.bake_glb(glb_path)
    print(f"[weapon_part:{slot}:{name}] tris={tris} bounds={bounds} ao_min={stats['ao_min']:.2f} bytes={glb_path.stat().st_size}")


# ---------------------------------------------------------------------------
# 4 RECEIVERS (grounded at minY = 0, forward = -Y_blender = +Z_gltf)
# ---------------------------------------------------------------------------

def build_rx_salvage_frame() -> None:
    vc.reset_scene()
    ensure_weapon_part_materials()
    root = vc.make_empty("PartRoot")
    vc.make_tube_part("pintle_base", 0.16, 0.14, 0.06, segments=12, mat_name="gunmetal", parent=root)
    vc.make_box("cradle_yoke", (0.20, 0.24, 0.14), "gunmetal", parent=root, location=(0.0, 0.02, 0.12), bevel=0.006)
    vc.make_box("receiver_hull", (0.18, 0.44, 0.16), "mfg_primary", parent=root, location=(0.0, -0.02, 0.22), bevel=0.008)
    for side in (-1.0, 1.0):
        tag = "L" if side > 0 else "R"
        vc.make_box(f"cheek_plate_{tag}", (0.04, 0.30, 0.11), "mfg_accent", parent=root, location=(side * 0.105, -0.04, 0.23), bevel=0.005)
        vc.make_tube_part(f"rear_grip_{tag}", 0.013, 0.013, 0.11, segments=8, mat_name="rubber_dark", parent=root, location=(side * 0.065, 0.22, 0.18))
    vc.make_box("status_lamp", (0.06, 0.08, 0.03), "mfg_glow", parent=root, location=(0.0, 0.06, 0.31), bevel=0.003)
    _make_socket("socket.barrel", "barrel", root, (0.0, -0.24, 0.22))
    _make_socket("socket.feed", "feed", root, (0.125, 0.02, 0.22))
    _export_part("rx_salvage_frame", "receiver", root, ground=True)


def build_rx_korrathi_cradle() -> None:
    vc.reset_scene()
    ensure_weapon_part_materials()
    root = vc.make_empty("PartRoot")
    vc.make_tube_part("turret_collar", 0.24, 0.21, 0.07, segments=8, smooth=False, mat_name="gunmetal", parent=root)
    vc.make_box("armored_breech", (0.30, 0.48, 0.22), "mfg_primary", parent=root, location=(0.0, 0.0, 0.18), bevel=0.012)
    vc.make_box("brow_visor", (0.26, 0.34, 0.06), "mfg_accent", parent=root, location=(0.0, -0.06, 0.31), bevel=0.006)
    for side in (-1.0, 1.0):
        tag = "L" if side > 0 else "R"
        vc.make_tube_part(f"recoil_piston_{tag}", 0.028, 0.028, 0.34, segments=10, mat_name="copper_rad", parent=root, location=(side * 0.11, 0.16, 0.22), rotation_deg=(90.0, 0.0, 0.0))
        vc.make_box(f"side_rib_{tag}", (0.045, 0.28, 0.12), "gunmetal", parent=root, location=(side * 0.165, -0.02, 0.18), bevel=0.005)
    vc.make_box("charge_strip", (0.14, 0.18, 0.025), "mfg_glow", parent=root, location=(0.0, -0.10, 0.345), bevel=0.003)
    _make_socket("socket.barrel", "barrel", root, (0.0, -0.24, 0.20))
    _make_socket("socket.feed", "feed", root, (0.185, 0.02, 0.19))
    _export_part("rx_korrathi_cradle", "receiver", root, ground=True)


def build_rx_auralian_prism() -> None:
    vc.reset_scene()
    ensure_weapon_part_materials()
    root = vc.make_empty("PartRoot")
    vc.make_tube_part("gimbal_base", 0.21, 0.17, 0.075, segments=16, mat_name="mfg_accent", parent=root)
    vc.make_box("condenser_shroud", (0.24, 0.50, 0.20), "mfg_primary", parent=root, location=(0.0, 0.0, 0.175), bevel=0.015)
    vc.make_box("dorsal_crest", (0.09, 0.40, 0.075), "mfg_accent", parent=root, location=(0.0, 0.02, 0.30), bevel=0.008)
    vc.make_box("optic_spine", (0.036, 0.32, 0.032), "mfg_glow", parent=root, location=(0.0, 0.0, 0.345), bevel=0.004)
    for side in (-1.0, 1.0):
        tag = "L" if side > 0 else "R"
        vc.make_box(f"side_vent_{tag}", (0.03, 0.26, 0.06), "mfg_glow", parent=root, location=(side * 0.125, -0.02, 0.18), bevel=0.003)
    _make_socket("socket.barrel", "barrel", root, (0.0, -0.25, 0.19))
    _make_socket("socket.feed", "feed", root, (0.135, 0.02, 0.18))
    _export_part("rx_auralian_prism", "receiver", root, ground=True)


def build_rx_vex_pod_rack() -> None:
    vc.reset_scene()
    ensure_weapon_part_materials()
    root = vc.make_empty("PartRoot")
    vc.make_tube_part("hex_pedestal", 0.22, 0.20, 0.065, segments=6, smooth=False, mat_name="gunmetal", parent=root)
    vc.make_box("turret_core", (0.28, 0.42, 0.20), "mfg_primary", parent=root, location=(0.0, 0.02, 0.165), bevel=0.012)
    vc.make_box("sensor_cowl", (0.22, 0.24, 0.09), "mfg_accent", parent=root, location=(0.0, -0.06, 0.295), bevel=0.008)
    for idx, ox in enumerate((-0.065, 0.0, 0.065)):
        vc.make_tube_part(f"seeker_eye_{idx}", 0.022, 0.022, 0.05, segments=10, mat_name="mfg_glow", parent=root, location=(ox, -0.17, 0.30), rotation_deg=(90.0, 0.0, 0.0))
    for side in (-1.0, 1.0):
        vc.make_box(f"wing_cheek_{'L' if side > 0 else 'R'}", (0.05, 0.32, 0.12), "gunmetal", parent=root, location=(side * 0.16, 0.02, 0.17), rotation_deg=(0.0, 12.0 * side, 0.0), bevel=0.005)
    _make_socket("socket.barrel", "barrel", root, (0.0, -0.19, 0.18))
    _make_socket("socket.feed", "feed", root, (0.18, 0.02, 0.17))
    _export_part("rx_vex_pod_rack", "receiver", root, ground=True)


# ---------------------------------------------------------------------------
# 4 BARRELS (origin = rear breech at (0,0,0), forward = -Y_blender = +Z_gltf)
# ---------------------------------------------------------------------------

def build_brl_autocannon() -> None:
    vc.reset_scene()
    ensure_weapon_part_materials()
    root = vc.make_empty("PartRoot")
    vc.make_box("breech_collar", (0.18, 0.12, 0.13), "gunmetal", parent=root, location=(0.0, -0.06, 0.0), bevel=0.006)
    for side in (-1.0, 1.0):
        tag = "L" if side > 0 else "R"
        vc.make_tube_part(f"jacket_{tag}", 0.036, 0.032, 0.38, segments=10, mat_name="mfg_primary", parent=root, location=(side * 0.048, 0.0, 0.0), rotation_deg=(90.0, 0.0, 0.0))
        vc.make_tube_part(f"barrel_{tag}", 0.019, 0.019, 0.58, segments=10, mat_name="gunmetal", parent=root, location=(side * 0.048, 0.0, 0.0), rotation_deg=(90.0, 0.0, 0.0))
    vc.make_box("clamp_band_a", (0.15, 0.04, 0.09), "mfg_accent", parent=root, location=(0.0, -0.22, 0.0), bevel=0.004)
    vc.make_box("clamp_band_b", (0.14, 0.04, 0.08), "mfg_accent", parent=root, location=(0.0, -0.44, 0.0), bevel=0.004)
    _make_socket("socket.muzzle", "muzzle", root, (0.0, -0.58, 0.0))
    _export_part("brl_autocannon", "barrel", root, ground=False)


def build_brl_sabot_rail() -> None:
    vc.reset_scene()
    ensure_weapon_part_materials()
    root = vc.make_empty("PartRoot")
    vc.make_box("rail_breech", (0.20, 0.14, 0.15), "mfg_primary", parent=root, location=(0.0, -0.07, 0.0), bevel=0.008)
    for side in (-1.0, 1.0):
        tag = "L" if side > 0 else "R"
        vc.make_box(f"rail_bar_{tag}", (0.035, 0.68, 0.075), "gunmetal", parent=root, location=(side * 0.052, -0.34, 0.0), bevel=0.004)
        vc.make_box(f"rail_glow_{tag}", (0.014, 0.56, 0.025), "mfg_glow", parent=root, location=(side * 0.028, -0.37, 0.0), bevel=0.002)
    vc.make_box("rail_spine", (0.08, 0.58, 0.035), "mfg_accent", parent=root, location=(0.0, -0.36, 0.055), bevel=0.004)
    for idx, dy in enumerate((-0.20, -0.38, -0.54)):
        vc.make_box(f"coil_yoke_{idx}", (0.15, 0.045, 0.11), "copper_rad", parent=root, location=(0.0, dy, 0.0), bevel=0.004)
    _make_socket("socket.muzzle", "muzzle", root, (0.0, -0.68, 0.0))
    _export_part("brl_sabot_rail", "barrel", root, ground=False)


def build_brl_prism_lance() -> None:
    vc.reset_scene()
    ensure_weapon_part_materials()
    root = vc.make_empty("PartRoot")
    vc.make_tube_part("emitter_collar", 0.085, 0.070, 0.14, segments=14, mat_name="mfg_accent", parent=root, location=(0.0, 0.0, 0.0), rotation_deg=(90.0, 0.0, 0.0))
    vc.make_tube_part("lance_core", 0.048, 0.028, 0.66, segments=12, mat_name="mfg_primary", parent=root, location=(0.0, 0.0, 0.0), rotation_deg=(90.0, 0.0, 0.0))
    vc.make_box("focus_vane", (0.028, 0.52, 0.055), "mfg_accent", parent=root, location=(0.0, -0.32, 0.058), bevel=0.004)
    for idx, dy in enumerate((-0.22, -0.39, -0.56)):
        r = 0.068 - idx * 0.007
        vc.make_tube_part(f"condenser_ring_{idx}", r, r, 0.038, segments=14, mat_name="mfg_glow", parent=root, location=(0.0, dy, 0.0), rotation_deg=(90.0, 0.0, 0.0))
    _make_socket("socket.muzzle", "muzzle", root, (0.0, -0.66, 0.0))
    _export_part("brl_prism_lance", "barrel", root, ground=False)


def build_brl_missile_tube() -> None:
    vc.reset_scene()
    ensure_weapon_part_materials()
    root = vc.make_empty("PartRoot")
    vc.make_box("launch_shroud", (0.24, 0.44, 0.22), "mfg_primary", parent=root, location=(0.0, -0.22, 0.0), bevel=0.012)
    vc.make_box("front_flare_lip", (0.265, 0.06, 0.245), "mfg_accent", parent=root, location=(0.0, -0.45, 0.0), bevel=0.006)
    for ix in (-0.055, 0.055):
        for iz in (-0.050, 0.050):
            vc.make_tube_part(f"cell_{ix:+.2f}_{iz:+.2f}", 0.038, 0.038, 0.49, segments=10, mat_name="gunmetal", parent=root, location=(ix, 0.0, iz), rotation_deg=(90.0, 0.0, 0.0))
    vc.make_box("arm_led_bar", (0.16, 0.04, 0.025), "mfg_glow", parent=root, location=(0.0, -0.40, 0.12), bevel=0.003)
    _make_socket("socket.muzzle", "muzzle", root, (0.0, -0.48, 0.0))
    _export_part("brl_missile_tube", "barrel", root, ground=False)


# ---------------------------------------------------------------------------
# 4 FEEDS (origin = inboard mount flange at (0,0,0), body extends +X)
# ---------------------------------------------------------------------------

def build_fd_belt_drum() -> None:
    vc.reset_scene()
    ensure_weapon_part_materials()
    root = vc.make_empty("PartRoot")
    vc.make_box("mount_bracket", (0.06, 0.14, 0.12), "gunmetal", parent=root, location=(0.03, 0.0, 0.0), bevel=0.004)
    vc.make_tube_part("ammo_drum", 0.12, 0.12, 0.15, segments=14, mat_name="mfg_primary", parent=root, location=(0.06, 0.0, 0.0), rotation_deg=(0.0, 90.0, 0.0))
    vc.make_box("feed_chute", (0.10, 0.10, 0.06), "mfg_accent", parent=root, location=(0.07, -0.02, 0.12), bevel=0.004)
    vc.make_box("belt_latch", (0.04, 0.08, 0.08), "rubber_dark", parent=root, location=(0.21, 0.0, 0.0), bevel=0.003)
    _export_part("fd_belt_drum", "feed", root, ground=False)


def build_fd_rotary_loader() -> None:
    vc.reset_scene()
    ensure_weapon_part_materials()
    root = vc.make_empty("PartRoot")
    vc.make_box("drive_housing", (0.07, 0.16, 0.16), "gunmetal", parent=root, location=(0.035, 0.0, 0.0), bevel=0.005)
    for i in range(6):
        ang = i * (math.tau / 6.0)
        cy = math.cos(ang) * 0.078
        cz = math.sin(ang) * 0.078
        vc.make_tube_part(f"carousel_{i}", 0.034, 0.034, 0.16, segments=8, mat_name="mfg_primary", parent=root, location=(0.06, cy, cz), rotation_deg=(0.0, 90.0, 0.0))
    vc.make_tube_part("hub_cap", 0.055, 0.045, 0.04, segments=12, mat_name="mfg_accent", parent=root, location=(0.22, 0.0, 0.0), rotation_deg=(0.0, 90.0, 0.0))
    vc.make_tube_part("spin_ring", 0.062, 0.062, 0.02, segments=12, mat_name="mfg_glow", parent=root, location=(0.21, 0.0, 0.0), rotation_deg=(0.0, 90.0, 0.0))
    _export_part("fd_rotary_loader", "feed", root, ground=False)


def build_fd_capacitor_bank() -> None:
    vc.reset_scene()
    ensure_weapon_part_materials()
    root = vc.make_empty("PartRoot")
    vc.make_box("cap_rail", (0.06, 0.24, 0.14), "gunmetal", parent=root, location=(0.03, 0.0, 0.0), bevel=0.005)
    vc.make_kit_part(
        "cap_fins",
        "mechanical",
        "radiator_stack",
        {"fins": 7, "fin_w": 0.15, "fin_h": 0.16, "fin_t": 0.007, "pitch": 0.026, "segments": 8},
        mat_name="copper_rad",
        parent=root,
        location=(0.135, -0.08, 0.0),
        rotation_deg=(-90.0, 0.0, 0.0),
    )
    vc.make_box("cap_end_plate", (0.04, 0.22, 0.16), "mfg_primary", parent=root, location=(0.22, 0.0, 0.0), bevel=0.005)
    vc.make_box("busbar_glow", (0.05, 0.20, 0.03), "mfg_glow", parent=root, location=(0.135, 0.0, 0.095), bevel=0.003)
    vc.make_box("trim_bar", (0.05, 0.20, 0.03), "mfg_accent", parent=root, location=(0.135, 0.0, -0.095), bevel=0.003)
    _export_part("fd_capacitor_bank", "feed", root, ground=False)


def build_fd_swarm_magazine() -> None:
    vc.reset_scene()
    ensure_weapon_part_materials()
    root = vc.make_empty("PartRoot")
    vc.make_box("swarm_mount", (0.05, 0.18, 0.14), "gunmetal", parent=root, location=(0.025, 0.0, 0.0), bevel=0.004)
    vc.make_box("honeycomb_box", (0.16, 0.26, 0.18), "mfg_primary", parent=root, location=(0.12, 0.0, 0.0), bevel=0.008)
    vc.make_box("swarm_latch", (0.12, 0.08, 0.20), "mfg_accent", parent=root, location=(0.12, -0.08, 0.0), bevel=0.004)
    for row in (-0.042, 0.042):
        for col in (-0.06, 0.0, 0.06):
            vc.make_tube_part(f"cell_{row:+.2f}_{col:+.2f}", 0.022, 0.022, 0.04, segments=6, smooth=False, mat_name="gunmetal", parent=root, location=(0.12, -0.14, row) if col == 0 else (0.12 + col * 0.4, -0.14, row), rotation_deg=(90.0, 0.0, 0.0))
    vc.make_box("telemetry_bar", (0.03, 0.18, 0.03), "mfg_glow", parent=root, location=(0.205, 0.0, 0.06), bevel=0.002)
    _export_part("fd_swarm_magazine", "feed", root, ground=False)


# ---------------------------------------------------------------------------
# 4 MUZZLES (origin = rear collar at (0,0,0), forward = -Y_blender = +Z_gltf)
# ---------------------------------------------------------------------------

def build_mz_slotted_brake() -> None:
    vc.reset_scene()
    ensure_weapon_part_materials()
    root = vc.make_empty("PartRoot")
    vc.make_tube_part("brake_collar", 0.062, 0.058, 0.05, segments=12, mat_name="gunmetal", parent=root, location=(0.0, 0.0, 0.0), rotation_deg=(90.0, 0.0, 0.0))
    vc.make_box("brake_body", (0.15, 0.16, 0.095), "mfg_primary", parent=root, location=(0.0, -0.11, 0.0), bevel=0.006)
    for dy in (-0.075, -0.125, -0.17):
        vc.make_box(f"baffle_{dy:.3f}", (0.175, 0.022, 0.105), "mfg_accent", parent=root, location=(0.0, dy, 0.0), bevel=0.003)
    vc.make_tube_part("bore_sleeve", 0.034, 0.034, 0.21, segments=10, mat_name="gunmetal", parent=root, location=(0.0, 0.0, 0.0), rotation_deg=(90.0, 0.0, 0.0))
    _make_socket("muzzle_tip", "muzzle_tip", root, (0.0, -0.21, 0.0))
    _export_part("mz_slotted_brake", "muzzle", root, ground=False)


def build_mz_mirv_warhead() -> None:
    vc.reset_scene()
    ensure_weapon_part_materials()
    root = vc.make_empty("PartRoot")
    profile = [
        [0.068, 0.0],
        [0.088, 0.05],
        [0.088, 0.13],
        [0.054, 0.21],
        [0.018, 0.25],
        [0.0, 0.25],
    ]
    vc.make_lathe_part("warhead_cone", profile, segments=8, loop=False, smooth=False, mat_name="mfg_primary", parent=root, location=(0.0, 0.0, 0.0), rotation_deg=(90.0, 0.0, 0.0))
    vc.make_tube_part("arm_ring", 0.091, 0.091, 0.032, segments=12, mat_name="mfg_glow", parent=root, location=(0.0, -0.07, 0.0), rotation_deg=(90.0, 0.0, 0.0))
    for i in range(4):
        ang = i * 90.0 + 45.0
        vc.make_box(f"strake_{i}", (0.018, 0.12, 0.045), "mfg_accent", parent=root, location=(math.cos(math.radians(ang)) * 0.082, -0.08, math.sin(math.radians(ang)) * 0.082), rotation_deg=(0.0, ang, 0.0), bevel=0.002)
    _make_socket("muzzle_tip", "muzzle_tip", root, (0.0, -0.25, 0.0))
    _export_part("mz_mirv_warhead", "muzzle", root, ground=False)


def build_mz_loiter_aero_fin() -> None:
    vc.reset_scene()
    ensure_weapon_part_materials()
    root = vc.make_empty("PartRoot")
    # Sleek deployable drone fuselage + swept delta wings + twin V-tail + glowing sensor eye
    vc.make_tube_part("drone_fuselage", 0.060, 0.036, 0.26, segments=12, mat_name="mfg_primary", parent=root, location=(0.0, 0.0, 0.0), rotation_deg=(90.0, 0.0, 0.0))
    vc.make_box("sensor_nose", (0.072, 0.06, 0.052), "mfg_glow", parent=root, location=(0.0, -0.24, 0.0), bevel=0.005)
    for side in (-1.0, 1.0):
        tag = "L" if side > 0 else "R"
        vc.make_box(f"delta_wing_{tag}", (0.20, 0.13, 0.018), "mfg_accent", parent=root, location=(side * 0.125, -0.10, 0.0), rotation_deg=(0.0, 0.0, -24.0 * side), bevel=0.003)
        vc.make_box(f"v_tail_{tag}", (0.018, 0.08, 0.085), "mfg_primary", parent=root, location=(side * 0.055, -0.04, 0.052), rotation_deg=(0.0, 28.0 * side, 0.0), bevel=0.002)
    _make_socket("muzzle_tip", "muzzle_tip", root, (0.0, -0.28, 0.0))
    _export_part("mz_loiter_aero_fin", "muzzle", root, ground=False)


def build_mz_plasma_diffuser() -> None:
    vc.reset_scene()
    ensure_weapon_part_materials()
    root = vc.make_empty("PartRoot")
    vc.make_tube_part("choke_collar", 0.068, 0.062, 0.06, segments=6, smooth=False, mat_name="gunmetal", parent=root, location=(0.0, 0.0, 0.0), rotation_deg=(90.0, 0.0, 0.0))
    vc.make_tube_part("containment_ring", 0.078, 0.078, 0.04, segments=14, mat_name="mfg_glow", parent=root, location=(0.0, -0.08, 0.0), rotation_deg=(90.0, 0.0, 0.0))
    for i in range(3):
        ang = i * 120.0 + 90.0
        rad = math.radians(ang)
        px = math.cos(rad) * 0.068
        pz = math.sin(rad) * 0.068
        vc.make_box(f"copper_prong_{i}", (0.024, 0.19, 0.036), "copper_rad", parent=root, location=(px, -0.145, pz), rotation_deg=(0.0, ang, 0.0), bevel=0.003)
        vc.make_box(f"guard_fin_{i}", (0.020, 0.10, 0.046), "mfg_accent", parent=root, location=(px * 1.18, -0.07, pz * 1.18), rotation_deg=(0.0, ang, 0.0), bevel=0.002)
    _make_socket("muzzle_tip", "muzzle_tip", root, (0.0, -0.24, 0.0))
    _export_part("mz_plasma_diffuser", "muzzle", root, ground=False)


def build_all_weapon_parts() -> None:
    PARTS_DIR.mkdir(parents=True, exist_ok=True)
    # 4 Receivers
    build_rx_salvage_frame()
    build_rx_korrathi_cradle()
    build_rx_auralian_prism()
    build_rx_vex_pod_rack()
    # 4 Barrels
    build_brl_autocannon()
    build_brl_sabot_rail()
    build_brl_prism_lance()
    build_brl_missile_tube()
    # 4 Feeds
    build_fd_belt_drum()
    build_fd_rotary_loader()
    build_fd_capacitor_bank()
    build_fd_swarm_magazine()
    # 4 Muzzles
    build_mz_slotted_brake()
    build_mz_mirv_warhead()
    build_mz_loiter_aero_fin()
    build_mz_plasma_diffuser()


if __name__ == "__main__":
    build_all_weapon_parts()
