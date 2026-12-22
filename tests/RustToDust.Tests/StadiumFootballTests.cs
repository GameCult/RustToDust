using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Numerics;
using MessagePack;
using RustToDust.Core;
using RustToDust.Core.Audio;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    public sealed class StadiumFootballTests
    {
        private readonly ITestOutputHelper _output;

        public StadiumFootballTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void StadiumFootball_SpawnsOnSionCenterSpot_AndDoesNotSpawnOnDesert()
        {
            using var desert = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                slot0Human: true,
                skipInitialDrop: true,
                enableCameraDrones: false,
                enableBackgroundCollisionWarm: false);
            Assert.False(desert.State.StadiumFootball.Enabled);
            Assert.Null(desert.GetStadiumFootballBody());

            using var sion = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableCameraDrones: false,
                enableBackgroundCollisionWarm: false);
            Assert.True(sion.State.StadiumFootball.Enabled);
            Assert.False(sion.State.StadiumFootball.GoalScoredThisMatch);

            var body = sion.GetStadiumFootballBody();
            Assert.NotNull(body);
            Vector3 expectedCenter = SionStadiumFootball.GetCenterSpotBallPosition();
            Assert.True(
                Vector3.Distance(sion.State.StadiumFootball.Position, expectedCenter) < 0.01f,
                $"Expected ball on Sion center spot {expectedCenter}, got {sion.State.StadiumFootball.Position}");

            // Step a few ticks at rest and confirm the ball rests cleanly on the 6.59 m pitch deck
            for (int i = 0; i < 10; i++)
            {
                sion.Step();
            }
            Assert.InRange(sion.State.StadiumFootball.Position.Y, SionStadiumFootball.PitchSurfaceY + SionStadiumFootball.BallRadius - 0.06f, SionStadiumFootball.PitchSurfaceY + SionStadiumFootball.BallRadius + 0.10f);
            _output.WriteLine($"Sion football resting pose: {sion.State.StadiumFootball.Position}");
        }

        [Fact]
        public void StadiumFootball_ImpulseKickMovesAndRotatesBox3DBody_AndWeaponShotHitsBall()
        {
            using var session = new ArenaSession(
                seed: 101,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableCameraDrones: false,
                enableBackgroundCollisionWarm: false);

            Vector3 startPos = session.State.StadiumFootball.Position;
            Quaternion startRot = session.State.StadiumFootball.Rotation;

            // Off-center impulse along +U produces both linear travel and spin
            Vector3 kickPoint = startPos + new Vector3(0f, 0.35f, 0f);
            Vector3 kickImpulse = SionStadiumFootball.UDir * 2200f;
            session.KickStadiumFootball(kickImpulse, kickPoint, kickerContenderId: 0);

            for (int i = 0; i < 20; i++)
            {
                session.Step();
            }

            Vector3 afterPos = session.State.StadiumFootball.Position;
            Quaternion afterRot = session.State.StadiumFootball.Rotation;
            float distMoved = Vector3.Distance(startPos, afterPos);
            float rotDot = MathF.Abs(Quaternion.Dot(startRot, afterRot));

            Assert.True(distMoved > 2.5f, $"Expected kick to move ball > 2.5 m, moved {distMoved:F3} m");
            Assert.True(rotDot < 0.995f, $"Expected kick to rotate ball (dot={rotDot:F5})");
            Assert.Equal(0, session.State.StadiumFootball.LastTouchedByEntityId);

            // Also verify direct weapon impact via ApplyDirectHit imparts impulse & tracks scorer
            var sink = (IOrdnanceTargetSink)session;
            Vector3 preShotPos = session.State.StadiumFootball.Position;
            sink.ApplyDirectHit(
                ArenaSession.StadiumFootballStableId,
                (preShotPos.X, preShotPos.Y + 0.25f, preShotPos.Z),
                SionStadiumFootball.VDir,
                preShotPos - SionStadiumFootball.VDir * 8f,
                WeaponVisualClass.ThermalBeam,
                Catalog.TourbillonVuvuzela.Id,
                isAirburst: false,
                damage: 25f,
                heatTransfer: 8f,
                shooterContender: session.State.Contenders[1],
                shooterLabel: session.State.Contenders[1].Name,
                isSpectatorShooter: false,
                shooterEntityId: 1);

            for (int i = 0; i < 10; i++)
            {
                session.Step();
            }
            Assert.Equal(1, session.State.StadiumFootball.LastTouchedByEntityId);
            Assert.True(Vector3.Distance(preShotPos, session.State.StadiumFootball.Position) > 0.4f);
        }

        [Theory]
        [InlineData(1)]
        [InlineData(-1)]
        public void StadiumFootball_GoalmouthTriggersBroadcastAndVuvuzelaDropOnce_AndPreventsDoubleSpawn(int goalSign)
        {
            using var session = new ArenaSession(
                seed: 77 + goalSign,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableCameraDrones: false,
                enableBackgroundCollisionWarm: false);
            session.RecordStepEvents = true;

            var body = session.GetStadiumFootballBody()!.Value;
            var scorer = session.State.Contenders[0];
            session.State.StadiumFootball.LastTouchedByEntityId = scorer.Id;

            int dropsBefore = session.State.GroundDrops.Count;
            int vuvuzelaCountBefore = session.State.GroundDrops.Count(d => string.Equals(d.Module?.Id, Catalog.TourbillonVuvuzela.Id, StringComparison.Ordinal));
            Assert.Equal(0, vuvuzelaCountBefore);

            // Place the ball inside the goalmouth trigger volume at +-PitchHalfLength
            Vector3 goalPos = SionStadiumFootball.PitchLocalToWorld(
                goalSign * (SionStadiumFootball.PitchHalfLength + 1.5f),
                SionStadiumFootball.BallRadius + 0.1f,
                0f);
            session.World.SetBodyMotion(
                body,
                position: (goalPos.X, goalPos.Y, goalPos.Z),
                linearVelocity: (SionStadiumFootball.UDir.X * goalSign * 4f, 0f, SionStadiumFootball.UDir.Z * goalSign * 4f));

            session.Step();

            Assert.True(session.State.StadiumFootball.GoalScoredThisMatch);
            Assert.Equal(goalSign, session.State.StadiumFootball.LastScoringGoalSign);
            Assert.Contains(
                session.State.Broadcast.Lines,
                l => l.Kind == BroadcastKind.StadiumGoal &&
                     l.Text.Contains(scorer.Name, StringComparison.Ordinal) &&
                     l.Text.Contains("Vuvuzela", StringComparison.OrdinalIgnoreCase));

            var vuvuzelaDrops = session.State.GroundDrops
                .Where(d => string.Equals(d.Module?.Id, Catalog.TourbillonVuvuzela.Id, StringComparison.Ordinal))
                .ToList();
            Assert.Single(vuvuzelaDrops);
            Assert.True(vuvuzelaDrops[0].IsContested);
            Assert.Equal(dropsBefore + 1, session.State.GroundDrops.Count);

            Vector3 expectedDrop = SionStadiumFootball.GetRewardDropPosition(goalSign);
            float dxDrop = vuvuzelaDrops[0].X - expectedDrop.X;
            float dzDrop = vuvuzelaDrops[0].Z - expectedDrop.Z;
            float dropDist = MathF.Sqrt(dxDrop * dxDrop + dzDrop * dzDrop);
            Assert.True(dropDist < 0.05f, $"Expected reward drop at {expectedDrop}, got ({vuvuzelaDrops[0].X}, {vuvuzelaDrops[0].Z})");

            var events = new List<ISimEvent>();
            session.DrainStepEvents(events);
            Assert.Contains(events, e => e is StadiumGoalEvent sg && sg.GoalSign == goalSign && sg.RewardDropId == vuvuzelaDrops[0].Id);

            // Re-entering the opposite goalmouth after scoring must NOT double-spawn
            Vector3 otherGoalPos = SionStadiumFootball.PitchLocalToWorld(
                -goalSign * (SionStadiumFootball.PitchHalfLength + 1.5f),
                SionStadiumFootball.BallRadius + 0.1f,
                0f);
            session.World.SetBodyMotion(
                body,
                position: (otherGoalPos.X, otherGoalPos.Y, otherGoalPos.Z),
                linearVelocity: (0f, 0f, 0f));
            session.Step();
            session.Step();

            int vuvuzelaCountAfter = session.State.GroundDrops.Count(d => string.Equals(d.Module?.Id, Catalog.TourbillonVuvuzela.Id, StringComparison.Ordinal));
            Assert.Equal(1, vuvuzelaCountAfter);
        }

        [Fact]
        public void StadiumFootball_RepairAndMatchReset_ResetBallToCenterAndRearmGoalTrigger()
        {
            using var host = new ServerMatchHost(
                IPAddress.Loopback,
                0,
                seed: 202,
                mapKind: ArenaMapKind.Sion,
                autoRestartSec: 0,
                persistScars: false);

            var session = host.Session;
            var body = session.GetStadiumFootballBody()!.Value;
            Vector3 goalPos = SionStadiumFootball.PitchLocalToWorld(
                SionStadiumFootball.PitchHalfLength + 1.2f,
                SionStadiumFootball.BallRadius + 0.1f,
                0f);
            session.World.SetBodyMotion(body, position: (goalPos.X, goalPos.Y, goalPos.Z));
            session.Step();
            Assert.True(session.State.StadiumFootball.GoalScoredThisMatch);

            // 1. /repair resets ball to center spot and clears GoalScoredThisMatch
            host.RepairArenaScars();
            Assert.False(session.State.StadiumFootball.GoalScoredThisMatch);
            Assert.True(
                Vector3.Distance(session.State.StadiumFootball.Position, SionStadiumFootball.GetCenterSpotBallPosition()) < 0.05f,
                "Expected RepairArenaScars to reset football to center spot");

            // Re-armed goal trigger fires again after /repair
            var bodyAfterRepair = session.GetStadiumFootballBody()!.Value;
            session.World.SetBodyMotion(bodyAfterRepair, position: (goalPos.X, goalPos.Y, goalPos.Z));
            session.Step();
            Assert.True(session.State.StadiumFootball.GoalScoredThisMatch);

            // 2. Match restart (ResetMatch) resets ball to center spot and clears GoalScoredThisMatch
            host.ResetMatch(203, ArenaMapKind.Sion, startInLobby: false);
            Assert.False(host.Session.State.StadiumFootball.GoalScoredThisMatch);
            Assert.True(
                Vector3.Distance(host.Session.State.StadiumFootball.Position, SionStadiumFootball.GetCenterSpotBallPosition()) < 0.05f,
                "Expected ResetMatch to reset football to center spot");
        }

        [Fact]
        public void TourbillonVuvuzela_ProtocolV14_Ordnance_Audio_AndReplicationStayValid()
        {
            Assert.Equal((ushort)14, ServerMatchHost.ProtocolVersion);
            Assert.True(Catalog.TryGetModule("vuvuzela", out var vuvuzela));
            Assert.True(vuvuzela.IsImperial);
            Assert.Equal(HardpointKind.Weapon, vuvuzela.Kind);

            // Mountable on starter Jackal 1x1 roof hardpoint and resolves in OrdnanceCatalogMapper
            var grid = new ChassisGrid(Catalog.Jackal);
            Assert.True(grid.TryMount(vuvuzela, "hp.weapon.roof"));
            var root = OrdnanceCatalogMapper.ResolveRoot(vuvuzela);
            Assert.True(root.Range > 10f && root.SplashRadius > 0f);

            // Procedural audio cues synthesize cleanly without clipping
            var vuvuClip = PcmSynth.Synthesize(ProceduralCueId.VuvuzelaBlast, wetMixMode: true);
            var hornClip = PcmSynth.Synthesize(ProceduralCueId.StadiumGoalHorn, wetMixMode: true);
            Assert.Equal("vuvuzela_blast", vuvuClip.Key);
            Assert.Equal("stadium_goal_horn", hornClip.Key);
            Assert.True(vuvuClip.Samples.Max(MathF.Abs) <= 0.92f);
            Assert.True(hornClip.Samples.Max(MathF.Abs) <= 0.92f);

            // MessagePack round-trip for new ISimEvent union records
            ISimEvent[] evs =
            {
                new StadiumFootballStateEvent
                {
                    PosX = 1014.924f, PosY = 7.73f, PosZ = -161.846f,
                    RotW = 1f, GoalScoredThisMatch = false, LastTouchedByEntityId = 0, SnapPrev = true
                },
                new StadiumGoalEvent
                {
                    GoalSign = 1, ScorerContenderId = 0, GoalX = 1059f, GoalY = 9f, GoalZ = -133f, RewardDropId = 77
                }
            };
            byte[] packed = MessagePackSerializer.Serialize(evs);
            var unpacked = MessagePackSerializer.Deserialize<ISimEvent[]>(packed);
            Assert.Equal(2, unpacked.Length);
            Assert.IsType<StadiumFootballStateEvent>(unpacked[0]);
            Assert.IsType<StadiumGoalEvent>(unpacked[1]);

            // Static stable-ID classification & NaN out-of-bounds guards
            Assert.True(ArenaSession.IsStaticWorldStableId(ArenaSession.StadiumPitchMeshStableId));
            Assert.True(ArenaSession.IsStaticDriveSurfaceStableId(ArenaSession.StadiumPitchMeshStableId));
            Assert.True(SionStadiumFootball.IsOutOfBounds(new Vector3(float.NaN, 7f, 0f)));
            Assert.True(SionStadiumFootball.IsOutOfBounds(new Vector3(0f, float.PositiveInfinity, 0f)));
        }
    }
}
