#!/usr/bin/env python3
"""
Offline 12-Species High-Poly Valais Foliage .clod Baker (Cycle 2).

Generates 12 genuine high-poly Valais tree/scrub species (35K-55K real
3D leaf/needle/branch triangles each with clean unclipped botanical UVs for
close-range alpha-scissored leaf/needle breakup & furrowed bark) in
canonical local bounds [-10,-1,-10]..[+10,+20,+10], writes temporary .rfol
meshes + manifest, and invokes clod_bake.exe --foliage-pack to emit:
  - assets/maps/sion/foliage_species.clod
  - assets/maps/sion/foliage_species_meta.json
"""

from __future__ import annotations

import argparse
import json
import math
import struct
import subprocess
import tempfile
import time
from pathlib import Path

import numpy as np


# InputVertex layout (44 bytes, matches tools/clod_bake/clod_bake.cpp):
#   float pos[3], float normal[3], float uv[2], uint8 attr[4],
#   uint32 buildingId, uint16 packedRoofRgb555, uint16 reserved
INPUT_VERTEX_DTYPE = np.dtype([
    ("pos", "<f4", (3,)),
    ("normal", "<f4", (3,)),
    ("uv", "<f4", (2,)),
    ("attr", "u1", (4,)),
    ("buildingId", "<u4"),
    ("packedRoofRgb555", "<u2"),
    ("reserved", "<u2"),
])
assert INPUT_VERTEX_DTYPE.itemsize == 44


class MeshBuilder:
    """Fast numpy-backed mesh accumulator for bark (isLeaf=0) and opaque foliage (isLeaf=1)."""

    def __init__(self) -> None:
        self._pos: list[np.ndarray] = []
        self._nrm: list[np.ndarray] = []
        self._uv: list[np.ndarray] = []
        self._attr: list[np.ndarray] = []
        self._idx: list[np.ndarray] = []
        self._vert_count = 0

    def add_chunk(
        self,
        pos: np.ndarray,
        nrm: np.ndarray,
        uv: np.ndarray,
        attr: np.ndarray,
        idx: np.ndarray,
    ) -> None:
        n = pos.shape[0]
        if n == 0 or idx.size == 0:
            return
        self._pos.append(pos.astype(np.float32, copy=False))
        self._nrm.append(nrm.astype(np.float32, copy=False))
        self._uv.append(uv.astype(np.float32, copy=False))
        self._attr.append(attr.astype(np.uint8, copy=False))
        self._idx.append(idx.astype(np.uint32, copy=False) + np.uint32(self._vert_count))
        self._vert_count += n

    def add_tube(
        self,
        pts: np.ndarray,
        radii: np.ndarray,
        sides: int,
        flex_vals: np.ndarray,
        ao_vals: np.ndarray,
        jitter_byte: int,
    ) -> None:
        """Append a tapered tubular branch along polyline pts (K,3) with radii (K,)."""
        k = pts.shape[0]
        if k < 2:
            return
        tangents = np.zeros_like(pts)
        tangents[0] = pts[1] - pts[0]
        tangents[-1] = pts[-1] - pts[-2]
        if k > 2:
            tangents[1:-1] = pts[2:] - pts[:-2]
        t_lens = np.linalg.norm(tangents, axis=1, keepdims=True)
        tangents = np.where(t_lens > 1e-6, tangents / np.maximum(t_lens, 1e-6), np.array([[0.0, 1.0, 0.0]], dtype=np.float32))

        # Parallel-transport frame along polyline
        frames_u = np.zeros_like(pts)
        frames_v = np.zeros_like(pts)
        t0 = tangents[0]
        ref = np.array([1.0, 0.0, 0.0], dtype=np.float32) if abs(t0[0]) < 0.85 else np.array([0.0, 0.0, 1.0], dtype=np.float32)
        u0 = np.cross(t0, ref)
        u0 /= max(float(np.linalg.norm(u0)), 1e-6)
        v0 = np.cross(t0, u0)
        frames_u[0] = u0
        frames_v[0] = v0
        for i in range(1, k):
            ti = tangents[i]
            ui = frames_u[i - 1] - ti * float(np.dot(frames_u[i - 1], ti))
            ul = float(np.linalg.norm(ui))
            if ul < 1e-5:
                r2 = np.array([1.0, 0.0, 0.0], dtype=np.float32) if abs(ti[0]) < 0.85 else np.array([0.0, 0.0, 1.0], dtype=np.float32)
                ui = np.cross(ti, r2)
                ul = float(np.linalg.norm(ui))
            ui /= max(ul, 1e-6)
            frames_u[i] = ui
            frames_v[i] = np.cross(ti, ui)

        angles = np.linspace(0.0, math.tau, sides + 1, endpoint=True, dtype=np.float32)
        angles[-1] = angles[0]
        ca = np.cos(angles)[None, :, None]  # (1, S+1, 1)
        sa = np.sin(angles)[None, :, None]

        ring_dir = frames_u[:, None, :] * ca + frames_v[:, None, :] * sa  # (K, S+1, 3)
        # Subtle organic trunk root-buttress fluting concentrated at the root flare (zero mid-trunk helical ribs)
        if sides >= 7 and k >= 4:
            t_along = np.linspace(0.0, 1.0, k, dtype=np.float32)[:, None]
            flute_phase = float(jitter_byte) * 0.07
            flute = 1.0 + (0.09 * np.exp(-t_along * 4.5) + 0.01) * np.cos(angles[None, :] * 3.0 + flute_phase + t_along * 0.8)
            eff_r = radii[:, None] * flute
        else:
            eff_r = radii[:, None]
        pos = pts[:, None, :] + ring_dir * eff_r[:, :, None]
        nrm = ring_dir

        u_vals = np.linspace(0.0, 1.0, sides + 1, endpoint=True, dtype=np.float32)
        u_coord = np.broadcast_to(u_vals[None, :], (k, sides + 1))
        seg_d = np.zeros(k, dtype=np.float32)
        seg_d[1:] = np.cumsum(np.linalg.norm(pts[1:] - pts[:-1], axis=1))
        v_coord = np.broadcast_to((seg_d * 0.5)[:, None], (k, sides + 1))
        uv = np.stack([u_coord, v_coord], axis=-1)

        attr = np.zeros((k, sides + 1, 4), dtype=np.uint8)
        attr[..., 0] = np.clip(np.round(ao_vals[:, None] * 255.0), 30, 255).astype(np.uint8)
        bark_grad = np.clip(np.round((pts[:, 1] / 14.0) * 120.0), 0, 127).astype(np.uint8)
        attr[..., 1] = bark_grad[:, None]
        attr[..., 2] = np.clip(np.round(flex_vals[:, None] * 255.0), 0, 255).astype(np.uint8)
        attr[..., 3] = np.uint8(jitter_byte)

        # Indices for tube quads (CCW outward) with explicit u=1.0 seam vertex (no UV wrap-backwards artifact)
        stride = sides + 1
        r_idx = np.arange(k - 1, dtype=np.uint32)[:, None]
        s_idx = np.arange(sides, dtype=np.uint32)[None, :]
        s_next = s_idx + 1
        a = r_idx * stride + s_idx
        b = r_idx * stride + s_next
        c = (r_idx + 1) * stride + s_next
        d = (r_idx + 1) * stride + s_idx
        tris = np.stack([a, b, c, a, c, d], axis=-1).reshape(-1)

        self.add_chunk(
            pos.reshape(-1, 3),
            nrm.reshape(-1, 3),
            uv.reshape(-1, 2),
            attr.reshape(-1, 4),
            tris,
        )

    def add_leaf_clusters(
        self,
        centers: np.ndarray,
        scales: np.ndarray,
        rot_axes: np.ndarray,
        rot_angles: np.ndarray,
        ao_vals: np.ndarray,
        flex_vals: np.ndarray,
        jitter_bytes: np.ndarray,
        crown_center: np.ndarray,
        style: str = "broadleaf",
    ) -> None:
        """
        Vectorized batch placement of N genuine 3D opaque 4-triangle leaf/needle clusters
        (5 or 6 vertices, 4 triangles = 12 indices per cluster). ZERO alpha-test cards!
        """
        n = centers.shape[0]
        if n == 0:
            return

        if style == "needle_tuft":
            # 3D pine/cedar/cypress needle fan-pad: 7-vert, 6-tri cupped radial tuft (clean unclipped UVs for fine needle breakup)
            base_v = np.array([
                [0.00, -0.02, 0.00],   # 0 center hub
                [0.56, 0.14, 0.16],    # 1 E
                [0.22, 0.24, 0.54],    # 2 NE
                [-0.34, 0.20, 0.46],   # 3 NW
                [-0.56, 0.12, -0.14],  # 4 W
                [-0.18, 0.08, -0.56],  # 5 S
                [0.40, 0.06, -0.40],   # 6 SE
            ], dtype=np.float32)
            base_t = np.array([
                [0, 1, 2],
                [0, 2, 3],
                [0, 3, 4],
                [0, 4, 5],
                [0, 5, 6],
                [0, 6, 1],
            ], dtype=np.uint32)
            tip_grad = np.array([134, 238, 252, 248, 235, 228, 232], dtype=np.float32)
            local_ao = np.array([0.70, 0.98, 1.04, 1.02, 0.96, 0.90, 0.92], dtype=np.float32)
            uv_base = np.stack([
                np.clip(0.5 + base_v[:, 0] * 0.80, 0.04, 0.96),
                np.clip(0.5 + base_v[:, 2] * 0.80, 0.04, 0.96),
            ], axis=-1)
        elif style == "spruce_whorl":
            # Drooping 3D spruce needle-whorl sprig: 7 verts, 6 tris
            base_v = np.array([
                [0.00, 0.14, -0.36],   # 0 base stem
                [0.48, -0.02, 0.04],   # 1 right-mid
                [-0.48, -0.02, 0.04],  # 2 left-mid
                [0.00, 0.28, 0.08],    # 3 upper ridge
                [0.34, -0.14, 0.42],   # 4 right-tip
                [-0.34, -0.14, 0.42],  # 5 left-tip
                [0.00, -0.22, 0.62],   # 6 drooping apex
            ], dtype=np.float32)
            base_t = np.array([
                [0, 1, 3],
                [0, 3, 2],
                [3, 1, 4],
                [3, 5, 2],
                [3, 4, 6],
                [3, 6, 5],
            ], dtype=np.uint32)
            tip_grad = np.array([130, 218, 218, 210, 242, 242, 255], dtype=np.float32)
            local_ao = np.array([0.66, 0.94, 0.94, 1.02, 1.00, 1.00, 1.05], dtype=np.float32)
            uv_base = np.stack([
                np.clip(0.5 + base_v[:, 0] * 0.92, 0.04, 0.96),
                np.clip(0.42 + base_v[:, 2] * 0.82, 0.04, 0.96),
            ], axis=-1)
        elif style == "willow_curtain":
            # Pendulous weeping-willow lanceolate frond curtain: 7 verts, 6 tris (vertical hanging strip)
            base_v = np.array([
                [0.00, 0.56, 0.00],    # 0 top stem anchor
                [0.30, 0.22, 0.10],    # 1 upper-right
                [-0.30, 0.22, -0.08],  # 2 upper-left
                [0.02, 0.00, 0.14],    # 3 mid-spine camber
                [0.26, -0.32, 0.08],   # 4 lower-right
                [-0.26, -0.32, -0.06], # 5 lower-left
                [0.00, -0.64, 0.02],   # 6 pendulous tip
            ], dtype=np.float32)
            base_t = np.array([
                [0, 1, 3],
                [0, 3, 2],
                [3, 1, 4],
                [3, 5, 2],
                [3, 4, 6],
                [3, 6, 5],
            ], dtype=np.uint32)
            tip_grad = np.array([140, 212, 212, 224, 242, 242, 255], dtype=np.float32)
            local_ao = np.array([0.74, 0.94, 0.94, 1.00, 1.02, 1.02, 1.06], dtype=np.float32)
            uv_base = np.stack([
                np.clip(0.5 + base_v[:, 0] * 1.45, 0.04, 0.96),
                np.clip(0.5 - base_v[:, 1] * 0.72, 0.04, 0.96),
            ], axis=-1)
        elif style == "scrub":
            # Rugged jagged xeric scrub sprig: 7 verts, 6 tris
            base_v = np.array([
                [0.00, -0.04, 0.00],
                [0.50, 0.20, 0.18],
                [0.10, 0.34, 0.44],
                [-0.46, 0.18, 0.22],
                [-0.42, -0.04, -0.32],
                [0.08, 0.26, -0.44],
                [0.42, 0.04, -0.28],
            ], dtype=np.float32)
            base_t = np.array([
                [0, 1, 2],
                [0, 2, 3],
                [0, 3, 4],
                [0, 4, 5],
                [0, 5, 6],
                [0, 6, 1],
            ], dtype=np.uint32)
            tip_grad = np.array([132, 240, 255, 236, 222, 248, 230], dtype=np.float32)
            local_ao = np.array([0.68, 0.98, 1.05, 0.96, 0.86, 1.02, 0.92], dtype=np.float32)
            uv_base = np.stack([
                np.clip(0.5 + base_v[:, 0] * 0.86, 0.04, 0.96),
                np.clip(0.5 + base_v[:, 2] * 0.86, 0.04, 0.96),
            ], axis=-1)
        else:
            # Broadleaf cupped 7-vert, 6-tri lobed-leaf botanical rosette (zero flat chord triangles!)
            base_v = np.array([
                [0.00, -0.04, 0.00],   # 0 petiole hub
                [0.52, 0.16, 0.16],    # 1 right lobe
                [0.16, 0.26, 0.52],    # 2 front-right tip
                [-0.30, 0.22, 0.44],   # 3 front-left tip
                [-0.52, 0.14, -0.10],  # 4 left lobe
                [-0.22, 0.08, -0.50],  # 5 back-left lobe
                [0.34, 0.10, -0.42],   # 6 back-right lobe
            ], dtype=np.float32)
            base_t = np.array([
                [0, 1, 2],
                [0, 2, 3],
                [0, 3, 4],
                [0, 4, 5],
                [0, 5, 6],
                [0, 6, 1],
            ], dtype=np.uint32)
            tip_grad = np.array([130, 234, 255, 248, 230, 218, 224], dtype=np.float32)
            local_ao = np.array([0.72, 0.98, 1.05, 1.02, 0.96, 0.88, 0.92], dtype=np.float32)
            uv_base = np.stack([
                np.clip(0.5 + base_v[:, 0] * 0.82, 0.04, 0.96),
                np.clip(0.5 + base_v[:, 2] * 0.82, 0.04, 0.96),
            ], axis=-1)

        v_per = base_v.shape[0]
        # Rodrigues rotation matrices (N, 3, 3)
        ax = rot_axes / np.maximum(np.linalg.norm(rot_axes, axis=1, keepdims=True), 1e-6)
        c = np.cos(rot_angles)[:, None, None]
        s = np.sin(rot_angles)[:, None, None]
        kx, ky, kz = ax[:, 0], ax[:, 1], ax[:, 2]
        K = np.zeros((n, 3, 3), dtype=np.float32)
        K[:, 0, 1] = -kz
        K[:, 0, 2] = ky
        K[:, 1, 0] = kz
        K[:, 1, 2] = -kx
        K[:, 2, 0] = -ky
        K[:, 2, 1] = kx
        I = np.eye(3, dtype=np.float32)[None, :, :]
        R = I + s * K + (1.0 - c) * (K @ K)

        # Transform vertices: (N, V, 3)
        scaled_v = base_v[None, :, :] * scales[:, None, None]
        world_v = np.einsum("nij,nvj->nvi", R, scaled_v) + centers[:, None, :]

        # Compute face-averaged normals + 38% outward crown-radial blend for lush organic lighting
        v0 = world_v[:, base_t[:, 0], :]
        v1 = world_v[:, base_t[:, 1], :]
        v2 = world_v[:, base_t[:, 2], :]
        fn = np.cross(v1 - v0, v2 - v0)
        fn_len = np.linalg.norm(fn, axis=-1, keepdims=True)
        fn = fn / np.maximum(fn_len, 1e-6)

        v_nrm = np.zeros_like(world_v)
        for ti in range(base_t.shape[0]):
            for corner in range(3):
                v_nrm[:, base_t[ti, corner], :] += fn[:, ti, :]
        vn_len = np.linalg.norm(v_nrm, axis=-1, keepdims=True)
        v_nrm = np.where(vn_len > 1e-6, v_nrm / np.maximum(vn_len, 1e-6), np.array([[[0.0, 1.0, 0.0]]], dtype=np.float32))

        rad_dir = world_v - crown_center[None, None, :]
        rad_dir[..., 1] *= 1.15
        rad_len = np.linalg.norm(rad_dir, axis=-1, keepdims=True)
        rad_dir = rad_dir / np.maximum(rad_len, 1e-6)
        # 55% outward crown-radial normal blend so sunlit crown tops separate cleanly from shadowed undersides
        blended_nrm = v_nrm * 0.45 + rad_dir * 0.55
        blended_nrm /= np.maximum(np.linalg.norm(blended_nrm, axis=-1, keepdims=True), 1e-6)

        uv = np.broadcast_to(uv_base[None, :, :], (n, v_per, 2)).copy()

        attr = np.zeros((n, v_per, 4), dtype=np.uint8)
        ao_mat = np.clip(ao_vals[:, None] * local_ao[None, :], 0.12, 1.0)
        attr[..., 0] = np.clip(np.round(ao_mat * 255.0), 30, 255).astype(np.uint8)
        attr[..., 1] = np.broadcast_to(tip_grad.astype(np.uint8)[None, :], (n, v_per))
        flex_mat = np.clip(flex_vals[:, None] * np.linspace(0.85, 1.0, v_per, dtype=np.float32)[None, :], 0.0, 1.0)
        attr[..., 2] = np.clip(np.round(flex_mat * 255.0), 0, 255).astype(np.uint8)
        attr[..., 3] = np.broadcast_to(jitter_bytes[:, None], (n, v_per))

        offsets = (np.arange(n, dtype=np.uint32) * np.uint32(v_per))[:, None, None]
        tris = (base_t[None, :, :] + offsets).reshape(-1)

        self.add_chunk(
            world_v.reshape(-1, 3),
            blended_nrm.reshape(-1, 3),
            uv.reshape(-1, 2),
            attr.reshape(-1, 4),
            tris,
        )

    def build_rfol_bytes(self, is_leaf: bool) -> tuple[bytes, int, int]:
        pos = np.concatenate(self._pos, axis=0)
        nrm = np.concatenate(self._nrm, axis=0)
        uv = np.concatenate(self._uv, axis=0)
        attr = np.concatenate(self._attr, axis=0)
        idx = np.concatenate(self._idx, axis=0)

        verts = np.zeros(pos.shape[0], dtype=INPUT_VERTEX_DTYPE)
        verts["pos"] = pos
        verts["normal"] = nrm
        verts["uv"] = uv
        verts["attr"] = attr

        hdr = struct.pack("<IIB", pos.shape[0], idx.shape[0], 1 if is_leaf else 0)
        return hdr + verts.tobytes() + idx.astype("<u4").tobytes(), int(pos.shape[0]), int(idx.shape[0] // 3)


def make_curved_branch(
    rng: np.random.Generator,
    p0: np.ndarray,
    direction: np.ndarray,
    length: float,
    r0: float,
    r1: float,
    segs: int,
    gnarl: float,
    droop: float = 0.0,
) -> tuple[np.ndarray, np.ndarray]:
    pts = np.zeros((segs + 1, 3), dtype=np.float32)
    radii = np.linspace(r0, r1, segs + 1, dtype=np.float32)
    pts[0] = p0
    d = direction.astype(np.float32)
    d /= max(float(np.linalg.norm(d)), 1e-6)
    step = length / segs
    for i in range(1, segs + 1):
        t = i / segs
        jitter = rng.normal(0.0, gnarl, size=3).astype(np.float32)
        d = d + jitter
        d[1] -= droop * (0.4 + 0.8 * t) / segs
        d /= max(float(np.linalg.norm(d)), 1e-6)
        pts[i] = pts[i - 1] + d * step
    return pts, radii


def scatter_clusters_on_nodes(
    rng: np.random.Generator,
    leaf_mb: MeshBuilder,
    nodes: list[tuple[np.ndarray, float, float]],  # (pos, cloud_radius, flex)
    total_clusters: int,
    scale_range: tuple[float, float],
    crown_center: np.ndarray,
    crown_bottom: float,
    crown_top: float,
    style: str,
    flat_y: float = 0.72,
    min_ao: float = 0.12,
) -> None:
    """Distribute opaque leaf/needle clusters around branch tip sub-crowns with deep interior AO."""
    if not nodes or total_clusters <= 0:
        return
    num_nodes = len(nodes)
    node_pos = np.array([n[0] for n in nodes], dtype=np.float32)
    node_rad = np.array([n[1] for n in nodes], dtype=np.float32)
    node_flex = np.array([n[2] for n in nodes], dtype=np.float32)

    weights = node_rad ** 1.6
    weights /= weights.sum()
    chosen = rng.choice(num_nodes, size=total_clusters, p=weights)

    # Branch-hugging volumetric distribution (core-to-envelope) so zero leaf clusters float disconnected in midair
    dirs = rng.normal(0.0, 1.0, size=(total_clusters, 3)).astype(np.float32)
    dirs /= np.maximum(np.linalg.norm(dirs, axis=1, keepdims=True), 1e-6)
    u_r = rng.random(total_clusters).astype(np.float32)
    shell_r = (0.06 + 0.94 * (u_r ** 0.85)) * node_rad[chosen]
    offsets = dirs * shell_r[:, None]
    offsets[:, 1] *= flat_y
    centers = node_pos[chosen] + offsets

    # Clamp safely within canonical bounds [-9.5, 9.5] x [-0.5, 19.2]
    centers[:, 0] = np.clip(centers[:, 0], -9.4, 9.4)
    centers[:, 1] = np.clip(centers[:, 1], 0.35, 19.2)
    centers[:, 2] = np.clip(centers[:, 2], -9.4, 9.4)

    # Compute interior canopy AO (min_ao..1.0): radial crown depth + sub-crown shell + vertical sky openness
    d_crown = centers - crown_center[None, :]
    d_crown[:, 1] *= 0.78
    r_norm = np.linalg.norm(d_crown, axis=1)
    r_max = max(float(np.percentile(r_norm, 95)), 1.0)
    radial_open = np.clip(r_norm / r_max, 0.0, 1.0)
    sub_open = np.clip(shell_r / np.maximum(node_rad[chosen], 0.2), 0.0, 1.0)
    vert_open = np.clip((centers[:, 1] - crown_bottom) / max(crown_top - crown_bottom, 1.0), 0.0, 1.0)
    ao = np.clip(min_ao + (1.0 - min_ao) * (0.45 * radial_open + 0.25 * sub_open + 0.30 * vert_open), min_ao, 1.0)

    scales = rng.uniform(scale_range[0], scale_range[1], size=total_clusters).astype(np.float32)
    if style == "willow_curtain":
        # Keep weeping willow fronds hanging vertically downward with yaw variation + gentle tilt
        rot_axes = np.zeros((total_clusters, 3), dtype=np.float32)
        rot_axes[:, 0] = rng.normal(0.0, 0.14, size=total_clusters).astype(np.float32)
        rot_axes[:, 1] = 1.0
        rot_axes[:, 2] = rng.normal(0.0, 0.14, size=total_clusters).astype(np.float32)
    else:
        rot_axes = rng.normal(0.0, 1.0, size=(total_clusters, 3)).astype(np.float32)
    rot_angles = rng.uniform(0.0, math.tau, size=total_clusters).astype(np.float32)
    flex = np.clip(node_flex[chosen] + rng.uniform(0.08, 0.22, size=total_clusters).astype(np.float32), 0.25, 1.0)

    # Per-branchlet coherent hue/value jitter (70% node jitter + 30% leaf jitter)
    node_j = rng.integers(0, 256, size=num_nodes, dtype=np.int32)
    leaf_j = rng.integers(-36, 37, size=total_clusters, dtype=np.int32)
    jitter = np.clip(node_j[chosen] + leaf_j, 0, 255).astype(np.uint8)

    leaf_mb.add_leaf_clusters(
        centers=centers,
        scales=scales,
        rot_axes=rot_axes,
        rot_angles=rot_angles,
        ao_vals=ao,
        flex_vals=flex,
        jitter_bytes=jitter,
        crown_center=crown_center,
        style=style,
    )


def build_downy_oak(seed: int) -> tuple[MeshBuilder, MeshBuilder]:
    """Archetype 0: Downy Oak (Quercus pubescens), ~62K tris. Open irregular Valais oak crown (radius ~4.4m)."""
    rng = np.random.default_rng(seed)
    bark, leaf = MeshBuilder(), MeshBuilder()
    nodes: list[tuple[np.ndarray, float, float]] = []

    # Gnarled trunk from y=-0.6 to y=4.6
    trunk_pts, trunk_r = make_curved_branch(
        rng, np.array([0.0, -0.6, 0.0]), np.array([0.03, 1.0, -0.02]), 5.2, 0.42, 0.25, segs=8, gnarl=0.12
    )
    trunk_r[0] *= 1.32  # root flare
    bark.add_tube(trunk_pts, trunk_r, 8, np.linspace(0.0, 0.14, len(trunk_pts)), np.linspace(0.28, 0.44, len(trunk_pts)), 40)

    # 6 primary ascending-spreading limbs with airy sub-crown gaps
    for i in range(6):
        ang = i * (math.tau / 6.0) + rng.uniform(-0.28, 0.28)
        elev = rng.uniform(0.50, 0.88) if i < 4 else rng.uniform(0.95, 1.24)
        start_idx = rng.integers(4, len(trunk_pts))
        p0 = trunk_pts[start_idx]
        d = np.array([math.cos(ang) * math.cos(elev), math.sin(elev), math.sin(ang) * math.cos(elev)], dtype=np.float32)
        blen = rng.uniform(3.0, 4.4)
        b_pts, b_r = make_curved_branch(rng, p0, d, blen, 0.20, 0.07, segs=6, gnarl=0.18, droop=0.10)
        bark.add_tube(b_pts, b_r, 6, np.linspace(0.14, 0.45, len(b_pts)), np.linspace(0.26, 0.56, len(b_pts)), int(rng.integers(0, 255)))
        nodes.append((b_pts[-1].copy(), rng.uniform(0.62, 0.92), 0.72))
        nodes.append((b_pts[-2].copy(), rng.uniform(0.55, 0.82), 0.62))

        for j in range(4):
            sp = b_pts[rng.integers(2, len(b_pts))]
            sang = ang + rng.uniform(-0.95, 0.95)
            selev = rng.uniform(0.15, 0.80)
            sd = np.array([math.cos(sang) * math.cos(selev), math.sin(selev), math.sin(sang) * math.cos(selev)], dtype=np.float32)
            s_pts, s_r = make_curved_branch(rng, sp, sd, rng.uniform(1.4, 2.3), 0.08, 0.026, segs=4, gnarl=0.22, droop=0.08)
            bark.add_tube(s_pts, s_r, 4, np.linspace(0.35, 0.70, len(s_pts)), np.linspace(0.24, 0.62, len(s_pts)), int(rng.integers(0, 255)))
            nodes.append((s_pts[-1].copy(), rng.uniform(0.54, 0.82), 0.82))
            nodes.append((s_pts[len(s_pts) // 2].copy(), rng.uniform(0.48, 0.74), 0.74))

            for _ in range(3):
                tp = s_pts[rng.integers(1, len(s_pts))]
                td = sd + rng.normal(0.0, 0.45, size=3).astype(np.float32)
                t_pts, t_r = make_curved_branch(rng, tp, td, rng.uniform(0.65, 1.25), 0.032, 0.013, segs=3, gnarl=0.20)
                bark.add_tube(t_pts, t_r, 3, np.linspace(0.60, 0.85, len(t_pts)), np.linspace(0.28, 0.68, len(t_pts)), int(rng.integers(0, 255)))
                nodes.append((t_pts[-1].copy(), rng.uniform(0.42, 0.68), 0.88))
                nodes.append((t_pts[1].copy(), rng.uniform(0.36, 0.58), 0.82))

    scatter_clusters_on_nodes(
        rng, leaf, nodes, total_clusters=9000, scale_range=(0.23, 0.37),
        crown_center=np.array([0.0, 8.6, 0.0], dtype=np.float32),
        crown_bottom=4.0, crown_top=13.8, style="broadleaf", flat_y=0.76,
    )
    return bark, leaf


def build_scots_pine(seed: int) -> tuple[MeshBuilder, MeshBuilder]:
    """Archetype 1: Scots Pine (Pinus sylvestris), ~58K tris. Gnarled alpine trunk + continuous billowing volumetric crown (zero pancake disks)."""
    rng = np.random.default_rng(seed)
    bark, leaf = MeshBuilder(), MeshBuilder()
    nodes: list[tuple[np.ndarray, float, float]] = []

    trunk_pts, trunk_r = make_curved_branch(
        rng, np.array([0.0, -0.6, 0.0]), np.array([0.04, 1.0, 0.02]), 13.8, 0.34, 0.08, segs=12, gnarl=0.09
    )
    trunk_r[0] *= 1.30
    bark.add_tube(trunk_pts, trunk_r, 7, np.linspace(0.0, 0.40, len(trunk_pts)), np.linspace(0.30, 0.58, len(trunk_pts)), 70)

    # 16 spirally staggered limbs (golden-angle phyllotaxis from 42%..98% height) forming continuous volumetric pine billows
    for i in range(16):
        t_h = 0.42 + 0.56 * (i / 15.0)
        ti = min(len(trunk_pts) - 1, max(4, int(round(t_h * (len(trunk_pts) - 1)))))
        p0 = trunk_pts[ti].copy()
        p0[1] = -0.6 + t_h * 13.8 + rng.uniform(-0.18, 0.18)
        ang = i * 2.39996 + rng.uniform(-0.24, 0.24)
        elev = rng.uniform(0.04, 0.30) if i < 12 else rng.uniform(0.32, 0.68)
        d = np.array([math.cos(ang) * math.cos(elev), math.sin(elev), math.sin(ang) * math.cos(elev)], dtype=np.float32)
        blen = rng.uniform(1.7, 2.9) * (1.12 - 0.54 * ((t_h - 0.42) / 0.58))
        b_pts, b_r = make_curved_branch(rng, p0, d, blen, 0.12 * (1.1 - 0.5 * t_h), 0.032, segs=5, gnarl=0.14, droop=-0.03)
        bark.add_tube(b_pts, b_r, 5, np.linspace(0.20, 0.65, len(b_pts)), np.linspace(0.26, 0.58, len(b_pts)), int(rng.integers(0, 255)))
        nodes.append((b_pts[-1].copy() + np.array([0.0, 0.14, 0.0], dtype=np.float32), rng.uniform(0.58, 0.90), 0.78))
        nodes.append((b_pts[len(b_pts) // 2].copy() + np.array([0.0, 0.10, 0.0], dtype=np.float32), rng.uniform(0.52, 0.80), 0.64))

        for _ in range(3):
            sp = b_pts[rng.integers(1, len(b_pts))]
            sang = ang + rng.uniform(-0.85, 0.85)
            sd = np.array([math.cos(sang), rng.uniform(0.06, 0.36), math.sin(sang)], dtype=np.float32)
            s_pts, s_r = make_curved_branch(rng, sp, sd, rng.uniform(0.85, 1.55), 0.048, 0.016, segs=4, gnarl=0.16)
            bark.add_tube(s_pts, s_r, 4, np.linspace(0.45, 0.80, len(s_pts)), np.linspace(0.26, 0.64, len(s_pts)), int(rng.integers(0, 255)))
            nodes.append((s_pts[-1].copy() + np.array([0.0, 0.12, 0.0], dtype=np.float32), rng.uniform(0.48, 0.76), 0.85))
            nodes.append((s_pts[len(s_pts) // 2].copy(), rng.uniform(0.42, 0.66), 0.74))

    # Rounded billowing pine apex dome
    nodes.append((trunk_pts[-1].copy() + np.array([0.0, 0.25, 0.0], dtype=np.float32), 0.95, 0.90))

    scatter_clusters_on_nodes(
        rng, leaf, nodes, total_clusters=6800, scale_range=(0.19, 0.33),
        crown_center=np.array([0.0, 10.2, 0.0], dtype=np.float32),
        crown_bottom=5.2, crown_top=14.5, style="needle_tuft", flat_y=0.68, min_ao=0.24,
    )
    return bark, leaf


def build_valais_spruce(seed: int) -> tuple[MeshBuilder, MeshBuilder]:
    """Archetype 2: Valais Spruce & Larch (Picea abies), ~64K tris. Continuous spirally staggered tapered alpine spire (zero horizontal pancake rings!)."""
    rng = np.random.default_rng(seed)
    bark, leaf = MeshBuilder(), MeshBuilder()
    nodes: list[tuple[np.ndarray, float, float]] = []

    trunk_pts, trunk_r = make_curved_branch(
        rng, np.array([0.0, -0.6, 0.0]), np.array([0.01, 1.0, -0.01]), 15.2, 0.33, 0.035, segs=14, gnarl=0.03
    )
    trunk_r[0] *= 1.32
    bark.add_tube(trunk_pts, trunk_r, 7, np.linspace(0.0, 0.45, len(trunk_pts)), np.linspace(0.24, 0.55, len(trunk_pts)), 95)

    # 56 continuous golden-angle phyllotaxis boughs from y=1.6m..14.6m (zero discrete horizontal pancake gaps!)
    num_boughs = 56
    for i in range(num_boughs):
        frac = i / (num_boughs - 1)
        y_h = 1.6 + frac * 13.0 + rng.uniform(-0.14, 0.14)
        y_h = max(1.5, min(14.7, y_h))
        ti = min(len(trunk_pts) - 1, max(1, int(round((y_h + 0.6) / 15.2 * (len(trunk_pts) - 1)))))
        p0 = trunk_pts[ti].copy()
        p0[1] = y_h

        ang = i * 2.39996 + rng.uniform(-0.22, 0.22)
        # Smooth conical taper: wide sweeping lower boughs tapering continuously to pointed alpine leader
        env_r = 2.85 * ((1.0 - 0.86 * frac) ** 0.92) * rng.uniform(0.84, 1.16)
        elev = -0.26 + 0.50 * frac + rng.uniform(-0.08, 0.08)
        d = np.array([math.cos(ang) * math.cos(elev), math.sin(elev), math.sin(ang) * math.cos(elev)], dtype=np.float32)
        blen = max(0.36, env_r)
        b_pts, b_r = make_curved_branch(
            rng, p0, d, blen, 0.072 * (1.0 - 0.65 * frac), 0.014, segs=4, gnarl=0.08, droop=0.16 * (1.0 - 0.65 * frac)
        )
        bark.add_tube(b_pts, b_r, 4, np.linspace(0.15 + 0.25 * frac, 0.60 + 0.30 * frac, len(b_pts)), np.linspace(0.20, 0.52, len(b_pts)), int(rng.integers(0, 255)))

        # Continuous foliage nodes along inner, mid, and outer bough so trunk is naturally clothed in 3D needles
        r_scale = max(0.28, 0.56 * (1.0 - 0.48 * frac))
        nodes.append((b_pts[-1].copy(), r_scale, 0.55 + 0.38 * frac))
        nodes.append((b_pts[len(b_pts) // 2].copy(), r_scale * 0.92, 0.42 + 0.32 * frac))
        nodes.append((b_pts[1].copy(), r_scale * 0.78, 0.32 + 0.24 * frac))

        # Add lateral sub-twigs on lower/mid boughs for lush 3D conical volume
        if frac < 0.74:
            for side_sign in (-1.0, 1.0):
                sp = b_pts[2]
                sang = ang + side_sign * rng.uniform(0.55, 0.95)
                selev = elev + rng.uniform(-0.06, 0.12)
                sd = np.array([math.cos(sang) * math.cos(selev), math.sin(selev), math.sin(sang) * math.cos(selev)], dtype=np.float32)
                s_pts, s_r = make_curved_branch(rng, sp, sd, blen * rng.uniform(0.35, 0.52), 0.032 * (1.0 - 0.5 * frac), 0.010, segs=2, gnarl=0.08, droop=0.08)
                bark.add_tube(s_pts, s_r, 3, np.linspace(0.35, 0.75, len(s_pts)), np.linspace(0.24, 0.56, len(s_pts)), int(rng.integers(0, 255)))
                nodes.append((s_pts[-1].copy(), r_scale * 0.76, 0.60 + 0.32 * frac))

    # Crisp spire apex leader
    nodes.append((np.array([0.0, 14.75, 0.0], dtype=np.float32), 0.36, 0.92))

    scatter_clusters_on_nodes(
        rng, leaf, nodes, total_clusters=7600, scale_range=(0.20, 0.35),
        crown_center=np.array([0.0, 7.6, 0.0], dtype=np.float32),
        crown_bottom=1.4, crown_top=15.0, style="spruce_whorl", flat_y=0.74, min_ao=0.22,
    )
    return bark, leaf


def build_riparian_poplar(seed: int) -> tuple[MeshBuilder, MeshBuilder]:
    """Archetype 3: Riparian Poplar / Willow / Alder, ~56K tris. Graceful ascending oval crown (radius ~4.0m)."""
    rng = np.random.default_rng(seed)
    bark, leaf = MeshBuilder(), MeshBuilder()
    nodes: list[tuple[np.ndarray, float, float]] = []

    trunk_pts, trunk_r = make_curved_branch(
        rng, np.array([0.0, -0.6, 0.0]), np.array([-0.02, 1.0, 0.03]), 6.8, 0.38, 0.20, segs=9, gnarl=0.08
    )
    trunk_r[0] *= 1.30
    bark.add_tube(trunk_pts, trunk_r, 7, np.linspace(0.0, 0.22, len(trunk_pts)), np.linspace(0.28, 0.48, len(trunk_pts)), 130)

    # 7 ascending fastigiate-irregular limbs
    for i in range(7):
        ang = i * (math.tau / 7.0) + rng.uniform(-0.28, 0.28)
        elev = rng.uniform(0.78, 1.24)
        p0 = trunk_pts[rng.integers(3, len(trunk_pts))]
        d = np.array([math.cos(ang) * math.cos(elev), math.sin(elev), math.sin(ang) * math.cos(elev)], dtype=np.float32)
        blen = rng.uniform(3.4, 5.4)
        b_pts, b_r = make_curved_branch(rng, p0, d, blen, 0.16, 0.05, segs=6, gnarl=0.14, droop=0.04)
        bark.add_tube(b_pts, b_r, 5, np.linspace(0.22, 0.65, len(b_pts)), np.linspace(0.26, 0.56, len(b_pts)), int(rng.integers(0, 255)))
        nodes.append((b_pts[-1].copy(), rng.uniform(0.58, 0.88), 0.82))
        nodes.append((b_pts[-2].copy(), rng.uniform(0.50, 0.76), 0.72))

        for _ in range(4):
            sp = b_pts[rng.integers(2, len(b_pts))]
            sang = ang + rng.uniform(-0.85, 0.85)
            selev = rng.uniform(0.32, 0.98)
            sd = np.array([math.cos(sang) * math.cos(selev), math.sin(selev), math.sin(sang) * math.cos(selev)], dtype=np.float32)
            s_pts, s_r = make_curved_branch(rng, sp, sd, rng.uniform(1.3, 2.2), 0.065, 0.018, segs=4, gnarl=0.16)
            bark.add_tube(s_pts, s_r, 4, np.linspace(0.45, 0.85, len(s_pts)), np.linspace(0.26, 0.64, len(s_pts)), int(rng.integers(0, 255)))
            nodes.append((s_pts[-1].copy(), rng.uniform(0.50, 0.78), 0.88))
            nodes.append((s_pts[len(s_pts) // 2].copy(), rng.uniform(0.44, 0.68), 0.80))

    scatter_clusters_on_nodes(
        rng, leaf, nodes, total_clusters=6800, scale_range=(0.19, 0.32),
        crown_center=np.array([0.0, 9.0, 0.0], dtype=np.float32),
        crown_bottom=3.6, crown_top=14.5, style="broadleaf", flat_y=0.86,
    )
    return bark, leaf


def build_xeric_scrub(seed: int) -> tuple[MeshBuilder, MeshBuilder]:
    """Archetype 4: Xeric Limestone Scrub (Juniperus / hawthorn / bramble), ~32K tris. Compact cliff shrub (radius ~2.0m, height ~4.0m)."""
    rng = np.random.default_rng(seed)
    bark, leaf = MeshBuilder(), MeshBuilder()
    nodes: list[tuple[np.ndarray, float, float]] = []

    # 5 compact diverging gnarled woody stems from base y=-0.35
    for i in range(5):
        ang = i * (math.tau / 5.0) + rng.uniform(-0.35, 0.35)
        elev = rng.uniform(0.55, 1.05)
        d = np.array([math.cos(ang) * math.cos(elev), math.sin(elev), math.sin(ang) * math.cos(elev)], dtype=np.float32)
        blen = rng.uniform(1.8, 2.8)
        b_pts, b_r = make_curved_branch(rng, np.array([0.0, -0.35, 0.0]), d, blen, 0.11, 0.030, segs=5, gnarl=0.22, droop=0.06)
        b_r[0] *= 1.25
        bark.add_tube(b_pts, b_r, 5, np.linspace(0.0, 0.45, len(b_pts)), np.linspace(0.24, 0.54, len(b_pts)), int(rng.integers(0, 255)))
        nodes.append((b_pts[-1].copy(), rng.uniform(0.55, 0.85), 0.72))

        for _ in range(4):
            sp = b_pts[rng.integers(2, len(b_pts))]
            sang = ang + rng.uniform(-1.05, 1.05)
            selev = rng.uniform(0.12, 0.82)
            sd = np.array([math.cos(sang) * math.cos(selev), math.sin(selev), math.sin(sang) * math.cos(selev)], dtype=np.float32)
            s_pts, s_r = make_curved_branch(rng, sp, sd, rng.uniform(0.65, 1.15), 0.045, 0.014, segs=3, gnarl=0.22, droop=0.04)
            bark.add_tube(s_pts, s_r, 4, np.linspace(0.32, 0.75, len(s_pts)), np.linspace(0.22, 0.62, len(s_pts)), int(rng.integers(0, 255)))
            nodes.append((s_pts[-1].copy(), rng.uniform(0.48, 0.78), 0.80))

    scatter_clusters_on_nodes(
        rng, leaf, nodes, total_clusters=3800, scale_range=(0.14, 0.25),
        crown_center=np.array([0.0, 2.1, 0.0], dtype=np.float32),
        crown_bottom=0.4, crown_top=4.0, style="scrub", flat_y=0.65,
    )
    return bark, leaf


def build_orchard_fringe(seed: int) -> tuple[MeshBuilder, MeshBuilder]:
    """Archetype 5: Orchard / Fringe Broadleaf (Malus / Prunus / roadside thicket), ~58K tris. Lush rounded crown (radius ~4.3m)."""
    rng = np.random.default_rng(seed)
    bark, leaf = MeshBuilder(), MeshBuilder()
    nodes: list[tuple[np.ndarray, float, float]] = []

    trunk_pts, trunk_r = make_curved_branch(
        rng, np.array([0.0, -0.6, 0.0]), np.array([0.02, 1.0, 0.02]), 3.5, 0.32, 0.21, segs=6, gnarl=0.11
    )
    trunk_r[0] *= 1.26
    bark.add_tube(trunk_pts, trunk_r, 7, np.linspace(0.0, 0.14, len(trunk_pts)), np.linspace(0.32, 0.50, len(trunk_pts)), 180)

    for i in range(7):
        ang = i * (math.tau / 7.0) + rng.uniform(-0.26, 0.26)
        elev = rng.uniform(0.34, 0.90) if i < 5 else rng.uniform(0.88, 1.18)
        p0 = trunk_pts[rng.integers(3, len(trunk_pts))]
        d = np.array([math.cos(ang) * math.cos(elev), math.sin(elev), math.sin(ang) * math.cos(elev)], dtype=np.float32)
        blen = rng.uniform(2.7, 4.0)
        b_pts, b_r = make_curved_branch(rng, p0, d, blen, 0.15, 0.048, segs=5, gnarl=0.17, droop=0.10)
        bark.add_tube(b_pts, b_r, 5, np.linspace(0.15, 0.50, len(b_pts)), np.linspace(0.28, 0.58, len(b_pts)), int(rng.integers(0, 255)))
        nodes.append((b_pts[-1].copy(), rng.uniform(0.72, 1.05), 0.74))
        nodes.append((b_pts[-2].copy(), rng.uniform(0.64, 0.92), 0.64))
        nodes.append((b_pts[2].copy(), rng.uniform(0.55, 0.80), 0.52))

        for _ in range(4):
            sp = b_pts[rng.integers(1, len(b_pts))]
            sang = ang + rng.uniform(-0.92, 0.92)
            selev = rng.uniform(0.08, 0.76)
            sd = np.array([math.cos(sang) * math.cos(selev), math.sin(selev), math.sin(sang) * math.cos(selev)], dtype=np.float32)
            s_pts, s_r = make_curved_branch(rng, sp, sd, rng.uniform(1.2, 2.1), 0.064, 0.018, segs=4, gnarl=0.19)
            bark.add_tube(s_pts, s_r, 4, np.linspace(0.38, 0.76, len(s_pts)), np.linspace(0.26, 0.64, len(s_pts)), int(rng.integers(0, 255)))
            nodes.append((s_pts[-1].copy(), rng.uniform(0.62, 0.92), 0.84))
            nodes.append((s_pts[len(s_pts) // 2].copy(), rng.uniform(0.54, 0.80), 0.74))

    # Central rounded dome fill nodes so crowns read lush & soft without hollow gaps
    for ci in range(4):
        cang = ci * (math.tau / 4.0) + 0.4
        nodes.append((np.array([math.cos(cang) * 0.9, 5.2 + ci * 0.65, math.sin(cang) * 0.9], dtype=np.float32), 0.95, 0.62))

    scatter_clusters_on_nodes(
        rng, leaf, nodes, total_clusters=8400, scale_range=(0.24, 0.38),
        crown_center=np.array([0.0, 6.8, 0.0], dtype=np.float32),
        crown_bottom=2.2, crown_top=12.8, style="broadleaf", flat_y=0.78,
    )
    return bark, leaf


def build_bare_winter_deciduous(seed: int) -> tuple[MeshBuilder, MeshBuilder]:
    """Archetype 6: Bare Silvery-Grey Winter Deciduous (Betula / Fraxinus / dormant Quercus), ~28K tris.
    Open airy multi-order silvery-grey branching crown with minimal sparse clinging winter buds/twigs
    matching the leafless silvery-grey trees behind the conifers in real Sion (valere_majorie.jpg)."""
    rng = np.random.default_rng(seed)
    bark, leaf = MeshBuilder(), MeshBuilder()
    nodes: list[tuple[np.ndarray, float, float]] = []

    # Graceful slightly leaning pale-grey trunk from y=-0.6 to y=5.0
    trunk_pts, trunk_r = make_curved_branch(
        rng, np.array([0.0, -0.6, 0.0]), np.array([0.03, 1.0, -0.02]), 5.6, 0.35, 0.19, segs=8, gnarl=0.10
    )
    trunk_r[0] *= 1.28
    bark.add_tube(trunk_pts, trunk_r, 8, np.linspace(0.0, 0.16, len(trunk_pts)), np.linspace(0.45, 0.65, len(trunk_pts)), 110)

    # 7 ascending-spreading primary limbs forming a tall lacy winter crown
    for i in range(7):
        ang = i * (math.tau / 7.0) + rng.uniform(-0.26, 0.26)
        elev = rng.uniform(0.62, 1.05) if i < 5 else rng.uniform(1.05, 1.32)
        start_idx = rng.integers(3, len(trunk_pts))
        p0 = trunk_pts[start_idx]
        d = np.array([math.cos(ang) * math.cos(elev), math.sin(elev), math.sin(ang) * math.cos(elev)], dtype=np.float32)
        blen = rng.uniform(3.4, 5.0)
        b_pts, b_r = make_curved_branch(rng, p0, d, blen, 0.16, 0.055, segs=6, gnarl=0.16, droop=0.05)
        bark.add_tube(b_pts, b_r, 6, np.linspace(0.16, 0.48, len(b_pts)), np.linspace(0.48, 0.78, len(b_pts)), int(rng.integers(0, 255)))
        nodes.append((b_pts[-1].copy(), rng.uniform(0.75, 1.15), 0.72))

        # 4 secondary limbs per primary
        for _ in range(4):
            sp = b_pts[rng.integers(2, len(b_pts))]
            sang = ang + rng.uniform(-0.95, 0.95)
            selev = rng.uniform(0.28, 1.02)
            sd = np.array([math.cos(sang) * math.cos(selev), math.sin(selev), math.sin(sang) * math.cos(selev)], dtype=np.float32)
            s_pts, s_r = make_curved_branch(rng, sp, sd, rng.uniform(1.8, 3.0), 0.072, 0.026, segs=5, gnarl=0.20, droop=0.04)
            bark.add_tube(s_pts, s_r, 4, np.linspace(0.38, 0.74, len(s_pts)), np.linspace(0.55, 0.86, len(s_pts)), int(rng.integers(0, 255)))
            nodes.append((s_pts[-1].copy(), rng.uniform(0.18, 0.30), 0.82))

            # 4 fine tertiary branches per secondary (unmistakable lacy silvery-grey winter silhouette)
            for _ in range(4):
                tp = s_pts[rng.integers(1, len(s_pts))]
                td = sd + rng.normal(0.0, 0.54, size=3).astype(np.float32)
                td[1] += 0.25
                t_pts, t_r = make_curved_branch(rng, tp, td, rng.uniform(1.1, 2.0), 0.038, 0.016, segs=4, gnarl=0.22, droop=0.02)
                bark.add_tube(t_pts, t_r, 3, np.linspace(0.62, 0.90, len(t_pts)), np.linspace(0.66, 0.95, len(t_pts)), int(rng.integers(0, 255)))
                nodes.append((t_pts[-1].copy(), 0.03, 0.90))

                # 2 delicate outer twigs per tertiary so the crown stays airy & crisp at hillside distance
                for _ in range(2):
                    qp = t_pts[rng.integers(1, len(t_pts))]
                    qd = td + rng.normal(0.0, 0.62, size=3).astype(np.float32)
                    qd[1] += 0.18
                    q_pts, q_r = make_curved_branch(rng, qp, qd, rng.uniform(0.65, 1.25), 0.022, 0.011, segs=2, gnarl=0.24)
                    bark.add_tube(q_pts, q_r, 3, np.linspace(0.78, 0.96, len(q_pts)), np.linspace(0.76, 1.0, len(q_pts)), int(rng.integers(0, 255)))
                    nodes.append((q_pts[-1].copy(), 0.02, 0.94))

    # Tiny winter buds embedded directly on the twig tips (zero floating leaf confetti!)
    scatter_clusters_on_nodes(
        rng, leaf, nodes, total_clusters=160, scale_range=(0.04, 0.07),
        crown_center=np.array([0.0, 9.0, 0.0], dtype=np.float32),
        crown_bottom=4.2, crown_top=14.2, style="scrub", flat_y=0.82, min_ao=0.55,
    )
    return bark, leaf


def build_atlas_cedar(seed: int) -> tuple[MeshBuilder, MeshBuilder]:
    """Archetype 7: Broad-Bough Atlas / Lebanon Cedar (Cedrus atlantica / libani), ~57K tris.
    Iconic Sion Cathedral courtyard & Valais park cedar: stout trunk with 9 wide, horizontally
    tiered tabular bough shelves, clear dark air gaps between tiers, and a broadly spreading
    flat-domed crown (radius ~7.4m, NOT a narrow spruce spire)."""
    rng = np.random.default_rng(seed)
    bark, leaf = MeshBuilder(), MeshBuilder()
    nodes: list[tuple[np.ndarray, float, float]] = []

    # Stout, slightly gnarled cedar trunk from y=-0.6 to y=13.2
    trunk_pts, trunk_r = make_curved_branch(
        rng, np.array([0.0, -0.6, 0.0]), np.array([0.02, 1.0, -0.01]), 13.8, 0.52, 0.14, segs=12, gnarl=0.06
    )
    trunk_r[0] *= 1.38  # broad cedar buttress root flare
    bark.add_tube(trunk_pts, trunk_r, 8, np.linspace(0.0, 0.30, len(trunk_pts)), np.linspace(0.24, 0.52, len(trunk_pts)), 85)

    # 9 distinct horizontal tabular bough tiers from y=3.0 to y=13.4 with wide radial spread
    num_tiers = 9
    for tier in range(num_tiers):
        frac = tier / (num_tiers - 1)
        y_h = 3.0 + frac * 10.4
        ti = min(len(trunk_pts) - 1, max(2, int(round((y_h + 0.6) / 13.8 * (len(trunk_pts) - 1)))))
        p0 = trunk_pts[ti].copy()
        p0[1] = y_h

        # Broad silhouette envelope: widest in lower-mid crown, still wide flat-topped shelves at apex
        n_boughs = 4 if frac < 0.75 else 5
        # Envelope: ~6.2m at base-mid, tapering smoothly to ~3.4m at the broad flat top
        tier_reach = (6.35 * (1.0 - 0.46 * (frac ** 1.15))) * rng.uniform(0.88, 1.12)
        for b in range(n_boughs):
            ang = b * (math.tau / n_boughs) + tier * 1.18 + rng.uniform(-0.24, 0.24)
            # Horizontal sweeping boughs with slight upward tilt at upper tiers
            elev = -0.06 + 0.14 * frac + rng.uniform(-0.05, 0.05)
            d = np.array([math.cos(ang) * math.cos(elev), math.sin(elev), math.sin(ang) * math.cos(elev)], dtype=np.float32)
            blen = max(1.8, tier_reach * rng.uniform(0.82, 1.14))
            b_r0 = 0.20 * (1.0 - 0.52 * frac)
            b_pts, b_r = make_curved_branch(
                rng, p0, d, blen, b_r0, max(0.025, b_r0 * 0.22), segs=6, gnarl=0.09, droop=-0.03
            )
            bark.add_tube(b_pts, b_r, 5, np.linspace(0.14 + 0.20 * frac, 0.55 + 0.30 * frac, len(b_pts)), np.linspace(0.22, 0.54, len(b_pts)), int(rng.integers(0, 255)))

            # Place broad flat pad nodes along the outer 60% of each horizontal bough
            nodes.append((b_pts[-1].copy() + np.array([0.0, 0.18, 0.0], dtype=np.float32), rng.uniform(1.15, 1.65) * (1.0 - 0.22 * frac), 0.72 + 0.20 * frac))
            nodes.append((b_pts[-2].copy() + np.array([0.0, 0.16, 0.0], dtype=np.float32), rng.uniform(1.00, 1.45) * (1.0 - 0.22 * frac), 0.58 + 0.20 * frac))

            # 3 horizontal fanning sub-boughs per primary limb to build wide layered cedar tables
            for s_idx in range(3):
                sp = b_pts[rng.integers(2, len(b_pts) - 1)]
                side_sign = -1.0 if (s_idx % 2 == 0) else 1.0
                sang = ang + side_sign * rng.uniform(0.45, 1.05)
                selev = rng.uniform(-0.03, 0.14)
                sd = np.array([math.cos(sang) * math.cos(selev), math.sin(selev), math.sin(sang) * math.cos(selev)], dtype=np.float32)
                slen = max(0.95, blen * rng.uniform(0.32, 0.52))
                s_pts, s_r = make_curved_branch(rng, sp, sd, slen, b_r0 * 0.45, 0.018, segs=4, gnarl=0.11, droop=-0.02)
                bark.add_tube(s_pts, s_r, 4, np.linspace(0.35, 0.78, len(s_pts)), np.linspace(0.24, 0.60, len(s_pts)), int(rng.integers(0, 255)))
                nodes.append((s_pts[-1].copy() + np.array([0.0, 0.14, 0.0], dtype=np.float32), rng.uniform(0.90, 1.38) * (1.0 - 0.20 * frac), 0.80))

    # Broad flat-domed crown top pads (3 offset umbrella pads, never a narrow needle spire)
    for k in range(3):
        ang = k * (math.tau / 3.0) + rng.uniform(-0.25, 0.25)
        pad_c = np.array([math.cos(ang) * 1.45, 13.7 + rng.uniform(-0.15, 0.25), math.sin(ang) * 1.45], dtype=np.float32)
        nodes.append((pad_c, rng.uniform(1.45, 1.85), 0.90))

    scatter_clusters_on_nodes(
        rng, leaf, nodes, total_clusters=6800, scale_range=(0.22, 0.37),
        crown_center=np.array([0.0, 8.6, 0.0], dtype=np.float32),
        crown_bottom=2.6, crown_top=14.4, style="needle_tuft", flat_y=0.38, min_ao=0.20,
    )
    return bark, leaf


def build_italian_cypress(seed: int) -> tuple[MeshBuilder, MeshBuilder]:
    """Archetype 8: Mediterranean Italian Cypress (Cupressus sempervirens), ~64K tris.
    Cycle 5 dense lush dark-emerald conical flame column (full lower/mid skirt, 100% opaque
    velvety inner emerald core with centered UVs so alpha-scissor NEVER punches holes, and a
    plush rounded-pointed flame apex with zero spiky stick tip!)."""
    rng = np.random.default_rng(seed)
    bark, leaf = MeshBuilder(), MeshBuilder()
    nodes: list[tuple[np.ndarray, float, float]] = []

    # Stop woody trunk at y=11.8m (well inside the 15.0m lush flame crown) so zero bare stick pokes out the apex
    trunk_pts, trunk_r = make_curved_branch(
        rng, np.array([0.0, -0.5, 0.0]), np.array([0.006, 1.0, -0.005]), 12.3, 0.22, 0.04, segs=10, gnarl=0.015
    )
    trunk_r[0] *= 1.22
    bark.add_tube(trunk_pts, trunk_r, 7, np.linspace(0.0, 0.36, len(trunk_pts)), np.linspace(0.24, 0.52, len(trunk_pts)), 60)

    def cypress_envelope(frac: float) -> float:
        # Lush Mediterranean conical-ovoid flame: broad full base skirt (y=0.25m -> r~1.35m),
        # widest in lower-mid body (frac~0.28 -> r~1.95m), tapering smoothly to a plush soft-pointed apex
        base_fill = 0.68 + 0.32 * math.sin(min(1.0, frac * 3.1) * math.pi * 0.5)
        taper = max(0.0, 1.0 - math.pow(frac, 1.52))
        return max(0.22, 1.95 * base_fill * (0.14 + 0.86 * math.pow(taper, 0.78)))

    # 24 tightly overlapping fastigiate ascending bough whorls from y=0.25m..14.3m
    num_tiers = 24
    for tier in range(num_tiers):
        frac = tier / (num_tiers - 1)
        y_h = 0.25 + frac * 14.05
        ti = min(len(trunk_pts) - 1, max(1, int(round((y_h + 0.5) / 12.3 * (len(trunk_pts) - 1)))))
        p0 = np.array([trunk_pts[ti, 0], y_h, trunk_pts[ti, 2]], dtype=np.float32)
        tier_r = cypress_envelope(frac)
        n_boughs = 7 if frac < 0.72 else 5
        for b in range(n_boughs):
            ang = b * (math.tau / n_boughs) + tier * 0.92 + rng.uniform(-0.18, 0.18)
            elev = 1.05 + 0.28 * frac + rng.uniform(-0.06, 0.06)
            d = np.array([math.cos(ang) * math.cos(elev), math.sin(elev), math.sin(ang) * math.cos(elev)], dtype=np.float32)
            blen = max(0.42, tier_r * rng.uniform(1.18, 1.56))
            b_pts, b_r = make_curved_branch(rng, p0, d, blen, 0.038 * (1.0 - 0.50 * frac), 0.010, segs=3, gnarl=0.05, droop=-0.04)
            if frac < 0.80:
                bark.add_tube(b_pts, b_r, 3, np.linspace(0.16 + 0.28 * frac, 0.60 + 0.28 * frac, len(b_pts)), np.linspace(0.20, 0.48, len(b_pts)), int(rng.integers(0, 255)))
            nodes.append((b_pts[-1].copy(), max(0.32, tier_r * 0.46), 0.40 + 0.52 * frac))
            nodes.append((b_pts[len(b_pts) // 2].copy(), max(0.28, tier_r * 0.42), 0.30 + 0.42 * frac))
        # Inner plush core node along the centerline
        nodes.append((p0.copy() + np.array([0.0, 0.30, 0.0], dtype=np.float32), max(0.30, tier_r * 0.48), 0.22 + 0.48 * frac))

    # Solid velvety inner emerald foliage core (12-sided fluted flame column at ~72% of outer radius).
    # CRITICAL: clamp UVs to (0.5, 0.5) and tag attr[1]=132 (tip_grad~0.03) so clod_cluster_foliage.gdshader
    # NEVER alpha-discards this interior core -> 100% opaque lush interior with zero bare trunk showing through!
    core_segs = 22
    core_pts = np.zeros((core_segs + 1, 3), dtype=np.float32)
    core_r = np.zeros(core_segs + 1, dtype=np.float32)
    for ci in range(core_segs + 1):
        cf = ci / core_segs
        cy = 0.32 + cf * 13.95
        ti = min(len(trunk_pts) - 1, max(1, int(round((cy + 0.5) / 12.3 * (len(trunk_pts) - 1)))))
        core_pts[ci] = [trunk_pts[ti, 0], cy, trunk_pts[ti, 2]]
        core_r[ci] = max(0.10, cypress_envelope(cf) * 0.72)
    core_r[0] *= 0.72
    core_r[-1] = 0.06
    leaf.add_tube(
        core_pts,
        core_r,
        12,
        np.linspace(0.05, 0.90, core_segs + 1, dtype=np.float32),
        np.full(core_segs + 1, 0.28, dtype=np.float32),
        64,
    )
    leaf._uv[-1][:] = np.array([0.5, 0.5], dtype=np.float32)
    leaf._attr[-1][..., 1] = np.uint8(132)

    # Extra dense lower-skirt nodes (y=0.25..3.2m) for full Mediterranean cypress base right to ground
    for skirt_i in range(16):
        sf = skirt_i / 15.0
        sy = 0.25 + sf * 2.95
        sang = skirt_i * 2.39996
        sr = 0.55 + 0.78 * math.sin(sf * math.pi * 0.65 + 0.25)
        nodes.append((np.array([math.cos(sang) * sr, sy, math.sin(sang) * sr], dtype=np.float32), 0.48, 0.22 + 0.22 * sf))

    # Plush rounded-pointed flame apex cluster (6 overlapping tufts, ZERO skinny twig!)
    for ai in range(6):
        af = ai / 5.0
        ay = 13.55 + af * 1.25
        aang = ai * 2.39996
        ar = 0.34 * (1.0 - 0.75 * af)
        nodes.append((np.array([math.cos(aang) * ar, ay, math.sin(aang) * ar], dtype=np.float32), 0.44 - 0.14 * af, 0.88 + 0.10 * af))

    scatter_clusters_on_nodes(
        rng, leaf, nodes, total_clusters=10400, scale_range=(0.22, 0.36),
        crown_center=np.array([0.0, 6.8, 0.0], dtype=np.float32),
        crown_bottom=0.20, crown_top=14.95, style="needle_tuft", flat_y=1.24, min_ao=0.18,
    )
    return bark, leaf


def build_weeping_willow(seed: int) -> tuple[MeshBuilder, MeshBuilder]:
    """Archetype 9: Rhone Weeping Willow / River Alder (Salix babylonica / Alnus), ~44K tris.
    Broad arching dome with cascading vertical pendulous willow curtains along Rhone riverbanks."""
    rng = np.random.default_rng(seed)
    bark, leaf = MeshBuilder(), MeshBuilder()
    nodes: list[tuple[np.ndarray, float, float]] = []

    trunk_pts, trunk_r = make_curved_branch(
        rng, np.array([0.0, -0.6, 0.0]), np.array([0.06, 1.0, -0.04]), 4.4, 0.44, 0.26, segs=7, gnarl=0.11
    )
    trunk_r[0] *= 1.35
    bark.add_tube(trunk_pts, trunk_r, 8, np.linspace(0.0, 0.14, len(trunk_pts)), np.linspace(0.26, 0.46, len(trunk_pts)), 145)

    # 7 arching primary limbs rising into a broad dome then curving downward into pendulous whips
    for i in range(7):
        ang = i * (math.tau / 7.0) + rng.uniform(-0.24, 0.24)
        elev = rng.uniform(0.58, 0.96) if i < 5 else rng.uniform(0.96, 1.22)
        p0 = trunk_pts[rng.integers(3, len(trunk_pts))]
        d = np.array([math.cos(ang) * math.cos(elev), math.sin(elev), math.sin(ang) * math.cos(elev)], dtype=np.float32)
        blen = rng.uniform(3.8, 5.2)
        b_pts, b_r = make_curved_branch(rng, p0, d, blen, 0.19, 0.055, segs=7, gnarl=0.12, droop=0.42)
        bark.add_tube(b_pts, b_r, 5, np.linspace(0.16, 0.56, len(b_pts)), np.linspace(0.26, 0.58, len(b_pts)), int(rng.integers(0, 255)))
        nodes.append((b_pts[-1].copy(), rng.uniform(0.85, 1.25), 0.80))

        # 5 pendulous drooping willow curtain whips per primary limb
        for w in range(5):
            sp = b_pts[rng.integers(2, len(b_pts))]
            sang = ang + rng.uniform(-0.85, 0.85)
            # Start slightly outward then droop steeply downward
            sd = np.array([math.cos(sang) * 0.55, rng.uniform(-0.15, 0.25), math.sin(sang) * 0.55], dtype=np.float32)
            wlen = rng.uniform(2.6, 4.4)
            w_pts, w_r = make_curved_branch(rng, sp, sd, wlen, 0.045, 0.012, segs=5, gnarl=0.10, droop=1.25)
            bark.add_tube(w_pts, w_r, 3, np.linspace(0.45, 0.94, len(w_pts)), np.linspace(0.32, 0.72, len(w_pts)), int(rng.integers(0, 255)))
            # Distribute curtain nodes all down the hanging whip
            for ni in (1, 3, 5):
                pt = w_pts[min(ni, len(w_pts) - 1)].copy()
                if pt[1] > 1.0:
                    nodes.append((pt, rng.uniform(0.62, 0.98), 0.88))

    scatter_clusters_on_nodes(
        rng, leaf, nodes, total_clusters=6400, scale_range=(0.24, 0.40),
        crown_center=np.array([0.0, 7.6, 0.0], dtype=np.float32),
        crown_bottom=1.4, crown_top=13.2, style="willow_curtain", flat_y=1.25, min_ao=0.22,
    )
    return bark, leaf


def build_boulevard_plane(seed: int) -> tuple[MeshBuilder, MeshBuilder]:
    """Archetype 10: Old-Town Manicured Boulevard Plane Tree (Platanus x acerifolia), ~66K tris.
    Cycle 5 full, lush, rounded European avenue canopy (crown skirt starting at y=2.8m, broad
    overlapping golden-amber foliage dome radius ~5.8m, zero sparse Y-branch slingshots!)."""
    rng = np.random.default_rng(seed)
    bark, leaf = MeshBuilder(), MeshBuilder()
    nodes: list[tuple[np.ndarray, float, float]] = []

    trunk_pts, trunk_r = make_curved_branch(
        rng, np.array([0.0, -0.6, 0.0]), np.array([0.01, 1.0, -0.01]), 3.9, 0.38, 0.25, segs=7, gnarl=0.04
    )
    trunk_r[0] *= 1.24
    trunk_r[-1] *= 1.12
    bark.add_tube(trunk_pts, trunk_r, 8, np.linspace(0.0, 0.14, len(trunk_pts)), np.linspace(0.32, 0.54, len(trunk_pts)), 165)

    # 10 evenly balanced spreading-ascending scaffold limbs (lower spreading skirt + full upper dome)
    for i in range(10):
        ang = i * (math.tau / 10.0) + rng.uniform(-0.15, 0.15)
        if i < 6:
            elev = rng.uniform(0.32, 0.62)
            blen = rng.uniform(3.9, 5.1)
        else:
            elev = rng.uniform(0.76, 1.16)
            blen = rng.uniform(4.2, 5.4)
        p0 = trunk_pts[rng.integers(4, len(trunk_pts))]
        d = np.array([math.cos(ang) * math.cos(elev), math.sin(elev), math.sin(ang) * math.cos(elev)], dtype=np.float32)
        b_pts, b_r = make_curved_branch(rng, p0, d, blen, 0.16, 0.048, segs=6, gnarl=0.11, droop=0.08)
        bark.add_tube(b_pts, b_r, 5, np.linspace(0.16, 0.50, len(b_pts)), np.linspace(0.30, 0.60, len(b_pts)), int(rng.integers(0, 255)))
        nodes.append((b_pts[-1].copy(), rng.uniform(0.82, 1.18), 0.76))
        nodes.append((b_pts[-2].copy(), rng.uniform(0.72, 1.04), 0.66))
        nodes.append((b_pts[2].copy(), rng.uniform(0.62, 0.88), 0.52))

        for _ in range(5):
            sp = b_pts[rng.integers(1, len(b_pts))]
            sang = ang + rng.uniform(-0.86, 0.86)
            selev = rng.uniform(0.08, 0.72)
            sd = np.array([math.cos(sang) * math.cos(selev), math.sin(selev), math.sin(sang) * math.cos(selev)], dtype=np.float32)
            s_pts, s_r = make_curved_branch(rng, sp, sd, rng.uniform(1.4, 2.4), 0.065, 0.020, segs=4, gnarl=0.14, droop=0.05)
            bark.add_tube(s_pts, s_r, 4, np.linspace(0.40, 0.78, len(s_pts)), np.linspace(0.30, 0.66, len(s_pts)), int(rng.integers(0, 255)))
            nodes.append((s_pts[-1].copy(), rng.uniform(0.68, 1.02), 0.84))
            nodes.append((s_pts[len(s_pts) // 2].copy(), rng.uniform(0.58, 0.86), 0.74))

    # Inner-crown heart nodes so the Y-fork center is lushly clothed in overlapping autumn foliage
    for ci in range(6):
        cang = ci * (math.tau / 6.0) + 0.3
        cr = 1.2 + 0.5 * (ci % 2)
        cy = 5.4 + ci * 0.95
        nodes.append((np.array([math.cos(cang) * cr, cy, math.sin(cang) * cr], dtype=np.float32), 1.15, 0.65))

    scatter_clusters_on_nodes(
        rng, leaf, nodes, total_clusters=10400, scale_range=(0.28, 0.44),
        crown_center=np.array([0.0, 7.8, 0.0], dtype=np.float32),
        crown_bottom=2.6, crown_top=13.9, style="broadleaf", flat_y=0.78, min_ao=0.18,
    )
    return bark, leaf


def build_valais_apricot(seed: int) -> tuple[MeshBuilder, MeshBuilder]:
    """Archetype 11: Valais Apricot / Orchard Tree (Prunus armeniaca 'Luizet'), ~36K tris.
    Low-trunked, gnarled open-vase goblet orchard tree for lower Rhone valley & Clavau edges
    (radius ~3.5m, canonical height ~7.5m)."""
    rng = np.random.default_rng(seed)
    bark, leaf = MeshBuilder(), MeshBuilder()
    nodes: list[tuple[np.ndarray, float, float]] = []

    trunk_pts, trunk_r = make_curved_branch(
        rng, np.array([0.0, -0.4, 0.0]), np.array([0.06, 1.0, -0.04]), 2.4, 0.26, 0.16, segs=5, gnarl=0.16
    )
    trunk_r[0] *= 1.26
    bark.add_tube(trunk_pts, trunk_r, 7, np.linspace(0.0, 0.12, len(trunk_pts)), np.linspace(0.28, 0.48, len(trunk_pts)), 210)

    # 6 open-vase goblet scaffold limbs (pruned Valais orchard habit)
    for i in range(6):
        ang = i * (math.tau / 6.0) + rng.uniform(-0.28, 0.28)
        elev = rng.uniform(0.42, 0.78)
        p0 = trunk_pts[rng.integers(2, len(trunk_pts))]
        d = np.array([math.cos(ang) * math.cos(elev), math.sin(elev), math.sin(ang) * math.cos(elev)], dtype=np.float32)
        blen = rng.uniform(2.0, 3.0)
        b_pts, b_r = make_curved_branch(rng, p0, d, blen, 0.11, 0.036, segs=5, gnarl=0.22, droop=0.08)
        bark.add_tube(b_pts, b_r, 5, np.linspace(0.14, 0.48, len(b_pts)), np.linspace(0.28, 0.58, len(b_pts)), int(rng.integers(0, 255)))
        nodes.append((b_pts[-1].copy(), rng.uniform(0.48, 0.72), 0.72))
        nodes.append((b_pts[-2].copy(), rng.uniform(0.42, 0.64), 0.62))

        for _ in range(4):
            sp = b_pts[rng.integers(1, len(b_pts))]
            sang = ang + rng.uniform(-0.95, 0.95)
            selev = rng.uniform(0.15, 0.76)
            sd = np.array([math.cos(sang) * math.cos(selev), math.sin(selev), math.sin(sang) * math.cos(selev)], dtype=np.float32)
            s_pts, s_r = make_curved_branch(rng, sp, sd, rng.uniform(0.9, 1.6), 0.048, 0.014, segs=4, gnarl=0.24)
            bark.add_tube(s_pts, s_r, 3, np.linspace(0.38, 0.78, len(s_pts)), np.linspace(0.26, 0.64, len(s_pts)), int(rng.integers(0, 255)))
            nodes.append((s_pts[-1].copy(), rng.uniform(0.40, 0.65), 0.84))
            nodes.append((s_pts[len(s_pts) // 2].copy(), rng.uniform(0.36, 0.56), 0.74))

    scatter_clusters_on_nodes(
        rng, leaf, nodes, total_clusters=5400, scale_range=(0.16, 0.27),
        crown_center=np.array([0.0, 4.6, 0.0], dtype=np.float32),
        crown_bottom=1.8, crown_top=7.4, style="broadleaf", flat_y=0.68, min_ao=0.18,
    )
    return bark, leaf


def normalize_species_height(bark: MeshBuilder, leaf: MeshBuilder, target_height: float = 14.0, max_xz: float = 9.0) -> None:
    """Normalize species geometry uniformly so crown top sits at y = target_height and XZ stays within [-max_xz, +max_xz]."""
    all_pos = bark._pos + leaf._pos
    max_y = max(float(arr[:, 1].max()) for arr in all_pos)
    if max_y <= 1e-3:
        return
    scale_y = target_height / max_y
    for arr in all_pos:
        arr *= scale_y
    cur_xz = max(float(np.abs(arr[:, [0, 2]]).max()) for arr in all_pos)
    if cur_xz > max_xz:
        xz_s = max_xz / cur_xz
        for arr in all_pos:
            arr[:, 0] *= xz_s
            arr[:, 2] *= xz_s


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument(
        "--clod-bake",
        type=Path,
        default=Path(r"F:\Temp\clod_bake_build\Release\clod_bake.exe"),
    )
    parser.add_argument(
        "--sion-dir",
        type=Path,
        default=Path(__file__).resolve().parents[3] / "assets" / "maps" / "sion",
    )
    args = parser.parse_args()

    t0 = time.perf_counter()
    species_defs = [
        (0, "downy_oak", 104729, build_downy_oak, 14.0, 4.8),
        (1, "scots_pine", 209317, build_scots_pine, 14.5, 4.0),
        (2, "valais_spruce", 314159, build_valais_spruce, 15.0, 3.4),
        (3, "riparian_poplar", 418923, build_riparian_poplar, 14.5, 4.4),
        (4, "xeric_scrub", 523741, build_xeric_scrub, 4.2, 2.2),
        (5, "orchard_fringe", 628319, build_orchard_fringe, 14.0, 4.4),
        (6, "bare_winter_deciduous", 733151, build_bare_winter_deciduous, 14.2, 4.6),
        (7, "atlas_cedar", 837913, build_atlas_cedar, 14.5, 7.6),
        (8, "italian_cypress", 942701, build_italian_cypress, 15.0, 2.10),
        (9, "weeping_willow", 1047517, build_weeping_willow, 13.5, 5.8),
        (10, "boulevard_plane", 1152331, build_boulevard_plane, 14.0, 5.8),
        (11, "valais_apricot", 1257149, build_valais_apricot, 7.5, 3.8),
    ]

    out_clod = args.sion_dir / "foliage_species.clod"
    out_meta = args.sion_dir / "foliage_species_meta.json"

    with tempfile.TemporaryDirectory(prefix="rtd_foliage_pack_") as tmp:
        tmp_dir = Path(tmp)
        entries = []
        total_tris = 0

        for arch_idx, name, seed, builder_fn, target_h, max_xz in species_defs:
            bark, leaf = builder_fn(seed)
            normalize_species_height(bark, leaf, target_height=target_h, max_xz=max_xz)

            bark_bytes, bv, bt = bark.build_rfol_bytes(is_leaf=False)
            leaf_bytes, lv, lt = leaf.build_rfol_bytes(is_leaf=True)
            bark_path = tmp_dir / f"arch{arch_idx}_{name}_bark.rfol"
            leaf_path = tmp_dir / f"arch{arch_idx}_{name}_leaf.rfol"
            bark_path.write_bytes(bark_bytes)
            leaf_path.write_bytes(leaf_bytes)

            entries.append({"archetypeIdx": arch_idx, "name": name, "path": str(bark_path)})
            entries.append({"archetypeIdx": arch_idx, "name": name, "path": str(leaf_path)})
            sp_tris = bt + lt
            total_tris += sp_tris
            print(f"  [FoliageGen] arch={arch_idx} {name:16s}: bark={bt:6,d} tris, leaf={lt:6,d} tris -> total={sp_tris:6,d} tris ({bv + lv:6,d} verts)")

        manifest_path = tmp_dir / "foliage_manifest.json"
        manifest_path.write_text(json.dumps({"entries": entries}, indent=2), encoding="utf-8")

        print(f"[FoliageClod] Total generated LOD0 triangles across {len(species_defs)} species: {total_tris:,d}. Invoking clod_bake...")
        cmd = [
            str(args.clod_bake),
            "--foliage-pack", str(manifest_path),
            "-o", str(out_clod),
            "--meta-out", str(out_meta),
            "--partition-size", "16",
        ]
        subprocess.run(cmd, check=True)

    dt = time.perf_counter() - t0
    clod_sz = out_clod.stat().st_size
    print(f"[FoliageClod] Done in {dt:.2f}s -> {out_clod} ({clod_sz:,d} B = {clod_sz / (1024 * 1024):.2f} MiB)")
    print(out_meta.read_text(encoding="utf-8"))


if __name__ == "__main__":
    main()
