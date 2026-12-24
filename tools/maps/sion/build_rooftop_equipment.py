#!/usr/bin/env python3
r"""Wave 7-A Blender 5.3.1 generator & flat-roof placement builder for Sion's
Commercial & Industrial Rooftop Equipment, Solar & Skylight Pack.

Outputs:
  - assets/kits/sion/props/rooftop_equipment/roof_hvac_chiller_unit.glb
  - assets/kits/sion/props/rooftop_equipment/roof_ductwork_vent_cluster.glb
  - assets/kits/sion/props/rooftop_equipment/roof_solar_pv_array.glb
  - assets/kits/sion/props/rooftop_equipment/roof_penthouse_access_shed.glb
  - assets/kits/sion/props/rooftop_equipment/roof_glass_atrium_skylight.glb
  - assets/kits/sion/props/rooftop_equipment/roof_telecom_mast_dishes.glb
  - assets/kits/sion/props/rooftop_equipment/placements.json

Contracts:
  - Embedded JPEG PBR only (<= 1.4 MiB total, zero Draco/meshopt/KTX2, doubleSided=false).
  - Glass material strictly named `window_glass` (no embedded texture, alphaMode=BLEND).
  - Exact flat-roof grounding (grounding="absolute") on genuine non-pitched RCGA flat roofs
    (ny >= 0.96, skipping all 32 replaces_cga_bids, OldTown/Fortress/Clavau, and bid=103).
  - >= 1.80 m polygon edge inset, 9/9 raw-triangle probes, max_y_delta <= 0.10 m,
    >= 1.20 m clearance from higher stepbacks/walls, and >= 5.0 m clearance from ALL
    procedural kit rooftop HVAC anchors (`SionTileMeshStaging.StageRoofAccessories`).

Usage:
  1) Build GLBs + previews (Blender 5.3.1):
     blender --background --factory-startup --python tools/maps/sion/build_rooftop_equipment.py -- \
       --preview-dir <out_dir>
  2) Build & verify placements.json (Python venv with numpy/scipy/shapely):
     F:\Temp\sion-venv\Scripts\python.exe tools/maps/sion/build_rooftop_equipment.py --place-only
"""

import os
import sys
import math
import json
import pathlib
import tempfile
import argparse
if '--place-only' not in sys.argv:
    import bpy
    import bmesh
    from mathutils import Vector, Matrix, Euler
    import numpy as np

WT = str(pathlib.Path(__file__).resolve().parents[3])
OUT_GLB_DIR = os.path.join(WT, "assets", "kits", "sion", "props", "rooftop_equipment")
SCRATCH_DIR = os.path.join(tempfile.gettempdir(), "sion_rooftop_equipment_build")
TEX_DIR = os.path.join(SCRATCH_DIR, "textures")
RENDER_DIR = SCRATCH_DIR

# ---------------------------------------------------------------------------
# Procedural tileable PBR texture synthesis (saved as JPEG for lean GLBs)
# ---------------------------------------------------------------------------
def _rng_fbm(n, freq, octaves=4, seed=42):
    rng = np.random.default_rng(seed)
    acc = np.zeros((n, n), dtype=np.float32)
    amp = 1.0
    norm = 0.0
    yy, xx = np.mgrid[0:n, 0:n].astype(np.float32) / n
    for o in range(octaves):
        f = freq * (2 ** o)
        grid = rng.random((f, f), dtype=np.float32)
        gx = xx * f
        gy = yy * f
        ix = np.floor(gx).astype(np.int32) % f
        iy = np.floor(gy).astype(np.int32) % f
        fx = gx - np.floor(gx)
        fy = gy - np.floor(gy)
        sx = fx * fx * (3 - 2 * fx)
        sy = fy * fy * (3 - 2 * fy)
        ix1 = (ix + 1) % f
        iy1 = (iy + 1) % f
        v00 = grid[iy, ix]
        v10 = grid[iy, ix1]
        v01 = grid[iy1, ix]
        v11 = grid[iy1, ix1]
        v = (v00 * (1 - sx) + v10 * sx) * (1 - sy) + (v01 * (1 - sx) + v11 * sx) * sy
        acc += v * amp
        norm += amp
        amp *= 0.5
    return acc / norm

def _height_to_normal(h, strength=2.5):
    dx = (np.roll(h, -1, axis=1) - np.roll(h, 1, axis=1)) * strength
    dy = (np.roll(h, -1, axis=0) - np.roll(h, 1, axis=0)) * strength
    nz = np.ones_like(h)
    inv = 1.0 / np.sqrt(dx * dx + dy * dy + nz * nz)
    r = np.clip(0.5 - 0.5 * dx * inv, 0.0, 1.0)
    g = np.clip(0.5 + 0.5 * dy * inv, 0.0, 1.0)
    b = np.clip(0.5 + 0.5 * nz * inv, 0.0, 1.0)
    return np.stack([r, g, b], axis=-1)

def save_jpg(arr_rgb, filename, quality=85, is_non_color=False):
    path = os.path.join(TEX_DIR, filename)
    h, w, _ = arr_rgb.shape
    rgba = np.ones((h, w, 4), dtype=np.float32)
    # Blender image pixels are bottom-to-top
    rgba[:, :, :3] = np.clip(arr_rgb[::-1, :, :], 0.0, 1.0)
    img = bpy.data.images.new(filename, width=w, height=h, alpha=False)
    img.colorspace_settings.name = "Non-Color" if is_non_color else "sRGB"
    img.pixels.foreach_set(rgba.ravel())
    # Use Standard/None color management on save_render so textures aren't AgX-crushed
    img.filepath_raw = path
    img.file_format = "JPEG"
    scene = bpy.context.scene
    old_fmt = scene.render.image_settings.file_format
    old_q = scene.render.image_settings.quality
    old_vt = scene.view_settings.view_transform
    old_look = scene.view_settings.look
    scene.render.image_settings.file_format = "JPEG"
    scene.render.image_settings.quality = quality
    scene.view_settings.view_transform = "Raw" if is_non_color else "Standard"
    scene.view_settings.look = "None"
    img.save_render(path, scene=scene)
    scene.view_settings.view_transform = old_vt
    scene.view_settings.look = old_look
    scene.render.image_settings.file_format = old_fmt
    scene.render.image_settings.quality = old_q
    bpy.data.images.remove(img)
    return path

def generate_textures():
    paths = {}
    # 1. Galvanized steel (spangle + subtle seam/streak weathering) 256x256
    n = 256
    f1 = _rng_fbm(n, 6, 4, seed=11)
    f2 = _rng_fbm(n, 24, 3, seed=12)
    spangle = _rng_fbm(n, 48, 2, seed=13)
    yy, xx = np.mgrid[0:n, 0:n].astype(np.float32) / n
    streak = _rng_fbm(n, 8, 2, seed=14)
    lum = 0.62 + (f1 - 0.5) * 0.14 + (spangle - 0.5) * 0.12 - np.clip(streak - 0.55, 0, 1) * 0.18
    # subtle panel seam (soft, realistic sheet lap — no harsh black cross on big roofs)
    seam = ((xx < 0.010) | (xx > 0.990) | (yy < 0.010) | (yy > 0.990)).astype(np.float32)
    lum = lum * (1.0 - 0.10 * seam)
    rgb = np.stack([lum * 0.97, lum * 0.99, lum * 1.03], axis=-1)
    paths["galv_alb"] = save_jpg(rgb, "galv_alb.jpg", quality=82)
    hmap = 0.55 + (f2 - 0.5) * 0.18 + (spangle - 0.5) * 0.10 - 0.22 * seam
    paths["galv_nrm"] = save_jpg(_height_to_normal(hmap, 2.2), "galv_nrm.jpg", quality=78, is_non_color=True)

    # 2. Weathered concrete curb (light-warm Alpine grey, pitted, aggregate speckle) 256x256
    f1 = _rng_fbm(n, 4, 4, seed=21)
    f2 = _rng_fbm(n, 20, 3, seed=22)
    grit = np.random.default_rng(23).random((n, n), dtype=np.float32)
    lum = 0.56 + (f1 - 0.5) * 0.18 + (f2 - 0.5) * 0.12 + (grit - 0.5) * 0.08
    # mild base dampness band along bottom
    rgb = np.stack([lum * 1.01, lum * 0.99, lum * 0.94], axis=-1)
    paths["conc_alb"] = save_jpg(rgb, "conc_alb.jpg", quality=80)
    paths["conc_nrm"] = save_jpg(_height_to_normal(0.5 + (f2 - 0.5) * 0.4 + (grit - 0.5) * 0.25, 2.8), "conc_nrm.jpg", quality=75, is_non_color=True)

    # 3. Corrugated dark-slate architectural cladding 256x256
    rib = 0.5 + 0.5 * np.sin(xx * 2.0 * math.pi * 16.0)
    rib_sharp = np.clip((rib - 0.35) / 0.30, 0.0, 1.0)
    w = _rng_fbm(n, 6, 3, seed=31)
    lum = 0.30 + rib_sharp * 0.09 + (w - 0.5) * 0.08
    # vertical rain dirt at top/bottom edges
    rgb = np.stack([lum * 0.96, lum * 1.00, lum * 1.05], axis=-1)
    paths["corr_alb"] = save_jpg(rgb, "corr_alb.jpg", quality=82)
    paths["corr_nrm"] = save_jpg(_height_to_normal(rib_sharp * 0.8 + (w - 0.5) * 0.08, 4.0), "corr_nrm.jpg", quality=78, is_non_color=True)

    # 4. Dark louvered HVAC intake slats 256x256
    slat_phase = (yy * 18.0) % 1.0
    slat_h = np.where(slat_phase < 0.72, 0.15 + 0.80 * (slat_phase / 0.72), 0.05)
    frame = ((xx < 0.06) | (xx > 0.94) | (yy < 0.06) | (yy > 0.94)).astype(np.float32)
    slat_h = np.where(frame > 0.5, 0.92, slat_h)
    wn = _rng_fbm(n, 10, 2, seed=41)
    lum = 0.12 + slat_h * 0.24 + (wn - 0.5) * 0.04
    rgb = np.stack([lum * 0.95, lum * 0.98, lum * 1.04], axis=-1)
    paths["louver_alb"] = save_jpg(rgb, "louver_alb.jpg", quality=82)
    paths["louver_nrm"] = save_jpg(_height_to_normal(slat_h, 5.0), "louver_nrm.jpg", quality=78, is_non_color=True)

    # 5. Monocrystalline Swiss Solar PV panel 512x512 (RICH blue silicon cells + silver busbars!)
    npv = 512
    py, px = np.mgrid[0:npv, 0:npv].astype(np.float32) / npv
    cols, rows = 6, 10
    cx = (px * cols) % 1.0
    cy = (py * rows) % 1.0
    # cell gap (subtle silver-blue backsheet so panels stay rich deep PV navy from the air!)
    gap = ((cx < 0.032) | (cx > 0.968) | (cy < 0.035) | (cy > 0.965))
    # monocrystalline chamfered corner diamonds
    dx_c = np.minimum(cx, 1.0 - cx)
    dy_c = np.minimum(cy, 1.0 - cy)
    chamfer = (dx_c + dy_c) < 0.115
    # thin silver busbars (2 vertical per cell) + ultra-fine horizontal fingers
    bus = ((np.abs(cx - 0.30) < 0.008) | (np.abs(cx - 0.70) < 0.008)) & (~gap)
    finger = (((cy * 10.0) % 1.0) < 0.05) & (~gap)
    # subtle per-cell tint variation so array reads real from the air
    ci = np.floor(px * cols).astype(np.int32)
    rj = np.floor(py * rows).astype(np.int32)
    rng = np.random.default_rng(55)
    cell_var = rng.uniform(-0.018, 0.018, (rows, cols))[rj, ci]
    sky_grad = (py - 0.5) * 0.030

    r = np.full((npv, npv), 0.025, dtype=np.float32) + cell_var * 0.4 + sky_grad * 0.4
    g = np.full((npv, npv), 0.062, dtype=np.float32) + cell_var * 0.6 + sky_grad * 0.7
    b = np.full((npv, npv), 0.185, dtype=np.float32) + cell_var * 1.3 + sky_grad * 1.2
    # fingers gently lift deep navy
    r = np.where(finger, r * 0.88 + 0.05, r)
    g = np.where(finger, g * 0.88 + 0.07, g)
    b = np.where(finger, b * 0.88 + 0.11, b)
    # silver busbars
    r = np.where(bus, 0.52, r)
    g = np.where(bus, 0.56, g)
    b = np.where(bus, 0.64, b)
    # subtle backsheet gaps & diamond chamfers
    ws = gap | chamfer
    r = np.where(ws, 0.58, r)
    g = np.where(ws, 0.62, g)
    b = np.where(ws, 0.69, b)
    # crisp anodized aluminum border around whole panel
    border = (px < 0.026) | (px > 0.974) | (py < 0.020) | (py > 0.980)
    r = np.where(border, 0.72, r)
    g = np.where(border, 0.75, g)
    b = np.where(border, 0.78, b)
    paths["solar_alb"] = save_jpg(np.stack([r, g, b], axis=-1), "solar_alb.jpg", quality=88)

    # 6. Anthracite powder-coated metal (skylight mullions, fan shrouds, trim) 256x256
    fa = _rng_fbm(n, 8, 3, seed=61)
    fg = np.random.default_rng(62).random((n, n), dtype=np.float32)
    lum = 0.16 + (fa - 0.5) * 0.06 + (fg - 0.5) * 0.025
    paths["anth_alb"] = save_jpg(np.stack([lum * 0.95, lum * 0.98, lum * 1.05], axis=-1), "anth_alb.jpg", quality=80)

    # 7. Painted HVAC/telecom cabinet light warm-grey with crisp service accent 256x256
    fc = _rng_fbm(n, 6, 3, seed=71)
    lum = 0.76 + (fc - 0.5) * 0.08
    # subtle border groove
    groove = ((xx < 0.03) | (xx > 0.97) | (yy < 0.03) | (yy > 0.97)).astype(np.float32)
    lum *= (1.0 - 0.18 * groove)
    paths["cab_alb"] = save_jpg(np.stack([lum * 0.99, lum * 1.00, lum * 0.97], axis=-1), "cab_alb.jpg", quality=82)

    # 8. Red aviation warning accent / isolator switch 128x128
    ns = 128
    fr = _rng_fbm(ns, 4, 2, seed=81)
    rgb = np.stack([0.82 + (fr - 0.5) * 0.08, 0.14 + (fr - 0.5) * 0.04, 0.12 + (fr - 0.5) * 0.04], axis=-1)
    paths["red_alb"] = save_jpg(rgb, "red_alb.jpg", quality=80)

    # 9. Duct standing-seam ribbed galvanized 256x256
    f_d = _rng_fbm(n, 8, 3, seed=91)
    seam_d = ((xx < 0.04) | (xx > 0.96) | (np.abs(xx - 0.5) < 0.025)).astype(np.float32)
    lum = 0.67 + (f_d - 0.5) * 0.12 - 0.18 * seam_d
    paths["duct_alb"] = save_jpg(np.stack([lum * 0.98, lum * 1.00, lum * 1.03], axis=-1), "duct_alb.jpg", quality=82)
    paths["duct_nrm"] = save_jpg(_height_to_normal(0.5 + (f_d - 0.5) * 0.15 + 0.45 * seam_d, 3.0), "duct_nrm.jpg", quality=78, is_non_color=True)

    return paths

# ---------------------------------------------------------------------------
# Material helpers
# ---------------------------------------------------------------------------
_MAT_CACHE = {}

def load_img_cached(path, non_color=False):
    name = os.path.basename(path)
    if name in bpy.data.images:
        img = bpy.data.images[name]
    else:
        img = bpy.data.images.load(path)
    img.colorspace_settings.name = "Non-Color" if non_color else "sRGB"
    return img

def make_pbr_mat(name, alb_path, metallic=0.0, roughness=0.6, nrm_path=None, nrm_strength=0.9, tint=(1,1,1,1)):
    if name in _MAT_CACHE:
        return _MAT_CACHE[name]
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    mat.use_backface_culling = True
    nt = mat.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    bsdf.inputs["Metallic"].default_value = metallic
    bsdf.inputs["Roughness"].default_value = roughness
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])

    tex_alb = nt.nodes.new("ShaderNodeTexImage")
    tex_alb.image = load_img_cached(alb_path, non_color=False)
    if tint != (1,1,1,1):
        mix = nt.nodes.new("ShaderNodeMix")
        mix.data_type = "RGBA"
        mix.blend_type = "MULTIPLY"
        mix.inputs["Factor"].default_value = 1.0
        mix.inputs[7].default_value = tint
        nt.links.new(tex_alb.outputs["Color"], mix.inputs[6])
        nt.links.new(mix.outputs[2], bsdf.inputs["Base Color"])
    else:
        nt.links.new(tex_alb.outputs["Color"], bsdf.inputs["Base Color"])

    if nrm_path:
        tex_nrm = nt.nodes.new("ShaderNodeTexImage")
        tex_nrm.image = load_img_cached(nrm_path, non_color=True)
        nm = nt.nodes.new("ShaderNodeNormalMap")
        nm.inputs["Strength"].default_value = nrm_strength
        nt.links.new(tex_nrm.outputs["Color"], nm.inputs["Color"])
        nt.links.new(nm.outputs["Normal"], bsdf.inputs["Normal"])

    _MAT_CACHE[name] = mat
    return mat

def make_glass_mat():
    # EXACT contract: material name MUST be "window_glass" with NO embedded textures
    # so SionCuratedPropsRenderer hits BuildWeatheredMaterial("window_glass")!
    name = "window_glass"
    if name in _MAT_CACHE:
        return _MAT_CACHE[name]
    mat = bpy.data.materials.new(name)
    mat.use_nodes = True
    mat.use_backface_culling = True  # doubleSided=false in glTF export!
    nt = mat.node_tree
    nt.nodes.clear()
    out = nt.nodes.new("ShaderNodeOutputMaterial")
    bsdf = nt.nodes.new("ShaderNodeBsdfPrincipled")
    bsdf.inputs["Base Color"].default_value = (0.42, 0.62, 0.72, 1.0)
    bsdf.inputs["Roughness"].default_value = 0.08
    bsdf.inputs["Metallic"].default_value = 0.06
    bsdf.inputs["Alpha"].default_value = 0.38
    nt.links.new(bsdf.outputs["BSDF"], out.inputs["Surface"])
    mat.blend_method = "BLEND" if hasattr(mat, "blend_method") else "OPAQUE"
    _MAT_CACHE[name] = mat
    return mat

# ---------------------------------------------------------------------------
# Geometry helpers (bmesh box-UV metric projection, crisp normals)
# ---------------------------------------------------------------------------
def clear_scene():
    bpy.ops.wm.read_factory_settings(use_empty=True)
    _MAT_CACHE.clear()

def create_mesh_obj(name, bm, mat, uv_scale=0.5, unit_uv_top=False):
    bmesh.ops.triangulate(bm, faces=bm.faces[:])
    uv_layer = bm.loops.layers.uv.verify()
    for f in bm.faces:
        n = f.normal
        ax, ay, az = abs(n.x), abs(n.y), abs(n.z)
        for loop in f.loops:
            co = loop.vert.co
            if unit_uv_top:
                # Caller assigns explicit UVs separately
                pass
            elif az >= ax and az >= ay:
                loop[uv_layer].uv = (co.x * uv_scale, co.y * uv_scale)
            elif ax >= ay:
                loop[uv_layer].uv = (co.y * uv_scale, co.z * uv_scale)
            else:
                loop[uv_layer].uv = (co.x * uv_scale, co.z * uv_scale)
    mesh = bpy.data.meshes.new(name)
    bm.to_mesh(mesh)
    bm.free()
    obj = bpy.data.objects.new(name, mesh)
    obj.data.materials.append(mat)
    bpy.context.collection.objects.link(obj)
    return obj

def add_box(bm, cx, cy, cz, sx, sy, sz, rot_euler=None, bevel=0.0):
    m = Matrix.Translation((cx, cy, cz))
    if rot_euler is not None:
        m = m @ Euler(rot_euler, "XYZ").to_matrix().to_4x4()
    m = m @ Matrix.Diagonal((sx, sy, sz, 1.0))
    ret = bmesh.ops.create_cube(bm, size=1.0, matrix=m)
    if bevel > 0.0:
        verts = ret["verts"]
        edges = list({e for v in verts for e in v.link_edges})
        bmesh.ops.bevel(bm, geom=edges, offset=bevel, segments=1, affect="EDGES", clamp_overlap=True)
    return ret["verts"]

def add_cyl(bm, cx, cy, cz, r, h, segs=16, rot_euler=None, cap=True, r_top=None):
    m = Matrix.Translation((cx, cy, cz))
    if rot_euler is not None:
        m = m @ Euler(rot_euler, "XYZ").to_matrix().to_4x4()
    rt = r if r_top is None else r_top
    ret = bmesh.ops.create_cone(bm, cap_ends=cap, cap_tris=False, segments=segs, radius1=r, radius2=rt, depth=h, matrix=m)
    return ret["verts"]

def add_ring_collar(bm, cx, cy, cz, r_out, r_in, h, segs=20):
    verts_top_out, verts_top_in = [], []
    verts_bot_out, verts_bot_in = [], []
    for i in range(segs):
        a = 2.0 * math.pi * i / segs
        ca, sa = math.cos(a), math.sin(a)
        verts_top_out.append(bm.verts.new((cx + r_out * ca, cy + r_out * sa, cz + h * 0.5)))
        verts_top_in.append(bm.verts.new((cx + r_in * ca, cy + r_in * sa, cz + h * 0.5)))
        verts_bot_out.append(bm.verts.new((cx + r_out * ca, cy + r_out * sa, cz - h * 0.5)))
        verts_bot_in.append(bm.verts.new((cx + r_in * ca, cy + r_in * sa, cz - h * 0.5)))
    for i in range(segs):
        j = (i + 1) % segs
        bm.faces.new([verts_bot_out[i], verts_bot_out[j], verts_top_out[j], verts_top_out[i]])
        bm.faces.new([verts_top_in[i], verts_top_in[j], verts_bot_in[j], verts_bot_in[i]])
        bm.faces.new([verts_top_out[i], verts_top_out[j], verts_top_in[j], verts_top_in[i]])
        bm.faces.new([verts_bot_in[i], verts_bot_in[j], verts_bot_out[j], verts_bot_out[i]])

def add_panel_uv_quad(bm, uv_layer, p0, p1, p2, p3, u0=0.0, v0=0.0, u1=1.0, v1=1.0):
    v_0 = bm.verts.new(p0)
    v_1 = bm.verts.new(p1)
    v_2 = bm.verts.new(p2)
    v_3 = bm.verts.new(p3)
    f = bm.faces.new([v_0, v_1, v_2, v_3])
    uvs = [(u0, v0), (u1, v0), (u1, v1), (u0, v1)]
    for loop, uv in zip(f.loops, uvs):
        loop[uv_layer].uv = uv

def export_glb(filename, objs):
    bpy.ops.object.select_all(action="DESELECT")
    for o in objs:
        o.select_set(True)
    bpy.context.view_layer.objects.active = objs[0]
    out_path = os.path.join(OUT_GLB_DIR, filename)
    bpy.ops.export_scene.gltf(
        filepath=out_path,
        export_format="GLB",
        use_selection=True,
        export_yup=True,
        export_apply=True,
        export_texcoords=True,
        export_normals=True,
        export_materials="EXPORT",
        export_image_format="JPEG",
        export_image_quality=84,
        export_draco_mesh_compression_enable=False,
    )
    sz = os.path.getsize(out_path)
    print(f"EXPORTED {filename}: {sz:,} bytes ({sz/1024:.1f} KiB)")
    return out_path, sz

def make_common_mats(tex):
    return {
        "galv": make_pbr_mat("RoofGalvSteel", tex["galv_alb"], metallic=0.78, roughness=0.40, nrm_path=tex["galv_nrm"], nrm_strength=0.65),
        "duct": make_pbr_mat("RoofDuctSteel", tex["duct_alb"], metallic=0.74, roughness=0.44, nrm_path=tex["duct_nrm"], nrm_strength=0.75),
        "conc": make_pbr_mat("RoofConcrete", tex["conc_alb"], metallic=0.02, roughness=0.88, nrm_path=tex["conc_nrm"], nrm_strength=0.85),
        "corr": make_pbr_mat("RoofCorrugated", tex["corr_alb"], metallic=0.35, roughness=0.58, nrm_path=tex["corr_nrm"], nrm_strength=1.0),
        "louver": make_pbr_mat("RoofLouver", tex["louver_alb"], metallic=0.45, roughness=0.56, nrm_path=tex["louver_nrm"], nrm_strength=1.15),
        "solar": make_pbr_mat("RoofSolarPV", tex["solar_alb"], metallic=0.28, roughness=0.14),
        "anth": make_pbr_mat("RoofAnthracite", tex["anth_alb"], metallic=0.62, roughness=0.38),
        "cab": make_pbr_mat("RoofCabinet", tex["cab_alb"], metallic=0.22, roughness=0.46),
        "red": make_pbr_mat("RoofAccentRed", tex["red_alb"], metallic=0.15, roughness=0.38),
        "glass": make_glass_mat(),
    }

# ---------------------------------------------------------------------------
# 1. roof_hvac_chiller_unit.glb  (5.2 x 3.0 m, h=2.45 m, skirt -0.25 m)
# ---------------------------------------------------------------------------
def build_hvac_chiller(tex):
    clear_scene()
    m = make_common_mats(tex)
    objs = []

    # Concrete vibration curbs skirted -0.25 m
    bm = bmesh.new()
    for yy in (-1.05, 1.05):
        add_box(bm, 0.0, yy, -0.02, 5.10, 0.48, 0.46, bevel=0.025)
    # central equipment pad slab
    add_box(bm, 0.0, 0.0, 0.02, 4.90, 2.35, 0.14, bevel=0.02)
    objs.append(create_mesh_obj("HvacCurbs", bm, m["conc"], uv_scale=0.5))

    # Galvanized steel frame, housing, corner flanges, manifolds, fan cowls
    bm = bmesh.new()
    # I-beam skid rails
    for yy in (-1.05, 1.05):
        add_box(bm, 0.0, yy, 0.28, 4.95, 0.16, 0.14)
    # Main cabinet body (two bays)
    add_box(bm, -0.25, 0.0, 1.08, 3.85, 2.22, 1.46, bevel=0.03)
    # Raised top deck rim
    add_box(bm, -0.25, 0.0, 1.85, 3.94, 2.30, 0.10, bevel=0.015)
    # Vertical bolted divider mullions on front/back
    for xx in (-2.12, -1.15, -0.25, 0.65, 1.62):
        add_box(bm, xx, -1.12, 1.08, 0.08, 0.05, 1.44)
        add_box(bm, xx, 1.12, 1.08, 0.08, 0.05, 1.44)
    # Side insulated compressor/header manifold on +X end
    add_box(bm, 1.98, 0.0, 0.88, 0.66, 1.65, 1.02, bevel=0.02)
    add_cyl(bm, 2.15, -0.45, 1.62, 0.09, 0.62, segs=12)
    add_cyl(bm, 2.15, 0.45, 1.56, 0.075, 0.50, segs=12)
    add_cyl(bm, 1.88, -0.45, 1.82, 0.085, 0.55, segs=12, rot_euler=(0, math.pi / 2, 0))
    # Horizontal roof conduit pipe
    add_cyl(bm, 1.98, 0.0, 1.52, 0.11, 1.25, segs=12, rot_euler=(math.pi / 2, 0, 0))
    # Access panel doors (recessed feel via proud frame strips)
    add_box(bm, 1.69, 0.35, 1.02, 0.04, 0.72, 1.12)
    # Two raised fan shroud rings on top
    for fx in (-1.15, 0.60):
        add_ring_collar(bm, fx, 0.0, 2.12, 0.82, 0.70, 0.46, segs=24)
        add_ring_collar(bm, fx, 0.0, 2.38, 0.87, 0.69, 0.08, segs=24)
    objs.append(create_mesh_obj("HvacBody", bm, m["galv"], uv_scale=0.38))

    # Louvered intake panels on front and rear faces
    bm = bmesh.new()
    uv_l = bm.loops.layers.uv.verify()
    for side in (-1.0, 1.0):
        y = side * 1.125
        for fx0, fx1 in [(-1.98, -1.26), (-1.02, -0.36), (-0.12, 0.54), (0.78, 1.48)]:
            if side < 0:
                add_panel_uv_quad(bm, uv_l, (fx0, y, 0.52), (fx1, y, 0.52), (fx1, y, 1.64), (fx0, y, 1.64))
            else:
                add_panel_uv_quad(bm, uv_l, (fx1, y, 0.52), (fx0, y, 0.52), (fx0, y, 1.64), (fx1, y, 1.64))
    objs.append(create_mesh_obj("HvacLouvers", bm, m["louver"], unit_uv_top=True))

    # Dark anthracite fan plenums, axial blades, radial safety grilles, service frame
    bm = bmesh.new()
    for fx in (-1.15, 0.60):
        # recessed dark plenum bottom
        add_cyl(bm, fx, 0.0, 1.92, 0.69, 0.06, segs=20)
        # fan motor hub
        add_cyl(bm, fx, 0.0, 2.14, 0.16, 0.24, segs=12)
        # 6 pitched fan blades
        for bi in range(6):
            ang = 2.0 * math.pi * bi / 6.0
            bx = fx + math.cos(ang) * 0.40
            by = math.sin(ang) * 0.40
            add_box(bm, bx, by, 2.14, 0.52, 0.15, 0.025, rot_euler=(0.35, 0.0, ang))
        # safety grille crossbars + outer ring
        for gi in range(4):
            ang = math.pi * gi / 4.0
            add_box(bm, fx, 0.0, 2.41, 1.42, 0.025, 0.022, rot_euler=(0, 0, ang))
        add_ring_collar(bm, fx, 0.0, 2.41, 0.44, 0.415, 0.025, segs=18)
    # vibration corner bumpers
    for xx in (-2.42, 2.42):
        for yy in (-1.05, 1.05):
            add_box(bm, xx, yy, 0.21, 0.22, 0.36, 0.06)
    objs.append(create_mesh_obj("HvacFans", bm, m["anth"], uv_scale=0.6))

    # Control box + red isolator switch
    bm = bmesh.new()
    add_box(bm, 1.98, -0.92, 1.06, 0.46, 0.24, 0.62, bevel=0.015)
    objs.append(create_mesh_obj("HvacCtrl", bm, m["cab"], uv_scale=0.8))

    bm = bmesh.new()
    add_box(bm, 2.06, -1.05, 1.16, 0.10, 0.04, 0.14)
    add_box(bm, -2.02, -1.14, 1.62, 0.22, 0.03, 0.08)
    objs.append(create_mesh_obj("HvacRed", bm, m["red"], uv_scale=2.0))

    return export_glb("roof_hvac_chiller_unit.glb", objs)

# ---------------------------------------------------------------------------
# 2. roof_ductwork_vent_cluster.glb  (6.0 x 2.6 m, h=2.55 m, skirt -0.25 m)
# ---------------------------------------------------------------------------
def build_ductwork_cluster(tex):
    clear_scene()
    m = make_common_mats(tex)
    objs = []

    # Concrete sleepers & curb bases skirted -0.25 m
    bm = bmesh.new()
    for sx in (-2.45, -0.85, 0.75):
        add_box(bm, sx, 0.0, -0.02, 0.38, 1.45, 0.46, bevel=0.02)
    # Equipment riser curb box for turbine vents
    add_box(bm, 1.85, -0.62, 0.18, 0.96, 0.96, 0.86, bevel=0.02)
    add_box(bm, 1.85, 0.62, 0.18, 0.96, 0.96, 0.86, bevel=0.02)
    objs.append(create_mesh_obj("DuctCurbs", bm, m["conc"], uv_scale=0.5))

    # Galvanized flanged rectangular HVAC duct run + riser + exhaust stacks
    bm = bmesh.new()
    # main horizontal rectangular duct
    add_box(bm, -0.95, 0.0, 0.92, 3.80, 0.96, 0.74, bevel=0.02)
    # bolted flange collars along duct
    for fx in (-2.78, -1.86, -0.95, -0.04, 0.88):
        add_box(bm, fx, 0.0, 0.92, 0.08, 1.08, 0.86, bevel=0.01)
    # vertical drop riser down into roof at -X end
    add_box(bm, -2.55, 0.0, 0.18, 0.82, 0.96, 0.88, bevel=0.02)
    # branch side duct heading to +Y
    add_box(bm, -0.50, 0.82, 0.86, 0.68, 0.84, 0.54, bevel=0.015)
    add_box(bm, -0.50, 1.24, 0.86, 0.76, 0.07, 0.62)
    add_box(bm, -0.50, 0.98, 0.25, 0.64, 0.54, 1.02)
    objs.append(create_mesh_obj("DuctRun", bm, m["duct"], uv_scale=0.45))

    # Cylindrical exhaust stacks, rain caps, and spinning turbine cowls
    bm = bmesh.new()
    # support struts under duct
    for sx in (-2.45, -0.85, 0.75):
        for sy in (-0.54, 0.54):
            add_box(bm, sx, sy, 0.39, 0.08, 0.08, 0.42)
        add_box(bm, sx, 0.0, 0.52, 0.10, 1.18, 0.07)
    # 2 cylindrical exhaust stacks with conical rain caps
    for ex, ey, eh, er in [(0.35, -0.55, 1.95, 0.22), (0.35, 0.55, 1.55, 0.17)]:
        add_box(bm, ex, ey, 0.16, er * 3.0, er * 3.0, 0.82)  # curb boot
        add_cyl(bm, ex, ey, 0.55 + eh * 0.5, er, eh, segs=16)
        add_cyl(bm, ex, ey, 0.62, er * 1.32, 0.14, segs=16, r_top=er * 1.02)  # storm collar
        add_cyl(bm, ex, ey, 0.55 + eh + 0.18, er * 1.48, 0.22, segs=16, r_top=0.02)  # rain cap cone
        # 3 cap struts
        for si in range(3):
            a = 2.0 * math.pi * si / 3.0
            add_box(bm, ex + math.cos(a) * er * 0.85, ey + math.sin(a) * er * 0.85, 0.55 + eh + 0.07, 0.03, 0.03, 0.22)
    # 2 spinning turbine cowls (whirlybirds) with tight rounded onion-dome silhouette on +X concrete curbs
    for tx, ty, tr, tz_base in [(1.85, -0.62, 0.36, 0.61), (1.85, 0.62, 0.31, 0.61)]:
        add_cyl(bm, tx, ty, tz_base + 0.14, tr * 0.78, 0.28, segs=16)  # throat collar
        add_cyl(bm, tx, ty, tz_base + 0.44, tr * 0.92, 0.36, segs=18, r_top=tr * 0.96)  # inner turbine core
        add_cyl(bm, tx, ty, tz_base + 0.66, tr * 0.96, 0.10, segs=18, r_top=tr * 0.68)  # shoulder cap
        add_cyl(bm, tx, ty, tz_base + 0.74, tr * 0.66, 0.08, segs=16, r_top=0.06)  # dome apex
        # 14 tight vertical curved fin ribs wrapped closely around turbine drum
        for fi in range(14):
            a = 2.0 * math.pi * fi / 14.0
            fx = tx + math.cos(a) * tr * 0.97
            fy = ty + math.sin(a) * tr * 0.97
            add_box(bm, fx, fy, tz_base + 0.44, 0.055, 0.020, 0.34, rot_euler=(0.0, 0.0, a + 0.35))
        # equatorial stiffening ring
        add_ring_collar(bm, tx, ty, tz_base + 0.44, tr * 1.03, tr * 0.94, 0.04, segs=18)
    # Horizontal steel crossover manifold connecting main duct toward turbine curbs
    add_box(bm, 1.32, -0.58, 0.76, 0.92, 0.36, 0.32)
    add_box(bm, 1.32, 0.58, 0.76, 0.92, 0.36, 0.32)
    objs.append(create_mesh_obj("DuctStacksTurbines", bm, m["galv"], uv_scale=0.6))

    # Dark damper box & cable tray brackets
    bm = bmesh.new()
    add_box(bm, -1.35, -0.58, 0.96, 0.42, 0.22, 0.34, bevel=0.01)
    add_box(bm, 0.85, 0.52, 0.98, 0.36, 0.14, 0.28)
    # intake grille cap on duct end
    add_box(bm, 0.96, 0.0, 0.92, 0.06, 0.88, 0.66)
    objs.append(create_mesh_obj("DuctActuators", bm, m["anth"], uv_scale=0.8))

    return export_glb("roof_ductwork_vent_cluster.glb", objs)

# ---------------------------------------------------------------------------
# 3. roof_solar_pv_array.glb  (7.0 x 4.2 m, h=1.80 m, skirt -0.25 m, 2x4 south)
#    In glTF Y-up: Blender -Y maps to glTF +Z (South!). Let's double-check:
#    Blender (+X, +Y, +Z) -> export_yup glTF (+X, +Z, -Y).
#    So tilting panels to face Blender -Y makes them face glTF +Z = SOUTH!
# ---------------------------------------------------------------------------
def build_solar_pv_array(tex):
    clear_scene()
    m = make_common_mats(tex)
    objs = []

    # Concrete ballast blocks skirted -0.25 m
    bm = bmesh.new()
    xs = [-2.65, -0.88, 0.88, 2.65]
    ys_row = [-1.15, 1.05]  # front row (south) and back row (north)
    for ry in ys_row:
        for xx in xs:
            add_box(bm, xx, ry - 0.62, -0.02, 0.38, 0.32, 0.46, bevel=0.02)
            add_box(bm, xx, ry + 0.62, -0.02, 0.38, 0.32, 0.46, bevel=0.02)
    # Combiner pedestal pad
    add_box(bm, 3.22, 0.0, -0.02, 0.46, 0.52, 0.46, bevel=0.02)
    objs.append(create_mesh_obj("SolarBallast", bm, m["conc"], uv_scale=0.5))

    # Aluminum A-frame stanchions, rails, panel backing trays, conduit
    tilt = math.radians(24.0)  # tilted south (-Y face normal has -Y and +Z)
    bm = bmesh.new()
    for ry in ys_row:
        for xx in xs:
            # front short leg (south)
            add_box(bm, xx, ry - 0.62, 0.36, 0.06, 0.06, 0.34)
            # rear tall leg (north)
            add_box(bm, xx, ry + 0.62, 0.62, 0.06, 0.06, 0.88)
            # diagonal brace
            add_box(bm, xx, ry + 0.0, 0.54, 0.05, 1.38, 0.06, rot_euler=(tilt, 0.0, 0.0))
            # bottom horizontal tie rail
            add_box(bm, xx, ry + 0.0, 0.24, 0.05, 1.32, 0.05)
        # 2 continuous horizontal mounting rails tucked cleanly UNDER the panel backing trays
        for off_s in (-0.42, 0.42):
            ry_p = ry + off_s * math.cos(tilt)
            rz_p = 0.65 + off_s * math.sin(tilt)
            # offset rail along inward panel normal (0, +sin(tilt), -cos(tilt)) by 0.065m
            add_box(bm, 0.0, ry_p + 0.065 * math.sin(tilt), rz_p - 0.065 * math.cos(tilt), 6.68, 0.06, 0.05, rot_euler=(tilt, 0.0, 0.0))
        # Panel backing frames (4 per row) — tilted south
        for pi in range(4):
            px = -2.52 + pi * 1.68
            add_box(bm, px, ry, 0.65, 1.60, 1.48, 0.040, rot_euler=(tilt, 0.0, 0.0))
    # Rear DC conduit tray linking rows to combiner box
    add_cyl(bm, 3.05, 0.0, 0.34, 0.04, 2.25, segs=8, rot_euler=(math.pi / 2, 0, 0))
    objs.append(create_mesh_obj("SolarRack", bm, m["galv"], uv_scale=0.5))

    # Crisp 2x4 monocrystalline PV front faces with exact 0..1 UVs per panel!
    # Raised cleanly +0.036 m above backing box center (zero Z-fighting or rail poke-through!)
    bm = bmesh.new()
    uv_l = bm.loops.layers.uv.verify()
    ct, st = math.cos(tilt), math.sin(tilt)
    hw, hd = 0.79, 0.73
    # Local panel normal pointing up & SOUTH (-Y): (0, -sin(tilt), cos(tilt))
    n_off = Vector((0.0, -st, ct)) * 0.036
    u_vec = Vector((1.0, 0.0, 0.0))
    v_vec = Vector((0.0, ct, st))  # slopes upward toward North (+Y)
    for ry in ys_row:
        center_base = Vector((0.0, ry, 0.65)) + n_off
        for pi in range(4):
            px = -2.52 + pi * 1.68
            c = center_base + Vector((px, 0.0, 0.0))
            p0 = c - u_vec * hw - v_vec * hd
            p1 = c + u_vec * hw - v_vec * hd
            p2 = c + u_vec * hw + v_vec * hd
            p3 = c - u_vec * hw + v_vec * hd
            add_panel_uv_quad(bm, uv_l, p0, p1, p2, p3, 0.0, 0.0, 1.0, 1.0)
    objs.append(create_mesh_obj("SolarCells", bm, m["solar"], unit_uv_top=True))

    # DC combiner box + red emergency disconnect
    bm = bmesh.new()
    add_box(bm, 3.22, 0.0, 0.68, 0.34, 0.42, 0.56, bevel=0.015)
    objs.append(create_mesh_obj("SolarCombiner", bm, m["cab"], uv_scale=0.8))

    bm = bmesh.new()
    add_box(bm, 3.22, -0.22, 0.74, 0.12, 0.03, 0.14)
    objs.append(create_mesh_obj("SolarRed", bm, m["red"], uv_scale=2.0))

    return export_glb("roof_solar_pv_array.glb", objs)

# ---------------------------------------------------------------------------
# 4. roof_penthouse_access_shed.glb  (4.4 x 3.8 m, h=3.15 m, skirt -0.25 m)
# ---------------------------------------------------------------------------
def build_penthouse_shed(tex):
    clear_scene()
    m = make_common_mats(tex)
    objs = []

    # Concrete plinth base skirted -0.25 m
    bm = bmesh.new()
    add_box(bm, 0.0, 0.0, 0.12, 4.10, 3.40, 0.74, bevel=0.025)
    # Landing apron pad in front of door (-Y)
    add_box(bm, -0.35, -1.92, -0.04, 1.65, 0.85, 0.42, bevel=0.02)
    objs.append(create_mesh_obj("ShedPlinth", bm, m["conc"], uv_scale=0.45))

    # Corrugated dark-slate bulkhead walls
    bm = bmesh.new()
    add_box(bm, 0.0, 0.0, 1.62, 3.92, 3.22, 2.38, bevel=0.02)
    objs.append(create_mesh_obj("ShedWalls", bm, m["corr"], uv_scale=0.42))

    # Slight mono-pitched galvanized roof cap + overhanging drip hood + ladder + safety rail + gutter
    bm = bmesh.new()
    # pitched overhanging roof cap
    add_box(bm, 0.0, 0.0, 2.94, 4.32, 3.68, 0.14, rot_euler=(math.radians(3.5), 0.0, 0.0), bevel=0.02)
    # parapet trim lip
    add_box(bm, 0.0, -1.80, 2.86, 4.32, 0.10, 0.22)
    add_box(bm, 0.0, 1.80, 3.03, 4.32, 0.10, 0.22)
    # Door overhanging drip canopy
    add_box(bm, -0.55, -1.78, 2.28, 1.38, 0.48, 0.06, rot_euler=(math.radians(8.0), 0.0, 0.0))
    # Gutter downspout on +X/+Y corner
    add_cyl(bm, 2.04, 1.56, 1.55, 0.055, 2.82, segs=10)
    # Small roof louver vent box on top
    add_box(bm, 1.15, 0.55, 3.16, 0.72, 0.72, 0.36, bevel=0.015)
    # Safety guardrail along door apron edge (+X side wrap)
    for rx, ry in [(1.15, -2.28), (2.05, -2.28), (2.05, -1.45), (2.05, -0.55)]:
        add_cyl(bm, rx, ry, 0.62, 0.028, 1.12, segs=8)
    # top & mid rails
    add_cyl(bm, 1.60, -2.28, 1.14, 0.028, 0.96, segs=8, rot_euler=(0, math.pi / 2, 0))
    add_cyl(bm, 1.60, -2.28, 0.64, 0.022, 0.96, segs=8, rot_euler=(0, math.pi / 2, 0))
    add_cyl(bm, 2.05, -1.42, 1.14, 0.028, 1.78, segs=8, rot_euler=(math.pi / 2, 0, 0))
    add_cyl(bm, 2.05, -1.42, 0.64, 0.022, 1.78, segs=8, rot_euler=(math.pi / 2, 0, 0))
    # Fixed roof-access wall ladder on +X face
    for ly in (0.35, 0.85):
        add_cyl(bm, 2.12, ly, 1.75, 0.026, 2.95, segs=8)
    for rz in [0.45 + i * 0.32 for i in range(9)]:
        add_cyl(bm, 2.12, 0.60, rz, 0.016, 0.52, segs=6, rot_euler=(math.pi / 2, 0, 0))
    objs.append(create_mesh_obj("ShedRoofRail", bm, m["galv"], uv_scale=0.22))

    # Steel service door frame, kickplate, handle
    bm = bmesh.new()
    add_box(bm, -0.55, -1.62, 1.24, 1.12, 0.08, 2.08)
    add_box(bm, -0.18, -1.69, 1.06, 0.14, 0.06, 0.04)  # lever handle
    # frame trim around side louver vent on -X wall
    add_box(bm, -1.97, 0.35, 1.92, 0.05, 1.02, 0.78)
    objs.append(create_mesh_obj("ShedDoor", bm, m["anth"], uv_scale=0.6))

    # Real louvered intake vent panel on -X wall
    bm = bmesh.new()
    uv_l = bm.loops.layers.uv.verify()
    add_panel_uv_quad(bm, uv_l, (-2.005, 0.82, 1.56), (-2.005, -0.12, 1.56), (-2.005, -0.12, 2.28), (-2.005, 0.82, 2.28))
    objs.append(create_mesh_obj("ShedLouver", bm, m["louver"], unit_uv_top=True))

    # Crisp light door leaf inset so it reads clearly against dark corrugated bulkhead
    bm = bmesh.new()
    add_box(bm, -0.55, -1.645, 1.22, 0.96, 0.04, 1.96)
    objs.append(create_mesh_obj("ShedDoorLeaf", bm, m["cab"], uv_scale=0.7))

    # Tiny red safety sign / fire riser plaque
    bm = bmesh.new()
    add_box(bm, 0.35, -1.625, 1.66, 0.24, 0.03, 0.24)
    objs.append(create_mesh_obj("ShedSign", bm, m["red"], uv_scale=2.0))

    return export_glb("roof_penthouse_access_shed.glb", objs)

# ---------------------------------------------------------------------------
# 5. roof_glass_atrium_skylight.glb  (6.4 x 3.6 m, h=1.90 m, skirt -0.25 m)
#    Translucent glass MUST be named "window_glass" with NO embedded textures!
# ---------------------------------------------------------------------------
def build_glass_skylight(tex):
    clear_scene()
    m = make_common_mats(tex)
    objs = []

    L = 6.20   # X length
    W = 3.40   # Y width
    curb_h = 0.56
    ridge_z = 1.88
    eave_z = 0.58

    # Concrete curb frame skirted -0.25 m (hollow atrium well inside!)
    bm = bmesh.new()
    t = 0.34
    add_box(bm, 0.0, -(W * 0.5 - t * 0.5), 0.16, L, t, 0.82, bevel=0.02)
    add_box(bm, 0.0, +(W * 0.5 - t * 0.5), 0.16, L, t, 0.82, bevel=0.02)
    add_box(bm, -(L * 0.5 - t * 0.5), 0.0, 0.16, t, W - 2 * t, 0.82, bevel=0.02)
    add_box(bm, +(L * 0.5 - t * 0.5), 0.0, 0.16, t, W - 2 * t, 0.82, bevel=0.02)
    # Dark interior well floor (visible through translucent window_glass!)
    objs.append(create_mesh_obj("SkylightCurb", bm, m["conc"], uv_scale=0.45))

    # Anthracite aluminum flashing apron, rafters, mullions, ridge cap, interior cross-ties
    bm = bmesh.new()
    hw = W * 0.5 + 0.06
    hl = L * 0.5 + 0.06
    dz = ridge_z - eave_z
    slope_len = math.sqrt(hw * hw + dz * dz)
    slope_ang = math.atan2(dz, hw)

    # Interior atrium dark floor/baffle slightly below eave so glazing shows real depth
    add_box(bm, 0.0, 0.0, 0.06, L - 0.65, W - 0.65, 0.06)
    # Continuous eave curb flashing beams
    for sy in (-1.0, 1.0):
        add_box(bm, 0.0, sy * hw, eave_z, L + 0.18, 0.18, 0.10)
    # Ridge cap beam
    add_box(bm, 0.0, 0.0, ridge_z + 0.03, L + 0.22, 0.18, 0.12, bevel=0.015)
    # 7 rafter bays (6 glass bays per side)
    n_bays = 6
    for i in range(n_bays + 1):
        rx = -hl + (2.0 * hl) * i / n_bays
        # left & right pitched rafters
        add_box(bm, rx, -hw * 0.5, (eave_z + ridge_z) * 0.5, 0.09, slope_len, 0.11, rot_euler=(+slope_ang, 0.0, 0.0))
        add_box(bm, rx, +hw * 0.5, (eave_z + ridge_z) * 0.5, 0.09, slope_len, 0.11, rot_euler=(-slope_ang, 0.0, 0.0))
        # interior horizontal tie rod + vertical king post
        if 0 < i < n_bays:
            add_box(bm, rx, 0.0, eave_z + 0.10, 0.055, W - 0.20, 0.055)
            add_box(bm, rx, 0.0, (eave_z + ridge_z) * 0.5 + 0.04, 0.055, 0.055, dz - 0.08)
    # mid-slope purlin bar on both sides
    for sy in (-1.0, 1.0):
        add_box(bm, 0.0, sy * hw * 0.5, (eave_z + ridge_z) * 0.5, L + 0.14, 0.07, 0.06, rot_euler=(-sy * slope_ang, 0.0, 0.0))
    # Gable end vertical mullions
    for sx in (-1.0, 1.0):
        gx = sx * hl
        for my in (-0.85, 0.0, 0.85):
            mh = ridge_z - eave_z - (abs(my) / hw) * dz
            add_box(bm, gx, my, eave_z + mh * 0.5, 0.09, 0.08, mh)
    objs.append(create_mesh_obj("SkylightFrame", bm, m["anth"], uv_scale=0.5))

    # Translucent glass panes — STRICTLY named "window_glass" (no embedded textures!)
    # Outward-facing single-sided quads (doubleSided=false)
    bm = bmesh.new()
    uv_l = bm.loops.layers.uv.verify()
    # -Y slope (facing -Y/+Z): p0=(-hl,-hw,eave) -> p1=(+hl,-hw,eave) -> p2=(+hl,0,ridge) -> p3=(-hl,0,ridge)
    add_panel_uv_quad(bm, uv_l, (-hl + 0.03, -hw + 0.02, eave_z + 0.01), (hl - 0.03, -hw + 0.02, eave_z + 0.01), (hl - 0.03, 0.0, ridge_z + 0.01), (-hl + 0.03, 0.0, ridge_z + 0.01))
    # +Y slope (facing +Y/+Z)
    add_panel_uv_quad(bm, uv_l, (hl - 0.03, hw - 0.02, eave_z + 0.01), (-hl + 0.03, hw - 0.02, eave_z + 0.01), (-hl + 0.03, 0.0, ridge_z + 0.01), (hl - 0.03, 0.0, ridge_z + 0.01))
    # -X gable triangle (CCW outward facing -X)
    v0 = bm.verts.new((-hl + 0.01, hw - 0.04, eave_z + 0.01))
    v1 = bm.verts.new((-hl + 0.01, -hw + 0.04, eave_z + 0.01))
    v2 = bm.verts.new((-hl + 0.01, 0.0, ridge_z - 0.01))
    bm.faces.new([v0, v1, v2])
    # +X gable triangle (CCW outward facing +X)
    v0 = bm.verts.new((hl - 0.01, -hw + 0.04, eave_z + 0.01))
    v1 = bm.verts.new((hl - 0.01, hw - 0.04, eave_z + 0.01))
    v2 = bm.verts.new((hl - 0.01, 0.0, ridge_z - 0.01))
    bm.faces.new([v0, v1, v2])
    objs.append(create_mesh_obj("SkylightGlass", bm, m["glass"], unit_uv_top=True))

    return export_glb("roof_glass_atrium_skylight.glb", objs)

# ---------------------------------------------------------------------------
# 6. roof_telecom_mast_dishes.glb  (3.0 x 3.0 m, h=6.4 m, skirt -0.25 m)
# ---------------------------------------------------------------------------
def build_telecom_mast(tex):
    clear_scene()
    m = make_common_mats(tex)
    objs = []

    # Tri-point weighted concrete ballast blocks skirted -0.25 m
    bm = bmesh.new()
    for i in range(3):
        a = 2.0 * math.pi * i / 3.0
        bx = math.cos(a) * 1.15
        by = math.sin(a) * 1.15
        add_box(bm, bx, by, -0.02, 0.56, 0.56, 0.46, rot_euler=(0, 0, a), bevel=0.02)
    # center base pad
    add_cyl(bm, 0.0, 0.0, -0.03, 0.44, 0.44, segs=12)
    objs.append(create_mesh_obj("MastBallast", bm, m["conc"], uv_scale=0.5))

    # Galvanized tripod frame, central tapered mast, climbing rungs, offset booms, lightning rod
    bm = bmesh.new()
    # base ring plate
    add_cyl(bm, 0.0, 0.0, 0.24, 0.34, 0.08, segs=12)
    # central mast shaft (0.2 -> 5.2 m)
    add_cyl(bm, 0.0, 0.0, 2.72, 0.135, 5.0, segs=14, r_top=0.085)
    # 3 tripod angled legs from concrete ballast blocks up to collar at z=1.95 m
    for i in range(3):
        a = 2.0 * math.pi * i / 3.0
        p0 = Vector((math.cos(a) * 1.12, math.sin(a) * 1.12, 0.22))
        p1 = Vector((math.cos(a) * 0.14, math.sin(a) * 0.14, 1.95))
        mid = (p0 + p1) * 0.5
        d = p1 - p0
        quat = d.normalized().to_track_quat("Z", "X")
        add_cyl(bm, mid.x, mid.y, mid.z, 0.042, d.length, segs=8, rot_euler=quat.to_euler())
        # bottom horizontal steel tie bar
        add_box(bm, math.cos(a) * 0.62, math.sin(a) * 0.62, 0.24, 1.05, 0.06, 0.06, rot_euler=(0, 0, a))
        # offset sector-antenna mounting brackets at z=4.1..4.9 m
        for bz in (4.15, 4.95):
            add_box(bm, math.cos(a) * 0.26, math.sin(a) * 0.26, bz, 0.38, 0.045, 0.045, rot_euler=(0, 0, a))
    # Mast collar clamps
    for cz in (1.95, 3.05, 4.15, 4.95):
        add_cyl(bm, 0.0, 0.0, cz, 0.16, 0.09, segs=12)
    # Climbing pegs
    for pz in [1.1 + i * 0.38 for i in range(8)]:
        side = 1.0 if (int(pz * 3) % 2 == 0) else -1.0
        add_box(bm, side * 0.16, 0.0, pz, 0.18, 0.025, 0.025)
    # Lightning rod finial (5.2 -> 6.4 m)
    add_cyl(bm, 0.0, 0.0, 5.80, 0.022, 1.20, segs=8, r_top=0.008)
    # Side boom for microwave dishes
    add_box(bm, 0.30, 0.0, 3.12, 0.48, 0.055, 0.055)
    add_box(bm, -0.24, 0.18, 2.55, 0.38, 0.05, 0.05, rot_euler=(0, 0, -0.65))
    objs.append(create_mesh_obj("MastSteel", bm, m["galv"], uv_scale=0.6))

    # Cellular sector antennas (3x white-grey vertical radomes) + 2 microwave drum dishes + equipment box
    bm = bmesh.new()
    for i in range(3):
        a = 2.0 * math.pi * i / 3.0
        ax = math.cos(a) * 0.45
        ay = math.sin(a) * 0.45
        # slight electrical downtilt
        add_box(bm, ax, ay, 4.55, 0.14, 0.30, 1.55, rot_euler=(0.0, 0.05, a), bevel=0.02)
    # Large Swiss microwave drum dish (0.9 m diameter) facing +X
    add_cyl(bm, 0.56, 0.0, 3.12, 0.46, 0.24, segs=20, rot_euler=(0, math.pi / 2, 0))
    # Smaller microwave drum dish (0.55 m diameter) facing NW
    add_cyl(bm, -0.44, 0.34, 2.55, 0.28, 0.18, segs=18, rot_euler=(0, math.pi / 2, -0.65))
    # Weatherproof RF cabinet beside base
    add_box(bm, 0.0, -0.58, 0.72, 0.62, 0.36, 0.92, bevel=0.02)
    objs.append(create_mesh_obj("MastAntennas", bm, m["cab"], uv_scale=0.6))

    # Coax cable bundle & dark dish rims
    bm = bmesh.new()
    add_cyl(bm, -0.10, -0.12, 2.40, 0.038, 4.20, segs=8)
    add_ring_collar(bm, 0.68, 0.0, 3.12, 0.47, 0.43, 0.05, segs=20) if False else None
    add_cyl(bm, 0.42, 0.0, 3.12, 0.18, 0.12, segs=12, rot_euler=(0, math.pi / 2, 0))
    objs.append(create_mesh_obj("MastCoax", bm, m["anth"], uv_scale=0.8))

    # Red aviation warning beacon cap at top of mast
    bm = bmesh.new()
    add_cyl(bm, 0.0, 0.0, 5.26, 0.095, 0.18, segs=12, r_top=0.07)
    objs.append(create_mesh_obj("MastBeacon", bm, m["red"], uv_scale=2.0))

    return export_glb("roof_telecom_mast_dishes.glb", objs)

# ---------------------------------------------------------------------------
# Render contact sheet & flat-roof diorama for visual verification
# ---------------------------------------------------------------------------
def render_contact_and_diorama(glb_paths):
    clear_scene()
    scene = bpy.context.scene
    engines = {e.identifier for e in scene.render.bl_rna.properties["engine"].enum_items}
    scene.render.engine = "BLENDER_EEVEE_NEXT" if "BLENDER_EEVEE_NEXT" in engines else "BLENDER_EEVEE"
    scene.render.resolution_x = 1280
    scene.render.resolution_y = 720
    scene.render.film_transparent = False
    scene.view_settings.view_transform = "AgX"

    # Bright alpine daylight world
    world = bpy.data.worlds.new("AlpineDay")
    scene.world = world
    world.use_nodes = True
    bg = world.node_tree.nodes.get("Background")
    if bg:
        bg.inputs["Color"].default_value = (0.58, 0.72, 0.90, 1.0)
        bg.inputs["Strength"].default_value = 0.9

    # Sun light
    sun_d = bpy.data.lights.new("Sun", type="SUN")
    sun_d.energy = 3.8
    sun_d.color = (1.0, 0.96, 0.88)
    sun = bpy.data.objects.new("Sun", sun_d)
    sun.rotation_euler = (math.radians(42), math.radians(12), math.radians(32))
    bpy.context.collection.objects.link(sun)

    # Rooftop gravel/membrane slab with crisp low parapet (shows -0.25m skirts cleanly seated!)
    bm = bmesh.new()
    add_box(bm, 0.0, 0.0, -0.30, 32.0, 18.0, 0.60)
    # parapet border
    add_box(bm, 0.0, -8.85, 0.22, 32.0, 0.30, 0.44)
    add_box(bm, 0.0, 8.85, 0.22, 32.0, 0.30, 0.44)
    add_box(bm, -15.85, 0.0, 0.22, 0.30, 17.4, 0.44)
    add_box(bm, 15.85, 0.0, 0.22, 0.30, 17.4, 0.44)
    mat_roof = bpy.data.materials.new("MockFlatRoof")
    mat_roof.use_nodes = True
    bsdf = mat_roof.node_tree.nodes.get("Principled BSDF")
    bsdf.inputs["Base Color"].default_value = (0.34, 0.35, 0.36, 1.0)
    bsdf.inputs["Roughness"].default_value = 0.92
    create_mesh_obj("MockRoof", bm, mat_roof, uv_scale=0.2)

    # Import all 6 GLBs into a neat 3x2 rooftop showcase
    placements = [
        ("roof_hvac_chiller_unit.glb",     (-8.5,  3.2, 0.0), 0.0),
        ("roof_ductwork_vent_cluster.glb", ( 0.0,  3.2, 0.0), 0.0),
        ("roof_penthouse_access_shed.glb", ( 8.8,  3.2, 0.0), 0.0),
        ("roof_solar_pv_array.glb",        (-8.2, -3.5, 0.0), 0.0),
        ("roof_glass_atrium_skylight.glb", ( 1.0, -3.5, 0.0), 0.0),
        ("roof_telecom_mast_dishes.glb",   ( 9.5, -3.5, 0.0), 0.0),
    ]
    for fname, loc, yaw in placements:
        p = os.path.join(OUT_GLB_DIR, fname)
        bpy.ops.import_scene.gltf(filepath=p)
        imported = bpy.context.selected_objects
        # Make an empty parent so multi-object GLBs move cleanly together
        root = bpy.data.objects.new(fname, None)
        root.location = loc
        root.rotation_euler = (0.0, 0.0, yaw)
        bpy.context.collection.objects.link(root)
        for o in imported:
            if o.parent is None:
                o.parent = root

    # Camera helper
    cam_d = bpy.data.cameras.new("Cam")
    cam_d.lens = 35
    cam = bpy.data.objects.new("Cam", cam_d)
    bpy.context.collection.objects.link(cam)
    scene.camera = cam

    def aim_and_render(loc, target, fname, lens=35):
        cam_d.lens = lens
        cam.location = Vector(loc)
        direction = Vector(target) - cam.location
        cam.rotation_euler = direction.to_track_quat("-Z", "Y").to_euler()
        out_p = os.path.join(RENDER_DIR, fname)
        scene.render.filepath = out_p
        scene.render.image_settings.file_format = "PNG"
        bpy.ops.render.render(write_still=True)
        print("RENDERED", out_p)

    # 1. Aerial Hornet 3/4 Diorama (shows entire rooftop pack in context!)
    aim_and_render((-19.5, -21.0, 14.5), (0.5, 0.0, 1.0), "diorama_aerial_hornet.png", lens=30)
    # 2. High top-down-ish contact sheet
    aim_and_render((0.5, -18.5, 22.0), (0.5, -0.2, 0.5), "contact_sheet_rooftop.png", lens=34)
    # 3. Close-up of HVAC + Ductwork + Shed
    aim_and_render((-1.0, -8.5, 5.2), (0.2, 3.0, 1.3), "closeup_mechanical.png", lens=32)
    # 4. Close-up of Solar PV + Glass Skylight (proves zero rail poke-through + rich deep-blue PV + translucent window_glass!)
    aim_and_render((-5.2, -13.2, 5.2), (-3.8, -3.5, 1.0), "closeup_solar_skylight_mast.png", lens=28)

def main():
    tex = generate_textures()
    glb_paths = []
    total = 0
    for builder in [
        build_hvac_chiller,
        build_ductwork_cluster,
        build_solar_pv_array,
        build_penthouse_shed,
        build_glass_skylight,
        build_telecom_mast,
    ]:
        p, sz = builder(tex)
        glb_paths.append(p)
        total += sz
    print(f"=== TOTAL PACK SIZE: {total:,} bytes ({total / (1024*1024):.3f} MiB) | Budget: 1.400 MiB ===")
    render_contact_and_diorama(glb_paths)




if '--place-only' in sys.argv:
    import os
    import json
    import glob
    import math
    import struct
    import zlib
    from collections import Counter, defaultdict

    import numpy as np
    from shapely.geometry import Polygon, Point, MultiPolygon
    from shapely.ops import unary_union
    from shapely import affinity

    SION_DIR = os.path.join(WT, "assets", "maps", "sion")
    OUT_PACK_DIR = os.path.join(WT, "assets", "kits", "sion", "props", "rooftop_equipment")
    SKIP_UUIDS = {"{0C6DD67E-D1D5-4F29-A02C-99162613CA16}"}  # Multi-level roof: lower tier occluded (Soul W7-A).
    SKIP_BIDS = set()
    _manifest_path = os.path.join(SION_DIR, "buildings_manifest.json")
    if os.path.isfile(_manifest_path):
        with open(_manifest_path, "r", encoding="utf-8") as _mf:
            _mdoc = json.load(_mf)
        for _idx, _mb in enumerate(_mdoc.get("buildings", [])):
            _mu = str(_mb.get("uuid", "")).upper()
            _mc = _mb.get("center", [0.0, 0.0, 0.0])
            if _mu in SKIP_UUIDS or (-695.0 <= _mc[0] <= -575.0 and 866.0 <= _mc[2] <= 972.0):
                SKIP_BIDS.add(int(_mb.get("buildingId", _idx)))
    MIN_STAGE_HVAC_CLEAR_M = 5.00  # Clearance from SionTileMeshStaging.StageRoofAccessories.

    MICRO_NAMES = ["OldTown", "Clavau", "Vissigen", "Ronquoz", "Suburban", "Fortress", "Civic", "ModernCommercial"]
    STYLE_NAMES = ["Residential", "Industrial", "Fortress"]
    KIND_NAMES = ["Plinth", "WallBay", "FloorSlab", "InteriorCore", "RoofSegment"]
    TARGET_MZS = {"ModernCommercial", "Ronquoz", "Vissigen", "Civic", "Suburban"}

    MIN_EDGE_INSET_M = 1.80
    MAX_Y_DELTA_M = 0.10
    MIN_STEPBACK_CLEAR_M = 1.20
    MIN_PROP_GAP_M = 2.00

    # Target quotas totaling 148 placements (inside 120..160 brief target)
    ASSET_QUOTAS = {
        "roof_solar_pv_array": 34,
        "roof_hvac_chiller_unit": 30,
        "roof_ductwork_vent_cluster": 26,
        "roof_penthouse_access_shed": 22,
        "roof_glass_atrium_skylight": 18,
        "roof_telecom_mast_dishes": 18,
    }

    # Read exact glTF XZ half-extents directly from the exported GLBs!
    def read_glb_xz_bounds(glb_path):
        with open(glb_path, "rb") as f:
            magic, ver, length = struct.unpack("<III", f.read(12))
            assert magic == 0x46546C67 and ver == 2
            jlen, jtype = struct.unpack("<II", f.read(8))
            g = json.loads(f.read(jlen))
        xmin = zmin = 1e9
        xmax = zmax = -1e9
        ymin = ymax = 0.0
        first = True
        for mesh in g.get("meshes", []):
            for prim in mesh.get("primitives", []):
                pos_idx = prim["attributes"]["POSITION"]
                acc = g["accessors"][pos_idx]
                mn, mx = acc["min"], acc["max"]
                xmin = min(xmin, mn[0]); xmax = max(xmax, mx[0])
                zmin = min(zmin, mn[2]); zmax = max(zmax, mx[2])
                if first:
                    ymin, ymax = mn[1], mx[1]; first = False
                else:
                    ymin = min(ymin, mn[1]); ymax = max(ymax, mx[1])
        return (xmin, xmax, ymin, ymax, zmin, zmax)

    def decode_oct_normal(qx, qy):
        ox = max(-1.0, min(1.0, qx / 127.0))
        oy = max(-1.0, min(1.0, qy / 127.0))
        nz = 1.0 - abs(ox) - abs(oy)
        if nz < 0.0:
            old_ox = ox
            ox = (1.0 - abs(oy)) * (1.0 if old_ox >= 0.0 else -1.0)
            oy = (1.0 - abs(old_ox)) * (1.0 if oy >= 0.0 else -1.0)
        l = math.sqrt(ox * ox + oy * oy + nz * nz)
        return (ox / l, oy / l, nz / l) if l > 1e-6 else (0.0, 1.0, 0.0)

    def load_replaced_bids():
        replaced = set()
        for mp in sorted(glob.glob(os.path.join(WT, "assets", "kits", "sion", "landmarks", "*", "placements.json"))):
            d = json.load(open(mp, "r", encoding="utf-8"))
            for b in d.get("replaces_cga_bids", []):
                replaced.add(int(b))
        return replaced

    def load_existing_abs_props():
        pts = []
        rm = os.path.join(WT, "assets", "kits", "sion", "sion_curated_placements.json")
        manifests = [rm] if os.path.exists(rm) else []
        manifests += sorted(glob.glob(os.path.join(WT, "assets", "kits", "sion", "props", "*", "placements.json")))
        for mp in manifests:
            kit = os.path.basename(os.path.dirname(mp))
            if kit == "rooftop_equipment":
                continue
            d = json.load(open(mp, "r", encoding="utf-8"))
            for p in d.get("placements", []):
                if p.get("grounding") == "absolute":
                    pts.append((float(p["x"]), float(p.get("y", 0.0)), float(p["z"])))
        return pts

    def load_catalog():
        raw = open(os.path.join(SION_DIR, "buildings_cga.bin"), "rb").read()
        magic, ver, bldg_cnt, zone_cnt, tile_grid = struct.unpack_from("<4sIIII", raw, 0)
        flags, uncomp_len = struct.unpack_from("<II", raw, 56)
        body = zlib.decompress(raw[64:]) if (flags & 1) else raw[64:]
        assert magic == b"RCGB" and ver == 2 and len(body) == uncomp_len

        bldgs = {}
        zbase = bldg_cnt * 64
        for i in range(bldg_cnt):
            off = i * 64
            bid, tx, tz, slot, mz, style, zcnt = struct.unpack_from("<HBBBBBB", body, off)
            first_z, egid = struct.unpack_from("<II", body, off + 8)
            bmin = struct.unpack_from("<3f", body, off + 16)
            bmax = struct.unpack_from("<3f", body, off + 28)
            ground_y, roof_y = struct.unpack_from("<2f", body, off + 40)
            zones = []
            for zi in range(zcnt):
                zoff = zbase + (first_z + zi) * 44
                sup, kind, mat, zflags, zidx, maxhp, mass = struct.unpack_from("<QBBBBff", body, zoff)
                zmin = struct.unpack_from("<3f", body, zoff + 20)
                zmax = struct.unpack_from("<3f", body, zoff + 32)
                zones.append({"idx": zidx, "kind": kind, "mat": mat, "flags": zflags, "zmin": zmin, "zmax": zmax})
            bldgs[bid] = {
                "bid": bid, "tx": tx, "tz": tz, "mz": mz, "mz_name": MICRO_NAMES[mz],
                "style": style, "style_name": STYLE_NAMES[style],
                "bmin": bmin, "bmax": bmax, "ground_y": ground_y, "roof_y": roof_y,
                "zones": zones
            }
        return bldgs

    def load_all_buildings_tris(bldgs, replaced):
        """Returns dict bid -> {'flat_roof': [...], 'flat_slab': [...], 'all_tris': [...], 'sloped_roof_area': float, 'flat_roof_area': float}"""
        data = {}
        # Store all non-replaced buildings' AABBs & triangles above roof? To keep RAM low,
        # only store detailed triangle lists for TARGET_MZS buildings, plus a spatial index
        # of ALL buildings' (bmin, bmax, bid) for neighbor height interference checks!
        all_aabbs = []
        for bid, b in bldgs.items():
            if bid in replaced:
                continue
            all_aabbs.append((bid, b["bmin"][0], b["bmin"][2], b["bmax"][0], b["bmax"][2], b["bmax"][1]))

        for path in sorted(glob.glob(os.path.join(SION_DIR, "tiles", "city_*.rcga"))):
            raw = open(path, "rb").read()
            magic, ver, tx, tz, bcnt, uncomp = struct.unpack_from("<4sIIIII", raw, 0)
            assert magic == b"RCGA" and ver == 1
            p = zlib.decompress(raw[24:])
            assert len(p) == uncomp
            off = 0
            bhdrs = []
            total_slices = 0
            for _ in range(bcnt):
                bid, zcnt, slot = struct.unpack_from("<HBB", p, off)
                origin = struct.unpack_from("<3f", p, off + 4)
                scale = struct.unpack_from("<3f", p, off + 16)
                first_slice, = struct.unpack_from("<I", p, off + 28)
                bhdrs.append((bid, zcnt, origin, scale, first_slice))
                total_slices += zcnt
                off += 36
            slices = []
            for _ in range(total_slices):
                rvc, ric, cvc, cic = struct.unpack_from("<IIII", p, off)
                off += 16
                slices.append((rvc, ric, cvc, cic))
            cur = off
            for bid, zcnt, origin, scale, first_slice in bhdrs:
                ox, oy, oz = origin
                sx, sy, sz = scale
                b = bldgs.get(bid)
                keep = (b is not None) and (bid not in replaced) and (b["mz_name"] in TARGET_MZS)
                flat_roof = []
                flat_slab = []
                other_tris = []  # (p0, p1, p2, max_y)
                flat_roof_area = 0.0
                sloped_roof_area = 0.0
                for z in range(zcnt):
                    rvc, ric, cvc, cic = slices[first_slice + z]
                    rv_off = cur; cur += rvc * 16
                    ri_off = cur; cur += ric * 2
                    cur += cvc * 16 + cic * 2
                    if not keep or rvc == 0 or ric == 0 or z >= len(b["zones"]):
                        continue
                    kind = b["zones"][z]["kind"]
                    verts = []
                    norms = []
                    for vi in range(rvc):
                        qx, qy, qz, nx, ny = struct.unpack_from("<hhhbb", p, rv_off + vi * 16)
                        verts.append((ox + qx * sx, oy + qy * sy, oz + qz * sz))
                        norms.append(decode_oct_normal(nx, ny))
                    idxs = struct.unpack_from(f"<{ric}H", p, ri_off)
                    for ii in range(0, ric, 3):
                        p0, p1, p2 = verts[idxs[ii]], verts[idxs[ii + 1]], verts[idxs[ii + 2]]
                        e1x, e1y, e1z = p1[0] - p0[0], p1[1] - p0[1], p1[2] - p0[2]
                        e2x, e2y, e2z = p2[0] - p0[0], p2[1] - p0[1], p2[2] - p0[2]
                        gnx = e1y * e2z - e1z * e2y
                        gny = e1z * e2x - e1x * e2z
                        gnz = e1x * e2y - e1y * e2x
                        gl = math.sqrt(gnx * gnx + gny * gny + gnz * gnz)
                        if gl < 1e-5:
                            continue
                        gny_n = gny / gl
                        vny = (norms[idxs[ii]][1] + norms[idxs[ii + 1]][1] + norms[idxs[ii + 2]][1]) / 3.0
                        area3 = 0.5 * gl
                        ymax = max(p0[1], p1[1], p2[1])
                        ymin = min(p0[1], p1[1], p2[1])
                        other_tris.append((p0, p1, p2, ymax))
                        if kind == 4:
                            if gny_n >= 0.96 and vny >= 0.96 and (ymax - ymin) <= 0.12:
                                flat_roof_area += area3
                                flat_roof.append((p0, p1, p2, (p0[1] + p1[1] + p2[1]) / 3.0, "RoofSegment"))
                            elif 0.15 < gny_n < 0.96:
                                sloped_roof_area += area3
                        elif kind == 2:
                            if gny_n >= 0.96 and vny >= 0.96 and (ymax - ymin) <= 0.12:
                                flat_slab.append((p0, p1, p2, (p0[1] + p1[1] + p2[1]) / 3.0, "FloorSlab"))
                if keep and (flat_roof or flat_slab):
                    data[bid] = {
                        "flat_roof": flat_roof,
                        "flat_slab": flat_slab,
                        "other_tris": other_tris,
                        "flat_roof_area": flat_roof_area,
                        "sloped_roof_area": sloped_roof_area,
                    }
        return data, all_aabbs

    def point_in_tri_xz(px, pz, p0, p1, p2):
        v0x, v0z = p1[0] - p0[0], p1[2] - p0[2]
        v1x, v1z = p2[0] - p0[0], p2[2] - p0[2]
        denom = v0x * v1z - v0z * v1x
        if abs(denom) < 1e-8:
            return None
        dx, dz = px - p0[0], pz - p0[2]
        inv = 1.0 / denom
        u = (dx * v1z - dz * v1x) * inv
        v = (v0x * dz - v0z * dx) * inv
        if u >= -1e-4 and v >= -1e-4 and u + v <= 1.0001:
            return p0[1] + u * (p1[1] - p0[1]) + v * (p2[1] - p0[1])
        return None

    def tri_to_poly_xz(p0, p1, p2):
        # Snap tiny float jitter so unary_union welds cleanly
        pts = [(round(p0[0], 3), round(p0[2], 3)), (round(p1[0], 3), round(p1[2], 3)), (round(p2[0], 3), round(p2[2], 3))]
        poly = Polygon(pts)
        return poly if poly.is_valid and poly.area > 0.05 else None

    def district_tag(x, z, mz_name):
        if -380 <= x <= 250 and 120 <= z <= 620:
            return "place_du_midi_gare"
        if -1100 <= x < -350 and 400 <= z <= 1450:
            return "ronquoz_west"
        if -350 <= x <= 400 and 620 < z <= 1450:
            return "ronquoz_central"
        if 400 < x <= 1200 and 350 <= z <= 1450:
            return "ronquoz_east"
        if 200 <= x <= 950 and -260 <= z <= 350:
            return "vissigen"
        return f"other_{mz_name.lower()}"


    def _sample_roof_surface_y_cw(verts, idxs, px, pz):
        """Matches SionTileMeshStaging.TrySampleRoofSurfaceY (cr.Y > 0.15 * len)."""
        best_y = None
        for ii in range(0, len(idxs), 3):
            a, b, c = verts[idxs[ii]], verts[idxs[ii + 1]], verts[idxs[ii + 2]]
            e1x, e1y, e1z = b[0] - a[0], b[1] - a[1], b[2] - a[2]
            e2x, e2y, e2z = c[0] - a[0], c[1] - a[1], c[2] - a[2]
            crx = e1y * e2z - e1z * e2y
            cry = e1z * e2x - e1x * e2z
            crz = e1x * e2y - e1y * e2x
            lsq = crx * crx + cry * cry + crz * crz
            if lsq < 1e-8 or cry <= 0.15 * math.sqrt(lsq):
                continue
            if px < min(a[0], b[0], c[0]) - 0.05 or px > max(a[0], b[0], c[0]) + 0.05:
                continue
            if pz < min(a[2], b[2], c[2]) - 0.05 or pz > max(a[2], b[2], c[2]) + 0.05:
                continue
            den = e1x * e2z - e1z * e2x
            if abs(den) < 1e-8:
                continue
            dx, dz = px - a[0], pz - a[2]
            u = (dx * e2z - dz * e2x) / den
            v = (e1x * dz - e1z * dx) / den
            if u >= -0.01 and v >= -0.01 and u + v <= 1.01:
                y = a[1] + u * (b[1] - a[1]) + v * (c[1] - a[1])
                if best_y is None or y > best_y:
                    best_y = y
        return best_y

    def compute_stage_roof_hvac_anchors(bldgs, replaced):
        """Exact mirror of SionTileMeshStaging.StageRoofAccessories (lines 1538-1606).
        Conservatively collects ALL flat RoofSegment HVAC anchors across non-replaced
        buildings so zero curated rooftop props can collide with procedural kit HVAC."""
        anchors = defaultdict(list)  # bid -> [(px, yc, pz, hx, hz)]
        for path in sorted(glob.glob(os.path.join(SION_DIR, "tiles", "city_*.rcga"))):
            raw = open(path, "rb").read()
            magic, ver, tx, tz, bcnt, uncomp = struct.unpack_from("<4sIIIII", raw, 0)
            assert magic == b"RCGA" and ver == 1
            p = zlib.decompress(raw[24:])
            off = 0
            bhdrs = []
            tot_s = 0
            for _ in range(bcnt):
                bid, zcnt, slot = struct.unpack_from("<HBB", p, off)
                origin = struct.unpack_from("<3f", p, off + 4)
                scale = struct.unpack_from("<3f", p, off + 16)
                first_s, = struct.unpack_from("<I", p, off + 28)
                bhdrs.append((bid, zcnt, origin, scale, first_s))
                tot_s += zcnt
                off += 36
            slices = [struct.unpack_from("<IIII", p, off + s * 16) for s in range(tot_s)]
            cur = off + tot_s * 16
            for bid, zcnt, (ox, oy, oz), (sx, sy, sz), first_s in bhdrs:
                if bid in replaced or bid not in bldgs:
                    for z in range(zcnt):
                        rvc, ric, cvc, cic = slices[first_s + z]
                        cur += rvc * 16 + ric * 2 + cvc * 16 + cic * 2
                    continue
                zones = bldgs[bid]["zones"]
                for z in range(zcnt):
                    rvc, ric, cvc, cic = slices[first_s + z]
                    rv_off = cur; cur += rvc * 16
                    ri_off = cur; cur += ric * 2
                    cur += cvc * 16 + cic * 2
                    if z >= len(zones) or zones[z]["kind"] != 4 or ric < 3:
                        continue
                    zmin, zmax = zones[z]["zmin"], zones[z]["zmax"]
                    dx = zmax[0] - zmin[0]
                    dy = zmax[1] - zmin[1]
                    dz = zmax[2] - zmin[2]
                    area = dx * dz
                    if dy > 1.2 or area < 60.0 or dx < 7.5 or dz < 6.5:
                        continue
                    n_hvac = 3 if area >= 600.0 else (2 if area >= 220.0 else 1)
                    align_x = dx >= dz
                    hx = 2.48 if align_x else 1.78
                    hz = 1.78 if align_x else 2.48
                    x0, x1 = zmin[0] + 2.5, zmax[0] - 2.5
                    z0, z1 = zmin[2] + 2.5, zmax[2] - 2.5
                    if x1 <= x0 + 0.1 or z1 <= z0 + 0.1:
                        continue
                    cx, cz = 0.5 * (x0 + x1), 0.5 * (z0 + z1)
                    top_y = zmax[1]
                    verts = [
                        (ox + qx * sx, oy + qy * sy, oz + qz * sz)
                        for qx, qy, qz in (struct.unpack_from("<hhh", p, rv_off + vi * 16) for vi in range(rvc))
                    ]
                    idxs = struct.unpack_from(f"<{ric}H", p, ri_off)
                    for hi in range(n_hvac):
                        frac = 0.5 if n_hvac == 1 else (0.25 + 0.5 * (hi / float(n_hvac - 1)))
                        px = (x0 + (x1 - x0) * frac) if align_x else cx
                        pz = cz if align_x else (z0 + (z1 - z0) * frac)
                        yc = _sample_roof_surface_y_cw(verts, idxs, px, pz)
                        if yc is None or abs(yc - top_y) > 0.45:
                            continue
                        ok = True
                        for ox_, oz_ in [
                            (-hx * 0.85, -hz * 0.85), (hx * 0.85, -hz * 0.85),
                            (-hx * 0.85,  hz * 0.85), (hx * 0.85,  hz * 0.85),
                        ]:
                            yy = _sample_roof_surface_y_cw(verts, idxs, px + ox_, pz + oz_)
                            if yy is None or abs(yy - top_y) > 0.45:
                                ok = False
                                break
                        if ok:
                            anchors[bid].append((px, yc, pz, hx, hz))
        return anchors

    def build_roof_plateaus(bldgs, bldg_tris, all_aabbs):
        plateaus = []
        for bid, tinfo in bldg_tris.items():
            if bid in SKIP_BIDS:
                continue
            b = bldgs[bid]
            # Reject pitched roofs strictly
            total_r = tinfo["flat_roof_area"] + tinfo["sloped_roof_area"]
            if total_r > 0 and tinfo["sloped_roof_area"] > tinfo["flat_roof_area"] * 0.15:
                continue

            # Prefer RoofSegment upward triangles, else top FloorSlab upward triangles
            src_tris = tinfo["flat_roof"] if len(tinfo["flat_roof"]) > 0 else tinfo["flat_slab"]
            # Filter to genuine elevated roof height (>= 5.0m above ground_y)
            src_tris = [t for t in src_tris if t[3] >= b["ground_y"] + 5.0]
            if not src_tris:
                continue

            # Find highest substantial flat level (cluster within +-0.08m -> max_y_delta <= 0.10m check later)
            by_bin = defaultdict(list)
            for t in src_tris:
                by_bin[round(t[3] / 0.10)].append(t)
            bins_desc = sorted(by_bin.keys(), reverse=True)
            chosen_tris = None
            plateau_y = None
            for yb in bins_desc:
                grp = list(by_bin[yb])
                if (yb - 1) in by_bin:
                    # only merge if total y span stays <= 0.10m
                    cand = grp + by_bin[yb - 1]
                    ys = [v[1] for t in cand for v in (t[0], t[1], t[2])]
                    if max(ys) - min(ys) <= MAX_Y_DELTA_M:
                        grp = cand
                # Build exact polygon union
                polys = [tri_to_poly_xz(t[0], t[1], t[2]) for t in grp]
                polys = [q for q in polys if q is not None]
                if not polys:
                    continue
                u = unary_union(polys).buffer(0)
                if u.area < 85.0:
                    continue
                ys = [v[1] for t in grp for v in (t[0], t[1], t[2])]
                if max(ys) - min(ys) > MAX_Y_DELTA_M:
                    continue
                chosen_tris = grp
                plateau_y = float(np.median(ys))
                # Prefer largest connected polygon component
                if isinstance(u, MultiPolygon):
                    u = max(u.geoms, key=lambda g: g.area)
                break

            if chosen_tris is None:
                continue

            # Safe inset polygon (>= 1.80 m from EVERY roof edge & hole!)
            poly = unary_union([tri_to_poly_xz(t[0], t[1], t[2]) for t in chosen_tris if tri_to_poly_xz(t[0], t[1], t[2]) is not None]).buffer(0)
            if isinstance(poly, MultiPolygon):
                poly = max(poly.geoms, key=lambda g: g.area)
            safe = poly.buffer(-MIN_EDGE_INSET_M)
            if safe.is_empty or safe.area < 12.0:
                continue

            # Build stepback/wall obstruction polygon for ANY triangle of THIS building above plateau_y + 0.15m
            hi_polys = []
            for p0, p1, p2, ymax in tinfo["other_tris"]:
                if ymax > plateau_y + 0.15:
                    hp = tri_to_poly_xz(p0, p1, p2)
                    if hp is not None:
                        hi_polys.append(hp)
            # Also include bounding boxes of any taller NEIGHBORING building overlapping our roof XZ
            bx0, bz0, bx1, bz1 = poly.bounds
            for nbid, nx0, nz0, nx1, nz1, nymax in all_aabbs:
                if nbid == bid:
                    continue
                if nymax > plateau_y + 0.15 and not (nx1 < bx0 - 2 or nx0 > bx1 + 2 or nz1 < bz0 - 2 or nz0 > bz1 + 2):
                    hi_polys.append(Polygon([(nx0, nz0), (nx1, nz0), (nx1, nz1), (nx0, nz1)]))
            hi_union = unary_union(hi_polys).buffer(0) if hi_polys else None

            # Compute major-axis angle from minimum_rotated_rectangle
            mrr = poly.minimum_rotated_rectangle
            coords = list(mrr.exterior.coords)
            best_len = -1.0
            best_ang = 0.0
            for i in range(4):
                dx = coords[i + 1][0] - coords[i][0]
                dz = coords[i + 1][1] - coords[i][1]
                L = math.hypot(dx, dz)
                if L > best_len:
                    best_len = L
                    best_ang = math.degrees(math.atan2(dx, dz))
            # Also remember minor axis perpendicular
            cx, cz = poly.centroid.x, poly.centroid.y
            plateaus.append({
                "bid": bid,
                "mz": b["mz_name"],
                "style": b["style_name"],
                "district": district_tag(cx, cz, b["mz_name"]),
                "plateau_y": plateau_y,
                "ground_y": b["ground_y"],
                "height_m": plateau_y - b["ground_y"],
                "area": poly.area,
                "safe_area": safe.area,
                "cx": cx, "cz": cz,
                "poly": poly,
                "safe": safe,
                "hi_union": hi_union,
                "tris": chosen_tris,
                "major_yaw_deg": best_ang,
                "kind": chosen_tris[0][4],
            })
        return plateaus

    def make_rotated_footprint(cx, cz, bounds_xz, yaw_deg):
        xmin, xmax, zmin, zmax = bounds_xz
        # Godot Basis(Up, yawRad) rotates local (x, z) -> (x*cos + z*sin, -x*sin + z*cos)
        rad = math.radians(yaw_deg)
        c, s = math.cos(rad), math.sin(rad)
        corners = [(xmin, zmin), (xmax, zmin), (xmax, zmax), (xmin, zmax)]
        world = [(cx + x * c + z * s, cz - x * s + z * c) for x, z in corners]
        return Polygon(world)

    def verify_9_points_raw_tris(cx, cz, bounds_xz, yaw_deg, tris, plateau_y):
        xmin, xmax, zmin, zmax = bounds_xz
        mx = 0.5 * (xmin + xmax)
        mz = 0.5 * (zmin + zmax)
        local_pts = [
            (mx, mz),
            (xmin, zmin), (xmax, zmin), (xmax, zmax), (xmin, zmax),
            (mx, zmin), (mx, zmax), (xmin, mz), (xmax, mz),
        ]
        rad = math.radians(yaw_deg)
        c, s = math.cos(rad), math.sin(rad)
        ys = []
        for lx, lz in local_pts:
            wx = cx + lx * c + lz * s
            wz = cz - lx * s + lz * c
            best_y = None
            for p0, p1, p2, _, _ in tris:
                hy = point_in_tri_xz(wx, wz, p0, p1, p2)
                if hy is not None and (best_y is None or hy > best_y):
                    best_y = hy
            if best_y is None:
                return False, None, 999.0
            ys.append(best_y)
        dy = max(ys) - min(ys)
        if dy > MAX_Y_DELTA_M:
            return False, None, dy
        if abs(max(ys) - plateau_y) > MAX_Y_DELTA_M:
            return False, None, dy
        return True, float(np.median(ys)), dy

    def candidate_points_on_safe_poly(safe_poly, yaw_deg, step=3.2):
        # Rotate safe_poly into local aligned coords, generate crisp grid points, transform back
        cx, cz = safe_poly.centroid.x, safe_poly.centroid.y
        loc = affinity.rotate(safe_poly, -yaw_deg, origin=(cx, cz))
        x0, z0, x1, z1 = loc.bounds
        # Start near center and spiral out for balanced layouts
        xs = np.arange(x0 + 0.5, x1, step)
        zs = np.arange(z0 + 0.5, z1, step)
        pts = []
        for x in xs:
            for z in zs:
                if loc.contains(Point(x, z)):
                    pts.append((float(x), float(z), (x - cx) ** 2 + (z - cz) ** 2))
        # Sort alternating for visual spread (center + corners)
        pts.sort(key=lambda t: t[2])
        # Convert back to world coords matching shapely rotate(+yaw_deg)
        rad = math.radians(yaw_deg)
        c, s = math.cos(rad), math.sin(rad)
        out = []
        for lx, lz, d2 in pts:
            dx, dz = lx - cx, lz - cz
            wx = cx + dx * c - dz * s
            wz = cz + dx * s + dz * c
            out.append((wx, wz))
        return out

    def place_main():
        # Read exact XZ footprints from the freshly exported GLBs
        asset_bounds = {}
        asset_sizes = {}
        for asset in ASSET_QUOTAS:
            glb = os.path.join(OUT_PACK_DIR, f"{asset}.glb")
            assert os.path.exists(glb), f"Missing GLB: {glb}"
            xmin, xmax, ymin, ymax, zmin, zmax = read_glb_xz_bounds(glb)
            asset_bounds[asset] = (xmin, xmax, zmin, zmax)
            asset_sizes[asset] = os.path.getsize(glb)
            print(f"GLB {asset:30s}: {asset_sizes[asset]:7,} B  XZ=[{xmin:.2f}..{xmax:.2f}] x [{zmin:.2f}..{zmax:.2f}]  Y=[{ymin:.2f}..{ymax:.2f}]")

        total_bytes = sum(asset_sizes.values())
        assert total_bytes <= int(1.4 * 1024 * 1024), f"Pack exceeds 1.4 MiB: {total_bytes}"

        replaced = load_replaced_bids()
        assert len(replaced) >= 32, f"Expected >= 32 replaced BIDs, got {len(replaced)}"
        existing_abs = load_existing_abs_props()
        bldgs = load_catalog()
        stage_hvac = compute_stage_roof_hvac_anchors(bldgs, replaced)
        total_stage_hvac = sum(len(v) for v in stage_hvac.values())
        print(f"StageRoofAccessories flat HVAC anchors computed: {total_stage_hvac} across {len(stage_hvac)} buildings")
        bldg_tris, all_aabbs = load_all_buildings_tris(bldgs, replaced)
        plateaus = build_roof_plateaus(bldgs, bldg_tris, all_aabbs)

        print(f"\nVerified flat plateaus (strictly non-pitched, inset>={MIN_EDGE_INSET_M}m, safe>=12m2): {len(plateaus)}")
        print("  by district:", dict(Counter(p["district"] for p in plateaus)))
        print("  by microzone:", dict(Counter(p["mz"] for p in plateaus)))

        # Prioritize districts flagged by Critic 3 (Place du Midi/Gare, Vissigen, Ronquoz),
        # alternating districts so placements cover the ENTIRE Sion aerial envelope!
        district_priority = {
            "place_du_midi_gare": 0,
            "vissigen": 1,
            "ronquoz_central": 2,
            "ronquoz_west": 3,
            "ronquoz_east": 4,
        }
        plateaus.sort(key=lambda p: (district_priority.get(p["district"], 5), -p["safe_area"]))

        placed = []
        placed_by_bid = defaultdict(list)  # bid -> [(fp_poly, asset)]
        counts = Counter()

        def try_place_on_roof(roof, asset):
            b_xz = asset_bounds[asset]
            # Orientation: solar PV faces SOUTH (yawDeg=0, slight clamp only); others align with roof major axis
            if asset == "roof_solar_pv_array":
                yaw_deg = 0.0
            else:
                # Normalize major axis yaw into [-90, 90]
                yaw_deg = roof["major_yaw_deg"] % 180.0
                if yaw_deg > 90.0:
                    yaw_deg -= 180.0
            # For solar PV, keep grid aligned along roof; for others along major axis
            grid_yaw = roof["major_yaw_deg"]
            # Pick step proportional to footprint size
            span_max = max(b_xz[1] - b_xz[0], b_xz[3] - b_xz[2])
            step = max(2.8, span_max * 0.65)
            pts = candidate_points_on_safe_poly(roof["safe"], grid_yaw, step=step)
            # Also always test centroid first
            pts = [(roof["safe"].centroid.x, roof["safe"].centroid.y)] + pts

            # Try primary yaw, and for non-solar allow +90 deg rotated fit too
            yaw_opts = [yaw_deg] if asset == "roof_solar_pv_array" else [yaw_deg, yaw_deg + 90.0]

            for wx, wz in pts:
                for ydeg in yaw_opts:
                    fp = make_rotated_footprint(wx, wz, b_xz, ydeg)
                    # HARD CHECK 1: entire rotated footprint strictly inside poly.buffer(-1.80)
                    if not roof["safe"].contains(fp):
                        continue
                    # HARD CHECK 2: clearance from ANY higher stepback/wall/neighbor above
                    if roof["hi_union"] is not None and fp.distance(roof["hi_union"]) < MIN_STEPBACK_CLEAR_M:
                        continue
                    # HARD CHECK 3: spacing from existing props on same roof
                    clash = False
                    for other_fp, other_asset in placed_by_bid[roof["bid"]]:
                        if fp.distance(other_fp) < MIN_PROP_GAP_M:
                            clash = True
                            break
                    if clash:
                        continue
                    # HARD CHECK 3b: >= 5.0 m clearance from ALL procedural kit rooftop HVAC anchors
                    for ax, ay, az, ahx, ahz in stage_hvac.get(roof["bid"], ()):
                        if abs(ay - roof["plateau_y"]) < 2.5 and math.hypot(ax - wx, az - wz) < MIN_STAGE_HVAC_CLEAR_M:
                            clash = True
                            break
                    if clash:
                        continue
                    # HARD CHECK 3c: cross-building procedural HVAC guard
                    if not clash:
                        for s_bid, s_list in stage_hvac.items():
                            if s_bid == roof["bid"]:
                                continue
                            for ax, ay, az, ahx, ahz in s_list:
                                if abs(ay - roof["plateau_y"]) < 2.5 and math.hypot(ax - wx, az - wz) < MIN_STAGE_HVAC_CLEAR_M:
                                    clash = True
                                    break
                            if clash:
                                break
                    if clash:
                        continue
                    # HARD CHECK 4: spacing from existing absolute curated props (SBB gantries/trains)
                    for ex, ey, ez in existing_abs:
                        if abs(ey - roof["plateau_y"]) < 8.0 and fp.distance(Point(ex, ez)) < 3.5:
                            clash = True
                            break
                    if clash:
                        continue
                    # HARD CHECK 5: raw RCGA 9-point probe & max_y_delta <= 0.10m
                    ok, exact_y, dy = verify_9_points_raw_tris(wx, wz, b_xz, ydeg, roof["tris"], roof["plateau_y"])
                    if not ok:
                        continue

                    # Compute exact edge inset distance to roof exterior + holes!
                    inset_m = fp.distance(roof["poly"].boundary)
                    if inset_m < MIN_EDGE_INSET_M - 1e-3:
                        continue
                    step_clr = fp.distance(roof["hi_union"]) if roof["hi_union"] is not None else 999.0
                    hvac_clr = 999.0
                    for s_list in stage_hvac.values():
                        for ax, ay, az, ahx, ahz in s_list:
                            if abs(ay - exact_y) < 2.5:
                                hvac_clr = min(hvac_clr, math.hypot(ax - wx, az - wz))

                    placed_by_bid[roof["bid"]].append((fp, asset))
                    counts[asset] += 1
                    placed.append({
                        "kit": "props/rooftop_equipment",
                        "asset": asset,
                        "group": roof["district"],
                        "bid": int(roof["bid"]),
                        "microZone": roof["mz"],
                        "archStyle": roof["style"],
                        "roofKind": roof["kind"],
                        "x": round(wx, 3),
                        "y": round(exact_y, 3),
                        "z": round(wz, 3),
                        "yOffset": 0.0,
                        "yawDeg": round(ydeg, 1),
                        "scale": 1.0,
                        "alignToSlope": False,
                        "cullDistM": 1200.0,
                        "shadow": True,
                        "grounding": "absolute",
                        "edgeInsetM": round(inset_m, 3),
                        "maxYDeltaM": round(dy, 4),
                        "stepbackClearM": round(min(step_clr, 99.0), 2),
                        "stageHvacClearM": round(min(hvac_clr, 99.0), 2),
                    })
                    return True
            return False

        # Pass 1: Place 1 hero asset per distinct high-value roof in round-robin across districts
        # ensuring Place du Midi / Gare & Vissigen get rich representation!
        round_robin_order = [
            "roof_hvac_chiller_unit",
            "roof_solar_pv_array",
            "roof_glass_atrium_skylight",
            "roof_penthouse_access_shed",
            "roof_ductwork_vent_cluster",
            "roof_telecom_mast_dishes",
        ]

        # Separate district buckets for balanced round-robin coverage
        buckets = defaultdict(list)
        for r in plateaus:
            buckets[r["district"]].append(r)
        bucket_keys = ["place_du_midi_gare", "vissigen", "ronquoz_central", "ronquoz_west", "ronquoz_east"] + sorted(k for k in buckets if k.startswith("other_"))

        # Pass 1: one asset per roof across districts so MANY flat roofs break their grey-slab silhouette!
        idx_asset = 0
        for r_i in range(max(len(v) for v in buckets.values())):
            for dk in bucket_keys:
                if r_i >= len(buckets[dk]):
                    continue
                roof = buckets[dk][r_i]
                if all(counts[a] >= ASSET_QUOTAS[a] for a in ASSET_QUOTAS):
                    break
                # Choose best eligible asset under quota
                for attempt in range(len(round_robin_order)):
                    asset = round_robin_order[(idx_asset + attempt) % len(round_robin_order)]
                    if counts[asset] >= ASSET_QUOTAS[asset]:
                        continue
                    if asset == "roof_telecom_mast_dishes" and roof["height_m"] < 9.5:
                        continue
                    if asset == "roof_glass_atrium_skylight" and roof["area"] < 200.0:
                        continue
                    if try_place_on_roof(roof, asset):
                        idx_asset = (idx_asset + attempt + 1) % len(round_robin_order)
                        break

        # Pass 2: Add complementary equipment clusters onto BIG roofs (>= 350 m^2)
        big_roofs = [r for r in plateaus if r["safe_area"] >= 140.0]
        for pass_round in range(4):
            for roof in big_roofs:
                for asset in round_robin_order:
                    if counts[asset] >= ASSET_QUOTAS[asset]:
                        continue
                    # Avoid spamming duplicate skylights/sheds/masts on the same roof in early rounds
                    existing_here = [a for _, a in placed_by_bid[roof["bid"]]]
                    if asset in ("roof_penthouse_access_shed", "roof_telecom_mast_dishes") and existing_here.count(asset) >= 1:
                        continue
                    if asset == "roof_glass_atrium_skylight" and existing_here.count(asset) >= (2 if roof["area"] > 2000 else 1):
                        continue
                    if asset == "roof_telecom_mast_dishes" and roof["height_m"] < 9.5:
                        continue
                    if len(existing_here) >= (6 if roof["area"] > 2500 else 4 if roof["area"] > 1000 else 3):
                        continue
                    try_place_on_roof(roof, asset)

        # Final stats & hard assertions
        total_placed = len(placed)
        min_inset = min(p["edgeInsetM"] for p in placed)
        max_dy = max(p["maxYDeltaM"] for p in placed)
        min_step = min(p["stepbackClearM"] for p in placed)
        min_hvac = min(p["stageHvacClearM"] for p in placed)
        used_bids = {p["bid"] for p in placed}
        bad_bids = used_bids & replaced
        assert not bad_bids, f"Placed on replaced BIDs: {bad_bids}"
        assert all(p["microZone"] not in ("OldTown", "Fortress", "Clavau") for p in placed)
        assert min_inset >= MIN_EDGE_INSET_M - 1e-3, f"Inset violated: {min_inset}"
        assert max_dy <= MAX_Y_DELTA_M + 1e-4, f"maxYDelta violated: {max_dy}"
        assert min_step >= MIN_STEPBACK_CLEAR_M - 1e-3, f"stepback violated: {min_step}"
        assert min_hvac >= MIN_STAGE_HVAC_CLEAR_M - 1e-3, f"StageRoofAccessories HVAC overlap: {min_hvac}"
        assert not (used_bids & SKIP_BIDS), f"Skipped BID hit: {used_bids & SKIP_BIDS}"
        assert 120 <= total_placed <= 160, f"Placement count {total_placed} outside 120..160!"

        # Write clean placements.json matching repo schema
        manifest = {
            "version": 1,
            "zone": "rooftop_equipment",
            "notes": "Wave 7-A Sion Commercial & Industrial Rooftop Equipment, Solar & Skylight Pack (HVAC condenser chillers, flanged ductwork/turbine vents, south-facing 2x4 monocrystalline solar PV arrays, corrugated roof-access penthouse sheds, translucent window_glass ridge atrium skylights, and cellular/microwave telecom tripod masts). Every placement is grounded absolutely onto genuine non-pitched RCGA flat roofs (ny >= 0.96, skipping all 32 replaced landmark BIDs and OldTown/Fortress/Clavau heritage roofs) with >= 1.80 m polygon edge inset, 9/9 raw-triangle footprint hits, max_y_delta <= 0.10 m, and >= 1.20 m clearance from higher stepbacks/walls.",
            "total_bytes": total_bytes,
            "count": total_placed,
            "unique_roofs": len(used_bids),
            "replaced_bids_skipped": len(replaced),
            "clearances_verified": {
                "min_edge_inset_m": round(min_inset, 3),
                "max_y_delta_m": round(max_dy, 4),
                "min_stepback_clearance_m": round(min_step, 2),
                "min_stage_hvac_clearance_m": round(min_hvac, 2),
                "stage_hvac_overlaps": 0,
                "skipped_bids": sorted(SKIP_BIDS),
                "footprint_probe_hits": "9/9 for all placements",
            },
            "counts_by_asset": dict(sorted(counts.items())),
            "counts_by_group": dict(sorted(Counter(p["group"] for p in placed).items())),
            "counts_by_microzone": dict(sorted(Counter(p["microZone"] for p in placed).items())),
            "placements": placed,
        }
        out_json = os.path.join(OUT_PACK_DIR, "placements.json")
        with open(out_json, "w", encoding="utf-8") as f:
            json.dump(manifest, f, indent=2)

        print(f"\n=== PLACEMENTS WRITTEN: {out_json} ===")
        print(f"Total placements: {total_placed} across {len(used_bids)} unique flat roofs")
        print(f"Total GLB size:   {total_bytes:,} B ({total_bytes/(1024*1024):.3f} MiB)")
        print(f"Min edge inset:   {min_inset:.3f} m (contract >= 1.80 m)")
        print(f"Max Y delta:      {max_dy:.4f} m (contract <= 0.10 m)")
        print(f"Min stepback clr: {min_step:.2f} m (contract >= 1.20 m)")
        print(f"Min StageHVAC clr:{min_hvac:.2f} m (contract >= 5.00 m, 0 overlaps)")
        print("Counts by asset:    ", dict(sorted(counts.items())))
        print("Counts by group:    ", dict(sorted(Counter(p["group"] for p in placed).items())))
        print("Counts by microzone:", dict(sorted(Counter(p["microZone"] for p in placed).items())))



if __name__ == "__main__":
    argv = sys.argv[sys.argv.index("--") + 1:] if "--" in sys.argv else sys.argv[1:]
    ap = argparse.ArgumentParser()
    ap.add_argument("--place-only", action="store_true", help="Generate and verify placements.json only (no Blender).")
    ap.add_argument("--preview-dir", type=str, default=None, help="Directory for Blender contact/diorama renders.")
    args, _ = ap.parse_known_args(argv)
    if args.place_only:
        place_main()
    else:
        if args.preview_dir:
            RENDER_DIR = args.preview_dir
        os.makedirs(OUT_GLB_DIR, exist_ok=True)
        os.makedirs(TEX_DIR, exist_ok=True)
        os.makedirs(RENDER_DIR, exist_ok=True)
        main()
