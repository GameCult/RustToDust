"""Retrofit Brokkr kit-built mechs for Rust to Dust:
- Strip built-in weapon loadouts and studio backdrop/rig helpers (read-only on source .blend/.json).
- Normalize procedural Brokkr shaders to clean glTF 2.0 Principled BSDF PBR materials.
- Apply skinning-preserving / silhouette-preserving LOD decimation (target ~26k-32k tris).
- Reorient from Brokkr (+Y forward, -X left) to RTD (+Z forward glTF / -Y Blender, +X left), grounded at minY = 0.
- Attach visible exterior hardpoint collars/bays (`add_hardpoint_slot`) and joint tags (`tag_joint`).
- Emit `<mech>.glb`, `manifest.json` (including `mechanisms` when model JSON has rams/scissors/struts), and 4-panel preview PNG.

Adding a future Brokkr mech (e.g. `bastion`, `seraph`): add a `MechRetrofitSpec` entry in `SPECS`.
"""
from __future__ import annotations

import argparse
import json
import math
import sys
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

import bmesh
import bpy
from mathutils import Euler, Matrix, Vector
from mathutils.bvhtree import BVHTree

sys.path.insert(0, str(Path(__file__).resolve().parent))
import vehicle_common as vc  # noqa: E402


@dataclass(frozen=True)
class HardpointMount:
    hp_id: str
    kind: str
    x: int
    y: int
    w: int
    h: int
    parent_name: str
    parent_bone: str | None
    world_pos: tuple[float, float, float]
    world_normal: tuple[float, float, float]
    size: tuple[float, float, float]


@dataclass(frozen=True)
class JointTagSpec:
    joint_id: str
    target_name: str
    parent_bone: str | None
    axis_gltf: tuple[float, float, float]
    min_val: float
    max_val: float


@dataclass(frozen=True)
class MechRetrofitSpec:
    mech_id: str
    name: str
    vehicle_class: str
    plane: str
    grid_width: int
    grid_height: int
    mask: tuple[str, ...]
    blend_path: Path
    model_json_path: Path | None
    target_mech_tris: int
    drop_collections: tuple[str, ...] = ()
    strip_prefixes: tuple[str, ...] = ()
    strip_vertex_groups: tuple[str, ...] = ()
    strip_islands: tuple[tuple[str, str, float], ...] = ()
    armature_name: str | None = None
    hardpoints: tuple[HardpointMount, ...] = ()
    joints: tuple[JointTagSpec, ...] = ()
    extra_notes: str = ""


SPECS: dict[str, MechRetrofitSpec] = {
    "breaker": MechRetrofitSpec(
        mech_id="breaker",
        name="Breaker",
        vehicle_class="Heavy Assault Biped",
        plane="Coronal",
        grid_width=5,
        grid_height=6,
        mask=(
            ".###.",
            "#####",
            "#####",
            "#####",
            ".#.#.",
            ".#.#.",
        ),
        blend_path=Path(r"F:\aeth-wt\fable-breaker-3\out\breaker\breaker_walk.blend"),
        model_json_path=None,
        target_mech_tris=32000,
        drop_collections=(),
        strip_prefixes=("Rig", "Cam", "Sun", "Back", "Bounce", "Ground", "Horizon", "CannonL", "CannonR"),
        strip_vertex_groups=(),
        armature_name=None,
        hardpoints=(
            HardpointMount("hp.weapon.arm_l", "weapon", 0, 1, 1, 2, "ForearmL", None, (-2.18, 0.45, 3.52), (-1.0, 0.0, 0.0), (0.54, 0.54, 0.11)),
            HardpointMount("hp.weapon.arm_r", "weapon", 4, 1, 1, 2, "ForearmR", None, (2.14, 0.65, 3.55), (1.0, 0.0, 0.0), (0.54, 0.54, 0.11)),
            HardpointMount("hp.weapon.shoulder_l", "weapon", 1, 0, 1, 1, "Core", None, (-1.48, 0.12, 5.99), (0.0, 0.0, 1.0), (0.72, 0.72, 0.12)),
            HardpointMount("hp.armor.torso", "armor", 2, 1, 1, 1, "Core", None, (0.0, 1.32, 5.05), (0.0, 0.82, 0.57), (1.02, 0.40, 0.11)),
            HardpointMount("hp.engine.chest", "engine", 2, 2, 1, 2, "Core", None, (0.0, 1.76, 4.48), (0.0, 1.0, 0.0), (0.78, 0.56, 0.13)),
            HardpointMount("hp.radiator.back_l", "radiator", 1, 1, 1, 1, "Core", None, (-1.50, -1.14, 5.22), (0.0, -1.0, 0.0), (0.68, 0.92, 0.12)),
            HardpointMount("hp.radiator.back_r", "radiator", 3, 1, 1, 1, "Core", None, (1.50, -1.14, 5.22), (0.0, -1.0, 0.0), (0.68, 0.92, 0.12)),
        ),
        joints=(
            JointTagSpec("joint.torso_yaw", "Core", None, (0.0, 1.0, 0.0), -90.0, 90.0),
            JointTagSpec("joint.arm_l_pitch", "ShoulderYokeL", None, (1.0, 0.0, 0.0), -45.0, 60.0),
            JointTagSpec("joint.arm_r_pitch", "ShoulderYokeR", None, (1.0, 0.0, 0.0), -45.0, 60.0),
        ),
    ),
    "paladin": MechRetrofitSpec(
        mech_id="paladin",
        name="Paladin",
        vehicle_class="Heavy Assault Biped",
        plane="Coronal",
        grid_width=6,
        grid_height=7,
        mask=(
            "..##..",
            ".####.",
            "######",
            "######",
            ".####.",
            ".#..#.",
            ".#..#.",
        ),
        blend_path=Path(r"F:\aeth-wt\fable-paladin-3\out\paladin\paladin.blend"),
        model_json_path=None,
        target_mech_tris=29000,
        strip_prefixes=("Rig", "Cam", "Sun", "Back", "Bounce", "Ground", "Horizon", "Battery.", "EW.", "EWLow.", "Gatling.", "Emitter."),
        hardpoints=(
            HardpointMount("hp.weapon.sh_l", "weapon", 1, 1, 1, 1, "Trunk", None, (-2.88, 0.35, 9.82), (0.0, 0.0, 1.0), (0.94, 0.94, 0.15)),
            HardpointMount("hp.armor.torso", "armor", 2, 1, 2, 1, "Trunk", None, (0.0, 1.80, 8.75), (0.0, 0.60, 0.80), (1.22, 0.40, 0.12)),
            HardpointMount("hp.weapon.sh_r", "weapon", 4, 1, 1, 1, "Trunk", None, (2.88, 0.35, 9.82), (0.0, 0.0, 1.0), (0.94, 0.94, 0.15)),
            HardpointMount("hp.weapon.arm_l", "weapon", 0, 2, 1, 2, "ArmL.Lower", None, (-3.44, 0.85, 5.75), (-1.0, 0.0, 0.0), (0.74, 0.74, 0.13)),
            HardpointMount("hp.engine.chest", "engine", 2, 2, 2, 2, "Trunk", None, (0.0, 2.22, 8.05), (0.0, 0.94, 0.34), (0.82, 0.54, 0.14)),
            HardpointMount("hp.weapon.arm_r", "weapon", 5, 2, 1, 2, "ArmR.Lower", None, (3.52, 1.05, 6.22), (1.0, 0.0, 0.0), (0.72, 0.72, 0.13)),
            HardpointMount("hp.radiator.back_l", "radiator", 1, 4, 1, 1, "Trunk", None, (-0.92, -1.44, 8.65), (0.0, -1.0, 0.0), (0.82, 1.35, 0.14)),
            HardpointMount("hp.armor.legs", "armor", 2, 4, 2, 1, "Pelvis", None, (0.0, 1.18, 5.55), (0.0, 1.0, 0.0), (0.95, 0.38, 0.11)),
            HardpointMount("hp.radiator.back_r", "radiator", 4, 4, 1, 1, "Trunk", None, (0.92, -1.44, 8.65), (0.0, -1.0, 0.0), (0.82, 1.35, 0.14)),
        ),
        joints=(
            JointTagSpec("joint.torso_yaw", "Trunk", None, (0.0, 1.0, 0.0), -90.0, 90.0),
            JointTagSpec("joint.arm_l_pitch", "ArmL.Upper", None, (1.0, 0.0, 0.0), -40.0, 70.0),
            JointTagSpec("joint.arm_r_pitch", "ArmR.Upper", None, (1.0, 0.0, 0.0), -40.0, 70.0),
        ),
    ),
    "raptor": MechRetrofitSpec(
        mech_id="raptor",
        name="Raptor",
        vehicle_class="Medium Theropod Biped",
        plane="Coronal",
        grid_width=5,
        grid_height=6,
        mask=(
            "..#..",
            ".###.",
            "#####",
            "#.#.#",
            ".#.#.",
            ".#.#.",
        ),
        blend_path=Path(r"F:\aeth-wt\fable-raptor-4\out\raptor\raptor.blend"),
        model_json_path=None,
        target_mech_tris=28000,
        strip_prefixes=("Rig", "Cam", "Sun", "Back", "Bounce", "Ground", "Horizon", "Bank0.", "Bank1.", "LaserL.", "LaserR."),
        hardpoints=(
            HardpointMount("hp.radiator.sh_l", "radiator", 1, 1, 1, 1, "_ROOT_", None, (-0.56, 0.05, 6.26), (-0.25, 0.0, 0.97), (0.64, 1.00, 0.12)),
            HardpointMount("hp.radiator.sh_r", "radiator", 3, 1, 1, 1, "_ROOT_", None, (0.56, 0.05, 6.26), (0.25, 0.0, 0.97), (0.64, 1.00, 0.12)),
            HardpointMount("hp.weapon.arm_l", "weapon", 0, 2, 1, 2, "ArmL.Fore", None, (-1.32, 2.14, 3.86), (-1.0, 0.0, 0.0), (0.48, 0.48, 0.11)),
            HardpointMount("hp.engine.chest", "engine", 2, 2, 1, 2, "_ROOT_", None, (0.0, -2.02, 6.78), (0.0, 0.0, 1.0), (0.82, 1.06, 0.14)),
            HardpointMount("hp.weapon.arm_r", "weapon", 4, 2, 1, 2, "ArmR.Fore", None, (1.32, 2.14, 3.86), (1.0, 0.0, 0.0), (0.48, 0.48, 0.11)),
        ),
        joints=(
            JointTagSpec("joint.arm_l_pitch", "ArmL.Upper", None, (1.0, 0.0, 0.0), -45.0, 45.0),
            JointTagSpec("joint.arm_r_pitch", "ArmR.Upper", None, (1.0, 0.0, 0.0), -45.0, 45.0),
        ),
    ),
    "manticore": MechRetrofitSpec(
        mech_id="manticore",
        name="Manticore",
        vehicle_class="Heavy Quadruped Scorpion",
        plane="Dorsal",
        grid_width=5,
        grid_height=5,
        mask=(
            "#####",
            ".###.",
            "#####",
            ".###.",
            "#.#.#",
        ),
        blend_path=Path(r"F:\aeth-wt\fable-manticore-3\out\manticore\manticore.blend"),
        model_json_path=None,
        target_mech_tris=28000,
        strip_prefixes=("Rig", "Cam", "Sun", "Back", "Bounce", "Ground", "Horizon", "Laser.light", "Launcher.", "ArmGunL.", "ArmGunR."),
        hardpoints=(
            HardpointMount("hp.weapon.chin", "weapon", 2, 0, 1, 1, "Hull", None, (0.0, 3.34, 1.38), (0.0, 0.94, -0.34), (0.64, 0.64, 0.12)),
            HardpointMount("hp.radiator.flank_l", "radiator", 1, 1, 1, 1, "Hull", None, (-1.18, -0.35, 2.76), (-0.22, 0.0, 0.97), (0.56, 0.98, 0.12)),
            HardpointMount("hp.engine.core", "engine", 2, 1, 1, 2, "Hull", None, (0.0, -0.25, 2.94), (0.0, 0.14, 0.99), (0.86, 1.20, 0.14)),
            HardpointMount("hp.radiator.flank_r", "radiator", 3, 1, 1, 1, "Hull", None, (1.18, -0.35, 2.76), (0.22, 0.0, 0.97), (0.56, 0.98, 0.12)),
            HardpointMount("hp.weapon.l", "weapon", 0, 2, 1, 1, "ArmL.Upper", None, (-0.96, 2.75, 0.72), (-0.65, 0.76, 0.0), (0.56, 0.56, 0.11)),
            HardpointMount("hp.weapon.r", "weapon", 4, 2, 1, 1, "ArmR.Upper", None, (0.96, 2.75, 0.72), (0.65, 0.76, 0.0), (0.56, 0.56, 0.11)),
            HardpointMount("hp.armor.prow", "armor", 2, 3, 1, 1, "Hull", None, (0.0, 3.14, 1.94), (0.0, 0.85, 0.53), (0.88, 0.34, 0.11)),
        ),
        joints=(
            JointTagSpec("joint.tail_yaw", "Tail.Coxa", None, (0.0, 1.0, 0.0), -75.0, 75.0),
            JointTagSpec("joint.tail_s1", "Tail.S1", None, (1.0, 0.0, 0.0), -60.0, 60.0),
            JointTagSpec("joint.tail_s2", "Tail.S2", None, (1.0, 0.0, 0.0), -75.0, 15.0),
            JointTagSpec("joint.tail_s3", "Tail.S3", None, (1.0, 0.0, 0.0), -80.0, 10.0),
            JointTagSpec("joint.tail_elev", "Tail.Elev", None, (1.0, 0.0, 0.0), -40.0, 30.0),
        ),
    ),
    "bastion": MechRetrofitSpec(
        mech_id="bastion",
        name="Bastion",
        vehicle_class="Heavy Siege Quadruped",
        plane="Dorsal",
        grid_width=6,
        grid_height=6,
        mask=(
            "..##..",
            ".####.",
            "######",
            "######",
            ".####.",
            ".#..#.",
        ),
        blend_path=Path(r"F:\aeth-wt\fable-bastion-2\out\bastion\bastion.blend"),
        model_json_path=None,
        target_mech_tris=32000,
        strip_prefixes=("Rig", "Cam", "Sun", "Back", "Bounce", "Ground", "Horizon", "Aim.Gun", "Gun.", "Magazine.", "Interceptor."),
        hardpoints=(
            HardpointMount("hp.armor.prow", "armor", 2, 0, 2, 1, "Trunk", None, (0.0, 5.16, 6.50), (0.0, 0.29, 0.96), (1.35, 0.42, 0.12)),
            HardpointMount("hp.weapon.turret_pd", "weapon", 1, 1, 1, 1, "Aim.Turret", None, (0.0, -1.80, 9.11), (0.0, 0.0, 1.0), (0.68, 0.68, 0.12)),
            HardpointMount("hp.weapon.turret_main", "weapon", 2, 1, 2, 2, "Aim.Turret", None, (0.0, 0.45, 9.07), (0.0, 0.03, 1.0), (1.30, 1.30, 0.16)),
            HardpointMount("hp.weapon.flank_l", "weapon", 0, 2, 1, 2, "Trunk", None, (-3.70, -0.22, 6.18), (-1.0, 0.0, 0.0), (0.85, 0.85, 0.14)),
            HardpointMount("hp.weapon.flank_r", "weapon", 5, 2, 1, 2, "Trunk", None, (3.70, -0.22, 6.18), (1.0, 0.0, 0.0), (0.85, 0.85, 0.14)),
            HardpointMount("hp.engine.core", "engine", 2, 3, 2, 2, "Trunk", None, (0.0, -5.70, 7.34), (0.0, 0.0, 1.0), (1.50, 1.35, 0.16)),
            HardpointMount("hp.radiator.rear_l", "radiator", 1, 4, 1, 2, "Trunk", None, (-2.55, -5.75, 7.38), (0.0, 0.0, 1.0), (0.98, 1.38, 0.14)),
            HardpointMount("hp.radiator.rear_r", "radiator", 4, 4, 1, 2, "Trunk", None, (2.55, -5.75, 7.38), (0.0, 0.0, 1.0), (0.98, 1.38, 0.14)),
        ),
        joints=(
            JointTagSpec("joint.turret_yaw", "Aim.Turret", None, (0.0, 1.0, 0.0), -180.0, 180.0),
        ),
    ),
    "spectre": MechRetrofitSpec(
        mech_id="spectre",
        name="Spectre",
        vehicle_class="Medium Recon/Skirmisher Biped",
        plane="Coronal",
        grid_width=5,
        grid_height=6,
        mask=(
            ".#...",
            ".###.",
            "#####",
            "#####",
            ".#.#.",
            ".#.#.",
        ),
        blend_path=Path(r"F:\aeth-wt\fable-spectre-3\out\spectre\spectre.blend"),
        model_json_path=None,
        target_mech_tris=27000,
        strip_prefixes=("Rig", "Cam", "Sun", "Back", "Bounce", "Ground", "Horizon", "Rack.", "RackTail.", "GunL.lamp", "GunR.lamp", "GunR.glass"),
        strip_islands=(
            ("GunL.gunmetal", "max_y>", 2.0),
            ("GunR.gunmetal", "max_y>", 3.15),
            ("GunR.khaki", "max_y>", 3.15),
        ),
        hardpoints=(
            HardpointMount("hp.weapon.shoulder_l", "weapon", 1, 0, 1, 1, "Waist", None, (-2.22, 0.15, 7.48), (-0.17, 0.23, 0.96), (0.78, 0.78, 0.13)),
            HardpointMount("hp.armor.torso", "armor", 2, 1, 1, 1, "Waist", None, (0.0, 3.10, 5.68), (0.0, 0.11, -0.99), (0.74, 0.28, 0.10)),
            HardpointMount("hp.weapon.arm_l", "weapon", 0, 2, 1, 2, "ShoulderL", None, (-2.81, 1.75, 5.15), (-1.0, 0.0, 0.0), (0.52, 0.52, 0.11)),
            HardpointMount("hp.radiator.back_l", "radiator", 1, 2, 1, 1, "Waist", None, (-2.20, -0.79, 7.00), (0.0, -1.0, 0.0), (0.76, 0.96, 0.12)),
            HardpointMount("hp.engine.core", "engine", 2, 2, 1, 2, "Waist", None, (0.0, -2.30, 7.00), (0.0, -1.0, 0.0), (0.86, 1.18, 0.14)),
            HardpointMount("hp.radiator.back_r", "radiator", 3, 2, 1, 1, "Waist", None, (2.20, -0.79, 7.00), (0.0, -1.0, 0.0), (0.76, 0.96, 0.12)),
            HardpointMount("hp.weapon.arm_r", "weapon", 4, 2, 1, 2, "ShoulderR", None, (2.66, 1.75, 5.05), (1.0, 0.0, 0.0), (0.52, 0.52, 0.11)),
        ),
        joints=(
            JointTagSpec("joint.torso_yaw", "Waist", None, (0.0, 1.0, 0.0), -90.0, 90.0),
            JointTagSpec("joint.arm_l_pitch", "ShoulderL", None, (1.0, 0.0, 0.0), -45.0, 60.0),
            JointTagSpec("joint.arm_r_pitch", "ShoulderR", None, (1.0, 0.0, 0.0), -45.0, 60.0),
        ),
    ),
    "kestrel": MechRetrofitSpec(
        mech_id="kestrel",
        name="Kestrel",
        vehicle_class="Light Scout Biped",
        plane="Coronal",
        grid_width=5,
        grid_height=5,
        mask=(
            "..#..",
            ".###.",
            ".####",
            ".####",
            ".#.#.",
        ),
        blend_path=Path(r"F:\aeth-wt\fable-kestrel-2\out\kestrel\kestrel.blend"),
        model_json_path=None,
        target_mech_tris=27000,
        strip_prefixes=("Rig", "Cam", "Sun", "Back", "Bounce", "Ground", "Horizon", "WeaponArm.accent_yellow"),
        strip_islands=(
            ("WeaponArm.gunmetal", "max_y>", 2.30),
        ),
        hardpoints=(
            HardpointMount("hp.weapon.dorsal", "weapon", 2, 0, 1, 1, "Torso.pose", None, (0.0, 0.23, 9.25), (0.0, 0.38, 0.92), (0.56, 0.56, 0.11)),
            HardpointMount("hp.armor.chest", "armor", 2, 1, 1, 1, "Torso.pose", None, (0.0, 2.28, 6.87), (0.0, 0.88, -0.47), (0.72, 0.32, 0.10)),
            HardpointMount("hp.radiator.back", "radiator", 1, 2, 1, 1, "Torso.pose", None, (-1.02, -1.86, 8.35), (0.0, -0.97, 0.26), (0.58, 0.78, 0.11)),
            HardpointMount("hp.engine.core", "engine", 2, 2, 1, 2, "Torso.pose", None, (0.0, -1.72, 8.20), (0.0, -0.93, 0.36), (0.76, 1.02, 0.13)),
            HardpointMount("hp.weapon.arm_r", "weapon", 4, 2, 1, 2, "ArmR", None, (2.29, 1.15, 5.95), (1.0, 0.0, 0.0), (0.46, 0.46, 0.10)),
        ),
        joints=(
            JointTagSpec("joint.torso_yaw", "Torso.pose", None, (0.0, 1.0, 0.0), -90.0, 90.0),
            JointTagSpec("joint.arm_l_pitch", "ArmL", None, (1.0, 0.0, 0.0), -45.0, 60.0),
            JointTagSpec("joint.arm_r_pitch", "ArmR", None, (1.0, 0.0, 0.0), -45.0, 60.0),
        ),
    ),
}


def _should_strip(name: str, prefixes: tuple[str, ...]) -> bool:
    return any(name == p or name.startswith(p) or name.startswith(p.rstrip(".")) and name == p.rstrip(".") for p in prefixes)


def _remove_object_recursive(obj: bpy.types.Object) -> None:
    for ch in list(obj.children):
        _remove_object_recursive(ch)
    if obj.name in bpy.data.objects:
        bpy.data.objects.remove(obj, do_unlink=True)


def _strip_scene_objects(spec: MechRetrofitSpec) -> list[str]:
    stripped: list[str] = []

    # 1. Drop excluded build collections (e.g. breaker.build)
    for col_name in spec.drop_collections:
        col = bpy.data.collections.get(col_name)
        if col is not None:
            for obj_name in [o.name for o in col.objects]:
                stripped.append(obj_name)
                obj = bpy.data.objects.get(obj_name)
                if obj is not None:
                    bpy.data.objects.remove(obj, do_unlink=True)
            bpy.data.collections.remove(col)

    # 2. Strip matching prefixes, studio lights/cameras/fonts, and hidden boolean cutters
    for obj_name in [o.name for o in bpy.data.objects]:
        obj = bpy.data.objects.get(obj_name)
        if obj is None:
            continue
        if obj.type in ("LIGHT", "CAMERA", "FONT"):
            stripped.append(obj_name)
            bpy.data.objects.remove(obj, do_unlink=True)
            continue
        is_skeleton_pivot = obj.get("kit_part") in ("bone", "trunk")
        if not is_skeleton_pivot and (obj.hide_viewport or obj.hide_render or obj.display_type in ("WIRE", "BOUNDS")):
            stripped.append(obj_name)
            bpy.data.objects.remove(obj, do_unlink=True)
            continue
        if _should_strip(obj_name, spec.strip_prefixes):
            stripped.append(obj_name)
            _remove_object_recursive(obj)
            continue
        if not spec.armature_name and ".bolts" in obj_name:
            stripped.append(obj_name)
            bpy.data.objects.remove(obj, do_unlink=True)

    return sorted(set(stripped))


def _strip_vertex_groups_from_mesh(obj: bpy.types.Object, vg_names: tuple[str, ...]) -> int:
    if not vg_names or obj.type != "MESH":
        return 0
    target_indices = {
        obj.vertex_groups[name].index
        for name in vg_names
        if name in obj.vertex_groups
    }
    if not target_indices:
        return 0
    bm = bmesh.new()
    bm.from_mesh(obj.data)
    dlayer = bm.verts.layers.deform.active
    removed_verts = 0
    if dlayer is not None:
        to_delete = []
        for v in bm.verts:
            dw = v[dlayer]
            if any(dw.get(idx, 0.0) > 0.5 for idx in target_indices):
                to_delete.append(v)
        removed_verts = len(to_delete)
        if to_delete:
            bmesh.ops.delete(bm, geom=to_delete, context="VERTS")
    bm.to_mesh(obj.data)
    bm.free()
    obj.data.validate(verbose=False)
    obj.data.update()
    return removed_verts


def _strip_mesh_islands(strip_islands: tuple[tuple[str, str, float], ...]) -> dict[str, int]:
    """Remove disconnected mesh islands matching world-space predicates (e.g. protruding gun barrels)."""
    removed: dict[str, int] = {}
    for obj_name, op, thresh in strip_islands:
        obj = bpy.data.objects.get(obj_name)
        if obj is None or obj.type != "MESH" or obj.data is None:
            continue
        bm = bmesh.new()
        bm.from_mesh(obj.data)
        bm.verts.ensure_lookup_table()
        mw = obj.matrix_world
        visited: set[int] = set()
        del_verts: list[bmesh.types.BMVert] = []
        for v in bm.verts:
            if v.index in visited:
                continue
            comp: list[bmesh.types.BMVert] = []
            stack = [v]
            visited.add(v.index)
            while stack:
                cur = stack.pop()
                comp.append(cur)
                for e in cur.link_edges:
                    ov = e.other_vert(cur)
                    if ov.index not in visited:
                        visited.add(ov.index)
                        stack.append(ov)
            pts = [mw @ c.co for c in comp]
            hit = False
            if op == "max_y>":
                hit = max(p.y for p in pts) > thresh
            elif op == "min_y<":
                hit = min(p.y for p in pts) < thresh
            elif op == "max_z>":
                hit = max(p.z for p in pts) > thresh
            if hit:
                del_verts.extend(comp)
        if del_verts:
            bmesh.ops.delete(bm, geom=del_verts, context="VERTS")
            bm.to_mesh(obj.data)
            obj.data.validate(verbose=False)
            obj.data.update()
            removed[obj_name] = len(del_verts)
        bm.free()
    return removed


def _assemble_kestrel_hierarchy() -> None:
    """Group Kestrel's flat root parts under Pelvis, Torso.pose, ArmL, and ArmR pivots."""
    torso_pose = bpy.data.objects.get("Torso.pose")
    if torso_pose is None:
        return

    def reparent_keep_world(obj: bpy.types.Object, parent: bpy.types.Object) -> None:
        mw = obj.matrix_world.copy()
        obj.parent = parent
        obj.matrix_parent_inverse = Matrix.Identity(4)
        obj.matrix_local = parent.matrix_world.inverted() @ mw

    pelvis = vc.make_empty("Pelvis", parent=None, location=(0.0, 0.0, 0.0))
    arm_l = vc.make_empty("ArmL", parent=torso_pose, location=(-1.62, 0.65, 1.50))
    arm_r = vc.make_empty("ArmR", parent=torso_pose, location=(1.62, 0.65, 1.50))
    bpy.context.view_layer.update()

    for obj in list(bpy.data.objects):
        if obj in (pelvis, torso_pose, arm_l, arm_r):
            continue
        name = obj.name
        if obj.parent is None and (
            name.startswith("Pelvis.")
            or name.startswith("LegJoints")
            or name.startswith("Thigh")
            or name.startswith("Shin")
            or name.startswith("Ankle")
            or name.startswith("Foot")
        ):
            reparent_keep_world(obj, pelvis)
        elif obj.parent is None and (name.startswith("Neck.") or name.startswith("Shoulder")):
            reparent_keep_world(obj, torso_pose)
        elif name.startswith("UpperArmL.") or name.startswith("ElbowL.") or name.startswith("ForearmL.") or name.startswith("HandL."):
            reparent_keep_world(obj, arm_l)
        elif name.startswith("UpperArmR.") or name.startswith("ElbowR.") or name.startswith("WeaponArm."):
            reparent_keep_world(obj, arm_r)
    bpy.context.view_layer.update()


def _apply_existing_modifiers() -> None:
    """Drop BEVEL (which causes decimate spikes) and bake SOLIDIFY/BOOLEAN before stripping cutters."""
    for obj_name in [o.name for o in bpy.data.objects]:
        obj = bpy.data.objects.get(obj_name)
        if obj is None or obj.type != "MESH" or not obj.modifiers:
            continue
        for mod in list(obj.modifiers):
            if mod.type == "BEVEL":
                obj.modifiers.remove(mod)
    depsgraph = bpy.context.evaluated_depsgraph_get()
    for obj_name in [o.name for o in bpy.data.objects]:
        obj = bpy.data.objects.get(obj_name)
        if obj is None or obj.type != "MESH" or not obj.modifiers:
            continue
        if any(m.type == "ARMATURE" for m in obj.modifiers):
            continue
        ev = obj.evaluated_get(depsgraph)
        new_mesh = bpy.data.meshes.new_from_object(ev, preserve_all_data_layers=True, depsgraph=depsgraph)
        new_mesh.name = f"{obj.name}_baked"
        obj.modifiers.clear()
        obj.data = new_mesh


def _convert_surviving_curves() -> None:
    """Convert surviving CURVE hydraulic hoses to MESH."""
    view_layer = bpy.context.view_layer
    curves = [o for o in bpy.data.objects if o.type == "CURVE"]
    if curves:
        bpy.ops.object.select_all(action="DESELECT")
        for c in curves:
            c.select_set(True)
        view_layer.objects.active = curves[0]
        bpy.ops.object.convert(target="MESH")


def _normalize_materials_for_gltf() -> None:
    """Replace linked procedural shader trees with clean flat Principled BSDF PBR values."""
    vc.ensure_materials()
    pal_map = {
        "armour": "olive_armor",
        "armor": "olive_armor",
        "olive": "olive_armor",
        "khaki": "olive_armor",
        "metal": "gunmetal",
        "gunmetal": "gunmetal",
        "machine": "gunmetal",
        "rubber": "rubber_dark",
        "hazard": "signal_orange",
        "brass": "copper_rad",
        "copper": "copper_rad",
        "glass": "smoked_glass",
        "optic": "smoked_glass",
        "pit": "socket_bay",
    }
    for mat in list(bpy.data.materials):
        if mat.name in vc.PALETTE or not mat.use_nodes or not mat.node_tree:
            continue
        nt = mat.node_tree
        bsdf = next((n for n in nt.nodes if n.type == "BSDF_PRINCIPLED"), None)
        if bsdf is None:
            continue
        lname = mat.name.lower()

        # Extract Group node overrides if authored by Brokkr paint_pinned
        grp = next((n for n in nt.nodes if n.type == "GROUP"), None)
        base_col = None
        cover_col = None
        cover_amt = 0.0
        metallic = None
        roughness = None
        if grp is not None:
            if "Base Color" in grp.inputs and hasattr(grp.inputs["Base Color"], "default_value"):
                base_col = tuple(grp.inputs["Base Color"].default_value)
            if "Cover Color" in grp.inputs and hasattr(grp.inputs["Cover Color"], "default_value"):
                cover_col = tuple(grp.inputs["Cover Color"].default_value)
            if "Cover" in grp.inputs and hasattr(grp.inputs["Cover"], "default_value"):
                cover_amt = float(grp.inputs["Cover"].default_value)
            if "Metallic" in grp.inputs and hasattr(grp.inputs["Metallic"], "default_value"):
                metallic = float(grp.inputs["Metallic"].default_value)
            if "Roughness" in grp.inputs and hasattr(grp.inputs["Roughness"], "default_value"):
                roughness = float(grp.inputs["Roughness"].default_value)

        # Fallback to matching shared RTD palette entry for linked/procedural mats
        matched_pal = None
        for key, pal_name in pal_map.items():
            if key in lname:
                matched_pal = vc.PALETTE[pal_name]
                break

        # Clear links on Principled BSDF and reset overrides (e.g. Emission/Transmission)
        for inp in bsdf.inputs:
            for lk in list(inp.links):
                nt.links.remove(lk)
        if "Emission Strength" in bsdf.inputs:
            bsdf.inputs["Emission Strength"].default_value = 0.0
        if "Emission Color" in bsdf.inputs:
            bsdf.inputs["Emission Color"].default_value = (0.0, 0.0, 0.0, 1.0)
        if "Transmission Weight" in bsdf.inputs:
            bsdf.inputs["Transmission Weight"].default_value = 0.0
        if "Coat Weight" in bsdf.inputs:
            bsdf.inputs["Coat Weight"].default_value = 0.0

        if "glow_blue" in lname:
            bsdf.inputs["Base Color"].default_value = vc.srgb_hex_to_linear("#38c9d8")
            bsdf.inputs["Roughness"].default_value = 0.20
            bsdf.inputs["Emission Color"].default_value = vc.srgb_hex_to_linear("#38c9d8")
            bsdf.inputs["Emission Strength"].default_value = 2.4
        elif any(k in lname for k in ("lamp", "glow", "amber")):
            col = vc.srgb_hex_to_linear("#ff9f2e")
            bsdf.inputs["Base Color"].default_value = col
            bsdf.inputs["Roughness"].default_value = 0.20
            bsdf.inputs["Emission Color"].default_value = col
            bsdf.inputs["Emission Strength"].default_value = 2.2
        elif "steel" in lname:
            bsdf.inputs["Base Color"].default_value = (0.58, 0.60, 0.62, 1.0)
            bsdf.inputs["Metallic"].default_value = 0.94
            bsdf.inputs["Roughness"].default_value = 0.22
        elif "optic_red" in lname:
            bsdf.inputs["Base Color"].default_value = (0.14, 0.02, 0.015, 1.0)
            bsdf.inputs["Metallic"].default_value = 0.0
            bsdf.inputs["Roughness"].default_value = 0.15
            if "Emission Color" in bsdf.inputs:
                bsdf.inputs["Emission Color"].default_value = (1.0, 0.08, 0.03, 1.0)
            if "Emission Strength" in bsdf.inputs:
                bsdf.inputs["Emission Strength"].default_value = 1.6
        elif "warhead" in lname:
            bsdf.inputs["Base Color"].default_value = (0.28, 0.10, 0.06, 1.0)
            bsdf.inputs["Metallic"].default_value = 0.35
            bsdf.inputs["Roughness"].default_value = 0.45
        elif "mark" in lname:
            bsdf.inputs["Base Color"].default_value = cover_col if (cover_col is not None and cover_amt >= 0.5) else (0.48, 0.46, 0.42, 1.0)
            bsdf.inputs["Metallic"].default_value = 0.0
            bsdf.inputs["Roughness"].default_value = roughness if roughness is not None else 0.72
        elif matched_pal is not None:
            bsdf.inputs["Base Color"].default_value = vc.srgb_hex_to_linear(matched_pal["hex"])
            bsdf.inputs["Metallic"].default_value = float(matched_pal["metallic"])
            bsdf.inputs["Roughness"].default_value = float(matched_pal["roughness"])
            if "alpha" in matched_pal:
                bsdf.inputs["Alpha"].default_value = float(matched_pal["alpha"])
                if hasattr(mat, "blend_method"):
                    mat.blend_method = "BLEND"
        elif base_col is not None:
            bsdf.inputs["Base Color"].default_value = base_col
            if metallic is not None:
                bsdf.inputs["Metallic"].default_value = metallic
            if roughness is not None:
                bsdf.inputs["Roughness"].default_value = roughness


def _mesh_tri_count(obj: bpy.types.Object) -> int:
    obj.data.calc_loop_triangles()
    return len(obj.data.loop_triangles)


def _apply_crisp_normals_and_decimate(obj: bpy.types.Object, ratio: float) -> int:
    view_layer = bpy.context.view_layer
    if obj.data.users > 1:
        obj.data = obj.data.copy()
    bpy.ops.object.select_all(action="DESELECT")
    obj.select_set(True)
    view_layer.objects.active = obj

    if ratio < 0.99:
        mod = obj.modifiers.new("LOD_Decimate", "DECIMATE")
        mod.decimate_type = "COLLAPSE"
        mod.ratio = ratio
        mod.use_collapse_triangulate = True
        if len(obj.modifiers) > 1:
            bpy.ops.object.modifier_move_to_index(modifier=mod.name, index=0)
        bpy.ops.object.modifier_apply(modifier=mod.name)

    # Split sharp armor edges (>36 deg) so decimated bevel corners never look pillowed
    es = obj.modifiers.new("LOD_EdgeSplit", "EDGE_SPLIT")
    es.use_edge_angle = True
    es.split_angle = math.radians(36.0)
    es.use_edge_sharp = True
    if len(obj.modifiers) > 1:
        bpy.ops.object.modifier_move_to_index(modifier=es.name, index=0)
    bpy.ops.object.modifier_apply(modifier=es.name)
    obj.data.validate(verbose=False)
    obj.data.update()
    return _mesh_tri_count(obj)


def _decimate_mech_meshes(meshes: list[bpy.types.Object], target_tris: int, min_keep_tris: int = 48) -> tuple[int, int]:
    """Decimate mech meshes adaptively to target_tris while keeping armor plates crisp and spike-free."""
    tri_counts = [_mesh_tri_count(o) for o in meshes]
    raw_total = sum(tri_counts)
    if raw_total == 0:
        return 0, 0

    # Single-mesh rigged path (e.g. breaker.mesh) -> modifier_apply preserves armature + skinning
    if len(meshes) == 1:
        obj = meshes[0]
        ratio = max(0.02, min(1.0, target_tris / raw_total))
        after = _apply_crisp_normals_and_decimate(obj, ratio)
        return raw_total, after

    min_main_ratio = 0.125 if raw_total > 150000 else 0.20

    def _target_for(obj: bpy.types.Object, t: int, k_val: float) -> int:
        if t <= min_keep_tris:
            return t
        is_detail = (
            obj.name.startswith("Foot")
            or ".Foot" in obj.name
            or ".fit." in obj.name
            or ".ferrules" in obj.name
            or ".panels" in obj.name
        )
        if is_detail:
            return max(24, int(round(t * max(k_val * 0.50, 0.06))))
        if t <= 220:
            return max(min(t, 44), int(round(t * max(k_val, 0.28))))
        return max(84, int(round(t * max(k_val, min_main_ratio))))

    if raw_total <= target_tris:
        k = 1.0
    else:
        lo, hi = 0.10, 1.0
        for _ in range(28):
            mid = 0.5 * (lo + hi)
            est = sum(_target_for(obj, t, mid) for obj, t in zip(meshes, tri_counts))
            if est > target_tris:
                hi = mid
            else:
                lo = mid
        k = 0.5 * (lo + hi)

    # Queue DECIMATE + EDGE_SPLIT on all objects, then evaluate in one depsgraph pass
    for obj, t in zip(meshes, tri_counts):
        tgt = _target_for(obj, t, k)
        if tgt < t:
            ratio = max(0.08, min(1.0, tgt / t))
            if ratio < 0.99:
                mod = obj.modifiers.new("LOD_Decimate", "DECIMATE")
                mod.decimate_type = "COLLAPSE"
                mod.ratio = ratio
                mod.use_collapse_triangulate = True
        es = obj.modifiers.new("LOD_EdgeSplit", "EDGE_SPLIT")
        es.use_edge_angle = True
        es.split_angle = math.radians(36.0)
        es.use_edge_sharp = True

    depsgraph = bpy.context.evaluated_depsgraph_get()
    after_total = 0
    for obj in meshes:
        ev = obj.evaluated_get(depsgraph)
        new_mesh = bpy.data.meshes.new_from_object(ev, preserve_all_data_layers=True, depsgraph=depsgraph)
        new_mesh.name = f"{obj.name}_lod"
        new_mesh.validate(verbose=False)
        obj.modifiers.clear()
        obj.data = new_mesh
        after_total += _mesh_tri_count(obj)

    return raw_total, after_total


def _collect_subtree_meshes(root_obj: bpy.types.Object) -> list[bpy.types.Object]:
    out: list[bpy.types.Object] = []
    def walk(obj: bpy.types.Object) -> None:
        if obj.name.startswith("slot_frame."):
            return
        if obj.type == "MESH" and obj.data is not None and len(obj.data.polygons) > 0:
            out.append(obj)
        for ch in obj.children:
            walk(ch)
    walk(root_obj)
    return out


def _build_hull_bvh(mesh_objs: list[bpy.types.Object]) -> BVHTree | None:
    if not mesh_objs:
        return None
    depsgraph = bpy.context.evaluated_depsgraph_get()
    bm = bmesh.new()
    for obj in mesh_objs:
        ev = obj.evaluated_get(depsgraph)
        me = ev.to_mesh()
        if me is not None and len(me.polygons) > 0:
            me.transform(obj.matrix_world)
            bm.from_mesh(me)
        ev.to_mesh_clear()
    if len(bm.verts) == 0 or len(bm.faces) == 0:
        bm.free()
        return None
    bvh = BVHTree.FromBMesh(bm)
    bm.free()
    return bvh


def _snap_hardpoint_bvh(
    hp: HardpointMount,
    parent_obj: bpy.types.Object,
    root_obj: bpy.types.Object,
    full_bvh: BVHTree,
    bvh_cache: dict[str, BVHTree],
) -> tuple[Vector, float, tuple[float, float, float]]:
    """Snap hardpoint anchor onto actual hull surface via 5-point BVH raycast + recessed plinth."""
    bvh = full_bvh
    if parent_obj != root_obj and hp.parent_bone is None:
        if parent_obj.name not in bvh_cache:
            sub_meshes = _collect_subtree_meshes(parent_obj)
            sub_bvh = _build_hull_bvh(sub_meshes)
            if sub_bvh is not None:
                bvh_cache[parent_obj.name] = sub_bvh
        bvh = bvh_cache.get(parent_obj.name, full_bvh)

    p0 = Vector(hp.world_pos)
    n = Vector(hp.world_normal).normalized()
    q = Vector((0.0, 0.0, 1.0)).rotation_difference(n)
    tu = q @ Vector((1.0, 0.0, 0.0))
    tv = q @ Vector((0.0, 1.0, 0.0))

    sx, sy, sz = hp.size
    if hp.kind == "weapon":
        r = min(sx, sy) * 0.48 * 0.78
        rx, ry = r, r
    elif hp.kind == "armor":
        rx, ry = sx * 0.38, sy * 0.14
    else:
        rx, ry = sx * 0.38, sy * 0.38

    offsets = [(0.0, 0.0), (-rx, -ry), (rx, -ry), (rx, ry), (-rx, ry)]
    raw_hits: list[float | None] = []
    for ox, oy in offsets:
        pt = p0 + tu * ox + tv * oy
        # Cast from +1.5m along +normal toward -normal; guard against far overhang hits by also trying +0.55m
        loc, _, _, _ = bvh.ray_cast(pt + n * 0.65, -n, 1.35)
        if loc is None:
            loc, _, _, _ = bvh.ray_cast(pt + n * 1.5, -n, 3.0)
        raw_hits.append((loc - p0).dot(n) if loc is not None else None)

    h_center = raw_hits[0]
    if h_center is None:
        near_loc, _, _, _ = bvh.find_nearest(p0)
        if near_loc is not None:
            h_center = (near_loc - p0).dot(n)
        else:
            h_center = 0.0
    # Guard against thin lifting-eye/antenna spikes lifting the entire base off the armor roof
    corner_vals = sorted(h for h in raw_hits[1:] if h is not None)
    if len(corner_vals) >= 3:
        c_med = corner_vals[len(corner_vals) // 2]
        if h_center - c_med > 0.08:
            h_center = c_med

    # Keep corner hits near the local surface patch; replace misses/cliffs with nearest or conservative drop
    valid_corners: list[float] = [h_center]
    misses = 0
    for idx, h in enumerate(raw_hits[1:], start=1):
        if h is None or abs(h - h_center) > 0.18:
            misses += 1
            ox, oy = offsets[idx]
            near_loc, _, _, _ = bvh.find_nearest(p0 + tu * ox + tv * oy + n * h_center)
            if near_loc is not None:
                hn = (near_loc - p0).dot(n)
                if abs(hn - h_center) <= 0.18:
                    valid_corners.append(hn)
                    continue
            valid_corners.append(h_center - 0.035)
        else:
            valid_corners.append(h)

    h_min = min(valid_corners)
    h_max = max(valid_corners)
    # Seat bay origin recessed into surface at center (<= 0.022m from surface so verify_glbs passes)
    # while extending plinth down past h_min and keeping rim proud above h_max
    h_seat = h_center - 0.020
    if h_max - h_seat > sz * 0.55:
        sz_out = max(sz, (h_max - h_seat) + 0.055)
    else:
        sz_out = sz
    plinth_depth = max(0.050, min(0.18, (h_seat - h_min) + 0.045))
    snapped_pos = p0 + n * h_seat
    print(
        f"  [snap] {hp.hp_id:22s} | dh_c={h_center:+.3f} span=[{h_min:+.3f},{h_max:+.3f}] "
        f"seat={h_seat:+.3f} plinth={plinth_depth:.3f} miss={misses}"
    )
    return snapped_pos, plinth_depth, (sx, sy, sz_out)


def _attach_hardpoint_world(
    hp: HardpointMount,
    root_obj: bpy.types.Object,
    full_bvh: BVHTree,
    bvh_cache: dict[str, BVHTree],
) -> None:
    parent_obj = root_obj if hp.parent_name == "_ROOT_" else bpy.data.objects[hp.parent_name]
    snapped_pos, plinth_depth, adj_size = _snap_hardpoint_bvh(hp, parent_obj, root_obj, full_bvh, bvh_cache)
    anchor = vc.add_hardpoint_slot(
        hp.hp_id,
        hp.kind,
        parent=parent_obj,
        location=(0.0, 0.0, 0.0),
        rotation_deg=(0.0, 0.0, 0.0),
        size=adj_size,
        plinth_depth=plinth_depth,
    )
    bay_root = anchor.parent
    if hp.parent_bone is not None:
        bay_root.parent_type = "BONE"
        bay_root.parent_bone = hp.parent_bone

    bpy.context.view_layer.update()
    n = Vector(hp.world_normal).normalized()
    q = Vector((0.0, 0.0, 1.0)).rotation_difference(n)
    m_world = Matrix.Translation(snapped_pos) @ q.to_matrix().to_4x4()

    if hp.parent_bone is not None and parent_obj.type == "ARMATURE":
        pb = parent_obj.pose.bones[hp.parent_bone]
        # Blender bone parenting attaches at the pose bone tail with bone axes
        bone_tail_mat = parent_obj.matrix_world @ pb.matrix @ Matrix.Translation((0.0, pb.length, 0.0))
        m_local = bone_tail_mat.inverted() @ m_world
    else:
        m_local = parent_obj.matrix_world.inverted() @ m_world

    loc, rot, _ = m_local.decompose()
    bay_root.location = loc
    bay_root.rotation_mode = "XYZ"
    bay_root.rotation_euler = rot.to_euler("XYZ")


def _apply_joint_tags(spec: MechRetrofitSpec) -> list[dict[str, Any]]:
    joints_manifest: list[dict[str, Any]] = []
    for j in spec.joints:
        target = bpy.data.objects[j.target_name]
        if j.parent_bone is not None and target.type == "ARMATURE":
            node = vc.make_empty(j.joint_id, parent=target, display_size=0.16)
            node.parent_type = "BONE"
            node.parent_bone = j.parent_bone
            bpy.context.view_layer.update()
            pb = target.pose.bones[j.parent_bone]
            bone_head_w = target.matrix_world @ pb.head
            bone_tail_mat = target.matrix_world @ pb.matrix @ Matrix.Translation((0.0, pb.length, 0.0))
            m_local = bone_tail_mat.inverted() @ Matrix.Translation(bone_head_w)
            node.location = m_local.to_translation()
        else:
            node = target
        vc.tag_joint(node, j.joint_id, j.axis_gltf, j.min_val, j.max_val)
        joints_manifest.append({
            "id": j.joint_id,
            "axis": [float(v) for v in j.axis_gltf],
            "min": float(j.min_val),
            "max": float(j.max_val),
        })
    return joints_manifest


def _brokkr_vec_to_gltf(v: list[float], ground_z_shift: float = 0.0) -> list[float]:
    """Convert raw Brokkr Blender (+Y fwd, -X left, +Z up) after 180 deg Z rot to glTF (+Z fwd, +X left, +Y up)."""
    return [round(-float(v[0]), 6), round(float(v[2]) + ground_z_shift, 6), round(float(v[1]), 6)]


def _brokkr_dir_to_gltf(v: list[float]) -> list[float]:
    return [round(-float(v[0]), 6), round(float(v[2]), 6), round(float(v[1]), 6)]


def _extract_mechanisms(model_json_path: Path, ground_z_shift: float = 0.0) -> dict[str, Any]:
    raw = json.loads(model_json_path.read_text(encoding="utf-8"))
    dofs_out = []
    for d in raw.get("dofs", []):
        entry = {
            "name": d["name"],
            "parent": d["parent"],
            "kind": d["kind"],
            "mechanism": d.get("mechanism"),
            "side": d.get("side"),
            "origin": _brokkr_vec_to_gltf(d["origin"], ground_z_shift),
            "axis": _brokkr_dir_to_gltf(d["axis"]),
            "lo": d["lo"],
            "hi": d["hi"],
            "depth": d["depth"],
        }
        if "compliance" in d:
            entry["compliance"] = d["compliance"]
        if "stopped_by" in d:
            entry["stopped_by"] = d["stopped_by"]
        dofs_out.append(entry)

    points_raw = raw.get("points", {})
    dirs_raw = raw.get("dirs", {})
    rams_out = []
    for r in raw.get("rams", []):
        pt_a = points_raw.get(r["a"])
        pt_b = points_raw.get(r["b"])
        dir_pin = dirs_raw.get(r["pin"])
        rams_out.append({
            "name": r["name"],
            "barrel_bone": r["barrel_bone"],
            "rod_bone": r["rod_bone"],
            "spans": r.get("spans", []),
            "bore": r.get("bore"),
            "body": r.get("body"),
            "inner": r.get("inner"),
            "extension": r.get("extension"),
            "rest": r.get("rest"),
            "stroke": r.get("stroke"),
            "a_parent_dof": pt_a[0] if pt_a else None,
            "a_pos": _brokkr_vec_to_gltf(pt_a[1], ground_z_shift) if pt_a else None,
            "b_parent_dof": pt_b[0] if pt_b else None,
            "b_pos": _brokkr_vec_to_gltf(pt_b[1], ground_z_shift) if pt_b else None,
            "pin_dir": _brokkr_dir_to_gltf(dir_pin[1]) if dir_pin else None,
        })

    scissors_out = []
    for s in raw.get("scissors", []):
        pt_a = points_raw.get(s["a"])
        pt_b = points_raw.get(s["b"])
        dir_out = dirs_raw.get(s["out"])
        scissors_out.append({
            "name": s["name"],
            "upper_bone": s["upper_bone"],
            "lower_bone": s["lower_bone"],
            "arm": s.get("arm"),
            "a_parent_dof": pt_a[0] if pt_a else None,
            "a_pos": _brokkr_vec_to_gltf(pt_a[1], ground_z_shift) if pt_a else None,
            "b_parent_dof": pt_b[0] if pt_b else None,
            "b_pos": _brokkr_vec_to_gltf(pt_b[1], ground_z_shift) if pt_b else None,
            "out_dir": _brokkr_dir_to_gltf(dir_out[1]) if dir_out else None,
        })

    struts_out = [
        {
            "name": st["name"],
            "side": st.get("side"),
            "dof": st["dof"],
            "travel": st["travel"],
            "hertz": st["hertz"],
            "damping_ratio": st["damping_ratio"],
        }
        for st in raw.get("struts", [])
    ]

    return {
        "frame": "gltf (+Y up, +Z forward, +X left, meters)",
        "rootOrigin": _brokkr_vec_to_gltf(raw.get("root", [0.0, 0.0, 0.0]), ground_z_shift),
        "dofs": dofs_out,
        "rams": rams_out,
        "scissors": scissors_out,
        "struts": struts_out,
    }


def _extract_mechanisms_from_blend_raw(root_name: str = "Pelvis") -> dict[str, Any] | None:
    """Extract raw Brokkr-frame DOFs, hydraulic rams, torque scissors, and oleo struts from kit_* props."""
    root_obj = bpy.data.objects.get(root_name)
    if root_obj is None or "kit_part" not in root_obj:
        return None
    bpy.context.view_layer.update()

    def _side_of(name: str) -> str:
        for tag, s in (("LegL", "L"), ("LegR", "R")):
            if name.startswith(tag):
                return s
        base = name.split(".")[0]
        if base.endswith("L"):
            return "L"
        if base.endswith("R"):
            return "R"
        return ""

    limits_deg = {
        "hip": (-60.0, 60.0), "hip yaw": (-35.0, 35.0), "knee": (-100.0, 100.0),
        "ankle": (-40.0, 40.0), "waist": (-110.0, 110.0), "shoulder slew": (-100.0, 100.0),
        "shoulder hinge": (-45.0, 45.0), "arm twist": (-90.0, 90.0), "elbow": (-100.0, 100.0),
        "hinge": (-60.0, 60.0), "slew": (-90.0, 90.0),
    }

    dofs_raw: list[dict[str, Any]] = []
    obj_to_dof: dict[str, int] = {}

    def walk(obj: bpy.types.Object, parent_dof: int, depth: int) -> None:
        here = parent_dof
        here_depth = depth
        if obj != root_obj and "kit_socket" in obj and obj.get("kit_part") != "ram" and obj.parent is not None and "kit_part" in obj.parent:
            part = str(obj["kit_part"])
            ppart = str(obj.parent["kit_part"])
            psock = str(obj.get("kit_parent_socket", ""))
            kind: str | None = None
            if ppart == "slew_ring" and psock == "top":
                kind = "slew"
            elif str(obj.get("kit_mechanism", "")) == "oleo":
                kind = "slide"
            elif psock == "clevis":
                kind = "hinge"
            if kind is not None:
                if kind == "slew":
                    # Slew axis is the parent slew_ring's Z axis at the top socket
                    origin_v = obj.parent.matrix_world.translation.copy()
                    axis_v = obj.parent.matrix_world.to_3x3().col[2].normalized()
                else:
                    origin_v = obj.matrix_world.translation.copy()
                    axis_v = obj.matrix_world.to_3x3().col[2].normalized()

                grand = obj.parent.parent.get("kit_part", "") if obj.parent.parent else ""
                if kind == "slide":
                    mech = str(obj.get("kit_mechanism", "oleo"))
                    val = float(obj.get("kit_slide", 0.0))
                    lo = float(obj.get("kit_min", 0.0)) - val
                    hi = float(obj.get("kit_max", 0.2)) - val
                elif kind == "slew":
                    mech = (
                        "hip" if part in ("thigh", "hip_stub")
                        else "hip yaw" if part == "shank"
                        else "waist" if part == "chassis"
                        else ("shoulder slew" if grand == "chassis" else "arm twist") if part == "yoke"
                        else "slew"
                    )
                    lo, hi = (math.radians(v) for v in limits_deg[mech])
                else:
                    if "kit_min" in obj and obj.get("kit_mechanism"):
                        mech = str(obj["kit_mechanism"]).replace("_", " ")
                        roll = float(obj.get("kit_roll", 0.0))
                        lo = math.radians(float(obj["kit_min"]) - roll)
                        hi = math.radians(float(obj["kit_max"]) - roll)
                    else:
                        if part in ("foot", "foot_core"):
                            mech = "ankle"
                        elif part in ("link", "strut_shin"):
                            mech = "knee"
                        elif part == "wrist":
                            up_m = dofs_raw[parent_dof]["mechanism"] if parent_dof >= 0 else ""
                            mech = "shoulder hinge" if up_m == "shoulder slew" else "elbow" if up_m == "arm twist" else "hinge"
                        else:
                            mech = "hinge"
                        lo, hi = (math.radians(v) for v in limits_deg[mech])

                entry: dict[str, Any] = {
                    "name": obj.name,
                    "parent": parent_dof,
                    "kind": kind,
                    "mechanism": mech,
                    "side": _side_of(obj.name),
                    "origin": [float(origin_v.x), float(origin_v.y), float(origin_v.z)],
                    "axis": [float(axis_v.x), float(axis_v.y), float(axis_v.z)],
                    "lo": float(lo),
                    "hi": float(hi),
                    "depth": depth,
                }
                if obj.get("kit_compliance"):
                    entry["compliance"] = json.loads(str(obj["kit_compliance"]))
                if mech == "ankle":
                    entry["stopped_by"] = "ram"
                here = len(dofs_raw)
                here_depth = depth + 1
                dofs_raw.append(entry)
        obj_to_dof[obj.name] = here
        for ch in obj.children:
            walk(ch, here, here_depth)

    walk(root_obj, -1, 0)

    rams_raw: list[dict[str, Any]] = []
    for obj in sorted(bpy.data.objects, key=lambda o: o.name):
        if obj.get("kit_part") != "ram" or obj.parent is None:
            continue
        close_to = bpy.data.objects.get(str(obj.get("kit_close_to", "")))
        if close_to is None:
            continue
        params = json.loads(str(obj.get("kit_params", "{}")))
        lug_b_params = json.loads(str(close_to.get("kit_params", "{}")))
        a_pos = obj.matrix_world.translation.copy()
        # Lug pivot sits at local (0, 0, height)
        b_h = float(lug_b_params.get("height", 0.234))
        b_pos = close_to.matrix_world @ Vector((0.0, 0.0, b_h))
        rest = float((b_pos - a_pos).length)
        pin_dir = obj.parent.matrix_world.to_3x3().col[0].normalized()
        body = float(params.get("body_len", 0.68))
        ext = float(params.get("extension", 0.40))
        a_dof = obj_to_dof.get(obj.parent.name, -1)
        b_dof = obj_to_dof.get(close_to.name, -1)
        rams_raw.append({
            "name": obj.name,
            "barrel_bone": f"{obj.name}.barrel",
            "rod_bone": f"{obj.name}.rod",
            "spans": [dofs_raw[i]["name"] for i in (a_dof + 1, b_dof) if 0 <= i < len(dofs_raw)],
            "bore": float(params.get("bore_r", 0.09)),
            "body": body,
            "inner": rest - body * 0.85,
            "extension": ext,
            "rest": rest,
            "stroke": [-ext, max(0.2, body - 0.15)],
            "a_parent_dof": a_dof,
            "a_pos": [float(a_pos.x), float(a_pos.y), float(a_pos.z)],
            "b_parent_dof": b_dof,
            "b_pos": [float(b_pos.x), float(b_pos.y), float(b_pos.z)],
            "pin_dir": [float(pin_dir.x), float(pin_dir.y), float(pin_dir.z)],
        })

    scissors_raw: list[dict[str, Any]] = []
    for sc in json.loads(str(bpy.context.scene.get("mech_scissors", "[]"))):
        oa = bpy.data.objects.get(sc["a"][0])
        ob = bpy.data.objects.get(sc["b"][0])
        oo = bpy.data.objects.get(sc["out"][0])
        if oa is None or ob is None or oo is None:
            continue
        pa = oa.matrix_world @ Vector(sc["a"][1])
        pb = ob.matrix_world @ Vector(sc["b"][1])
        dout = (oo.matrix_world.to_3x3() @ Vector(sc["out"][1])).normalized()
        scissors_raw.append({
            "name": sc["name"],
            "upper_bone": f"{sc['name']}.upper",
            "lower_bone": f"{sc['name']}.lower",
            "arm": float(sc["arm"]),
            "a_parent_dof": obj_to_dof.get(oa.name, -1),
            "a_pos": [float(pa.x), float(pa.y), float(pa.z)],
            "b_parent_dof": obj_to_dof.get(ob.name, -1),
            "b_pos": [float(pb.x), float(pb.y), float(pb.z)],
            "out_dir": [float(dout.x), float(dout.y), float(dout.z)],
        })

    struts_raw = [
        {
            "name": d["name"],
            "side": d["side"],
            "dof": d["name"],
            "travel": round(abs(d["hi"] - d["lo"]), 6),
            "hertz": float(d["compliance"]["hertz"]),
            "damping_ratio": float(d["compliance"]["damping_ratio"]),
        }
        for d in dofs_raw
        if d.get("mechanism") == "oleo" and "compliance" in d
    ]

    r_pos = root_obj.matrix_world.translation
    return {
        "root": [float(r_pos.x), float(r_pos.y), float(r_pos.z)],
        "dofs": dofs_raw,
        "rams": rams_raw,
        "scissors": scissors_raw,
        "struts": struts_raw,
    }


def _finalize_mechanisms_gltf(raw: dict[str, Any], ground_z_shift: float) -> dict[str, Any]:
    dofs_out = []
    for d in raw["dofs"]:
        entry = {
            **d,
            "origin": _brokkr_vec_to_gltf(d["origin"], ground_z_shift),
            "axis": _brokkr_dir_to_gltf(d["axis"]),
        }
        dofs_out.append(entry)
    rams_out = [
        {
            **r,
            "a_pos": _brokkr_vec_to_gltf(r["a_pos"], ground_z_shift),
            "b_pos": _brokkr_vec_to_gltf(r["b_pos"], ground_z_shift),
            "pin_dir": _brokkr_dir_to_gltf(r["pin_dir"]),
        }
        for r in raw["rams"]
    ]
    scissors_out = [
        {
            **s,
            "a_pos": _brokkr_vec_to_gltf(s["a_pos"], ground_z_shift),
            "b_pos": _brokkr_vec_to_gltf(s["b_pos"], ground_z_shift),
            "out_dir": _brokkr_dir_to_gltf(s["out_dir"]),
        }
        for s in raw["scissors"]
    ]
    return {
        "frame": "gltf (+Y up, +Z forward, +X left, meters)",
        "rootOrigin": _brokkr_vec_to_gltf(raw["root"], ground_z_shift),
        "dofs": dofs_out,
        "rams": rams_out,
        "scissors": scissors_out,
        "struts": raw["struts"],
    }


def retrofit_mech(spec: MechRetrofitSpec) -> dict[str, Any]:
    bpy.ops.wm.open_mainfile(filepath=str(spec.blend_path))
    scene = bpy.context.scene
    scene.unit_settings.system = "METRIC"
    scene.unit_settings.scale_length = 1.0

    # 1. Apply SOLIDIFY/BOOLEAN/BEVEL BEFORE stripping hidden boolean cutters
    if not spec.armature_name:
        _apply_existing_modifiers()

    # 2. Strip studio rig/backdrop & built-in weapons
    stripped = _strip_scene_objects(spec)

    if not spec.armature_name:
        _convert_surviving_curves()

    # Square Breaker-3 torso yaw (-5 deg walk offset -> 0 deg neutral symmetric forward)
    if spec.mech_id == "breaker" and "Core" in bpy.data.objects:
        bpy.data.objects["Core"].rotation_euler.z = 0.0
        bpy.context.view_layer.update()

    raw_blend_mechs = (
        _extract_mechanisms_from_blend_raw("Pelvis")
        if spec.model_json_path is None and spec.mech_id == "breaker"
        else None
    )

    # 3. For rigged meshes, strip weapon vertex groups cleanly; strip protruding weapon islands
    stripped_vgs: dict[str, int] = {}
    if spec.strip_vertex_groups:
        for obj in bpy.data.objects:
            if obj.type == "MESH":
                cnt = _strip_vertex_groups_from_mesh(obj, spec.strip_vertex_groups)
                if cnt > 0:
                    stripped_vgs[obj.name] = cnt
    if spec.strip_islands:
        _strip_mesh_islands(spec.strip_islands)
    if spec.mech_id == "kestrel":
        _assemble_kestrel_hierarchy()

    # 4. Normalize procedural materials -> clean glTF PBR
    _normalize_materials_for_gltf()

    # 5. Collect surviving mech meshes & decimate to game-ready LOD budget
    mech_meshes = [o for o in bpy.data.objects if o.type == "MESH"]
    raw_tris, lod_tris = _decimate_mech_meshes(mech_meshes, spec.target_mech_tris)

    # 6. Parent everything cleanly under a root Empty (in raw Brokkr orientation first)
    chassis_root = vc.make_empty(spec.mech_id, parent=None, location=(0.0, 0.0, 0.0))
    for obj in list(bpy.data.objects):
        if obj == chassis_root or obj.parent is not None:
            continue
        mw = obj.matrix_world.copy()
        obj.parent = chassis_root
        obj.matrix_parent_inverse = Matrix.Identity(4)
        obj.matrix_local = mw
    bpy.context.view_layer.update()

    # 7. Build hull BVH over final LOD meshes, snap & recess every hardpoint bay, tag joints
    full_bvh = _build_hull_bvh([o for o in bpy.data.objects if o.type == "MESH"])
    assert full_bvh is not None, f"{spec.mech_id}: empty hull BVH"
    bvh_cache: dict[str, BVHTree] = {}
    for hp in spec.hardpoints:
        _attach_hardpoint_world(hp, chassis_root, full_bvh, bvh_cache)
    joints_manifest = _apply_joint_tags(spec)

    # 8. Rotate chassis_root 180 deg around Z so Brokkr +Y forward -> RTD -Y forward (+Z glTF), -X left -> +X left
    chassis_root.rotation_mode = "XYZ"
    chassis_root.rotation_euler = Euler((0.0, 0.0, math.pi), "XYZ")
    bpy.context.view_layer.update()

    # 9. Export GLB (grounding minZ=0.0), write manifest.json, render 4-panel preview
    glb_path = vc.ASSETS_VEHICLES_DIR / spec.mech_id / f"{spec.mech_id}.glb"
    manifest_path = vc.ASSETS_VEHICLES_DIR / spec.mech_id / "manifest.json"
    preview_path = vc.PREVIEWS_DIR / f"{spec.mech_id}_preview.png"

    z_shift_before = chassis_root.location.z
    tri_count, bounds = vc.export_vehicle_glb(glb_path, root=chassis_root)
    ground_z_shift = chassis_root.location.z - z_shift_before

    if spec.model_json_path is not None:
        mechanisms = _extract_mechanisms(spec.model_json_path, ground_z_shift=ground_z_shift)
    elif raw_blend_mechs is not None:
        mechanisms = _finalize_mechanisms_gltf(raw_blend_mechs, ground_z_shift=ground_z_shift)
    else:
        mechanisms = None

    hp_manifest = [
        {
            "id": hp.hp_id,
            "kind": hp.kind,
            "x": hp.x,
            "y": hp.y,
            "w": hp.w,
            "h": hp.h,
            "modelNodeId": hp.hp_id,
        }
        for hp in spec.hardpoints
    ]

    vc.write_manifest(
        manifest_path,
        vehicle_id=spec.mech_id,
        name=spec.name,
        vehicle_class=spec.vehicle_class,
        plane=spec.plane,
        grid_width=spec.grid_width,
        grid_height=spec.grid_height,
        mask=spec.mask,
        hardpoints=hp_manifest,
        joints=joints_manifest,
        bounds=bounds,
        tri_count=tri_count,
        mechanisms=mechanisms,
    )

    vc.render_four_panel_preview(preview_path)
    glb_bytes = glb_path.stat().st_size
    summary = {
        "id": spec.mech_id,
        "raw_tris_after_strip": raw_tris,
        "lod_mech_tris": lod_tris,
        "exported_total_tris": tri_count,
        "glb_bytes": glb_bytes,
        "bounds": bounds,
        "stripped_count": len(stripped),
        "stripped_vgs": stripped_vgs,
    }
    print(f"[{spec.mech_id}] {json.dumps(summary)}")
    return summary


def main() -> int:
    argv = sys.argv[sys.argv.index("--") + 1 :] if "--" in sys.argv else []
    parser = argparse.ArgumentParser(description="Retrofit Brokkr mechs for Rust to Dust.")
    parser.add_argument("--mech", choices=sorted(SPECS.keys()), help="Single mech ID to retrofit.")
    parser.add_argument("--all", action="store_true", help="Retrofit all configured mechs sequentially.")
    args = parser.parse_args(argv)

    targets = list(SPECS.keys()) if (args.all or not args.mech) else [args.mech]
    for mid in targets:
        retrofit_mech(SPECS[mid])
    return 0


if __name__ == "__main__":
    sys.exit(main())
