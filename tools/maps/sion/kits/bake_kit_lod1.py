"""Deterministic Blender baker for Sion Brokkr kit LOD1 proxy meshes (*_lod1.glb).

Derives every lightweight LOD1 proxy directly from its corresponding base GLB
under assets/kits/sion/<kit>/<kit>_<role>.glb — exact outer bounds, exact
semantic material slots, exact window glass placement, metric UVs (1 UV = 1 m),
normalized [0, 1] x [0, 1] glass UVs, and COLOR_0 crevice AO in [0.55, 1.0].

Drops sub-pixel micro-detail (balcony iron bars, shutter louvers, casement
mullions, hinges/brackets, zinc gutter tubes) while keeping closed, solid
facade shells with zero holes and readable silhouettes at 60-160 m.

Usage:
  blender --background --factory-startup \
    --python tools/maps/sion/kits/bake_kit_lod1.py -- \
    --kits-dir assets/kits/sion
"""
from __future__ import annotations

import argparse
import sys
from pathlib import Path

import bmesh
import bpy
from mathutils import Vector

# Target glTF Y-up space: +X right, +Y up, +Z outward street normal.
# Blender space after glTF import (Y-up -> Z-up): X_bl = X_g, Y_bl = -Z_g, Z_bl = Y_g.


def b2g(v: Vector) -> Vector:
    return Vector((v.x, v.z, -v.y))


def g2b(v: Vector) -> Vector:
    return Vector((v.x, -v.z, v.y))


def _ensure_outward_quad(pts: list[Vector], expected_n: Vector) -> list[Vector]:
    n = (pts[1] - pts[0]).cross(pts[2] - pts[0])
    if n.length_squared < 1e-18:
        return pts
    if n.dot(expected_n) < 0.0:
        return [pts[0], pts[3], pts[2], pts[1]]
    return pts


def _face_uv_frame(n: Vector) -> tuple[Vector, Vector]:
    nn = n.normalized()
    if abs(nn.y) < 0.85:
        b = Vector((0.0, 1.0, 0.0))
        b = (b - nn * b.dot(nn)).normalized()
        t = b.cross(nn).normalized()
    else:
        t = Vector((1.0, 0.0, 0.0))
        t = (t - nn * t.dot(nn)).normalized()
        b = nn.cross(t).normalized()
    if t.cross(b).dot(nn) < 0.0:
        t = -t
    return t, b


class Lod1Builder:
    """Accumulates clean closed outward-wound boxes in glTF Y-up space."""

    def __init__(self, mat_map: dict[str, bpy.types.Material]):
        self.mat_map = mat_map
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
        self.col_layer = self.bm.loops.layers.color.new("COLOR_0")
        self.mat_order: list[str] = []
        self.mat_idx: dict[str, int] = {}

    def _get_mat_index(self, name: str) -> int:
        if name not in self.mat_idx:
            fallback = name if name in self.mat_map else "wall_primary"
            self.mat_idx[name] = len(self.mat_order)
            self.mat_order.append(fallback)
        return self.mat_idx[name]

    def _add_quad(
        self,
        g_pts: list[Vector],
        g_normal: Vector,
        mat_name: str,
        ao: float = 0.92,
        norm_uv: bool = False,
    ) -> None:
        g_pts = _ensure_outward_quad(g_pts, g_normal)
        b_pts = [g2b(p) for p in g_pts]
        verts = [self.bm.verts.new(bp) for bp in b_pts]
        try:
            face = self.bm.faces.new(verts)
        except ValueError:
            return
        face.material_index = self._get_mat_index(mat_name)
        face.smooth = False
        t, b = _face_uv_frame(g_normal)
        ao_clamped = max(0.35, min(1.0, ao))
        if norm_uv:
            uvs = [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)]
            for loop, uv in zip(face.loops, uvs):
                loop[self.uv_layer].uv = uv
                loop[self.col_layer] = (1.0, 1.0, ao_clamped, 1.0)
        else:
            for loop, gp in zip(face.loops, g_pts):
                loop[self.uv_layer].uv = (gp.dot(t), gp.dot(b))
                loop[self.col_layer] = (1.0, 1.0, ao_clamped, 1.0)

    def add_box(
        self,
        mn: Vector,
        mx: Vector,
        mat_name: str,
        back_mat: str | None = None,
        ao: float = 0.92,
        front_norm_uv: bool = False,
        omit_faces: set[str] | None = None,
    ) -> None:
        x0, y0, z0 = float(mn.x), float(mn.y), float(mn.z)
        x1, y1, z1 = float(mx.x), float(mx.y), float(mx.z)
        if (x1 - x0) < 1e-4 or (y1 - y0) < 1e-4 or (z1 - z0) < 1e-4:
            return
        skip = set()  # Keep every LOD1 sub-solid closed/watertight (zero open edges)
        # Front (+Z)
        if "+z" not in skip:
            self._add_quad(
                [Vector((x0, y0, z1)), Vector((x1, y0, z1)), Vector((x1, y1, z1)), Vector((x0, y1, z1))],
                Vector((0.0, 0.0, 1.0)),
                mat_name,
                ao=ao,
                norm_uv=front_norm_uv,
            )
        # Back (-Z)
        if "-z" not in skip:
            self._add_quad(
                [Vector((x1, y0, z0)), Vector((x0, y0, z0)), Vector((x0, y1, z0)), Vector((x1, y1, z0))],
                Vector((0.0, 0.0, -1.0)),
                back_mat or mat_name,
                ao=min(ao, 0.85),
            )
        # Left (-X)
        if "-x" not in skip:
            self._add_quad(
                [Vector((x0, y0, z0)), Vector((x0, y0, z1)), Vector((x0, y1, z1)), Vector((x0, y1, z0))],
                Vector((-1.0, 0.0, 0.0)),
                mat_name,
                ao=min(ao, 0.82),
            )
        # Right (+X)
        if "+x" not in skip:
            self._add_quad(
                [Vector((x1, y0, z1)), Vector((x1, y0, z0)), Vector((x1, y1, z0)), Vector((x1, y1, z1))],
                Vector((1.0, 0.0, 0.0)),
                mat_name,
                ao=min(ao, 0.82),
            )
        # Top (+Y)
        if "+y" not in skip:
            self._add_quad(
                [Vector((x0, y1, z1)), Vector((x1, y1, z1)), Vector((x1, y1, z0)), Vector((x0, y1, z0))],
                Vector((0.0, 1.0, 0.0)),
                mat_name,
                ao=min(1.0, ao + 0.04),
            )
        # Bottom (-Y)
        if "-y" not in skip:
            self._add_quad(
                [Vector((x0, y0, z0)), Vector((x1, y0, z0)), Vector((x1, y0, z1)), Vector((x0, y0, z1))],
                Vector((0.0, -1.0, 0.0)),
                mat_name,
                ao=min(ao, 0.72),
            )

    def add_front_quad(
        self,
        x0: float,
        y0: float,
        x1: float,
        y1: float,
        z: float,
        mat_name: str,
        ao: float = 0.88,
        norm_uv: bool = False,
    ) -> None:
        if (x1 - x0) < 1e-4 or (y1 - y0) < 1e-4:
            return
        # Emit a thin closed 1.2 cm box so LOD1 glass panes stay strictly watertight (open_edges=0)
        self.add_box(
            Vector((x0, y0, z - 0.012)),
            Vector((x1, y1, z)),
            mat_name,
            back_mat="metal_dark" if "metal_dark" in self.mat_map else mat_name,
            ao=ao,
            front_norm_uv=norm_uv,
        )

    def to_object(self, name: str) -> bpy.types.Object:
        bmesh.ops.triangulate(self.bm, faces=self.bm.faces[:])
        mesh = bpy.data.meshes.new(name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for mat_name in self.mat_order:
            mesh.materials.append(self.mat_map[mat_name])
        obj = bpy.data.objects.new(name, mesh)
        bpy.context.collection.objects.link(obj)
        return obj


def _mat_bounds(objects: list[bpy.types.Object]) -> tuple[dict[str, tuple[Vector, Vector]], dict[str, tuple[Vector, Vector]], dict[str, list[tuple[Vector, Vector]]], dict[str, bpy.types.Material], int]:
    """Extract per-material glTF AABBs, projecting-subset AABBs (max_z > 0.03),
    X-split connected clusters (for paired shutters), and material refs."""
    mat_map: dict[str, bpy.types.Material] = {}
    mat_pts: dict[str, list[Vector]] = {}
    mat_proj_pts: dict[str, list[Vector]] = {}
    total_tris = 0

    for obj in objects:
        if obj.type != "MESH":
            continue
        mesh = obj.data
        mw = obj.matrix_world
        for poly in mesh.polygons:
            if len(poly.vertices) >= 3:
                total_tris += len(poly.vertices) - 2
            mat = mesh.materials[poly.material_index] if poly.material_index < len(mesh.materials) else None
            if mat is None:
                continue
            mname = mat.name.split(".")[0]
            mat_map.setdefault(mname, mat)
            pts = mat_pts.setdefault(mname, [])
            fps = [b2g(mw @ mesh.vertices[vi].co) for vi in poly.vertices]
            pts.extend(fps)
            if max(p.z for p in fps) > 0.03:
                mat_proj_pts.setdefault(mname, []).extend(fps)

    bounds: dict[str, tuple[Vector, Vector]] = {}
    proj_bounds: dict[str, tuple[Vector, Vector]] = {}
    clusters: dict[str, list[tuple[Vector, Vector]]] = {}

    for mname, pts in mat_pts.items():
        mn = Vector((min(p.x for p in pts), min(p.y for p in pts), min(p.z for p in pts)))
        mx = Vector((max(p.x for p in pts), max(p.y for p in pts), max(p.z for p in pts)))
        bounds[mname] = (mn, mx)

        if mname in mat_proj_pts:
            ppts = mat_proj_pts[mname]
            proj_bounds[mname] = (
                Vector((min(p.x for p in ppts), min(p.y for p in ppts), min(p.z for p in ppts))),
                Vector((max(p.x for p in ppts), max(p.y for p in ppts), max(p.z for p in ppts))),
            )

        if mname == "shutter_primary":
            # Split left/right shutters if there's an opening gap across X=0
            left = [p for p in pts if p.x < -0.15]
            right = [p for p in pts if p.x > 0.15]
            if left and right and (max(p.x for p in left) < min(p.x for p in right) - 0.10):
                l_mn = Vector((min(p.x for p in left), min(p.y for p in left), min(p.z for p in left)))
                l_mx = Vector((max(p.x for p in left), max(p.y for p in left), max(p.z for p in left)))
                r_mn = Vector((min(p.x for p in right), min(p.y for p in right), min(p.z for p in right)))
                r_mx = Vector((max(p.x for p in right), max(p.y for p in right), max(p.z for p in right)))
                clusters[mname] = [(l_mn, l_mx), (r_mn, r_mx)]
            else:
                clusters[mname] = [(mn, mx)]
        else:
            clusters[mname] = [(mn, mx)]

    return bounds, proj_bounds, clusters, mat_map, total_tris


def _overall_bounds(bounds: dict[str, tuple[Vector, Vector]]) -> tuple[Vector, Vector]:
    all_mn = [v[0] for v in bounds.values()]
    all_mx = [v[1] for v in bounds.values()]
    return (
        Vector((min(v.x for v in all_mn), min(v.y for v in all_mn), min(v.z for v in all_mn))),
        Vector((max(v.x for v in all_mx), max(v.y for v in all_mx), max(v.z for v in all_mx))),
    )


def _shell_back_z(bounds: dict[str, tuple[Vector, Vector]]) -> float:
    if "interior_plaster" in bounds:
        return bounds["interior_plaster"][0].z
    if "wall_primary" in bounds:
        return bounds["wall_primary"][0].z
    return -0.45


def bake_lod1_for_glb(glb_path: Path, out_path: Path) -> tuple[int, int]:
    bpy.ops.wm.read_factory_settings(use_empty=True)
    bpy.ops.import_scene.gltf(filepath=str(glb_path))
    imported = list(bpy.context.scene.objects)
    bounds, proj_bounds, clusters, mat_map, src_tris = _mat_bounds(imported)

    stem = glb_path.stem
    ovr_mn, ovr_mx = _overall_bounds(bounds)
    back_z = _shell_back_z(bounds)
    front_z = 0.0
    if "wall_primary" in bounds:
        front_z = bounds["wall_primary"][1].z

    # Solid shell X/Y bounds from exact base GLB structural envelope
    x0, x1 = ovr_mn.x, ovr_mx.x
    is_ground_base = stem.endswith("_ground_shop") or stem.endswith("_ground_arch_no_awning")
    if "wall_primary" in bounds:
        wx0, wx1 = bounds["wall_primary"][0].x, bounds["wall_primary"][1].x
        # Use wall X extent unless full-bay plinth/stone extends wider (ground_shop/ground_arch_no_awning/corner_pilaster)
        if is_ground_base or stem.endswith("_corner_pilaster"):
            x0, x1 = min(x0, wx0), max(x1, wx1)
        else:
            x0, x1 = wx0, wx1
    y0, y1 = ovr_mn.y, ovr_mx.y
    if "plinth_stone" in bounds and is_ground_base:
        y0 = min(y0, bounds["plinth_stone"][0].y)

    # Clear imported objects after extracting bounds/materials (keep materials alive)
    for m in mat_map.values():
        m.use_fake_user = True
        m.use_backface_culling = True
    for obj in imported:
        bpy.data.objects.remove(obj, do_unlink=True)

    # Pick exact wall material matching the base piece
    wall_mat = "wall_primary" if "wall_primary" in mat_map else next(iter(mat_map))
    back_mat = "interior_plaster" if "interior_plaster" in mat_map else wall_mat

    b = Lod1Builder(mat_map)

    if stem.endswith("_wall_solid") or stem.endswith("_corner_pilaster"):
        # Clean watertight shell block (12 tris) — zero holes at seams
        b.add_box(Vector((x0, y0, back_z)), Vector((x1, y1, front_z)), wall_mat, back_mat=back_mat, ao=0.94)
        # On corner_pilaster, only extrude a projecting stone quoin/pilaster when stone_trim
        # actually projects proud of the main wall face (e.g. oldtown_heritage rusticated quoins).
        # Anchor it back into wall_primary as a closed watertight box (never a floating quad).
        if stem.endswith("_corner_pilaster") and "stone_trim" in proj_bounds:
            s_mn, s_mx = proj_bounds["stone_trim"]
            if s_mx.z > front_z + 0.015 and (s_mx.y - s_mn.y) > 0.25 * (y1 - y0):
                b.add_box(
                    Vector((max(x0, s_mn.x), max(y0, s_mn.y), front_z - 0.005)),
                    Vector((min(x1, s_mx.x), min(y1, s_mx.y), s_mx.z)),
                    "stone_trim",
                    ao=0.90,
                    omit_faces={"-z"},
                )

    elif stem.endswith("_cornice_eave"):
        # Wall frieze backing + projecting soffit slab (24 tris total vs 156-276)
        b.add_box(Vector((x0, y0, back_z)), Vector((x1, y1, front_z)), wall_mat, back_mat=back_mat, ao=0.90)
        if "metal_dark" in bounds:
            m_mn, m_mx = bounds["metal_dark"]
            b.add_box(
                Vector((x0, max(y0, m_mn.y), front_z)),
                Vector((x1, min(y1, m_mx.y), max(front_z + 0.12, m_mx.z))),
                "metal_dark",
                ao=0.72,
                omit_faces={"-z"},
            )
        elif "stone_trim" in bounds:
            s_mn, s_mx = bounds["stone_trim"]
            b.add_box(
                Vector((x0, max(y0, s_mn.y), front_z)),
                Vector((x1, min(y1, s_mx.y), max(front_z + 0.12, s_mx.z))),
                "stone_trim",
                ao=0.80,
                omit_faces={"-z"},
            )

    elif is_ground_base:
        # Solid wall backing covering full height including sub-sill skirt (12 tris, zero holes)
        if "plinth_stone" in bounds:
            p_mn, p_mx = bounds["plinth_stone"]
            plinth_top = min(p_mx.y, max(y0 + 0.25, 0.45))
            # Sub-sill granite plinth
            b.add_box(
                Vector((x0, y0, back_z)),
                Vector((x1, plinth_top, max(front_z, p_mx.z))),
                "plinth_stone",
                back_mat=back_mat,
                ao=0.82,
            )
            # Upper wall slab above plinth
            b.add_box(
                Vector((x0, plinth_top, back_z)),
                Vector((x1, y1, front_z)),
                wall_mat,
                back_mat=back_mat,
                ao=0.94,
            )
        else:
            b.add_box(Vector((x0, y0, back_z)), Vector((x1, y1, front_z)), wall_mat, back_mat=back_mat, ao=0.92)

        # Crisp storefront glass pane at outer plane +0.015m with normalized [0,1]x[0,1] UV
        if "window_glass" in bounds:
            g_mn, g_mx = bounds["window_glass"]
            b.add_front_quad(g_mn.x, g_mn.y, g_mx.x, g_mx.y, front_z + 0.02, "window_glass", ao=0.68, norm_uv=True)

        # Awning canopy box (distinctive street-level silhouette!)
        if "awning_primary" in bounds:
            a_mn, a_mx = bounds["awning_primary"]
            b.add_box(
                Vector((a_mn.x, max(a_mn.y, a_mx.y - 0.14), front_z)),
                Vector((a_mx.x, a_mx.y, max(front_z + 0.15, a_mx.z))),
                "awning_primary",
                ao=0.86,
                omit_faces={"-z"},
            )

    else:
        # wall_window_a, wall_window_b, wall_balcony
        # Solid closed backing shell — guaranteed watertight, zero holes behind kit bays
        b.add_box(Vector((x0, y0, back_z)), Vector((x1, y1, front_z)), wall_mat, back_mat=back_mat, ao=0.95)

        # Single flat window glass quad on the outer facade (+0.02 m) with normalized [0,1] UV
        # so dark interior-mapping still renders crisp windows at 60-160 m with ZERO cutout tris!
        if "window_glass" in bounds:
            g_mn, g_mx = bounds["window_glass"]
            b.add_front_quad(g_mn.x, g_mn.y, g_mx.x, g_mx.y, front_z + 0.02, "window_glass", ao=0.68, norm_uv=True)
            # Crisp projecting stone sill box directly under window (adds real depth at 60-200 m)
            sill_h = 0.09
            sill_pad = 0.07
            b.add_box(
                Vector((max(x0, g_mn.x - sill_pad), max(y0, g_mn.y - sill_h), front_z)),
                Vector((min(x1, g_mx.x + sill_pad), g_mn.y, front_z + 0.07)),
                "stone_trim" if "stone_trim" in mat_map else wall_mat,
                ao=0.86,
                omit_faces={"-z"},
            )

        # Simplified shutters (thin 3D slabs flanking window instead of 224-tri louvers)
        if "shutter_primary" in clusters:
            for s_mn, s_mx in clusters["shutter_primary"]:
                if "window_glass" in bounds:
                    g_mn, g_mx = bounds["window_glass"]
                    # Top transom / roller box sitting ABOVE the window glass (e.g. vissigen_concrete_wall_window_a):
                    # keep it as a single horizontal transom box instead of fabricating fake side shutters.
                    if s_mn.y >= g_mx.y - 0.05:
                        b.add_box(
                            Vector((max(x0, s_mn.x), max(y0, s_mn.y), front_z)),
                            Vector((min(x1, s_mx.x), min(y1, s_mx.y), front_z + 0.045)),
                            "shutter_primary",
                            ao=0.84,
                            omit_faces={"-z"},
                        )
                        continue
                    # Vertical tilted/half-closed shutters spanning across the window opening
                    # (e.g. oldtown_heritage_wall_window_b): represent as flanking open shutters so
                    # windows stay readable at 60-200 m instead of getting painted over.
                    if s_mx.x > g_mn.x + 0.05 and s_mn.x < g_mx.x - 0.05:
                        sh_span_y = s_mx.y - s_mn.y
                        g_span_y = max(0.1, g_mx.y - g_mn.y)
                        if sh_span_y >= 0.55 * g_span_y:
                            sh_w = min(0.38, max(0.22, (g_mn.x - x0) - 0.02))
                            if g_mn.x - sh_w >= x0:
                                b.add_box(
                                    Vector((g_mn.x - sh_w, max(y0, s_mn.y), front_z)),
                                    Vector((g_mn.x - 0.01, min(y1, s_mx.y), front_z + 0.045)),
                                    "shutter_primary",
                                    ao=0.84,
                                    omit_faces={"-z"},
                                )
                            if g_mx.x + sh_w <= x1:
                                b.add_box(
                                    Vector((g_mx.x + 0.01, max(y0, s_mn.y), front_z)),
                                    Vector((g_mx.x + sh_w, min(y1, s_mx.y), front_z + 0.045)),
                                    "shutter_primary",
                                    ao=0.84,
                                    omit_faces={"-z"},
                                )
                        continue
                b.add_box(
                    Vector((max(x0, s_mn.x), max(y0, s_mn.y), front_z)),
                    Vector((min(x1, s_mx.x), min(y1, s_mx.y), front_z + 0.045)),
                    "shutter_primary",
                    ao=0.84,
                    omit_faces={"-z"},
                )

        # Balcony slab + connected 3-sided U-rail returning to wall (zero floating wires!)
        # Strictly use PROJECTING subset (max_z > 0.03) so recessed wall concrete (vissigen_concrete)
        # and upper door/window frames (swiss_crepis, vissigen_concrete) never contaminate slab/rail bounds.
        if stem.endswith("_wall_balcony") and "concrete_slab" in proj_bounds:
            c_mn, c_mx = proj_bounds["concrete_slab"]
            bx0 = max(x0, c_mn.x)
            bx1 = min(x1, c_mx.x)
            by0 = max(y0, c_mn.y)
            by1 = min(y0 + 0.35, max(by0 + 0.10, c_mx.y))
            slab_z1 = max(front_z + 0.16, c_mx.z)
            b.add_box(
                Vector((bx0, by0, front_z)),
                Vector((bx1, by1, slab_z1)),
                "concrete_slab",
                ao=0.84,
                omit_faces={"-z"},
            )
            # Connected U-rail: front handrail + left/right side return bars anchored at front_z
            # plus slim corner posts resting squarely on the deck slab.
            if "metal_dark" in proj_bounds:
                m_mn, m_mx = proj_bounds["metal_dark"]
                rail_y1 = min(by1 + 1.20, max(by1 + 0.80, m_mx.y))
                rail_y0 = max(by1 + 0.02, rail_y1 - 0.08)
                t_bar = 0.06
                b.add_box(
                    Vector((bx0, rail_y0, slab_z1 - t_bar)),
                    Vector((bx1, rail_y1, slab_z1)),
                    "metal_dark",
                    ao=0.65,
                )
                b.add_box(
                    Vector((bx0, by1, slab_z1 - t_bar)),
                    Vector((bx0 + t_bar, rail_y0, slab_z1)),
                    "metal_dark",
                    ao=0.62,
                )
                b.add_box(
                    Vector((bx1 - t_bar, by1, slab_z1 - t_bar)),
                    Vector((bx1, rail_y0, slab_z1)),
                    "metal_dark",
                    ao=0.62,
                )
                b.add_box(
                    Vector((bx0, rail_y0, front_z)),
                    Vector((bx0 + t_bar, rail_y1, slab_z1 - t_bar)),
                    "metal_dark",
                    ao=0.65,
                    omit_faces={"-z", "+z"},
                )
                b.add_box(
                    Vector((bx1 - t_bar, rail_y0, front_z)),
                    Vector((bx1, rail_y1, slab_z1 - t_bar)),
                    "metal_dark",
                    ao=0.65,
                    omit_faces={"-z", "+z"},
                )

    out_obj = b.to_object(f"{stem}_lod1")
    out_tris = sum(max(0, len(p.vertices) - 2) for p in out_obj.data.polygons)

    bpy.ops.object.select_all(action="DESELECT")
    out_obj.select_set(True)
    bpy.context.view_layer.objects.active = out_obj
    out_path.parent.mkdir(parents=True, exist_ok=True)
    bpy.ops.export_scene.gltf(
        filepath=str(out_path),
        export_format="GLB",
        use_selection=True,
        export_yup=True,
        export_apply=True,
        export_texcoords=True,
        export_normals=True,
        export_materials="EXPORT",
        export_all_vertex_colors=True,
        export_active_vertex_color_when_no_material=True,
    )
    return src_tris, out_tris


def parse_args() -> argparse.Namespace:
    argv = sys.argv
    if "--" in argv:
        argv = argv[argv.index("--") + 1 :]
    else:
        argv = []
    parser = argparse.ArgumentParser(description="Bake LOD1 proxy GLBs from base Sion Brokkr kits.")
    parser.add_argument("--kits-dir", type=Path, required=True)
    parser.add_argument("--only", type=str, default="", help="Optional exact stem to bake (avoids touching prop kits).")
    return parser.parse_args(argv)


def main() -> int:
    args = parse_args()
    kits_dir: Path = args.kits_dir.resolve()
    if not kits_dir.is_dir():
        print(f"ERROR: kits dir not found: {kits_dir}", file=sys.stderr)
        return 1

    base_glbs = sorted(p for p in kits_dir.rglob("*.glb") if not p.stem.endswith("_lod1"))
    if args.only:
        base_glbs = [p for p in base_glbs if p.stem == args.only]
        if not base_glbs:
            print(f"ERROR: no GLB matching stem '{args.only}' in {kits_dir}", file=sys.stderr)
            return 1
    elif len(base_glbs) != 28:
        print(f"WARNING: expected 28 base GLBs, found {len(base_glbs)}", file=sys.stderr)

    tot_src = 0
    tot_out = 0
    tot_bytes = 0
    for src in base_glbs:
        dst = src.with_name(f"{src.stem}_lod1.glb")
        src_tris, out_tris = bake_lod1_for_glb(src, dst)
        sz = dst.stat().st_size
        tot_src += src_tris
        tot_out += out_tris
        tot_bytes += sz
        ratio = (src_tris / max(1, out_tris))
        print(f"{dst.name:52s} {src_tris:4d} -> {out_tris:3d} tris ({ratio:5.1f}x)  {sz:5d} B")

    print(f"TOTAL: {len(base_glbs)} LOD1 GLBs  {tot_src:,} -> {tot_out:,} tris ({tot_src / max(1, tot_out):.1f}x)  {tot_bytes / 1024:.1f} KiB")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
