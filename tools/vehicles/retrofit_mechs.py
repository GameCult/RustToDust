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
        grid_height=6,
        mask=(
            ".###.",
            "#####",
            "#####",
            ".###.",
            ".###.",
            "#.#.#",
        ),
        blend_path=Path(r"F:\aeth-wt\fable-manticore-3\out\manticore\manticore.blend"),
        model_json_path=None,
        target_mech_tris=28000,
        strip_prefixes=("Rig", "Cam", "Sun", "Back", "Bounce", "Ground", "Horizon", "Laser.light", "Launcher.", "ArmGunL.", "ArmGunR."),
        hardpoints=(
            HardpointMount("hp.armor.prow", "armor", 2, 0, 1, 1, "Hull", None, (0.0, 3.14, 1.94), (0.0, 0.85, 0.53), (0.88, 0.34, 0.11)),
            HardpointMount("hp.radiator.flank_l", "radiator", 1, 1, 1, 1, "Hull", None, (-1.18, -0.35, 2.76), (-0.22, 0.0, 0.97), (0.56, 0.98, 0.12)),
            HardpointMount("hp.engine.core", "engine", 2, 1, 1, 2, "Hull", None, (0.0, -0.25, 2.94), (0.0, 0.14, 0.99), (0.86, 1.20, 0.14)),
            HardpointMount("hp.radiator.flank_r", "radiator", 3, 1, 1, 1, "Hull", None, (1.18, -0.35, 2.76), (0.22, 0.0, 0.97), (0.56, 0.98, 0.12)),
            HardpointMount("hp.weapon.l", "weapon", 0, 2, 1, 1, "ArmL.Upper", None, (-0.96, 2.75, 0.72), (-0.65, 0.76, 0.0), (0.56, 0.56, 0.11)),
            HardpointMount("hp.weapon.r", "weapon", 4, 2, 1, 1, "ArmR.Upper", None, (0.96, 2.75, 0.72), (0.65, 0.76, 0.0), (0.56, 0.56, 0.11)),
            HardpointMount("hp.weapon.tail", "weapon", 1, 3, 2, 2, "Tail.Elev", None, (0.0, -1.45, 6.38), (0.0, 0.05, 0.999), (0.98, 0.98, 0.15)),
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


def _reparent_keep_world(obj: bpy.types.Object, parent: bpy.types.Object) -> None:
    mw = obj.matrix_world.copy()
    obj.parent = parent
    obj.matrix_parent_inverse = Matrix.Identity(4)
    obj.matrix_local = parent.matrix_world.inverted() @ mw


def _split_mesh_by_world_z(
    obj: bpy.types.Object,
    z_split: float,
    upper_name: str,
    lower_name: str,
) -> tuple[bpy.types.Object, bpy.types.Object]:
    """Split a disconnected multi-island mesh object into upper (z > z_split) and lower (z <= z_split) objects."""
    lower_obj = obj.copy()
    lower_obj.data = obj.data.copy()
    for col in obj.users_collection:
        col.objects.link(lower_obj)
    if not obj.users_collection:
        bpy.context.scene.collection.objects.link(lower_obj)

    mw = obj.matrix_world.copy()
    for target, keep_upper in ((obj, True), (lower_obj, False)):
        bm = bmesh.new()
        bm.from_mesh(target.data)
        drop_verts = [
            v for v in bm.verts
            if (keep_upper and (mw @ v.co).z <= z_split) or (not keep_upper and (mw @ v.co).z > z_split)
        ]
        if drop_verts:
            bmesh.ops.delete(bm, geom=drop_verts, context="VERTS")
        bm.to_mesh(target.data)
        bm.free()
        target.data.update()

    obj.name = upper_name
    obj.data.name = upper_name
    lower_obj.name = lower_name
    lower_obj.data.name = lower_name
    return obj, lower_obj


def _assemble_kestrel_hierarchy() -> None:
    """Group Kestrel's flat root parts under Pelvis, Leg{L,R}.{Thigh,Shin,Foot}, Torso.pose, ArmL, and ArmR pivots."""
    torso_pose = bpy.data.objects.get("Torso.pose")
    if torso_pose is None:
        return

    pelvis = vc.make_empty("Pelvis", parent=None, location=(0.0, 0.0, 0.0))
    arm_l = vc.make_empty("ArmL", parent=torso_pose, location=(-1.62, 0.65, 1.50))
    arm_r = vc.make_empty("ArmR", parent=torso_pose, location=(1.62, 0.65, 1.50))
    bpy.context.view_layer.update()

    # Split combined LegJoints{L,R}.* (hip + knee drums in one mesh) into distinct hip (z > 5.0) and knee (z <= 5.0) meshes
    for side in ("L", "R"):
        for mat_suffix in ("gunmetal", "khaki", "machine"):
            joint_obj = bpy.data.objects.get(f"LegJoints{side}.{mat_suffix}")
            if joint_obj is not None and joint_obj.type == "MESH":
                _split_mesh_by_world_z(
                    joint_obj,
                    z_split=5.0,
                    upper_name=f"LegJoints{side}Hip.{mat_suffix}",
                    lower_name=f"LegJoints{side}Knee.{mat_suffix}",
                )

    # Create articulated leg pivot chains at exact hip, knee, and ankle drum centers
    leg_pivots: dict[str, tuple[bpy.types.Object, bpy.types.Object, bpy.types.Object]] = {}
    for side in ("L", "R"):
        hip_b = _obj_bounds_in_ref([f"LegJoints{side}Hip.gunmetal"], pelvis)
        knee_b = _obj_bounds_in_ref([f"LegJoints{side}Knee.gunmetal"], pelvis)
        ankle_b = _obj_bounds_in_ref([f"Ankle{side}.foot.machine.body"], pelvis)
        assert hip_b is not None and knee_b is not None and ankle_b is not None, (
            f"kestrel: missing leg drum bounds for side {side}"
        )
        hip_c = 0.5 * (hip_b[0] + hip_b[1])
        knee_c = 0.5 * (knee_b[0] + knee_b[1])
        ankle_c = 0.5 * (ankle_b[0] + ankle_b[1])

        leg_thigh = vc.make_empty(f"Leg{side}.Thigh", parent=pelvis, location=tuple(hip_c))
        bpy.context.view_layer.update()
        leg_shin = vc.make_empty(f"Leg{side}.Shin", parent=leg_thigh, location=tuple(knee_c - hip_c))
        bpy.context.view_layer.update()
        leg_foot = vc.make_empty(f"Leg{side}.Foot", parent=leg_shin, location=tuple(ankle_c - knee_c))
        bpy.context.view_layer.update()
        leg_pivots[side] = (leg_thigh, leg_shin, leg_foot)

    protected = {pelvis, torso_pose, arm_l, arm_r}
    for pivots in leg_pivots.values():
        protected.update(pivots)

    for obj in list(bpy.data.objects):
        if obj in protected:
            continue
        name = obj.name
        if obj.parent is None and name.startswith("Pelvis."):
            _reparent_keep_world(obj, pelvis)
        elif obj.parent is None and name.startswith(("ThighL.", "LegJointsLHip.")):
            _reparent_keep_world(obj, leg_pivots["L"][0])
        elif obj.parent is None and name.startswith(("ThighR.", "LegJointsRHip.")):
            _reparent_keep_world(obj, leg_pivots["R"][0])
        elif obj.parent is None and name.startswith(("ShinL.", "LegJointsLKnee.", "AnkleL.root.")):
            _reparent_keep_world(obj, leg_pivots["L"][1])
        elif obj.parent is None and name.startswith(("ShinR.", "LegJointsRKnee.", "AnkleR.root.")):
            _reparent_keep_world(obj, leg_pivots["R"][1])
        elif obj.parent is None and name.startswith(("FootL.", "AnkleL.foot.")):
            _reparent_keep_world(obj, leg_pivots["L"][2])
        elif obj.parent is None and name.startswith(("FootR.", "AnkleR.foot.")):
            _reparent_keep_world(obj, leg_pivots["R"][2])
        elif obj.parent is None and (name.startswith("Neck.") or name.startswith("Shoulder")):
            _reparent_keep_world(obj, torso_pose)
        elif name.startswith("UpperArmL.") or name.startswith("ElbowL.") or name.startswith("ForearmL.") or name.startswith("HandL."):
            _reparent_keep_world(obj, arm_l)
        elif name.startswith("UpperArmR.") or name.startswith("ElbowR.") or name.startswith("WeaponArm."):
            _reparent_keep_world(obj, arm_r)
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
            tight_hits: list[float] = []
            for tx, ty in ((-0.07, 0.0), (0.07, 0.0), (0.0, -0.07), (0.0, 0.07)):
                t_loc, _, _, _ = bvh.ray_cast(p0 + tu * tx + tv * ty + n * 0.65, -n, 1.35)
                if t_loc is not None:
                    tight_hits.append((t_loc - p0).dot(n))
            t_med = sorted(tight_hits)[len(tight_hits) // 2] if tight_hits else h_center
            if h_center - t_med > 0.06:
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
        raw_close = obj.get("kit_close_to")
        if raw_close is None:
            continue
        close_to = (
            raw_close
            if isinstance(raw_close, bpy.types.Object)
            else bpy.data.objects.get(raw_close.name if hasattr(raw_close, "name") else str(raw_close))
        )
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


def _finalize_shroud_obj(obj: bpy.types.Object, bevel: float = 0.010) -> bpy.types.Object:
    """Apply crisp hard-surface bevel + 36-deg edge split and bake to clean mesh."""
    if bevel > 0.0:
        bv = obj.modifiers.new("Shroud_Bevel", "BEVEL")
        bv.width = float(bevel)
        bv.segments = 1
        bv.limit_method = "ANGLE"
        bv.angle_limit = math.radians(30.0)
        bv.harden_normals = False
    es = obj.modifiers.new("Shroud_EdgeSplit", "EDGE_SPLIT")
    es.use_edge_angle = True
    es.split_angle = math.radians(36.0)
    es.use_edge_sharp = True
    depsgraph = bpy.context.evaluated_depsgraph_get()
    ev = obj.evaluated_get(depsgraph)
    new_mesh = bpy.data.meshes.new_from_object(ev, preserve_all_data_layers=True, depsgraph=depsgraph)
    new_mesh.name = f"{obj.name}_mesh"
    new_mesh.validate(verbose=False)
    obj.modifiers.clear()
    obj.data = new_mesh
    return obj


def _make_loft_shroud(
    name: str,
    rings: list[list[Vector]],
    parent: bpy.types.Object,
    mat_name: str = "olive_armor",
    bevel: float = 0.010,
) -> bpy.types.Object:
    """Loft a closed manifold hard-surface armor shell across multi-station 3D rings in parent local space."""
    assert len(rings) >= 2 and all(len(r) == len(rings[0]) for r in rings)
    m = len(rings[0])
    bm = bmesh.new()
    bm_rings: list[list[bmesh.types.BMVert]] = [
        [bm.verts.new(tuple(float(c) for c in pt)) for pt in ring]
        for ring in rings
    ]
    bm.verts.ensure_lookup_table()
    for i in range(len(bm_rings) - 1):
        r0, r1 = bm_rings[i], bm_rings[i + 1]
        for j in range(m):
            jn = (j + 1) % m
            bm.faces.new((r0[j], r0[jn], r1[jn], r1[j]))
    bm.faces.new(list(reversed(bm_rings[0])))
    bm.faces.new(bm_rings[-1])
    bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
    mesh = bpy.data.meshes.new(name)
    bm.to_mesh(mesh)
    bm.free()
    obj = bpy.data.objects.new(name, mesh)
    vc._assign_material(obj, mat_name)
    vc._link_object(obj, parent=parent, location=(0.0, 0.0, 0.0), rotation_deg=(0.0, 0.0, 0.0))
    return _finalize_shroud_obj(obj, bevel=bevel)


def _make_chamfer_box_shroud(
    name: str,
    x0: float,
    x1: float,
    y0: float,
    y1: float,
    z0: float,
    z1: float,
    parent: bpy.types.Object,
    mat_name: str = "olive_armor",
    chamfer: float = 0.035,
    top_taper_xy: tuple[float, float] = (1.0, 1.0),
    bevel: float = 0.010,
) -> bpy.types.Object:
    """Create a tapered octagonal-section armor plate spanning [x0..x1] x [y0..y1] x [z0..z1]."""
    cx, cy = 0.5 * (x0 + x1), 0.5 * (y0 + y1)
    hx, hy = 0.5 * abs(x1 - x0), 0.5 * abs(y1 - y0)
    c = min(chamfer, hx * 0.42, hy * 0.42)

    def _ring(z_val: float, sx: float, sy: float) -> list[Vector]:
        rx, ry = hx * sx, hy * sy
        cc = min(c, rx * 0.45, ry * 0.45)
        pts = [
            (cx - rx + cc, cy - ry),
            (cx + rx - cc, cy - ry),
            (cx + rx, cy - ry + cc),
            (cx + rx, cy + ry - cc),
            (cx + rx - cc, cy + ry),
            (cx - rx + cc, cy + ry),
            (cx - rx, cy + ry - cc),
            (cx - rx, cy - ry + cc),
        ]
        return [Vector((px, py, z_val)) for px, py in pts]

    tx, ty = top_taper_xy
    rings = [_ring(z0, 1.0, 1.0), _ring(z1, tx, ty)]
    return _make_loft_shroud(name, rings, parent=parent, mat_name=mat_name, bevel=bevel)


def _make_arc_fender(
    name: str,
    center: Vector,
    axis: Vector,
    fwd_dir: Vector,
    up_dir: Vector,
    r_in: float,
    r_out: float,
    half_w: float,
    ang_start_deg: float,
    ang_end_deg: float,
    steps: int,
    parent: bpy.types.Object,
    mat_name: str = "olive_armor",
    end_taper_w: float = 0.84,
    bevel: float = 0.010,
) -> bpy.types.Object:
    """Sweep a beveled armored fender arch around a cylindrical drum (0 deg = fwd_dir, 90 deg = up_dir)."""
    ax = axis.normalized()
    fd = fwd_dir.normalized()
    ud = up_dir.normalized()
    rings: list[list[Vector]] = []
    for k in range(steps + 1):
        u = k / steps
        ang = math.radians(ang_start_deg + (ang_end_deg - ang_start_deg) * u)
        radial = fd * math.cos(ang) + ud * math.sin(ang)
        # Slightly pinch width and thickness at the very ends for Brokkr fender silhouette
        edge_fac = 1.0 - (1.0 - end_taper_w) * (abs(2.0 * u - 1.0) ** 2)
        hw = half_w * edge_fac
        hw_outer = hw * 0.86
        r_mid = r_in + (r_out - r_in) * 0.65
        pts = [
            center + radial * r_in - ax * hw,
            center + radial * r_in + ax * hw,
            center + radial * r_mid + ax * hw,
            center + radial * r_out + ax * hw_outer,
            center + radial * r_out - ax * hw_outer,
            center + radial * r_mid - ax * hw,
        ]
        rings.append(pts)
    return _make_loft_shroud(name, rings, parent=parent, mat_name=mat_name, bevel=bevel)


def _obj_bounds_in_ref(obj_names: list[str], ref_obj: bpy.types.Object, z_filter: tuple[float, float] | None = None) -> tuple[Vector, Vector] | None:
    """Measure combined world vertices of named objects transformed into ref_obj local space."""
    inv_ref = ref_obj.matrix_world.inverted()
    pts: list[Vector] = []
    for nm in obj_names:
        o = bpy.data.objects.get(nm)
        if o is None or o.type != "MESH" or o.data is None:
            continue
        mw = o.matrix_world
        for v in o.data.vertices:
            pw = mw @ v.co
            if z_filter is not None and not (z_filter[0] <= pw.z <= z_filter[1]):
                continue
            pts.append(inv_ref @ pw)
    if not pts:
        return None
    bmin = Vector((min(p.x for p in pts), min(p.y for p in pts), min(p.z for p in pts)))
    bmax = Vector((max(p.x for p in pts), max(p.y for p in pts), max(p.z for p in pts)))
    return bmin, bmax


def _add_kestrel_shrouds() -> list[bpy.types.Object]:
    created: list[bpy.types.Object] = []
    torso = bpy.data.objects.get("Torso.pose")
    pelvis = bpy.data.objects.get("Pelvis")
    if torso is None or pelvis is None:
        return created

    # 1. Sloped hooded shoulder pauldrons over exposed ribbed shoulder drums (parented to Torso.pose)
    # Linearly tapered stations keep top/flank quads planar for crisp panel shading.
    for side, sx in (("L", -1.0), ("R", 1.0)):
        stations_spec = [
            # (|x|, y_rear, y_front, z_low_rear, z_low_front, z_top_rear, z_top_front)
            (1.20, 0.00, 1.24, 1.54, 1.54, 2.26, 2.18),
            (1.52, 0.02, 1.22, 1.36, 1.42, 2.18, 2.10),
            (1.86, 0.04, 1.19, 1.22, 1.30, 2.07, 2.00),
            (2.16, 0.06, 1.16, 1.16, 1.24, 1.92, 1.86),
            (2.30, 0.10, 1.10, 1.24, 1.30, 1.74, 1.69),
        ]
        rings: list[list[Vector]] = []
        for ax, yr, yf, zlr, zlf, ztr, ztf in stations_spec:
            px = sx * ax
            yc = 0.5 * (yr + yf)
            pts = [
                Vector((px, yr, zlr)),
                Vector((px, yr + 0.14, zlr)),
                Vector((px, yr + 0.16, ztr - 0.18)),
                Vector((px, yc, min(ztr, ztf) - 0.12)),
                Vector((px, yf - 0.16, ztf - 0.18)),
                Vector((px, yf - 0.14, zlf)),
                Vector((px, yf, zlf)),
                Vector((px, yf - 0.08, ztf)),
                Vector((px, yc, max(ztr, ztf) + 0.04)),
                Vector((px, yr + 0.08, ztr)),
            ]
            if sx < 0:
                pts = list(reversed(pts))
            rings.append(pts)
        created.append(_make_loft_shroud(f"Shroud.Kestrel.Pauldron{side}", rings, torso, "olive_armor", bevel=0.012))

        # Gunmetal mounting flange bracket bridging inner shoulder cowl to drum core
        created.append(
            _make_arc_fender(
                f"Shroud.Kestrel.PauldronFlange{side}",
                center=Vector((sx * 1.38, 0.65, 1.50)),
                axis=Vector((1.0, 0.0, 0.0)),
                fwd_dir=Vector((0.0, 1.0, 0.0)),
                up_dir=Vector((0.0, 0.0, 1.0)),
                r_in=0.49,
                r_out=0.56,
                half_w=0.10,
                ang_start_deg=15.0,
                ang_end_deg=165.0,
                steps=6,
                parent=torso,
                mat_name="gunmetal",
                end_taper_w=0.92,
                bevel=0.008,
            )
        )

        # 2. Compact sloped hip-fender guards + outer drum caps over bare hip cylinders (parented to Pelvis)
        created.append(
            _make_arc_fender(
                f"Shroud.Kestrel.HipFender{side}",
                center=Vector((sx * 1.28, 0.0, 6.20)),
                axis=Vector((1.0, 0.0, 0.0)),
                fwd_dir=Vector((0.0, 1.0, 0.0)),
                up_dir=Vector((0.0, 0.0, 1.0)),
                r_in=0.515,
                r_out=0.60,
                half_w=0.38,
                ang_start_deg=-10.0,
                ang_end_deg=158.0,
                steps=8,
                parent=pelvis,
                mat_name="olive_armor",
                end_taper_w=0.80,
                bevel=0.010,
            )
        )
        leg_thigh = bpy.data.objects.get(f"Leg{side}.Thigh") or pelvis
        leg_shin = bpy.data.objects.get(f"Leg{side}.Shin") or pelvis

        # Outer hip drum shield cap (rotates with Leg{side}.Thigh)
        hip_cap_rings: list[list[Vector]] = []
        for x_off, r in ((1.46, 0.36), (1.58, 0.36), (1.64, 0.25)):
            px = sx * x_off
            pts = [
                Vector((px, r * math.cos(math.radians(a)), 6.20 + r * math.sin(math.radians(a))))
                for a in range(0, 360, 45)
            ]
            if sx < 0:
                pts = list(reversed(pts))
            hip_cap_rings.append(pts)
        hip_cap = _make_loft_shroud(f"Shroud.Kestrel.HipCap{side}", hip_cap_rings, pelvis, "olive_armor", bevel=0.008)
        if leg_thigh != pelvis:
            bpy.context.view_layer.update()
            _reparent_keep_world(hip_cap, leg_thigh)
        created.append(hip_cap)
        created.append(
            _make_arc_fender(
                f"Shroud.Kestrel.HipFlange{side}",
                center=Vector((sx * 1.02, 0.0, 6.20)),
                axis=Vector((1.0, 0.0, 0.0)),
                fwd_dir=Vector((0.0, 1.0, 0.0)),
                up_dir=Vector((0.0, 0.0, 1.0)),
                r_in=0.49,
                r_out=0.54,
                half_w=0.07,
                ang_start_deg=-5.0,
                ang_end_deg=162.0,
                steps=7,
                parent=pelvis,
                mat_name="gunmetal",
                end_taper_w=0.95,
                bevel=0.006,
            )
        )

        # 4. Faceted knee caps + outer cheek shields over bare black knee drums (parented to Leg{side}.Shin)
        knee_bounds = _obj_bounds_in_ref(
            [f"LegJoints{side}Knee.gunmetal", f"LegJoints{side}.gunmetal"],
            pelvis,
            z_filter=(3.0, 4.4),
        )
        if knee_bounds is not None:
            kmin, kmax = knee_bounds
            kcx = 0.5 * (kmin.x + kmax.x)
            kcy = 0.5 * (kmin.y + kmax.y)
            kcz = 0.5 * (kmin.z + kmax.z)
            knee_shrouds: list[bpy.types.Object] = []
            knee_shrouds.append(
                _make_arc_fender(
                    f"Shroud.Kestrel.KneeCap{side}",
                    center=Vector((kcx, kcy, kcz)),
                    axis=Vector((1.0, 0.0, 0.0)),
                    fwd_dir=Vector((0.0, 1.0, 0.0)),
                    up_dir=Vector((0.0, 0.0, 1.0)),
                    r_in=0.37,
                    r_out=0.465,
                    half_w=0.37,
                    ang_start_deg=-42.0,
                    ang_end_deg=72.0,
                    steps=6,
                    parent=pelvis,
                    mat_name="olive_armor",
                    end_taper_w=0.78,
                    bevel=0.010,
                )
            )
            knee_shrouds.append(
                _make_chamfer_box_shroud(
                    f"Shroud.Kestrel.KneeCapFront{side}",
                    kcx - 0.25,
                    kcx + 0.25,
                    kcy + 0.36,
                    kcy + 0.49,
                    kcz - 0.24,
                    kcz + 0.28,
                    parent=pelvis,
                    mat_name="olive_armor",
                    chamfer=0.06,
                    top_taper_xy=(0.86, 0.85),
                    bevel=0.009,
                )
            )
            knee_side_rings: list[list[Vector]] = []
            for x_off, r in ((0.28, 0.28), (0.37, 0.28), (0.42, 0.19)):
                px = kcx + sx * x_off
                pts = [
                    Vector((px, kcy + r * math.cos(math.radians(a)), kcz + r * math.sin(math.radians(a))))
                    for a in range(0, 360, 45)
                ]
                if sx < 0:
                    pts = list(reversed(pts))
                knee_side_rings.append(pts)
            knee_shrouds.append(_make_loft_shroud(f"Shroud.Kestrel.KneeCheek{side}", knee_side_rings, pelvis, "olive_armor", bevel=0.008))
            if leg_shin != pelvis:
                bpy.context.view_layer.update()
                for ks in knee_shrouds:
                    _reparent_keep_world(ks, leg_shin)
            created.extend(knee_shrouds)

        # 5. Armored calf/shin shrouds wrapping rear twin ankle hydraulic pistons (parented to Leg{side}.Shin)
        ram_objs = [f"Ankle{side}.root.machine.ram", f"Ankle{side}.root.steel.ram", f"Ankle{side}.root.steel.eye"]
        top_b = _obj_bounds_in_ref(ram_objs, pelvis, z_filter=(2.05, 2.75))
        bot_b = _obj_bounds_in_ref(ram_objs, pelvis, z_filter=(0.95, 1.65))
        if top_b is not None and bot_b is not None:
            t_cx = 0.5 * (top_b[0].x + top_b[1].x)
            t_cy = 0.5 * (top_b[0].y + top_b[1].y)
            b_cx = 0.5 * (bot_b[0].x + bot_b[1].x)
            b_cy = 0.5 * (bot_b[0].y + bot_b[1].y)
            z_bot, z_top = 1.16, 2.74
            # Interpolate exact piston spine centerline from z_bot..z_top and wrap a U-channel rear/flank greave
            greave_rings: list[list[Vector]] = []
            for frac, hw, y_back, y_front in (
                (0.00, 0.145, -0.145, 0.13),
                (0.22, 0.165, -0.165, 0.17),
                (0.75, 0.180, -0.175, 0.22),
                (1.00, 0.160, -0.145, 0.19),
            ):
                zz = z_bot + (z_top - z_bot) * frac
                # top_b centroid is ~z=2.40, bot_b centroid is ~z=1.30
                t_u = (zz - 1.30) / 1.10
                px = b_cx + (t_cx - b_cx) * t_u
                py = b_cy + (t_cy - b_cy) * t_u
                c_in = hw * 0.58
                pts = [
                    Vector((px - hw, py + y_front, zz)),
                    Vector((px - c_in, py + y_front, zz)),
                    Vector((px - c_in, py + y_back + 0.08, zz)),
                    Vector((px + c_in, py + y_back + 0.08, zz)),
                    Vector((px + c_in, py + y_front, zz)),
                    Vector((px + hw, py + y_front, zz)),
                    Vector((px + hw, py + y_back + 0.05, zz)),
                    Vector((px + hw * 0.62, py + y_back, zz)),
                    Vector((px - hw * 0.62, py + y_back, zz)),
                    Vector((px - hw, py + y_back + 0.05, zz)),
                ]
                greave_rings.append(pts)
            shin_shrouds: list[bpy.types.Object] = []
            shin_shrouds.append(_make_loft_shroud(f"Shroud.Kestrel.AnkleGreave{side}", greave_rings, pelvis, "olive_armor", bevel=0.010))
            for idx_band, zb in enumerate((1.38, 2.38)):
                t_u = (zb - 1.30) / 1.10
                px = b_cx + (t_cx - b_cx) * t_u
                py = b_cy + (t_cy - b_cy) * t_u
                shin_shrouds.append(
                    _make_chamfer_box_shroud(
                        f"Shroud.Kestrel.AnkleBand{side}{idx_band}",
                        px - 0.18,
                        px + 0.18,
                        py - 0.175,
                        py + 0.16,
                        zb - 0.045,
                        zb + 0.045,
                        parent=pelvis,
                        mat_name="gunmetal",
                        chamfer=0.03,
                        bevel=0.006,
                    )
                )
            if leg_shin != pelvis:
                bpy.context.view_layer.update()
                for ss in shin_shrouds:
                    _reparent_keep_world(ss, leg_shin)
            created.extend(shin_shrouds)

    # 3. Segmented armored spine shroud over exposed rear waist hydraulic rods (parented to Torso.pose)
    # In Torso.pose local space (offset 0, -0.15, 6.75), neck rings step forward in Y as Z rises from -0.05 to +0.88
    for idx_seg, (z0, z1, y_back, hx) in enumerate((
        (-0.04, 0.27, -0.66, 0.58),
        (0.24, 0.56, -0.58, 0.54),
        (0.53, 0.86, -0.49, 0.49),
    )):
        created.append(
            _make_chamfer_box_shroud(
                f"Shroud.Kestrel.WaistSpine{idx_seg}",
                -hx,
                hx,
                y_back,
                y_back + 0.34,
                z0,
                z1,
                parent=torso,
                mat_name="olive_armor",
                chamfer=0.07,
                top_taper_xy=(0.92, 0.90),
                bevel=0.010,
            )
        )
    created.append(
        _make_chamfer_box_shroud(
            "Shroud.Kestrel.WaistSpineRib",
            -0.16,
            0.16,
            -0.69,
            -0.42,
            0.00,
            0.82,
            parent=torso,
            mat_name="gunmetal",
            chamfer=0.03,
            top_taper_xy=(0.88, 0.85),
            bevel=0.008,
        )
    )
    return created


def _add_spectre_shrouds() -> list[bpy.types.Object]:
    created: list[bpy.types.Object] = []

    # 1. Angled shin/hock hydraulic ram deflector greaves (parented to LegL.Cannon / LegR.Cannon)
    for leg in ("LegL", "LegR"):
        cannon = bpy.data.objects.get(f"{leg}.Cannon")
        if cannon is None:
            continue
        inv_can = cannon.matrix_world.inverted()
        ram_objs = [bpy.data.objects.get(f"{leg}.Hock.ram.barrel"), bpy.data.objects.get(f"{leg}.Hock.ram.rod")]
        for side_tag, x_sign in (("Out", -1.0 if leg == "LegL" else 1.0), ("In", 1.0 if leg == "LegL" else -1.0)):
            pts: list[Vector] = []
            for ro in ram_objs:
                if ro is None or ro.type != "MESH" or ro.data is None:
                    continue
                mw = ro.matrix_world
                for v in ro.data.vertices:
                    pl = inv_can @ (mw @ v.co)
                    if pl.x * x_sign > 0.10:
                        pts.append(pl)
            if not pts:
                continue
            xmin = min(p.x for p in pts)
            xmax = max(p.x for p in pts)
            ymax = max(p.y for p in pts)
            ymin = min(p.y for p in pts)
            # Deflector greave wrapping the front (+Y) and outer/side face of each exposed silver ram
            x_in = (xmin - 0.02) if x_sign > 0 else (xmin - 0.055)
            x_out = (xmax + 0.055) if x_sign > 0 else (xmax + 0.02)
            y_f = ymax + 0.055
            y_b = max(ymin - 0.02, ymax - 0.24)
            z_top = 0.28
            z_bot = 1.46
            # Loft from top bevel cap -> mid shield -> lower tapered deflector lip
            rings: list[list[Vector]] = []
            for zz, x_pad, y_pad in (
                (z_top, -0.02, -0.03),
                (z_top + 0.14, 0.0, 0.0),
                (z_bot - 0.18, 0.0, 0.0),
                (z_bot, -0.025, -0.04),
            ):
                xa, xb = x_in - x_pad * x_sign, x_out + x_pad * x_sign
                if xa > xb:
                    xa, xb = xb, xa
                yf = y_f + y_pad
                yb = y_b
                xm = 0.5 * (xa + xb)
                ym = 0.5 * (yb + yf)
                rings.append([
                    Vector((xa, yb, zz)),
                    Vector((xb, yb, zz)),
                    Vector((xb, ym + 0.03, zz)),
                    Vector((xm + 0.04 * (xb - xa), yf, zz)),
                    Vector((xm - 0.04 * (xb - xa), yf, zz)),
                    Vector((xa, ym + 0.03, zz)),
                ])
            created.append(_make_loft_shroud(f"Shroud.Spectre.{leg}RamGuard{side_tag}", rings, cannon, "olive_armor", bevel=0.009))
            # Gunmetal mounting bracket tying greave into Leg*.Shank
            bx0 = min(x_in, x_out) - (0.06 if x_sign > 0 else 0.0)
            bx1 = max(x_in, x_out) + (0.06 if x_sign < 0 else 0.0)
            created.append(
                _make_chamfer_box_shroud(
                    f"Shroud.Spectre.{leg}RamBracket{side_tag}",
                    bx0,
                    bx1,
                    y_b - 0.08,
                    y_b + 0.04,
                    0.55,
                    0.78,
                    parent=cannon,
                    mat_name="gunmetal",
                    chamfer=0.025,
                    bevel=0.006,
                )
            )

    # 2. Compact armored waist collar / hip skirt around vertical waist spindle (parented to Waist)
    waist = bpy.data.objects.get("Waist")
    if waist is not None:
        # Waist wloc=(0,0,5.30), WaistLug extends z_local=-0.35..0.14, WaistColumn z_local=0..0.81
        skirt_rings: list[list[Vector]] = []
        for zz, sx, sy in (
            (-0.28, 0.72, 0.62),
            (-0.04, 0.74, 0.64),
            (0.24, 0.64, 0.56),
            (0.42, 0.55, 0.49),
        ):
            c = 0.16
            skirt_rings.append([
                Vector((-sx + c, -sy, zz)),
                Vector((sx - c, -sy, zz)),
                Vector((sx, -sy + c, zz)),
                Vector((sx, sy - c, zz)),
                Vector((sx - c, sy, zz)),
                Vector((-sx + c, sy, zz)),
                Vector((-sx, sy - c, zz)),
                Vector((-sx, -sy + c, zz)),
            ])
        created.append(_make_loft_shroud("Shroud.Spectre.WaistSkirt", skirt_rings, waist, "olive_armor", bevel=0.010))
        created.append(
            _make_chamfer_box_shroud(
                "Shroud.Spectre.WaistCollar",
                -0.56,
                0.56,
                -0.51,
                0.51,
                0.32,
                0.48,
                parent=waist,
                mat_name="gunmetal",
                chamfer=0.10,
                bevel=0.008,
            )
        )

    # 3. Outer shoulder-hinge axle caps (parented to ShoulderL / ShoulderR)
    for side, sx in (("L", -1.0), ("R", 1.0)):
        sh = bpy.data.objects.get(f"Shoulder{side}")
        if sh is None:
            continue
        cap_rings: list[list[Vector]] = []
        for x_off, r in ((0.24, 0.305), (0.44, 0.305), (0.52, 0.225)):
            px = sx * x_off
            pts = [
                Vector((px, r * math.cos(math.radians(a)), r * math.sin(math.radians(a))))
                for a in range(0, 360, 45)
            ]
            if sx < 0:
                pts = list(reversed(pts))
            cap_rings.append(pts)
        created.append(_make_loft_shroud(f"Shroud.Spectre.ShoulderCap{side}", cap_rings, sh, "olive_armor", bevel=0.008))

    return created


def _add_raptor_shrouds() -> list[bpy.types.Object]:
    created: list[bpy.types.Object] = []
    pelvis = bpy.data.objects.get("Pelvis")

    for side, sx in (("L", -1.0), ("R", 1.0)):
        # 1. Angled olive hip-fender cowl over protruding black hip drum (parented to Pelvis)
        if pelvis is not None:
            created.append(
                _make_arc_fender(
                    f"Shroud.Raptor.HipFender{side}",
                    center=Vector((sx * 1.44, 0.0, 0.0)),
                    axis=Vector((1.0, 0.0, 0.0)),
                    fwd_dir=Vector((0.0, 1.0, 0.0)),
                    up_dir=Vector((0.0, 0.0, 1.0)),
                    r_in=0.535,
                    r_out=0.615,
                    half_w=0.45,
                    ang_start_deg=18.0,
                    ang_end_deg=165.0,
                    steps=7,
                    parent=pelvis,
                    mat_name="olive_armor",
                    end_taper_w=0.82,
                    bevel=0.010,
                )
            )
            created.append(
                _make_arc_fender(
                    f"Shroud.Raptor.HipFlange{side}",
                    center=Vector((sx * 1.02, 0.0, 0.0)),
                    axis=Vector((1.0, 0.0, 0.0)),
                    fwd_dir=Vector((0.0, 1.0, 0.0)),
                    up_dir=Vector((0.0, 0.0, 1.0)),
                    r_in=0.50,
                    r_out=0.555,
                    half_w=0.07,
                    ang_start_deg=15.0,
                    ang_end_deg=168.0,
                    steps=6,
                    parent=pelvis,
                    mat_name="gunmetal",
                    end_taper_w=0.95,
                    bevel=0.006,
                )
            )

        # 2. Outer hip drum cap + knee-cap shield + rear thigh actuator guard (parented to Leg*.Thigh)
        thigh = bpy.data.objects.get(f"Leg{side}.Thigh")
        if thigh is not None:
            # In LegL.Thigh local space +X is outer left; in LegR.Thigh local space -X is outer right
            x_out_sign = -sx
            hip_cap_rings: list[list[Vector]] = []
            for x_off, r in ((0.48, 0.35), (0.60, 0.35), (0.66, 0.25)):
                px = x_out_sign * x_off
                pts = [
                    Vector((px, r * math.cos(math.radians(a)), r * math.sin(math.radians(a))))
                    for a in range(0, 360, 45)
                ]
                if x_out_sign < 0:
                    pts = list(reversed(pts))
                hip_cap_rings.append(pts)
            created.append(_make_loft_shroud(f"Shroud.Raptor.HipCap{side}", hip_cap_rings, thigh, "olive_armor", bevel=0.008))

            # KneeBearing*.gunmetal sits at z_local=[1.52..2.28], y_local=[-0.38..+0.38] (center 0.0, 1.90)
            created.append(
                _make_arc_fender(
                    f"Shroud.Raptor.KneeCap{side}",
                    center=Vector((x_out_sign * 0.06, 0.0, 1.90)),
                    axis=Vector((1.0, 0.0, 0.0)),
                    fwd_dir=Vector((0.0, 1.0, 0.0)),
                    up_dir=Vector((0.0, 0.0, -1.0)),
                    r_in=0.385,
                    r_out=0.475,
                    half_w=0.46,
                    ang_start_deg=-62.0,
                    ang_end_deg=62.0,
                    steps=7,
                    parent=thigh,
                    mat_name="olive_armor",
                    end_taper_w=0.78,
                    bevel=0.010,
                )
            )
            created.append(
                _make_chamfer_box_shroud(
                    f"Shroud.Raptor.KneeCapFront{side}",
                    x_out_sign * 0.06 - 0.30,
                    x_out_sign * 0.06 + 0.30,
                    0.37,
                    0.50,
                    1.64,
                    2.16,
                    parent=thigh,
                    mat_name="olive_armor",
                    chamfer=0.06,
                    top_taper_xy=(0.86, 0.85),
                    bevel=0.009,
                )
            )
            # Outer circular knee-drum cap
            knee_cap_rings: list[list[Vector]] = []
            for x_off, r in ((0.46, 0.28), (0.58, 0.28), (0.64, 0.19)):
                px = x_out_sign * x_off
                pts = [
                    Vector((px, r * math.cos(math.radians(a)), 1.90 + r * math.sin(math.radians(a))))
                    for a in range(0, 360, 45)
                ]
                if x_out_sign < 0:
                    pts = list(reversed(pts))
                knee_cap_rings.append(pts)
            created.append(_make_loft_shroud(f"Shroud.Raptor.KneeOuterCap{side}", knee_cap_rings, thigh, "olive_armor", bevel=0.008))

            # Rear thigh actuator guard over Actuators*.steel (y_local=[-0.62..-0.42], z_local=[1.14..1.71])
            created.append(
                _make_chamfer_box_shroud(
                    f"Shroud.Raptor.ThighRam{side}",
                    -0.37,
                    0.37,
                    -0.66,
                    -0.36,
                    1.08,
                    1.72,
                    parent=thigh,
                    mat_name="olive_armor",
                    chamfer=0.06,
                    top_taper_xy=(0.90, 0.88),
                    bevel=0.009,
                )
            )

        # 3. Shin upper rod shroud (parented to Leg*.Shin)
        shin = bpy.data.objects.get(f"Leg{side}.Shin")
        if shin is not None:
            # HydraulicsShin*.gunmetal/steel: x=[-0.23..0.23], y=[0.46..0.66], z=[0.18..1.48]
            created.append(
                _make_chamfer_box_shroud(
                    f"Shroud.Raptor.ShinRod{side}",
                    -0.27,
                    0.27,
                    0.36,
                    0.71,
                    0.20,
                    1.32,
                    parent=shin,
                    mat_name="olive_armor",
                    chamfer=0.06,
                    top_taper_xy=(0.82, 0.80),
                    bevel=0.009,
                )
            )
            created.append(
                _make_chamfer_box_shroud(
                    f"Shroud.Raptor.ShinRodCollar{side}",
                    -0.29,
                    0.29,
                    0.34,
                    0.72,
                    0.82,
                    0.98,
                    parent=shin,
                    mat_name="gunmetal",
                    chamfer=0.04,
                    bevel=0.006,
                )
            )

        # 4. Protruding rear calf hydraulic rod shroud (parented to Leg*.Cannon)
        cannon = bpy.data.objects.get(f"Leg{side}.Cannon")
        if cannon is not None:
            # Hydraulics*.gunmetal/steel: x=[-0.23..0.23], y=[-0.57..-0.37], z=[0.18..1.61]
            created.append(
                _make_chamfer_box_shroud(
                    f"Shroud.Raptor.CalfRod{side}",
                    -0.28,
                    0.28,
                    -0.63,
                    -0.27,
                    0.20,
                    1.40,
                    parent=cannon,
                    mat_name="olive_armor",
                    chamfer=0.07,
                    top_taper_xy=(0.80, 0.78),
                    bevel=0.009,
                )
            )
            created.append(
                _make_chamfer_box_shroud(
                    f"Shroud.Raptor.CalfRodCollar{side}",
                    -0.30,
                    0.30,
                    -0.64,
                    -0.26,
                    0.88,
                    1.04,
                    parent=cannon,
                    mat_name="gunmetal",
                    chamfer=0.04,
                    bevel=0.006,
                )
            )

    return created


def _add_manticore_shrouds() -> list[bpy.types.Object]:
    created: list[bpy.types.Object] = []
    for leg in ("LegBL", "LegBR"):
        # In LegBL local space -X is outward-left; in LegBR local space +X is outward-right
        x_out_sign = -1.0 if leg == "LegBL" else 1.0

        # 1. Rear hip armor cap over bare gunmetal coxa drum (parented to LegB*.Coxa)
        coxa = bpy.data.objects.get(f"{leg}.Coxa")
        if coxa is not None:
            # coxa.dress.machine: x=[-0.446..0.446], y=[-0.30..0.30], z=[0.16..0.76]; +Y_local is outer-rear
            created.append(
                _make_chamfer_box_shroud(
                    f"Shroud.Manticore.{leg}HipCap",
                    -0.48,
                    0.48,
                    -0.12,
                    0.40,
                    -0.02,
                    0.54,
                    parent=coxa,
                    mat_name="olive_armor",
                    chamfer=0.08,
                    top_taper_xy=(0.90, 0.86),
                    bevel=0.010,
                )
            )
            created.append(
                _make_chamfer_box_shroud(
                    f"Shroud.Manticore.{leg}HipFlange",
                    -0.50,
                    0.50,
                    -0.14,
                    0.28,
                    -0.04,
                    0.12,
                    parent=coxa,
                    mat_name="gunmetal",
                    chamfer=0.06,
                    bevel=0.006,
                )
            )

        # 2. Rear knee armor cap arching over bare gunmetal knee drum + outer drum cap (parented to LegB*.S1)
        s1 = bpy.data.objects.get(f"{leg}.S1")
        if s1 is not None:
            # knee.dress.machine: x=[-0.44..0.44], y=[-0.34..0.34], z=[1.242..1.922]; femur.plate ends at z=1.25, y=[0.30..0.42]
            created.append(
                _make_arc_fender(
                    f"Shroud.Manticore.{leg}KneeCap",
                    center=Vector((0.0, 0.0, 1.58)),
                    axis=Vector((1.0, 0.0, 0.0)),
                    fwd_dir=Vector((0.0, 1.0, 0.0)),
                    up_dir=Vector((0.0, 0.0, 1.0)),
                    r_in=0.345,
                    r_out=0.445,
                    half_w=0.48,
                    ang_start_deg=-38.0,
                    ang_end_deg=132.0,
                    steps=8,
                    parent=s1,
                    mat_name="olive_armor",
                    end_taper_w=0.84,
                    bevel=0.010,
                )
            )
            created.append(
                _make_chamfer_box_shroud(
                    f"Shroud.Manticore.{leg}KneeCapTop",
                    -0.34,
                    0.34,
                    0.24,
                    0.45,
                    1.26,
                    1.80,
                    parent=s1,
                    mat_name="olive_armor",
                    chamfer=0.06,
                    top_taper_xy=(0.88, 0.85),
                    bevel=0.009,
                )
            )
            knee_side_rings: list[list[Vector]] = []
            for x_off, r in ((0.38, 0.28), (0.48, 0.28), (0.53, 0.19)):
                px = x_out_sign * x_off
                pts = [
                    Vector((px, r * math.cos(math.radians(a)), 1.58 + r * math.sin(math.radians(a))))
                    for a in range(0, 360, 45)
                ]
                if x_out_sign < 0:
                    pts = list(reversed(pts))
                knee_side_rings.append(pts)
            created.append(_make_loft_shroud(f"Shroud.Manticore.{leg}KneeSideCap", knee_side_rings, s1, "olive_armor", bevel=0.008))

    bpy.context.view_layer.update()
    te = bpy.data.objects.get("Tail.Elev")
    if te is not None:
        inv_te = te.matrix_world.inverted()

        def _world_chamfer_ring(
            x0: float, x1: float, y0: float, y1: float, z_val: float, chamfer: float = 0.06
        ) -> list[Vector]:
            cx, cy = 0.5 * (x0 + x1), 0.5 * (y0 + y1)
            hx, hy = 0.5 * abs(x1 - x0), 0.5 * abs(y1 - y0)
            c = min(chamfer, hx * 0.42, hy * 0.42)
            pts = [
                (cx - hx + c, cy - hy),
                (cx + hx - c, cy - hy),
                (cx + hx, cy - hy + c),
                (cx + hx, cy + hy - c),
                (cx + hx - c, cy + hy),
                (cx - hx + c, cy + hy),
                (cx - hx, cy + hy - c),
                (cx - hx, cy - hy + c),
            ]
            return [inv_te @ Vector((px, py, z_val)) for px, py in pts]

        cradle_rings = [
            _world_chamfer_ring(-0.44, 0.44, -2.02, -1.00, 5.84, chamfer=0.07),
            _world_chamfer_ring(-0.48, 0.48, -2.00, -0.94, 6.16, chamfer=0.07),
            _world_chamfer_ring(-0.46, 0.46, -1.98, -0.95, 6.39, chamfer=0.06),
        ]
        created.append(
            _make_loft_shroud(
                "Shroud.Manticore.TailCradle",
                cradle_rings,
                te,
                "olive_armor",
                bevel=0.008,
            )
        )
        collar_rings = [
            _world_chamfer_ring(-0.50, 0.50, -1.96, -1.06, 5.94, chamfer=0.06),
            _world_chamfer_ring(-0.50, 0.50, -1.96, -1.06, 6.14, chamfer=0.06),
        ]
        created.append(
            _make_loft_shroud(
                "Shroud.Manticore.TailCradleCollar",
                collar_rings,
                te,
                "gunmetal",
                bevel=0.006,
            )
        )

    return created


def _add_paladin_shrouds() -> list[bpy.types.Object]:
    created: list[bpy.types.Object] = []
    arm_r = bpy.data.objects.get("ArmR.Lower")
    if arm_r is None:
        return created

    # ArmR.Lower local box is [-0.297, -0.25, -0.144]..[0.297, 0.25, 1.55].
    # hp.weapon.arm_r sits on -X_local face at (-0.311, -0.124, 0.697) with 0.72x0.72 footprint -> keep -X_local z=[0.26..1.16] clear!
    # Inner (+X), Front (+Y), and Rear (-Y) forearm plates:
    created.append(
        _make_chamfer_box_shroud(
            "Shroud.Paladin.ArmRInner",
            0.28,
            0.42,
            -0.27,
            0.27,
            0.14,
            1.44,
            parent=arm_r,
            mat_name="olive_armor",
            chamfer=0.04,
            top_taper_xy=(0.90, 0.88),
            bevel=0.009,
        )
    )
    created.append(
        _make_chamfer_box_shroud(
            "Shroud.Paladin.ArmRFront",
            -0.31,
            0.36,
            0.23,
            0.39,
            0.14,
            1.44,
            parent=arm_r,
            mat_name="olive_armor",
            chamfer=0.05,
            top_taper_xy=(0.86, 0.86),
            bevel=0.009,
        )
    )
    created.append(
        _make_chamfer_box_shroud(
            "Shroud.Paladin.ArmRRear",
            -0.31,
            0.36,
            -0.39,
            -0.23,
            0.14,
            1.44,
            parent=arm_r,
            mat_name="olive_armor",
            chamfer=0.05,
            top_taper_xy=(0.86, 0.86),
            bevel=0.009,
        )
    )
    # Upper elbow cuff & lower wrist cuff collar (staying clear of hp.weapon.arm_r around z=0.26..1.16 on -X)
    created.append(
        _make_chamfer_box_shroud(
            "Shroud.Paladin.ArmRElbowCuff",
            -0.38,
            0.38,
            -0.33,
            0.33,
            -0.02,
            0.22,
            parent=arm_r,
            mat_name="olive_armor",
            chamfer=0.06,
            bevel=0.009,
        )
    )
    created.append(
        _make_chamfer_box_shroud(
            "Shroud.Paladin.ArmRWristBand",
            -0.34,
            0.36,
            -0.30,
            0.30,
            1.36,
            1.50,
            parent=arm_r,
            mat_name="gunmetal",
            chamfer=0.04,
            bevel=0.006,
        )
    )
    return created


def _add_actuator_armor_shrouds(mech_id: str) -> list[bpy.types.Object]:
    builders = {
        "kestrel": _add_kestrel_shrouds,
        "spectre": _add_spectre_shrouds,
        "raptor": _add_raptor_shrouds,
        "manticore": _add_manticore_shrouds,
        "paladin": _add_paladin_shrouds,
    }
    fn = builders.get(mech_id)
    if fn is None:
        return []
    return fn()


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

    # 5b. Add Brokkr-style olive-drab armor shrouds over exposed joints/actuators
    shroud_objs = _add_actuator_armor_shrouds(spec.mech_id)
    if shroud_objs:
        shroud_tris = sum(_mesh_tri_count(o) for o in shroud_objs)
        lod_tris += shroud_tris
        print(f"  [shroud] {spec.mech_id}: +{len(shroud_objs)} shrouds (+{shroud_tris} tris)")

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
