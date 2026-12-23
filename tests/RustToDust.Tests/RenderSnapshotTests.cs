using System;
using System.Collections.Generic;
using System.Numerics;
using RustToDust.Client;
using RustToDust.Core;
using RustToDust.Net.Renderer;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class RenderSnapshotTests
    {
        [Fact]
        public void DesertKeyframeAndDelta_MessagePackRoundTrip_PreservesPoseWalkerScarsWeatherAndEvents()
        {
            using var local = new LocalArenaSession(
                seed: 1337,
                mapKind: ArenaMapKind.Desert,
                skipInitialDrop: true,
                weatherMode: WeatherMode.OvercastFog,
                timeOfDayMode: TimeOfDayMode.Dusk);

            var state = local.ViewState;
            var c0 = state.Contenders[0];
            c0.X = 42.5f;
            c0.Y = state.Terrain.SampleHeight(42.5f, -18.25f) + 2.0f;
            c0.Z = -18.25f;
            var rot0 = Quaternion.Normalize(Quaternion.CreateFromAxisAngle(Vector3.UnitY, 0.75f));
            c0.CurrRotX = rot0.X;
            c0.CurrRotY = rot0.Y;
            c0.CurrRotZ = rot0.Z;
            c0.CurrRotW = rot0.W;
            c0.VelX = 3.5f;
            c0.VelY = 0.0f;
            c0.VelZ = -2.0f;
            c0.MaxThermalRatio = 0.62f;

            // Equip a walker chassis on contender 1 so WalkerVisualSnapshot round-trip is exercised directly
            var c1 = state.Contenders[1];
            ChassisSpec? walkerSpec = null;
            foreach (var kv in Catalog.ChassisById)
            {
                if (kv.Value.IsWalker)
                {
                    walkerSpec = kv.Value;
                    break;
                }
            }
            Assert.NotNull(walkerSpec);
            c1.Grid = new ChassisGrid(walkerSpec!);
            var sampleWalker = new WalkerVisualSnapshot
            {
                LegCount = 2,
                GeomScale = 1.15f,
                IsDigitigrade = true,
                IsArachnidUp = false,
                ComPos = new Vector3(c1.X, c1.Y, c1.Z),
                ComRot = Quaternion.Identity,
                PelvisOffset = new Vector3(0.02f, -0.15f, 0.04f),
                LeanPitch = 0.08f,
                LeanRoll = -0.05f
            };
            sampleWalker.LegAngles[0] = new WalkerLegAngles { HipPitch = 0.35f, HipRoll = 0.04f, KneeFlex = -0.6f, HockFlex = 0.25f, AnklePitch = 0.1f };
            sampleWalker.LegAngles[1] = new WalkerLegAngles { HipPitch = -0.25f, HipRoll = -0.04f, KneeFlex = -0.45f, HockFlex = 0.2f, AnklePitch = -0.08f };
            sampleWalker.FootNormal[0] = Vector3.UnitY;
            sampleWalker.FootNormal[1] = Vector3.Normalize(new Vector3(0.1f, 0.99f, 0f));
            sampleWalker.LoadG[0] = 1.2f;
            sampleWalker.LoadG[1] = 0.4f;

            // Stamp a crater onto Desert terrain
            float craterX = 12f;
            float craterZ = -14f;
            float preCraterY = state.Terrain.SampleHeight(craterX, craterZ);
            state.ApplyTerrainStamp(new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Crater,
                X = craterX,
                Z = craterZ,
                Radius = 6.5f,
                Depth = 2.2f
            }, recordInLedger: true);
            float postCraterY = state.Terrain.SampleHeight(craterX, craterZ);
            Assert.True(postCraterY < preCraterY - 0.5f);

            var keyframeEvents = new List<ISimEvent>
            {
                new ShotFiredEvent
                {
                    TracerId = 101,
                    ShooterId = 0,
                    StartX = c0.X, StartY = c0.Y + 1f, StartZ = c0.Z,
                    EndX = c1.X, EndY = c1.Y + 1f, EndZ = c1.Z,
                    ColorRgba = 0xFFCC44FFu,
                    Ttl = 0.25f,
                    WeaponClass = (byte)WeaponVisualClass.Autocannon,
                    WeaponId = "ac_20"
                },
                new HitImpactEvent
                {
                    EventId = 202,
                    HitX = c1.X, HitY = c1.Y + 1f, HitZ = c1.Z,
                    NormalX = 0f, NormalY = 1f, NormalZ = 0f,
                    SourceX = c0.X, SourceY = c0.Y + 1f, SourceZ = c0.Z,
                    TargetKind = (byte)HitTargetKind.Terrain,
                    TargetId = -1,
                    WeaponClass = (byte)WeaponVisualClass.Autocannon,
                    WeaponId = "ac_20",
                    Ttl = 0.5f
                }
            };

            bool SampleWalker(bool isContender, int id, out WalkerVisualSnapshot snap)
            {
                if (isContender && id == 1)
                {
                    snap = sampleWalker;
                    return true;
                }
                snap = default;
                return false;
            }

            var keyframeDto = RenderSnapshotBuilder.CaptureKeyframe(
                state,
                localContenderId: 0,
                snapshotSeq: 1,
                matchGeneration: 7,
                recentEvents: keyframeEvents,
                walkerSampler: SampleWalker);

            byte[] keyframeBytes = RenderSnapshotBuilder.Serialize(keyframeDto);
            var decodedKeyframe = RenderSnapshotBuilder.Deserialize(keyframeBytes);

            using var snapshotSession = new SnapshotArenaSession();
            Assert.True(snapshotSession.ApplySnapshot(decodedKeyframe));
            Assert.True(snapshotSession.HasKeyframe);
            Assert.Equal(7u, snapshotSession.MatchGeneration);
            Assert.Equal(1u, snapshotSession.LastSnapshotSeq);

            // Pose & loadout parity
            var (pos0, q0, vel0) = snapshotSession.GetInterpolatedContenderPose(0, 1f);
            Assert.InRange(Vector3.Distance(pos0, new Vector3(c0.X, c0.Y, c0.Z)), 0f, 1e-4f);
            Assert.InRange(MathF.Abs(Quaternion.Dot(q0, rot0)), 0.9999f, 1.0001f);
            Assert.InRange(Vector3.Distance(vel0, new Vector3(c0.VelX, c0.VelY, c0.VelZ)), 0f, 1e-4f);
            Assert.Equal(c0.Grid.Spec.Id, snapshotSession.ViewState.Contenders[0].Grid.Spec.Id);
            Assert.Equal(c1.Grid.Spec.Id, snapshotSession.ViewState.Contenders[1].Grid.Spec.Id);

            // Walker snapshot parity
            Assert.True(snapshotSession.TrySampleInterpolatedWalkerPose(true, 1, 1f, out var rtWalker));
            Assert.Equal(2, rtWalker.LegCount);
            Assert.Equal(sampleWalker.GeomScale, rtWalker.GeomScale, 4);
            Assert.Equal(sampleWalker.LegAngles[0].HipPitch, rtWalker.LegAngles[0].HipPitch, 4);
            Assert.Equal(sampleWalker.LegAngles[1].KneeFlex, rtWalker.LegAngles[1].KneeFlex, 4);
            Assert.Equal(sampleWalker.LoadG[0], rtWalker.LoadG[0], 4);

            // Terrain crater scar parity
            float rtCraterY = snapshotSession.ViewState.Terrain.SampleHeight(craterX, craterZ);
            Assert.Equal(postCraterY, rtCraterY, 2);

            // Weather parity
            Assert.Equal(state.Weather.Mode, snapshotSession.ViewState.Weather.Mode);
            Assert.Equal(state.Weather.TimeOfDay, snapshotSession.ViewState.Weather.TimeOfDay);
            Assert.Equal(state.Weather.CloudCover, snapshotSession.ViewState.Weather.CloudCover, 3);

            // Events parity
            var drained = new List<ISimEvent>();
            snapshotSession.DrainSimEvents(drained);
            Assert.Equal(2, drained.Count);
            Assert.IsType<ShotFiredEvent>(drained[0]);
            Assert.IsType<HitImpactEvent>(drained[1]);

            // Pure-C# static terrain raycast hits ground
            var rayHit = snapshotSession.CastStaticWorldRayClosest(
                new Vector3(0f, 80f, 0f),
                new Vector3(0f, -200f, 0f));
            Assert.True(rayHit.Hit);
            Assert.InRange(rayHit.Fraction, 0f, 1f);

            // Delta update + stale/wrong-gen rejection
            c0.X += 4.0f;
            c0.Z += 2.0f;
            state.Time += 0.1f;
            var deltaEvents = new List<ISimEvent>
            {
                new TerrainStampEvent
                {
                    Kind = (byte)TerrainStampKind.Crater,
                    X = -20f,
                    Z = 15f,
                    Radius = 5f,
                    Depth = 1.8f
                }
            };
            var deltaDto = RenderSnapshotBuilder.CaptureDelta(
                state,
                localContenderId: 0,
                snapshotSeq: 2,
                matchGeneration: 7,
                recentEvents: deltaEvents,
                walkerSampler: SampleWalker);

            var decodedDelta = RenderSnapshotBuilder.Deserialize(RenderSnapshotBuilder.Serialize(deltaDto));

            // Wrong generation must be rejected
            decodedDelta.MatchGeneration = 8;
            Assert.False(snapshotSession.ApplySnapshot(decodedDelta));
            decodedDelta.MatchGeneration = 7;

            // Valid monotonic delta succeeds
            Assert.True(snapshotSession.ApplySnapshot(decodedDelta));
            Assert.Equal(2u, snapshotSession.LastSnapshotSeq);

            // Duplicate / stale seq must be rejected
            Assert.False(snapshotSession.ApplySnapshot(decodedDelta));

            // Midpoint interpolation between prev and curr pose
            var (midPos, _, _) = snapshotSession.GetInterpolatedContenderPose(0, 0.5f);
            Assert.Equal(44.5f, midPos.X, 3);
            Assert.Equal(-17.25f, midPos.Z, 3);

            var (endPos, _, _) = snapshotSession.GetInterpolatedContenderPose(0, 1.0f);
            Assert.Equal(46.5f, endPos.X, 3);
            Assert.Equal(-16.25f, endPos.Z, 3);

            drained.Clear();
            snapshotSession.DrainSimEvents(drained);
            Assert.Single(drained);
            Assert.IsType<TerrainStampEvent>(drained[0]);
        }

        [Fact]
        public void SionKeyframe_RoundTrip_ReusesSharedSionMapAndPreservesBuildingTreeAndCraterScars()
        {
            var sharedSionMap = SionMapLoader.Load();
            Assert.NotNull(sharedSionMap.CityCatalog);
            Assert.True(sharedSionMap.CityCatalog!.Buildings.Count > 0);
            Assert.True(sharedSionMap.Trees.Count > 0);

            using var local = new LocalArenaSession(
                seed: 2026,
                mapKind: ArenaMapKind.Sion,
                skipInitialDrop: true,
                weatherMode: WeatherMode.RainStorm,
                timeOfDayMode: TimeOfDayMode.Night);

            var state = local.ViewState;
            Assert.NotNull(state.SionCity);
            Assert.NotNull(state.SionTrees);

            // Apply a crater, a building fracture, and a tree destruction
            state.ApplyTerrainStamp(new TerrainStampEvent
            {
                Kind = (byte)TerrainStampKind.Crater,
                X = 0f,
                Z = 0f,
                Radius = 5.5f,
                Depth = 1.6f
            }, recordInLedger: true);

            ushort buildingId = 0;
            Assert.True(state.ApplyBuildingFracture(buildingId, collapsedMask: 0x03UL, damagedMask: 0x0FUL, recordInLedger: true));

            ushort treeId = 0;
            Assert.True(state.ApplyTreeState(treeId, SionTreeState.Snapped, recordInLedger: true));

            var events = new List<ISimEvent>
            {
                new ShotFiredEvent
                {
                    TracerId = 77,
                    ShooterId = 0,
                    StartX = 0f, StartY = 500f, StartZ = 0f,
                    EndX = 10f, EndY = 500f, EndZ = 10f,
                    ColorRgba = 0xFFFFFFFFu,
                    Ttl = 0.2f,
                    WeaponClass = (byte)WeaponVisualClass.GaussRail,
                    WeaponId = "gauss_rifle"
                }
            };

            var keyframe = RenderSnapshotBuilder.CaptureKeyframe(
                local,
                snapshotSeq: 1,
                matchGeneration: 3,
                recentEvents: events);

            var decoded = RenderSnapshotBuilder.Deserialize(RenderSnapshotBuilder.Serialize(keyframe));

            int providerCalls = 0;
            using var snapshotSession = new SnapshotArenaSession(
                sharedSionMapProvider: kind =>
                {
                    if (kind == ArenaMapKind.Sion)
                    {
                        providerCalls++;
                        return sharedSionMap;
                    }
                    return null;
                });

            Assert.True(snapshotSession.ApplySnapshot(decoded));
            Assert.Equal(1, providerCalls);
            Assert.Same(sharedSionMap, snapshotSession.ViewState.SionMap);

            // Building fracture parity
            Assert.NotNull(snapshotSession.ViewState.SionCity);
            Assert.Equal(0x03UL, snapshotSession.ViewState.SionCity!.GetCollapsedMask(buildingId));
            Assert.Equal(0x0FUL, snapshotSession.ViewState.SionCity.GetDamagedMask(buildingId));

            // Tree destruction parity
            Assert.NotNull(snapshotSession.ViewState.SionTrees);
            Assert.Equal(SionTreeState.Snapped, snapshotSession.ViewState.SionTrees!.GetState(treeId));

            // Weather parity
            Assert.Equal(WeatherMode.RainStorm, snapshotSession.ViewState.Weather.Mode);
            Assert.Equal(TimeOfDayMode.Night, snapshotSession.ViewState.Weather.TimeOfDay);

            // Drone swarm parity
            if (state.CameraDrones is { Count: > 0 })
            {
                Assert.Equal(state.CameraDrones.Count, snapshotSession.CameraDroneCapacity);
            }

            // Events parity
            var drained = new List<ISimEvent>();
            snapshotSession.DrainSimEvents(drained);
            Assert.Single(drained);
            Assert.IsType<ShotFiredEvent>(drained[0]);
        }

        [Fact]
        public void SkyVisibilityGrid_CollectDirtyTiles_EnqueuesTilesOnCrossMatchDestructionSwitchWithSameColVersion()
        {
            var sionMap = SionMapLoader.Load();
            Assert.NotNull(sionMap.CityCatalog);
            var catalog = sionMap.CityCatalog!;
            var terrain = TerrainField.LoadSharedHeightmap(
                sionMap.Metadata.SizeMeters,
                sionMap.Metadata.GridRes,
                sionMap.Metadata.TileGrid,
                sionMap.BaseDem,
                sionMap.BaseDemMinY,
                sionMap.BaseDemScale,
                sionMap.Metadata.MinY,
                sionMap.Metadata.MaxY,
                seed: 1);

            var destA = new SionCityDestructionState(catalog, terrain);
            var destB = new SionCityDestructionState(catalog, terrain);

            // Fracture two different buildings so both states have the exact same ColVersion (1)
            Assert.True(destA.ApplyFractureState(0, collapsedMask: 0x01UL, damagedMask: 0x01UL));
            Assert.True(destB.ApplyFractureState((ushort)Math.Min(50, catalog.Buildings.Count - 1), collapsedMask: 0x01UL, damagedMask: 0x01UL));
            Assert.Equal(destA.ColVersion, destB.ColVersion);

            var grid = new SkyVisibilityGrid();
            grid.RebuildForMap(ArenaMapKind.Sion, terrain, catalog, destA, null);
            Assert.False(grid.CollectDirtyTiles(catalog, destA));

            // Switching to destB with identical ColVersion must still detect reference change and enqueue dirty tiles
            Assert.True(grid.CollectDirtyTiles(catalog, destB));
            Assert.True(grid.QueuedDirtyTileCount > 0);
        }
    }
}
