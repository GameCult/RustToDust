"""Deterministic Blender 5.3.1 generator for Palais du Gouvernement (Sion, Place de la Planta)
Neoclassical Triangular Pediment, Weathered Gilded Valais Crest, Ochre Avant-Corps Pilasters,
Multi-Stepped Sandstone Cornice, 2nd-Floor Wrought-Iron Balcony, Grounded Plinth & Roof Flagpole Pennant.

Real-world anchor (verified against pnp_specs/place_de_la_planta.json):
  - Palais NW eave: (-346.29, 45.66, -155.65)
  - Palais SW eave: (-335.70, 45.65, -124.61)
  - Facade midpoint (local origin): (-341.00, 45.65, -140.13), yawDeg = -71.16 deg
    (+Z local = outward WSW normal toward Place de la Planta; +X local = NW->SW along facade)

Usage:
  "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
      --background --factory-startup \\
      --python tools/maps/sion/build_sion_palais_pediment.py -- \\
      --out-dir assets/kits/sion/landmarks/palais_du_gouvernement
"""
from __future__ import annotations

import argparse
import json
import math
import sys
import tempfile
from pathlib import Path
from typing import Sequence

import bmesh
import bpy
import numpy as np
from mathutils import Vector

ANCHOR_X = -341.00
ANCHOR_Y = 45.65
ANCHOR_Z = -140.13
YAW_DEG = -71.16


def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def _save_jpg(arr: np.ndarray, path: Path, quality: int = 86, is_data: bool = False):
    """Save HxWx3 float32 [0..1] array as JPEG with Raw view transform so sRGB/Non-Color values stay exact."""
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
        val = ((v00 * (1.0 - tx[None, :]) + v10 * tx[None, :]) * (1.0 - ty[:, None])
               + (v01 * (1.0 - tx[None, :]) + v11 * tx[None, :]) * ty[:, None])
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
    # Fold into 5-fold symmetry wedge [-pi/5, +pi/5]
    sector = 2.0 * math.pi / 5.0
    a = np.abs(((ang + math.pi) % sector) - sector * 0.5)
    t = a / (sector * 0.5)  # 0 at tip, 1 at inner notch
    r_lim = r_out * (1.0 - t) + r_in * t
    return (dx * dx + dy * dy) <= (r_lim * r_lim)


def _generate_tympanum_tex(tex_dir: Path) -> dict[str, Path]:
    """1024x512 weathered gilded Baroque Valais coat-of-arms & fine acanthus scrollwork on warm dark slate tympanum."""
    W, H = 1024, 512
    yy, xx = np.mgrid[0:H, 0:W].astype(np.float32)
    u = (xx / (W - 1)) * 2.0 - 1.0   # -1..+1
    v = 1.0 - (yy / (H - 1))         # 0 bottom .. 1 apex
    ax = np.abs(u)

    rng = np.random.default_rng(1838)
    fine_grain = rng.normal(0.0, 0.012, (H, W)).astype(np.float32)
    # Multi-scale weathered slate/plaster patina
    patina = _tileable_fbm(512, [(6, 0.40), (18, 0.35), (48, 0.25)], 77)
    patina_full = np.concatenate([patina, patina[:, ::-1]], axis=1)

    # Warm weathered dark slate-taupe tympanum field (matching refs/place_de_la_planta.jpg, NOT stark black!)
    tri_edge_dist = np.minimum(v, (1.0 - ax - v) * 0.7071)
    # Cornice overhang AO darkening along top two raking edges and bottom ledge
    overhang_ao = np.clip(0.58 + 0.42 * np.clip(tri_edge_dist / 0.14, 0.0, 1.0), 0.55, 1.0)
    # Subtle vertical rain-streak darkening from apex
    streak = 0.94 + 0.06 * np.sin(u * 38.0 + patina_full * 3.5)

    base = np.zeros((H, W, 3), dtype=np.float32)
    base[..., 0] = (0.245 + 0.045 * (patina_full - 0.5) + fine_grain) * overhang_ao * streak
    base[..., 1] = (0.232 + 0.040 * (patina_full - 0.5) + fine_grain) * overhang_ao * streak
    base[..., 2] = (0.218 + 0.036 * (patina_full - 0.5) + fine_grain) * overhang_ao * streak

    # Relief height buffer for normal map & crevice shading
    relief = (patina_full - 0.5) * 0.08

    # Inner beaded gilded triangular border inset inside the tympanum
    in_tri = (v < 0.91 * (1.0 - ax)) & (v > 0.045)
    border_r = np.abs((0.91 * (1.0 - ax)) - v) < 0.016
    border_b = (np.abs(v - 0.055) < 0.014) & (ax < 0.93)
    border_mask = (border_r | border_b) & (v > 0.04) & (v < 0.93 * (1.0 - ax))
    relief = np.maximum(relief, border_mask.astype(np.float32) * 0.55)

    # Fine symmetrical Baroque gilded acanthus scrollwork (dense, delicate branching tendrils & volutes!)
    # Normalized triangle height at each |u|: h_max(ax) = 0.88 * (1 - ax)
    h_max = np.maximum(0.88 * (1.0 - ax), 0.02)
    nv = (v - 0.06) / h_max  # 0..1 inside triangle

    scroll_h = np.zeros((H, W), dtype=np.float32)
    # Primary graceful S-vine tendrils sweeping outward from central cartouche toward the corners
    for freq, amp, y_off, phase, thick in [
        (10.5, 0.19, 0.30, 0.15, 0.024),
        (14.0, 0.15, 0.52, 1.35, 0.020),
        (19.0, 0.11, 0.70, 2.40, 0.016),
        (25.0, 0.08, 0.16, 0.80, 0.014),
    ]:
        curve = y_off + amp * np.sin(ax * freq + phase) * (1.0 - 0.25 * ax)
        dist = np.abs(nv - curve) * h_max
        t_eff = thick * (1.0 - 0.35 * ax)
        # Smooth rounded ridge profile (height 0..1)
        ridge = np.clip(1.0 - (dist / np.maximum(t_eff, 0.004)) ** 2, 0.0, 1.0)
        # Foliate leaf-serration modulation along each vine
        leaf_mod = 0.72 + 0.28 * np.sin(ax * (freq * 3.2) + nv * 8.0)
        scroll_h = np.maximum(scroll_h, ridge * leaf_mod)

    # Ornate spiral Baroque C-volutes & acanthus rosettes tucked symmetrically into the triangle
    volute_specs = [
        (0.17, 0.48, 0.072), (0.25, 0.27, 0.085), (0.31, 0.44, 0.065),
        (0.39, 0.23, 0.078), (0.46, 0.36, 0.056), (0.53, 0.19, 0.064),
        (0.62, 0.25, 0.048), (0.69, 0.14, 0.046), (0.77, 0.13, 0.036),
        (0.15, 0.68, 0.052), (0.21, 0.60, 0.046), (0.29, 0.54, 0.040),
    ]
    for cx, cy, rad in volute_specs:
        dx_v = ax - cx
        dy_v = (v - cy) * 0.78
        rr = np.sqrt(dx_v * dx_v + dy_v * dy_v)
        ang = np.arctan2(dy_v, dx_v)
        # Spiral arm profile
        ring = np.exp(-((rr - rad * 0.68) / (rad * 0.22)) ** 2)
        spiral = 0.68 + 0.32 * np.cos(ang * 3.0 + rr * 40.0)
        bud = np.exp(-((rr) / (rad * 0.28)) ** 2) * 0.85
        scroll_h = np.maximum(scroll_h, np.maximum(ring * spiral, bud))

    scroll_mask = in_tri & (ax > 0.095) & (scroll_h > 0.18)
    relief = np.maximum(relief, np.where(scroll_mask, scroll_h * 0.92, 0.0))

    # Central Valais coat-of-arms Baroque cartouche escutcheon (u in [-0.11, +0.11], v in [0.15, 0.74])
    sx = u / 0.092
    sy = (v - 0.43) / 0.235
    shield_r = np.sqrt(sx * sx + sy * sy)
    # Ornate scalloped Baroque cartouche outer frame
    cart_ang = np.arctan2(sy, sx)
    cart_wobble = 1.0 + 0.09 * np.cos(cart_ang * 8.0)
    shield_inner = shield_r < 0.84
    shield_frame_h = np.clip(1.0 - ((shield_r - 0.96 * cart_wobble) / 0.22) ** 2, 0.0, 1.0)
    shield_frame = (shield_r >= 0.80) & (shield_frame_h > 0.15)
    # Sculpted heraldic crown/crest above shield
    crown_r = np.sqrt((u / 0.075) ** 2 + ((v - 0.71) / 0.085) ** 2)
    crown_h = np.clip(1.0 - crown_r * crown_r, 0.0, 1.0) * (0.75 + 0.25 * np.cos(u * 95.0))
    crown = (crown_h > 0.22) & (v > 0.64) & (v < 0.80)

    relief = np.maximum(relief, np.where(shield_frame, shield_frame_h * 1.0, 0.0))
    relief = np.maximum(relief, np.where(crown, crown_h * 0.95, 0.0))
    relief = np.maximum(relief, np.where(shield_inner, 0.45, 0.0))

    # Antique weathered gold shading (highlight gold on ridges, deep patinated bronze-umber in crevices!)
    gold_hi = np.array([0.82, 0.65, 0.27], dtype=np.float32)
    gold_lo = np.array([0.40, 0.29, 0.11], dtype=np.float32)
    gold_strength = np.clip(
        np.maximum.reduce([
            np.where(scroll_mask, scroll_h, 0.0),
            np.where(shield_frame, shield_frame_h, 0.0),
            np.where(crown, crown_h, 0.0),
            np.where(border_mask, 0.68, 0.0),
        ]),
        0.0,
        1.0,
    )
    gold_blend = np.clip((gold_strength - 0.14) / 0.40, 0.0, 1.0)
    gold_shade = np.clip(0.30 + 0.70 * gold_strength, 0.0, 1.0) * (0.88 + 0.12 * patina_full) * overhang_ao
    gold_rgb = (gold_lo * (1.0 - gold_shade[..., None]) + gold_hi * gold_shade[..., None])
    base = base * (1.0 - gold_blend[..., None]) + gold_rgb * gold_blend[..., None]

    # Valais heraldic shield: left half weathered ivory-white with red stars, right half weathered crimson with white stars
    left_white = shield_inner & (u < 0.0)
    right_red = shield_inner & (u >= 0.0)
    shield_ao = np.clip(1.0 - 0.28 * (shield_r / 0.84) ** 3, 0.72, 1.0) * (0.94 + 0.06 * patina_full)
    w_col = np.array([0.87, 0.84, 0.78], dtype=np.float32) * shield_ao[..., None]
    r_col = np.array([0.64, 0.14, 0.13], dtype=np.float32) * shield_ao[..., None]
    base = np.where(left_white[..., None], w_col, base)
    base = np.where(right_red[..., None], r_col, base)

    # 13 crisp 5-pointed Valais stars: 4 left red, 4 right white, 5 halved down the center seam!
    stars_r = np.zeros((H, W), dtype=bool)
    stars_w = np.zeros((H, W), dtype=bool)
    for dy_s in (-0.54, -0.18, 0.18, 0.54):
        stars_r |= _star_mask(sx, sy, -0.44, dy_s, 0.145, 0.062)
        stars_w |= _star_mask(sx, sy, +0.44, dy_s, 0.145, 0.062)
    for dy_c in (-0.64, -0.32, 0.00, 0.32, 0.64):
        c_star = _star_mask(sx, sy, 0.0, dy_c, 0.135, 0.058)
        stars_r |= c_star & (u < 0.0)
        stars_w |= c_star & (u >= 0.0)
    base = np.where((shield_inner & stars_r)[..., None], r_col, base)
    base = np.where((shield_inner & stars_w)[..., None], w_col, base)

    # Roughness: antique gilded relief satin-metallic (0.36..0.46), weathered dark slate backing matte (0.86)
    rough_v = 0.86 - 0.46 * gold_blend + 0.06 * (patina_full - 0.5)
    rough = np.repeat(np.clip(rough_v, 0.28, 0.94)[..., None], 3, axis=-1)

    # Normal map from carved relief height
    nrm = _height_to_normal(relief, strength=5.5)

    pb = tex_dir / "palais_tympanum_base.jpg"
    pr = tex_dir / "palais_tympanum_rough.jpg"
    pn = tex_dir / "palais_tympanum_normal.jpg"
    _save_jpg(base, pb, quality=88, is_data=False)
    _save_jpg(rough, pr, quality=76, is_data=True)
    _save_jpg(nrm, pn, quality=78, is_data=True)
    return {"base": pb, "rough": pr, "normal": pn}


def _generate_stone_textures(tex_dir: Path) -> dict[str, dict[str, Path]]:
    """Procedural weathered Valais ochre plaster, sandstone cornice, slate roof, and cloth pennant textures."""
    res = 256
    out: dict[str, dict[str, Path]] = {}

    # 1) Warm golden-ochre Valais neoclassical pilaster/frieze stucco (calibrated to refs/place_de_la_planta.jpg!)
    n_o = _tileable_fbm(res, [(4, 0.35), (12, 0.35), (32, 0.20), (64, 0.10)], 201)
    streak_o = _tileable_fbm(res, [(16, 0.6), (48, 0.4)], 202)
    # Subtle vertical rain weathering
    yy = np.arange(res, dtype=np.float32)[:, None] / res
    rain_o = 0.94 + 0.06 * np.sin(np.arange(res, dtype=np.float32)[None, :] / res * 24.0 + streak_o * 3.0)
    alb_o = np.stack([
        (0.67 + 0.08 * (n_o - 0.5)) * rain_o,
        (0.52 + 0.07 * (n_o - 0.5)) * rain_o,
        (0.33 + 0.05 * (n_o - 0.5)) * rain_o,
    ], axis=-1)
    p_ob = tex_dir / "palais_ochre_base.jpg"
    p_on = tex_dir / "palais_ochre_nrm.jpg"
    _save_jpg(alb_o, p_ob, quality=80)
    _save_jpg(_height_to_normal(n_o, 2.4), p_on, quality=72, is_data=True)
    out["ochre"] = {"base": p_ob, "normal": p_on}

    # 2) Weathered warm-grey Valais sandstone cornice & plinth (subtle ashlar courses + rain patina)
    n_s = _tileable_fbm(res, [(6, 0.35), (18, 0.35), (48, 0.30)], 203)
    # Subtle horizontal cornice weathering band
    band = 0.88 + 0.12 * np.cos(yy * math.pi * 2.0)
    alb_s = np.stack([
        (0.49 + 0.09 * (n_s - 0.5)) * band,
        (0.45 + 0.08 * (n_s - 0.5)) * band,
        (0.39 + 0.07 * (n_s - 0.5)) * band,
    ], axis=-1)
    p_sb = tex_dir / "palais_cornice_base.jpg"
    p_sn = tex_dir / "palais_cornice_nrm.jpg"
    _save_jpg(alb_s, p_sb, quality=80)
    _save_jpg(_height_to_normal(n_s, 3.2), p_sn, quality=72, is_data=True)
    out["cornice"] = {"base": p_sb, "normal": p_sn}

    # 3) Dark weathered Valais limestone plinth / contact-AO coping
    n_d = _tileable_fbm(res, [(6, 0.35), (20, 0.35), (56, 0.30)], 204)
    alb_d = np.stack([
        0.31 + 0.08 * (n_d - 0.5),
        0.29 + 0.07 * (n_d - 0.5),
        0.26 + 0.06 * (n_d - 0.5),
    ], axis=-1)
    p_db = tex_dir / "palais_plinth_base.jpg"
    p_dn = tex_dir / "palais_plinth_nrm.jpg"
    _save_jpg(alb_d, p_db, quality=78)
    _save_jpg(_height_to_normal(n_d, 3.6), p_dn, quality=70, is_data=True)
    out["plinth"] = {"base": p_db, "normal": p_dn}

    # 4) Valais blue-grey slate roof backing
    n_r = _tileable_fbm(res, [(8, 0.4), (24, 0.35), (64, 0.25)], 205)
    alb_r = np.stack([
        0.24 + 0.06 * (n_r - 0.5),
        0.26 + 0.06 * (n_r - 0.5),
        0.29 + 0.07 * (n_r - 0.5),
    ], axis=-1)
    p_rb = tex_dir / "palais_slate_base.jpg"
    _save_jpg(alb_r, p_rb, quality=76)
    out["slate"] = {"base": p_rb}

    # 5) Weathered Valais cloth pennant for roof flagpole (matches refs/place_de_la_planta.jpg!)
    fw, fh = 128, 128
    fy_g, fx_g = np.mgrid[0:fh, 0:fw].astype(np.float32)
    fu = fx_g / (fw - 1)
    fv = 1.0 - fy_g / (fh - 1)
    weave = 0.95 + 0.05 * np.sin(fu * 50.0) * np.sin(fv * 50.0)
    # Soft cloth fold darkening
    fold_ao = 0.88 + 0.12 * np.cos(fu * 9.0 + fv * 2.5)
    flag_arr = np.zeros((fh, fw, 3), dtype=np.float32)
    left_w = fu < 0.5
    flag_arr[left_w] = np.array([0.86, 0.84, 0.80], dtype=np.float32)
    flag_arr[~left_w] = np.array([0.66, 0.14, 0.14], dtype=np.float32)
    # Subtle stars on pennant
    for dy_s in (0.20, 0.40, 0.60, 0.80):
        m_l = ((fu - 0.25) ** 2 + (fv - dy_s) ** 2) < 0.0045
        m_r = ((fu - 0.75) ** 2 + (fv - dy_s) ** 2) < 0.0045
        flag_arr[m_l] = np.array([0.66, 0.14, 0.14], dtype=np.float32)
        flag_arr[m_r] = np.array([0.86, 0.84, 0.80], dtype=np.float32)
    flag_arr = np.clip(flag_arr * weave[..., None] * fold_ao[..., None], 0.0, 1.0)
    p_fb = tex_dir / "palais_pennant_base.jpg"
    _save_jpg(flag_arr, p_fb, quality=80)
    out["pennant"] = {"base": p_fb}

    return out


def _make_mat(name: str, col=(0.5, 0.5, 0.5, 1.0), metallic=0.0, roughness=0.80, tex: dict[str, Path] | None = None):
    mat = bpy.data.materials.new(name=name)
    mat.use_nodes = True
    nt = mat.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    bsdf.inputs["Base Color"].default_value = col
    bsdf.inputs["Metallic"].default_value = metallic
    bsdf.inputs["Roughness"].default_value = roughness
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
    if tex:
        if "base" in tex:
            tb = nt.nodes.new("ShaderNodeTexImage")
            tb.image = bpy.data.images.load(str(tex["base"]))
            tb.image.colorspace_settings.name = "sRGB"
            tb.image.pack()
            nt.links.new(tb.outputs["Color"], bsdf.inputs["Base Color"])
        if "rough" in tex:
            tr = nt.nodes.new("ShaderNodeTexImage")
            tr.image = bpy.data.images.load(str(tex["rough"]))
            tr.image.colorspace_settings.name = "Non-Color"
            tr.image.pack()
            nt.links.new(tr.outputs["Color"], bsdf.inputs["Roughness"])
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


class PedimentBuilder:
    def __init__(self, mats: dict[str, bpy.types.Material]):
        self.mats = mats
        self.mat_order = list(mats.keys())
        self.mat_idx = {k: i for i, k in enumerate(self.mat_order)}
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")

    def add_face(self, verts_g, mat: str, uvs=None):
        bvs = [self.bm.verts.new(g2b(v)) for v in verts_g]
        try:
            f = self.bm.faces.new(bvs)
        except ValueError:
            return None
        f.material_index = self.mat_idx[mat]
        f.smooth = False
        if uvs:
            for loop, uv in zip(f.loops, uvs):
                loop[self.uv_layer].uv = uv
        else:
            for loop, v in zip(f.loops, verts_g):
                loop[self.uv_layer].uv = (v[0] * 0.25, v[1] * 0.25)
        return f

    def add_box(self, x0, x1, y0, y1, z0, z1, mat: str):
        p = [
            (x0, y0, z0), (x1, y0, z0), (x1, y0, z1), (x0, y0, z1),
            (x0, y1, z0), (x1, y1, z0), (x1, y1, z1), (x0, y1, z1),
        ]
        for q in [
            (p[0], p[1], p[2], p[3]),
            (p[7], p[6], p[5], p[4]),
            (p[0], p[4], p[5], p[1]),
            (p[2], p[6], p[7], p[3]),
            (p[3], p[7], p[4], p[0]),
            (p[1], p[5], p[6], p[2]),
        ]:
            self.add_face(q, mat)

    def add_draped_pennant(self, x0: float, y_top: float, z0: float, width: float, height: float, mat: str):
        """Gently draped cloth pennant on Palais roof flagpole (matches refs/place_de_la_planta.jpg)."""
        nx, ny = 8, 5
        thick = 0.010
        fg = []
        bg = []
        for ix in range(nx + 1):
            u = ix / nx
            row_f, row_b = [], []
            for iy in range(ny + 1):
                v = iy / ny
                # Natural limp gravity drape with gentle alpine breeze ripple
                px = x0 + 0.04 + u * width * (0.65 + 0.35 * v)
                py = y_top - (1.0 - v) * height - 0.32 * (u ** 1.5)
                pz = z0 + (0.04 + 0.14 * u) * math.sin(u * 4.2 + v * 1.4) + 0.04 * u * math.cos(v * 3.1)
                row_f.append(self.bm.verts.new(g2b((px, py, pz + thick * 0.5))))
                row_b.append(self.bm.verts.new(g2b((px, py, pz - thick * 0.5))))
            fg.append(row_f)
            bg.append(row_b)
        mi = self.mat_idx[mat]
        for ix in range(nx):
            u0, u1 = ix / nx, (ix + 1) / nx
            for iy in range(ny):
                v0, v1 = iy / ny, (iy + 1) / ny
                try:
                    ff = self.bm.faces.new([fg[ix][iy], fg[ix + 1][iy], fg[ix + 1][iy + 1], fg[ix][iy + 1]])
                    ff.material_index = mi
                    for lp, uv in zip(ff.loops, [(u0, v0), (u1, v0), (u1, v1), (u0, v1)]):
                        lp[self.uv_layer].uv = uv
                except ValueError:
                    pass
                try:
                    fb = self.bm.faces.new([bg[ix + 1][iy], bg[ix][iy], bg[ix][iy + 1], bg[ix + 1][iy + 1]])
                    fb.material_index = mi
                    for lp, uv in zip(fb.loops, [(u1, v0), (u0, v0), (u0, v1), (u1, v1)]):
                        lp[self.uv_layer].uv = uv
                except ValueError:
                    pass

    def build(self):
        # Local origin (0, 0, 0) sits at Palais west facade eave midpoint (-341.00, 45.65, -140.13).
        # +Z = outward toward Place de la Planta; -Z = inward into roof/wall.
        pw = 11.4      # central avant-corps pediment width
        hw = pw * 0.5
        ph = 2.95      # pediment apex height above eave
        z_front = 0.45 # proud of CGA facade wall
        z_back = -3.4  # tucked deeply back into the slate hip roof so zero floating gap!

        # 1. Multi-stepped classical sandstone eave cornice across the 32.6m west facade (matches Patch #4!)
        # Lower architrave molding (warm ochre)
        self.add_box(-16.25, 16.25, -0.58, -0.34, -0.30, z_front + 0.08, "ochre_pilaster")
        # Shadowed dentil/soffit recess (dark weathered stone)
        self.add_box(-16.25, 16.25, -0.34, -0.14, -0.35, z_front + 0.16, "stone_plinth")
        # Projecting corona & cyma eave cornice (weathered Valais sandstone)
        self.add_box(-16.32, 16.32, -0.14, 0.10, -0.40, z_front + 0.28, "stone_cornice")
        # Slightly proud central avant-corps entablature projection
        self.add_box(-hw - 0.45, hw + 0.45, -0.55, 0.14, -0.40, z_front + 0.34, "stone_cornice")

        # 2. Clean continuous warm golden-ochre neoclassical avant-corps & corner pilasters (NO Tetris quoins!)
        for px, half_w in ((-15.82, 0.44), (-hw + 0.15, 0.40), (hw - 0.15, 0.40), (15.82, 0.44)):
            self.add_box(px - half_w, px + half_w, -15.4, -0.56, -0.15, z_front - 0.04, "ochre_pilaster")
            # Subtle pilaster capital molding flush below cornice
            self.add_box(px - half_w - 0.06, px + half_w + 0.06, -0.82, -0.58, -0.15, z_front + 0.03, "ochre_pilaster")
        # Clean horizontal ochre frieze & story belt-courses matching refs/place_de_la_planta.jpg
        self.add_box(-16.22, 16.22, -0.92, -0.56, -0.15, z_front + 0.02, "ochre_pilaster")
        self.add_box(-16.22, 16.22, -4.35, -4.10, -0.15, z_front - 0.01, "ochre_pilaster")
        self.add_box(-16.22, 16.22, -10.35, -10.02, -0.15, z_front - 0.01, "ochre_pilaster")

        # 3. Grounded weathered dark-limestone base plinth & contact-AO curb along Palais facade
        # Buried deeply to y=-17.2 so zero floating gap on plaza slope!
        self.add_box(-16.35, 16.35, -17.20, -14.70, -0.35, z_front + 0.22, "stone_plinth")
        # Dressed stone coping lip at top of base plinth
        self.add_box(-16.40, 16.40, -14.72, -14.56, -0.25, z_front + 0.28, "stone_cornice")

        # 4. Central avant-corps 2nd-floor wrought-iron balcony & stone corbels (visible in refs/place_de_la_planta.jpg!)
        bal_y = -7.45
        self.add_box(-4.35, 4.35, bal_y - 0.16, bal_y, z_front - 0.12, z_front + 0.68, "stone_cornice")
        # 4 sculpted sandstone corbel brackets supporting the balcony slab
        for cx in (-3.85, -1.35, 1.35, 3.85):
            self.add_box(cx - 0.12, cx + 0.12, bal_y - 0.56, bal_y - 0.16, z_front - 0.08, z_front + 0.52, "stone_plinth")
        # Wrought-iron balcony top rail, bottom rail, corner posts & pickets
        self.add_box(-4.28, 4.28, bal_y + 0.88, bal_y + 0.94, z_front + 0.60, z_front + 0.66, "wrought_iron")
        self.add_box(-4.28, 4.28, bal_y + 0.08, bal_y + 0.13, z_front + 0.60, z_front + 0.65, "wrought_iron")
        for side_x in (-4.28, 4.28):
            self.add_box(side_x - 0.03, side_x + 0.03, bal_y + 0.88, bal_y + 0.94, z_front - 0.05, z_front + 0.66, "wrought_iron")
            self.add_box(side_x - 0.03, side_x + 0.03, bal_y + 0.08, bal_y + 0.13, z_front - 0.05, z_front + 0.65, "wrought_iron")
        for pi in range(25):
            px = -4.20 + (8.40 * pi / 24.0)
            self.add_box(px - 0.018, px + 0.018, bal_y, bal_y + 0.90, z_front + 0.61, z_front + 0.645, "wrought_iron")

        # 5. Solid closed recessed gilded Valais tympanum slab (z_front+0.02 .. z_front+0.14)
        tf_bl = (-hw + 0.30, 0.12, z_front + 0.14)
        tf_br = (hw - 0.30, 0.12, z_front + 0.14)
        tf_ap = (0.0, ph - 0.16, z_front + 0.14)
        tb_bl = (-hw + 0.30, 0.12, z_front + 0.02)
        tb_br = (hw - 0.30, 0.12, z_front + 0.02)
        tb_ap = (0.0, ph - 0.16, z_front + 0.02)
        self.add_face((tf_bl, tf_br, tf_ap), "tympanum_crest", [(0.0, 0.0), (1.0, 0.0), (0.5, 1.0)])
        self.add_face((tb_br, tb_bl, tb_ap), "stone_cornice")
        self.add_face((tb_bl, tf_bl, tf_ap, tb_ap), "stone_plinth")
        self.add_face((tb_ap, tf_ap, tf_br, tb_br), "stone_plinth")
        self.add_face((tb_br, tf_br, tf_bl, tb_bl), "stone_plinth")

        # Solid backing gable roof prism behind tympanum extending into Palais hip roof
        b_bl = (-hw, 0.0, z_back)
        b_br = (hw, 0.0, z_back)
        b_ap = (0.0, ph + 0.18, z_back)
        f_bl = (-hw, 0.0, z_front)
        f_br = (hw, 0.0, z_front)
        f_ap = (0.0, ph + 0.18, z_front)
        self.add_face((f_bl, f_br, f_ap), "stone_cornice")
        self.add_face((b_br, b_bl, b_ap), "slate_roof")
        self.add_face((f_bl, f_ap, b_ap, b_bl), "slate_roof")
        self.add_face((f_ap, f_br, b_br, b_ap), "slate_roof")
        self.add_face((b_bl, b_br, f_br, f_bl), "stone_cornice")

        # 6. Bold two-step projecting moulded sandstone raking cornices on both slopes of the pediment (zero light gap!)
        for step_off, step_h, z_proj, mat_c in [
            (-0.02, 0.24, 0.26, "stone_plinth"),  # shadowed inner bed-molding overlapping outer corona
            (0.14, 0.26, 0.42, "stone_cornice"),  # projecting outer sandstone corona
        ]:
            for side in (-1.0, 1.0):
                x_e = side * (hw + 0.48)
                y_e = -0.04 + step_off
                x_a = 0.0
                y_a = ph + 0.20 + step_off
                dx, dy = x_a - x_e, y_a - y_e
                ln = math.hypot(dx, dy)
                nx, ny = -dy / ln * step_h, dx / ln * step_h
                if ny < 0:
                    nx, ny = -nx, -ny
                z0_c, z1_c = z_front - 0.15, z_front + z_proj
                # Clean vertical miter at apex (x=0) so left & right slopes meet watertight with zero V-notch!
                apex_top_y = y_a + (step_h * ln / abs(dx)) if abs(dx) > 1e-4 else (y_a + step_h)
                p0 = (x_e, y_e, z1_c); p1 = (x_a, y_a, z1_c)
                p2 = (0.0, apex_top_y, z1_c); p3 = (x_e + nx, y_e + ny, z1_c)
                q0 = (p0[0], p0[1], z0_c); q1 = (p1[0], p1[1], z0_c)
                q2 = (p2[0], p2[1], z0_c); q3 = (p3[0], p3[1], z0_c)
                if side < 0:
                    self.add_face((p0, p1, p2, p3), mat_c)
                    self.add_face((q3, q2, q1, q0), mat_c)
                    self.add_face((p0, q0, q1, p1), mat_c)
                    self.add_face((p1, q1, q2, p2), mat_c)
                    self.add_face((p2, q2, q3, p3), mat_c)
                    self.add_face((p3, q3, q0, p0), mat_c)
                else:
                    self.add_face((p1, p0, p3, p2), mat_c)
                    self.add_face((q2, q3, q0, q1), mat_c)
                    self.add_face((p1, q1, q0, p0), mat_c)
                    self.add_face((p2, q2, q1, p1), mat_c)
                    self.add_face((p3, q3, q2, p2), mat_c)
                    self.add_face((p0, q0, q3, p3), mat_c)

        # 7. Slender Roof Flagpole rising from the pediment apex + gently draped Valais pennant (refs/place_de_la_planta.jpg!)
        self.add_box(-0.042, 0.042, ph + 0.20, ph + 5.85, z_front - 0.12, z_front - 0.03, "flagpole_metal")
        self.add_box(-0.09, 0.09, ph + 5.75, ph + 5.96, z_front - 0.15, z_front + 0.01, "gilded_crest")
        self.add_draped_pennant(0.0, ph + 5.62, z_front - 0.075, width=0.95, height=1.25, mat="roof_pennant")

        # 8. Slender wrought-iron weathervane rod on the right hip ridge (refs/place_de_la_planta.jpg — NO chunky cross!)
        fx, fz = 10.6, -5.2
        self.add_box(fx - 0.016, fx + 0.016, 3.80, 6.25, fz - 0.016, fz + 0.016, "wrought_iron")
        self.add_box(fx - 0.055, fx + 0.055, 5.78, 5.90, fz - 0.055, fz + 0.055, "wrought_iron")
        # Delicate asymmetric weathervane arrow banner pointing along the ridge
        self.add_box(fx - 0.14, fx + 0.34, 6.02, 6.07, fz - 0.010, fz + 0.010, "wrought_iron")
        self.add_box(fx + 0.18, fx + 0.36, 5.96, 6.13, fz - 0.008, fz + 0.008, "wrought_iron")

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


def main():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    ap = argparse.ArgumentParser()
    ap.add_argument("--out-dir", type=Path, required=True)
    args = ap.parse_args(argv)
    args.out_dir.mkdir(parents=True, exist_ok=True)
    bpy.ops.wm.read_factory_settings(use_empty=True)

    with tempfile.TemporaryDirectory() as tmp:
        tmp_path = Path(tmp)
        tex_tymp = _generate_tympanum_tex(tmp_path)
        tex_stone = _generate_stone_textures(tmp_path)
        mats = {
            "tympanum_crest": _make_mat("palais_tympanum_crest", metallic=0.22, roughness=0.46, tex=tex_tymp),
            "stone_cornice": _make_mat("palais_stone_cornice", roughness=0.84, tex=tex_stone["cornice"]),
            "stone_plinth": _make_mat("palais_stone_plinth", roughness=0.88, tex=tex_stone["plinth"]),
            "ochre_pilaster": _make_mat("palais_ochre_pilaster", roughness=0.86, tex=tex_stone["ochre"]),
            "slate_roof": _make_mat("palais_slate_roof", roughness=0.72, tex=tex_stone["slate"]),
            "wrought_iron": _make_mat("palais_wrought_iron", col=(0.035, 0.038, 0.042, 1.0), metallic=0.78, roughness=0.44),
            "gilded_crest": _make_mat("palais_gilded_crest", col=(0.68, 0.45, 0.09, 1.0), metallic=0.84, roughness=0.34),
            "flagpole_metal": _make_mat("palais_flagpole_metal", col=(0.36, 0.37, 0.39, 1.0), metallic=0.70, roughness=0.42),
            "roof_pennant": _make_mat("palais_roof_pennant", roughness=0.82, tex=tex_stone["pennant"]),
        }
        b = PedimentBuilder(mats)
        b.build()
        obj, tris = b.finalize("PalaisDuGouvernementPediment")

        bpy.ops.object.select_all(action="DESELECT")
        obj.select_set(True)
        bpy.context.view_layer.objects.active = obj
        glb_path = args.out_dir / "palais_pediment_crest.glb"
        bpy.ops.export_scene.gltf(
            filepath=str(glb_path),
            export_format="GLB",
            use_selection=True,
            export_yup=True,
            export_apply=True,
            export_texcoords=True,
            export_normals=True,
            export_materials="EXPORT",
            export_image_format="JPEG",
            export_jpeg_quality=82,
        )
        glb_bytes = glb_path.stat().st_size
        print(f"Exported {glb_path}: {glb_bytes:,} bytes, {tris:,} tris")

        payload = {
            "landmark": "palais_du_gouvernement_pediment",
            "kit": "landmarks/palais_du_gouvernement",
            "coordinate_space": "sion_gltf_yup_meters",
            "reference": "pnp_specs/place_de_la_planta.json + refs/place_de_la_planta.jpg",
            "total_bytes": glb_bytes,
            "total_tris": tris,
            "placements": [
                {
                    "kit": "landmarks/palais_du_gouvernement",
                    "asset": "palais_pediment_crest",
                    "glb": "palais_pediment_crest.glb",
                    "x": ANCHOR_X,
                    "y": ANCHOR_Y,
                    "z": ANCHOR_Z,
                    "yOffset": 0.0,
                    "yaw_deg": YAW_DEG,
                    "yawDeg": YAW_DEG,
                    "scale": 1.0,
                    "alignToSlope": False,
                    "cullDistM": 1200.0,
                    "shadow": True,
                    "note": "Palais du Gouvernement neoclassical pediment with weathered gilded Valais crest, ochre pilasters, sandstone cornice, 2nd-floor wrought-iron balcony, grounded plinth & draped roof pennant",
                }
            ],
        }
        (args.out_dir / "placements.json").write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
