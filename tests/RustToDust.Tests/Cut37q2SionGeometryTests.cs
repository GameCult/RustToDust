using System;
using System.Collections.Generic;
using System.Numerics;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    [Collection("SionShockSolver")]
    public sealed class Cut37q2SionGeometryTests
    {
        [Fact]
        public void All3173Buildings_HaveZeroFloatingRoofZones()
        {
            var sion = SionMapLoader.Load();
            var catalog = sion.CityCatalog!;
            Assert.NotNull(catalog);
            Assert.Equal(3185, catalog.Buildings.Count);

            var failures = new List<string>();
            var boundsFailures = new List<string>();
            const float tol = 0.35f;
            const float tolSq = tol * tol;
            const float boundsTol = 0.05f;

            for (int bi = 0; bi < catalog.Buildings.Count; bi++)
            {
                var b = catalog.Buildings[bi];
                var zones = catalog.GetZonesForBuilding(b.BuildingId);
                if (zones.Length == 0)
                {
                    continue;
                }

                Assert.True(catalog.TryGetTileGeometry(b.Tx, b.Tz, out var tile) && tile is not null,
                    $"Missing RCGA tile ({b.Tx},{b.Tz}) for building {b.BuildingId}");
                ref readonly var bh = ref tile!.Buildings[b.LocalSlot];
                var zVerts = new Vector3[zones.Length][];
                var zIndices = new ushort[zones.Length][];
                bool hasRoof = false;
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    if (zones[zi].Kind == CgaZoneKind.RoofSegment)
                    {
                        hasRoof = true;
                    }
                    ref readonly var sl = ref tile.Slices[bh.FirstZoneSliceIndex + zi];
                    var verts = new Vector3[sl.RenderVertCount];
                    float rMinY = float.PositiveInfinity;
                    float rMaxY = float.NegativeInfinity;
                    for (int vi = 0; vi < sl.RenderVertCount; vi++)
                    {
                        var p = tile.DecodePosition(in bh, in tile.Vertices[sl.RenderVertOffset + vi]);
                        verts[vi] = p;
                        if (p.Y < rMinY) rMinY = p.Y;
                        if (p.Y > rMaxY) rMaxY = p.Y;
                    }
                    float cMinY = float.PositiveInfinity;
                    float cMaxY = float.NegativeInfinity;
                    for (int vi = 0; vi < sl.ColVertCount; vi++)
                    {
                        var p = tile.DecodePosition(in bh, in tile.Vertices[sl.ColVertOffset + vi]);
                        if (p.Y < cMinY) cMinY = p.Y;
                        if (p.Y > cMaxY) cMaxY = p.Y;
                    }
                    var zm = zones[zi];
                    if (sl.ColVertCount > 0 && (MathF.Abs(cMinY - zm.BoundsMin.Y) > boundsTol || MathF.Abs(cMaxY - zm.BoundsMax.Y) > boundsTol))
                    {
                        boundsFailures.Add($"bid={b.BuildingId} z={zi} colY=[{cMinY:F3},{cMaxY:F3}] metaY=[{zm.BoundsMin.Y:F3},{zm.BoundsMax.Y:F3}]");
                    }
                    if (sl.RenderVertCount > 0)
                    {
                        if (sl.RenderIndexCount == sl.ColIndexCount)
                        {
                            if (MathF.Abs(rMinY - zm.BoundsMin.Y) > boundsTol || MathF.Abs(rMaxY - zm.BoundsMax.Y) > boundsTol)
                            {
                                boundsFailures.Add($"bid={b.BuildingId} z={zi} renY=[{rMinY:F3},{rMaxY:F3}] metaY=[{zm.BoundsMin.Y:F3},{zm.BoundsMax.Y:F3}]");
                            }
                        }
                        else if (rMinY < zm.BoundsMin.Y - boundsTol)
                        {
                            boundsFailures.Add($"bid={b.BuildingId} z={zi} renY=[{rMinY:F3},{rMaxY:F3}] metaY=[{zm.BoundsMin.Y:F3},{zm.BoundsMax.Y:F3}]");
                        }
                    }

                    var idx = new ushort[sl.RenderIndexCount];
                    Array.Copy(tile.Indices, sl.RenderIndexOffset, idx, 0, sl.RenderIndexCount);
                    zVerts[zi] = verts;
                    zIndices[zi] = idx;
                }
                if (!hasRoof)
                {
                    continue;
                }

                var supported = new bool[zones.Length];
                var q = new Queue<int>(zones.Length);
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    if (zones[zi].Kind != CgaZoneKind.RoofSegment)
                    {
                        supported[zi] = true;
                        q.Enqueue(zi);
                    }
                }

                while (q.Count > 0)
                {
                    int u = q.Dequeue();
                    var zu = zones[u];
                    for (int v = 0; v < zones.Length; v++)
                    {
                        if (supported[v] || zones[v].Kind != CgaZoneKind.RoofSegment)
                        {
                            continue;
                        }
                        var zv = zones[v];
                        if (zu.BoundsMax.X < zv.BoundsMin.X - tol || zv.BoundsMax.X < zu.BoundsMin.X - tol ||
                            zu.BoundsMax.Y < zv.BoundsMin.Y - tol || zv.BoundsMax.Y < zu.BoundsMin.Y - tol ||
                            zu.BoundsMax.Z < zv.BoundsMin.Z - tol || zv.BoundsMax.Z < zu.BoundsMin.Z - tol)
                        {
                            continue;
                        }
                        if (ZonesTouchWithin3D(zVerts[u], zIndices[u], in zu, zVerts[v], zIndices[v], in zv, tol, tolSq))
                        {
                            supported[v] = true;
                            q.Enqueue(v);
                        }
                    }
                }

                for (int zi = 0; zi < zones.Length; zi++)
                {
                    if (zones[zi].Kind == CgaZoneKind.RoofSegment && !supported[zi])
                    {
                        failures.Add($"bid={b.BuildingId} ({b.Name}) zone={zi} roofMinY={zones[zi].BoundsMin.Y:F2}");
                    }
                }
            }

            Assert.True(boundsFailures.Count == 0,
                $"Expected RCGA vertex min/max Y within {boundsTol:F2}m of CgaZoneMeta.BoundsMin/BoundsMax across all 3,173 Sion buildings, found {boundsFailures.Count}: {string.Join("; ", boundsFailures.GetRange(0, Math.Min(10, boundsFailures.Count)))}");
            Assert.True(failures.Count == 0,
                $"Expected 0 floating roof zones (3D BFS tol={tol:F2}m) across 3,173 Sion buildings, found {failures.Count}: {string.Join("; ", failures.GetRange(0, Math.Min(10, failures.Count)))}");
        }

        [Fact]
        public void Tile7_7_HasZeroSteepStreetCollisionTrisOverWater()
        {
            var sion = SionMapLoader.Load();
            Assert.True(sion.Ground.TryGetTile(7, 7, out var tile) && tile is not null, "Missing RSGD ground tile (7,7)");

            var steepOverWater = new List<string>();
            for (int i = 0; i + 2 < tile!.ColIndices.Length; i += 3)
            {
                var p0 = tile.ColPositions[tile.ColIndices[i]];
                var p1 = tile.ColPositions[tile.ColIndices[i + 1]];
                var p2 = tile.ColPositions[tile.ColIndices[i + 2]];
                var cross = Vector3.Cross(p1 - p0, p2 - p0);
                float len = cross.Length();
                if (len < 1e-6f)
                {
                    continue;
                }
                float ny = MathF.Abs(cross.Y) / len;
                if (ny >= 0.70f)
                {
                    continue;
                }
                var cen = (p0 + p1 + p2) / 3f;
                if (sion.IsWaterAt(cen.X, cen.Z, padMeters: 0f, alphaThreshold: 144) ||
                    sion.IsWaterAt(p0.X, p0.Z, padMeters: 0f, alphaThreshold: 144) ||
                    sion.IsWaterAt(p1.X, p1.Z, padMeters: 0f, alphaThreshold: 144) ||
                    sion.IsWaterAt(p2.X, p2.Z, padMeters: 0f, alphaThreshold: 144))
                {
                    steepOverWater.Add($"ctri={i / 3} ({cen.X:F2},{cen.Y:F2},{cen.Z:F2}) ny={ny:F3}");
                }
            }

            Assert.True(steepOverWater.Count == 0,
                $"Expected 0 steep (ny < 0.70) street collision tris over A >= 144 water in tile (7,7), found {steepOverWater.Count}: {string.Join("; ", steepOverWater.GetRange(0, Math.Min(8, steepOverWater.Count)))}");
        }

        private static bool ZonesTouchWithin3D(
            Vector3[] vertsA, ushort[] idxA, in CgaZoneMeta metaA,
            Vector3[] vertsB, ushort[] idxB, in CgaZoneMeta metaB,
            float tol, float tolSq)
        {
            return VertsTouchTris3D(vertsA, vertsB, idxB, in metaB, tol, tolSq) ||
                   VertsTouchTris3D(vertsB, vertsA, idxA, in metaA, tol, tolSq);
        }

        private static bool VertsTouchTris3D(
            Vector3[] pts, Vector3[] triVerts, ushort[] triIdx, in CgaZoneMeta triMeta,
            float tol, float tolSq)
        {
            for (int pi = 0; pi < pts.Length; pi++)
            {
                var p = pts[pi];
                if (p.X < triMeta.BoundsMin.X - tol || p.X > triMeta.BoundsMax.X + tol ||
                    p.Y < triMeta.BoundsMin.Y - tol || p.Y > triMeta.BoundsMax.Y + tol ||
                    p.Z < triMeta.BoundsMin.Z - tol || p.Z > triMeta.BoundsMax.Z + tol)
                {
                    continue;
                }
                for (int ti = 0; ti + 2 < triIdx.Length; ti += 3)
                {
                    var a = triVerts[triIdx[ti]];
                    var b = triVerts[triIdx[ti + 1]];
                    var c = triVerts[triIdx[ti + 2]];
                    float minX = MathF.Min(a.X, MathF.Min(b.X, c.X)) - tol;
                    float maxX = MathF.Max(a.X, MathF.Max(b.X, c.X)) + tol;
                    if (p.X < minX || p.X > maxX) continue;
                    float minY = MathF.Min(a.Y, MathF.Min(b.Y, c.Y)) - tol;
                    float maxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y)) + tol;
                    if (p.Y < minY || p.Y > maxY) continue;
                    float minZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z)) - tol;
                    float maxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z)) + tol;
                    if (p.Z < minZ || p.Z > maxZ) continue;
                    if (PointToTriangleDistSq(p, a, b, c) <= tolSq)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static float PointToTriangleDistSq(Vector3 p, Vector3 a, Vector3 b, Vector3 c)
        {
            Vector3 ab = b - a, ac = c - a, ap = p - a;
            float d1 = Vector3.Dot(ab, ap), d2 = Vector3.Dot(ac, ap);
            if (d1 <= 0f && d2 <= 0f) return Vector3.DistanceSquared(p, a);
            Vector3 bp = p - b;
            float d3 = Vector3.Dot(ab, bp), d4 = Vector3.Dot(ac, bp);
            if (d3 >= 0f && d4 <= d3) return Vector3.DistanceSquared(p, b);
            float vc = d1 * d4 - d3 * d2;
            if (vc <= 0f && d1 >= 0f && d3 <= 0f)
            {
                float v = d1 / (d1 - d3);
                return Vector3.DistanceSquared(p, a + v * ab);
            }
            Vector3 cp = p - c;
            float d5 = Vector3.Dot(ab, cp), d6 = Vector3.Dot(ac, cp);
            if (d6 >= 0f && d5 <= d6) return Vector3.DistanceSquared(p, c);
            float vb = d5 * d2 - d1 * d6;
            if (vb <= 0f && d2 >= 0f && d6 <= 0f)
            {
                float w = d2 / (d2 - d6);
                return Vector3.DistanceSquared(p, a + w * ac);
            }
            float va = d3 * d6 - d5 * d4;
            if (va <= 0f && (d4 - d3) >= 0f && (d5 - d6) >= 0f)
            {
                float w = (d4 - d3) / ((d4 - d3) + (d5 - d6));
                return Vector3.DistanceSquared(p, b + w * (c - b));
            }
            float denom = 1f / (va + vb + vc);
            return Vector3.DistanceSquared(p, a + ab * (vb * denom) + ac * (vc * denom));
        }

        private static TerrainField LoadSionTerrain(SionMapData sion)
            => TerrainField.LoadGroundCatalog(
                sion.Ground,
                sion.Metadata.SizeMeters,
                sion.Metadata.MinY,
                sion.Metadata.MaxY);

        [Fact]
        public void ValereShaft_HealedAndZeroEnclosedDeepShaftsAcrossPlayableSion()
        {
            var sion = SionMapLoader.Load();
            var terrain = LoadSionTerrain(sion);

            Assert.True(terrain.SampleHeight(357.5f, -203.0f) >= 70f,
                $"Expected Valere shaft (357.5, -203.0) healed >= 70m, got {terrain.SampleHeight(357.5f, -203.0f):F2}m");
            Assert.True(terrain.SampleHeight(435.5f, -225.0f) >= 65f,
                $"Expected Valere rim shaft (435.5, -225.0) healed >= 65m, got {terrain.SampleHeight(435.5f, -225.0f):F2}m");

            // Verify zero 8-dir enclosed vertical shafts >= 6.0m deep over r=4..12m across playable Sion outside water
            (float dx, float dz)[] dirs =
            {
                (1f, 0f), (-1f, 0f), (0f, 1f), (0f, -1f),
                (1f, 1f), (1f, -1f), (-1f, 1f), (-1f, -1f),
            };
            float[] radii = { 4f, 8f, 12f };
            var shafts = new List<string>();
            for (float z = -1400f; z <= 1400f; z += 4f)
            {
                for (float x = -1400f; x <= 1400f; x += 4f)
                {
                    if (sion.IsWaterAt(x, z, padMeters: 2f))
                    {
                        continue;
                    }
                    float h = terrain.SampleHeight(x, z);
                    foreach (float r in radii)
                    {
                        float minDirMax = float.PositiveInfinity;
                        foreach (var (dx, dz) in dirs)
                        {
                            float dMax = float.NegativeInfinity;
                            for (float step = 2f; step <= r; step += 2f)
                            {
                                float hs = terrain.SampleHeight(x + dx * step, z + dz * step);
                                if (hs > dMax) dMax = hs;
                            }
                            if (dMax < minDirMax) minDirMax = dMax;
                        }
                        if (minDirMax - h >= 6.0f)
                        {
                            shafts.Add($"({x:F1},{z:F1}) h={h:F1} rim={minDirMax:F1} r={r:F0}");
                            break;
                        }
                    }
                }
            }

            Assert.True(shafts.Count == 0,
                $"Found {shafts.Count} enclosed vertical shafts >= 6.0m across playable Sion: {string.Join("; ", shafts.GetRange(0, Math.Min(8, shafts.Count)))}");
        }

        [Fact]
        public void NorthernClimbingStreets_BenchedAndClavauPinned()
        {
            var sion = SionMapLoader.Load();
            var terrain = LoadSionTerrain(sion);

            // Clavau terrace pinned height must remain untouched
            Assert.InRange(terrain.SampleHeight(400f, -900f), 63.84f, 63.90f);

            // Sample northern Old Town climbing lanes (Rue des Chateaux / Ruelle de Tous-Vents / Place de la Majorie)
            (float x, float z)[] northLanes =
            {
                (-38f, -228f),
                (-46f, -242f),
                (-30f, -206f),
            };
            foreach (var (lx, lz) in northLanes)
            {
                var (_, ny, _) = terrain.SampleNormal(lx, lz);
                Assert.True(ny >= 0.70f, $"Northern climbing lane at ({lx:F1}, {lz:F1}) has steep tilt ny={ny:F3} < 0.70");
            }
        }

        [Fact]
        public void LaSionne_WaterAlphaOpenCanalAndStreamBridges()
        {
            var sion = SionMapLoader.Load();
            var terrain = LoadSionTerrain(sion);

            // La Sionne remains an open watered canal (SionMapTests.cs:1213-1214 intact)
            Assert.InRange(terrain.SampleHeight(94.1f, 39.4f), 17.2f, 18.5f);
            Assert.InRange(terrain.SampleHeight(460.4f, 295.0f), 4.0f, 5.2f);
            Assert.True(sion.IsWaterAt(94.1f, 39.4f), "Expected La Sionne (94.1, 39.4) decoded as water in terrain_surface_mask.png alpha");
            Assert.True(sion.IsWaterAt(113.5f, 54.8f), "Expected La Sionne (113.5, 54.8) decoded as water in terrain_surface_mask.png alpha");
            Assert.True(sion.IsWaterAt(460.4f, 295.0f), "Expected La Sionne (460.4, 295.0) decoded as water in terrain_surface_mask.png alpha");

            // Retaining kun==200 bridges over La Sionne exposes street bridge decks above canal bed
            (float x, float z)[] laSionneBridges =
            {
                (-33.6f, -48.6f),
                (-48.1f, -53.0f),
                (396.9f, 250.5f),
                (483.7f, 310.8f),
                (-89.1f, -67.5f),
                (1.4f, -29.3f),
            };
            foreach (var (bx, bz) in laSionneBridges)
            {
                float terrY = sion.Ground.TrySampleGroundLowest(bx, bz, out float bedY, out _, 0.25f) ? bedY : terrain.SampleHeight(bx, bz);
                float streetY = sion.Ground.SampleGroundMaxY(bx, bz, 0.25f);
                Assert.True(float.IsFinite(streetY) && streetY >= terrY,
                    $"Expected La Sionne bridge at ({bx:F1}, {bz:F1}) to expose street deck ({streetY:F2}m) >= bed ({terrY:F2}m)");
            }
        }

        [Fact]
        public void FindClearDropPoint_ExcludesOpenWaterAndAllowsBridgeDecks()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var sion = session.State.SionMap!;
            Assert.NotNull(sion);

            (float x, float z)[] waterProbes =
            {
                (113.457f, 54.805f),
                (94.1f, 39.4f),
                (460.4f, 295.0f),
                (182f, 825f),
                (525.7f, 386.7f),
            };

            foreach (var (tx, tz) in waterProbes)
            {
                var (px, pz) = session.State.FindClearDropPoint(tx, tz, pad: 2.5f);
                bool inWater = sion.IsWaterAt(px, pz, padMeters: 0f);
                float streetY = sion.Ground.SampleGroundMaxY(px, pz, 0.25f);
                float terrY = sion.Ground.TrySampleGroundLowest(px, pz, out float bedY, out _, 0.25f) ? bedY : session.State.Terrain.SampleHeight(px, pz);
                bool onBridge = float.IsFinite(streetY) && streetY > terrY + 0.25f;
                Assert.True(!inWater || onBridge,
                    $"FindClearDropPoint({tx:F1}, {tz:F1}) landed in water at ({px:F2}, {pz:F2}) without bridge deck");
            }
        }
    }
}
