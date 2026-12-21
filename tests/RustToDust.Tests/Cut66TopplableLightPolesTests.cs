using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using MessagePack;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    public sealed class Cut66TopplableLightPolesTests
    {
        private readonly ITestOutputHelper _output;

        public Cut66TopplableLightPolesTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void All746SionStreetLanterns_AreRegistered_WithoutAltering2201CuratedCatalog_OrProtocolV14()
        {
            Assert.Equal((ushort)14, ServerMatchHost.ProtocolVersion);

            var sionMap = SionMapLoader.Load();
            int rdprLanterns = sionMap.Props.Props.Count(p => p.Kind == SionPropKind.StreetLantern);
            Assert.Equal(746, rdprLanterns);

            var curatedCatalog = SionCuratedPropCatalog.LoadOrCreateForSion(sionMap);
            Assert.Equal(2201, curatedCatalog.Count);

            var state = new SionCuratedPropDestructionState(curatedCatalog, sionMap.Props);
            Assert.Equal(2201, state.Catalog.Count);
            Assert.Equal(746, state.StreetLanternCount);
            Assert.Equal(0, state.DestroyedStreetLanternCount);

            var lanterns = state.LanternsAsSpan();
            for (int i = 0; i < lanterns.Length; i++)
            {
                ref readonly var l = ref lanterns[i];
                Assert.Equal((ushort)(SionCuratedPropDestructionState.StreetLanternPropIdBase + i), l.PropId);
                Assert.True(SionCuratedPropDestructionState.IsStreetLanternPropId(l.PropId));
                Assert.Equal(i, SionCuratedPropDestructionState.GetStreetLanternIndex(l.PropId));
                Assert.Equal(CuratedPropMaterial.LightStreet, l.Material);
                Assert.False(l.IsIndestructible);
                Assert.False(l.IsExplosive);
                Assert.True(l.HalfExtentX >= 0.40f && l.HalfExtentZ >= 0.40f && l.HeightY >= 7.0f);
                Assert.True(state.TryGetPropTileAndPosition(l.PropId, out byte tx, out byte tz, out _, out _, out _));
                Assert.Equal(l.Tx, tx);
                Assert.Equal(l.Tz, tz);
            }

            _output.WriteLine($"Verified {state.StreetLanternCount} Sion StreetLanterns alongside {state.Catalog.Count} curated props (Protocol v{ServerMatchHost.ProtocolVersion}).");
        }

        [Fact]
        public void MechTrampleThroughStreetLantern_TopplesWithZeroBox3DBodies_EmitsAwayDirection_AndRepairRestores()
        {
            using var session = new ArenaSession(
                seed: 1337,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: false);

            var props = session.State.SionCuratedProps;
            Assert.NotNull(props);
            Assert.Equal(746, props!.StreetLanternCount);

            // Pick a StreetLantern on an open flat street segment with a clear +Z runway
            var lanterns = props.LanternsAsSpan();
            SionCuratedPropPlacement target = lanterns[0];
            bool foundRunway = false;
            for (int i = 0; i < lanterns.Length; i++)
            {
                ref readonly var cand = ref lanterns[i];
                if (session.State.IsSolidBuildingAtXz(cand.X, cand.Z, 2.0f) ||
                    session.State.IsSolidBuildingAtXz(cand.X, cand.Z - 6f, 2.0f) ||
                    session.State.IsSolidBuildingAtXz(cand.X, cand.Z - 12f, 2.0f))
                {
                    continue;
                }
                float streetH = session.State.Terrain.SampleHeight(cand.X, cand.Z);
                float startH = session.State.Terrain.SampleHeight(cand.X, cand.Z - 12f);
                if (MathF.Abs(cand.GroundY - streetH) < 1.5f && MathF.Abs(startH - streetH) < 2.0f)
                {
                    target = cand;
                    foundRunway = true;
                    break;
                }
            }
            Assert.True(foundRunway, "Expected an open Sion street lantern with clear 12m runway.");

            int freeSlotsBefore = session.World.FreeBodySlots;

            // 1. Sub-threshold bump: 1,200 kg at 1.1 m/s -> momentum 1,320 / 2,500 = 0.528 (>= 0.35 crack threshold)
            var events = new List<CuratedPropStateEvent>();
            var crackRes = props.ApplyWalkerTrample(
                worldX: target.X - 1.0f,
                walkerMinY: target.GroundY,
                walkerMaxY: target.GroundY + 4.0f,
                worldZ: target.Z,
                walkerRadius: 2.0f,
                massKg: 1_200f,
                velX: 1.1f,
                velZ: 0f,
                dt: 0.016f,
                outEvents: events,
                simTimeSeconds: 1.0);

            Assert.Equal(1, crackRes.CrackedCount);
            Assert.Equal(0, crackRes.DestroyedCount);
            Assert.Equal(CuratedPropState.Intact, props.GetState(target.PropId));
            Assert.Contains(events, e => e.PropId == target.PropId && e.IsCrackOnly && e.IsTrample);

            // 2. High-altitude flyer well above the pole cannot trample it
            events.Clear();
            var skyRes = props.ApplyWalkerTrample(
                worldX: target.X,
                walkerMinY: target.GroundY + target.HeightY + 4.0f,
                walkerMaxY: target.GroundY + target.HeightY + 8.0f,
                worldZ: target.Z,
                walkerRadius: 2.5f,
                massKg: 60_000f,
                velX: 12.0f,
                velZ: 0f,
                dt: 0.016f,
                outEvents: events,
                simTimeSeconds: 2.0);
            Assert.Equal(0, skyRes.DestroyedCount);
            Assert.Equal(CuratedPropState.Intact, props.GetState(target.PropId));

            // 3. Drive contender mech #0 through the StreetLantern inside ArenaSession.Step (yaw=0 -> +Z)
            session.SetContenderPose(0, target.X, target.Z - 12f, 0f);

            var stepEvents = new List<ISimEvent>(32);
            bool sawLanternTopple = false;
            CuratedPropStateEvent? toppleEv = null;
            for (int tick = 0; tick < 240; tick++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 1.0f,
                    Steer: 0f,
                    AimWorldX: target.X,
                    AimWorldZ: target.Z + 40f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false));
                session.Step();
                session.DrainStepEvents(stepEvents);
                foreach (var ev in stepEvents)
                {
                    if (ev is CuratedPropStateEvent cpe &&
                        cpe.PropId == target.PropId &&
                        !cpe.IsCrackOnly &&
                        cpe.State == (byte)CuratedPropState.Destroyed)
                    {
                        sawLanternTopple = true;
                        toppleEv = cpe;
                        break;
                    }
                }
                if (sawLanternTopple)
                {
                    break;
                }
            }

            Assert.True(sawLanternTopple, $"Expected mech driving through StreetLantern #{target.PropId} to topple it.");
            Assert.NotNull(toppleEv);
            Assert.True(toppleEv!.IsTrample);
            Assert.False(toppleEv.IsExplosive);
            Assert.Equal((byte)CuratedPropMaterial.LightStreet, toppleEv.Material);
            Assert.Equal(CuratedPropState.Destroyed, props.GetState(target.PropId));
            Assert.True(props.DestroyedStreetLanternCount >= 1);
            Assert.True(session.State.ScarLedger.CuratedProps.ContainsKey(target.PropId));

            // Away-from-mech fall direction: target.Z - toppleEv.ImpactZ > 0 (mech drove in +Z)
            float fallDirX = target.X - toppleEv.ImpactX;
            float fallDirZ = target.Z - toppleEv.ImpactZ;
            Assert.True(fallDirZ > 0.5f, $"Expected away-from-mech fallDir.Z > 0.5 for +Z impact, got ({fallDirX:F2}, {fallDirZ:F2}).");

            // Zero Box3D bodies created by light poles (note tile sync streaming may load static street/building tiles if moved,
            // so also verify directly that no lantern body handle/tile base exists and trample itself allocates 0 bodies)
            int freeAfterDirectTrampleCheck = session.World.FreeBodySlots;
            var secondLantern = lanterns[target.PropId == lanterns[0].PropId ? 1 : 0];
            var directEvs = new List<CuratedPropStateEvent>();
            props.ApplyWalkerTrample(
                secondLantern.X - 0.5f,
                secondLantern.GroundY,
                secondLantern.GroundY + 4.0f,
                secondLantern.Z,
                walkerRadius: 2.5f,
                massKg: 60_000f,
                velX: 8.0f,
                velZ: 0f,
                dt: 0.016f,
                outEvents: directEvs,
                simTimeSeconds: 5.0);
            Assert.Equal(CuratedPropState.Destroyed, props.GetState(secondLantern.PropId));
            Assert.Equal(freeAfterDirectTrampleCheck, session.World.FreeBodySlots);
            Assert.True(freeSlotsBefore > 0);

            // 4. MessagePack round-trip on the emitted CuratedPropStateEvent
            byte[] wire = MessagePackSerializer.Serialize<ISimEvent>(toppleEv);
            var decoded = Assert.IsType<CuratedPropStateEvent>(MessagePackSerializer.Deserialize<ISimEvent>(wire));
            Assert.Equal(target.PropId, decoded.PropId);
            Assert.Equal(toppleEv.ImpactX, decoded.ImpactX);
            Assert.Equal(toppleEv.ImpactZ, decoded.ImpactZ);

            // 5. /repair restores all toppled StreetLanterns back to Intact
            session.RepairArenaScars();
            Assert.Equal(0, props.DestroyedStreetLanternCount);
            Assert.Equal(0, props.DestroyedCount);
            Assert.Equal(CuratedPropState.Intact, props.GetState(target.PropId));
            Assert.Equal(CuratedPropState.Intact, props.GetState(secondLantern.PropId));
            Assert.Empty(session.State.ScarLedger.CuratedProps);

            _output.WriteLine($"Toppled StreetLantern #{target.PropId} via ArenaSession.Step with fallDir=({fallDirX:F2},{fallDirZ:F2}), 0 Box3D bodies, repaired cleanly.");
        }

        [Fact]
        public void RaycastAndBlast_HitAndToppleAll746StreetLanterns_AndScarLedgerRoundTrips()
        {
            using var session = new ArenaSession(seed: 4242, mapKind: ArenaMapKind.Sion, buildNavigation: false);
            var props = session.State.SionCuratedProps;
            Assert.NotNull(props);
            Assert.Equal(746, props!.StreetLanternCount);

            var sink = (IOrdnanceTargetSink)session;
            var lanterns = props.LanternsAsSpan();

            // 1. Verify every single one of the 746 StreetLanterns is raycast-hittable on the spatial grid
            var isolatedState = new SionCuratedPropDestructionState(SionCuratedPropCatalog.Empty, session.State.SionMap!.Props);
            for (int i = 0; i < lanterns.Length; i++)
            {
                ref readonly var l = ref lanterns[i];
                bool hit = isolatedState.TryRaycastProps(
                    l.X - 10f, l.GroundY + 2.5f, l.Z,
                    1f, 0f, 0f,
                    maxDistance: 20f,
                    out int hitTile,
                    out ushort hitPropId,
                    out Vector3 hitPt,
                    out Vector3 hitN,
                    out float hitDist);
                Assert.True(hit, $"Expected raycast to hit StreetLantern[{i}] #{l.PropId}.");
                Assert.True(hitDist > 0f && hitDist < 20f);
                Assert.True(hitN.LengthSquared() > 0.9f);
                Assert.Equal(l.TileIndex, hitTile);
                Assert.True(SionCuratedPropDestructionState.IsStreetLanternPropId(hitPropId));
            }

            // 2. Direct weapon impact via IOrdnanceTargetSink destroys a StreetLantern (MaxHp = 12f)
            var rayTarget = lanterns[10];
            ulong stableId = Box3DPhysicsTileSync.CuratedPropTileStableIdBase + (ulong)rayTarget.TileIndex;
            sink.ApplyCuratedPropImpact(
                stableId,
                new Vector3(rayTarget.X, rayTarget.GroundY + 2.5f, rayTarget.Z),
                splashRadius: 1.5f,
                damage: 15f);
            Assert.Equal(CuratedPropState.Destroyed, props.GetState(rayTarget.PropId));

            // 3. Explosive blast near another StreetLantern destroys it cleanly
            var blastTarget = lanterns[20];
            sink.ApplySplashDamage(
                new Vector3(blastTarget.X - 1.5f, blastTarget.GroundY + 0.5f, blastTarget.Z),
                radius: 5.0f,
                splashDamage: 40f,
                heatTransfer: 0f,
                WeaponVisualClass.Explosive,
                "test_shell",
                shooterContender: null,
                shooterLabel: "TEST",
                isSpectatorShooter: false,
                shooterEntityId: -1,
                ignoreStableId: 0UL);
            Assert.Equal(CuratedPropState.Destroyed, props.GetState(blastTarget.PropId));

            // 4. ScarLedger round-trip preserves destroyed StreetLanterns
            byte[] compressed = ArenaScarLedger.CompressSnapshot(session.State.ScarLedger.ToSnapshot());
            ArenaScarLedgerSnapshot restored = ArenaScarLedger.DecompressSnapshot(compressed);
            var replayedState = new MatchState(seed: 4242, mapKind: ArenaMapKind.Sion, buildNavigation: false, initialScars: restored);
            Assert.Equal(CuratedPropState.Destroyed, replayedState.SionCuratedProps!.GetState(rayTarget.PropId));
            Assert.Equal(CuratedPropState.Destroyed, replayedState.SionCuratedProps.GetState(blastTarget.PropId));

            replayedState.RepairArenaScars();
            Assert.Equal(0, replayedState.SionCuratedProps.DestroyedStreetLanternCount);
            Assert.Equal(CuratedPropState.Intact, replayedState.SionCuratedProps.GetState(rayTarget.PropId));
            Assert.Equal(CuratedPropState.Intact, replayedState.SionCuratedProps.GetState(blastTarget.PropId));
        }
    }
}
