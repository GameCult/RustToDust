#!/usr/bin/env python3
"""Deterministic Blender 5.3.1 generator for 3 Unseen Ronquoz Industrial Corridor Landmarks
(Sion, Valais — south of SBB railway tracks, replaces swisstopo bids [2065, 1925, 2587]):

  1. ronquoz_commercial_block_2065.glb (replaces bid=2065 — fixes scan_city_anomalies EXTREME_ROOF_SPAN 17.94m!):
       5-story Swiss Valais industrial-commercial precast concrete block (y = 21.55m matching
       dsm_05m 21.53m) + stepped South entry/loading canopy (y = 3.75m matching dsm_05m 3.72m),
       recessed aluminum ribbon windows with vertical mullions & horizontal brise-soleil louvers,
       ground-floor showroom glazing, and rooftop HVAC/stairhead bulkhead.
  2. ronquoz_freight_hall_1925.glb (replaces bid=1925 — fixes 6.85m LiDAR under-height 8.73m -> 15.58m!):
       79.8m x 12.4m SBB railside freight & logistics hall (y = 15.58m matching dsm_05m 15.58m),
       corrugated silver-aluminum trapezoidal metal cladding, dark steel structural pilasters,
       7 recessed sectional loading-bay roller doors with steel rain hoods, and upper clerestory
       daylight ribbon windows.
  3. ronquoz_logistics_hall_2587.glb (replaces bid=2587 — fixes 5.66m LiDAR under-height 7.31m -> 12.97m!):
       56.6m x 15.6m Ronquoz central logistics warehouse (y = 12.98m matching dsm_05m 12.97m),
       precast concrete dado + ribbed anthracite/warm-ochre metal cladding, 5 truck loading bays
       with cantilevered awning, East office ribbon windows, and rooftop PV solar array.

Usage:
  "C:\\Program Files (x86)\\Steam\\steamapps\\common\\Blender\\blender.exe" \\
      --background --factory-startup \\
      --python tools/maps/sion/build_sion_ronquoz_landmarks.py -- \\
      --out-dir assets/kits/sion/landmarks/ronquoz_landmarks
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
REPLACES_CGA_BIDS = [2065, 1925, 2587]

ANCHOR_2065 = (-371.00, 1.81, 689.90)
ANCHOR_1925 = (-467.38, 6.29, 538.76)
ANCHOR_2587 = (-154.94, 4.25, 674.60)


def g2b(p: Sequence[float]) -> Vector:
    return Vector((float(p[0]), -float(p[2]), float(p[1])))


def _save_jpg(arr: np.ndarray, path: Path, quality: int = 84):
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


def _gen_shared_textures(tex_dir: Path) -> dict[str, dict[str, Path]]:
    res = 256
    yy, xx = np.mgrid[0:res, 0:res].astype(np.float32)

    # 1. Precast architectural concrete panel grid
    n1 = _tileable_fbm(res, [(4, 0.35), (16, 0.35), (48, 0.30)], 810)
    conc = np.zeros((res, res, 3), dtype=np.float32)
    conc[..., 0] = 0.67 + 0.055 * (n1 - 0.5)
    conc[..., 1] = 0.66 + 0.055 * (n1 - 0.5)
    conc[..., 2] = 0.63 + 0.050 * (n1 - 0.5)
    hc = n1 * 0.35
    for k in (0, 128):
        conc[:, k:k + 2] *= 0.72
        conc[k:k + 2, :] *= 0.72
        hc[:, k:k + 2] -= 0.45
        hc[k:k + 2, :] -= 0.45
    p_cb, p_cn = tex_dir / "precast_b.jpg", tex_dir / "precast_n.jpg"
    _save_jpg(conc, p_cb, 84)
    _save_jpg(_height_to_normal(hc, 2.0), p_cn, 74)

    # 2. Corrugated silver-aluminum trapezoidal metal cladding (vertical ribs)
    n2 = _tileable_fbm(res, [(4, 0.4), (24, 0.6)], 820)
    rib = 0.5 + 0.5 * np.sin((xx / res) * 32.0 * math.pi)
    rib_sq = np.clip((rib - 0.5) * 2.2 + 0.5, 0.0, 1.0)
    cor = np.zeros((res, res, 3), dtype=np.float32)
    cor[..., 0] = 0.58 + 0.08 * (rib_sq - 0.5) + 0.03 * (n2 - 0.5)
    cor[..., 1] = 0.60 + 0.08 * (rib_sq - 0.5) + 0.03 * (n2 - 0.5)
    cor[..., 2] = 0.63 + 0.08 * (rib_sq - 0.5) + 0.03 * (n2 - 0.5)
    p_mb, p_mn = tex_dir / "corrug_b.jpg", tex_dir / "corrug_n.jpg"
    _save_jpg(cor, p_mb, 84)
    _save_jpg(_height_to_normal(rib_sq * 0.8 + n2 * 0.2, 3.2), p_mn, 76)

    # 3. Ribbed anthracite-slate industrial metal cladding
    anth = np.zeros((res, res, 3), dtype=np.float32)
    anth[..., 0] = 0.17 + 0.04 * (rib_sq - 0.5) + 0.02 * (n2 - 0.5)
    anth[..., 1] = 0.185 + 0.04 * (rib_sq - 0.5) + 0.02 * (n2 - 0.5)
    anth[..., 2] = 0.21 + 0.045 * (rib_sq - 0.5) + 0.02 * (n2 - 0.5)
    p_ab = tex_dir / "anth_corrug_b.jpg"
    _save_jpg(anth, p_ab, 84)

    # 4. Sectional industrial roller door (horizontal slats)
    slat = ((np.arange(res) % 16) < 2).astype(np.float32)
    door = np.zeros((res, res, 3), dtype=np.float32)
    door[..., 0] = 0.34 + 0.025 * (n2 - 0.5)
    door[..., 1] = 0.36 + 0.025 * (n2 - 0.5)
    door[..., 2] = 0.39 + 0.025 * (n2 - 0.5)
    door *= (1.0 - 0.35 * slat[:, None, None])
    p_db, p_dn = tex_dir / "roller_b.jpg", tex_dir / "roller_n.jpg"
    _save_jpg(door, p_db, 82)
    _save_jpg(_height_to_normal(1.0 - slat[:, None] * np.ones((1, res), dtype=np.float32), 2.5), p_dn, 74)

    # 5. Roof membrane gravel
    n3 = _tileable_fbm(res, [(6, 0.3), (24, 0.35), (64, 0.35)], 830)
    roof = np.zeros((res, res, 3), dtype=np.float32)
    roof[..., 0] = 0.26 + 0.06 * (n3 - 0.5)
    roof[..., 1] = 0.265 + 0.06 * (n3 - 0.5)
    roof[..., 2] = 0.27 + 0.06 * (n3 - 0.5)
    p_rb = tex_dir / "roof_b.jpg"
    _save_jpg(roof, p_rb, 80)

    return {
        "precast": {"base": p_cb, "normal": p_cn},
        "corrug": {"base": p_mb, "normal": p_mn},
        "anth_corrug": {"base": p_ab, "normal": p_mn},
        "roller": {"base": p_db, "normal": p_dn},
        "roof": {"base": p_rb},
    }


def _make_mat(name: str, col=(0.5, 0.5, 0.5, 1.0), metallic: float = 0.0, roughness: float = 0.80, tex: dict[str, Path] | None = None):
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
        if "normal" in tex:
            tn = nt.nodes.new("ShaderNodeTexImage")
            tn.image = bpy.data.images.load(str(tex["normal"]))
            tn.image.colorspace_settings.name = "Non-Color"
            tn.image.pack()
            nmap = nt.nodes.new("ShaderNodeNormalMap")
            nmap.inputs["Strength"].default_value = 0.70
            nt.links.new(tn.outputs["Color"], nmap.inputs["Color"])
            nt.links.new(nmap.outputs["Normal"], bsdf.inputs["Normal"])
    mat.use_backface_culling = True
    return mat


class OrientedBuilder:
    """World-space mesh builder using an oriented 2D frame (origin_xz, u_ax, v_ax)."""

    def __init__(self, anchor: tuple[float, float, float], origin_xz: tuple[float, float], u_ax: tuple[float, float], v_ax: tuple[float, float], mats: dict):
        self.anchor = anchor
        self.origin_xz = origin_xz
        self.u_ax = u_ax
        self.v_ax = v_ax
        self.mats = mats
        self.mat_order = list(mats.keys())
        self.mat_idx = {k: i for i, k in enumerate(self.mat_order)}
        self.bm = bmesh.new()
        self.uv_layer = self.bm.loops.layers.uv.new("UVMap")

    def uv_to_world(self, u: float, y: float, v: float) -> tuple[float, float, float]:
        wx = self.origin_xz[0] + u * self.u_ax[0] + v * self.v_ax[0]
        wz = self.origin_xz[1] + u * self.u_ax[1] + v * self.v_ax[1]
        return (wx, y, wz)

    def _to_local(self, pt: tuple[float, float, float]) -> Vector:
        return g2b((pt[0] - self.anchor[0], pt[1] - self.anchor[1], pt[2] - self.anchor[2]))

    def add_quad(self, pts: list[tuple[float, float, float]], mat_key: str, expected_out_world: tuple[float, float, float], uv_scale: float = 0.25):
        verts = [self.bm.verts.new(self._to_local(p)) for p in pts]
        face = self.bm.faces.new(verts)
        face.material_index = self.mat_idx[mat_key]
        face.normal_update()
        exp_b = g2b(expected_out_world).normalized()
        if face.normal.dot(exp_b) < 0.0:
            bmesh.ops.reverse_faces(self.bm, faces=[face])
            face.normal_update()
        # Local edge-aligned UVs for crisp vertical corrugation / horizontal slats
        p0 = verts[0].co
        e1 = (verts[1].co - p0)
        e1_l = max(e1.length, 1e-6)
        e1_n = e1 / e1_l
        e2 = (verts[3].co - p0)
        e2_l = max(e2.length, 1e-6)
        e2_n = e2 / e2_l
        for loop in face.loops:
            d = loop.vert.co - p0
            loop[self.uv_layer].uv = (d.dot(e1_n) * uv_scale, d.dot(e2_n) * uv_scale)
        return face

    def add_box(self, u0: float, u1: float, y0: float, y1: float, v0: float, v1: float, side_mat: str, top_mat: str | None = None, bot_mat: str | None = None, uv_scale: float = 0.25):
        tm = top_mat or side_mat
        bm = bot_mat or side_mat
        p00 = self.uv_to_world(u0, y0, v0)
        p10 = self.uv_to_world(u1, y0, v0)
        p11 = self.uv_to_world(u1, y0, v1)
        p01 = self.uv_to_world(u0, y0, v1)
        q00 = self.uv_to_world(u0, y1, v0)
        q10 = self.uv_to_world(u1, y1, v0)
        q11 = self.uv_to_world(u1, y1, v1)
        q01 = self.uv_to_world(u0, y1, v1)

        # -v face, +v face, -u face, +u face
        self.add_quad([p00, p10, q10, q00], side_mat, (-self.v_ax[0], 0.0, -self.v_ax[1]), uv_scale)
        self.add_quad([p11, p01, q01, q11], side_mat, (self.v_ax[0], 0.0, self.v_ax[1]), uv_scale)
        self.add_quad([p01, p00, q00, q01], side_mat, (-self.u_ax[0], 0.0, -self.u_ax[1]), uv_scale)
        self.add_quad([p10, p11, q11, q10], side_mat, (self.u_ax[0], 0.0, self.u_ax[1]), uv_scale)
        # +y top, -y bottom
        self.add_quad([q00, q10, q11, q01], tm, (0.0, 1.0, 0.0), uv_scale)
        self.add_quad([p00, p01, p11, p10], bm, (0.0, -1.0, 0.0), uv_scale)

    def finalize_and_export(self, name: str, out_glb: Path) -> tuple[int, int]:
        bmesh.ops.remove_doubles(self.bm, verts=self.bm.verts, dist=0.001)
        mesh = bpy.data.meshes.new(name)
        self.bm.to_mesh(mesh)
        self.bm.free()
        for k in self.mat_order:
            mesh.materials.append(self.mats[k])
        tris = sum(max(len(p.vertices) - 2, 1) for p in mesh.polygons)
        obj = bpy.data.objects.new(name, mesh)
        bpy.context.collection.objects.link(obj)
        bpy.ops.object.select_all(action="DESELECT")
        obj.select_set(True)
        bpy.context.view_layer.objects.active = obj
        bpy.ops.export_scene.gltf(
            filepath=str(out_glb),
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
        # Audit doubleSided=false
        data = out_glb.read_bytes()
        jlen, _ = struct.unpack_from("<II", data, 12)
        gltf = json.loads(data[20:20 + jlen].decode("utf-8"))
        for mat in gltf.get("materials", []):
            if mat.get("doubleSided", False):
                raise RuntimeError(f"{out_glb.name}: material {mat.get('name')} has doubleSided=true!")
        return len(data), tris


def verify_dsm_residual(glb_path: Path, anchor: tuple[float, float, float], bbox_xz: tuple[float, float, float, float], y_min_filter: float, cache_dir: Path, label: str, max_median_m: float = 0.80) -> dict:
    idx_dir = cache_dir / "swisssurface3d" / "indexed_pts_v1"
    tile = idx_dir / "swisssurface3d_2022_2593-1119.npz"
    if not tile.exists():
        raise RuntimeError(f"Missing LiDAR tile: {tile}")

    X0, X1, Z0, Z1 = bbox_xz
    RES = 0.5
    NX = int(round((X1 - X0) / RES))
    NZ = int(round((Z1 - Z0) / RES))

    arr = np.load(tile)["c6_xyz"]
    m = (arr[:, 0] >= X0) & (arr[:, 0] < X1) & (arr[:, 2] >= Z0) & (arr[:, 2] < Z1) & (arr[:, 1] >= y_min_filter)
    c6 = arr[m]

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
        if ys.max() < y_min_filter:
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
    print(f"[{label} DSM Check] cells={int(np.sum(valid))}/{int(np.sum(~np.isnan(dsm_c6)))} ({cov*100:.1f}% cov) | median={med:.3f} m | p90={p90:.3f} m | mean={mean:.3f} m")
    if med > max_median_m:
        raise RuntimeError(f"{label} DSM median residual {med:.3f}m > {max_median_m:.2f}m!")
    return {"cells": int(np.sum(valid)), "coverage": cov, "median_m": med, "p90_m": p90, "mean_m": mean}


def _make_common_mats(tex: dict) -> dict:
    return {
        "precast": _make_mat("rq_precast", roughness=0.78, tex=tex["precast"]),
        "corrug": _make_mat("rq_corrug_alum", metallic=0.52, roughness=0.38, tex=tex["corrug"]),
        "anth_corrug": _make_mat("rq_anth_corrug", metallic=0.45, roughness=0.44, tex=tex["anth_corrug"]),
        "roller": _make_mat("rq_roller_door", metallic=0.35, roughness=0.48, tex=tex["roller"]),
        "roof": _make_mat("rq_roof_deck", roughness=0.88, tex=tex["roof"]),
        "dark_steel": _make_mat("rq_dark_steel", col=(0.13, 0.145, 0.165, 1.0), metallic=0.62, roughness=0.38),
        "silver_alum": _make_mat("rq_silver_alum", col=(0.68, 0.70, 0.72, 1.0), metallic=0.72, roughness=0.30),
        "glass": _make_mat("rq_window_glass", col=(0.10, 0.16, 0.21, 1.0), metallic=0.25, roughness=0.09),
        "clerestory": _make_mat("rq_clerestory_poly", col=(0.70, 0.76, 0.80, 1.0), metallic=0.08, roughness=0.28),
        "plinth": _make_mat("rq_concrete_plinth", col=(0.34, 0.34, 0.33, 1.0), roughness=0.86),
        "ochre_band": _make_mat("rq_ochre_accent", col=(0.68, 0.42, 0.16, 1.0), metallic=0.18, roughness=0.48),
        "pv_panel": _make_mat("rq_pv_solar", col=(0.08, 0.12, 0.22, 1.0), metallic=0.35, roughness=0.14),
        "bollard_yel": _make_mat("rq_safety_yellow", col=(0.88, 0.68, 0.10, 1.0), metallic=0.20, roughness=0.40),
    }


def build_2065(tex: dict, out_glb: Path) -> tuple[int, int]:
    """bid=2065: 5-story Ronquoz commercial/industrial precast block (21.55m) + stepped South canopy (3.75m)."""
    bpy.ops.wm.read_factory_settings(use_empty=True)
    mats = _make_common_mats(tex)
    # Axis-aligned footprint: x in [-379.15, -362.75] (W=16.4m), z in [675.80, 697.90] (D=22.1m)
    b = OrientedBuilder(ANCHOR_2065, (-370.95, 686.85), (1.0, 0.0), (0.0, 1.0), mats)
    hw, hd = 8.20, 11.05
    y_bot = -2.00
    y_gf = 5.40
    y_top = 21.55

    # Ground-floor dark concrete plinth + upper precast concrete main mass
    b.add_box(-hw, hw, y_bot, y_gf, -hd, hd, "plinth", "roof", "plinth")
    b.add_box(-hw, hw, y_gf, y_top, -hd, hd, "precast", "roof", "plinth", uv_scale=0.16)
    # Dark-anthracite perimeter parapet coping rim
    b.add_box(-hw - 0.14, hw + 0.14, y_top - 0.10, y_top + 0.36, -hd - 0.14, -hd + 0.30, "dark_steel")
    b.add_box(-hw - 0.14, hw + 0.14, y_top - 0.10, y_top + 0.36, hd - 0.30, hd + 0.14, "dark_steel")
    b.add_box(-hw - 0.14, -hw + 0.30, y_top - 0.10, y_top + 0.36, -hd + 0.30, hd - 0.30, "dark_steel")
    b.add_box(hw - 0.30, hw + 0.14, y_top - 0.10, y_top + 0.36, -hd + 0.30, hd - 0.30, "dark_steel")

    # 5 stories of recessed aluminum ribbon windows + horizontal brise-soleil louvers on ALL 4 sides
    for fy in (6.2, 9.2, 12.2, 15.2, 18.2):
        # Continuous horizontal aluminum sun-louver cornice band above each ribbon
        b.add_box(-hw - 0.28, hw + 0.28, fy + 1.80, fy + 1.94, -hd - 0.28, hd + 0.28, "silver_alum")
        # East & West facades (along Z)
        for sx in (-1.0, 1.0):
            x_face = sx * hw
            x_in = x_face - sx * 0.04
            x_gl = x_face + sx * 0.05
            x_fr = x_face + sx * 0.12
            b.add_box(min(x_in, x_gl), max(x_in, x_gl), fy, fy + 1.72, -hd + 0.90, hd - 0.90, "glass")
            b.add_box(min(x_in, x_fr), max(x_in, x_fr), fy - 0.08, fy + 0.06, -hd + 0.85, hd - 0.85, "dark_steel")
            b.add_box(min(x_in, x_fr), max(x_in, x_fr), fy + 1.66, fy + 1.78, -hd + 0.85, hd - 0.85, "dark_steel")
            for mz in np.linspace(-hd + 0.90, hd - 0.90, 9):
                b.add_box(min(x_in, x_fr), max(x_in, x_fr), fy, fy + 1.72, mz - 0.06, mz + 0.06, "dark_steel")
        # North & South facades (along X)
        for sz in (-1.0, 1.0):
            z_face = sz * hd
            z_in = z_face - sz * 0.04
            z_gl = z_face + sz * 0.05
            z_fr = z_face + sz * 0.12
            b.add_box(-hw + 0.90, hw - 0.90, fy, fy + 1.72, min(z_in, z_gl), max(z_in, z_gl), "glass")
            b.add_box(-hw + 0.85, hw - 0.85, fy - 0.08, fy + 0.06, min(z_in, z_fr), max(z_in, z_fr), "dark_steel")
            b.add_box(-hw + 0.85, hw - 0.85, fy + 1.66, fy + 1.78, min(z_in, z_fr), max(z_in, z_fr), "dark_steel")
            for mx in np.linspace(-hw + 0.90, hw - 0.90, 7):
                b.add_box(mx - 0.06, mx + 0.06, fy, fy + 1.72, min(z_in, z_fr), max(z_in, z_fr), "dark_steel")

    # Ground-floor showroom glazing on North & East + recessed loading door on West
    b.add_box(-hw + 1.2, hw - 1.2, 2.0, 4.9, -hd - 0.08, -hd + 0.04, "glass")
    b.add_box(hw - 0.04, hw + 0.08, 2.0, 4.9, -hd + 1.5, hd - 1.5, "glass")
    b.add_box(-hw - 0.10, -hw + 0.04, 1.8, 4.8, -3.0, 3.0, "roller")

    # Stepped South entry/loading canopy (z = 697.9..704.0 -> v in [11.05, 17.15], y = 3.75m matching LiDAR 3.72m!)
    b.add_box(-hw + 0.4, hw - 0.4, 3.35, 3.75, hd, hd + 6.10, "dark_steel", "roof", "dark_steel")
    for cx in (-hw + 1.0, 0.0, hw - 1.0):
        b.add_box(cx - 0.22, cx + 0.22, y_bot, 3.40, hd + 5.40, hd + 5.84, "dark_steel")
    # Glass entry vestibule under canopy
    b.add_box(-3.6, 3.6, y_bot, 3.40, hd, hd + 2.8, "glass")

    # Rooftop HVAC chiller & stairhead access penthouse
    b.add_box(-3.5, 3.5, y_top, y_top + 1.45, -4.5, 1.5, "anth_corrug", "roof")
    b.add_box(-5.5, -1.5, y_top, y_top + 0.85, 3.5, 7.5, "silver_alum")

    return b.finalize_and_export("RonquozCommercialBlock2065", out_glb)


def build_1925(tex: dict, out_glb: Path) -> tuple[int, int]:
    """bid=1925: 79.8m x 12.4m SBB railside freight & logistics hall (y = 15.58m matching dsm_05m 15.58m)."""
    bpy.ops.wm.read_factory_settings(use_empty=True)
    mats = _make_common_mats(tex)
    u_ax = (-0.9634, 0.2681)
    v_ax = (-0.2681, -0.9634)
    b = OrientedBuilder(ANCHOR_1925, (ANCHOR_1925[0], ANCHOR_1925[2]), u_ax, v_ax, mats)
    hu, hv = 40.10, 6.25
    y_bot = 3.00
    y_dado = 7.60
    y_top = 15.58

    # Lower concrete crash dado + upper corrugated aluminum hall mass (encloses 8.73m RCGA slab 100%!)
    b.add_box(-hu, hu, y_bot, y_dado, -hv, hv, "plinth", "roof", "plinth")
    b.add_box(-hu, hu, y_dado, y_top, -hv, hv, "corrug", "roof", "plinth", uv_scale=0.22)
    # Crisp dark-anthracite perimeter fascia & parapet cap
    b.add_box(-hu - 0.16, hu + 0.16, y_top - 0.65, y_top + 0.12, -hv - 0.16, -hv + 0.24, "dark_steel")
    b.add_box(-hu - 0.16, hu + 0.16, y_top - 0.65, y_top + 0.12, hv - 0.24, hv + 0.16, "dark_steel")
    b.add_box(-hu - 0.16, -hu + 0.24, y_top - 0.65, y_top + 0.12, -hv + 0.24, hv - 0.24, "dark_steel")
    b.add_box(hu - 0.24, hu + 0.16, y_top - 0.65, y_top + 0.12, -hv + 0.24, hv - 0.24, "dark_steel")

    # Continuous upper translucent polycarbonate clerestory daylight ribbon on both long facades
    for sv in (-1.0, 1.0):
        vf = sv * hv
        b.add_box(-hu + 1.5, hu - 1.5, 13.10, 14.55, min(vf, vf + sv * 0.08), max(vf, vf + sv * 0.08), "clerestory")
        b.add_box(-hu + 1.4, hu - 1.4, 13.00, 13.12, min(vf, vf + sv * 0.14), max(vf, vf + sv * 0.14), "dark_steel")
        b.add_box(-hu + 1.4, hu - 1.4, 14.52, 14.66, min(vf, vf + sv * 0.14), max(vf, vf + sv * 0.14), "dark_steel")

    # External vertical structural steel pilasters every ~6.5m along both long facades
    for pu in np.linspace(-hu + 1.2, hu - 1.2, 13):
        b.add_box(pu - 0.18, pu + 0.18, y_bot, y_top, -hv - 0.16, -hv + 0.05, "dark_steel")
        b.add_box(pu - 0.18, pu + 0.18, y_bot, y_top, hv - 0.05, hv + 0.16, "dark_steel")

    # 7 recessed sectional loading-bay roller doors + steel rain hoods + yellow safety bollards along South (-v) face
    for du in np.linspace(-30.0, 30.0, 7):
        b.add_box(du - 2.1, du + 2.1, 6.25, 10.65, -hv - 0.10, -hv + 0.04, "roller")
        b.add_box(du - 2.4, du + 2.4, 10.65, 10.95, -hv - 1.45, -hv + 0.04, "dark_steel")
        for bu in (du - 2.35, du + 2.35):
            b.add_box(bu - 0.12, bu + 0.12, 6.0, 7.25, -hv - 0.55, -hv - 0.31, "bollard_yel")

    # Rooftop standing-seam ridge daylight monitors (4 monitors)
    for su in (-24.0, -8.0, 8.0, 24.0):
        b.add_box(su - 5.5, su + 5.5, y_top, y_top + 0.62, -2.0, 2.0, "clerestory", "silver_alum")

    return b.finalize_and_export("RonquozFreightHall1925", out_glb)


def build_2587(tex: dict, out_glb: Path) -> tuple[int, int]:
    """bid=2587: 56.6m x 15.6m Ronquoz central logistics warehouse (y = 12.98m matching dsm_05m 12.97m)."""
    bpy.ops.wm.read_factory_settings(use_empty=True)
    mats = _make_common_mats(tex)
    u_ax = (-0.9755, 0.2198)
    v_ax = (-0.2198, -0.9755)
    b = OrientedBuilder(ANCHOR_2587, (ANCHOR_2587[0], ANCHOR_2587[2]), u_ax, v_ax, mats)
    hu, hv = 28.50, 7.90
    y_bot = 1.00
    y_dado = 6.20
    y_top = 12.98

    # Precast concrete dado + ribbed anthracite industrial metal upper hall (encloses 7.31m RCGA slab 100%!)
    b.add_box(-hu, hu, y_bot, y_dado, -hv, hv, "precast", "roof", "plinth", uv_scale=0.18)
    b.add_box(-hu, hu, y_dado, y_top, -hv, hv, "anth_corrug", "roof", "plinth", uv_scale=0.22)
    # Warm Valais ochre architectural fascia accent stripe below roof coping
    b.add_box(-hu - 0.12, hu + 0.12, y_top - 1.15, y_top - 0.45, -hv - 0.12, hv + 0.12, "ochre_band")
    # Silver aluminum roof parapet coping
    b.add_box(-hu - 0.18, hu + 0.18, y_top - 0.12, y_top + 0.15, -hv - 0.18, -hv + 0.25, "silver_alum")
    b.add_box(-hu - 0.18, hu + 0.18, y_top - 0.12, y_top + 0.15, hv - 0.25, hv + 0.18, "silver_alum")
    b.add_box(-hu - 0.18, -hu + 0.25, y_top - 0.12, y_top + 0.15, -hv + 0.25, hv - 0.25, "silver_alum")
    b.add_box(hu - 0.25, hu + 0.18, y_top - 0.12, y_top + 0.15, -hv + 0.25, hv - 0.25, "silver_alum")

    # 5 recessed truck loading bays + cantilevered steel awning along South (-v) face
    b.add_box(-22.0, 22.0, 8.60, 8.95, -hv - 2.10, -hv + 0.05, "dark_steel")
    for du in (-18.0, -9.0, 0.0, 9.0, 18.0):
        b.add_box(du - 2.0, du + 2.0, 4.20, 8.45, -hv - 0.10, -hv + 0.04, "roller")
        for bu in (du - 2.25, du + 2.25):
            b.add_box(bu - 0.12, bu + 0.12, 4.0, 5.25, -hv - 0.55, -hv - 0.31, "bollard_yel")

    # 2-story recessed office ribbon windows on East end (-u face) + North clerestory windows
    for oy in (6.8, 9.6):
        b.add_box(-hu - 0.08, -hu + 0.04, oy, oy + 1.55, -hv + 1.5, hv - 1.5, "glass")
        b.add_box(-hu - 0.14, -hu + 0.04, oy - 0.08, oy + 0.04, -hv + 1.4, hv - 1.4, "silver_alum")
    b.add_box(-hu + 2.5, hu - 2.5, 10.1, 11.4, hv - 0.04, hv + 0.08, "clerestory")

    # Rooftop photovoltaic solar array rows (3 rows x 6 panels) + HVAC units
    for rv in (-4.2, 0.0, 4.2):
        for ru in np.linspace(-20.0, 20.0, 6):
            b.add_box(ru - 2.8, ru + 2.8, y_top + 0.05, y_top + 0.28, rv - 1.2, rv + 1.2, "silver_alum", "pv_panel")

    return b.finalize_and_export("RonquozLogisticsHall2587", out_glb)


def main():
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else []
    ap = argparse.ArgumentParser(description="Build 3 unseen Ronquoz industrial landmarks (bids [2065, 1925, 2587]).")
    ap.add_argument("--out-dir", type=Path, default=REPO_ROOT / "assets" / "kits" / "sion" / "landmarks" / "ronquoz_landmarks")
    ap.add_argument("--cache-dir", type=Path, default=Path(os.environ.get("TEMP", "/tmp")) / "sion-cache")
    ap.add_argument("--skip-dsm-check", action="store_true")
    args = ap.parse_args(argv)

    args.out_dir.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="sion_ronquoz_") as td:
        tex = _gen_shared_textures(Path(td))
        p2065 = args.out_dir / "ronquoz_commercial_block_2065.glb"
        p1925 = args.out_dir / "ronquoz_freight_hall_1925.glb"
        p2587 = args.out_dir / "ronquoz_logistics_hall_2587.glb"

        b2065, t2065 = build_2065(tex, p2065)
        b1925, t1925 = build_1925(tex, p1925)
        b2587, t2587 = build_2587(tex, p2587)
        print(f"Exported {p2065.name}: {b2065:,} B, {t2065:,} tris")
        print(f"Exported {p1925.name}: {b1925:,} B, {t1925:,} tris")
        print(f"Exported {p2587.name}: {b2587:,} B, {t2587:,} tris")

        dsm = {}
        if not args.skip_dsm_check:
            dsm["bid_2065"] = verify_dsm_residual(p2065, ANCHOR_2065, (-380.0, -362.0, 675.0, 705.0), 3.0, args.cache_dir, "Ronquoz 2065")
            dsm["bid_1925"] = verify_dsm_residual(p1925, ANCHOR_1925, (-505.0, -424.0, 520.0, 556.0), 11.0, args.cache_dir, "Ronquoz 1925")
            dsm["bid_2587"] = verify_dsm_residual(p2587, ANCHOR_2587, (-186.0, -125.0, 657.0, 688.0), 9.0, args.cache_dir, "Ronquoz 2587")

        placements = {
            "version": 1,
            "landmark": "sion_ronquoz_landmarks",
            "kit": "landmarks/ronquoz_landmarks",
            "coordinate_space": "sion_gltf_yup_meters",
            "reference": "swisstopo swissSURFACE3D 0.5m LiDAR DSM + scan_city_anomalies.py (EXTREME_ROOF_SPAN bid=2065; under-height Flugdach bids=1925,2587)",
            "replaces_cga_bids": REPLACES_CGA_BIDS,
            "replaces_notes": "Suppress RCGA bid=2065 (EXTREME_ROOF_SPAN 17.94m), bid=1925 (8.73m vs 15.58m LiDAR), and bid=2587 (7.31m vs 12.97m LiDAR) across unseen Ronquoz industrial corridor.",
            "dsm_05m_audit": dsm,
            "total_bytes": b2065 + b1925 + b2587,
            "total_tris": t2065 + t1925 + t2587,
            "placements": [
                {
                    "kit": "landmarks/ronquoz_landmarks",
                    "asset": "ronquoz_commercial_block_2065",
                    "glb": "ronquoz_commercial_block_2065.glb",
                    "x": ANCHOR_2065[0], "y": ANCHOR_2065[1], "z": ANCHOR_2065[2],
                    "yOffset": 0.0, "yaw_deg": 0.0, "yawDeg": 0.0, "scale": 1.0,
                    "alignToSlope": False, "cullDistM": 2200.0, "shadow": True,
                    "note": "Ronquoz commercial/industrial precast block (replaces bid=2065, fixes EXTREME_ROOF_SPAN 17.94m)",
                },
                {
                    "kit": "landmarks/ronquoz_landmarks",
                    "asset": "ronquoz_freight_hall_1925",
                    "glb": "ronquoz_freight_hall_1925.glb",
                    "x": ANCHOR_1925[0], "y": ANCHOR_1925[1], "z": ANCHOR_1925[2],
                    "yOffset": 0.0, "yaw_deg": 0.0, "yawDeg": 0.0, "scale": 1.0,
                    "alignToSlope": False, "cullDistM": 2200.0, "shadow": True,
                    "note": "Ronquoz West SBB railside freight hall (replaces bid=1925, fixes 6.85m LiDAR under-height)",
                },
                {
                    "kit": "landmarks/ronquoz_landmarks",
                    "asset": "ronquoz_logistics_hall_2587",
                    "glb": "ronquoz_logistics_hall_2587.glb",
                    "x": ANCHOR_2587[0], "y": ANCHOR_2587[1], "z": ANCHOR_2587[2],
                    "yOffset": 0.0, "yaw_deg": 0.0, "yawDeg": 0.0, "scale": 1.0,
                    "alignToSlope": False, "cullDistM": 2200.0, "shadow": True,
                    "note": "Ronquoz central logistics warehouse (replaces bid=2587, fixes 5.66m LiDAR under-height)",
                },
            ],
        }
        (args.out_dir / "placements.json").write_text(json.dumps(placements, indent=2), encoding="utf-8")
        print(f"Wrote {args.out_dir / 'placements.json'}")


if __name__ == "__main__":
    main()
