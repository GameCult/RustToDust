#!/usr/bin/env node
/**
 * Option A2 Hybrid Foliage Baker: ProcThreeTree Wood + Leaf Transforms -> Sion CLOD Foliage (.clod)
 *
 * Generates all 12 Sion Valais foliage species archetypes using ProcThreeTree's botanical
 * wood skeleton (sculpted exponential root flares, tapering surface roots, Bezier-flared
 * branch collars, multi-order limbs) via `createTree()` + `createMeshLOD()`, and places
 * our 3D cupped botanical rosettes (7-vert, 6-tri with clean [0,1]^2 UVs & smooth
 * crown-radial normals) along ProcThreeTree's `getLeafTransforms()` twig attachments.
 *
 * Emits temporary 44-byte InputVertex `.rfol` meshes + `foliage_manifest.json` and invokes
 * `clod_bake.exe --foliage-pack` to produce:
 *   - assets/maps/sion/foliage_species.clod
 *   - assets/maps/sion/foliage_species_meta.json
 *
 * Zero runtime JS dependency. Zero new texture binds. 100% compatible with
 * `client/shaders/clod_cluster_foliage.gdshader` and `ClusterLodRenderer.cs`.
 */

import { execFileSync } from 'node:child_process'
import { mkdtempSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import path from 'node:path'
import { fileURLToPath, pathToFileURL } from 'node:url'

const __filename = fileURLToPath(import.meta.url)
const __dirname = path.dirname(__filename)
const REPO_ROOT = path.resolve(__dirname, '..', '..', '..')

function parseArgs(argv) {
  const args = {
    pttRoot: 'F:\\Temp\\ProcThreeTree',
    clodBake: 'F:\\Temp\\clod_bake_build\\Release\\clod_bake.exe',
    sionDir: path.join(REPO_ROOT, 'assets', 'maps', 'sion'),
    partitionSize: '16',
    keepTemp: false,
  }
  for (let i = 2; i < argv.length; i++) {
    const a = argv[i]
    if (a === '--ptt-root') args.pttRoot = argv[++i]
    else if (a === '--clod-bake') args.clodBake = argv[++i]
    else if (a === '--sion-dir') args.sionDir = argv[++i]
    else if (a === '--partition-size') args.partitionSize = argv[++i]
    else if (a === '--keep-temp') args.keepTemp = true
    else throw new Error(`Unknown argument: ${a}`)
  }
  return args
}

// Deterministic Mulberry32 PRNG
function makeRng(seed) {
  let a = seed >>> 0
  return () => {
    a |= 0
    a = (a + 0x6d2b79f5) | 0
    let t = Math.imul(a ^ (a >>> 15), 1 | a)
    t = (t + Math.imul(t ^ (t >>> 7), 61 | t)) ^ t
    return ((t ^ (t >>> 14)) >>> 0) / 4294967296
  }
}

function clamp(v, lo, hi) {
  return v < lo ? lo : v > hi ? hi : v
}

function clampByte(v, lo = 0, hi = 255) {
  const r = Math.round(v)
  return r < lo ? lo : r > hi ? hi : r
}

/**
 * 3D cupped botanical rosette templates (7 verts, 6 tris, clean [0,1]^2 UVs).
 * Authored in ProcThreeTree leaf-attachment frame:
 *   +Y = base-to-tip along shoot/petiole (base at ~0, tip outward)
 *    X = across blade (-0.5..+0.5)
 *    Z = cup depth / blade normal
 */
function getRosetteTemplate(style) {
  if (style === 'needle_tuft') {
    // Cupped radial pine/cedar/cypress needle fan-pad centered slightly forward along shoot (+Y)
    const raw = [
      [0.0, 0.22, -0.04],   // 0 hub
      [0.54, 0.34, 0.14],   // 1 E
      [0.22, 0.72, 0.24],   // 2 NE tip
      [-0.32, 0.66, 0.20],  // 3 NW tip
      [-0.54, 0.14, 0.12],  // 4 W
      [-0.18, -0.24, 0.08], // 5 S base
      [0.38, -0.14, 0.06],  // 6 SE base
    ]
    const tris = [
      [0, 1, 2], [0, 2, 3], [0, 3, 4], [0, 4, 5], [0, 5, 6], [0, 6, 1],
    ]
    const tipGrad = [134, 238, 252, 248, 235, 228, 232]
    const localAo = [0.70, 0.98, 1.04, 1.02, 0.96, 0.90, 0.92]
    const uv = raw.map(([x, y]) => [
      clamp(0.5 + x * 0.80, 0.04, 0.96),
      clamp(0.5 + (y - 0.22) * 0.80, 0.04, 0.96),
    ])
    return { v: raw, t: tris, tipGrad, localAo, uv }
  }
  if (style === 'spruce_whorl') {
    // Sweeping 3D spruce needle-whorl sprig: base stem at y=0, apex at y=+0.98
    const raw = [
      [0.0, 0.0, 0.12],      // 0 base stem
      [0.46, 0.38, -0.02],   // 1 right-mid
      [-0.46, 0.38, -0.02],  // 2 left-mid
      [0.0, 0.42, 0.26],     // 3 upper ridge
      [0.32, 0.76, -0.14],   // 4 right-tip
      [-0.32, 0.76, -0.14],  // 5 left-tip
      [0.0, 0.96, -0.20],    // 6 drooping apex
    ]
    const tris = [
      [0, 1, 3], [0, 3, 2], [3, 1, 4], [3, 5, 2], [3, 4, 6], [3, 6, 5],
    ]
    const tipGrad = [130, 218, 218, 210, 242, 242, 255]
    const localAo = [0.66, 0.94, 0.94, 1.02, 1.00, 1.00, 1.05]
    const uv = raw.map(([x, y]) => [
      clamp(0.5 + x * 0.92, 0.04, 0.96),
      clamp(0.06 + y * 0.88, 0.04, 0.96),
    ])
    return { v: raw, t: tris, tipGrad, localAo, uv }
  }
  if (style === 'willow_curtain') {
    // Pendulous lanceolate weeping-willow curtain frond: anchor at y=0, tip extends along +Y (which points down on Willow)
    const raw = [
      [0.0, 0.0, 0.0],       // 0 stem anchor
      [0.30, 0.32, 0.10],    // 1 upper-right
      [-0.30, 0.32, -0.08],  // 2 upper-left
      [0.02, 0.54, 0.14],    // 3 mid-spine camber
      [0.26, 0.86, 0.08],    // 4 lower-right
      [-0.26, 0.86, -0.06],  // 5 lower-left
      [0.0, 1.18, 0.02],     // 6 pendulous tip
    ]
    const tris = [
      [0, 1, 3], [0, 3, 2], [3, 1, 4], [3, 5, 2], [3, 4, 6], [3, 6, 5],
    ]
    const tipGrad = [140, 212, 212, 224, 242, 242, 255]
    const localAo = [0.74, 0.94, 0.94, 1.00, 1.02, 1.02, 1.06]
    const uv = raw.map(([x, y]) => [
      clamp(0.5 + x * 1.45, 0.04, 0.96),
      clamp(0.06 + (y / 1.18) * 0.88, 0.04, 0.96),
    ])
    return { v: raw, t: tris, tipGrad, localAo, uv }
  }
  if (style === 'scrub') {
    // Rugged jagged xeric limestone scrub sprig
    const raw = [
      [0.0, 0.18, -0.04],
      [0.48, 0.34, 0.18],
      [0.10, 0.62, 0.32],
      [-0.44, 0.40, 0.18],
      [-0.40, -0.10, -0.04],
      [0.08, -0.22, 0.24],
      [0.40, -0.08, 0.04],
    ]
    const tris = [
      [0, 1, 2], [0, 2, 3], [0, 3, 4], [0, 4, 5], [0, 5, 6], [0, 6, 1],
    ]
    const tipGrad = [132, 240, 255, 236, 222, 248, 230]
    const localAo = [0.68, 0.98, 1.05, 0.96, 0.86, 1.02, 0.92]
    const uv = raw.map(([x, y]) => [
      clamp(0.5 + x * 0.86, 0.04, 0.96),
      clamp(0.5 + (y - 0.18) * 0.86, 0.04, 0.96),
    ])
    return { v: raw, t: tris, tipGrad, localAo, uv }
  }
  // Default: cupped 7-vert, 6-tri lobed broadleaf botanical rosette
  const raw = [
    [0.0, 0.22, -0.04],    // 0 petiole hub
    [0.50, 0.36, 0.16],    // 1 right lobe
    [0.16, 0.72, 0.26],    // 2 front-right tip
    [-0.28, 0.64, 0.22],   // 3 front-left tip
    [-0.50, 0.14, 0.14],   // 4 left lobe
    [-0.22, -0.24, 0.08],  // 5 back-left lobe
    [0.32, -0.16, 0.10],   // 6 back-right lobe
  ]
  const tris = [
    [0, 1, 2], [0, 2, 3], [0, 3, 4], [0, 4, 5], [0, 5, 6], [0, 6, 1],
  ]
  const tipGrad = [130, 234, 255, 248, 230, 218, 224]
  const localAo = [0.72, 0.98, 1.05, 1.02, 0.96, 0.88, 0.92]
  const uv = raw.map(([x, y]) => [
    clamp(0.5 + x * 0.82, 0.04, 0.96),
    clamp(0.5 + (y - 0.22) * 0.82, 0.04, 0.96),
  ])
  return { v: raw, t: tris, tipGrad, localAo, uv }
}

/**
 * Write a binary `.rfol` file matching tools/clod_bake/clod_bake.cpp InputVertex (44 bytes).
 * Header: uint32 vertCount, uint32 idxCount, uint8 isLeaf
 * Vertex: float pos[3], float normal[3], float uv[2], uint8 attr[4], uint32 buildingId, uint16 rgb555, uint16 reserved
 */
function writeRfol(filePath, isLeaf, pos, nrm, uv, attr, idx) {
  const vertCount = pos.length / 3
  const idxCount = idx.length
  const totalBytes = 9 + vertCount * 44 + idxCount * 4
  const buf = Buffer.allocUnsafe(totalBytes)

  buf.writeUInt32LE(vertCount, 0)
  buf.writeUInt32LE(idxCount, 4)
  buf.writeUInt8(isLeaf ? 1 : 0, 8)

  let off = 9
  for (let i = 0; i < vertCount; i++) {
    const p3 = i * 3
    const u2 = i * 2
    const a4 = i * 4
    buf.writeFloatLE(pos[p3], off)
    buf.writeFloatLE(pos[p3 + 1], off + 4)
    buf.writeFloatLE(pos[p3 + 2], off + 8)
    buf.writeFloatLE(nrm[p3], off + 12)
    buf.writeFloatLE(nrm[p3 + 1], off + 16)
    buf.writeFloatLE(nrm[p3 + 2], off + 20)
    buf.writeFloatLE(uv[u2], off + 24)
    buf.writeFloatLE(uv[u2 + 1], off + 28)
    buf[off + 32] = attr[a4]
    buf[off + 33] = attr[a4 + 1]
    buf[off + 34] = attr[a4 + 2]
    buf[off + 35] = attr[a4 + 3]
    buf.writeUInt32LE(0, off + 36) // buildingId
    buf.writeUInt16LE(0, off + 40) // packedRoofRgb555
    buf.writeUInt16LE(0, off + 42) // reserved
    off += 44
  }

  for (let i = 0; i < idxCount; i++) {
    buf.writeUInt32LE(idx[i], off)
    off += 4
  }

  writeFileSync(filePath, buf)
  return { vertCount, triCount: idxCount / 3 }
}

/**
 * Append a buried tapered root-anchor skirt (y = +0.08 -> -0.60) tucked inside the
 * sculpted ProcThreeTree root flare so hillside trees on Valere/Tourbillon slopes
 * never expose a floating trunk gap while flat-plaza trees show full surface roots.
 */
function appendBuriedRootPlug(posArr, nrmArr, uvArr, attrArr, idxArr, topRadius, sinkDepth) {
  const sides = 10
  const rings = 3
  const ys = [0.08, -sinkDepth * 0.45, -sinkDepth]
  const rs = [topRadius * 0.88, topRadius * 0.96, topRadius * 0.72]
  const baseVert = posArr.length / 3

  for (let r = 0; r < rings; r++) {
    const y = ys[r]
    const rad = rs[r]
    for (let s = 0; s < sides; s++) {
      const ang = (s / sides) * Math.PI * 2
      const ca = Math.cos(ang)
      const sa = Math.sin(ang)
      posArr.push(ca * rad, y, sa * rad)
      nrmArr.push(ca, 0.0, sa)
      uvArr.push(s / sides, y * 0.5)
      attrArr.push(72, 2, 0, 96)
    }
  }

  for (let r = 0; r < rings - 1; r++) {
    for (let s = 0; s < sides; s++) {
      const sn = (s + 1) % sides
      const a = baseVert + r * sides + s
      const b = baseVert + r * sides + sn
      const c = baseVert + (r + 1) * sides + sn
      const d = baseVert + (r + 1) * sides + s
      // Outward CCW winding (y goes downward across rings, so reverse quad orientation)
      idxArr.push(a, c, b, a, d, c)
    }
  }
}

/**
 * Append a solid 12-sided velvety emerald inner core for Italian Cypress (archetype 8).
 * Tags UV=(0.5,0.5) and attr[1]=132 (tip_grad~0.03 < 0.08) so clod_cluster_foliage.gdshader
 * activates `is_cypress_inner_core` (100% opaque interior, zero see-through trunk!).
 */
function appendCypressInnerCore(posArr, nrmArr, uvArr, attrArr, idxArr, leafPositions, targetHeight) {
  const segs = 18
  const sides = 12
  const minY = 0.45
  const maxY = targetHeight * 0.94
  const sliceRadii = new Float32Array(segs + 1)
  const sliceCount = new Int32Array(segs + 1)

  for (let i = 0; i < leafPositions.length; i += 3) {
    const x = leafPositions[i]
    const y = leafPositions[i + 1]
    const z = leafPositions[i + 2]
    const frac = clamp((y - minY) / Math.max(0.1, maxY - minY), 0, 1)
    const bin = Math.min(segs, Math.round(frac * segs))
    const r = Math.hypot(x, z)
    if (r > sliceRadii[bin]) sliceRadii[bin] = r
    sliceCount[bin]++
  }

  // Smooth radial envelope at ~64% of outer leaf shell
  const smoothR = new Float32Array(segs + 1)
  for (let i = 0; i <= segs; i++) {
    const f = i / segs
    const fallback = Math.max(0.12, 1.35 * Math.sin(Math.min(1, f * 2.4 + 0.2) * Math.PI * 0.5) * Math.pow(Math.max(0, 1 - f), 0.72))
    let r = sliceCount[i] > 0 ? sliceRadii[i] * 0.62 : fallback * 0.62
    if (i === 0) r *= 0.75
    if (i === segs) r = 0.06
    smoothR[i] = clamp(r, 0.06, 1.35)
  }

  const baseVert = posArr.length / 3
  for (let i = 0; i <= segs; i++) {
    const f = i / segs
    const y = minY + f * (maxY - minY)
    const rad = smoothR[i]
    const flex = clampByte((0.06 + 0.84 * f) * 255)
    for (let s = 0; s < sides; s++) {
      const ang = (s / sides) * Math.PI * 2
      const ca = Math.cos(ang)
      const sa = Math.sin(ang)
      posArr.push(ca * rad, y, sa * rad)
      nrmArr.push(ca, 0.15, sa)
      uvArr.push(0.5, 0.5)
      attrArr.push(76, 132, flex, 64)
    }
  }

  for (let i = 0; i < segs; i++) {
    for (let s = 0; s < sides; s++) {
      const sn = (s + 1) % sides
      const a = baseVert + i * sides + s
      const b = baseVert + i * sides + sn
      const c = baseVert + (i + 1) * sides + sn
      const d = baseVert + (i + 1) * sides + s
      idxArr.push(a, b, c, a, c, d)
    }
  }
}

// Rotate a 3-vector (vx,vy,vz) by unit quaternion (qx,qy,qz,qw)
function rotateByQuat(vx, vy, vz, qx, qy, qz, qw) {
  const ix = qw * vx + qy * vz - qz * vy
  const iy = qw * vy + qz * vx - qx * vz
  const iz = qw * vz + qx * vy - qy * vx
  const iw = -qx * vx - qy * vy - qz * vz
  return [
    ix * qw + iw * -qx + iy * -qz - iz * -qy,
    iy * qw + iw * -qy + iz * -qx - ix * -qz,
    iz * qw + iw * -qz + ix * -qy - iy * -qx,
  ]
}

// Build a unit quaternion from axis-angle (unit axis ax,ay,az, angle rad)
function quatFromAxisAngle(ax, ay, az, ang) {
  const half = ang * 0.5
  const s = Math.sin(half)
  return [ax * s, ay * s, az * s, Math.cos(half)]
}

// Multiply quaternions a * b
function quatMul(ax, ay, az, aw, bx, by, bz, bw) {
  return [
    aw * bx + ax * bw + ay * bz - az * by,
    aw * by - ax * bz + ay * bw + az * bx,
    aw * bz + ax * by - ay * bx + az * bw,
    aw * bw - ax * bx - ay * by - az * bz,
  ]
}

/**
 * 12 Sion Valais Archetype Definitions mapped to ProcThreeTree Option A2 recipes.
 */
const SPECIES_DEFS = [
  {
    archIdx: 0,
    name: 'downy_oak',
    pttSpecies: 'Downy Oak',
    seed: 104729,
    recipe: { surfaceRoots: 0.65, flare: 0.82, density: 1.85 },
    lodFactor: 0.12,
    targetHeight: 14.0,
    maxXz: 6.2,
    targetClusters: 6800,
    style: 'broadleaf',
    rosetteScaleMul: 1.06,
    minRosetteScale: 0.24,
    maxRosetteScale: 0.50,
    minAo: 0.16,
    sinkY: 0.05,
  },
  {
    archIdx: 1,
    name: 'scots_pine',
    pttSpecies: 'Scots Pine',
    seed: 209317,
    recipe: { surfaceRoots: 0.58, flare: 0.74, density: 1.15 },
    lodFactor: 0.12,
    targetHeight: 14.5,
    maxXz: 5.8,
    targetClusters: 5800,
    style: 'needle_tuft',
    rosetteScaleMul: 0.58,
    minRosetteScale: 0.22,
    maxRosetteScale: 0.42,
    minAo: 0.24,
    sinkY: 0.05,
  },
  {
    archIdx: 2,
    name: 'valais_spruce',
    pttSpecies: 'Norway Spruce',
    seed: 314159,
    recipe: { surfaceRoots: 0.58, flare: 0.75, density: 1.55 },
    lodFactor: 0.10,
    targetHeight: 15.0,
    maxXz: 4.8,
    targetClusters: 6200,
    style: 'spruce_whorl',
    rosetteScaleMul: 0.80,
    minRosetteScale: 0.24,
    maxRosetteScale: 0.48,
    minAo: 0.22,
    sinkY: 0.05,
  },
  {
    archIdx: 3,
    name: 'riparian_poplar',
    pttSpecies: 'White Poplar',
    seed: 418923,
    recipe: { surfaceRoots: 0.55, flare: 0.72, start: 0.26, density: 1.05 },
    lodFactor: 0.12,
    targetHeight: 14.5,
    maxXz: 5.8,
    targetClusters: 5600,
    style: 'broadleaf',
    rosetteScaleMul: 0.68,
    minRosetteScale: 0.20,
    maxRosetteScale: 0.38,
    minAo: 0.18,
    sinkY: 0.05,
  },
  {
    archIdx: 4,
    name: 'xeric_scrub',
    pttSpecies: 'Common Hawthorn',
    seed: 523741,
    recipe: { surfaceRoots: 0.20, flare: 0.55, density: 1.05 },
    lodFactor: 0.09,
    targetHeight: 4.2,
    maxXz: 2.8,
    targetClusters: 3400,
    style: 'scrub',
    rosetteScaleMul: 0.96,
    minRosetteScale: 0.13,
    maxRosetteScale: 0.26,
    minAo: 0.18,
    sinkY: 0.04,
  },
  {
    archIdx: 5,
    name: 'orchard_fringe',
    pttSpecies: 'Small-leaved Lime',
    seed: 628319,
    recipe: { surfaceRoots: 0.58, flare: 0.74, density: 1.05 },
    lodFactor: 0.11,
    targetHeight: 14.0,
    maxXz: 5.8,
    targetClusters: 6000,
    style: 'broadleaf',
    rosetteScaleMul: 0.80,
    minRosetteScale: 0.22,
    maxRosetteScale: 0.42,
    minAo: 0.18,
    sinkY: 0.05,
  },
  {
    archIdx: 6,
    name: 'bare_winter_deciduous',
    pttSpecies: 'Silver Birch',
    seed: 733151,
    recipe: { surfaceRoots: 0.48, flare: 0.68 },
    lodFactor: 0.08,
    targetHeight: 14.2,
    maxXz: 4.8,
    targetClusters: 180,
    style: 'scrub',
    rosetteScaleMul: 0.16,
    minRosetteScale: 0.04,
    maxRosetteScale: 0.075,
    minAo: 0.55,
    sinkY: 0.05,
    isBareWinter: true,
  },
  {
    archIdx: 7,
    name: 'atlas_cedar',
    pttSpecies: 'Cedar of Lebanon',
    seed: 837913,
    recipe: { surfaceRoots: 0.72, flare: 0.88, density: 2.35 },
    lodFactor: 0.12,
    targetHeight: 14.5,
    maxXz: 8.2,
    targetClusters: 6800,
    style: 'needle_tuft',
    rosetteScaleMul: 0.74,
    minRosetteScale: 0.28,
    maxRosetteScale: 0.58,
    minAo: 0.20,
    sinkY: 0.05,
  },
  {
    archIdx: 8,
    name: 'italian_cypress',
    pttSpecies: 'Italian Cypress',
    seed: 942701,
    recipe: { surfaceRoots: 0.25, flare: 0.55, start: 0.04 },
    lodFactor: 0.07,
    targetHeight: 15.0,
    maxXz: 2.2,
    targetClusters: 6400,
    style: 'needle_tuft',
    rosetteScaleMul: 0.82,
    minRosetteScale: 0.24,
    maxRosetteScale: 0.42,
    minAo: 0.18,
    sinkY: 0.04,
    addCypressCore: true,
  },
  {
    archIdx: 9,
    name: 'weeping_willow',
    pttSpecies: 'Weeping Willow',
    seed: 1047517,
    recipe: { surfaceRoots: 0.65, flare: 0.82 },
    lodFactor: 0.10,
    targetHeight: 13.5,
    maxXz: 6.8,
    targetClusters: 5800,
    style: 'willow_curtain',
    rosetteScaleMul: 1.08,
    minRosetteScale: 0.24,
    maxRosetteScale: 0.46,
    minAo: 0.22,
    sinkY: 0.05,
  },
  {
    archIdx: 10,
    name: 'boulevard_plane',
    pttSpecies: 'Oriental Plane',
    seed: 1152331,
    recipe: { surfaceRoots: 0.72, flare: 0.86, start: 0.20, density: 1.75 },
    lodFactor: 0.12,
    targetHeight: 14.0,
    maxXz: 6.8,
    targetClusters: 7400,
    style: 'broadleaf',
    rosetteScaleMul: 0.76,
    minRosetteScale: 0.28,
    maxRosetteScale: 0.54,
    minAo: 0.18,
    sinkY: 0.05,
  },
  {
    archIdx: 11,
    name: 'valais_apricot',
    pttSpecies: 'Apricot Tree',
    seed: 1257149,
    recipe: { surfaceRoots: 0.45, flare: 0.68, density: 1.15 },
    lodFactor: 0.12,
    targetHeight: 7.5,
    maxXz: 4.2,
    targetClusters: 4200,
    style: 'broadleaf',
    rosetteScaleMul: 1.05,
    minRosetteScale: 0.16,
    maxRosetteScale: 0.30,
    minAo: 0.18,
    sinkY: 0.04,
  },
]

function buildSpeciesRfol(pttApi, spec, tmpDir) {
  const { createTree, createMeshLOD, getLeafTransforms, presets } = pttApi
  if (!Object.hasOwn(presets, spec.pttSpecies)) {
    throw new Error(`Unknown ProcThreeTree species '${spec.pttSpecies}' for arch ${spec.archIdx}`)
  }

  const rng = makeRng(spec.seed)
  const tree = createTree({
    species: spec.pttSpecies,
    detail: 'balanced',
    seed: spec.seed,
    ...spec.recipe,
  })
  const lod = createMeshLOD(tree, spec.lodFactor)

  try {
    const barkMesh = lod.children.find((c) => c.name === 'bark')
    if (!barkMesh || !barkMesh.geometry) {
      throw new Error(`Missing bark mesh for ${spec.pttSpecies}`)
    }
    const barkGeo = barkMesh.geometry
    const bPos = barkGeo.attributes.position.array
    const bNrm = barkGeo.attributes.normal.array
    const bUv = barkGeo.attributes.uv.array
    const bCol = barkGeo.attributes.color?.array ?? null
    const bIdx = barkGeo.index.array
    const bVertCount = barkGeo.attributes.position.count

    const allLeaves = getLeafTransforms(lod)

    // Compute raw bounds across bark + leaf attachment positions
    let rawMaxY = 0.001
    let rawMaxXz = 0.001
    for (let i = 0; i < bVertCount; i++) {
      const x = bPos[i * 3]
      const y = bPos[i * 3 + 1]
      const z = bPos[i * 3 + 2]
      if (y > rawMaxY) rawMaxY = y
      const ax = Math.abs(x)
      const az = Math.abs(z)
      if (ax > rawMaxXz) rawMaxXz = ax
      if (az > rawMaxXz) rawMaxXz = az
    }
    for (let i = 0; i < allLeaves.length; i++) {
      const p = allLeaves[i].position
      const halfL = allLeaves[i].size[1] * 0.5
      if (p[1] + halfL > rawMaxY) rawMaxY = p[1] + halfL
      const ax = Math.abs(p[0]) + halfL
      const az = Math.abs(p[2]) + halfL
      if (ax > rawMaxXz) rawMaxXz = ax
      if (az > rawMaxXz) rawMaxXz = az
    }

    const scaleY = spec.targetHeight / rawMaxY
    const scaledMaxXz = rawMaxXz * scaleY
    const xzScale = scaledMaxXz > spec.maxXz ? spec.maxXz / scaledMaxXz : 1.0
    const sx = scaleY * xzScale
    const sy = scaleY
    const sz = scaleY * xzScale
    const avgScale = (sx + sy + sz) / 3.0

    // Measure trunk base radius near y in [0.02, 0.25] for buried root-anchor plug
    let baseRadSum = 0
    let baseRadCnt = 0
    for (let i = 0; i < bVertCount; i++) {
      const y = bPos[i * 3 + 1] * sy
      if (y >= 0.04 && y <= 0.28) {
        const r = Math.hypot(bPos[i * 3] * sx, bPos[i * 3 + 2] * sz)
        if (r < spec.targetHeight * 0.12) {
          baseRadSum += r
          baseRadCnt++
        }
      }
    }
    const trunkBaseRadius = clamp(baseRadCnt > 0 ? baseRadSum / baseRadCnt : 0.26, 0.10, 0.72)

    // 1. Convert ProcThreeTree wood mesh into RFOL arrays
    const barkPos = []
    const barkNrm = []
    const barkUv = []
    const barkAttr = []
    const barkIdx = []

    const crownBotY = spec.targetHeight * 0.22
    for (let i = 0; i < bVertCount; i++) {
      const x = bPos[i * 3] * sx
      const y = bPos[i * 3 + 1] * sy - spec.sinkY
      const z = bPos[i * 3 + 2] * sz

      // Transform normal by inverse-transpose of (sx, sy, sz)
      let nx = bNrm[i * 3] / sx
      let ny = bNrm[i * 3 + 1] / sy
      let nz = bNrm[i * 3 + 2] / sz
      const nLen = Math.hypot(nx, ny, nz)
      if (nLen > 1e-6) {
        nx /= nLen
        ny /= nLen
        nz /= nLen
      } else {
        nx = 0
        ny = 1
        nz = 0
      }

      const u = bUv[i * 2]
      const v = bUv[i * 2 + 1] * sy * 0.5

      // Bark AO: darker inside lower crown & fissures, brighter on upper bare winter twigs
      const hFrac = clamp((y + spec.sinkY) / Math.max(0.5, spec.targetHeight), 0, 1)
      let colLuma = 0.55
      if (bCol) {
        colLuma = 0.2126 * bCol[i * 3] + 0.7152 * bCol[i * 3 + 1] + 0.0722 * bCol[i * 3 + 2]
      }
      const baseAo = spec.isBareWinter
        ? 0.48 + 0.48 * hFrac
        : 0.28 + 0.34 * hFrac + 0.16 * clamp(colLuma, 0, 1)
      const aoByte = clampByte(baseAo * 255, 36, 255)

      // attr[1] = bark_grad in [0, 127] (shader uses v_attr.y * 2 for height / Scots Pine terracotta / Birch silver)
      const barkGradByte = clampByte((y / Math.max(1.0, spec.targetHeight)) * 120, 0, 127)

      // attr[2] = wind_flex: strictly 0 below y=0.45m so root flare & surface roots stay planted!
      const rXz = Math.hypot(x, z)
      const flexRaw = y <= 0.40 ? 0.0 : clamp(Math.pow(hFrac, 1.35) * 0.55 + (rXz / Math.max(1.0, spec.maxXz)) * 0.35, 0, 0.92)
      const flexByte = clampByte(flexRaw * 255, 0, 255)

      // Spatial deterministic jitter so individual limbs vary slightly without high-freq noise
      const jHash = Math.sin(Math.floor(x * 1.3) * 12.9898 + Math.floor(y * 1.1) * 78.233 + Math.floor(z * 1.3) * 37.719) * 43758.5453
      const jitByte = clampByte((jHash - Math.floor(jHash)) * 255, 0, 255)

      barkPos.push(x, y, z)
      barkNrm.push(nx, ny, nz)
      barkUv.push(u, v)
      barkAttr.push(aoByte, barkGradByte, flexByte, jitByte)
    }

    for (let i = 0; i < bIdx.length; i += 3) {
      const a = bIdx[i]
      const b = bIdx[i + 1]
      const c = bIdx[i + 2]
      if (a === b || b === c || c === a) continue
      barkIdx.push(a, b, c)
    }

    // Add buried root-anchor plug below y=0.08 down to y=-0.62 for steep hillside slopes
    appendBuriedRootPlug(barkPos, barkNrm, barkUv, barkAttr, barkIdx, trunkBaseRadius, 0.62)

    // 2. Select leaf transforms (golden-ratio deterministic subsampling if above targetClusters)
    const selected = []
    if (allLeaves.length <= spec.targetClusters) {
      for (let i = 0; i < allLeaves.length; i++) selected.push(allLeaves[i])
    } else {
      const keepProb = spec.targetClusters / allLeaves.length
      for (let i = 0; i < allLeaves.length; i++) {
        if (((i * 0.6180339887498949) % 1) < keepProb) {
          selected.push(allLeaves[i])
        }
      }
    }
    const subsampleComp = selected.length > 0 && allLeaves.length > selected.length
      ? Math.pow(allLeaves.length / selected.length, 0.40)
      : 1.0

    // Compute leaf crown center & vertical span in normalized tree-local space
    let sumX = 0, sumY = 0, sumZ = 0
    let crownMinY = 1e9, crownMaxY = -1e9
    const selPos = new Float32Array(selected.length * 3)
    for (let i = 0; i < selected.length; i++) {
      const p = selected[i].position
      const lx = clamp(p[0] * sx, -9.2, 9.2)
      const ly = clamp(p[1] * sy - spec.sinkY, 0.20, 19.2)
      const lz = clamp(p[2] * sz, -9.2, 9.2)
      selPos[i * 3] = lx
      selPos[i * 3 + 1] = ly
      selPos[i * 3 + 2] = lz
      sumX += lx
      sumY += ly
      sumZ += lz
      if (ly < crownMinY) crownMinY = ly
      if (ly > crownMaxY) crownMaxY = ly
    }
    const nSel = Math.max(1, selected.length)
    const crownCx = sumX / nSel
    const crownCy = sumY / nSel
    const crownCz = sumZ / nSel

    // Compute 95th percentile crown radius for accurate interior canopy AO
    const crownDists = new Float32Array(selected.length)
    for (let i = 0; i < selected.length; i++) {
      const dx = selPos[i * 3] - crownCx
      const dy = (selPos[i * 3 + 1] - crownCy) * 0.78
      const dz = selPos[i * 3 + 2] - crownCz
      crownDists[i] = Math.hypot(dx, dy, dz)
    }
    const sortedDists = Float32Array.from(crownDists).sort()
    const rMax95 = Math.max(0.8, sortedDists[Math.floor(sortedDists.length * 0.95)] || 1.0)

    // 3. Emit cupped 3D botanical rosettes along ProcThreeTree leaf transforms
    const tmpl = getRosetteTemplate(spec.style)
    const vPer = tmpl.v.length
    const leafPos = []
    const leafNrm = []
    const leafUv = []
    const leafAttr = []
    const leafIdx = []

    const worldVerts = new Float32Array(vPer * 3)
    const faceNrm = new Float32Array(vPer * 3)

    for (let i = 0; i < selected.length; i++) {
      const lt = selected[i]
      const cx = selPos[i * 3]
      const cy = selPos[i * 3 + 1]
      const cz = selPos[i * 3 + 2]

      // Rosette scale derived from ProcThreeTree's real area-compensated leaf/shoot dimensions
      const rawDim = Math.sqrt(Math.max(0.01, lt.size[0] * lt.size[1])) * avgScale
      const baseScale = clamp(
        rawDim * spec.rosetteScaleMul * subsampleComp * (0.90 + 0.20 * rng()),
        spec.minRosetteScale,
        spec.maxRosetteScale,
      )
      const wScale = spec.style === 'willow_curtain'
        ? baseScale * 0.88
        : baseScale
      const lScale = spec.style === 'willow_curtain'
        ? baseScale * 1.25
        : baseScale

      // Compose ProcThreeTree leaf quaternion with a subtle organic roll/tilt so clusters stay 3D from all angles
      let [qx, qy, qz, qw] = lt.quaternion
      const roll = spec.style === 'willow_curtain'
        ? (rng() - 0.5) * 0.90
        : (rng() - 0.5) * 1.40
      const pitch = spec.style === 'willow_curtain'
        ? (rng() - 0.5) * 0.25
        : (rng() - 0.5) * 0.65
      const [rx, ry, rz, rw] = quatFromAxisAngle(0, 1, 0, roll)
      const [px, py, pz, pw] = quatFromAxisAngle(1, 0, 0, pitch)
      const [tx, ty, tz, tw] = quatMul(rx, ry, rz, rw, px, py, pz, pw)
      ;[qx, qy, qz, qw] = quatMul(qx, qy, qz, qw, tx, ty, tz, tw)

      for (let vi = 0; vi < vPer; vi++) {
        const [bx, by, bz] = tmpl.v[vi]
        const [wx, wy, wz] = rotateByQuat(bx * wScale, by * lScale, bz * wScale, qx, qy, qz, qw)
        worldVerts[vi * 3] = clamp(cx + wx, -9.5, 9.5)
        worldVerts[vi * 3 + 1] = clamp(cy + wy, 0.15, 19.4)
        worldVerts[vi * 3 + 2] = clamp(cz + wz, -9.5, 9.5)
        faceNrm[vi * 3] = 0
        faceNrm[vi * 3 + 1] = 0
        faceNrm[vi * 3 + 2] = 0
      }

      // Accumulate geometric face normals
      for (let ti = 0; ti < tmpl.t.length; ti++) {
        const [i0, i1, i2] = tmpl.t[ti]
        const ax = worldVerts[i1 * 3] - worldVerts[i0 * 3]
        const ay = worldVerts[i1 * 3 + 1] - worldVerts[i0 * 3 + 1]
        const az = worldVerts[i1 * 3 + 2] - worldVerts[i0 * 3 + 2]
        const bx = worldVerts[i2 * 3] - worldVerts[i0 * 3]
        const by = worldVerts[i2 * 3 + 1] - worldVerts[i0 * 3 + 1]
        const bz = worldVerts[i2 * 3 + 2] - worldVerts[i0 * 3 + 2]
        let fnx = ay * bz - az * by
        let fny = az * bx - ax * bz
        let fnz = ax * by - ay * bx
        const fl = Math.hypot(fnx, fny, fnz)
        if (fl > 1e-6) {
          fnx /= fl
          fny /= fl
          fnz /= fl
        }
        for (const c of [i0, i1, i2]) {
          faceNrm[c * 3] += fnx
          faceNrm[c * 3 + 1] += fny
          faceNrm[c * 3 + 2] += fnz
        }
      }

      // Canopy AO: radial depth + vertical sky openness
      const radialOpen = clamp(crownDists[i] / rMax95, 0, 1)
      const vertOpen = clamp((cy - crownMinY) / Math.max(1.0, crownMaxY - crownMinY), 0, 1)
      const clusterAo = clamp(
        spec.minAo + (1.0 - spec.minAo) * (0.58 * radialOpen + 0.42 * vertOpen),
        spec.minAo,
        1.0,
      )

      // Wind flex: increases with height & radial reach
      const hFrac = clamp(cy / Math.max(1.0, spec.targetHeight), 0, 1)
      const baseFlex = clamp(0.28 + 0.48 * hFrac + 0.24 * radialOpen, 0.25, 1.0)

      // Coherent branchlet hue/value jitter (70% spatial neighborhood + 30% per-rosette)
      const cellHash = Math.sin(Math.floor(cx * 0.9) * 127.1 + Math.floor(cy * 0.9) * 311.7 + Math.floor(cz * 0.9) * 74.7) * 43758.5453
      const cellJ = (cellHash - Math.floor(cellHash)) * 255
      const jitByte = clampByte(cellJ * 0.72 + rng() * 255 * 0.28, 0, 255)

      const baseVert = leafPos.length / 3
      for (let vi = 0; vi < vPer; vi++) {
        const vx = worldVerts[vi * 3]
        const vy = worldVerts[vi * 3 + 1]
        const vz = worldVerts[vi * 3 + 2]

        let vnx = faceNrm[vi * 3]
        let vny = faceNrm[vi * 3 + 1]
        let vnz = faceNrm[vi * 3 + 2]
        const vl = Math.hypot(vnx, vny, vnz)
        if (vl > 1e-6) {
          vnx /= vl
          vny /= vl
          vnz /= vl
        } else {
          vnx = 0
          vny = 1
          vnz = 0
        }

        // Smooth 55% outward crown-radial normal blend so sunlit crown tops separate cleanly from undersides
        let rxDir = vx - crownCx
        let ryDir = (vy - crownCy) * 1.15
        let rzDir = vz - crownCz
        const rl = Math.hypot(rxDir, ryDir, rzDir)
        if (rl > 1e-6) {
          rxDir /= rl
          ryDir /= rl
          rzDir /= rl
        } else {
          rxDir = 0
          ryDir = 1
          rzDir = 0
        }
        // Align face normal to outward hemisphere before blending
        if (vnx * rxDir + vny * ryDir + vnz * rzDir < 0) {
          vnx = -vnx
          vny = -vny
          vnz = -vnz
        }
        let bnx = vnx * 0.45 + rxDir * 0.55
        let bny = vny * 0.45 + ryDir * 0.55
        let bnz = vnz * 0.45 + rzDir * 0.55
        const bl = Math.hypot(bnx, bny, bnz)
        if (bl > 1e-6) {
          bnx /= bl
          bny /= bl
          bnz /= bl
        }

        const vAo = clampByte(clamp(clusterAo * tmpl.localAo[vi], 0.12, 1.0) * 255, 30, 255)
        const vFlex = clampByte(baseFlex * (0.85 + 0.15 * (vi / Math.max(1, vPer - 1))) * 255, 0, 255)

        leafPos.push(vx, vy, vz)
        leafNrm.push(bnx, bny, bnz)
        leafUv.push(tmpl.uv[vi][0], tmpl.uv[vi][1])
        leafAttr.push(vAo, tmpl.tipGrad[vi], vFlex, jitByte)
      }

      for (let ti = 0; ti < tmpl.t.length; ti++) {
        const [i0, i1, i2] = tmpl.t[ti]
        leafIdx.push(baseVert + i0, baseVert + i1, baseVert + i2)
      }
    }

    if (spec.addCypressCore) {
      appendCypressInnerCore(leafPos, leafNrm, leafUv, leafAttr, leafIdx, selPos, spec.targetHeight)
    }

    const barkPath = path.join(tmpDir, `arch${spec.archIdx}_${spec.name}_bark.rfol`)
    const leafPath = path.join(tmpDir, `arch${spec.archIdx}_${spec.name}_leaf.rfol`)
    const bStats = writeRfol(barkPath, false, barkPos, barkNrm, barkUv, barkAttr, barkIdx)
    const lStats = writeRfol(leafPath, true, leafPos, leafNrm, leafUv, leafAttr, leafIdx)

    console.log(
      `  [ProcThreeTree A2] arch=${String(spec.archIdx).padStart(2)} ${spec.name.padEnd(22)} (${spec.pttSpecies.padEnd(17)}): ` +
      `bark=${String(bStats.triCount).padStart(6)} tris, leaf=${String(lStats.triCount).padStart(6)} tris (${selected.length}/${allLeaves.length} rosettes) ` +
      `-> total=${String(bStats.triCount + lStats.triCount).padStart(6)} tris`
    )

    return {
      barkPath,
      leafPath,
      barkTris: bStats.triCount,
      leafTris: lStats.triCount,
      verts: bStats.vertCount + lStats.vertCount,
    }
  } finally {
    lod.dispose()
    tree.dispose()
  }
}

async function main() {
  const args = parseArgs(process.argv)
  const t0 = performance.now()

  const pttIndexUrl = pathToFileURL(path.join(args.pttRoot, 'src', 'index.js')).href
  const pttApi = await import(pttIndexUrl)

  const outClod = path.join(args.sionDir, 'foliage_species.clod')
  const outMeta = path.join(args.sionDir, 'foliage_species_meta.json')

  const tmpDir = mkdtempSync(path.join(tmpdir(), 'rtd_ptt_foliage_'))
  try {
    const entries = []
    let totalBarkTris = 0
    let totalLeafTris = 0

    for (const spec of SPECIES_DEFS) {
      const res = buildSpeciesRfol(pttApi, spec, tmpDir)
      entries.push({ archetypeIdx: spec.archIdx, name: spec.name, path: res.barkPath })
      entries.push({ archetypeIdx: spec.archIdx, name: spec.name, path: res.leafPath })
      totalBarkTris += res.barkTris
      totalLeafTris += res.leafTris
    }

    const totalTris = totalBarkTris + totalLeafTris
    const manifestPath = path.join(tmpDir, 'foliage_manifest.json')
    writeFileSync(manifestPath, JSON.stringify({ entries }, null, 2), 'utf-8')

    console.log(
      `[ProcThreeTree A2] Total LOD0 across ${SPECIES_DEFS.length} species: ` +
      `bark=${totalBarkTris.toLocaleString()} + leaf=${totalLeafTris.toLocaleString()} = ${totalTris.toLocaleString()} tris. Invoking clod_bake...`
    )

    execFileSync(
      args.clodBake,
      [
        '--foliage-pack', manifestPath,
        '-o', outClod,
        '--meta-out', outMeta,
        '--partition-size', args.partitionSize,
      ],
      { stdio: 'inherit' },
    )

    const clodBytes = statSync(outClod).size
    const dtSec = ((performance.now() - t0) / 1000).toFixed(2)
    console.log(
      `[ProcThreeTree A2] Done in ${dtSec}s -> ${outClod} (${clodBytes.toLocaleString()} B = ${(clodBytes / (1024 * 1024)).toFixed(2)} MiB)`
    )
    console.log(readFileSync(outMeta, 'utf-8'))
  } finally {
    if (!args.keepTemp) {
      rmSync(tmpDir, { recursive: true, force: true })
    }
  }
}

main().catch((err) => {
  console.error(err)
  process.exit(1)
})
