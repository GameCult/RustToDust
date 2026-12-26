#!/usr/bin/env python3
"""Deterministic Blender 5.3.1 generator for the Sion UBS Bank & Corner Rotunda
(`assets/kits/sion/landmarks/ubs_bank/ubs_bank.glb`, replaces swisstopo bids [2044, 2028]).

Verified against:
  - swisstopo swissSURFACE3D 0.5m LiDAR DSM (tiles 2593-1120 & 2593-1119)
  - Mapillary street photos:
      * planta_h082_00_1129379934550732.jpg (NW corner + N Avenue du Midi facade)
      * planta_h130_00_119831483722783.jpg  (West Avenue de la Gare facade + rose/burgundy south bay)
      * ubs_south_c5_02_1130665887715237.jpg (NW granite terrace, white railing & corner soffit)
      * ubs_se_c5_03_1018123335407696.jpg   (SW/West facade louvers & 4th/5th-floor recessed balconies)

Architecture:
  - U-shaped modernist Swiss banking headquarters aligned to exact RCGA/LiDAR corners:
      * North Wing (32.85 m along Avenue du Midi) + West Wing (65.14 m along Avenue de la Gare)
        + South Wing (35.57 m) + stepped 5th-story attic floor matching dsm_05m (39..46.6 m).
      * Concave curved reflective-glass NW corner rotunda tucked beneath cantilevered white precast
        4th-floor roof slab, with dark horizontal louver band, charcoal UBS ground fascia, and
        5th-story stepped attic carrying crisp UBS 3-keys signage on both N & W parapet faces.
      * Crisp white precast stone cladding grid (with subtle panel joints & normal relief),
        flush & recessed dark-slate reflective curtain-wall bays with horizontal Venetian louvers,
        southern dusty-pink precast transition & burgundy arch-topped vertical stair shaft,
        and ground-level granite retaining terrace + white tubular pedestrian guardrails.

Usage:
  "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
      --background --factory-startup \\
      --python tools/maps/sion/build_sion_ubs_bank.py -- \\
      --out-dir assets/kits/sion/landmarks/ubs_bank
"""
from __future__ import annotations

import argparse
import json
import math
import os
import struct
import sys
import tempfile
from pathlib import Path
from typing import Sequence

import bmesh
import bpy
import numpy as np
from mathutils import Vector

REPO_ROOT = Path(__file__).resolve().parents[3]
UBS_ANCHOR = (-385.00, 24.00, 10.00)
REPLACES_CGA_BIDS = [2044, 2028]


def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def _save_jpg(arr: np.ndarray, path: Path, quality: int = 84) -> Path:
    h, w, c = arr.shape
    flipped = np.flipud(np.clip(arr, 0.0, 1.0))
    rgba = np.ones((h, w, 4), dtype=np.float32)
    rgba[..., :c] = flipped
    img = bpy.data.images.new(name=path.stem, width=w, height=h, alpha=False, float_buffer=False)
    img.colorspace_settings.name = "Non-Color"
    img.pixels.foreach_set(rgba.ravel())
    sc = bpy.context.scene
    prev = (
        sc.render.image_settings.file_format,
        sc.render.image_settings.color_mode,
        sc.render.image_settings.quality,
        sc.view_settings.view_transform,
        sc.view_settings.look,
        sc.view_settings.exposure,
        sc.view_settings.gamma,
    )
    sc.view_settings.view_transform = "Raw"
    sc.view_settings.look = "None"
    sc.view_settings.exposure = 0.0
    sc.view_settings.gamma = 1.0
    sc.render.image_settings.file_format = "JPEG"
    sc.render.image_settings.color_mode = "RGB"
    sc.render.image_settings.quality = quality
    img.save_render(str(path), scene=sc)
    bpy.data.images.remove(img)
    (
        sc.render.image_settings.file_format,
        sc.render.image_settings.color_mode,
        sc.render.image_settings.quality,
        sc.view_settings.view_transform,
        sc.view_settings.look,
        sc.view_settings.exposure,
        sc.view_settings.gamma,
    ) = prev
    return path


def _tileable_fbm(res: int, octaves: list[tuple[int, float]], seed: int) -> np.ndarray:
    rng = np.random.default_rng(seed)
    acc = np.zeros((res, res), dtype=np.float32)
    total_w = 0.0
    yy = np.arange(res, dtype=np.float32)
    xx = np.arange(res, dtype=np.float32)
    for freq, amp in octaves:
        grid = rng.random((freq, freq), dtype=np.float32)
        fy = (yy / res) * freq
        fx = (xx / res) * freq
        y0 = np.floor(fy).astype(np.int32) % freq
        x0 = np.floor(fx).astype(np.int32) % freq
        y1 = (y0 + 1) % freq
        x1 = (x0 + 1) % freq
        ty = fy - np.floor(fy)
        tx = fx - np.floor(fx)
        ty = ty * ty * (3.0 - 2.0 * ty)
        tx = tx * tx * (3.0 - 2.0 * tx)
        v00 = grid[y0[:, None], x0[None, :]]
        v10 = grid[y0[:, None], x1[None, :]]
        v01 = grid[y1[:, None], x0[None, :]]
        v11 = grid[y1[:, None], x1[None, :]]
        val = (
            (v00 * (1.0 - tx[None, :]) + v10 * tx[None, :]) * (1.0 - ty[:, None])
            + (v01 * (1.0 - tx[None, :]) + v11 * tx[None, :]) * ty[:, None]
        )
        acc += val * amp
        total_w += amp
    return np.clip(acc / max(total_w, 1e-6), 0.0, 1.0)


def _height_to_normal(height: np.ndarray, strength: float) -> np.ndarray:
    dhdx = (np.roll(height, -1, axis=1) - np.roll(height, 1, axis=1)) * 0.5 * strength
    dhdy = (np.roll(height, -1, axis=0) - np.roll(height, 1, axis=0)) * 0.5 * strength
    nx, ny, nz = -dhdx, dhdy, np.ones_like(height)
    inv = 1.0 / np.sqrt(nx * nx + ny * ny + nz * nz + 1e-8)
    return np.stack([nx * inv * 0.5 + 0.5, ny * inv * 0.5 + 0.5, nz * inv * 0.5 + 0.5], axis=-1)


# Clean 5x7 pixel font for crisp UBS / Visana signage
_FONT_5X7: dict[str, tuple[str, ...]] = {
    "U": ("#...#", "#...#", "#...#", "#...#", "#...#", "#...#", ".###."),
    "B": ("####.", "#...#", "#...#", "####.", "#...#", "#...#", "####."),
    "S": (".####", "#....", "#....", ".###.", "....#", "....#", "####."),
    "V": ("#...#", "#...#", "#...#", "#...#", ".#.#.", ".#.#.", "..#.."),
    "I": (".###.", "..#..", "..#..", "..#..", "..#..", "..#..", ".###."),
    "A": ("..#..", ".#.#.", "#...#", "#####", "#...#", "#...#", "#...#"),
    "N": ("#...#", "##..#", "#.#.#", "#..##", "#...#", "#...#", "#...#"),
    " ": (".....", ".....", ".....", ".....", ".....", ".....", "....."),
}


def _draw_text(canvas: np.ndarray, text: str, x0: int, y0: int, scale: int, color: tuple[float, float, float], gap: int = 1):
    h, w = canvas.shape[:2]
    cx = x0
    for ch in text.upper():
        g = _FONT_5X7.get(ch, _FONT_5X7[" "])
        for ry, row in enumerate(g):
            for rx, px in enumerate(row):
                if px == "#":
                    y_a, y_b = max(0, y0 + ry * scale), min(h, y0 + (ry + 1) * scale)
                    x_a, x_b = max(0, cx + rx * scale), min(w, cx + (rx + 1) * scale)
                    if y_a < y_b and x_a < x_b:
                        canvas[y_a:y_b, x_a:x_b] = color
        cx += (5 + gap) * scale


def _generate_ubs_textures(tex_dir: Path) -> dict[str, dict[str, Path]]:
    res = 256
    out: dict[str, dict[str, Path]] = {}

    # 1. White architectural precast stone cladding grid (bright crisp Swiss white without blowing out)
    n_w = _tileable_fbm(res, [(6, 0.35), (20, 0.35), (56, 0.30)], 701)
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)
    gy = ((yy / res) * 2.0) % 1.0
    gx = ((xx / res) * 2.0) % 1.0
    seam = (gy < 0.022) | (gy > 0.978) | (gx < 0.022) | (gx > 0.978)
    panel_tone = 0.85 + 0.025 * (n_w - 0.5)
    tone = np.where(seam, 0.60, panel_tone)
    alb_w = np.stack([tone * 1.00, tone * 0.995, tone * 0.985], axis=-1)
    h_w = np.where(seam, 0.20, 0.78 + 0.16 * n_w)
    out["white_precast"] = {
        "base": _save_jpg(alb_w, tex_dir / "ubs_white_precast_base.jpg", quality=84),
        "normal": _save_jpg(_height_to_normal(h_w, 3.2), tex_dir / "ubs_white_precast_nrm.jpg", quality=76),
    }

    # 2. Pale dusty-rose/pink precast panel grid for southern Avenue de la Gare bay (planta_h130!)
    alb_p = np.stack([tone * 0.96, tone * 0.82, tone * 0.83], axis=-1)
    out["rose_precast"] = {
        "base": _save_jpg(alb_p, tex_dir / "ubs_rose_precast_base.jpg", quality=82),
        "normal": out["white_precast"]["normal"],
    }

    # 3. Dark-slate horizontal Venetian louver / blind texture (for curtain-wall window bays!)
    n_lv = _tileable_fbm(res, [(8, 0.35), (32, 0.65)], 702)
    slat = 0.55 + 0.45 * np.sin((yy / res) * 32.0 * math.pi * 2.0)
    # Subtle vertical window reflection bands
    vert_m = np.where(((xx / res) * 4.0) % 1.0 < 0.06, 0.45, 1.0)
    lv_val = (0.24 + 0.06 * (n_lv - 0.5)) * (0.65 + 0.35 * slat) * vert_m
    alb_lv = np.stack([lv_val * 0.88, lv_val * 0.95, lv_val * 1.06], axis=-1)
    out["louver_curtain"] = {
        "base": _save_jpg(alb_lv, tex_dir / "ubs_louver_base.jpg", quality=82),
        "normal": _save_jpg(_height_to_normal(slat, 3.8), tex_dir / "ubs_louver_nrm.jpg", quality=74),
    }

    # 4. Reflective steel-blue-grey curtain-wall glazing with crisp dark mullion framing
    sky_grad = 0.24 + 0.14 * (1.0 - yy / res) + 0.05 * np.sin((xx / res) * 14.0 + (yy / res) * 6.0)
    mull_x = ((xx / res) * 4.0) % 1.0
    mull_y = ((yy / res) * 2.0) % 1.0
    is_mull = (mull_x < 0.05) | (mull_x > 0.95) | (mull_y < 0.05) | (mull_y > 0.95)
    gl_r = np.where(is_mull, 0.14, sky_grad * 0.62)
    gl_g = np.where(is_mull, 0.16, sky_grad * 0.86)
    gl_b = np.where(is_mull, 0.19, sky_grad * 1.08)
    out["curtain_glass"] = {
        "base": _save_jpg(np.stack([gl_r, gl_g, gl_b], axis=-1), tex_dir / "ubs_curtain_glass_base.jpg", quality=84),
    }

    # 4b. Dark reflective ground-floor architectural storefront glazing texture (replaces flat cyan slab!)
    sf_grad = 0.08 + 0.06 * (1.0 - yy / res) + 0.03 * np.sin((xx / res) * 18.0 + (yy / res) * 5.0)
    # Subtle interior vertical columns / venetian blinds hint inside banking hall
    sf_int = np.where((((xx / res) * 3.0) % 1.0) < 0.16, 0.52, 1.0)
    sf_slat = 0.84 + 0.16 * np.sin((yy / res) * 26.0 * math.pi * 2.0)
    sf_r = sf_grad * 0.48 * sf_int * sf_slat
    sf_g = sf_grad * 0.78 * sf_int * sf_slat
    sf_b = sf_grad * 0.92 * sf_int * sf_slat
    out["storefront_glass"] = {
        "base": _save_jpg(np.stack([sf_r, sf_g, sf_b], axis=-1), tex_dir / "ubs_storefront_glass_base.jpg", quality=84),
    }

    # 5. Ground-level weathered grey-brown Valais granite retaining terrace wall (planta_h082 & ubs_south_c5_02)
    n_gr = _tileable_fbm(res, [(8, 0.4), (24, 0.35), (64, 0.25)], 703)
    row_i = np.floor((yy / res) * 5.0).astype(np.int32)
    u_sh = (row_i % 2) * 0.5
    gy_g = ((yy / res) * 5.0) % 1.0
    gx_g = (((xx / res) * 3.0) + u_sh) % 1.0
    mort = (gy_g < 0.045) | (gy_g > 0.955) | (gx_g < 0.03) | (gx_g > 0.97)
    gr_t = np.where(mort, 0.22, 0.38 + 0.08 * (n_gr - 0.5))
    alb_gr = np.stack([gr_t * 1.06, gr_t * 0.94, gr_t * 0.90], axis=-1)
    out["granite_terrace"] = {
        "base": _save_jpg(alb_gr, tex_dir / "ubs_granite_terrace_base.jpg", quality=82),
        "normal": _save_jpg(_height_to_normal(np.where(mort, 0.1, n_gr), 3.6), tex_dir / "ubs_granite_terrace_nrm.jpg", quality=74),
    }

    # 6. UBS Attic Sign Plaque (white precast ground + crisp 3-keys emblem + crimson UBS text)
    sw, sh = 512, 128
    sign_w = np.ones((sh, sw, 3), dtype=np.float32) * np.array([0.85, 0.845, 0.835], dtype=np.float32)
    sy_g, sx_g = np.mgrid[0:sh, 0:sw].astype(np.float32)
    em_c = (np.abs(sx_g - 110) < 32) & (np.abs(sy_g - 64) < 38)
    sign_w[em_c] = np.array([0.76, 0.10, 0.12], dtype=np.float32)
    for ky in (40, 64, 88):
        bar = (sx_g >= 86) & (sx_g <= 134) & (np.abs(sy_g - ky) < 4)
        sign_w[bar] = np.array([0.86, 0.85, 0.84], dtype=np.float32)
    _draw_text(sign_w, "UBS", 162, 24, 12, (0.14, 0.15, 0.18), gap=2)
    out["ubs_sign_light"] = {"base": _save_jpg(sign_w, tex_dir / "ubs_sign_light.jpg", quality=88)}

    # 7. UBS Dark Charcoal Canopy Fascia Sign (charcoal ground + crisp red keys + white UBS text)
    sign_d = np.ones((sh, sw, 3), dtype=np.float32) * np.array([0.16, 0.17, 0.19], dtype=np.float32)
    sign_d[em_c] = np.array([0.76, 0.14, 0.16], dtype=np.float32)
    for ky in (42, 64, 86):
        bar = (sx_g >= 100) & (sx_g <= 144) & (np.abs(sy_g - ky) < 4)
        sign_d[bar] = np.array([0.16, 0.17, 0.19], dtype=np.float32)
    _draw_text(sign_d, "UBS", 172, 30, 10, (0.88, 0.88, 0.88), gap=2)
    out["ubs_sign_dark"] = {"base": _save_jpg(sign_d, tex_dir / "ubs_sign_dark.jpg", quality=86)}

    # 8. Gravel / membrane flat roof deck
    n_rf = _tileable_fbm(res, [(12, 0.4), (36, 0.35), (84, 0.25)], 704)
    rf_v = 0.28 + 0.08 * (n_rf - 0.5)
    out["roof_gravel"] = {
        "base": _save_jpg(np.stack([rf_v, rf_v * 0.99, rf_v * 0.97], axis=-1), tex_dir / "ubs_roof_gravel.jpg", quality=78),
    }

    return out


def _make_mat(
    name: str,
    col=(0.5, 0.5, 0.5, 1.0),
    metallic: float = 0.0,
    roughness: float = 0.78,
    alpha: float = 1.0,
    tex: dict[str, Path] | None = None,
) -> bpy.types.Material:
    mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    bsdf.inputs["Base Color"].default_value = col
    bsdf.inputs["Metallic"].default_value = metallic
    bsdf.inputs["Roughness"].default_value = roughness
    if alpha < 0.999:
        bsdf.inputs["Alpha"].default_value = alpha
        if hasattr(mat, "blend_method"):
            mat.blend_method = "BLEND"
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
    if tex:
        if "base" in tex:
            tb = nt.nodes.new("ShaderNodeTexImage")
            tb.image = bpy.data.images.load(str(tex["base"]))
            tb.image.colorspace_settings.name = "sRGB"
            tb.image.pack()
            nt.links.new(tb.outputs["Color"], bsdf.inputs["Base Color"])
        if "normal" in tex:
            tn = nt.nodes.new("ShaderNodeTexImage")
            tn.image = bpy.data.images.load(str(tex["normal"]))
            tn.image.colorspace_settings.name = "Non-Color"
            tn.image.pack()
            nmap = nt.nodes.new("ShaderNodeNormalMap")
            nmap.inputs["Strength"].default_value = 0.80
            nt.links.new(tn.outputs["Color"], nmap.inputs["Color"])
            nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])
    mat.use_backface_culling = True
    return mat


class WorldMeshBuilder:
    def __init__(self, anchor: tuple[float, float, float], mats: dict[str, bpy.types.Material]):
        self.anchor = anchor
        self.mats = mats
        self.mat_order = list(mats.keys())
        self.mat_idx = {k: i for i, k in enumerate(self.mat_order)}
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")

    def _to_b(self, p: Sequence[float]) -> Vector:
        ax, ay, az = self.anchor
        return g2b((p[0] - ax, p[1] - ay, p[2] - az))

    def add_face(self, verts_w: Sequence[Sequence[float]], mat: str, uvs=None, uv_scale: float = 0.25):
        bvs = [self.bm.verts.new(self._to_b(v)) for v in verts_w]
        try:
            f = self.bm.faces.new(bvs)
        except ValueError:
            return None
        f.material_index = self.mat_idx[mat]
        f.smooth = False
        if uvs is not None:
            for lp, uv in zip(f.loops, uvs):
                lp[self.uv_layer].uv = uv
        else:
            p0 = Vector(verts_w[0])
            n = (Vector(verts_w[1]) - p0).cross(Vector(verts_w[2]) - p0)
            if abs(n.y) >= abs(n.x) and abs(n.y) >= abs(n.z):
                for lp, v in zip(f.loops, verts_w):
                    lp[self.uv_layer].uv = (v[0] * uv_scale, v[2] * uv_scale)
            else:
                for lp, v in zip(f.loops, verts_w):
                    lp[self.uv_layer].uv = ((v[0] + v[2]) * uv_scale, v[1] * uv_scale)
        return f

    def add_oriented_box(
        self,
        origin_xz: tuple[float, float],
        u_dir: tuple[float, float],
        v_dir: tuple[float, float],
        u0: float, u1: float,
        y0: float, y1: float,
        v0: float, v1: float,
        mat: str,
        uv_scale: float = 0.22,
    ):
        ox, oz = origin_xz
        ux, uz = u_dir
        vx, vz = v_dir
        det = ux * vz - uz * vx
        if det < 0:
            v0, v1 = v1, v0

        def pt(u: float, y: float, v: float) -> tuple[float, float, float]:
            return (ox + u * ux + v * vx, y, oz + u * uz + v * vz)

        p = [
            pt(u0, y0, v0), pt(u1, y0, v0), pt(u1, y0, v1), pt(u0, y0, v1),
            pt(u0, y1, v0), pt(u1, y1, v0), pt(u1, y1, v1), pt(u0, y1, v1),
        ]
        faces = [
            (p[0], p[1], p[2], p[3]),
            (p[7], p[6], p[5], p[4]),
            (p[0], p[4], p[5], p[1]),
            (p[2], p[6], p[7], p[3]),
            (p[3], p[7], p[4], p[0]),
            (p[1], p[5], p[6], p[2]),
        ]
        if det < 0:
            faces = [tuple(reversed(f)) for f in faces]
        for q in faces:
            self.add_face(q, mat, uv_scale=uv_scale)

    def add_cylinder_between(
        self,
        a: tuple[float, float, float],
        b: tuple[float, float, float],
        r0: float,
        r1: float,
        segs: int,
        mat: str,
    ):
        va, vb = Vector(a), Vector(b)
        d = vb - va
        ln = d.length
        if ln < 1e-5:
            return
        axis = d / ln
        up = Vector((0.0, 1.0, 0.0)) if abs(axis.y) < 0.92 else Vector((1.0, 0.0, 0.0))
        t1 = axis.cross(up).normalized()
        t2 = axis.cross(t1).normalized()
        ring0, ring1 = [], []
        for i in range(segs):
            th = 2.0 * math.pi * i / segs
            off = math.cos(th) * t1 + math.sin(th) * t2
            ring0.append(tuple(va + off * r0))
            ring1.append(tuple(vb + off * r1))
        for i in range(segs):
            ni = (i + 1) % segs
            self.add_face((ring0[i], ring0[ni], ring1[ni], ring1[i]), mat)
        self.add_face(tuple(reversed(ring0)), mat)
        self.add_face(tuple(ring1), mat)

    def finalize(self, name: str):
        bmesh.ops.remove_doubles(self.bm, verts=self.bm.verts, dist=0.001)
        bmesh.ops.recalc_face_normals(self.bm, faces=self.bm.faces)
        mesh = bpy.data.meshes.new(name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for k in self.mat_order:
            mesh.materials.append(self.mats[k])
        tri_count = sum(max(len(p.vertices) - 2, 1) for p in mesh.polygons)
        obj = bpy.data.objects.new(name, mesh)
        bpy.context.collection.objects.link(obj)
        return obj, tri_count


def _build_ubs_bank_geometry(mb: WorldMeshBuilder):
    """Build the U-shaped Sion UBS Bank + curved glass corner rotunda + granite terrace."""
    # Exact outer corners from bid=2044 RCGA & LiDAR dsm_05m:
    #   P_NW = (-407.65, -13.71)
    #   P_NE = (-377.74, -27.30) -> length = 32.85m, u_N = (0.9105, -0.4137), v_N = (0.4137, 0.9105)
    #   P_SW = (-386.55, +47.92) -> length = 65.14m, v_W = (0.3239, 0.9461), u_W = (0.9461, -0.3239)
    #   P_SE = (-353.99, +33.61) -> length = 35.57m, u_S = (0.9154, -0.4023), v_S = (-0.4023, -0.9154)
    p_nw = (-407.65, -13.71)
    u_n, v_n = (0.9105, -0.4137), (0.4137, 0.9105)
    u_w, v_w = (0.9461, -0.3239), (0.3239, 0.9461)
    p_sw = (-386.55, 47.92)
    u_s, v_s = (0.9154, -0.4023), (-0.4023, -0.9154)

    # Helper to emit a solid pitched-ridge roof cap over an oriented wing box (eave_0 -> ridge -> eave_1)
    def add_pitched_cap(origin_xz, ud, vd, u0, u1, v0, v1, y_eave0, y_ridge, y_eave1, ridge_along_u: bool, mat: str, y_base: float):
        ox, oz = origin_xz
        ux, uz = ud
        vx, vz = vd
        def pt(u, y, v):
            return (ox + u * ux + v * vx, y, oz + u * uz + v * vz)
        det = ux * vz - uz * vx
        def emit(face):
            mb.add_face(tuple(reversed(face)) if det < 0 else face, mat, uv_scale=0.22)
        if ridge_along_u:
            vm = 0.5 * (v0 + v1)
            p00, p10 = pt(u0, y_eave0, v0), pt(u1, y_eave0, v0)
            p01, p11 = pt(u0, y_eave1, v1), pt(u1, y_eave1, v1)
            rm0, rm1 = pt(u0 + 2.0, y_ridge, vm), pt(u1 - 2.0, y_ridge, vm)
            b00, b10, b01, b11 = pt(u0, y_base, v0), pt(u1, y_base, v0), pt(u0, y_base, v1), pt(u1, y_base, v1)
            emit((p00, rm0, rm1, p10))
            emit((p11, rm1, rm0, p01))
            emit((p00, p01, rm0))
            emit((p10, rm1, p11))
            # side skirts down to y_base
            emit((b00, p00, p10, b10))
            emit((b11, p11, p01, b01))
            emit((b01, p01, p00, b00))
            emit((b10, p10, p11, b11))
        else:
            um = 0.5 * (u0 + u1)
            p00, p01 = pt(u0, y_eave0, v0), pt(u0, y_eave0, v1)
            p10, p11 = pt(u1, y_eave1, v0), pt(u1, y_eave1, v1)
            rm0, rm1 = pt(um, y_ridge, v0 + 2.0), pt(um, y_ridge, v1 - 2.0)
            b00, b01, b10, b11 = pt(u0, y_base, v0), pt(u0, y_base, v1), pt(u1, y_base, v0), pt(u1, y_base, v1)
            emit((p00, p01, rm1, rm0))
            emit((p11, p10, rm0, rm1))
            emit((p00, rm0, p10))
            emit((p01, p11, rm1))
            emit((b00, b01, p01, p00))
            emit((b11, b10, p10, p11))
            emit((b00, p00, p10, b10))
            emit((b01, b11, p11, p01))

    y_skirt = 19.50   # >= 2.5m buried below min surrounding ground (22.38m)
    y_f4_top = 42.35  # main 4th-floor parapet cornice (North/NW)
    y_parapet = 42.75 # perimeter roof parapet lip (North/NW)
    y_attic_top = 46.35  # stepped 5th-story attic roof (matches LiDAR 45.8..46.8m)
    y_west_eave = 39.35  # West Wing outer eave height
    y_south_eave = 38.80 # South Wing outer eave height

    # -----------------------------------------------------------------------
    # 1. NORTH WING (along Avenue du Midi, 32.85 m long x 15.2 m deep)
    #    Recessed at NW corner (u_n in [0..5.2]) on floors 1-3 for the curved glass rotunda!
    # -----------------------------------------------------------------------
    # Deep foundation & dark ground-floor charcoal fascia/arcade base
    mb.add_oriented_box(p_nw, u_n, v_n, 0.0, 32.85, y_skirt, 28.10, -0.20, 15.20, "dark_charcoal", uv_scale=0.25)
    # Ground-floor storefront reflective teal-blue glass + crisp vertical mullions & transom along North facade
    mb.add_oriented_box(p_nw, u_n, v_n, 5.80, 31.60, 25.00, 27.65, -0.26, 0.05, "storefront_glass", uv_scale=0.32)
    mb.add_oriented_box(p_nw, u_n, v_n, 5.80, 31.60, 26.85, 26.95, -0.32, -0.22, "dark_charcoal")
    for mu in np.arange(6.0, 31.8, 2.05):
        mb.add_oriented_box(p_nw, u_n, v_n, mu - 0.06, mu + 0.06, 25.00, 27.72, -0.33, -0.22, "dark_charcoal")
    # Dark charcoal horizontal retail canopy fascia band (y=27.75 .. 28.60 m) wrapping North facade
    mb.add_oriented_box(p_nw, u_n, v_n, -0.35, 32.85, 27.75, 28.60, -0.42, 0.40, "dark_charcoal", uv_scale=0.25)

    # Floors 2–4 white precast concrete main wing (set back at NW corner [0..5.2] x [0..5.2] on floors 2-3!)
    mb.add_oriented_box(p_nw, u_n, v_n, 5.20, 32.85, 28.60, y_f4_top, -0.20, 15.20, "white_precast", uv_scale=0.22)
    mb.add_oriented_box(p_nw, u_n, v_n, 3.20, 5.20, 28.60, y_f4_top, 3.20, 15.20, "white_precast", uv_scale=0.22)
    # Recessed dark-charcoal soffit ceiling directly above the concave NW corner rotunda (NO protruding box!)
    # Plus a flush chamfered 4th-story white precast parapet beam above the curved chord (y=39.28 .. 42.35)!
    p_jn = (p_nw[0] + 5.20 * u_n[0], p_nw[1] + 5.20 * u_n[1])
    p_jw = (p_nw[0] + 5.20 * v_w[0], p_nw[1] + 5.20 * v_w[1])
    ch_dx, ch_dz = p_jw[0] - p_jn[0], p_jw[1] - p_jn[1]
    ch_len = math.hypot(ch_dx, ch_dz)
    ch_u = (ch_dx / ch_len, ch_dz / ch_len)
    # Inward perpendicular (ESE toward building interior, +X/+Z): rotate ch_u=(−0.40,+0.92) -> (+0.92,+0.40)
    ch_v = (ch_u[1], -ch_u[0])
    assert ch_v[0] > 0 and ch_v[1] > 0, f"Expected inward ch_v (+X,+Z), got {ch_v}"
    # Dark soffit slab tucked strictly inside the chamfer chord (cv >= 0.04) over the concave glass bay
    mb.add_oriented_box(p_jn, ch_u, ch_v, 0.05, ch_len - 0.05, 39.12, 39.32, 0.04, 3.60, "dark_charcoal", uv_scale=0.25)
    # Chamfered 4th-floor white precast parapet prism spanning cleanly inward from p_jn..p_jw chord (y=39.28..42.35)
    mb.add_oriented_box(p_jn, ch_u, ch_v, -0.10, ch_len + 0.10, 39.28, y_f4_top, -0.05, 3.80, "white_precast", uv_scale=0.22)
    mb.add_oriented_box(p_jn, ch_u, ch_v, -0.05, ch_len + 0.05, y_f4_top - 0.10, y_f4_top + 0.06, 0.00, 3.70, "roof_gravel", uv_scale=0.25)
    # Side white precast cheek returns tying chamfered parapet into N & W wings cleanly
    mb.add_oriented_box(p_nw, u_n, v_n, 5.00, 6.20, 39.28, y_f4_top, -0.20, 5.20, "white_precast", uv_scale=0.22)
    mb.add_oriented_box(p_nw, u_w, v_w, -0.25, 5.20, 39.28, y_f4_top, 5.00, 6.20, "white_precast", uv_scale=0.22)

    # North facade recessed curtain-wall & louvered window bays (planta_h082!)
    for bay_u0, bay_u1 in [(7.8, 14.2), (16.8, 23.8), (26.2, 31.2)]:
        mb.add_oriented_box(p_nw, u_n, v_n, bay_u0, bay_u1, 29.20, 38.60, -0.28, -0.05, "curtain_glass", uv_scale=0.35)
        mb.add_oriented_box(p_nw, u_n, v_n, bay_u0 + 0.05, bay_u1 - 0.05, 29.25, 30.80, -0.31, -0.15, "louver_curtain", uv_scale=0.45)
        mb.add_oriented_box(p_nw, u_n, v_n, bay_u0 + 0.05, bay_u1 - 0.05, 33.10, 34.40, -0.31, -0.15, "louver_curtain", uv_scale=0.45)
        mb.add_oriented_box(p_nw, u_n, v_n, bay_u0 + 0.2, bay_u1 - 0.2, 39.55, 41.65, -0.26, -0.05, "curtain_glass", uv_scale=0.35)

    # North wing parapet & sloped roof cap + 5th-story attic brought forward to v_n=1.8m (matches planta_h082!)
    mb.add_oriented_box(p_nw, u_n, v_n, -0.25, 32.85, y_f4_top - 0.10, y_parapet, -0.25, 0.25, "white_precast", uv_scale=0.25)
    add_pitched_cap(p_nw, u_n, v_n, 0.00, 32.75, 0.00, 15.10, 42.35, 44.30, 42.40, True, "roof_gravel", y_f4_top - 0.30)
    mb.add_oriented_box(p_nw, u_n, v_n, 1.80, 28.50, y_f4_top, y_attic_top, 1.80, 11.60, "white_precast", uv_scale=0.22)
    mb.add_oriented_box(p_nw, u_n, v_n, 1.90, 28.40, y_attic_top - 0.10, y_attic_top + 0.08, 1.90, 11.50, "roof_gravel", uv_scale=0.25)
    for wu in (9.5, 11.4, 14.8, 16.7, 20.2, 22.1, 25.0):
        mb.add_oriented_box(p_nw, u_n, v_n, wu - 0.45, wu + 0.45, 43.25, 45.45, 1.70, 1.88, "curtain_glass", uv_scale=0.45)

    # -----------------------------------------------------------------------
    # 2. WEST WING (along Avenue de la Gare, 65.14 m long x 14.5 m deep)
    #    Outer edge u_w=-0.25 encloses bid=2044 zi=32 roof eaves cleanly!
    # -----------------------------------------------------------------------
    mb.add_oriented_box(p_nw, u_w, v_w, -0.25, 14.50, y_skirt, 28.10, 5.20, 65.14, "dark_charcoal", uv_scale=0.25)
    # Ground-floor glass storefronts + vertical mullions & transom bars along Avenue de la Gare
    for gv0, gv1 in [(5.8, 18.5), (21.0, 34.0), (37.5, 46.5), (49.5, 62.5)]:
        mb.add_oriented_box(p_nw, u_w, v_w, -0.32, 0.05, 24.10, 27.60, gv0, gv1, "storefront_glass", uv_scale=0.32)
        mb.add_oriented_box(p_nw, u_w, v_w, -0.38, -0.28, 26.75, 26.86, gv0, gv1, "dark_charcoal")
        for mv in np.arange(gv0 + 0.25, gv1, 2.05):
            mb.add_oriented_box(p_nw, u_w, v_w, -0.39, -0.28, 24.10, 27.68, mv - 0.06, mv + 0.06, "dark_charcoal")
    # Dark charcoal canopy fascia wrapping West facade (v_w = -0.35 .. 46.0)
    mb.add_oriented_box(p_nw, u_w, v_w, -0.42, 0.40, 27.75, 28.60, -0.35, 46.00, "dark_charcoal", uv_scale=0.25)

    # Northern white precast block of West Wing (v_w = 5.2 .. 46.5 m)
    mb.add_oriented_box(p_nw, u_w, v_w, -0.25, 14.50, 28.60, y_f4_top, 5.20, 18.00, "white_precast", uv_scale=0.22)
    mb.add_oriented_box(p_nw, u_w, v_w, -0.25, 3.20, 28.60, y_west_eave, 18.00, 46.50, "white_precast", uv_scale=0.22)
    mb.add_oriented_box(p_nw, u_w, v_w, 3.20, 14.50, 28.60, 40.60, 18.00, 46.50, "white_precast", uv_scale=0.22)
    # West Wing parapet & LiDAR-fitted pitched/terrace roof caps
    mb.add_oriented_box(p_nw, u_w, v_w, -0.25, 0.25, y_f4_top - 0.10, y_parapet, -0.25, 18.00, "white_precast", uv_scale=0.25)
    add_pitched_cap(p_nw, u_w, v_w, 0.00, 14.40, 5.20, 18.00, 42.30, 44.30, 42.40, False, "roof_gravel", 42.00)
    add_pitched_cap(p_nw, u_w, v_w, 0.00, 14.40, 18.00, 46.50, 39.40, 43.25, 41.40, False, "roof_gravel", 39.10)

    # Stepped 5th-story West Wing corner attic (u_w=1.80..12.20, v_w=1.80..18.50, matches planta_h082 & encloses bid=2028!)
    mb.add_oriented_box(p_nw, u_w, v_w, 1.80, 12.20, y_f4_top, y_attic_top, 1.80, 18.50, "white_precast", uv_scale=0.22)
    mb.add_oriented_box(p_nw, u_w, v_w, 1.90, 12.10, y_attic_top - 0.10, y_attic_top + 0.08, 1.90, 18.40, "roof_gravel", uv_scale=0.25)
    for wv in (10.5, 12.5, 14.8, 16.8):
        mb.add_oriented_box(p_nw, u_w, v_w, 1.70, 1.88, 43.25, 45.45, wv - 0.45, wv + 0.45, "curtain_glass", uv_scale=0.45)

    # West facade flush & recessed curtain-wall bays + horizontal louvers (planta_h130 & ubs_se_c5_03!)
    for bay_v0, bay_v1 in [(7.5, 17.2), (20.2, 27.5), (30.5, 43.5)]:
        mb.add_oriented_box(p_nw, u_w, v_w, -0.34, -0.05, 29.20, 38.30, bay_v0, bay_v1, "curtain_glass", uv_scale=0.35)
        mb.add_oriented_box(p_nw, u_w, v_w, -0.37, -0.15, 29.25, 30.80, bay_v0 + 0.05, bay_v1 - 0.05, "louver_curtain", uv_scale=0.45)
        mb.add_oriented_box(p_nw, u_w, v_w, -0.37, -0.15, 33.10, 34.40, bay_v0 + 0.05, bay_v1 - 0.05, "louver_curtain", uv_scale=0.45)
    mb.add_oriented_box(p_nw, u_w, v_w, 3.08, 3.28, 39.40, 41.30, 19.00, 44.50, "curtain_glass", uv_scale=0.35)

    # Southern dusty-pink precast transition bay (v_w = 46.5 .. 65.14 m, matches planta_h130 right!)
    mb.add_oriented_box(p_nw, u_w, v_w, -0.25, 3.20, 28.60, y_south_eave, 46.50, 65.14, "rose_precast", uv_scale=0.22)
    mb.add_oriented_box(p_nw, u_w, v_w, 3.20, 14.50, 28.60, 40.30, 46.50, 65.14, "rose_precast", uv_scale=0.22)
    add_pitched_cap(p_nw, u_w, v_w, 0.00, 14.40, 46.50, 65.04, 38.85, 42.90, 40.50, False, "roof_gravel", 38.60)
    mb.add_oriented_box(p_nw, u_w, v_w, -0.36, 0.15, 25.00, 39.00, 53.50, 56.20, "burgundy_stair", uv_scale=0.30)
    mb.add_oriented_box(p_nw, u_w, v_w, -0.32, -0.05, 29.20, 38.00, 48.00, 52.80, "curtain_glass", uv_scale=0.38)
    mb.add_oriented_box(p_nw, u_w, v_w, -0.32, -0.05, 29.20, 38.00, 57.00, 63.50, "curtain_glass", uv_scale=0.38)

    # -----------------------------------------------------------------------
    # 3. SOUTH WING (along Rue de Lausanne / southern return, 35.57 m long x 15.9 m deep)
    # -----------------------------------------------------------------------
    mb.add_oriented_box(p_sw, u_s, v_s, 0.0, 35.57, y_skirt, 28.60, 0.0, 15.90, "dark_charcoal", uv_scale=0.25)
    mb.add_oriented_box(p_sw, u_s, v_s, 14.50, 35.57, 28.60, y_south_eave, 0.0, 3.20, "rose_precast", uv_scale=0.22)
    mb.add_oriented_box(p_sw, u_s, v_s, 14.50, 35.57, 28.60, 40.30, 3.20, 15.90, "rose_precast", uv_scale=0.22)
    add_pitched_cap(p_sw, u_s, v_s, 14.50, 35.47, 0.10, 15.80, 38.80, 43.00, 39.20, True, "roof_gravel", 38.60)
    # South facade ribbon windows
    for sv0, sv1 in [(16.5, 22.5), (24.5, 33.0)]:
        mb.add_oriented_box(p_sw, u_s, v_s, sv0, sv1, 29.20, 38.20, -0.12, 0.08, "curtain_glass", uv_scale=0.38)

    # -----------------------------------------------------------------------
    # 4. CONCAVE CURVED-GLASS NW CORNER ROTUNDA & UBS SIGNAGE (planta_h082!)
    # -----------------------------------------------------------------------
    p_join_n = (p_nw[0] + 5.20 * u_n[0], p_nw[1] + 5.20 * u_n[1])
    p_join_w = (p_nw[0] + 5.20 * v_w[0], p_nw[1] + 5.20 * v_w[1])
    n_arc = 10
    arc_pts = []
    for k in range(n_arc + 1):
        t = k / n_arc
        # Subtle 1.05m concave curve matching planta_h082
        ctrl_x = 0.5 * (p_join_n[0] + p_join_w[0]) + 1.05 * (v_n[0] + u_w[0]) * 0.5
        ctrl_z = 0.5 * (p_join_n[1] + p_join_w[1]) + 1.05 * (v_n[1] + u_w[1]) * 0.5
        px = (1 - t) ** 2 * p_join_n[0] + 2 * (1 - t) * t * ctrl_x + t ** 2 * p_join_w[0]
        pz = (1 - t) ** 2 * p_join_n[1] + 2 * (1 - t) * t * ctrl_z + t ** 2 * p_join_w[1]
        arc_pts.append((px, pz))

    for k in range(n_arc):
        a, b = arc_pts[k], arc_pts[k + 1]
        mb.add_face(((b[0], 24.80, b[1]), (a[0], 24.80, a[1]), (a[0], 39.25, a[1]), (b[0], 39.25, b[1])),
                    "curtain_glass", [(k / n_arc, 0.0), ((k + 1) / n_arc, 0.0), ((k + 1) / n_arc, 1.0), (k / n_arc, 1.0)])
        mb.add_face(((b[0] - 0.04, 29.10, b[1]), (a[0] - 0.04, 29.10, a[1]), (a[0] - 0.04, 31.60, a[1]), (b[0] - 0.04, 31.60, b[1])),
                    "louver_curtain")
        mb.add_cylinder_between((a[0], 24.80, a[1]), (a[0], 39.25, a[1]), 0.055, 0.055, 6, "dark_charcoal")
    mb.add_cylinder_between((arc_pts[-1][0], 24.80, arc_pts[-1][1]), (arc_pts[-1][0], 39.25, arc_pts[-1][1]), 0.055, 0.055, 6, "dark_charcoal")
    for sy in (28.55, 31.85, 35.40):
        for k in range(n_arc):
            a, b = arc_pts[k], arc_pts[k + 1]
            mb.add_cylinder_between((a[0], sy, a[1]), (b[0], sy, b[1]), 0.09, 0.09, 6, "dark_charcoal")

    # Crisp UBS Signage Boards (FIXED UV left-to-right orientation so NEVER mirrored!):
    # 1) Ground-floor dark fascia UBS sign on NW corner (North face & West face)
    #    Looking at North face from North (-v_n): left is +u_n (5.2), right is +u_n (1.2)!
    mb.add_face((
        (p_nw[0] + 5.2 * u_n[0] - 0.44 * v_n[0], 27.80, p_nw[1] + 5.2 * u_n[1] - 0.44 * v_n[1]),
        (p_nw[0] + 1.2 * u_n[0] - 0.44 * v_n[0], 27.80, p_nw[1] + 1.2 * u_n[1] - 0.44 * v_n[1]),
        (p_nw[0] + 1.2 * u_n[0] - 0.44 * v_n[0], 28.56, p_nw[1] + 1.2 * u_n[1] - 0.44 * v_n[1]),
        (p_nw[0] + 5.2 * u_n[0] - 0.44 * v_n[0], 28.56, p_nw[1] + 5.2 * u_n[1] - 0.44 * v_n[1]),
    ), "ubs_sign_dark", [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)])
    #    Looking at West face from West (-u_w): left is v_w (1.0), right is v_w (5.0)!
    mb.add_face((
        (p_nw[0] - 0.44 * u_w[0] + 1.0 * v_w[0], 27.80, p_nw[1] - 0.44 * u_w[1] + 1.0 * v_w[1]),
        (p_nw[0] - 0.44 * u_w[0] + 5.0 * v_w[0], 27.80, p_nw[1] - 0.44 * u_w[1] + 5.0 * v_w[1]),
        (p_nw[0] - 0.44 * u_w[0] + 5.0 * v_w[0], 28.56, p_nw[1] - 0.44 * u_w[1] + 5.0 * v_w[1]),
        (p_nw[0] - 0.44 * u_w[0] + 1.0 * v_w[0], 28.56, p_nw[1] - 0.44 * u_w[1] + 1.0 * v_w[1]),
    ), "ubs_sign_dark", [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)])

    # 2) Upper parapet UBS 3-keys signs:
    #    - Chamfered 4th-story NW parapet face (looking ESE in +ch_v: left is 0.14*ch_u [NE], right is 0.86*ch_u [SW], outward normal -ch_v)
    mb.add_face((
        (p_jn[0] + (ch_len * 0.14) * ch_u[0] - 0.08 * ch_v[0], 39.85, p_jn[1] + (ch_len * 0.14) * ch_u[1] - 0.08 * ch_v[1]),
        (p_jn[0] + (ch_len * 0.86) * ch_u[0] - 0.08 * ch_v[0], 39.85, p_jn[1] + (ch_len * 0.86) * ch_u[1] - 0.08 * ch_v[1]),
        (p_jn[0] + (ch_len * 0.86) * ch_u[0] - 0.08 * ch_v[0], 41.45, p_jn[1] + (ch_len * 0.86) * ch_u[1] - 0.08 * ch_v[1]),
        (p_jn[0] + (ch_len * 0.14) * ch_u[0] - 0.08 * ch_v[0], 41.45, p_jn[1] + (ch_len * 0.14) * ch_u[1] - 0.08 * ch_v[1]),
    ), "ubs_sign_light", [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)])
    #    - North & West 5th-story attic parapet faces (visible in wider / aerial views)
    mb.add_face((
        (p_nw[0] + 7.2 * u_n[0] + 1.74 * v_n[0], 43.90, p_nw[1] + 7.2 * u_n[1] + 1.74 * v_n[1]),
        (p_nw[0] + 2.0 * u_n[0] + 1.74 * v_n[0], 43.90, p_nw[1] + 2.0 * u_n[1] + 1.74 * v_n[1]),
        (p_nw[0] + 2.0 * u_n[0] + 1.74 * v_n[0], 45.30, p_nw[1] + 2.0 * u_n[1] + 1.74 * v_n[1]),
        (p_nw[0] + 7.2 * u_n[0] + 1.74 * v_n[0], 45.30, p_nw[1] + 7.2 * u_n[1] + 1.74 * v_n[1]),
    ), "ubs_sign_light", [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)])
    mb.add_face((
        (p_nw[0] + 1.74 * u_w[0] + 2.0 * v_w[0], 43.90, p_nw[1] + 1.74 * u_w[1] + 2.0 * v_w[1]),
        (p_nw[0] + 1.74 * u_w[0] + 7.2 * v_w[0], 43.90, p_nw[1] + 1.74 * u_w[1] + 7.2 * v_w[1]),
        (p_nw[0] + 1.74 * u_w[0] + 7.2 * v_w[0], 45.30, p_nw[1] + 1.74 * u_w[1] + 7.2 * v_w[1]),
        (p_nw[0] + 1.74 * u_w[0] + 2.0 * v_w[0], 45.30, p_nw[1] + 1.74 * u_w[1] + 2.0 * v_w[1]),
    ), "ubs_sign_light", [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)])

    # -----------------------------------------------------------------------
    # 5. GROUND-LEVEL GRANITE RETAINING TERRACE & WHITE TUBULAR RAILING
    #    Visible clearly in planta_h082, planta_h130 & ubs_south_c5_02!
    # -----------------------------------------------------------------------
    y_t_bot = 21.00
    y_t_top = 25.35
    # North sidewalk retaining terrace (u_n=-1.5 .. 31.0, v_n=-2.4 .. -1.85)
    mb.add_oriented_box(p_nw, u_n, v_n, -1.60, 31.00, y_t_bot, y_t_top, -2.35, -1.80, "granite_terrace", uv_scale=0.45)
    mb.add_oriented_box(p_nw, u_n, v_n, -1.65, 31.05, y_t_top, y_t_top + 0.14, -2.42, -1.72, "granite_terrace", uv_scale=0.45)
    # Terrace apron behind wall
    mb.add_oriented_box(p_nw, u_n, v_n, -1.60, 31.00, y_t_bot, y_t_top - 0.15, -1.80, 0.20, "roof_gravel", uv_scale=0.35)
    # West sidewalk retaining terrace (v_w=-1.8 .. 24.0, u_w=-2.35 .. -1.80)
    mb.add_oriented_box(p_nw, u_w, v_w, -2.35, -1.80, y_t_bot, y_t_top, -1.80, 24.00, "granite_terrace", uv_scale=0.45)
    mb.add_oriented_box(p_nw, u_w, v_w, -2.42, -1.72, y_t_top, y_t_top + 0.14, -1.85, 24.05, "granite_terrace", uv_scale=0.45)
    mb.add_oriented_box(p_nw, u_w, v_w, -1.80, 0.20, y_t_bot, y_t_top - 0.15, -1.80, 24.00, "roof_gravel", uv_scale=0.35)

    # White tubular steel pedestrian guardrails on top of the terrace wall (planta_h082 & ubs_south_c5_02!)
    def add_white_rail(pa_xz: tuple[float, float], pb_xz: tuple[float, float], y_base: float):
        ax, az = pa_xz
        bx, bz = pb_xz
        rh = 0.88
        for ry, rad in [(y_base + rh, 0.028), (y_base + 0.12, 0.018)]:
            mb.add_cylinder_between((ax, ry, az), (bx, ry, bz), rad, rad, 6, "rail_white")
        ln = math.hypot(bx - ax, bz - az)
        n_p = max(2, int(round(ln / 0.28)))
        for i in range(n_p + 1):
            t = i / n_p
            px = ax + t * (bx - ax)
            pz = az + t * (bz - az)
            is_post = (i == 0 or i == n_p or i % 8 == 0)
            mb.add_cylinder_between(
                (px, y_base - 0.02, pz),
                (px, y_base + rh + 0.02, pz),
                0.028 if is_post else 0.013,
                0.028 if is_post else 0.013,
                6,
                "rail_white",
            )

    n_rail_a = (p_nw[0] - 1.50 * u_n[0] - 2.05 * v_n[0], p_nw[1] - 1.50 * u_n[1] - 2.05 * v_n[1])
    n_rail_b = (p_nw[0] + 30.80 * u_n[0] - 2.05 * v_n[0], p_nw[1] + 30.80 * u_n[1] - 2.05 * v_n[1])
    add_white_rail(n_rail_a, n_rail_b, y_t_top + 0.14)

    w_rail_a = (p_nw[0] - 2.05 * u_w[0] - 1.60 * v_w[0], p_nw[1] - 2.05 * u_w[1] - 1.60 * v_w[1])
    w_rail_b = (p_nw[0] - 2.05 * u_w[0] + 23.80 * v_w[0], p_nw[1] - 2.05 * u_w[1] + 23.80 * v_w[1])
    add_white_rail(w_rail_a, w_rail_b, y_t_top + 0.14)


def audit_glb(glb_path: Path) -> dict[str, int]:
    raw = glb_path.read_bytes()
    magic, ver, total_len = struct.unpack_from("<III", raw, 0)
    if magic != 0x46546C67 or ver != 2 or total_len != len(raw):
        raise RuntimeError(f"Invalid GLB v2 header in {glb_path}")
    jlen, jtype = struct.unpack_from("<II", raw, 12)
    if jtype != 0x4E4F534A:
        raise RuntimeError(f"Invalid JSON chunk in {glb_path}")
    gltf = json.loads(raw[20:20 + jlen].decode("utf-8"))
    for ext in gltf.get("extensionsRequired", []):
        raise RuntimeError(f"Forbidden glTF extension required: {ext}")
    for m in gltf.get("materials", []):
        if m.get("doubleSided", False):
            raise RuntimeError(f"Material {m.get('name')} has doubleSided=true")
    for im in gltf.get("images", []):
        if im.get("mimeType") != "image/jpeg":
            raise RuntimeError(f"Non-JPEG image in {glb_path.name}: {im.get('mimeType')}")
    return {"bytes": len(raw), "materials": len(gltf.get("materials", [])), "images": len(gltf.get("images", []))}


def verify_dsm_residual(glb_path: Path, anchor: tuple[float, float, float], cache_dir: Path, max_median_m: float = 0.8) -> dict[str, float]:
    idx_dir = cache_dir / "swisssurface3d" / "indexed_pts_v1"
    tiles = [idx_dir / "swisssurface3d_2022_2593-1120.npz", idx_dir / "swisssurface3d_2022_2593-1119.npz"]
    tiles = [t for t in tiles if t.exists()]
    if not tiles:
        raise RuntimeError(f"Missing LiDAR tiles in {idx_dir}")

    X0, X1 = -408.0, -353.5
    Z0, Z1 = -28.0, 48.0
    RES = 0.5
    NX = int(round((X1 - X0) / RES))
    NZ = int(round((Z1 - Z0) / RES))

    c6_list = []
    for t in tiles:
        z = np.load(t)
        arr = z["c6_xyz"]
        m = (arr[:, 0] >= X0) & (arr[:, 0] < X1) & (arr[:, 2] >= Z0) & (arr[:, 2] < Z1) & (arr[:, 1] >= 35.0)
        if np.any(m):
            c6_list.append(arr[m])
    c6 = np.concatenate(c6_list, axis=0)

    dsm_c6 = np.full((NZ, NX), np.nan, dtype=np.float32)
    ix = np.clip(((c6[:, 0] - X0) / RES).astype(np.int32), 0, NX - 1)
    iz = np.clip(((c6[:, 2] - Z0) / RES).astype(np.int32), 0, NZ - 1)
    cell = iz * NX + ix
    order = np.argsort(cell)
    cell_s = cell[order]
    y_s = c6[order, 1]
    uniq, idx, cnt = np.unique(cell_s, return_index=True, return_counts=True)
    for u, i0, c in zip(uniq, idx, cnt):
        if c >= 2:
            dsm_c6[u // NX, u % NX] = float(np.percentile(y_s[i0:i0 + c], 90))

    data = glb_path.read_bytes()
    jlen, _ = struct.unpack_from("<II", data, 12)
    gltf = json.loads(data[20:20 + jlen].decode("utf-8"))
    bin_data = data[20 + jlen + 8:]
    all_tris = []
    for mesh in gltf.get("meshes", []):
        for prim in mesh.get("primitives", []):
            pos_acc = gltf["accessors"][prim["attributes"]["POSITION"]]
            bv = gltf["bufferViews"][pos_acc["bufferView"]]
            off = bv.get("byteOffset", 0) + pos_acc.get("byteOffset", 0)
            verts = np.frombuffer(bin_data, dtype="<f4", count=pos_acc["count"] * 3, offset=off).reshape(-1, 3)
            if "indices" in prim:
                idx_acc = gltf["accessors"][prim["indices"]]
                ibv = gltf["bufferViews"][idx_acc["bufferView"]]
                ioff = ibv.get("byteOffset", 0) + idx_acc.get("byteOffset", 0)
                dt = {5121: "<u1", 5123: "<u2", 5125: "<u4"}[idx_acc["componentType"]]
                inds = np.frombuffer(bin_data, dtype=dt, count=idx_acc["count"], offset=ioff).reshape(-1, 3)
                all_tris.append(verts[inds])
            else:
                all_tris.append(verts.reshape(-1, 3, 3))
    tris_w = np.concatenate(all_tris, axis=0) + np.array(anchor, dtype=np.float32)

    top_y = np.full((NZ, NX), np.nan, dtype=np.float32)
    for tri in tris_w:
        xs, ys, zs = tri[:, 0], tri[:, 1], tri[:, 2]
        if ys.max() < 35.0:
            continue
        ix0 = max(0, int(math.floor((xs.min() - X0) / RES)))
        ix1 = min(NX - 1, int(math.ceil((xs.max() - X0) / RES)))
        iz0 = max(0, int(math.floor((zs.min() - Z0) / RES)))
        iz1 = min(NZ - 1, int(math.ceil((zs.max() - Z0) / RES)))
        if ix1 < ix0 or iz1 < iz0:
            continue
        x0t, z0t, y0t = xs[0], zs[0], ys[0]
        dx1, dz1, dy1 = xs[1] - x0t, zs[1] - z0t, ys[1] - y0t
        dx2, dz2, dy2 = xs[2] - x0t, zs[2] - z0t, ys[2] - y0t
        det = dx1 * dz2 - dz1 * dx2
        if abs(det) < 1e-6:
            continue
        inv_det = 1.0 / det
        gx = X0 + (np.arange(ix0, ix1 + 1) + 0.5) * RES
        gz = Z0 + (np.arange(iz0, iz1 + 1) + 0.5) * RES
        XX, ZZ = np.meshgrid(gx, gz)
        rx, rz = XX - x0t, ZZ - z0t
        u = (rx * dz2 - rz * dx2) * inv_det
        v = (dx1 * rz - dz1 * rx) * inv_det
        inside = (u >= -1e-4) & (v >= -1e-4) & (u + v <= 1.0 + 1e-4)
        if np.any(inside):
            yh = y0t + u[inside] * dy1 + v[inside] * dy2
            sub = top_y[iz0:iz1 + 1, ix0:ix1 + 1]
            cur = sub[inside]
            sub[inside] = np.where(np.isnan(cur), yh, np.maximum(cur, yh))

    valid = ~np.isnan(dsm_c6) & ~np.isnan(top_y)
    diff = np.abs(top_y[valid] - dsm_c6[valid])
    med = float(np.median(diff))
    p90 = float(np.percentile(diff, 90))
    mean = float(np.mean(diff))
    cov = float(np.sum(valid)) / max(1, int(np.sum(~np.isnan(dsm_c6))))
    print(f"[UBS Bank DSM Check] cells={int(np.sum(valid))}/{int(np.sum(~np.isnan(dsm_c6)))} ({cov*100:.1f}% cov) | "
          f"median |z_mesh - z_dsm| = {med:.3f} m | p90 = {p90:.3f} m | mean = {mean:.3f} m")
    if med > max_median_m:
        raise RuntimeError(f"DSM median residual {med:.3f}m exceeds {max_median_m:.2f}m target!")
    return {"cells": int(np.sum(valid)), "coverage": cov, "median_m": med, "p90_m": p90, "mean_m": mean}


def main():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    ap = argparse.ArgumentParser(description="Build Sion UBS Bank Hero Landmark (replaces bids [2044, 2028]).")
    ap.add_argument("--out-dir", type=Path, default=REPO_ROOT / "assets" / "kits" / "sion" / "landmarks" / "ubs_bank")
    ap.add_argument("--cache-dir", type=Path, default=Path(os.environ.get("TEMP", "/tmp")) / "sion-cache")
    ap.add_argument("--skip-dsm-check", action="store_true")
    args = ap.parse_args(argv)

    args.out_dir.mkdir(parents=True, exist_ok=True)
    bpy.ops.wm.read_factory_settings(use_empty=True)

    with tempfile.TemporaryDirectory(prefix="sion_ubs_bank_") as td:
        tex = _generate_ubs_textures(Path(td))
        mats = {
            "white_precast": _make_mat("ubs_white_precast", roughness=0.76, tex=tex["white_precast"]),
            "rose_precast": _make_mat("ubs_rose_precast", roughness=0.78, tex=tex["rose_precast"]),
            "louver_curtain": _make_mat("ubs_louver_curtain", metallic=0.45, roughness=0.46, tex=tex["louver_curtain"]),
            "curtain_glass": _make_mat("ubs_curtain_glass", metallic=0.22, roughness=0.10, tex=tex["curtain_glass"]),
            "storefront_glass": _make_mat("ubs_storefront_glass", metallic=0.28, roughness=0.09, tex=tex["storefront_glass"]),
            "dark_charcoal": _make_mat("ubs_dark_charcoal", col=(0.042, 0.046, 0.052, 1.0), metallic=0.35, roughness=0.52),
            "burgundy_stair": _make_mat("ubs_burgundy_stair", col=(0.24, 0.09, 0.11, 1.0), roughness=0.74),
            "granite_terrace": _make_mat("ubs_granite_terrace", roughness=0.84, tex=tex["granite_terrace"]),
            "rail_white": _make_mat("ubs_rail_white", col=(0.74, 0.74, 0.73, 1.0), metallic=0.25, roughness=0.42),
            "ubs_sign_light": _make_mat("ubs_sign_light", roughness=0.48, tex=tex["ubs_sign_light"]),
            "ubs_sign_dark": _make_mat("ubs_sign_dark", roughness=0.44, tex=tex["ubs_sign_dark"]),
            "roof_gravel": _make_mat("ubs_roof_gravel", roughness=0.90, tex=tex["roof_gravel"]),
        }

        mb = WorldMeshBuilder(UBS_ANCHOR, mats)
        _build_ubs_bank_geometry(mb)
        obj, tris = mb.finalize("SionUbsBank")

        bpy.ops.object.select_all(action="DESELECT")
        obj.select_set(True)
        bpy.context.view_layer.objects.active = obj
        glb_path = args.out_dir / "ubs_bank.glb"
        bpy.ops.export_scene.gltf(
            filepath=str(glb_path),
            export_format="GLB",
            use_selection=True,
            export_yup=True,
            export_apply=True,
            export_normals=True,
            export_texcoords=True,
            export_materials="EXPORT",
            export_image_format="JPEG",
            export_jpeg_quality=82,
            export_draco_mesh_compression_enable=False,
        )
        stat = audit_glb(glb_path)
        print(f"[UBS Bank] Exported {glb_path.name}: {stat['bytes']:,} bytes, {tris:,} tris")

        dsm_stats = {}
        if not args.skip_dsm_check:
            dsm_stats = verify_dsm_residual(glb_path, UBS_ANCHOR, args.cache_dir, max_median_m=0.8)

        placements = {
            "landmark": "sion_ubs_bank",
            "kit": "landmarks/ubs_bank",
            "coordinate_space": "sion_gltf_yup_meters",
            "reference": "swisstopo swissSURFACE3D 0.5m LiDAR DSM (bids [2044, 2028]) + Mapillary planta_h082, planta_h130, ubs_south_c5_02, ubs_se_c5_03",
            "replaces_cga_bids": REPLACES_CGA_BIDS,
            "replaces_notes": "Suppress RCGA bid=2044 (ochre box + twin rooftop penthouses) and bid=2028 (NW corner penthouse) to replace with the white curved-glass UBS bank.",
            "dsm_05m_audit": dsm_stats,
            "total_bytes": stat["bytes"],
            "total_tris": tris,
            "placements": [
                {
                    "kit": "landmarks/ubs_bank",
                    "asset": "ubs_bank",
                    "glb": "ubs_bank.glb",
                    "x": UBS_ANCHOR[0],
                    "y": UBS_ANCHOR[1],
                    "z": UBS_ANCHOR[2],
                    "yOffset": 0.0,
                    "yaw_deg": 0.0,
                    "yawDeg": 0.0,
                    "scale": 1.0,
                    "alignToSlope": False,
                    "cullDistM": 1200.0,
                    "shadow": True,
                    "note": "White precast curved-glass UBS bank with concave NW glass rotunda, horizontal louver bays, stepped 5th-story attic + UBS 3-keys signage, southern rose bay & granite retaining terrace (replaces bids [2044, 2028])",
                }
            ],
        }
        (args.out_dir / "placements.json").write_text(json.dumps(placements, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
