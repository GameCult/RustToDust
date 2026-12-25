"""Deterministic Blender 5.3.1 prop generator & streets_sion.rstr placement sampler
for Sion Zone 4: Rue du Grand-Pont / Hotel de Ville / La Grenette / Fontaine du Lion.

Authors 5 watertight, closed 2-manifold glTF 2.0 (.glb) props with doubleSided: false,
outward-wound normals, metric TEXCOORD_0 UVs (1 UV = 1 m), and semantic PBR material
names wired directly into client/SionCuratedPropsRenderer.cs:

  1. grand_pont_fontaine_du_lion.glb     - Octagonal Valais limestone basin, 8 scroll
                                           buttresses, rosette/diamond panels, fluted
                                           column, bronze spouts, water disc, bronze
                                           toad, sculpted lion holding Sion shield
  2. grand_pont_prismatic_lamp.glb       - Tapered fluted anthracite pedestrian post
                                           with flared prismatic luminaire & rain cap
  3. grand_pont_chained_bollards.glb     - Pair of turned Valais granite bollards
                                           linked by sagged forged-iron catenary chain
  4. grand_pont_bistro_terrace.glb       - Slatted larch & cast-iron bistro cafe table,
                                           2 curved-slat chairs & A-frame chalkboard
  5. grand_pont_heritage_sign_kiosk.glb  - Pedestal glass civic info vitrine kiosk with
                                           cantilevered scrolled wrought-iron sign arm

Coordinate contract (glTF Y-up exported via export_yup=True):
  +X = right, +Y = up (ground Y = 0.0, slope anchor skirts <= -0.08 m), +Z = front.
  Internal glTF -> Blender transform: (x, y, z) -> (x, -z, y).

Usage:
  blender --background --factory-startup --python tools/maps/sion/props/build_rue_du_grand_pont.py -- \
      --out-dir assets/kits/sion/props/rue_du_grand_pont \
      --sheet-dir <scratch_dir>

Placement generation (standalone with F:\\Temp\\sion-venv\\Scripts\\python.exe):
  python tools/maps/sion/props/build_rue_du_grand_pont.py --placements-only \
      --out-dir assets/kits/sion/props/rue_du_grand_pont
"""
from __future__ import annotations

import argparse
import json
import math
import struct
import sys
import zlib
from collections import Counter
from pathlib import Path
from typing import Sequence

REPO_ROOT = Path(__file__).resolve().parents[4]

# ---------------------------------------------------------------------------
# Semantic PBR materials (EXACT names wired in SionCuratedPropsRenderer.cs!)
# ---------------------------------------------------------------------------
SEMANTIC_MATERIALS: dict[str, tuple[tuple[float, float, float, float], float, float, float]] = {
    # name:                 (linear RGBA,                   metallic, roughness, emission_strength)
    "stone_trim":           ((0.46, 0.43, 0.38, 1.0),       0.02,     0.84,      0.0),   # Valais carved limestone / granite
    "plinth_stone":         ((0.26, 0.25, 0.23, 1.0),       0.02,     0.90,      0.0),   # Stepped base granite plinth
    "wet_stone_ao":         ((0.072, 0.068, 0.064, 1.0),      0.02,     0.22,      0.0),   # Damp dark porphyry splash-zone / contact-AO skirt
    "water_arc":            ((0.78, 0.88, 0.90, 1.0),       0.06,     0.08,      0.0),   # Shimmering fountain water stream arc
    "concrete_slab":        ((0.36, 0.35, 0.32, 1.0),       0.02,     0.86,      0.0),   # Map poster blocks / stone infill
    "cast_iron":            ((0.055, 0.055, 0.058, 1.0),    0.78,     0.44,      0.0),   # Forged iron chains, scrolls, frames
    "metal_dark":           ((0.048, 0.050, 0.054, 1.0),    0.74,     0.40,      0.0),   # Anthracite tapered streetlamp post
    "bronze_patina":        ((0.12, 0.105, 0.080, 1.0),     0.78,     0.38,      0.0),   # Weathered bronze spouts / lion / trim
    "railing_green_grey":   ((0.11, 0.16, 0.135, 1.0),      0.56,     0.48,      0.0),   # Verdigris patinated bronze accents
    "brass_gilt":           ((0.68, 0.50, 0.20, 1.0),       0.88,     0.28,      0.0),   # Gilt finial / brass hinges / medallion
    "brass_nozzle":         ((0.62, 0.46, 0.20, 1.0),       0.88,     0.30,      0.0),   # Fountain water spout nozzle
    "timber_warm":          ((0.32, 0.19, 0.095, 1.0),      0.00,     0.72,      0.0),   # Oiled Valais larch timber slats
    "water_dark":           ((0.032, 0.090, 0.115, 1.0),    0.12,     0.05,      0.0),   # Fountain basin alpine water disc
    "window_glass":         ((0.40, 0.52, 0.58, 0.42),      0.06,     0.08,      0.0),   # Prismatic luminaire & kiosk glass
    "lamp_emissive":        ((0.98, 0.90, 0.72, 1.0),       0.00,     0.22,      1.3),   # Warm frosted LED optical core
    "display_dark":         ((0.028, 0.032, 0.038, 1.0),    0.16,     0.26,      0.0),   # Slate chalkboard panel
    "shelter_cream":        ((0.68, 0.61, 0.48, 1.0),       0.00,     0.80,      0.0),   # Civic map parchment / signboard face
    "frame_light":          ((0.76, 0.74, 0.70, 1.0),       0.04,     0.46,      0.0),   # Sion shield white field / white stripe
    "swiss_red":            ((0.52, 0.045, 0.045, 1.0),     0.08,     0.42,      0.0),   # Valais / Sion heraldic red
}

GLB_MAGIC = 0x46546C67
GLB_VERSION = 2
CHUNK_JSON = 0x4E4F534A
CHUNK_BIN = 0x004E4942


def enforce_glb_double_sided_false(glb_path: Path) -> dict:
    """Guarantee doubleSided: false on every material in the GLB JSON chunk and return GLB metrics."""
    data = glb_path.read_bytes()
    magic, version, total_len = struct.unpack_from("<III", data, 0)
    if magic != GLB_MAGIC or version != GLB_VERSION:
        raise ValueError(f"Invalid GLB header in {glb_path}")

    off = 12
    chunks: list[tuple[int, bytes]] = []
    while off < total_len:
        c_len, c_type = struct.unpack_from("<II", data, off)
        off += 8
        c_bytes = data[off : off + c_len]
        off += c_len
        chunks.append((c_type, c_bytes))

    new_chunks: list[tuple[int, bytes]] = []
    gltf_json = None
    for c_type, c_bytes in chunks:
        if c_type == CHUNK_JSON:
            gltf_json = json.loads(c_bytes.decode("utf-8").rstrip(" \t\r\n\x00"))
            for mat in gltf_json.get("materials", []):
                mat["doubleSided"] = False
            enc = json.dumps(gltf_json, separators=(",", ":")).encode("utf-8")
            pad = (4 - (len(enc) % 4)) % 4
            c_bytes = enc + (b" " * pad)
        new_chunks.append((c_type, c_bytes))

    body = bytearray()
    for c_type, c_bytes in new_chunks:
        body += struct.pack("<II", len(c_bytes), c_type)
        body += c_bytes
    header = struct.pack("<III", GLB_MAGIC, GLB_VERSION, 12 + len(body))
    glb_path.write_bytes(header + bytes(body))

    assert gltf_json is not None
    mats = gltf_json.get("materials", [])
    return {
        "bytes": glb_path.stat().st_size,
        "materialCount": len(mats),
        "allDoubleSidedFalse": all(m.get("doubleSided") is False for m in mats),
        "materials": [m.get("name", "?") for m in mats],
    }


# ---------------------------------------------------------------------------
# Blender-side Geometry Construction
# ---------------------------------------------------------------------------

def build_all_props_in_blender(out_dir: Path, sheet_dir: Path | None) -> list[dict]:
    import bmesh
    import bpy
    from mathutils import Matrix, Vector

    def g2b(p: Sequence[float]) -> Vector:
        return Vector((float(p[0]), -float(p[2]), float(p[1])))

    def clear_scene():
        bpy.ops.wm.read_factory_settings(use_empty=True)

    def ensure_materials() -> dict[str, bpy.types.Material]:
        mats: dict[str, bpy.types.Material] = {}
        for name, (rgba, metallic, roughness, emit) in SEMANTIC_MATERIALS.items():
            mat = bpy.data.materials.get(name) or bpy.data.materials.new(name=name)
            mat.use_nodes = True
            mat.diffuse_color = rgba
            mat.use_backface_culling = True
            nt = mat.node_tree
            bsdf = next((n for n in nt.nodes if n.type == "BSDF_PRINCIPLED"), None)
            if bsdf is None:
                nt.nodes.clear()
                out = nt.nodes.new("ShaderNodeOutputMaterial")
                bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
                nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
            bsdf.inputs["Base Color"].default_value = rgba
            bsdf.inputs["Metallic"].default_value = metallic
            bsdf.inputs["Roughness"].default_value = roughness
            if rgba[3] < 0.999 and "Alpha" in bsdf.inputs:
                bsdf.inputs["Alpha"].default_value = rgba[3]
                if hasattr(mat, "blend_method"):
                    try:
                        mat.blend_method = "BLEND"
                    except Exception:
                        pass
            if "Specular IOR Level" in bsdf.inputs:
                bsdf.inputs["Specular IOR Level"].default_value = (
                    0.88 if name in ("water_dark", "window_glass") else 0.50
                )
            if emit > 0.0 and "Emission Color" in bsdf.inputs and "Emission Strength" in bsdf.inputs:
                bsdf.inputs["Emission Color"].default_value = (rgba[0], rgba[1], rgba[2], 1.0)
                bsdf.inputs["Emission Strength"].default_value = emit
            mats[name] = mat
        return mats

    class PropBuilder:
        """Strictly closed, outward-wound 2-manifold builder in glTF Y-up space."""

        def __init__(self, name: str, mats: dict[str, bpy.types.Material]):
            self.name = name
            self.mats = mats
            self.mat_order: list[str] = []
            self.mat_map: dict[str, int] = {}
            self.bm = bmesh.new()
            self.uv_layer = self.bm.loops.layers.uv.new("UVMap")
            self.col_layer = self.bm.loops.layers.color.new("Col")

        def mat_idx(self, mat_name: str) -> int:
            if mat_name not in self.mats:
                raise ValueError(f"Unknown semantic material: {mat_name}")
            idx = self.mat_map.get(mat_name)
            if idx is None:
                idx = len(self.mat_order)
                self.mat_order.append(mat_name)
                self.mat_map[mat_name] = idx
            return idx

        @staticmethod
        def _tangent_frame(n_g: Vector) -> tuple[Vector, Vector]:
            n = n_g.normalized()
            ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
            if az >= ax and az >= ay:
                t = Vector((0.0, 1.0, 0.0)).cross(n).normalized()
                b = n.cross(t).normalized()
            elif ax >= ay:
                t = Vector((0.0, 1.0, 0.0)).cross(n).normalized()
                b = n.cross(t).normalized()
            else:
                t = Vector((1.0, 0.0, 0.0)) if n.y >= 0.0 else Vector((-1.0, 0.0, 0.0))
                b = n.cross(t).normalized()
            return t, b

        @staticmethod
        def _signed_volume(faces_pts: list[list[Vector]]) -> float:
            vol = 0.0
            for pts in faces_pts:
                p0 = pts[0]
                for i in range(1, len(pts) - 1):
                    vol += p0.dot(pts[i].cross(pts[i + 1])) / 6.0
            return vol

        def _apply_metric_uv(self, face: bmesh.types.BMFace, pts_g: list[Vector], ao: float, mat_name: str):
            n_g = Vector((0.0, 0.0, 0.0))
            m = len(pts_g)
            for i in range(m):
                p0 = pts_g[i]
                p1 = pts_g[(i + 1) % m]
                n_g.x += (p0.y - p1.y) * (p0.z + p1.z)
                n_g.y += (p0.z - p1.z) * (p0.x + p1.x)
                n_g.z += (p0.x - p1.x) * (p0.y + p1.y)
            n_g = Vector((0.0, 1.0, 0.0)) if n_g.length_squared < 1e-18 else n_g.normalized()
            t, b = self._tangent_frame(n_g)
            face.material_index = self.mat_idx(mat_name)
            av = max(0.0, min(1.0, float(ao)))
            for i, loop in enumerate(face.loops):
                p = pts_g[i]
                loop[self.uv_layer].uv = (p.dot(t), p.dot(b))
                loop[self.col_layer] = (1.0, 1.0, av, 1.0)

        def add_closed_polyhedron(
            self,
            verts_g: list[Sequence[float]],
            faces_idx: list[tuple[int, ...]],
            face_mats: list[str] | str,
            face_ao: list[float] | float = 0.94,
            smooth_faces: set[int] | None = None,
        ):
            vg = [Vector((float(p[0]), float(p[1]), float(p[2]))) for p in verts_g]
            f_pts = [[vg[i] for i in f] for f in faces_idx]
            flip = self._signed_volume(f_pts) < 0.0
            bverts = [self.bm.verts.new(g2b(p)) for p in vg]
            for fi, idxs in enumerate(faces_idx):
                mat_name = face_mats[fi] if isinstance(face_mats, list) else face_mats
                ao_val = face_ao[fi] if isinstance(face_ao, list) else face_ao
                if flip:
                    idxs = tuple(reversed(idxs))
                pts = [vg[i] for i in idxs]
                face = self.bm.faces.new([bverts[i] for i in idxs])
                self._apply_metric_uv(face, pts, ao_val, mat_name)
                face.smooth = bool(smooth_faces and fi in smooth_faces)

        def add_box(
            self,
            x0: float, y0: float, z0: float,
            x1: float, y1: float, z1: float,
            mat: str,
            ao: float = 0.94,
            xform: Matrix | None = None,
        ):
            verts = [
                Vector((x0, y0, z0)), Vector((x1, y0, z0)),
                Vector((x1, y1, z0)), Vector((x0, y1, z0)),
                Vector((x0, y0, z1)), Vector((x1, y0, z1)),
                Vector((x1, y1, z1)), Vector((x0, y1, z1)),
            ]
            if xform is not None:
                verts = [xform @ v for v in verts]
            faces = [
                (4, 5, 6, 7), (1, 0, 3, 2),
                (5, 1, 2, 6), (0, 4, 7, 3),
                (7, 6, 2, 3), (0, 1, 5, 4),
            ]
            self.add_closed_polyhedron(verts, faces, mat, ao)

        def add_chamfer_box(
            self,
            cx: float, y0: float, cz: float,
            hx: float, hy: float, hz: float,
            ch: float,
            mat: str,
            ao: float = 0.94,
            xform: Matrix | None = None,
        ):
            ch = min(ch, hx * 0.4, hz * 0.4, hy * 0.35)
            y1 = y0 + hy
            rings = [
                (y0,      hx - ch, hz - ch),
                (y0 + ch, hx,      hz),
                (y1 - ch, hx,      hz),
                (y1,      hx - ch, hz - ch),
            ]
            verts: list[Vector] = []
            for ry, rx, rz in rings:
                pts = [
                    (cx - rx + ch, ry, cz + rz),
                    (cx + rx - ch, ry, cz + rz),
                    (cx + rx,      ry, cz + rz - ch),
                    (cx + rx,      ry, cz - rz + ch),
                    (cx + rx - ch, ry, cz - rz),
                    (cx - rx + ch, ry, cz - rz),
                    (cx - rx,      ry, cz - rz + ch),
                    (cx - rx,      ry, cz + rz - ch),
                ]
                for p in pts:
                    v = Vector(p)
                    verts.append(xform @ v if xform is not None else v)
            n = 8
            faces: list[tuple[int, ...]] = [tuple(range(n - 1, -1, -1))]
            for ri in range(len(rings) - 1):
                b0, b1 = ri * n, (ri + 1) * n
                for i in range(n):
                    j = (i + 1) % n
                    faces.append((b0 + i, b0 + j, b1 + j, b1 + i))
            top = (len(rings) - 1) * n
            faces.append(tuple(range(top, top + n)))
            self.add_closed_polyhedron(verts, faces, mat, ao)

        def add_lathe(
            self,
            profile_ry: list[tuple[float, float]],
            segs: int,
            mat: str | list[str],
            ao: float = 0.94,
            smooth: bool = True,
            angle_offset: float = 0.0,
            cx: float = 0.0,
            cz: float = 0.0,
            xform: Matrix | None = None,
            cap_bottom_mat: str | None = None,
            cap_top_mat: str | None = None,
            flute_amp: float = 0.0,
            flute_count: int = 0,
            flute_y_range: tuple[float, float] | None = None,
        ):
            verts: list[Vector] = []
            for r, y in profile_ry:
                r = max(1e-4, float(r))
                in_flute = flute_amp != 0.0 and flute_count > 0 and (
                    flute_y_range is None or (flute_y_range[0] <= y <= flute_y_range[1])
                )
                for i in range(segs):
                    ang = angle_offset + (2.0 * math.pi * i) / segs
                    rf = r + (flute_amp * math.cos(flute_count * ang) if in_flute else 0.0)
                    v = Vector((cx + rf * math.cos(ang), float(y), cz + rf * math.sin(ang)))
                    verts.append(xform @ v if xform is not None else v)
            b_pole = len(verts)
            bp = Vector((cx, float(profile_ry[0][1]), cz))
            verts.append(xform @ bp if xform is not None else bp)
            t_pole = len(verts)
            tp = Vector((cx, float(profile_ry[-1][1]), cz))
            verts.append(xform @ tp if xform is not None else tp)

            faces: list[tuple[int, ...]] = []
            fmats: list[str] = []
            smooth_set: set[int] = set()
            default_mat = mat if isinstance(mat, str) else mat[0]
            for ri in range(len(profile_ry) - 1):
                rmat = mat[min(ri, len(mat) - 1)] if isinstance(mat, list) else mat
                b0, b1 = ri * segs, (ri + 1) * segs
                for i in range(segs):
                    j = (i + 1) % segs
                    fi = len(faces)
                    faces.append((b0 + i, b1 + i, b1 + j, b0 + j))
                    fmats.append(rmat)
                    if smooth:
                        smooth_set.add(fi)
            bmat = cap_bottom_mat or default_mat
            for i in range(segs):
                faces.append((b_pole, i, (i + 1) % segs))
                fmats.append(bmat)
            tmat = cap_top_mat or default_mat
            top = (len(profile_ry) - 1) * segs
            for i in range(segs):
                faces.append((t_pole, top + (i + 1) % segs, top + i))
                fmats.append(tmat)
            self.add_closed_polyhedron(verts, faces, fmats, ao, smooth_set)

        def add_prism_y(
            self,
            poly_xz: list[tuple[float, float]],
            y0: float,
            y1: float,
            mat: str,
            ao: float = 0.94,
            smooth_sides: bool = False,
            xform: Matrix | None = None,
        ):
            n = len(poly_xz)
            area = sum(
                poly_xz[i][0] * poly_xz[(i + 1) % n][1] - poly_xz[(i + 1) % n][0] * poly_xz[i][1]
                for i in range(n)
            )
            pts = list(poly_xz) if area < 0 else list(reversed(poly_xz))
            verts = [Vector((x, y0, z)) for x, z in pts] + [Vector((x, y1, z)) for x, z in pts]
            if xform is not None:
                verts = [xform @ v for v in verts]
            faces: list[tuple[int, ...]] = [tuple(range(n - 1, -1, -1)), tuple(range(n, 2 * n))]
            smooth_set: set[int] = set()
            for i in range(n):
                j = (i + 1) % n
                fi = len(faces)
                faces.append((i, j, n + j, n + i))
                if smooth_sides:
                    smooth_set.add(fi)
            self.add_closed_polyhedron(verts, faces, mat, ao, smooth_set)

        def add_hollow_ring_loft(
            self,
            ring_loops_xz_y: list[tuple[list[tuple[float, float]], float]],
            mat_loop: list[str] | str,
            ao: float = 0.94,
            smooth_quads: bool = False,
        ):
            m = len(ring_loops_xz_y)
            n = len(ring_loops_xz_y[0][0])
            verts = [Vector((x, y, z)) for poly, y in ring_loops_xz_y for x, z in poly]
            faces: list[tuple[int, ...]] = []
            fmats: list[str] = []
            smooth_set: set[int] = set()
            for ri in range(m):
                rn = (ri + 1) % m
                rmat = mat_loop[ri] if isinstance(mat_loop, list) else mat_loop
                b0, b1 = ri * n, rn * n
                for i in range(n):
                    j = (i + 1) % n
                    fi = len(faces)
                    faces.append((b0 + i, b0 + j, b1 + j, b1 + i))
                    fmats.append(rmat)
                    if smooth_quads:
                        smooth_set.add(fi)
            self.add_closed_polyhedron(verts, faces, fmats, ao, smooth_set)

        def add_tube(
            self,
            points: list[Sequence[float]],
            radius: float | list[float],
            segs: int,
            mat: str,
            ao: float = 0.92,
            smooth: bool = True,
            closed: bool = False,
            xform: Matrix | None = None,
            scale_yz: tuple[float, float] = (1.0, 1.0),
        ):
            pts = [Vector((float(p[0]), float(p[1]), float(p[2]))) for p in points]
            k = len(pts)
            radii = radius if isinstance(radius, list) else [float(radius)] * k
            tangents: list[Vector] = []
            for i in range(k):
                if closed:
                    t = pts[(i + 1) % k] - pts[(i - 1) % k]
                elif i == 0:
                    t = pts[1] - pts[0]
                elif i == k - 1:
                    t = pts[-1] - pts[-2]
                else:
                    t = (pts[i + 1] - pts[i]).normalized() + (pts[i] - pts[i - 1]).normalized()
                tangents.append(t.normalized() if t.length_squared > 1e-12 else Vector((0.0, 1.0, 0.0)))
            up_ref = Vector((0.0, 1.0, 0.0)) if abs(tangents[0].y) < 0.92 else Vector((1.0, 0.0, 0.0))
            normal = tangents[0].cross(up_ref).normalized()
            verts: list[Vector] = []
            for i in range(k):
                t = tangents[i]
                if i > 0:
                    prev_t = tangents[i - 1]
                    axis = prev_t.cross(t)
                    if axis.length_squared > 1e-10:
                        ang = math.acos(max(-1.0, min(1.0, prev_t.dot(t))))
                        normal = (Matrix.Rotation(ang, 3, axis.normalized()) @ normal).normalized()
                    normal = (normal - t * normal.dot(t)).normalized()
                binorm = t.cross(normal).normalized()
                r = radii[i]
                for j in range(segs):
                    a = 2.0 * math.pi * j / segs
                    p = pts[i] + r * (
                        math.cos(a) * scale_yz[0] * normal + math.sin(a) * scale_yz[1] * binorm
                    )
                    verts.append(xform @ p if xform is not None else p)
            faces: list[tuple[int, ...]] = []
            smooth_set: set[int] = set()
            ring_pairs = k if closed else k - 1
            for i in range(ring_pairs):
                inext = (i + 1) % k
                b0, b1 = i * segs, inext * segs
                for j in range(segs):
                    jn = (j + 1) % segs
                    fi = len(faces)
                    faces.append((b0 + j, b0 + jn, b1 + jn, b1 + j))
                    if smooth:
                        smooth_set.add(fi)
            if not closed:
                faces.append(tuple(range(segs - 1, -1, -1)))
                e = (k - 1) * segs
                faces.append(tuple(range(e, e + segs)))
            self.add_closed_polyhedron(verts, faces, mat, ao, smooth_set)

        def add_ellipsoid(
            self,
            center: Sequence[float],
            rx: float, ry: float, rz: float,
            mat: str,
            ao: float = 0.92,
            rings: int = 6,
            segs: int = 10,
            xform: Matrix | None = None,
        ):
            cx, cy, cz = center
            verts: list[Vector] = [Vector((cx, cy - ry, cz))]
            for ri in range(1, rings):
                theta = math.pi * ri / rings
                sy = -math.cos(theta)
                sr = math.sin(theta)
                for si in range(segs):
                    phi = 2.0 * math.pi * si / segs
                    verts.append(Vector((
                        cx + rx * sr * math.cos(phi),
                        cy + ry * sy,
                        cz + rz * sr * math.sin(phi),
                    )))
            top = len(verts)
            verts.append(Vector((cx, cy + ry, cz)))
            if xform is not None:
                verts = [xform @ v for v in verts]
            faces: list[tuple[int, ...]] = []
            smooth_set: set[int] = set()
            for si in range(segs):
                sn = (si + 1) % segs
                smooth_set.add(len(faces))
                faces.append((0, 1 + sn, 1 + si))
            for ri in range(rings - 2):
                b0, b1 = 1 + ri * segs, 1 + (ri + 1) * segs
                for si in range(segs):
                    sn = (si + 1) % segs
                    smooth_set.add(len(faces))
                    faces.append((b0 + si, b0 + sn, b1 + sn, b1 + si))
            lb = 1 + (rings - 2) * segs
            for si in range(segs):
                sn = (si + 1) % segs
                smooth_set.add(len(faces))
                faces.append((top, lb + si, lb + sn))
            self.add_closed_polyhedron(verts, faces, mat, ao, smooth_set)

        def add_extruded_profile_2d(
            self,
            poly_xy: list[tuple[float, float]],
            z0: float,
            z1: float,
            mat: str,
            ao: float = 0.94,
            smooth_sides: bool = False,
            xform: Matrix | None = None,
        ):
            """Extrude a simple 2D polygon in local (x, y) across z in [z0, z1]."""
            n = len(poly_xy)
            area = sum(
                poly_xy[i][0] * poly_xy[(i + 1) % n][1] - poly_xy[(i + 1) % n][0] * poly_xy[i][1]
                for i in range(n)
            )
            pts = list(poly_xy) if area > 0 else list(reversed(poly_xy))
            verts = [Vector((x, y, z0)) for x, y in pts] + [Vector((x, y, z1)) for x, y in pts]
            if xform is not None:
                verts = [xform @ v for v in verts]
            faces: list[tuple[int, ...]] = [tuple(range(n - 1, -1, -1)), tuple(range(n, 2 * n))]
            smooth_set: set[int] = set()
            for i in range(n):
                j = (i + 1) % n
                fi = len(faces)
                faces.append((i, j, n + j, n + i))
                if smooth_sides:
                    smooth_set.add(fi)
            self.add_closed_polyhedron(verts, faces, mat, ao, smooth_set)

        def add_chain_link(
            self,
            center: Vector,
            tangent: Vector,
            roll_rad: float,
            half_len: float = 0.044,
            half_wid: float = 0.024,
            wire_r: float = 0.0085,
            mat: str = "cast_iron",
        ):
            t = tangent.normalized()
            up_ref = Vector((0.0, 1.0, 0.0)) if abs(t.y) < 0.9 else Vector((1.0, 0.0, 0.0))
            n = t.cross(up_ref).normalized()
            b = n.cross(t).normalized()
            ca, sa = math.cos(roll_rad), math.sin(roll_rad)
            n_r = ca * n + sa * b
            pts = []
            steps = 10
            for i in range(steps):
                a = 2.0 * math.pi * i / steps
                sx = math.cos(a)
                sy = math.sin(a)
                lx = half_len * (sx * 0.72 + math.copysign(0.28, sx) * abs(sx) ** 0.5)
                ly = half_wid * sy
                pts.append(center + lx * t + ly * n_r)
            self.add_tube(pts, radius=wire_r, segs=5, mat=mat, ao=0.86, smooth=True, closed=True)

        def validate_and_finish(self) -> tuple[bpy.types.Object, dict]:
            bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces)
            boundary = sum(1 for e in self.bm.edges if len(e.link_faces) == 1)
            non_man = sum(1 for e in self.bm.edges if len(e.link_faces) > 2)
            zero_area = sum(1 for f in self.bm.faces if f.calc_area() < 1e-8)

            vol = 0.0
            for f in self.bm.faces:
                vs = [v.co for v in f.verts]
                p0 = vs[0]
                for i in range(1, len(vs) - 1):
                    vol += p0.dot(vs[i].cross(vs[i + 1])) / 6.0

            tri_bm = self.bm.copy()
            bmesh.ops.triangulate(tri_bm, faces=tri_bm.faces)
            tri_count = len(tri_bm.faces)
            tri_bm.free()

            if boundary != 0 or non_man != 0 or zero_area != 0 or vol <= 0.0:
                raise RuntimeError(
                    f"{self.name}: manifold check failed "
                    f"(boundary={boundary}, nonManifold={non_man}, zeroArea={zero_area}, vol={vol:.5f})"
                )

            mesh = bpy.data.meshes.new(self.name)
            self.bm.to_mesh(mesh)
            self.bm.free()
            for mat_name in self.mat_order:
                mesh.materials.append(self.mats[mat_name])

            obj = bpy.data.objects.new(self.name, mesh)
            bpy.context.scene.collection.objects.link(obj)
            xs = [v.co.x for v in mesh.vertices]
            ys = [v.co.z for v in mesh.vertices]
            zs = [-v.co.y for v in mesh.vertices]
            report = {
                "name": self.name,
                "triangles": tri_count,
                "boundaryEdges": boundary,
                "nonManifoldEdges": non_man,
                "degenerateTris": zero_area,
                "signedVolumeM3": round(vol, 4),
                "gltfBoundsMin": [round(min(xs), 4), round(min(ys), 4), round(min(zs), 4)],
                "gltfBoundsMax": [round(max(xs), 4), round(max(ys), 4), round(max(zs), 4)],
                "gltfExtent": [
                    round(max(xs) - min(xs), 4),
                    round(max(ys) - min(ys), 4),
                    round(max(zs) - min(zs), 4),
                ],
            }
            return obj, report

    def octagon(r: float, rot: float = math.pi / 8.0) -> list[tuple[float, float]]:
        return [(r * math.cos(rot + 2.0 * math.pi * i / 8.0),
                 r * math.sin(rot + 2.0 * math.pi * i / 8.0)) for i in range(8)]

    def rot_y(rad: float) -> Matrix:
        return Matrix.Rotation(rad, 4, "Y")

    # -----------------------------------------------------------------------
    # 1. Fontaine du Lion (matched to rue_du_grand_pont_streetscape.jpg)
    # -----------------------------------------------------------------------
    def build_fontaine_du_lion(mats: dict[str, bpy.types.Material]):
        pb = PropBuilder("grand_pont_fontaine_du_lion", mats)

        # Prominent dark damp splash-zone & contact-AO stone ring around Fontaine du Lion
        # (Note: placement uses yOffset=-0.04, so y=0.056..0.078 sits +1.6..+3.8cm cleanly above cobbles!)
        # 1. Wide outer damp splash-stain octagonal apron (r=2.72m -> bevels down to slope skirt y=-0.14)
        pb.add_prism_y(octagon(2.72), -0.14, 0.056, "wet_stone_ao", ao=0.68)
        # 2. Asymmetric wet splash runoff extensions directly beneath the two bronze water spouts (+/-X)
        for sx in (-1.0, 1.0):
            pb.add_lathe(
                [(0.72, -0.14), (0.72, 0.050), (0.58, 0.059)],
                segs=12, mat="wet_stone_ao", ao=0.62, cx=sx * 2.15, cz=0.0,
            )
        # 3. Inner deep contact-AO wet-stone collar tightly hugging the granite plinth
        pb.add_prism_y(octagon(2.16), -0.14, 0.068, "wet_stone_ao", ao=0.52)
        # 4. Stepped octagonal Valais granite grounding plinth (slope skirt to y = -0.14)
        pb.add_prism_y(octagon(1.90), -0.14, 0.088, "plinth_stone", ao=0.72)
        pb.add_prism_y(octagon(1.76), 0.06, 0.13, "stone_trim", ao=0.86)

        # Hollow carved octagonal limestone basin with rolled coping rim
        pb.add_hollow_ring_loft([
            (octagon(1.66), 0.09),
            (octagon(1.66), 0.22),
            (octagon(1.60), 0.26),
            (octagon(1.60), 0.78),
            (octagon(1.73), 0.82),
            (octagon(1.74), 0.90),
            (octagon(1.68), 0.95),
            (octagon(1.44), 0.95),
            (octagon(1.38), 0.90),
            (octagon(1.38), 0.24),
            (octagon(1.50), 0.14),
            (octagon(1.58), 0.09),
        ], "stone_trim", ao=0.95, smooth_quads=False)

        # Solid stone basin floor + reflective alpine water disc
        pb.add_prism_y(octagon(1.42), 0.06, 0.26, "plinth_stone", ao=0.72)
        pb.add_prism_y(octagon(1.39), 0.71, 0.76, "water_dark", ao=0.98)

        # Tiny real-world Sion bronze toad perched on front basin coping rim!
        toad_xf = Matrix.Translation((0.55, 0.95, 1.48)) @ rot_y(0.45)
        pb.add_ellipsoid((0.0, 0.032, 0.0), 0.042, 0.028, 0.052, "bronze_patina", rings=5, segs=8, xform=toad_xf)
        pb.add_ellipsoid((0.0, 0.052, 0.042), 0.028, 0.020, 0.026, "bronze_patina", rings=4, segs=7, xform=toad_xf)
        for sx in (-1.0, 1.0):
            pb.add_ellipsoid((sx * 0.032, 0.016, -0.02), 0.018, 0.014, 0.025, "bronze_patina", rings=3, segs=6, xform=toad_xf)

        # 8 alternating carved basin panels: rosette medallion (even) / diamond lozenge (odd)
        apothem = 1.60 * math.cos(math.pi / 8.0)
        for i in range(8):
            ang = math.pi / 8.0 + (i + 0.5) * (math.pi / 4.0)
            xf = Matrix.Translation((apothem * math.cos(ang), 0.52, apothem * math.sin(ang))) @ rot_y(-ang + math.pi * 0.5)
            # Molded recessed frame rails
            pb.add_box(-0.46, -0.20, -0.015, 0.46, -0.15, 0.042, "stone_trim", ao=0.88, xform=xf)
            pb.add_box(-0.46, 0.15, -0.015, 0.46, 0.20, 0.042, "stone_trim", ao=0.88, xform=xf)
            pb.add_box(-0.46, -0.16, -0.015, -0.40, 0.16, 0.042, "stone_trim", ao=0.88, xform=xf)
            pb.add_box(0.40, -0.16, -0.015, 0.46, 0.16, 0.042, "stone_trim", ao=0.88, xform=xf)

            if i % 2 == 0:
                # Carved floral rosette medallion (beveled ring + central boss + 8 sculpted petals)
                ring_xf = xf @ Matrix.Translation((0.0, 0.0, 0.018)) @ Matrix.Rotation(math.pi * 0.5, 4, "X")
                pb.add_lathe([(0.165, -0.016), (0.165, 0.018), (0.135, 0.028)], segs=12, mat="plinth_stone", ao=0.86, xform=ring_xf)
                boss_xf = xf @ Matrix.Translation((0.0, 0.0, 0.036)) @ Matrix.Rotation(math.pi * 0.5, 4, "X")
                pb.add_lathe([(0.062, -0.028), (0.056, 0.030), (0.025, 0.048)], segs=10, mat="stone_trim", ao=0.96, xform=boss_xf)
                for p in range(8):
                    pa = 2.0 * math.pi * p / 8.0
                    px, py = 0.098 * math.cos(pa), 0.098 * math.sin(pa)
                    pxf = xf @ Matrix.Translation((px, py, 0.030)) @ Matrix.Rotation(pa, 4, "Z")
                    pb.add_ellipsoid((0.0, 0.0, 0.0), 0.064, 0.040, 0.028, "stone_trim", rings=4, segs=6, xform=pxf)
            else:
                # Carved diamond lozenge medallion
                dxf = xf @ Matrix.Translation((0.0, 0.0, 0.022)) @ Matrix.Rotation(math.pi * 0.25, 4, "Z")
                pb.add_chamfer_box(0.0, -0.11, 0.0, 0.11, 0.22, 0.032, 0.018, "stone_trim", ao=0.93, xform=dxf)
                pb.add_chamfer_box(0.0, -0.045, 0.02, 0.045, 0.09, 0.028, 0.010, "plinth_stone", ao=0.86, xform=dxf)

        # 8 chunky baroque scroll volute buttresses at every octagonal corner
        buttress_poly = [
            (1.48, 0.09), (1.88, 0.09), (1.94, 0.16), (1.95, 0.27),
            (1.88, 0.36), (1.80, 0.44), (1.79, 0.62), (1.85, 0.74),
            (1.84, 0.85), (1.76, 0.92), (1.56, 0.92), (1.50, 0.78),
            (1.50, 0.22),
        ]
        for i in range(8):
            ang = math.pi / 8.0 + i * (math.pi / 4.0)
            bxf = rot_y(-ang)
            pb.add_extruded_profile_2d(buttress_poly, -0.105, 0.105, "stone_trim", ao=0.92, smooth_sides=True, xform=bxf)
            # Curled bottom & top volute drum rolls
            for vx, vy, vr in ((1.86, 0.21, 0.115), (1.76, 0.80, 0.092)):
                rxf = bxf @ Matrix.Translation((vx, vy, 0.0)) @ Matrix.Rotation(math.pi * 0.5, 4, "X")
                pb.add_lathe([(vr, -0.125), (vr, 0.125)], segs=12, mat="stone_trim", ao=0.94, xform=rxf)

        # Central octagonal pedestal inside basin + molded Attic base
        pb.add_prism_y(octagon(0.36, 0.0), 0.22, 0.88, "stone_trim", ao=0.84)
        pb.add_prism_y(octagon(0.41, 0.0), 0.86, 0.96, "stone_trim", ao=0.90)
        pb.add_lathe([
            (0.34, 0.95), (0.37, 1.00), (0.31, 1.05), (0.28, 1.11),
            (0.32, 1.16), (0.26, 1.22),
        ], segs=16, mat="stone_trim", ao=0.95)

        # Fluted Valais limestone central shaft (12 real sculpted concave flutes!)
        shaft_prof = [
            (0.245, 1.21), (0.238, 1.55), (0.225, 1.95),
            (0.210, 2.38), (0.200, 2.66),
        ]
        pb.add_lathe(
            shaft_prof, segs=24, mat="stone_trim", ao=0.96, smooth=False,
            flute_amp=0.016, flute_count=12, flute_y_range=(1.22, 2.64),
        )

        # Clamped patinated bronze collar bands & 2 opposing hammered-bronze water spouts
        for cy in (1.72, 2.12):
            pb.add_lathe([(0.248, cy - 0.032), (0.256, cy), (0.248, cy + 0.032)], segs=16, mat="bronze_patina", ao=0.90)
        for side in (-1.0, 1.0):
            sxf = rot_y(0.0 if side > 0 else math.pi)
            # Decorative scrolled iron mount plate on column
            pb.add_box(0.20, 1.66, -0.055, 0.275, 2.18, 0.055, "bronze_patina", ao=0.88, xform=sxf)
            # Smooth Bézier-sampled curved spout pipe projecting out over basin water
            def bez3(p0, p1, p2, p3, n=10):
                out = []
                for k in range(n + 1):
                    t = k / n
                    mt = 1.0 - t
                    out.append(tuple(
                        mt**3 * p0[d] + 3 * mt**2 * t * p1[d] + 3 * mt * t**2 * p2[d] + t**3 * p3[d]
                        for d in range(3)
                    ))
                return out

            spout_pts = bez3((0.24, 1.92, 0.0), (0.44, 1.95, 0.0), (0.72, 1.92, 0.0), (0.83, 1.70, 0.0), 10)
            spout_r = [0.033 - 0.013 * (k / 10.0) for k in range(11)]
            pb.add_tube(spout_pts, spout_r, segs=8, mat="bronze_patina", xform=sxf)
            # Brass flared spout nozzle collar
            pb.add_tube([(0.81, 1.74, 0.0), (0.85, 1.65, 0.0)], [0.029, 0.018], segs=8, mat="brass_nozzle", xform=sxf)
            # Smooth S-scroll forged iron support braces under & over spout
            lower_scroll = bez3((0.24, 1.72, 0.0), (0.42, 1.70, 0.0), (0.48, 1.88, 0.0), (0.60, 1.90, 0.0), 10)
            upper_scroll = bez3((0.24, 2.12, 0.0), (0.37, 2.10, 0.0), (0.42, 1.97, 0.0), (0.50, 1.92, 0.0), 10)
            pb.add_tube(lower_scroll, 0.014, segs=6, mat="cast_iron", xform=sxf)
            pb.add_tube(upper_scroll, 0.014, segs=6, mat="cast_iron", xform=sxf)
            # Glinting parabolic water-arc stream pouring from brass nozzle into basin water disc!
            arc_pts = bez3((0.84, 1.66, 0.0), (1.02, 1.48, 0.0), (1.13, 1.15, 0.0), (1.18, 0.74, 0.0), 12)
            arc_r = [0.015 + 0.009 * (k / 12.0) for k in range(13)]
            pb.add_tube(arc_pts, arc_r, segs=6, mat="water_arc", ao=1.0, xform=sxf)
            # Subtle white-water splash collar ring on water surface
            pb.add_lathe([(0.055, 0.755), (0.095, 0.770), (0.045, 0.778)], segs=10, mat="water_arc", ao=1.0, cx=1.18, cz=0.0, xform=sxf)

        # Molded necking ring, flared Corinthian-inspired stone capital, abacus & lion pedestal
        pb.add_lathe([
            (0.225, 2.64), (0.250, 2.69), (0.215, 2.74), (0.265, 2.86),
            (0.320, 2.96), (0.335, 3.01),
        ], segs=16, mat="stone_trim", ao=0.96)
        pb.add_chamfer_box(0.0, 3.00, 0.0, 0.34, 0.11, 0.34, 0.03, "stone_trim", ao=0.97)
        pb.add_chamfer_box(0.0, 3.10, 0.0, 0.25, 0.20, 0.25, 0.03, "plinth_stone", ao=0.92)
        pb.add_chamfer_box(0.0, 3.29, 0.0, 0.28, 0.06, 0.28, 0.02, "stone_trim", ao=0.97)

        # Sculpted crowning heraldic Lion statue (pale weathered Valais limestone matching refs/rue_du_grand_pont.jpg!)
        # Base y = 3.35 m, facing +Z so hero camera sees full rampant silhouette & Sion shield
        lmat = "stone_trim"
        # Haunches / hind body & upright broad chest
        pb.add_ellipsoid((0.0, 3.55, -0.04), 0.138, 0.185, 0.142, lmat, rings=6, segs=10)
        pb.add_tube([
            (0.0, 3.50, -0.05), (0.0, 3.74, -0.01), (0.0, 3.96, 0.02), (0.0, 4.10, 0.04),
        ], [0.138, 0.128, 0.155, 0.115], segs=10, mat=lmat)
        # Full sculpted heraldic mane ruff framing face, shoulders & nape
        pb.add_ellipsoid((0.0, 4.07, -0.015), 0.185, 0.175, 0.160, lmat, rings=6, segs=12)
        pb.add_ellipsoid((0.0, 3.97, -0.075), 0.165, 0.145, 0.115, lmat, rings=5, segs=10)
        for ma in range(12):
            ang = 2.0 * math.pi * ma / 12.0
            rad_x = 0.145 if abs(math.sin(ang)) < 0.7 else 0.130
            pb.add_ellipsoid(
                (rad_x * math.cos(ang), 4.08 + 0.045 * math.sin(ang), -0.015 + 0.115 * math.sin(ang)),
                0.068, 0.105, 0.064, lmat, rings=4, segs=6,
            )
        # Leonine head, strong brow, squared muzzle, jaw & tucked lion ears
        pb.add_ellipsoid((0.0, 4.21, 0.075), 0.108, 0.106, 0.116, lmat, rings=6, segs=10)
        pb.add_ellipsoid((0.0, 4.165, 0.175), 0.062, 0.052, 0.078, lmat, rings=5, segs=8)
        pb.add_ellipsoid((0.0, 4.245, 0.145), 0.078, 0.032, 0.046, lmat, rings=4, segs=7)
        for sx in (-1.0, 1.0):
            pb.add_ellipsoid((sx * 0.088, 4.290, 0.040), 0.026, 0.024, 0.020, lmat, rings=4, segs=6)
            # Hind legs firmly planted on pedestal
            pb.add_tube([
                (sx * 0.105, 3.55, -0.03), (sx * 0.120, 3.44, 0.03), (sx * 0.105, 3.36, 0.06),
            ], [0.062, 0.052, 0.048], segs=7, mat=lmat)
            pb.add_ellipsoid((sx * 0.105, 3.37, 0.11), 0.054, 0.032, 0.070, lmat, rings=4, segs=6)
            # Bent forelegs clasping the Sion heraldic shield
            pb.add_tube([
                (sx * 0.132, 3.96, 0.05), (sx * 0.180, 3.84, 0.14), (sx * 0.148, 3.74, 0.215),
            ], [0.050, 0.042, 0.038], segs=7, mat=lmat)
        # S-curved sweeping lion tail & tufted tip
        pb.add_tube([
            (0.0, 3.46, -0.15), (0.04, 3.58, -0.22), (0.08, 3.78, -0.25),
            (0.05, 3.98, -0.20), (0.08, 4.14, -0.17),
        ], [0.034, 0.026, 0.022, 0.020, 0.024], segs=6, mat=lmat)
        pb.add_ellipsoid((0.09, 4.17, -0.17), 0.045, 0.062, 0.042, lmat, rings=4, segs=6)

        # Heraldic Sion coat-of-arms heater shield held in front of chest (red/white bicolor + trim)
        shield_poly = [
            (-0.155, 0.22), (0.155, 0.22), (0.155, -0.02),
            (0.11, -0.14), (0.0, -0.23), (-0.11, -0.14), (-0.155, -0.02),
        ]
        sh_xf = Matrix.Translation((0.0, 3.69, 0.205))
        pb.add_extruded_profile_2d(shield_poly, -0.024, 0.024, "bronze_patina", ao=0.95, xform=sh_xf)
        left_half = [(-0.128, 0.19), (0.0, 0.19), (0.0, -0.19), (-0.092, -0.115), (-0.128, -0.015)]
        right_half = [(0.0, 0.19), (0.128, 0.19), (0.128, -0.015), (0.092, -0.115), (0.0, -0.19)]
        pb.add_extruded_profile_2d(left_half, 0.020, 0.032, "frame_light", ao=0.98, xform=sh_xf)
        pb.add_extruded_profile_2d(right_half, 0.020, 0.032, "swiss_red", ao=0.96, xform=sh_xf)

        # Forged-iron heraldic lance & gilt star finial
        pb.add_tube([(0.165, 3.36, 0.02), (0.165, 4.49, 0.02)], [0.014, 0.010], segs=6, mat="cast_iron")
        pb.add_ellipsoid((0.165, 4.53, 0.02), 0.044, 0.044, 0.022, "brass_gilt", rings=4, segs=6)

        return pb.validate_and_finish()

    # -----------------------------------------------------------------------
    # 2. Tapered anthracite pedestrian prismatic streetlamp
    # -----------------------------------------------------------------------
    def build_prismatic_lamp(mats: dict[str, bpy.types.Material]):
        pb = PropBuilder("grand_pont_prismatic_lamp", mats)

        # Heavy ground anchor flange & stepped plinth collar
        pb.add_lathe([
            (0.165, -0.08), (0.165, 0.04), (0.140, 0.08), (0.128, 0.18), (0.110, 0.24),
        ], segs=12, mat="metal_dark", ao=0.84)

        # Tapered anthracite fluted mast (distinct vertical ribs!)
        pb.add_lathe([
            (0.106, 0.22), (0.094, 1.15), (0.080, 2.25), (0.065, 3.35), (0.056, 3.92),
        ], segs=24, mat="metal_dark", ao=0.92, smooth=False, flute_amp=0.0045, flute_count=12, flute_y_range=(0.24, 3.90))

        # Cast-iron collar neck & flared prismatic luminaire seat
        pb.add_lathe([
            (0.068, 3.90), (0.085, 3.96), (0.075, 4.02), (0.115, 4.10),
        ], segs=14, mat="cast_iron", ao=0.92)

        # Warm frosted optical LED diffuser core inside bowl
        pb.add_lathe([
            (0.065, 4.10), (0.105, 4.24), (0.155, 4.44), (0.120, 4.50),
        ], segs=12, mat="lamp_emissive", ao=1.0)

        # Flared 12-ribbed prismatic clear glass diffuser crown
        pb.add_lathe([
            (0.108, 4.09), (0.155, 4.22), (0.215, 4.38), (0.270, 4.52),
        ], segs=24, mat="window_glass", ao=0.98, smooth=False, flute_amp=0.010, flute_count=12, flute_y_range=(4.10, 4.51))

        # 4 slender anthracite cage ribs bridging neck to rain cap
        for i in range(4):
            ang = math.pi * 0.25 + i * math.pi * 0.5
            pts = [
                (0.102 * math.cos(ang), 4.07, 0.102 * math.sin(ang)),
                (0.185 * math.cos(ang), 4.30, 0.185 * math.sin(ang)),
                (0.285 * math.cos(ang), 4.53, 0.285 * math.sin(ang)),
            ]
            pb.add_tube(pts, 0.011, segs=6, mat="metal_dark", ao=0.90)

        # Broad flat overhanging rain cap & tiny finial button
        pb.add_lathe([
            (0.265, 4.51), (0.345, 4.53), (0.350, 4.565), (0.290, 4.595),
            (0.140, 4.620), (0.042, 4.635), (0.022, 4.675),
        ], segs=18, mat="metal_dark", ao=0.96)

        return pb.validate_and_finish()

    # -----------------------------------------------------------------------
    # 3. Turned granite bollards + sagged forged-iron catenary chain
    # -----------------------------------------------------------------------
    def build_chained_bollards(mats: dict[str, bpy.types.Material]):
        pb = PropBuilder("grand_pont_chained_bollards", mats)

        bollard_profile = [
            (0.235, 0.04), (0.235, 0.11), (0.200, 0.17), (0.162, 0.27),
            (0.136, 0.38), (0.132, 0.48), (0.148, 0.54), (0.186, 0.575),
            (0.186, 0.625), (0.155, 0.655), (0.148, 0.695), (0.122, 0.745),
            (0.072, 0.780), (0.022, 0.792),
        ]
        xs = (-1.35, 1.35)
        for bx in xs:
            pb.add_chamfer_box(bx, -0.08, 0.0, 0.25, 0.14, 0.25, 0.025, "plinth_stone", ao=0.80)
            pb.add_lathe(bollard_profile, segs=16, mat="stone_trim", ao=0.95, cx=bx, cz=0.0)
            # Forged-iron collar strap around bollard shoulder
            pb.add_lathe([(0.194, 0.575), (0.198, 0.600), (0.194, 0.625)], segs=16, mat="cast_iron", ao=0.88, cx=bx, cz=0.0)
            # Iron anchor eye-lug facing inward toward chain span
            in_dir = 1.0 if bx < 0 else -1.0
            pb.add_box(
                bx + in_dir * 0.18 - 0.025, 0.575, -0.028,
                bx + in_dir * 0.235 + 0.025, 0.625, 0.028,
                "cast_iron", ao=0.85,
            )

        # True catenary sagged forged-iron chain with alternating oval links!
        x0, x1 = -1.12, 1.12
        y_attach = 0.60
        sag = 0.34
        link_count = 31
        for i in range(link_count):
            t = i / (link_count - 1)
            px = x0 + (x1 - x0) * t
            s = 2.0 * t - 1.0  # -1..+1
            py = y_attach - sag * (1.0 - s * s)
            dy_dt = sag * 4.0 * s
            tangent = Vector((x1 - x0, dy_dt, 0.0))
            roll = 0.0 if (i % 2 == 0) else (math.pi * 0.5)
            pb.add_chain_link(
                Vector((px, py, 0.0)), tangent, roll_rad=roll,
                half_len=0.048, half_wid=0.025, wire_r=0.0095, mat="cast_iron",
            )

        return pb.validate_and_finish()

    # -----------------------------------------------------------------------
    # 4. Slatted timber & iron bistro cafe set + A-frame chalkboard menu
    # -----------------------------------------------------------------------
    def build_bistro_terrace(mats: dict[str, bpy.types.Material]):
        pb = PropBuilder("grand_pont_bistro_terrace", mats)

        # Table centered slightly left-rear at (-0.18, 0, -0.06)
        tx, tz = -0.18, -0.06
        # Cast-iron cruciform 4-claw pedestal base + fluted column
        pb.add_lathe([(0.085, 0.06), (0.065, 0.14), (0.036, 0.32), (0.032, 0.69), (0.055, 0.71)], segs=12, mat="cast_iron", cx=tx, cz=tz)
        for i in range(4):
            ang = math.pi * 0.25 + i * math.pi * 0.5
            fxf = Matrix.Translation((tx, 0.0, tz)) @ rot_y(ang)
            pb.add_tube([(0.04, 0.09, 0.0), (0.19, 0.06, 0.0), (0.31, 0.020, 0.0)], [0.022, 0.018, 0.014], segs=6, mat="cast_iron", xform=fxf)
            pb.add_chamfer_box(0.315, -0.01, 0.0, 0.026, 0.025, 0.026, 0.006, "cast_iron", xform=fxf)

        # Under-table iron frame rails
        pb.add_box(tx - 0.38, 0.700, tz - 0.29, tx + 0.38, 0.722, tz - 0.26, "cast_iron")
        pb.add_box(tx - 0.38, 0.700, tz + 0.26, tx + 0.38, 0.722, tz + 0.29, "cast_iron")
        pb.add_box(tx - 0.38, 0.700, tz - 0.26, tx - 0.35, 0.722, tz + 0.26, "cast_iron")
        pb.add_box(tx + 0.35, 0.700, tz - 0.26, tx + 0.38, 0.722, tz + 0.26, "cast_iron")

        # 7 warm slatted Valais larch tabletop planks
        n_slats = 7
        for s in range(n_slats):
            sz = tz - 0.275 + s * (0.55 / (n_slats - 1))
            pb.add_chamfer_box(tx, 0.720, sz, 0.43, 0.024, 0.038, 0.005, "timber_warm", ao=0.96)

        # Helper: bistro slatted timber & iron chair
        def add_bistro_chair(cx: float, cz: float, yaw_rad: float):
            xf = Matrix.Translation((cx, 0.0, cz)) @ rot_y(yaw_rad)
            # Seat frame front/back rails
            for sx in (-0.185, 0.185):
                # Front leg
                pb.add_tube([(sx, -0.01, 0.17), (sx, 0.43, 0.16)], 0.012, segs=6, mat="cast_iron", xform=xf)
                # Swept rear leg continuing smoothly into curved backrest upright
                pb.add_tube([
                    (sx, -0.01, -0.20), (sx, 0.43, -0.17), (sx, 0.68, -0.21), (sx, 0.86, -0.25),
                ], 0.012, segs=6, mat="cast_iron", xform=xf)
                # Side seat stretcher rail
                pb.add_box(sx - 0.010, 0.422, -0.18, sx + 0.010, 0.440, 0.17, "cast_iron", xform=xf)
            # Lower cross brace
            pb.add_tube([(-0.185, 0.19, -0.18), (0.185, 0.19, -0.18)], 0.009, segs=6, mat="cast_iron", xform=xf)
            pb.add_tube([(-0.185, 0.19, 0.16), (0.185, 0.19, 0.16)], 0.009, segs=6, mat="cast_iron", xform=xf)
            # 5 slatted timber seat planks
            for k in range(5):
                kz = -0.13 + k * 0.066
                pb.add_chamfer_box(0.0, 0.438, kz, 0.195, 0.020, 0.026, 0.004, "timber_warm", ao=0.95, xform=xf)
            # 3 curved timber backrest slats
            for k, (by, bz) in enumerate(((0.66, -0.20), (0.75, -0.22), (0.84, -0.24))):
                pb.add_chamfer_box(0.0, by - 0.032, bz, 0.205, 0.064, 0.014, 0.004, "timber_warm", ao=0.96, xform=xf)

        # Two lived-in bistro chairs flanking the table along X
        add_bistro_chair(tx - 0.62, tz + 0.04, math.pi * 0.5 + 0.16)
        add_bistro_chair(tx + 0.62, tz - 0.06, -math.pi * 0.5 - 0.20)

        # Wooden A-frame sidewalk chalkboard menu at front-right (clear of right chair!)
        af_xf = Matrix.Translation((0.98, 0.0, 0.22)) @ rot_y(-0.30)
        tilt = math.radians(11.5)
        for side in (-1.0, 1.0):
            sxf = af_xf @ Matrix.Translation((0.0, 0.90, 0.0)) @ Matrix.Rotation(side * tilt, 4, "X") @ Matrix.Translation((0.0, -0.90, 0.0))
            # Side stiles (left & right timber legs)
            pb.add_chamfer_box(-0.26, -0.01, 0.0, 0.024, 0.94, 0.020, 0.004, "timber_warm", ao=0.94, xform=sxf)
            pb.add_chamfer_box(0.26, -0.01, 0.0, 0.024, 0.94, 0.020, 0.004, "timber_warm", ao=0.94, xform=sxf)
            # Top & bottom crossbars
            pb.add_chamfer_box(0.0, 0.87, 0.0, 0.25, 0.055, 0.020, 0.004, "timber_warm", ao=0.95, xform=sxf)
            pb.add_chamfer_box(0.0, 0.18, 0.0, 0.25, 0.045, 0.020, 0.004, "timber_warm", ao=0.92, xform=sxf)
            # Dark slate chalkboard panel recessed cleanly inside timber frame
            pb.add_box(-0.24, 0.22, -0.011, 0.24, 0.88, 0.011, "display_dark", ao=0.98, xform=sxf)
        # Brass top hinge & side spread stay bars
        pb.add_tube([(-0.26, 0.92, 0.0), (0.26, 0.92, 0.0)], 0.014, segs=6, mat="brass_gilt", xform=af_xf)
        for sx in (-0.26, 0.26):
            pb.add_tube([(sx, 0.30, -0.115), (sx, 0.30, 0.115)], 0.006, segs=6, mat="brass_gilt", xform=af_xf)

        return pb.validate_and_finish()

    # -----------------------------------------------------------------------
    # 5. Pedestal glass civic info kiosk + cantilevered wrought-iron sign arm
    # -----------------------------------------------------------------------
    def build_heritage_sign_kiosk(mats: dict[str, bpy.types.Material]):
        pb = PropBuilder("grand_pont_heritage_sign_kiosk", mats)

        # Stepped Valais granite grounding plinth
        pb.add_chamfer_box(-0.08, -0.08, 0.0, 0.66, 0.16, 0.22, 0.025, "plinth_stone", ao=0.82)
        pb.add_chamfer_box(-0.08, 0.07, 0.0, 0.61, 0.06, 0.18, 0.018, "stone_trim", ao=0.90)

        # Left cast-iron kiosk upright post (to y = 2.08)
        pb.add_lathe([
            (0.068, 0.12), (0.056, 0.26), (0.044, 0.36), (0.040, 1.98), (0.056, 2.05), (0.030, 2.12),
        ], segs=12, mat="cast_iron", ao=0.92, cx=-0.56, cz=0.0)

        # Right tall heritage iron mast (to y = 3.22) carrying the cantilevered sign bracket
        pb.add_lathe([
            (0.074, 0.12), (0.062, 0.26), (0.048, 0.36), (0.044, 2.12),
            (0.060, 2.18), (0.042, 2.24), (0.038, 3.06), (0.054, 3.12),
            (0.036, 3.19), (0.018, 3.30),
        ], segs=12, mat="cast_iron", ao=0.92, cx=0.40, cz=0.0)

        # Pedestal glass civic info vitrine cabinet between posts (x = -0.52..+0.36, y = 0.72..1.98)
        pb.add_box(-0.54, 0.70, -0.075, 0.38, 0.78, 0.075, "metal_dark", ao=0.88)
        pb.add_box(-0.54, 1.92, -0.080, 0.38, 2.00, 0.080, "metal_dark", ao=0.92)
        pb.add_box(-0.54, 0.76, -0.075, -0.47, 1.94, 0.075, "metal_dark", ao=0.90)
        pb.add_box(0.31, 0.76, -0.075, 0.38, 1.94, 0.075, "metal_dark", ao=0.90)

        # Patinated bronze pitched cornice hood cap overhanging vitrine
        pb.add_prism_y([(-0.62, -0.145), (0.46, -0.145), (0.46, 0.145), (-0.62, 0.145)], 1.99, 2.05, "bronze_patina", ao=0.95)
        pb.add_prism_y([(-0.57, -0.105), (0.41, -0.105), (0.41, 0.105), (-0.57, 0.105)], 2.04, 2.09, "bronze_patina", ao=0.97)

        # Double-sided civic map poster backing inside cabinet
        pb.add_box(-0.47, 0.78, -0.022, 0.31, 1.92, 0.022, "shelter_cream", ao=0.98)
        # Valais/Sion red header banner & map schematic blocks on BOTH front & back faces
        for fz in (-0.028, 0.022):
            pb.add_box(-0.44, 1.72, fz, 0.28, 1.88, fz + 0.008, "swiss_red", ao=0.96)
            pb.add_box(-0.40, 1.78, fz, 0.02, 1.82, fz + 0.011, "frame_light", ao=0.98)
            pb.add_box(-0.42, 1.12, fz, 0.26, 1.66, fz + 0.007, "stone_trim", ao=0.92)
            pb.add_box(-0.42, 0.85, fz, -0.10, 1.06, fz + 0.007, "concrete_slab", ao=0.90)
            pb.add_box(-0.04, 0.85, fz, 0.26, 1.06, fz + 0.007, "display_dark", ao=0.90)

        # Clear front & rear protective glass glazing panes
        pb.add_box(-0.47, 0.78, 0.048, 0.31, 1.92, 0.062, "window_glass", ao=0.99)
        pb.add_box(-0.47, 0.78, -0.062, 0.31, 1.92, -0.048, "window_glass", ao=0.99)

        # Brass corner hinges & lock escutcheons
        for hy in (1.00, 1.68):
            pb.add_box(-0.50, hy - 0.03, 0.068, -0.455, hy + 0.03, 0.088, "brass_gilt")
            pb.add_box(0.295, 1.32, 0.068, 0.325, 1.40, 0.088, "brass_gilt")

        # Cantilevered wrought-iron heritage shopfront sign bracket projecting into +X (x = 0.42..1.30)
        arm_y = 2.86
        pb.add_tube([(0.40, arm_y, 0.0), (1.30, arm_y, 0.0)], [0.020, 0.014], segs=8, mat="cast_iron")
        pb.add_ellipsoid((1.32, arm_y, 0.0), 0.032, 0.032, 0.032, "brass_gilt", rings=4, segs=6)
        # Diagonal forged tension stay above arm
        pb.add_tube([(0.40, 3.09, 0.0), (1.16, arm_y, 0.0)], 0.010, segs=6, mat="cast_iron")
        # Smooth Bézier-sampled wrought-iron S-scroll & C-scroll volutes
        def bez3_k(p0, p1, p2, p3, n=14):
            out = []
            for k in range(n + 1):
                t = k / n
                mt = 1.0 - t
                out.append(tuple(
                    mt**3 * p0[d] + 3 * mt**2 * t * p1[d] + 3 * mt * t**2 * p2[d] + t**3 * p3[d]
                    for d in range(3)
                ))
            return out

        def spiral_pt(cx, cy, r0, r1, a0, a1, n=12):
            return [
                (cx + (r0 + (r1 - r0) * (k / n)) * math.cos(a0 + (a1 - a0) * (k / n)),
                 cy + (r0 + (r1 - r0) * (k / n)) * math.sin(a0 + (a1 - a0) * (k / n)),
                 0.0)
                for k in range(n + 1)
            ]

        pb.add_tube(bez3_k((0.41, 2.36, 0.0), (0.68, 2.38, 0.0), (0.58, 2.74, 0.0), (0.94, 2.86, 0.0), 16), 0.011, segs=6, mat="cast_iron")
        pb.add_tube(spiral_pt(0.56, 2.50, 0.095, 0.025, math.pi * 0.9, -math.pi * 1.1, 14), 0.009, segs=6, mat="cast_iron")
        pb.add_tube(bez3_k((0.41, 2.68, 0.0), (0.56, 2.68, 0.0), (0.56, 2.84, 0.0), (0.72, 2.86, 0.0), 12), 0.009, segs=6, mat="cast_iron")
        pb.add_tube(bez3_k((0.44, 3.04, 0.0), (0.60, 2.98, 0.0), (0.72, 3.04, 0.0), (0.90, 2.87, 0.0), 12), 0.009, segs=6, mat="cast_iron")
        pb.add_tube(spiral_pt(0.66, 2.94, 0.055, 0.018, math.pi * 0.5, -math.pi * 1.25, 12), 0.008, segs=6, mat="cast_iron")

        # Two vertical hanging rods reaching cleanly into forged collar lugs ON the sign rim!
        # Sign circle: center (0.92, 2.46), outer r=0.24 -> at x=0.72, 1.12 (dx=±0.20), y_rim = 2.46 + sqrt(0.24^2 - 0.20^2) = 2.593
        sign_cx, sign_cy, sign_r = 0.92, 2.46, 0.24
        for hx in (0.72, 1.12):
            y_rim = sign_cy + math.sqrt(max(0.0, sign_r * sign_r - (hx - sign_cx) ** 2))
            pb.add_tube([(hx, arm_y + 0.01, 0.0), (hx, y_rim - 0.025, 0.0)], 0.009, segs=6, mat="cast_iron")
            # Forged mounting eye-collar gripping top bar & sign rim
            pb.add_chamfer_box(hx, arm_y - 0.024, 0.0, 0.020, 0.048, 0.022, 0.006, "cast_iron")
            pb.add_chamfer_box(hx, y_rim - 0.036, 0.0, 0.020, 0.044, 0.036, 0.006, "cast_iron")

        # Molded circular heritage sign plaque centered at (0.92, 2.46, 0.0)
        sign_xf = Matrix.Translation((sign_cx, sign_cy, 0.0)) @ Matrix.Rotation(math.pi * 0.5, 4, "X")
        pb.add_lathe([
            (0.21, -0.032), (0.24, -0.022), (0.24, 0.022), (0.21, 0.032),
        ], segs=22, mat="bronze_patina", ao=0.95, xform=sign_xf)
        # Cream signboard inner faces + gilt central rosette boss
        pb.add_lathe([(0.19, -0.036), (0.19, 0.036)], segs=22, mat="shelter_cream", ao=0.98, xform=sign_xf)
        pb.add_ellipsoid((sign_cx, sign_cy, 0.040), 0.064, 0.064, 0.020, "brass_gilt", rings=4, segs=8)
        pb.add_ellipsoid((sign_cx, sign_cy, -0.040), 0.064, 0.064, 0.020, "brass_gilt", rings=4, segs=8)

        return pb.validate_and_finish()

    builders = [
        build_fontaine_du_lion,
        build_prismatic_lamp,
        build_chained_bollards,
        build_bistro_terrace,
        build_heritage_sign_kiosk,
    ]

    out_dir.mkdir(parents=True, exist_ok=True)
    stats: list[dict] = []
    glb_paths: dict[str, Path] = {}

    for fn in builders:
        clear_scene()
        mats = ensure_materials()
        obj, vrep = fn(mats)
        glb_path = out_dir / f"{obj.name}.glb"
        bpy.ops.object.select_all(action="DESELECT")
        obj.select_set(True)
        bpy.context.view_layer.objects.active = obj
        bpy.ops.export_scene.gltf(
            filepath=str(glb_path),
            export_format="GLB",
            use_selection=True,
            export_yup=True,
            export_apply=True,
            export_normals=True,
            export_texcoords=True,
            export_materials="EXPORT",
            export_attributes=True,
        )
        glb_info = enforce_glb_double_sided_false(glb_path)
        rec = {**vrep, **glb_info, "glb": str(glb_path)}
        stats.append(rec)
        glb_paths[obj.name] = glb_path
        print(
            f"[BUILD] {rec['name']}: {rec['triangles']} tris, "
            f"{rec['bytes']} B, extent={rec['gltfExtent']}, "
            f"doubleSidedFalse={rec['allDoubleSidedFalse']}, vol={rec['signedVolumeM3']}m3",
            flush=True,
        )

    if sheet_dir is not None:
        render_contact_sheet_panels(glb_paths, stats, sheet_dir)

    return stats


def render_contact_sheet_panels(glb_paths: dict[str, Path], stats: list[dict], sheet_dir: Path):
    import bpy
    from mathutils import Vector

    def g2b(p: Sequence[float]) -> Vector:
        return Vector((float(p[0]), -float(p[2]), float(p[1])))

    def setup_studio(width: int = 800, height: int = 600):
        bpy.ops.wm.read_factory_settings(use_empty=True)
        scene = bpy.context.scene
        scene.render.engine = "BLENDER_EEVEE"
        scene.render.resolution_x = width
        scene.render.resolution_y = height
        scene.render.image_settings.file_format = "PNG"
        scene.view_settings.view_transform = "AgX"

        world = bpy.data.worlds.new("PropSheetWorld")
        scene.world = world
        world.use_nodes = True
        bg = world.node_tree.nodes.get("Background")
        if bg:
            bg.inputs["Color"].default_value = (0.42, 0.50, 0.62, 1.0)
            bg.inputs["Strength"].default_value = 0.85

        sun = bpy.data.lights.new("KeySun", type="SUN")
        sun.energy = 4.4
        sun.color = (1.0, 0.94, 0.84)
        sun.angle = math.radians(1.8)
        so = bpy.data.objects.new("KeySun", sun)
        scene.collection.objects.link(so)
        so.rotation_euler = (math.radians(52.0), math.radians(8.0), math.radians(-38.0))

        fill = bpy.data.lights.new("FillSun", type="SUN")
        fill.energy = 1.15
        fill.color = (0.72, 0.84, 1.0)
        fill.angle = math.radians(22.0)
        fo = bpy.data.objects.new("FillSun", fill)
        scene.collection.objects.link(fo)
        fo.rotation_euler = (math.radians(68.0), 0.0, math.radians(142.0))

        # Studio cobble reference ground plane at Y = 0
        bpy.ops.mesh.primitive_plane_add(size=18.0, location=g2b((0.0, 0.0, 0.0)))
        g = bpy.context.active_object
        gm = bpy.data.materials.new("StudioFloor")
        gm.use_nodes = True
        bsdf = next(n for n in gm.node_tree.nodes if n.type == "BSDF_PRINCIPLED")
        bsdf.inputs["Base Color"].default_value = (0.20, 0.19, 0.18, 1.0)
        bsdf.inputs["Roughness"].default_value = 0.86
        g.data.materials.append(gm)

        cam_d = bpy.data.cameras.new("Cam")
        cam_o = bpy.data.objects.new("Cam", cam_d)
        scene.collection.objects.link(cam_o)
        scene.camera = cam_o
        return scene, cam_o

    def aim(cam_o, loc: Sequence[float], tgt: Sequence[float], lens: float = 42.0):
        bl, bt = g2b(loc), g2b(tgt)
        cam_o.location = bl
        cam_o.rotation_euler = (bt - bl).to_track_quat("-Z", "Y").to_euler()
        cam_o.data.lens = lens

    sheet_dir.mkdir(parents=True, exist_ok=True)
    panels = [
        ("01_fontaine_du_lion", "grand_pont_fontaine_du_lion", (4.9, 3.1, 6.9), (0.0, 2.08, 0.0), 38.0,
         "1. Fontaine du Lion — Hero 3/4"),
        ("02_fontaine_closeup", "grand_pont_fontaine_du_lion", (1.25, 4.08, 2.25), (0.0, 3.68, 0.04), 46.0,
         "1b. Fontaine du Lion — Crown & Sion Shield Close-up"),
        ("03_prismatic_lamp",   "grand_pont_prismatic_lamp",   (2.6, 2.75, 7.6), (0.0, 2.35, 0.0), 36.0,
         "2. Tapered Anthracite Prismatic Streetlamp"),
        ("04_chained_bollards", "grand_pont_chained_bollards", (2.1, 1.48, 3.85), (0.0, 0.40, 0.0), 38.0,
         "3. Turned Granite Bollards & Catenary Chain"),
        ("05_bistro_terrace",   "grand_pont_bistro_terrace",   (1.85, 1.52, 3.35), (0.14, 0.46, 0.02), 40.0,
         "4. Slatted Bistro Cafe Set & A-Frame Chalkboard"),
        ("06_sign_kiosk",       "grand_pont_heritage_sign_kiosk", (2.2, 2.15, 4.65), (0.28, 1.65, 0.0), 38.0,
         "5. Civic Info Vitrine Kiosk & Wrought-Iron Sign Arm"),
    ]
    panel_paths = []
    for slug, asset, loc, tgt, lens, _label in panels:
        scene, cam_o = setup_studio(720, 540)
        bpy.ops.import_scene.gltf(filepath=str(glb_paths[asset]))
        aim(cam_o, loc, tgt, lens)
        out = sheet_dir / f"panel_{slug}.png"
        scene.render.filepath = str(out)
        bpy.ops.render.render(write_still=True)
        panel_paths.append(out)
        print(f"[PANEL] {out}", flush=True)

    # Save metrics sidecar and composite labeled 3x2 contact sheet using Pillow
    (sheet_dir / "metrics.json").write_text(json.dumps(stats, indent=2), encoding="utf-8")
    try:
        from PIL import Image, ImageDraw, ImageFont

        by_name = {s["name"]: s for s in stats}
        pw, ph = 720, 540
        pad, hdr, cap = 16, 76, 44
        cols, rows = 3, 2
        W = cols * pw + (cols + 1) * pad
        H = hdr + rows * (ph + cap) + (rows + 1) * pad
        sheet = Image.new("RGB", (W, H), (22, 25, 30))
        draw = ImageDraw.Draw(sheet)

        def load_font(size: int, bold: bool = False):
            candidates = (
                ["C:/Windows/Fonts/segoeuib.ttf", "C:/Windows/Fonts/arialbd.ttf"]
                if bold
                else ["C:/Windows/Fonts/segoeui.ttf", "C:/Windows/Fonts/arial.ttf"]
            )
            for fp in candidates:
                try:
                    return ImageFont.truetype(fp, size)
                except Exception:
                    continue
            return ImageFont.load_default()

        f_title = load_font(26, bold=True)
        f_sub = load_font(15, bold=False)
        f_cap = load_font(15, bold=True)
        f_meta = load_font(13, bold=False)

        total_bytes = sum(s["bytes"] for s in stats)
        total_tris = sum(s["triangles"] for s in stats)
        draw.text((pad, 16), "Sion Zone 4 — Rue du Grand-Pont / Hotel de Ville / Fontaine du Lion", fill=(240, 236, 224), font=f_title)
        draw.text(
            (pad, 48),
            f"5 watertight closed 2-manifold GLBs  |  doubleSided: false  |  {total_tris:,} tris  |  {total_bytes/1024:.1f} KiB / 2,560 KiB budget  |  Blender 5.3.1 AgX",
            fill=(164, 174, 188),
            font=f_sub,
        )

        for idx, ((_slug, asset, _loc, _tgt, _lens, label), pp) in enumerate(zip(panels, panel_paths)):
            c, r = idx % cols, idx // cols
            x0 = pad + c * (pw + pad)
            y0 = hdr + pad + r * (ph + cap + pad)
            img = Image.open(pp).convert("RGB")
            sheet.paste(img, (x0, y0))
            draw.rectangle([x0, y0 + ph, x0 + pw, y0 + ph + cap], fill=(32, 36, 44))
            draw.rectangle([x0, y0, x0 + pw, y0 + ph + cap], outline=(62, 70, 82), width=1)
            s = by_name[asset]
            draw.text((x0 + 10, y0 + ph + 5), label, fill=(242, 236, 222), font=f_cap)
            ext = s["gltfExtent"]
            meta = f"{s['triangles']:,} tris  |  {s['bytes']/1024:.1f} KiB  |  {ext[0]:.2f} x {ext[1]:.2f} x {ext[2]:.2f} m  |  manifold OK"
            draw.text((x0 + 10, y0 + ph + 24), meta, fill=(148, 196, 162), font=f_meta)

        sheet_out = sheet_dir.parent / "prop_rue_du_grand_pont_sheet.png"
        sheet.save(sheet_out, "PNG")
        print(f"[SHEET] {sheet_out}", flush=True)
    except Exception as exc:
        print(f"[SHEET-WARN] Pillow composite failed: {exc}", flush=True)


# ---------------------------------------------------------------------------
# streets_sion.rstr + RCGA Placement Sampler (runs under standard Python venv)
# ---------------------------------------------------------------------------

TILE_GRID = 16
TILE_SIZE = 192.0
ARENA_HALF = 1536.0
SURF_ASPHALT = 0
SURF_OLD_TOWN = 1
SURF_SIDEWALK = 2
SURF_CURB = 3
SURF_PLAZA = 4
FEAT_OUTER_SKIRT = 1 << 6
CARRIAGEWAY_FEAT_MASK = (1 << 0) | (1 << 1) | (1 << 2) | (1 << 4) | (1 << 7)

ZONE_X_MIN, ZONE_X_MAX = -205.0, -145.0
ZONE_Z_MIN, ZONE_Z_MAX = -320.0, -185.0

PROP_RADIUS = {
    "grand_pont_fontaine_du_lion": 2.02,
    "grand_pont_prismatic_lamp": 0.36,
    "grand_pont_chained_bollards": 0.35,  # checked along full span endpoints too!
    "grand_pont_bistro_terrace": 0.98,
    "grand_pont_heritage_sign_kiosk": 0.65,
}


class RstrSampler:
    def __init__(self, path: Path):
        self.raw = path.read_bytes()
        if self.raw[:4] != b"RSTR":
            raise ValueError(f"Bad RSTR magic in {path}")
        self.entries = [
            struct.unpack_from("<IIIIIII", self.raw, 40 + i * 28)
            for i in range(TILE_GRID * TILE_GRID)
        ]
        self._cache: dict[tuple[int, int], list] = {}

    def _tile(self, tx: int, tz: int) -> list:
        k = (tx, tz)
        if k in self._cache:
            return self._cache[k]
        if not (0 <= tx < TILE_GRID and 0 <= tz < TILE_GRID):
            self._cache[k] = []
            return []
        off, clen, _ulen, rv, ri, _cv, _ci = self.entries[tz * TILE_GRID + tx]
        if ri < 3:
            self._cache[k] = []
            return []
        p = zlib.decompress(self.raw[off : off + clen])
        ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", p, 0)
        verts = []
        for i in range(rv):
            qx, qy, qz, _nx, _ny, _qu, _qv, surf, feat, _ao, _hw = struct.unpack_from(
                "<hhhbbhhBBBB", p, 24 + i * 16
            )
            verts.append((ox + qx * sx, oy + qy * sy, oz + qz * sz, surf, feat))
        idxs = struct.unpack_from(f"<{ri}H", p, 24 + rv * 16)
        tris = []
        for i in range(0, ri, 3):
            v0, v1, v2 = verts[idxs[i]], verts[idxs[i + 1]], verts[idxs[i + 2]]
            if (v0[4] & FEAT_OUTER_SKIRT) or v0[3] == SURF_CURB:
                continue
            tris.append((
                min(v0[0], v1[0], v2[0]), max(v0[0], v1[0], v2[0]),
                min(v0[2], v1[2], v2[2]), max(v0[2], v1[2], v2[2]),
                v0, v1, v2,
            ))
        self._cache[k] = tris
        return tris

    def sample(self, x: float, z: float):
        tx = int(math.floor((x + ARENA_HALF) / TILE_SIZE))
        tz = int(math.floor((z + ARENA_HALF) / TILE_SIZE))
        best = None
        for minx, maxx, minz, maxz, v0, v1, v2 in self._tile(tx, tz):
            if x < minx - 0.02 or x > maxx + 0.02 or z < minz - 0.02 or z > maxz + 0.02:
                continue
            v0x, v0z = v1[0] - v0[0], v1[2] - v0[2]
            v1x, v1z = v2[0] - v0[0], v2[2] - v0[2]
            den = v0x * v1z - v0z * v1x
            if abs(den) < 1e-6:
                continue
            dx, dz = x - v0[0], z - v0[2]
            u = (dx * v1z - dz * v1x) / den
            v = (v0x * dz - v0z * dx) / den
            if u >= -0.01 and v >= -0.01 and u + v <= 1.01:
                y = v0[1] + u * (v1[1] - v0[1]) + v * (v2[1] - v0[1])
                if best is None or y > best[0]:
                    best = (y, v0[3], v0[4])
        return best


class RcgaChecker:
    def __init__(self, tiles_dir: Path):
        self.tiles_dir = tiles_dir
        self._cache: dict[tuple[int, int], list] = {}

    def _tile(self, tx: int, tz: int) -> list:
        k = (tx, tz)
        if k in self._cache:
            return self._cache[k]
        fp = self.tiles_dir / f"city_{tx}_{tz}.rcga"
        if not fp.exists():
            self._cache[k] = []
            return []
        raw = fp.read_bytes()
        _, _, _, _, bcnt, _ = struct.unpack_from("<4sIIIII", raw, 0)
        p = zlib.decompress(raw[24:])
        off = 0
        bldgs = []
        ts = 0
        for _ in range(bcnt):
            bid, zcnt, _lslot = struct.unpack_from("<HBB", p, off)
            ox, oy, oz, sx, sy, sz = struct.unpack_from("<ffffff", p, off + 4)
            fs = struct.unpack_from("<I", p, off + 28)[0]
            bldgs.append((bid, zcnt, (ox, oy, oz), (sx, sy, sz), fs))
            ts += zcnt
            off += 36
        slices = [struct.unpack_from("<IIII", p, off + i * 16) for i in range(ts)]
        off += ts * 16
        tris = []
        for _bid, zcnt, (ox, oy, oz), (sx, sy, sz), fs in bldgs:
            for s in range(fs, fs + zcnt):
                rvc, ric, cvc, cic = slices[s]
                verts = [
                    (ox + qx * sx, oy + qy * sy, oz + qz * sz)
                    for qx, qy, qz in (struct.unpack_from("<hhh", p, off + vi * 16) for vi in range(rvc))
                ]
                off += rvc * 16
                if ric >= 3:
                    idxs = struct.unpack_from(f"<{ric}H", p, off)
                    for j in range(0, ric, 3):
                        a, b, c = verts[idxs[j]], verts[idxs[j + 1]], verts[idxs[j + 2]]
                        tris.append((
                            min(a[0], b[0], c[0]), max(a[0], b[0], c[0]),
                            min(a[2], b[2], c[2]), max(a[2], b[2], c[2]),
                            a, b, c,
                        ))
                off += ric * 2 + cvc * 16 + cic * 2
        self._cache[k] = tris
        return tris

    def inside_building(self, x: float, z: float, r: float = 0.25) -> bool:
        txs = {
            (int(math.floor((x + ox + ARENA_HALF) / TILE_SIZE)),
             int(math.floor((z + oz + ARENA_HALF) / TILE_SIZE)))
            for ox in (-r - 1.0, r + 1.0)
            for oz in (-r - 1.0, r + 1.0)
        }
        probes = [(x, z), (x + r * 0.75, z), (x - r * 0.75, z), (x, z + r * 0.75), (x, z - r * 0.75)]
        for tx, tz in txs:
            for minx, maxx, minz, maxz, a, b, c in self._tile(tx, tz):
                if x + r < minx or x - r > maxx or z + r < minz or z - r > maxz:
                    continue
                v0x, v0z = b[0] - a[0], b[2] - a[2]
                v1x, v1z = c[0] - a[0], c[2] - a[2]
                den = v0x * v1z - v0z * v1x
                if abs(den) <= 1e-4:
                    continue
                for px, pz in probes:
                    dx, dz = px - a[0], pz - a[2]
                    u = (dx * v1z - dz * v1x) / den
                    v = (v0x * dz - v0z * dx) / den
                    if u >= -0.02 and v >= -0.02 and u + v <= 1.02:
                        return True
        return False


def generate_placements(out_dir: Path) -> Path:
    sion_dir = REPO_ROOT / "assets" / "maps" / "sion"
    rstr = RstrSampler(sion_dir / "streets_sion.rstr")
    rcga = RcgaChecker(sion_dir / "tiles")

    def item(asset: str, group: str, x: float, z: float, yaw_deg: float, y_offset: float = -0.02,
             cull_dist_m: float = 260.0, shadow: bool = True, note: str | None = None):
        d = {
            "kit": "props/rue_du_grand_pont",
            "asset": asset,
            "group": group,
            "x": round(x, 3),
            "z": round(z, 3),
            "yOffset": round(y_offset, 3),
            "yawDeg": round(yaw_deg, 2),
            "scale": 1.0,
            "alignToSlope": False,
            "cullDistM": cull_dist_m,
            "shadow": shadow,
        }
        if note:
            d["note"] = note
        return d

    # Hand-curated photo-matched candidates covering all 3 Rue du Grand-Pont landmarks:
    #  A) Place de la Grenette / Fontaine du Lion square (z ~ -310..-304, open OLD_TOWN!)
    #  B) Pedestrian northern Rue du Grand-Pont (z ~ -302..-262, west corridor x ~ -185..-178)
    #  C) Hotel de Ville / Townhall junction & lower street (z ~ -256..-190, west & east flanks)
    candidates = [
        # --- HERO: Fontaine du Lion (real GPS -168.84, -300.57 shifted 4.58m NW to (-170.0, -305.0)
        #     onto open OLD_TOWN deck so full 1.92m octagonal basin clears baked RCGA b1178 & b615) ---
        item(
            "grand_pont_fontaine_du_lion", "la_grenette_fountain",
            -170.0, -305.0, 22.0, y_offset=-0.04, cull_dist_m=600.0, shadow=True,
            note="Real GPS (-168.84, -300.57) sits inside baked RCGA b1178 (rstr=None); nearest full-clearance OLD_TOWN spot is (-170.0, -305.0), 4.58m NW, facing streetscape photo camera (-156.65, -306.89).",
        ),

        # --- Tapered anthracite prismatic streetlamps (flanking Rue du Grand-Pont, center clear!) ---
        item("grand_pont_prismatic_lamp", "la_grenette_fountain", -159.0, -307.2, 0.0, -0.02),
        item("grand_pont_prismatic_lamp", "la_grenette_fountain", -176.5, -307.4, 0.0, -0.02),
        item("grand_pont_prismatic_lamp", "rue_du_grand_pont_north", -183.8, -298.0, 0.0, -0.02),
        item("grand_pont_prismatic_lamp", "rue_du_grand_pont_north", -177.2, -292.0, 0.0, -0.02),
        item("grand_pont_prismatic_lamp", "rue_du_grand_pont_north", -185.0, -280.0, 0.0, -0.02),
        item("grand_pont_prismatic_lamp", "rue_du_grand_pont_north", -185.2, -269.0, 0.0, -0.02),
        item("grand_pont_prismatic_lamp", "hotel_de_ville", -188.2, -242.0, 0.0, -0.02),
        item("grand_pont_prismatic_lamp", "hotel_de_ville", -186.5, -228.5, 0.0, -0.02),
        item("grand_pont_prismatic_lamp", "hotel_de_ville", -172.0, -228.5, 0.0, -0.02),
        item("grand_pont_prismatic_lamp", "hotel_de_ville", -185.2, -210.0, 0.0, -0.02),
        item("grand_pont_prismatic_lamp", "townhall_junction", -185.0, -197.0, 0.0, -0.02),
        item("grand_pont_prismatic_lamp", "townhall_junction", -169.5, -194.5, 0.0, -0.02),

        # --- Turned granite bollards + sagged forged-iron chains (Hotel de Ville forecourt & Grenette) ---
        item("grand_pont_chained_bollards", "la_grenette_fountain", -163.0, -306.8, 0.0, -0.02),
        item("grand_pont_chained_bollards", "la_grenette_fountain", -174.8, -306.8, 0.0, -0.02),
        item("grand_pont_chained_bollards", "townhall_junction", -184.5, -190.5, 0.0, -0.02),
        item("grand_pont_chained_bollards", "townhall_junction", -167.2, -200.0, 0.0, -0.02),

        # --- Bistro cafe terraces + A-frame chalkboards (flanking edge, never blocking center lane) ---
        item("grand_pont_bistro_terrace", "la_grenette_fountain", -155.0, -307.0, -90.0, -0.01),
        item("grand_pont_bistro_terrace", "la_grenette_fountain", -181.2, -310.2, 18.0, -0.01),
        item("grand_pont_bistro_terrace", "rue_du_grand_pont_north", -184.5, -293.5, 90.0, -0.01),
        item("grand_pont_bistro_terrace", "rue_du_grand_pont_north", -184.5, -285.0, 90.0, -0.01),
        item("grand_pont_bistro_terrace", "rue_du_grand_pont_north", -184.8, -274.0, 90.0, -0.01),
        item("grand_pont_bistro_terrace", "hotel_de_ville", -166.0, -228.2, -90.0, -0.01),
        item("grand_pont_bistro_terrace", "hotel_de_ville", -161.5, -228.2, -90.0, -0.01),
        item("grand_pont_bistro_terrace", "hotel_de_ville", -158.0, -242.5, -90.0, -0.01),
        item("grand_pont_bistro_terrace", "townhall_junction", -162.5, -200.0, 0.0, -0.01),

        # --- Pedestal glass civic info kiosks + cantilevered wrought-iron heritage sign brackets ---
        item("grand_pont_heritage_sign_kiosk", "la_grenette_fountain", -181.5, -304.2, 90.0, -0.02),
        item("grand_pont_heritage_sign_kiosk", "rue_du_grand_pont_north", -184.8, -264.5, 90.0, -0.02),
        item("grand_pont_heritage_sign_kiosk", "hotel_de_ville", -188.5, -239.0, 90.0, -0.02),
        item("grand_pont_heritage_sign_kiosk", "hotel_de_ville", -169.8, -227.8, 0.0, -0.02),
        item("grand_pont_heritage_sign_kiosk", "townhall_junction", -187.5, -209.0, 90.0, -0.02),
        item("grand_pont_heritage_sign_kiosk", "townhall_junction", -180.8, -190.8, 0.0, -0.02),
    ]

    # Validate strictly against streets_sion.rstr (OLD_TOWN/SIDEWALK/PLAZA only), RCGA buildings,
    # zone bounds, and pairwise horizontal clearance!
    accepted: list[dict] = []
    rejected: list[dict] = []

    def probe_points(c: dict) -> list[tuple[float, float]]:
        x, z, asset = c["x"], c["z"], c["asset"]
        yaw = math.radians(c["yawDeg"])
        pts = [(x, z)]
        if asset == "grand_pont_chained_bollards":
            # Basis(Up, yaw): local +X = (cos(yaw), 0, -sin(yaw))
            lx, lz = math.cos(yaw), -math.sin(yaw)
            for s in (-1.35, -0.68, 0.68, 1.35):
                pts.append((x + s * lx, z + s * lz))
        elif asset == "grand_pont_fontaine_du_lion":
            for k in range(8):
                a = k * math.pi * 0.25
                pts.append((x + 1.80 * math.cos(a), z + 1.80 * math.sin(a)))
        elif asset == "grand_pont_bistro_terrace":
            for k in range(4):
                a = k * math.pi * 0.5 + yaw
                pts.append((x + 0.72 * math.cos(a), z + 0.72 * math.sin(a)))
        elif asset == "grand_pont_heritage_sign_kiosk":
            lx, lz = math.cos(yaw), -math.sin(yaw)
            pts.append((x - 0.55 * lx, z - 0.55 * lz))
            pts.append((x + 0.55 * lx, z + 0.55 * lz))
        return pts

    def try_place(c: dict) -> tuple[bool, str, float | None]:
        x, z, asset = c["x"], c["z"], c["asset"]
        if not (ZONE_X_MIN <= x <= ZONE_X_MAX and ZONE_Z_MIN <= z <= ZONE_Z_MAX):
            return False, "outside_zone_bounds", None
        base = rstr.sample(x, z)
        if base is None:
            return False, "no_rstr_deck", None
        if base[1] not in (SURF_OLD_TOWN, SURF_SIDEWALK, SURF_PLAZA):
            return False, f"non_pedestrian_surf_{base[1]}", None
        if base[2] & CARRIAGEWAY_FEAT_MASK:
            return False, f"road_marking_feat_{base[2]}", None

        rad = PROP_RADIUS[asset]
        for px, pz in probe_points(c):
            ps = rstr.sample(px, pz)
            if ps is None or ps[1] not in (SURF_OLD_TOWN, SURF_SIDEWALK, SURF_PLAZA):
                return False, f"edge_bad_surf_at_{px:.1f}_{pz:.1f}", None
            if rcga.inside_building(px, pz, 0.20):
                return False, f"edge_inside_bldg_at_{px:.1f}_{pz:.1f}", None
        if rcga.inside_building(x, z, min(0.8, rad * 0.45)):
            return False, "inside_rcga_building", None

        for other in accepted:
            oa = other["asset"]
            min_d = (rad + PROP_RADIUS[oa]) * 0.90
            if asset == "grand_pont_chained_bollards" or oa == "grand_pont_chained_bollards":
                min_d = max(min_d, 1.55)
            if math.hypot(other["x"] - x, other["z"] - z) < min_d:
                return False, f"overlaps_{oa}", None
        return True, "ok", base[0]

    for c in candidates:
        ok, reason, gy = try_place(c)
        if ok and gy is not None:
            c["groundY"] = round(gy, 3)
            c["surface"] = "OLD_TOWN" if rstr.sample(c["x"], c["z"])[1] == SURF_OLD_TOWN else "SIDEWALK"
            accepted.append(c)
        else:
            rejected.append({**c, "reason": reason})

    out_dir.mkdir(parents=True, exist_ok=True)
    out_path = out_dir / "placements.json"
    payload = {
        "version": 1,
        "zone": "rue_du_grand_pont",
        "bounds": {"x": [ZONE_X_MIN, ZONE_X_MAX], "z": [ZONE_Z_MIN, ZONE_Z_MAX]},
        "notes": (
            "Deterministic streets_sion.rstr-grounded Zone 4 placements (OLD_TOWN/SIDEWALK decks only, "
            "zero RCGA building overlap, central pedestrian spine preserved). "
            "Fontaine du Lion shifted 6.03m N from real GPS (-168.84, -300.57) to (-168.84, -306.60) "
            "because baked RCGA building b1178 covers (-168.84, -300.57) with rstr=None."
        ),
        "count": len(accepted),
        "placements": accepted,
    }
    out_path.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")

    by_asset = Counter(p["asset"] for p in accepted)
    by_group = Counter(p["group"] for p in accepted)
    print(f"[PLACEMENTS] {len(accepted)} accepted, {len(rejected)} rejected -> {out_path}")
    for a, cnt in sorted(by_asset.items()):
        print(f"  asset {a:34s} {cnt}")
    for g, cnt in sorted(by_group.items()):
        print(f"  group {g:34s} {cnt}")
    if rejected:
        print("Rejected:")
        for r in rejected:
            print(f"  {r['asset']} ({r['x']}, {r['z']}): {r['reason']}")
    return out_path


def parse_args() -> argparse.Namespace:
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else sys.argv[1:]
    ap = argparse.ArgumentParser(description="Build Sion Zone 4 Rue du Grand-Pont props & placements")
    ap.add_argument("--out-dir", default=str(REPO_ROOT / "assets" / "kits" / "sion" / "props" / "rue_du_grand_pont"))
    ap.add_argument("--sheet-dir", default="")
    ap.add_argument("--placements-only", action="store_true")
    return ap.parse_args(argv)


def main():
    args = parse_args()
    out_dir = Path(args.out_dir).resolve()
    if args.placements_only:
        generate_placements(out_dir)
        return
    sheet_dir = Path(args.sheet_dir).resolve() if args.sheet_dir else None
    stats = build_all_props_in_blender(out_dir, sheet_dir)
    total_bytes = sum(s["bytes"] for s in stats)
    total_tris = sum(s["triangles"] for s in stats)
    print(
        f"[DONE] {len(stats)} watertight props, {total_tris} tris, {total_bytes} bytes "
        f"({total_bytes / 1024:.1f} KiB) -> {out_dir}",
        flush=True,
    )


if __name__ == "__main__":
    main()
