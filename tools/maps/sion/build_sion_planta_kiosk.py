#!/usr/bin/env python3
"""Deterministic Blender 5.3.1 generator for:
  1. Place de la Planta Glass-Pyramid Pavilion Kiosk (`planta_kiosk.glb`, replaces bid=2155):
       - Iconic 2x2 bay translucent glass-pyramid canopy with silver-grey aluminum hip rafters,
         deep grey-taupe perimeter fascia cornice, tubular space-frame V-trusses & central
         nodes, frosted globe uplight lamps, slender cylindrical columns, galvanized tubular
         guardrail, and Swiss civic poster vitrine + directional plaque.
       - Attached 1-story pale cream/ivory Valais civic kiosk annex (bid=2155 west low wing)
         with grey granite corner quoins, flat dark-grey cornice roof, and 6 round-arched
         windows flanked by open dark slate-blue louvered shutters.
       - Attached 3.5-story warm salmon-pink east wing (bid=2155 east wing, enclosing RCGA)
         with sage-green shutters, pitched Valais slate roof & paired dormers.
  2. Palais du Gouvernement Terrace, Railing & 13-Star Valais Flag Polish:
       - Updates `palais_pediment_crest.glb` with a crisp 256x256 13-star 5-pointed heraldic
         Valais roof pennant texture (4 crimson on white, 4 white on crimson, 5 center split).
       - Builds `palais_terrace_railing.glb`: ground-level ashlar limestone retaining terrace
         wall with beveled coping, central stone steps & cheek-wall piers, planted terrace bed,
         and dark wrought-iron balustrade railing matching refs/place_de_la_planta.jpg.

Usage:
  "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
      --background --factory-startup \\
      --python tools/maps/sion/build_sion_planta_kiosk.py -- \\
      --out-dir assets/kits/sion/landmarks/planta_kiosk \\
      --palais-dir assets/kits/sion/landmarks/palais_du_gouvernement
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
KIOSK_ANCHOR = (-320.00, 29.80, -114.00)
REPLACES_CGA_BIDS = [2155]


def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def _save_jpg(arr: np.ndarray, path: Path, quality: int = 86) -> Path:
    """Save HxWx3 float32 [0..1] array as JPEG with Raw view transform so colors stay exact."""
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


def _star_mask(px: np.ndarray, py: np.ndarray, cx: float, cy: float, r_out: float, r_in: float) -> np.ndarray:
    """Crisp 5-pointed heraldic Valais star mask in normalized coordinates."""
    dx = px - cx
    dy = py - cy
    ang = np.arctan2(dy, dx) - math.pi * 0.5
    sector = 2.0 * math.pi / 5.0
    a = np.abs(((ang + math.pi) % sector) - sector * 0.5)
    t = a / (sector * 0.5)
    r_lim = r_out * (1.0 - t) + r_in * t
    return (dx * dx + dy * dy) <= (r_lim * r_lim)


def _make_valais_13star_flag_tex(tex_dir: Path, name: str = "valais_flag_13star") -> dict[str, Path]:
    """256x256 authentic Valais 13-star flag texture (4 red left, 4 white right, 5 split center)."""
    W, H = 256, 256
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    u = xx / (W - 1)
    v = 1.0 - yy / (H - 1)

    weave = 0.96 + 0.04 * np.sin(u * 96.0) * np.sin(v * 96.0)
    fold_ao = 0.90 + 0.10 * np.cos(u * 10.0 + v * 2.2)

    white = np.array([0.89, 0.87, 0.83], dtype=np.float32)
    red = np.array([0.69, 0.12, 0.12], dtype=np.float32)

    left = u < 0.5
    arr = np.where(left[..., None], white, red)

    stars_r = np.zeros((H, W), dtype=bool)
    stars_w = np.zeros((H, W), dtype=bool)
    for cy in (0.18, 0.39, 0.61, 0.82):
        stars_r |= _star_mask(u, v, 0.24, cy, 0.068, 0.028)
        stars_w |= _star_mask(u, v, 0.76, cy, 0.068, 0.028)
    for cy in (0.12, 0.31, 0.50, 0.69, 0.88):
        cs = _star_mask(u, v, 0.50, cy, 0.064, 0.027)
        stars_r |= cs & left
        stars_w |= cs & (~left)

    arr = np.where(stars_r[..., None], red, arr)
    arr = np.where(stars_w[..., None], white, arr)
    arr = np.clip(arr * weave[..., None] * fold_ao[..., None], 0.0, 1.0)

    pb = tex_dir / f"{name}.jpg"
    _save_jpg(arr, pb, quality=88)
    return {"base": pb}


def _generate_kiosk_textures(tex_dir: Path) -> dict[str, dict[str, Path]]:
    res = 256
    out: dict[str, dict[str, Path]] = {}

    # 1. Cream/ivory Valais civic kiosk stucco (warm limestone cream with base weathering)
    n_c = _tileable_fbm(res, [(5, 0.38), (15, 0.35), (42, 0.27)], 501)
    alb_c = np.stack([
        0.79 + 0.06 * (n_c - 0.5),
        0.75 + 0.06 * (n_c - 0.5),
        0.64 + 0.05 * (n_c - 0.5),
    ], axis=-1)
    pb_c = _save_jpg(alb_c, tex_dir / "kiosk_cream_base.jpg", quality=82)
    pn_c = _save_jpg(_height_to_normal(n_c, 2.2), tex_dir / "kiosk_cream_nrm.jpg", quality=74)
    out["cream_stucco"] = {"base": pb_c, "normal": pn_c}

    # 2. Warm salmon-terracotta stucco for attached 3.5-story rear block (matches ref_kiosk_crop!)
    n_s = _tileable_fbm(res, [(5, 0.38), (16, 0.35), (45, 0.27)], 502)
    alb_s = np.stack([
        0.67 + 0.07 * (n_s - 0.5),
        0.47 + 0.06 * (n_s - 0.5),
        0.41 + 0.05 * (n_s - 0.5),
    ], axis=-1)
    pb_s = _save_jpg(alb_s, tex_dir / "kiosk_salmon_base.jpg", quality=82)
    pn_s = _save_jpg(_height_to_normal(n_s, 2.2), tex_dir / "kiosk_salmon_nrm.jpg", quality=74)
    out["salmon_stucco"] = {"base": pb_s, "normal": pn_s}

    # 3. Pale weathered warm-beige Valais limestone ashlar / quoin / terrace stone
    n_g = _tileable_fbm(res, [(8, 0.35), (24, 0.35), (64, 0.30)], 503)
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)
    row_i = np.floor((yy / res) * 8.0).astype(np.int32)
    u_shift = (row_i % 2) * 0.5
    gy = ((yy / res) * 8.0) % 1.0
    gx = (((xx / res) * 4.0) + u_shift) % 1.0
    mortar = (gy < 0.060) | (gy > 0.940) | (gx < 0.038) | (gx > 0.962)
    block_var = 0.90 + 0.16 * (((row_i * 37 + np.floor((xx / res) * 4.0 + u_shift) * 17) % 11) / 10.0)
    ashlar_h = np.where(mortar, 0.15, 0.72 + 0.28 * n_g)
    tone = np.where(mortar, 0.28, (0.48 + 0.09 * (n_g - 0.5)) * block_var)
    alb_g = np.stack([tone * 1.06, tone * 0.99, tone * 0.88], axis=-1)
    pb_g = _save_jpg(alb_g, tex_dir / "kiosk_ashlar_base.jpg", quality=82)
    pn_g = _save_jpg(_height_to_normal(ashlar_h, 4.2), tex_dir / "kiosk_ashlar_nrm.jpg", quality=76)
    out["ashlar_stone"] = {"base": pb_g, "normal": pn_g}

    # 4. Slate-blue painted louvered shutters (matches ref_kiosk_crop.png blue shutters!)
    n_sh = _tileable_fbm(res, [(8, 0.4), (32, 0.6)], 504)
    louver = 0.75 + 0.25 * np.sin((yy / res) * 28.0 * math.pi * 2.0)
    alb_sh = np.stack([
        (0.18 + 0.03 * (n_sh - 0.5)) * louver,
        (0.27 + 0.04 * (n_sh - 0.5)) * louver,
        (0.38 + 0.05 * (n_sh - 0.5)) * louver,
    ], axis=-1)
    pb_sh = _save_jpg(alb_sh, tex_dir / "kiosk_blue_shutter_base.jpg", quality=80)
    pn_sh = _save_jpg(_height_to_normal(louver, 3.5), tex_dir / "kiosk_blue_shutter_nrm.jpg", quality=74)
    out["blue_shutter"] = {"base": pb_sh, "normal": pn_sh}

    # 5. Sage-green painted louvered shutters (for rear salmon building matching ref_kiosk_crop!)
    alb_sg = np.stack([
        (0.28 + 0.04 * (n_sh - 0.5)) * louver,
        (0.38 + 0.05 * (n_sh - 0.5)) * louver,
        (0.26 + 0.03 * (n_sh - 0.5)) * louver,
    ], axis=-1)
    pb_sg = _save_jpg(alb_sg, tex_dir / "kiosk_green_shutter_base.jpg", quality=80)
    out["green_shutter"] = {"base": pb_sg, "normal": pn_sh}

    # 6. Valais dark slate roof tiles
    n_sl = _tileable_fbm(res, [(10, 0.4), (32, 0.35), (72, 0.25)], 505)
    slate_h = ((yy / res) * 14.0) % 1.0
    alb_sl = np.stack([
        0.21 + 0.05 * (n_sl - 0.5) - 0.03 * (slate_h > 0.90),
        0.23 + 0.05 * (n_sl - 0.5) - 0.03 * (slate_h > 0.90),
        0.26 + 0.06 * (n_sl - 0.5) - 0.03 * (slate_h > 0.90),
    ], axis=-1)
    pb_sl = _save_jpg(alb_sl, tex_dir / "kiosk_slate_base.jpg", quality=80)
    pn_sl = _save_jpg(_height_to_normal(slate_h * 0.4 + n_sl * 0.6, 2.8), tex_dir / "kiosk_slate_nrm.jpg", quality=72)
    out["slate_roof"] = {"base": pb_sl, "normal": pn_sl}

    # 7. Civic cultural poster vitrine graphic (warm exhibition photo + crisp cream border + red footer)
    pw, ph = 256, 384
    py, px = np.mgrid[0:ph, 0:pw].astype(np.float32)
    pu, pv = px / (pw - 1), py / (ph - 1)
    poster = np.ones((ph, pw, 3), dtype=np.float32) * np.array([0.84, 0.82, 0.78], dtype=np.float32)
    in_art = (pu > 0.09) & (pu < 0.91) & (pv > 0.08) & (pv < 0.62)
    art_r = 0.46 + 0.24 * np.sin(pu * 14.0 + pv * 6.0)
    art_g = 0.24 + 0.14 * np.cos(pu * 10.0 - pv * 8.0)
    art_b = 0.18 + 0.12 * np.sin(pv * 12.0)
    poster[in_art] = np.stack([art_r, art_g, art_b], axis=-1)[in_art]
    # Red exhibition accent strip & typography bars
    in_band = (pu > 0.09) & (pu < 0.91) & (pv > 0.62) & (pv < 0.66)
    poster[in_band] = np.array([0.66, 0.15, 0.14], dtype=np.float32)
    for row_y in (0.71, 0.76, 0.81):
        bar = (pu > 0.14) & (pu < (0.82 if row_y < 0.8 else 0.58)) & (np.abs(pv - row_y) < 0.012)
        poster[bar] = np.array([0.24, 0.24, 0.26], dtype=np.float32)
    pb_p = _save_jpg(poster, tex_dir / "kiosk_poster_base.jpg", quality=84)
    out["poster_vitrine"] = {"base": pb_p}

    # 8. Terrace soil / mulch bed
    n_so = _tileable_fbm(128, [(8, 0.45), (24, 0.35), (48, 0.20)], 506)
    alb_so = np.stack([0.20 + 0.07 * (n_so - 0.5), 0.17 + 0.06 * (n_so - 0.5), 0.13 + 0.05 * (n_so - 0.5)], axis=-1)
    pb_so = _save_jpg(alb_so, tex_dir / "terrace_soil_base.jpg", quality=76)
    out["terrace_soil"] = {"base": pb_so}

    return out


def _make_mat(
    name: str,
    col=(0.5, 0.5, 0.5, 1.0),
    metallic: float = 0.0,
    roughness: float = 0.80,
    alpha: float = 1.0,
    tex: dict[str, Path] | None = None,
    emission: tuple[float, float, float] | None = None,
    emission_strength: float = 0.0,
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
    if emission is not None and emission_strength > 0.0:
        if "Emission Color" in bsdf.inputs:
            bsdf.inputs["Emission Color"].default_value = (*emission, 1.0)
            bsdf.inputs["Emission Strength"].default_value = emission_strength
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
            nmap.inputs["Strength"].default_value = 0.85
            nt.links.new(tn.outputs["Color"], nmap.inputs["Color"])
            nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])
    mat.use_backface_culling = True
    return mat


class WorldMeshBuilder:
    """Author watertight geometry in Sion world glTF Y-up meters, shifted by anchor."""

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
            for loop, uv in zip(f.loops, uvs):
                loop[self.uv_layer].uv = uv
        else:
            # Project onto dominant tangent plane for clean world-scale UVs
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
        uv_scale: float = 0.25,
    ):
        """Solid closed prism aligned to local horizontal axes u_dir, v_dir (right-handed: u x up = v or vice-versa)."""
        ox, oz = origin_xz
        ux, uz = u_dir
        vx, vz = v_dir
        # Ensure (u_dir, up, v_dir) has positive determinant (u x (0,1,0) = (-uz, 0, ux))
        det = ux * vz - uz * vx
        if det < 0:
            v0, v1 = v1, v0
            # wait: swapping v0, v1 flips orientation cleanly; let's construct corners directly

        def pt(u: float, y: float, v: float) -> tuple[float, float, float]:
            return (ox + u * ux + v * vx, y, oz + u * uz + v * vz)

        p = [
            pt(u0, y0, v0), pt(u1, y0, v0), pt(u1, y0, v1), pt(u0, y0, v1),
            pt(u0, y1, v0), pt(u1, y1, v0), pt(u1, y1, v1), pt(u0, y1, v1),
        ]
        # Outward CCW faces when det > 0 (e.g. u=(1,0), v=(0,1) -> det=+1)
        # In glTF Y-up: +Y is up, +X is u, +Z is v -> bottom normal -Y: (0,1,2,3) has (1-0)x(2-0) = (+X)x(+Z) = -Y!
        # Top normal +Y: (7,6,5,4)
        # Front (-v): (0,4,5,1) -> (+Y)x(+X) = -Z
        # Back (+v): (2,6,7,3) -> (+Y)x(-X) = +Z
        # Left (-u): (3,7,4,0) -> (+Y)x(-Z) = -X
        # Right (+u): (1,5,6,2) -> (+Y)x(+Z) = +X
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
        cap: bool = True,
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
        if cap:
            self.add_face(tuple(reversed(ring0)), mat)
            self.add_face(tuple(ring1), mat)

    def add_uv_sphere(self, center: tuple[float, float, float], radius: float, segs: int, rings: int, mat: str):
        cx, cy, cz = center
        bm_tmp = bmesh.new()
        bmesh.ops.create_uvsphere(bm_tmp, u_segments=segs, v_segments=rings, radius=radius)
        c_b = self._to_b((cx, cy, cz))
        vmap = {}
        mi = self.mat_idx[mat]
        for v in bm_tmp.verts:
            vmap[v.index] = self.bm.verts.new(v.co + c_b)
        for f in bm_tmp.faces:
            try:
                nf = self.bm.faces.new([vmap[v.index] for v in f.verts])
                nf.material_index = mi
                nf.smooth = True
                for lp in nf.loops:
                    lp[self.uv_layer].uv = (0.5, 0.5)
            except ValueError:
                pass
        bm_tmp.free()

    def finalize(self, name: str, recalc_normals: bool = True):
        bmesh.ops.remove_doubles(self.bm, verts=self.bm.verts, dist=0.0008)
        if recalc_normals:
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


def _build_planta_kiosk_geometry(mb: WorldMeshBuilder):
    """Build the complete Place de la Planta glass-pyramid pavilion kiosk + 1-story cream annex + 3.5-story rear wing."""
    # Ground height at (-331, -113) is ~29.6-29.8 m; at (-320, -114) ~30.1-30.5 m.
    # All foundations extend down to y=27.5m (>= 2.0m buried skirt!).

    # -----------------------------------------------------------------------
    # A. 1-story cream/ivory Valais civic kiosk annex (bid=2155 west wing)
    #    Aligned to Palais / Rue de Conthey axis:
    #      along facade (NW->SW): v_dir = (0.3229, 0.9464)
    #      inward (WSW->ENE):     u_dir = (0.9464, -0.3229)
    #    det(u, v) = 0.9464^2 + 0.3229^2 = +1.0 (right-handed!)
    # -----------------------------------------------------------------------
    u_dir = (0.9464, -0.3229)
    v_dir = (0.3229, 0.9464)
    k_origin = (-332.60, -117.00)  # NW corner of 1-story cream kiosk
    k_depth = 14.50   # inward into Rue de Conthey / east wing (reaches x=-318.9..-315.1)
    k_len = 12.10     # length along Place de la Planta facade (ends at (-328.7, -105.5))

    # 1. Buried granite plinth & low stepped ground curb (ground is ~29.62-29.80 m!)
    mb.add_oriented_box(k_origin, u_dir, v_dir, -0.10, k_depth + 0.10, 27.40, 29.84, -0.10, k_len + 0.10, "ashlar_stone", uv_scale=0.30)
    mb.add_oriented_box(k_origin, u_dir, v_dir, -0.05, k_depth + 0.05, 29.84, 29.96, -0.05, k_len + 0.05, "stone_trim", uv_scale=0.35)

    # 2. Main 1-story pale cream stucco body (y=29.96 .. 33.55 m)
    mb.add_oriented_box(k_origin, u_dir, v_dir, 0.0, k_depth, 29.96, 33.55, 0.0, k_len, "cream_stucco", uv_scale=0.22)

    # 3. Grey rusticated granite corner quoin pilasters at NW, SW, NE corners
    for qu0, qu1, qv0, qv1 in [
        (-0.06, 0.72, -0.06, 0.68),
        (-0.06, 0.72, k_len - 0.68, k_len + 0.06),
        (k_depth - 0.72, k_depth + 0.06, -0.06, 0.68),
    ]:
        mb.add_oriented_box(k_origin, u_dir, v_dir, qu0, qu1, 29.84, 33.58, qv0, qv1, "ashlar_stone", uv_scale=0.45)

    # 4. Flat roof parapet cornice & dark-grey zinc fascia (y=33.50 .. 33.86 m) + membrane deck (33.76 m)
    mb.add_oriented_box(k_origin, u_dir, v_dir, -0.16, k_depth + 0.12, 33.50, 33.78, -0.16, k_len + 0.16, "stone_trim", uv_scale=0.35)
    mb.add_oriented_box(k_origin, u_dir, v_dir, -0.18, k_depth + 0.14, 33.74, 33.88, -0.18, k_len + 0.18, "fascia_metal", uv_scale=0.35)
    mb.add_oriented_box(k_origin, u_dir, v_dir, 0.05, k_depth - 0.05, 33.65, 33.78, 0.05, k_len - 0.05, "slate_roof", uv_scale=0.25)

    # 5. Three arched windows + open dark slate-blue shutters along Place de la Planta front (u=0)
    #    Lowered sills to y=30.28 m matching ref_kiosk_crop.png!
    for w_v in (2.35, 5.85, 9.35):
        # Stone sill & outer window reveal casing
        mb.add_oriented_box(k_origin, u_dir, v_dir, -0.14, 0.05, 30.26, 30.39, w_v - 0.72, w_v + 0.72, "stone_trim")
        # Stone jambs & arched lintel surround
        mb.add_oriented_box(k_origin, u_dir, v_dir, -0.09, 0.05, 30.39, 32.55, w_v - 0.66, w_v + 0.66, "stone_trim")
        # Stepped arch crown hood (approximating rounded arch profile cleanly)
        mb.add_oriented_box(k_origin, u_dir, v_dir, -0.09, 0.05, 32.55, 32.82, w_v - 0.54, w_v + 0.54, "stone_trim")
        mb.add_oriented_box(k_origin, u_dir, v_dir, -0.09, 0.05, 32.82, 33.00, w_v - 0.34, w_v + 0.34, "stone_trim")
        # Dark recessed interior glass + white multi-pane frame & vertical mullion
        mb.add_oriented_box(k_origin, u_dir, v_dir, -0.10, 0.02, 30.40, 32.55, w_v - 0.50, w_v + 0.50, "glass_dark")
        mb.add_oriented_box(k_origin, u_dir, v_dir, -0.11, 0.02, 32.55, 32.85, w_v - 0.36, w_v + 0.36, "glass_dark")
        mb.add_oriented_box(k_origin, u_dir, v_dir, -0.125, -0.09, 30.39, 32.86, w_v - 0.035, w_v + 0.035, "mullion_white")
        mb.add_oriented_box(k_origin, u_dir, v_dir, -0.125, -0.09, 31.65, 31.72, w_v - 0.50, w_v + 0.50, "mullion_white")
        mb.add_oriented_box(k_origin, u_dir, v_dir, -0.125, -0.09, 32.38, 32.45, w_v - 0.50, w_v + 0.50, "mullion_white")
        # Two open slate-blue louvered shutter leaves flanking each window
        mb.add_oriented_box(k_origin, u_dir, v_dir, -0.12, -0.02, 30.32, 32.72, w_v - 1.18, w_v - 0.70, "blue_shutter", uv_scale=0.55)
        mb.add_oriented_box(k_origin, u_dir, v_dir, -0.12, -0.02, 30.32, 32.72, w_v + 0.70, w_v + 1.18, "blue_shutter", uv_scale=0.55)

    # Matching arched windows along north Rue de Conthey flank (v=0)
    for w_u in (2.80, 6.40, 10.00):
        mb.add_oriented_box(k_origin, u_dir, v_dir, w_u - 0.68, w_u + 0.68, 30.26, 30.39, -0.14, 0.05, "stone_trim")
        mb.add_oriented_box(k_origin, u_dir, v_dir, w_u - 0.62, w_u + 0.62, 30.39, 32.72, -0.09, 0.05, "stone_trim")
        mb.add_oriented_box(k_origin, u_dir, v_dir, w_u - 0.46, w_u + 0.46, 30.40, 32.60, -0.11, 0.02, "glass_dark")
        mb.add_oriented_box(k_origin, u_dir, v_dir, w_u - 0.035, w_u + 0.035, 30.39, 32.62, -0.125, -0.09, "mullion_white")
        mb.add_oriented_box(k_origin, u_dir, v_dir, w_u - 1.12, w_u - 0.66, 30.32, 32.68, -0.12, -0.02, "blue_shutter", uv_scale=0.55)
        mb.add_oriented_box(k_origin, u_dir, v_dir, w_u + 0.66, w_u + 1.12, 30.32, 32.68, -0.12, -0.02, "blue_shutter", uv_scale=0.55)

    # -----------------------------------------------------------------------
    # B. Attached 3.5-story salmon-pink rear wing (bid=2155 east wing, x=[-316.61,-308.00], z=[-119.58,-106.30])
    #    Axis-aligned envelope encloses bid=2155 RCGA geometry cleanly (ZERO bleed) & matches ref_kiosk_crop!
    # -----------------------------------------------------------------------
    ew_origin = (-316.75, -119.70)
    ew_u_dir = (1.0, 0.0)
    ew_v_dir = (0.0, 1.0)
    ew_u = 8.85   # x = -316.75 .. -307.90
    ew_v = 13.50  # z = -119.70 .. -106.20
    # Stone plinth + buried skirt
    mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, -0.08, ew_u + 0.08, 27.40, 30.40, -0.08, ew_v + 0.08, "ashlar_stone", uv_scale=0.35)
    # 3.5-story salmon-pink facade walls (y=30.40 .. 40.30 m)
    mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, 0.0, ew_u, 30.40, 40.30, 0.0, ew_v, "salmon_stucco", uv_scale=0.20)
    # Cream/limestone corner pilasters & horizontal belt-course + projecting cornice (matches ref_kiosk_crop!)
    for qu0, qu1, qv0, qv1 in [
        (-0.06, 0.45, -0.06, 0.45),
        (-0.06, 0.45, ew_v - 0.45, ew_v + 0.06),
        (ew_u - 0.45, ew_u + 0.06, -0.06, 0.45),
        (ew_u - 0.45, ew_u + 0.06, ew_v - 0.45, ew_v + 0.06),
    ]:
        mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, qu0, qu1, 30.40, 40.35, qv0, qv1, "cream_stucco", uv_scale=0.25)
    mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, -0.10, ew_u + 0.10, 37.90, 38.12, -0.10, ew_v + 0.10, "stone_trim")
    mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, -0.22, ew_u + 0.22, 40.12, 40.42, -0.22, ew_v + 0.22, "stone_trim")

    # Upper-floor windows & green louvered shutters on west & north faces of the 3.5-story wing
    for w_v in (2.80, 6.75, 10.70):
        for wy0, wy1 in [(34.60, 36.60), (38.30, 39.65)]:
            mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, -0.08, 0.04, wy0 - 0.10, wy1 + 0.10, w_v - 0.56, w_v + 0.56, "stone_trim")
            mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, -0.10, 0.02, wy0, wy1, w_v - 0.44, w_v + 0.44, "glass_dark")
            mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, -0.11, -0.07, wy0, wy1, w_v - 0.03, w_v + 0.03, "mullion_white")
            if wy0 < 37.0:
                mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, -0.11, -0.02, wy0, wy1, w_v - 0.96, w_v - 0.54, "green_shutter", uv_scale=0.55)
                mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, -0.11, -0.02, wy0, wy1, w_v + 0.54, w_v + 0.96, "green_shutter", uv_scale=0.55)
    for w_u in (2.40, 6.45):
        for wy0, wy1 in [(34.60, 36.60), (38.30, 39.65)]:
            mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, w_u - 0.56, w_u + 0.56, wy0 - 0.10, wy1 + 0.10, -0.08, 0.04, "stone_trim")
            mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, w_u - 0.44, w_u + 0.44, wy0, wy1, -0.10, 0.02, "glass_dark")
            mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, w_u - 0.03, w_u + 0.03, wy0, wy1, -0.11, -0.07, "mullion_white")
            if wy0 < 37.0:
                mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, w_u - 0.96, w_u - 0.54, wy0, wy1, -0.11, -0.02, "green_shutter", uv_scale=0.55)
                mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, w_u + 0.54, w_u + 0.96, wy0, wy1, -0.11, -0.02, "green_shutter", uv_scale=0.55)

    # Hip-gable slate roof on east wing (y=40.35 .. 43.92 m, encloses bid=2155 roof & matches LiDAR 41.8..44.0m!)
    ox, oz = ew_origin
    def ew_pt(u: float, y: float, v: float) -> tuple[float, float, float]:
        return (ox + u, y, oz + v)
    eave_y, ridge_y = 40.35, 43.92
    b0 = ew_pt(-0.22, eave_y, -0.22)
    b1 = ew_pt(ew_u + 0.22, eave_y, -0.22)
    b2 = ew_pt(ew_u + 0.22, eave_y, ew_v + 0.22)
    b3 = ew_pt(-0.22, eave_y, ew_v + 0.22)
    r0 = ew_pt(ew_u * 0.5, ridge_y, 2.20)
    r1 = ew_pt(ew_u * 0.5, ridge_y, ew_v - 2.20)
    mb.add_face((b0, b1, b2, b3), "slate_roof")
    mb.add_face((b0, r0, r1, b3), "slate_roof")
    mb.add_face((b1, b2, r1, r0), "slate_roof")
    mb.add_face((b0, b1, r0), "slate_roof")
    mb.add_face((b2, b3, r1), "slate_roof")
    # Paired gabled roof dormers on west slope
    for dv in (3.60, 9.80):
        mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, 0.70, 2.70, 40.55, 42.15, dv - 0.65, dv + 0.65, "cream_stucco")
        mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, 0.62, 2.78, 42.10, 42.38, dv - 0.76, dv + 0.76, "slate_roof")
        mb.add_oriented_box(ew_origin, ew_u_dir, ew_v_dir, 0.64, 0.74, 40.80, 41.85, dv - 0.36, dv + 0.36, "glass_dark")

    # -----------------------------------------------------------------------
    # C. Iconic 2x2 Glass-Pyramid Canopy (cx=-330.65, cz=-113.05, ang=-42 deg)
    #    Projecting in front of the 1-story cream kiosk onto Place de la Planta!
    # -----------------------------------------------------------------------
    cx, cz = -330.65, -113.05
    ang = math.radians(-42.0)
    e1 = (math.cos(ang), math.sin(ang))
    e2 = (-math.sin(ang), math.cos(ang))
    S = 3.18  # 2x2 bays of 3.18m x 3.18m -> total 6.36m x 6.36m canopy!
    y_col_bot = 27.40   # deeply buried in plaza pavement (~29.5-29.8m)
    y_fascia_bot = 33.10
    y_fascia_top = 33.60
    y_apex = 35.02

    def cp(u: float, y: float, v: float) -> tuple[float, float, float]:
        return (cx + u * e1[0] + v * e2[0], y, cz + u * e1[1] + v * e2[1])

    # 1. Slender cylindrical dark grey-brown steel columns (matching ref_kiosk_crop.png!)
    #    Outer perimeter columns at corners/mid-edges (inset 0.32m inside fascia edge)
    col_off = 0.88 * S
    col_coords = [
        (-col_off, -col_off),
        (-col_off, 0.0),
        (-col_off, col_off),
        (0.0, col_off),
        (col_off, col_off),
        (col_off, 0.0),
        (col_off, -col_off),
        (0.0, -col_off),
    ]
    for cu, cv in col_coords:
        p_bot = cp(cu, y_col_bot, cv)
        p_top = cp(cu, y_fascia_bot + 0.05, cv)
        mb.add_cylinder_between(p_bot, p_top, 0.145, 0.145, 12, "column_metal")
        # Subtle steel collar ring at column capital
        mb.add_cylinder_between(cp(cu, y_fascia_bot - 0.14, cv), cp(cu, y_fascia_bot + 0.04, cv), 0.165, 0.165, 12, "truss_steel")

    # 2. Deep grey-taupe perimeter fascia beam (hollow square box framing the 2x2 canopy)
    beam_w = 0.28
    # 4 perimeter beams
    mb.add_oriented_box((cx, cz), e1, e2, -S - 0.08, S + 0.08, y_fascia_bot, y_fascia_top, -S - 0.08, -S + beam_w, "fascia_metal")
    mb.add_oriented_box((cx, cz), e1, e2, -S - 0.08, S + 0.08, y_fascia_bot, y_fascia_top, S - beam_w, S + 0.08, "fascia_metal")
    mb.add_oriented_box((cx, cz), e1, e2, -S - 0.08, -S + beam_w, y_fascia_bot, y_fascia_top, -S + beam_w, S - beam_w, "fascia_metal")
    mb.add_oriented_box((cx, cz), e1, e2, S - beam_w, S + 0.08, y_fascia_bot, y_fascia_top, -S + beam_w, S - beam_w, "fascia_metal")
    # Two crossing interior valley steel beams separating the 4 bays
    mb.add_oriented_box((cx, cz), e1, e2, -S + beam_w, S - beam_w, y_fascia_bot + 0.08, y_fascia_top - 0.02, -0.10, 0.10, "fascia_metal")
    mb.add_oriented_box((cx, cz), e1, e2, -0.10, 0.10, y_fascia_bot + 0.08, y_fascia_top - 0.02, -S + beam_w, S - beam_w, "fascia_metal")

    # 3. Four 4-sided translucent glass pyramids + extruded silver-grey aluminum hip rafters + space-frame V-trusses
    for bi in (-0.5, 0.5):
        for bj in (-0.5, 0.5):
            bu0, bu1 = (bi - 0.5) * S, (bi + 0.5) * S
            bv0, bv1 = (bj - 0.5) * S, (bj + 0.5) * S
            buc, bvc = bi * S, bj * S
            c0 = cp(bu0, y_fascia_top - 0.02, bv0)
            c1 = cp(bu1, y_fascia_top - 0.02, bv0)
            c2 = cp(bu1, y_fascia_top - 0.02, bv1)
            c3 = cp(bu0, y_fascia_top - 0.02, bv1)
            ap_out = cp(buc, y_apex, bvc)
            ap_in = cp(buc, y_apex - 0.03, bvc)

            # Translucent glass pyramid facets (outward + inward thin glass skin so visible from ground & air, doubleSided=false)
            for a, b in [(c0, c1), (c1, c2), (c2, c3), (c3, c0)]:
                mb.add_face((a, b, ap_out), "window_glass")
                mb.add_face((b, a, ap_in), "window_glass")

            # Silver-grey aluminum hip rafters along all 4 diagonal ridges & base curb
            for corner in (c0, c1, c2, c3):
                mb.add_cylinder_between(corner, ap_out, 0.058, 0.048, 6, "alu_mullion")
            for a, b in [(c0, c1), (c1, c2), (c2, c3), (c3, c0)]:
                mb.add_cylinder_between(a, b, 0.046, 0.046, 6, "alu_mullion")
            # Apex cap finial
            mb.add_cylinder_between(cp(buc, y_apex - 0.02, bvc), cp(buc, y_apex + 0.09, bvc), 0.11, 0.04, 8, "alu_mullion")

            # Tubular light-grey steel space-frame V-truss under this bay (inset cleanly inside fascia!)
            y_node = 32.14
            y_top_truss = y_fascia_bot + 0.06
            node_c = cp(buc, y_node, bvc)
            mb.add_uv_sphere(node_c, 0.065, 8, 5, "truss_steel")
            # Inset outer bay perimeter so truss struts never protrude past columns/fascia
            u_in0 = bu0 + (0.30 if bi < 0 else 0.06)
            u_in1 = bu1 - (0.30 if bi > 0 else 0.06)
            v_in0 = bv0 + (0.30 if bj < 0 else 0.06)
            v_in1 = bv1 - (0.30 if bj > 0 else 0.06)
            bay_corners = [
                cp(u_in0, y_top_truss, v_in0),
                cp(u_in1, y_top_truss, v_in0),
                cp(u_in1, y_top_truss, v_in1),
                cp(u_in0, y_top_truss, v_in1),
            ]
            for bc in bay_corners:
                mb.add_cylinder_between(bc, node_c, 0.024, 0.024, 6, "truss_steel")
            # Perimeter edge V-struts to mid-edge nodes
            edge_mids = [
                ((bay_corners[0], bay_corners[1]), cp(0.5 * (u_in0 + u_in1), 32.40, v_in0)),
                ((bay_corners[1], bay_corners[2]), cp(u_in1, 32.40, 0.5 * (v_in0 + v_in1))),
                ((bay_corners[2], bay_corners[3]), cp(0.5 * (u_in0 + u_in1), 32.40, v_in1)),
                ((bay_corners[3], bay_corners[0]), cp(u_in0, 32.40, 0.5 * (v_in0 + v_in1))),
            ]
            for (ea, eb), mid_n in edge_mids:
                mb.add_cylinder_between(ea, mid_n, 0.020, 0.020, 6, "truss_steel")
                mb.add_cylinder_between(eb, mid_n, 0.020, 0.020, 6, "truss_steel")
                mb.add_cylinder_between(mid_n, node_c, 0.020, 0.020, 6, "truss_steel")

            # Warm frosted spherical globe uplight tucked inside pyramid cavity
            mb.add_uv_sphere(cp(buc, 33.36, bvc), 0.15, 10, 6, "globe_lamp")

    # 4. Ground-level galvanized tubular steel railing under canopy (enclosing stair/pit perimeter)
    y_rail_bot = 29.00
    y_rail_low = 29.85
    y_rail_mid = 30.25
    y_rail_top = 30.65
    ru0, ru1 = -0.78 * S, 0.25 * S
    rv0, rv1 = -0.55 * S, 0.78 * S
    rail_segs = [
        ((ru0, rv1), (ru1, rv1)),
        ((ru0, rv0), (ru0, rv1)),
        ((ru1, rv0), (ru1, rv1)),
    ]
    for (a_uv, b_uv) in rail_segs:
        pa0, pb0 = cp(a_uv[0], y_rail_top, a_uv[1]), cp(b_uv[0], y_rail_top, b_uv[1])
        mb.add_cylinder_between(pa0, pb0, 0.026, 0.026, 6, "truss_steel")
        mb.add_cylinder_between(cp(a_uv[0], y_rail_mid, a_uv[1]), cp(b_uv[0], y_rail_mid, b_uv[1]), 0.020, 0.020, 6, "truss_steel")
        mb.add_cylinder_between(cp(a_uv[0], y_rail_low, a_uv[1]), cp(b_uv[0], y_rail_low, b_uv[1]), 0.020, 0.020, 6, "truss_steel")
        dist_r = math.hypot(b_uv[0] - a_uv[0], b_uv[1] - a_uv[1])
        n_pick = max(2, int(round(dist_r / 0.22)))
        for pi in range(n_pick + 1):
            t = pi / n_pick
            pu = a_uv[0] + t * (b_uv[0] - a_uv[0])
            pv = a_uv[1] + t * (b_uv[1] - a_uv[1])
            is_end = (pi == 0 or pi == n_pick or pi % 5 == 0)
            mb.add_cylinder_between(
                cp(pu, y_rail_bot if is_end else y_rail_low, pv),
                cp(pu, y_rail_top, pv),
                0.024 if is_end else 0.012,
                0.024 if is_end else 0.012,
                6,
                "truss_steel",
            )

    # 5. Swiss Civic Poster Vitrine & Blue Directional Sign cleanly left of NW column (matches ref_kiosk_crop!)
    vit_pos = (-334.05, -116.70)
    vit_u = (0.3229, 0.9464)
    vit_v = (-0.9464, 0.3229)  # det(vit_u, vit_v) = +1.0
    mb.add_oriented_box(vit_pos, vit_u, vit_v, -0.14, 0.14, 28.00, 30.60, -0.12, 0.12, "column_metal")
    mb.add_oriented_box(vit_pos, vit_u, vit_v, -0.62, 0.62, 30.55, 32.22, -0.10, 0.10, "truss_steel")
    # Outward front & back poster faces
    v_w, v_y0, v_y1 = 0.54, 30.66, 32.12
    def vp(u: float, y: float, v: float) -> tuple[float, float, float]:
        return (vit_pos[0] + u * vit_u[0] + v * vit_v[0], y, vit_pos[1] + u * vit_u[1] + v * vit_v[1])
    mb.add_face((vp(-v_w, v_y0, -0.106), vp(v_w, v_y0, -0.106), vp(v_w, v_y1, -0.106), vp(-v_w, v_y1, -0.106)),
                "poster_vitrine", [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)])
    mb.add_face((vp(v_w, v_y0, 0.106), vp(-v_w, v_y0, 0.106), vp(-v_w, v_y1, 0.106), vp(v_w, v_y1, 0.106)),
                "poster_vitrine", [(0.0, 0.0), (1.0, 0.0), (1.0, 1.0), (0.0, 1.0)])
    # Small blue tourist info directional plaque above vitrine
    mb.add_oriented_box(vit_pos, vit_u, vit_v, -0.35, 0.65, 32.24, 32.54, -0.04, 0.04, "blue_shutter")


def _build_palais_terrace_geometry(mb: WorldMeshBuilder):
    """Build Palais du Gouvernement ground-level stone retaining terrace, central stairs & wrought-iron railing."""
    # Exact local coordinate system of palais_pediment_crest.glb:
    # Origin (-341.00, 45.65, -140.13), yaw=-71.16 deg:
    #   +X local = along facade NW->SW = (0.3229, 0.9464)
    #   +Z local = outward WSW toward plaza = (-0.9464, 0.3229)
    #   Wait: det(u=(0.3229,0.9464), v=(-0.9464,0.3229)) = 0.3229^2 + 0.9464^2 = +1.0!
    origin = (-341.00, -140.13)
    u_dir = (0.3229, 0.9464)   # along facade (-16.25 .. +14.20)
    v_dir = (-0.9464, 0.3229)  # outward toward Place de la Planta (0.0 .. +6.15)

    y_bot = 27.60     # deep buried foundation skirt (plaza is ~29.8..31.5 m)
    y_nw_top = 31.82  # NW half stone coping top
    y_sw_top = 31.58  # SW half stone coping top
    z_wall_in = 5.62
    z_wall_out = 6.14

    # 1. Planted / paved terrace earth bed behind the retaining wall (z=0.15 .. 5.65)
    mb.add_oriented_box(origin, u_dir, v_dir, -16.10, -2.05, y_bot, 31.52, 0.15, z_wall_in + 0.05, "terrace_soil", uv_scale=0.35)
    mb.add_oriented_box(origin, u_dir, v_dir, 0.05, 14.05, y_bot, 31.32, 0.15, z_wall_in + 0.05, "terrace_soil", uv_scale=0.35)
    # Paved stone landing top behind the central stair (u=-2.10 .. +0.10)
    mb.add_oriented_box(origin, u_dir, v_dir, -2.15, 0.15, y_bot, 31.50, 0.15, 5.65, "stone_cornice", uv_scale=0.35)

    # 2. Retaining limestone ashlar wall + projecting beveled stone coping cap
    #    NW wall segment (u=-16.25 .. -2.35)
    mb.add_oriented_box(origin, u_dir, v_dir, -16.25, -2.35, y_bot, y_nw_top - 0.14, z_wall_in, z_wall_out, "ashlar_stone", uv_scale=0.50)
    mb.add_oriented_box(origin, u_dir, v_dir, -16.32, -2.30, y_nw_top - 0.14, y_nw_top, z_wall_in - 0.06, z_wall_out + 0.07, "stone_cornice", uv_scale=0.45)
    #    SW wall segment (u=+0.35 .. +14.20, stopping ~2m short of Palais SW corner matching ref!)
    mb.add_oriented_box(origin, u_dir, v_dir, 0.35, 14.20, y_bot, y_sw_top - 0.14, z_wall_in, z_wall_out, "ashlar_stone", uv_scale=0.50)
    mb.add_oriented_box(origin, u_dir, v_dir, 0.30, 14.26, y_sw_top - 0.14, y_sw_top, z_wall_in - 0.06, z_wall_out + 0.07, "stone_cornice", uv_scale=0.45)

    #    Return walls tying cleanly back into Palais facade plinth at both ends (u=-16.25 and u=+14.20)
    mb.add_oriented_box(origin, u_dir, v_dir, -16.25, -15.72, y_bot, y_nw_top - 0.14, -0.20, z_wall_in, "ashlar_stone", uv_scale=0.50)
    mb.add_oriented_box(origin, u_dir, v_dir, -16.32, -15.66, y_nw_top - 0.14, y_nw_top, -0.20, z_wall_in, "stone_cornice", uv_scale=0.45)
    mb.add_oriented_box(origin, u_dir, v_dir, 13.68, 14.20, y_bot, y_sw_top - 0.14, -0.20, z_wall_in, "ashlar_stone", uv_scale=0.50)
    mb.add_oriented_box(origin, u_dir, v_dir, 13.62, 14.26, y_sw_top - 0.14, y_sw_top, -0.20, z_wall_in, "stone_cornice", uv_scale=0.45)

    # 3. Central stone terrace staircase (u=-2.05 .. +0.05) + stepped stone cheek-wall piers
    for si in range(5):
        sz0 = 5.45 + si * 0.34
        sz1 = sz0 + 0.40
        sy_top = 31.48 - si * 0.21
        mb.add_oriented_box(origin, u_dir, v_dir, -2.05, 0.05, y_bot, sy_top, sz0, sz1, "stone_cornice", uv_scale=0.35)
    # Flanking cheek-wall piers with stepped caps & subtle stone finials
    for cu0, cu1 in [(-2.45, -2.02), (0.02, 0.45)]:
        mb.add_oriented_box(origin, u_dir, v_dir, cu0, cu1, y_bot, 31.92, 5.40, 7.12, "ashlar_stone", uv_scale=0.35)
        mb.add_oriented_box(origin, u_dir, v_dir, cu0 - 0.05, cu1 + 0.05, 31.92, 32.06, 5.35, 7.18, "stone_cornice", uv_scale=0.35)
        # Pier post cap finial
        cx_w = origin[0] + (0.5 * (cu0 + cu1)) * u_dir[0] + 6.90 * v_dir[0]
        cz_w = origin[1] + (0.5 * (cu0 + cu1)) * u_dir[1] + 6.90 * v_dir[1]
        mb.add_uv_sphere((cx_w, 32.16, cz_w), 0.12, 8, 5, "stone_cornice")

    # 4. Dark wrought-iron terrace balustrade railing along NW & SW walls and end returns
    z_rail = 0.5 * (z_wall_in + z_wall_out)
    rail_h = 0.84

    def add_railing_run(ua: float, va: float, ub: float, vb: float, y_base: float):
        pa_x = origin[0] + ua * u_dir[0] + va * v_dir[0]
        pa_z = origin[1] + ua * u_dir[1] + va * v_dir[1]
        pb_x = origin[0] + ub * u_dir[0] + vb * v_dir[0]
        pb_z = origin[1] + ub * u_dir[1] + vb * v_dir[1]
        # Top rail, upper bar, bottom rail
        for ry, rad in [(y_base + rail_h, 0.024), (y_base + rail_h - 0.14, 0.014), (y_base + 0.10, 0.016)]:
            mb.add_cylinder_between((pa_x, ry, pa_z), (pb_x, ry, pb_z), rad, rad, 6, "wrought_iron")
        ln = math.hypot(pb_x - pa_x, pb_z - pa_z)
        n_p = max(2, int(round(ln / 0.19)))
        for i in range(n_p + 1):
            t = i / n_p
            px = pa_x + t * (pb_x - pa_x)
            pz = pa_z + t * (pb_z - pa_z)
            is_post = (i == 0 or i == n_p or i % 10 == 0)
            mb.add_cylinder_between(
                (px, y_base - 0.02, pz),
                (px, y_base + rail_h + (0.04 if is_post else 0.0), pz),
                0.024 if is_post else 0.011,
                0.024 if is_post else 0.011,
                6,
                "wrought_iron",
            )

    add_railing_run(-15.98, z_rail, -2.42, z_rail, y_nw_top)
    add_railing_run(0.42, z_rail, 13.94, z_rail, y_sw_top)
    add_railing_run(-15.98, 0.10, -15.98, z_rail, y_nw_top)
    add_railing_run(13.94, 0.10, 13.94, z_rail, y_sw_top)


def audit_glb(glb_path: Path, require_window_glass: bool = False) -> dict[str, int | bool]:
    raw = glb_path.read_bytes()
    magic, ver, total_len = struct.unpack_from("<III", raw, 0)
    if magic != 0x46546C67 or ver != 2 or total_len != len(raw):
        raise RuntimeError(f"Invalid GLB v2 header in {glb_path}")
    jlen, jtype = struct.unpack_from("<II", raw, 12)
    if jtype != 0x4E4F534A:
        raise RuntimeError(f"Invalid JSON chunk in {glb_path}")
    gltf = json.loads(raw[20:20 + jlen].decode("utf-8"))
    for ext in gltf.get("extensionsRequired", []):
        raise RuntimeError(f"Forbidden glTF extension required in {glb_path.name}: {ext}")
    found_wg = False
    for m in gltf.get("materials", []):
        if m.get("doubleSided", False):
            raise RuntimeError(f"Material {m.get('name')} in {glb_path.name} has doubleSided=true")
        if m.get("name") == "window_glass":
            found_wg = True
            if m.get("alphaMode") != "BLEND":
                raise RuntimeError(f"window_glass in {glb_path.name} missing alphaMode='BLEND'")
            pbr = m.get("pbrMetallicRoughness", {})
            if "baseColorTexture" in pbr:
                raise RuntimeError(f"window_glass in {glb_path.name} must be untextured")
    if require_window_glass and not found_wg:
        raise RuntimeError(f"Missing window_glass BLEND material in {glb_path.name}")
    for im in gltf.get("images", []):
        if im.get("mimeType") != "image/jpeg":
            raise RuntimeError(f"Non-JPEG image in {glb_path.name}: {im.get('mimeType')}")
    return {"bytes": len(raw), "materials": len(gltf.get("materials", [])), "images": len(gltf.get("images", []))}


def verify_dsm_residual(glb_path: Path, anchor: tuple[float, float, float], cache_dir: Path, max_median_m: float = 0.8) -> dict[str, float]:
    """Sample actual 0.5m swissSURFACE3D Class-6 LiDAR DSM over bid=2155 footprint and compare against top Y of GLB mesh."""
    idx_dir = cache_dir / "swisssurface3d" / "indexed_pts_v1"
    tile = idx_dir / "swisssurface3d_2022_2593-1120.npz"
    if not tile.exists():
        raise RuntimeError(f"Missing LiDAR tile for DSM audit: {tile}")

    X0, X1 = -333.5, -308.0
    Z0, Z1 = -121.0, -106.0
    RES = 0.5
    NX = int(round((X1 - X0) / RES))
    NZ = int(round((Z1 - Z0) / RES))

    zdata = np.load(tile)
    c6 = zdata["c6_xyz"]
    m = (c6[:, 0] >= X0) & (c6[:, 0] < X1) & (c6[:, 2] >= Z0) & (c6[:, 2] < Z1) & (c6[:, 1] >= 31.0)
    c6_sub = c6[m]

    dsm_c6 = np.full((NZ, NX), np.nan, dtype=np.float32)
    ix = np.clip(((c6_sub[:, 0] - X0) / RES).astype(np.int32), 0, NX - 1)
    iz = np.clip(((c6_sub[:, 2] - Z0) / RES).astype(np.int32), 0, NZ - 1)
    cell = iz * NX + ix
    order = np.argsort(cell)
    cell_s = cell[order]
    y_s = c6_sub[order, 1]
    uniq, idx, cnt = np.unique(cell_s, return_index=True, return_counts=True)
    for u, i0, c in zip(uniq, idx, cnt):
        if c >= 2:
            dsm_c6[u // NX, u % NX] = float(np.percentile(y_s[i0:i0 + c], 90))

    # Rasterize GLB top Y on same 0.5m grid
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
        if ys.max() < 31.0:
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
    print(f"[Planta Kiosk DSM Check] cells={int(np.sum(valid))}/{int(np.sum(~np.isnan(dsm_c6)))} ({cov*100:.1f}% cov) | "
          f"median |z_mesh - z_dsm| = {med:.3f} m | p90 = {p90:.3f} m | mean = {mean:.3f} m")
    if med > max_median_m:
        raise RuntimeError(f"DSM median residual {med:.3f}m exceeds {max_median_m:.2f}m target!")
    return {"cells": int(np.sum(valid)), "coverage": cov, "median_m": med, "p90_m": p90, "mean_m": mean}


def _export_glb(obj, glb_path: Path, jpeg_quality: int = 82):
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
        export_image_format="JPEG",
        export_jpeg_quality=jpeg_quality,
        export_draco_mesh_compression_enable=False,
    )


def build_palais_polish(palais_dir: Path, tex_kiosk: dict[str, dict[str, Path]], tmp_path: Path):
    """Rebuild palais_pediment_crest.glb with 13-star Valais flag + build palais_terrace_railing.glb."""
    palais_dir.mkdir(parents=True, exist_ok=True)
    sys.path.insert(0, str(Path(__file__).resolve().parent))
    import build_sion_palais_pediment as palais_mod

    # 1. Rebuild palais_pediment_crest.glb with crisp 13-star 5-pointed Valais pennant texture
    bpy.ops.wm.read_factory_settings(use_empty=True)
    tex_tymp = palais_mod._generate_tympanum_tex(tmp_path)
    tex_stone = palais_mod._generate_stone_textures(tmp_path)
    tex_flag13 = _make_valais_13star_flag_tex(tmp_path, name="palais_pennant_13star")

    mats_ped = {
        "tympanum_crest": palais_mod._make_mat("palais_tympanum_crest", metallic=0.22, roughness=0.46, tex=tex_tymp),
        "stone_cornice": palais_mod._make_mat("palais_stone_cornice", roughness=0.84, tex=tex_stone["cornice"]),
        "stone_plinth": palais_mod._make_mat("palais_stone_plinth", roughness=0.88, tex=tex_stone["plinth"]),
        "ochre_pilaster": palais_mod._make_mat("palais_ochre_pilaster", roughness=0.86, tex=tex_stone["ochre"]),
        "slate_roof": palais_mod._make_mat("palais_slate_roof", roughness=0.72, tex=tex_stone["slate"]),
        "wrought_iron": palais_mod._make_mat("palais_wrought_iron", col=(0.035, 0.038, 0.042, 1.0), metallic=0.78, roughness=0.44),
        "gilded_crest": palais_mod._make_mat("palais_gilded_crest", col=(0.68, 0.45, 0.09, 1.0), metallic=0.84, roughness=0.34),
        "flagpole_metal": palais_mod._make_mat("palais_flagpole_metal", col=(0.36, 0.37, 0.39, 1.0), metallic=0.70, roughness=0.42),
        "roof_pennant": palais_mod._make_mat("palais_roof_pennant", roughness=0.82, tex=tex_flag13),
    }
    pb = palais_mod.PedimentBuilder(mats_ped)
    pb.build()
    ped_obj, ped_tris = pb.finalize("PalaisDuGouvernementPediment")
    ped_glb = palais_dir / "palais_pediment_crest.glb"
    _export_glb(ped_obj, ped_glb, jpeg_quality=82)
    ped_stat = audit_glb(ped_glb)
    print(f"[Palais Pediment] Exported {ped_glb.name}: {ped_stat['bytes']:,} bytes, {ped_tris:,} tris (13-star Valais flag)")

    # 2. Build palais_terrace_railing.glb (ground-level retaining wall, steps, wrought-iron railing)
    bpy.ops.wm.read_factory_settings(use_empty=True)
    # Re-generate textures into fresh bpy scene
    tex_kiosk_fresh = _generate_kiosk_textures(tmp_path)
    tex_stone_fresh = palais_mod._generate_stone_textures(tmp_path)
    mats_ter = {
        "ashlar_stone": _make_mat("terrace_ashlar_stone", roughness=0.86, tex=tex_kiosk_fresh["ashlar_stone"]),
        "stone_cornice": _make_mat("terrace_stone_cornice", roughness=0.82, tex=tex_stone_fresh["cornice"]),
        "terrace_soil": _make_mat("terrace_soil_bed", roughness=0.94, tex=tex_kiosk_fresh["terrace_soil"]),
        "wrought_iron": _make_mat("terrace_wrought_iron", col=(0.040, 0.043, 0.048, 1.0), metallic=0.76, roughness=0.46),
    }
    anchor_palais = (palais_mod.ANCHOR_X, palais_mod.ANCHOR_Y, palais_mod.ANCHOR_Z)
    mb_ter = WorldMeshBuilder(anchor_palais, mats_ter)
    _build_palais_terrace_geometry(mb_ter)
    ter_obj, ter_tris = mb_ter.finalize("PalaisDuGouvernementTerrace", recalc_normals=True)
    ter_glb = palais_dir / "palais_terrace_railing.glb"
    _export_glb(ter_obj, ter_glb, jpeg_quality=82)
    ter_stat = audit_glb(ter_glb)
    print(f"[Palais Terrace] Exported {ter_glb.name}: {ter_stat['bytes']:,} bytes, {ter_tris:,} tris")

    # 3. Write updated placements.json (pediment uses yaw=-71.16; terrace authored in world coords at yaw=0)
    payload = {
        "landmark": "palais_du_gouvernement_pediment",
        "kit": "landmarks/palais_du_gouvernement",
        "coordinate_space": "sion_gltf_yup_meters",
        "reference": "pnp_specs/place_de_la_planta.json + refs/place_de_la_planta.jpg",
        "total_bytes": ped_stat["bytes"] + ter_stat["bytes"],
        "total_tris": ped_tris + ter_tris,
        "placements": [
            {
                "kit": "landmarks/palais_du_gouvernement",
                "asset": "palais_pediment_crest",
                "glb": "palais_pediment_crest.glb",
                "x": palais_mod.ANCHOR_X,
                "y": palais_mod.ANCHOR_Y,
                "z": palais_mod.ANCHOR_Z,
                "yOffset": 0.0,
                "yaw_deg": palais_mod.YAW_DEG,
                "yawDeg": palais_mod.YAW_DEG,
                "scale": 1.0,
                "alignToSlope": False,
                "cullDistM": 1200.0,
                "shadow": True,
                "note": "Palais du Gouvernement neoclassical pediment with weathered gilded Valais crest, ochre pilasters, sandstone cornice, 2nd-floor wrought-iron balcony, grounded plinth & 13-star Valais roof pennant",
            },
            {
                "kit": "landmarks/palais_du_gouvernement",
                "asset": "palais_terrace_railing",
                "glb": "palais_terrace_railing.glb",
                "x": palais_mod.ANCHOR_X,
                "y": palais_mod.ANCHOR_Y,
                "z": palais_mod.ANCHOR_Z,
                "yOffset": 0.0,
                "yaw_deg": 0.0,
                "yawDeg": 0.0,
                "scale": 1.0,
                "alignToSlope": False,
                "cullDistM": 900.0,
                "shadow": True,
                "note": "Ground-level weathered limestone retaining terrace wall, coping, central stone steps & cheek piers, and wrought-iron balustrade railing along Palais du Gouvernement forecourt",
            },
        ],
    }
    (palais_dir / "placements.json").write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")


def main():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    ap = argparse.ArgumentParser(description="Build Place de la Planta Glass-Pyramid Kiosk + Palais Terrace & 13-Star Flag.")
    ap.add_argument("--out-dir", type=Path, default=REPO_ROOT / "assets" / "kits" / "sion" / "landmarks" / "planta_kiosk")
    ap.add_argument("--palais-dir", type=Path, default=REPO_ROOT / "assets" / "kits" / "sion" / "landmarks" / "palais_du_gouvernement")
    ap.add_argument("--cache-dir", type=Path, default=Path(os.environ.get("TEMP", "/tmp")) / "sion-cache")
    ap.add_argument("--skip-dsm-check", action="store_true")
    ap.add_argument("--skip-palais", action="store_true")
    args = ap.parse_args(argv)

    args.out_dir.mkdir(parents=True, exist_ok=True)
    bpy.ops.wm.read_factory_settings(use_empty=True)

    with tempfile.TemporaryDirectory(prefix="sion_planta_kiosk_") as td:
        tmp_path = Path(td)
        tex = _generate_kiosk_textures(tmp_path)
        mats = {
            "cream_stucco": _make_mat("kiosk_cream_stucco", roughness=0.84, tex=tex["cream_stucco"]),
            "salmon_stucco": _make_mat("kiosk_salmon_stucco", roughness=0.84, tex=tex["salmon_stucco"]),
            "ashlar_stone": _make_mat("kiosk_ashlar_stone", roughness=0.86, tex=tex["ashlar_stone"]),
            "stone_trim": _make_mat("kiosk_stone_trim", col=(0.60, 0.58, 0.53, 1.0), roughness=0.82),
            "blue_shutter": _make_mat("kiosk_blue_shutter", roughness=0.72, tex=tex["blue_shutter"]),
            "green_shutter": _make_mat("kiosk_green_shutter", roughness=0.72, tex=tex["green_shutter"]),
            "slate_roof": _make_mat("kiosk_slate_roof", roughness=0.74, tex=tex["slate_roof"]),
            "fascia_metal": _make_mat("kiosk_fascia_metal", col=(0.068, 0.056, 0.050, 1.0), metallic=0.45, roughness=0.48),
            "column_metal": _make_mat("kiosk_column_metal", col=(0.072, 0.060, 0.054, 1.0), metallic=0.40, roughness=0.52),
            "alu_mullion": _make_mat("kiosk_alu_mullion", col=(0.34, 0.36, 0.38, 1.0), metallic=0.76, roughness=0.34),
            "truss_steel": _make_mat("kiosk_truss_steel", col=(0.18, 0.19, 0.21, 1.0), metallic=0.72, roughness=0.38),
            "mullion_white": _make_mat("kiosk_mullion_white", col=(0.82, 0.81, 0.78, 1.0), roughness=0.55),
            "glass_dark": _make_mat("kiosk_glass_dark", col=(0.08, 0.12, 0.15, 1.0), metallic=0.18, roughness=0.10),
            "window_glass": _make_mat("window_glass", col=(0.24, 0.36, 0.46, 1.0), metallic=0.10, roughness=0.06, alpha=0.50),
            "globe_lamp": _make_mat("kiosk_globe_lamp", col=(0.94, 0.86, 0.68, 1.0), roughness=0.35, emission=(0.95, 0.82, 0.55), emission_strength=0.45),
            "poster_vitrine": _make_mat("kiosk_poster_vitrine", roughness=0.48, tex=tex["poster_vitrine"]),
        }

        mb = WorldMeshBuilder(KIOSK_ANCHOR, mats)
        _build_planta_kiosk_geometry(mb)
        kiosk_obj, kiosk_tris = mb.finalize("PlantaGlassPyramidKiosk", recalc_normals=True)
        glb_path = args.out_dir / "planta_kiosk.glb"
        _export_glb(kiosk_obj, glb_path, jpeg_quality=82)
        stat = audit_glb(glb_path, require_window_glass=True)
        print(f"[Planta Kiosk] Exported {glb_path.name}: {stat['bytes']:,} bytes, {kiosk_tris:,} tris")

        dsm_stats = {}
        if not args.skip_dsm_check:
            dsm_stats = verify_dsm_residual(glb_path, KIOSK_ANCHOR, args.cache_dir, max_median_m=0.8)

        placements = {
            "landmark": "place_de_la_planta_glass_pyramid_kiosk",
            "kit": "landmarks/planta_kiosk",
            "coordinate_space": "sion_gltf_yup_meters",
            "reference": "swisstopo swissSURFACE3D 0.5m LiDAR DSM (bid=2155) + refs/place_de_la_planta.jpg",
            "replaces_cga_bids": REPLACES_CGA_BIDS,
            "replaces_notes": "Suppress RCGA bid=2155 to replace its extruded lower wing with the Place de la Planta 1-story cream arched kiosk, 2x2 glass-pyramid space-frame canopy, and 3.5-story salmon rear wing.",
            "dsm_05m_audit": dsm_stats,
            "total_bytes": stat["bytes"],
            "total_tris": kiosk_tris,
            "placements": [
                {
                    "kit": "landmarks/planta_kiosk",
                    "asset": "planta_kiosk",
                    "glb": "planta_kiosk.glb",
                    "x": KIOSK_ANCHOR[0],
                    "y": KIOSK_ANCHOR[1],
                    "z": KIOSK_ANCHOR[2],
                    "yOffset": 0.0,
                    "yaw_deg": 0.0,
                    "yawDeg": 0.0,
                    "scale": 1.0,
                    "alignToSlope": False,
                    "cullDistM": 900.0,
                    "shadow": True,
                    "note": "Place de la Planta iconic 2x2 glass-pyramid space-frame canopy, 1-story cream arched-window pavilion with blue shutters, civic poster vitrine, and 3.5-story salmon rear wing (replaces bid=2155)",
                }
            ],
        }
        (args.out_dir / "placements.json").write_text(json.dumps(placements, indent=2) + "\n", encoding="utf-8")

        if not args.skip_palais:
            build_palais_polish(args.palais_dir, tex, tmp_path)


if __name__ == "__main__":
    main()
