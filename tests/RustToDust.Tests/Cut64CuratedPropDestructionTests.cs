using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Numerics;
using MessagePack;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    public sealed class Cut64CuratedPropDestructionTests
    {
        private readonly ITestOutputHelper _output;

        public Cut64CuratedPropDestructionTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void Catalog_LoadsAllSionManifestsAndClassifiesAllLandmarksIndestructible()
        {
            string? kitsDir = SionCuratedPropCatalog.TryLocateKitsDirectory();
            Assert.NotNull(kitsDir);

            var boundsMap = SionCuratedPropCatalog.LoadBoundsManifest(kitsDir!);
            Assert.True(boundsMap.Count >= 220, $"Expected >= 220 baked GLB bounds, got {boundsMap.Count}.");

            var sionMap = SionMapLoader.Load();
            var catalog = SionCuratedPropCatalog.LoadFromDirectory(kitsDir!, sionMap);
            Assert.Equal(2431, catalog.Count);

            int landmarkCount = 0;
            int explosiveCount = 0;
            var countsByMat = new Dictionary<CuratedPropMaterial, int>();
            for (int i = 0; i < catalog.Count; i++)
            {
                var p = catalog.Props[i];
                Assert.Equal((ushort)i, p.PropId);
                Assert.True(p.HalfExtentX >= 0.25f && p.HalfExtentZ >= 0.25f && p.HeightY >= 0.25f);
                Assert.True(float.IsFinite(p.GroundY) && float.IsFinite(p.X) && float.IsFinite(p.Z));
                Assert.False(string.IsNullOrWhiteSpace(p.GlbRelativePath));
                Assert.True(p.Scale > 0.01f && p.CullDistM > 1f);
                countsByMat[p.Material] = countsByMat.GetValueOrDefault(p.Material) + 1;
                if (p.Kit.StartsWith("landmarks/", StringComparison.OrdinalIgnoreCase))
                {
                    landmarkCount++;
                    Assert.True(p.IsLandmark);
                    Assert.Equal(CuratedPropMaterial.Indestructible, p.Material);
                    Assert.True(p.IsIndestructible);
                }
                if (p.IsExplosive)
                {
                    explosiveCount++;
                }
            }

            Assert.Equal(47, landmarkCount);
            Assert.Equal(47, countsByMat[CuratedPropMaterial.Indestructible]);
            Assert.True(countsByMat.GetValueOrDefault(CuratedPropMaterial.LightStreet) > 0);
            Assert.True(countsByMat.GetValueOrDefault(CuratedPropMaterial.TimberMarket) > 0);
            Assert.True(countsByMat.GetValueOrDefault(CuratedPropMaterial.Vehicle) > 0);
            Assert.True(countsByMat.GetValueOrDefault(CuratedPropMaterial.HeavyStone) > 0);
            Assert.True(countsByMat.GetValueOrDefault(CuratedPropMaterial.Industrial) > 0);
            Assert.True(explosiveCount > 0, "Expected explosive vehicles/tanks/substations.");

            _output.WriteLine(
                $"Curated props={catalog.Count}, explosive={explosiveCount}, breakdown: " +
                string.Join(", ", countsByMat.OrderBy(k => (byte)k.Key).Select(kv => $"{kv.Key}={kv.Value}")));
        }

        [Fact]
        public void RooftopYBandIsolation_StreetWalkerCannotCrushRooftopHvac_RooftopWalkerCan()
        {
            var sionMap = SionMapLoader.Load();
            var catalog = SionCuratedPropCatalog.LoadOrCreateForSion(sionMap);
            var state = new SionCuratedPropDestructionState(catalog);

            // Find an actual rooftop_equipment HVAC unit
            var hvac = catalog.Props.First(p =>
                p.Kit.Equals("props/rooftop_equipment", StringComparison.OrdinalIgnoreCase) &&
                p.Asset.Contains("hvac", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(CuratedPropMaterial.Industrial, hvac.Material);

            float streetDemY = sionMap.Ground.SampleGroundMaxY(hvac.X, hvac.Z, minNormalY: 0.25f);
            Assert.True(hvac.GroundY > streetDemY + 5.0f,
                $"Expected rooftop HVAC ({hvac.GroundY:F1}m) well above street DEM ({streetDemY:F1}m).");

            var events = new List<CuratedPropStateEvent>();

            // 1. Street-level 60-ton mech walks directly underneath the rooftop HVAC -> MUST NOT crush it
            var streetRes = state.ApplyWalkerTrample(
                worldX: hvac.X,
                walkerMinY: streetDemY,
                walkerMaxY: streetDemY + 4.0f,
                worldZ: hvac.Z,
                walkerRadius: 2.5f,
                massKg: 60_000f,
                velX: 6.0f,
                velZ: 0f,
                dt: 0.016f,
                outEvents: events,
                simTimeSeconds: 1.0);

            Assert.Equal(CuratedPropState.Intact, state.GetState(hvac.PropId));
            Assert.DoesNotContain(events, e => e.PropId == hvac.PropId);

            // 2. Rooftop 60-ton mech walks across the same XZ at roof elevation -> MUST crush it
            events.Clear();
            var roofRes = state.ApplyWalkerTrample(
                worldX: hvac.X,
                walkerMinY: hvac.GroundY,
                walkerMaxY: hvac.GroundY + 4.0f,
                worldZ: hvac.Z,
                walkerRadius: 2.5f,
                massKg: 60_000f,
                velX: 4.0f,
                velZ: 0f,
                dt: 0.016f,
                outEvents: events,
                simTimeSeconds: 2.0);

            Assert.True(roofRes.DestroyedCount >= 1);
            Assert.Equal(CuratedPropState.Destroyed, state.GetState(hvac.PropId));
            Assert.Contains(events, e =>
                e.PropId == hvac.PropId &&
                e.State == (byte)CuratedPropState.Destroyed &&
                !e.IsCrackOnly &&
                e.IsTrample);
        }

        [Fact]
        public void HeavyMechTrample_ShattersParkedCarWithSpeedDrag_AndSubThresholdBumpEmitsCrackWithCooldown()
        {
            var sionMap = SionMapLoader.Load();
            var catalog = SionCuratedPropCatalog.LoadOrCreateForSion(sionMap);
            var state = new SionCuratedPropDestructionState(catalog);

            var car = catalog.Props.First(p =>
                p.Kit.Equals("props/sion_urban_vehicles", StringComparison.OrdinalIgnoreCase) &&
                p.Asset.Contains("hatchback", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(CuratedPropMaterial.Vehicle, car.Material);

            var events = new List<CuratedPropStateEvent>();

            // Sub-threshold bump by a medium 3,000 kg vehicle at 4.0 m/s -> momentum 12,000 / 26,000 = 0.46 (cracks, doesn't destroy)
            var bump1 = state.ApplyWalkerTrample(
                car.X, car.GroundY, car.GroundY + 2.5f, car.Z,
                walkerRadius: 2.0f, massKg: 3_000f, velX: 4.0f, velZ: 0f, dt: 0.016f,
                outEvents: events, simTimeSeconds: 10.0);
            Assert.Equal(CuratedPropState.Intact, state.GetState(car.PropId));
            Assert.True(bump1.CrackedCount >= 1);
            Assert.Contains(events, e => e.PropId == car.PropId && e.IsCrackOnly && e.IsTrample);

            // Immediate retry inside 0.40s crack cooldown -> suppressed!
            events.Clear();
            var bumpCd = state.ApplyWalkerTrample(
                car.X, car.GroundY, car.GroundY + 2.5f, car.Z,
                walkerRadius: 2.0f, massKg: 3_000f, velX: 4.0f, velZ: 0f, dt: 0.016f,
                outEvents: events, simTimeSeconds: 10.20);
            Assert.DoesNotContain(events, e => e.PropId == car.PropId);

            // Now a 60-ton mech walks slowly (1.5 m/s) over a fresh car -> heavy torque credit flattens it immediately!
            var car2 = catalog.Props.First(p =>
                p.Kit.Equals("props/sion_urban_vehicles", StringComparison.OrdinalIgnoreCase) &&
                p.PropId != car.PropId);
            events.Clear();
            var stomp = state.ApplyWalkerTrample(
                car2.X, car2.GroundY, car2.GroundY + 4.5f, car2.Z,
                walkerRadius: 2.5f, massKg: 60_000f, velX: 1.5f, velZ: 0f, dt: 0.016f,
                outEvents: events, simTimeSeconds: 11.0);

            Assert.True(stomp.DestroyedCount >= 1);
            Assert.True(stomp.SpeedRetention < 1.0f && stomp.SpeedRetention >= 0.55f,
                $"Expected speed retention drag in [0.55, 1.0), got {stomp.SpeedRetention}.");
            Assert.Equal(CuratedPropState.Destroyed, state.GetState(car2.PropId));
            Assert.Contains(events, e =>
                e.PropId == car2.PropId &&
                e.State == (byte)CuratedPropState.Destroyed &&
                e.Material == (byte)CuratedPropMaterial.Vehicle &&
                !e.IsCrackOnly &&
                e.IsTrample);
        }

        [Fact]
        public void DirectRaycastAndSplashOrdnance_DestroysMarketStandAndTriggersBoundedExplosivePop()
        {
            using var session = new ArenaSession(seed: 1337, mapKind: ArenaMapKind.Sion, buildNavigation: false);
            var props = session.State.SionCuratedProps;
            Assert.NotNull(props);
            Assert.Equal(2431, props!.Catalog.Count);

            var sink = (IOrdnanceTargetSink)session;

            // 1. Direct raycast into an unobstructed TimberMarket stall
            int hitTile = -1;
            ushort hitPropId = 0;
            Vector3 hitPt = default;
            Vector3 hitNormal = default;
            float hitDist = 0f;
            bool rayHit = false;
            foreach (var candidate in props.Catalog.Props)
            {
                if (candidate.Material != CuratedPropMaterial.TimberMarket)
                {
                    continue;
                }
                Vector3 targetCenter = new(candidate.X, candidate.GroundY + candidate.HeightY * 0.5f, candidate.Z);
                Vector3 rayOrigin = targetCenter + new Vector3(-20f, 0f, 0f);
                if (props.TryRaycastProps(
                    rayOrigin.X, rayOrigin.Y, rayOrigin.Z,
                    1f, 0f, 0f,
                    maxDistance: 40f,
                    out hitTile,
                    out hitPropId,
                    out hitPt,
                    out hitNormal,
                    out hitDist) && hitPropId == candidate.PropId)
                {
                    rayHit = true;
                    break;
                }
            }

            Assert.True(rayHit, "Expected raycast to hit an unobstructed TimberMarket prop.");
            Assert.True(hitDist > 0f && hitDist < 25f);
            Assert.True(hitNormal.LengthSquared() > 0.9f);

            ulong stableId = Box3DPhysicsTileSync.CuratedPropTileStableIdBase + (ulong)hitTile;
            Assert.True(Box3DPhysicsTileSync.IsCuratedPropTileStableId(stableId));

            sink.ApplyCuratedPropImpact(stableId, hitPt, splashRadius: 2.0f, damage: 120f);
            Assert.Equal(CuratedPropState.Destroyed, props.GetState(hitPropId));

            // 2. Explosive fuel tank destroyed via splash -> emits explosive event & triggers bounded secondary pop without recursion
            var fuelTank = props.Catalog.Props.First(p =>
                p.Asset.Contains("fuel_storage_tank", StringComparison.OrdinalIgnoreCase));
            Assert.True(fuelTank.IsExplosive);
            Assert.Equal(CuratedPropMaterial.Industrial, fuelTank.Material);

            Vector3 tankCenter = new(fuelTank.X, fuelTank.GroundY + fuelTank.HeightY * 0.5f, fuelTank.Z);
            sink.ApplySplashDamage(
                tankCenter,
                radius: 6.0f,
                splashDamage: 200f,
                heatTransfer: 20f,
                WeaponVisualClass.Explosive,
                "test_artillery",
                shooterContender: null,
                shooterLabel: "TEST",
                isSpectatorShooter: false,
                shooterEntityId: -1,
                ignoreStableId: 0UL);

            Assert.Equal(CuratedPropState.Destroyed, props.GetState(fuelTank.PropId));
            Assert.True(session.State.ScarLedger.CuratedProps.ContainsKey(fuelTank.PropId));

            // 3. Landmarks are indestructible even against massive blasts
            var landmark = props.Catalog.Props.First(p => p.IsIndestructible);
            Vector3 lmPos = new(landmark.X, landmark.GroundY + 1.0f, landmark.Z);
            sink.ApplySplashDamage(
                lmPos,
                radius: 10.0f,
                splashDamage: 10_000f,
                heatTransfer: 0f,
                WeaponVisualClass.Explosive,
                "test_nuke",
                shooterContender: null,
                shooterLabel: "TEST",
                isSpectatorShooter: false,
                shooterEntityId: -1,
                ignoreStableId: 0UL);
            Assert.Equal(CuratedPropState.Intact, props.GetState(landmark.PropId));
        }

        [Fact]
        public void ScarLedgerRoundTrip_AndRepairAll_RestoresAllCuratedPropsToIntact()
        {
            var sionMap = SionMapLoader.Load();
            var catalog = SionCuratedPropCatalog.LoadOrCreateForSion(sionMap);

            var stateA = new MatchState(seed: 42, mapKind: ArenaMapKind.Sion, buildNavigation: false);
            Assert.NotNull(stateA.SionCuratedProps);

            var targetProps = catalog.Props.Where(p => !p.IsIndestructible).Take(5).ToArray();
            foreach (var p in targetProps)
            {
                Assert.True(stateA.ApplyCuratedPropState(p.PropId, CuratedPropState.Destroyed, recordInLedger: true));
                Assert.Equal(CuratedPropState.Destroyed, stateA.SionCuratedProps!.GetState(p.PropId));
            }

            // Compress -> decompress round-trip
            byte[] compressed = ArenaScarLedger.CompressSnapshot(stateA.ScarLedger.ToSnapshot());
            ArenaScarLedgerSnapshot restoredSnap = ArenaScarLedger.DecompressSnapshot(compressed);
            Assert.NotNull(restoredSnap.CuratedProps);
            Assert.Equal(targetProps.Length, restoredSnap.CuratedProps!.Count);

            // Replay into fresh MatchState
            var stateB = new MatchState(seed: 42, mapKind: ArenaMapKind.Sion, buildNavigation: false, initialScars: restoredSnap);
            foreach (var p in targetProps)
            {
                Assert.Equal(CuratedPropState.Destroyed, stateB.SionCuratedProps!.GetState(p.PropId));
            }

            // RepairArenaScars restores all props to Intact
            stateB.RepairArenaScars();
            Assert.Equal(0, stateB.SionCuratedProps!.DestroyedCount);
            Assert.Empty(stateB.ScarLedger.CuratedProps);
            foreach (var p in targetProps)
            {
                Assert.Equal(CuratedPropState.Intact, stateB.SionCuratedProps.GetState(p.PropId));
            }
        }

        [Fact]
        public void MessagePackUnion27_CuratedPropStateEvent_RoundTripsCleanly()
        {
            ISimEvent ev = new CuratedPropStateEvent
            {
                PropId = 1234,
                State = (byte)CuratedPropState.Destroyed,
                ImpactX = 12.5f,
                ImpactY = 3.25f,
                ImpactZ = -45.75f,
                Material = (byte)CuratedPropMaterial.Vehicle,
                IsCrackOnly = false,
                IsTrample = true,
                IsExplosive = true
            };

            byte[] bytes = MessagePackSerializer.Serialize(ev);
            ISimEvent decoded = MessagePackSerializer.Deserialize<ISimEvent>(bytes);

            var cpe = Assert.IsType<CuratedPropStateEvent>(decoded);
            Assert.Equal((ushort)1234, cpe.PropId);
            Assert.Equal((byte)CuratedPropState.Destroyed, cpe.State);
            Assert.Equal(12.5f, cpe.ImpactX);
            Assert.Equal(3.25f, cpe.ImpactY);
            Assert.Equal(-45.75f, cpe.ImpactZ);
            Assert.Equal((byte)CuratedPropMaterial.Vehicle, cpe.Material);
            Assert.False(cpe.IsCrackOnly);
            Assert.True(cpe.IsTrample);
            Assert.True(cpe.IsExplosive);
        }

        [Fact]
        public void ZeroHitchPerformance_TrampleRaycastAndBlast_UnderOneMillisecond()
        {
            var sionMap = SionMapLoader.Load();
            var catalog = SionCuratedPropCatalog.LoadOrCreateForSion(sionMap);
            var state = new SionCuratedPropDestructionState(catalog);

            var denseProp = catalog.Props.First(p => p.Material == CuratedPropMaterial.LightStreet);
            var events = new List<CuratedPropStateEvent>(16);

            // Warmup JIT
            state.ApplyWalkerTrample(denseProp.X + 50f, denseProp.GroundY, denseProp.GroundY + 4f, denseProp.Z, 2.5f, 60_000f, 5f, 0f, 0.016f, events, 1.0);
            state.TryRaycastProps(denseProp.X - 40f, denseProp.GroundY + 1f, denseProp.Z, 1f, 0f, 0f, 120f, out _, out _, out _, out _, out _);
            state.ApplyBlast(new Vector3(denseProp.X + 50f, denseProp.GroundY + 1f, denseProp.Z), 6f, 25f, events);

            const int iterations = 200;
            long t0 = Stopwatch.GetTimestamp();
            for (int i = 0; i < iterations; i++)
            {
                events.Clear();
                state.ApplyWalkerTrample(denseProp.X + 15f, denseProp.GroundY, denseProp.GroundY + 4f, denseProp.Z, 2.5f, 60_000f, 5f, 0f, 0.016f, events, 2.0 + i);
                state.TryRaycastProps(denseProp.X - 60f, denseProp.GroundY + 1f, denseProp.Z, 1f, 0f, 0f, 200f, out _, out _, out _, out _, out _);
                state.ApplyBlast(new Vector3(denseProp.X + 20f, denseProp.GroundY + 1f, denseProp.Z), 6f, 10f, events);
            }
            double avgMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency / iterations;

            _output.WriteLine($"Avg combined (trample + 200m raycast + 6m blast) over {catalog.Count} props: {avgMs:F4} ms");
            Assert.True(avgMs < 1.0, $"Expected combined trample+raycast+blast < 1.0 ms, got {avgMs:F4} ms.");
        }
    }
}
