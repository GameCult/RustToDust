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
            Assert.Equal(3173, catalog.Buildings.Count);

            var failures = new List<string>();
            const float yTol = 0.35f;
            const float xzPad = 0.05f;

            for (int bi = 0; bi < catalog.Buildings.Count; bi++)
            {
                var b = catalog.Buildings[bi];
                var zones = catalog.GetZonesForBuilding(b.BuildingId);
                for (int zi = 0; zi < zones.Length; zi++)
                {
                    var rz = zones[zi];
                    if (rz.Kind != CgaZoneKind.RoofSegment)
                    {
                        continue;
                    }

                    bool supported = false;
                    for (int si = 0; si < zones.Length; si++)
                    {
                        if (si == zi)
                        {
                            continue;
                        }
                        var sz = zones[si];
                        if (sz.Kind == CgaZoneKind.RoofSegment && sz.BoundsMin.Y >= rz.BoundsMin.Y - 0.05f)
                        {
                            continue;
                        }
                        bool xzOverlap =
                            sz.BoundsMax.X >= rz.BoundsMin.X - xzPad &&
                            rz.BoundsMax.X >= sz.BoundsMin.X - xzPad &&
                            sz.BoundsMax.Z >= rz.BoundsMin.Z - xzPad &&
                            rz.BoundsMax.Z >= sz.BoundsMin.Z - xzPad;
                        if (xzOverlap && sz.BoundsMax.Y >= rz.BoundsMin.Y - yTol)
                        {
                            supported = true;
                            break;
                        }
                    }

                    if (!supported)
                    {
                        failures.Add($"bid={b.BuildingId} ({b.Name}) zone={zi} roofMinY={rz.BoundsMin.Y:F2}");
                    }
                }
            }

            Assert.True(failures.Count == 0,
                $"Expected 0 floating roof zones across 3,173 Sion buildings, found {failures.Count}: {string.Join("; ", failures.GetRange(0, Math.Min(10, failures.Count)))}");
        }

        private static TerrainField LoadSionTerrain(SionMapData sion)
            => TerrainField.LoadSharedHeightmap(
                sion.Metadata.SizeMeters,
                sion.Metadata.GridRes,
                sion.Metadata.TileGrid,
                sion.BaseDem,
                sion.BaseDemMinY,
                sion.BaseDemScale,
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
                float terrY = terrain.SampleHeight(bx, bz);
                float streetY = sion.Streets.SampleStreetMaxY(bx, bz);
                Assert.True(float.IsFinite(streetY) && streetY > terrY,
                    $"Expected La Sionne bridge at ({bx:F1}, {bz:F1}) to expose street deck ({streetY:F2}m) > terrain ({terrY:F2}m)");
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
                float streetY = sion.Streets.SampleStreetMaxY(px, pz);
                float terrY = session.State.Terrain.SampleHeight(px, pz);
                bool onBridge = float.IsFinite(streetY) && streetY > terrY + 0.25f;
                Assert.True(!inWater || onBridge,
                    $"FindClearDropPoint({tx:F1}, {tz:F1}) landed in water at ({px:F2}, {pz:F2}) without bridge deck");
            }
        }
    }
}
