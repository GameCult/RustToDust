using System;
using System.Linq;
using System.Numerics;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Core.Navigation;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    [Collection("SionShockSolver")]
    public sealed class Cut33dDroneSightingsTests
    {
        private sealed class IdleBotBrain : IBotBrain
        {
            public string Id => "idle";
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { }
            public BotDecision Decide(in BotObservation obs) =>
                new(0f, 0f, 0f, 0f, Fire: false, InteractPickup: false, Brake: true);
        }

        [Fact]
        public void SpectatorRing_OccludedOutsideContender_NoSighting_NoAssignment()
        {
            var ring = new SpectatorRing(seed: 101);
            float outsideX = ring.SafeCenterX + ring.SafeRadius + 200f;
            float outsideZ = ring.SafeCenterZ;
            var contacts = new[] { new RingContact(0, outsideX, outsideZ, Alive: true, Y: 2f) };

            const float dt = 1f / 60f;
            for (int t = 0; t < 120; t++)
            {
                ring.UpdateClearance(contacts, dt, static (_, _) => false);
            }

            Assert.True(ring.GetContenderClearanceAggro(0) >= SpectatorRing.ClearanceAggroThreshold,
                "Expected outside contender aggro to exceed threshold.");
            Assert.False(ring.TryGetContenderAwareness(0, out _, out _, out _, out _),
                "Without spectator LOS or broadcast sightings, awareness must remain empty.");
            Assert.Equal(0, ring.CountClearedFor(0));
        }

        [Fact]
        public void SpectatorRing_OccludedOutsideContender_BroadcastSighting_AssignsClearedWithSightingPos()
        {
            var ring = new SpectatorRing(seed: 101);
            float outsideX = ring.SafeCenterX + ring.SafeRadius + 200f;
            float outsideZ = ring.SafeCenterZ;
            var contacts = new[] { new RingContact(0, outsideX, outsideZ, Alive: true, Y: 2f) };

            const float dt = 1f / 60f;
            for (int t = 0; t < 120; t++)
            {
                ring.UpdateClearance(contacts, dt, static (_, _) => false);
            }
            Assert.Equal(0, ring.CountClearedFor(0));

            // Use coordinates slightly offset from RingContact so we verify Cleared uses the sighting, not live occluded contact
            float sightingX = outsideX + 3.5f;
            float sightingY = 4.25f;
            float sightingZ = outsideZ - 2.5f;

            // Out-of-range ids are ignored cleanly
            ring.ReportBroadcastSighting(-1, sightingX, sightingY, sightingZ);
            ring.ReportBroadcastSighting(MatchState.ContenderCount, sightingX, sightingY, sightingZ);

            ring.ReportBroadcastSighting(0, sightingX, sightingY, sightingZ);
            ring.UpdateClearance(contacts, dt, static (_, _) => false);

            int cleared = ring.CountClearedFor(0);
            Assert.True(cleared >= 1, "Expected broadcast sighting to assign at least one Cleared spectator.");

            foreach (var spec in ring.Spectators)
            {
                if (spec.Stance == SpectatorStance.Cleared && spec.TargetContenderId == 0)
                {
                    Assert.False(spec.HasTargetLos);
                    Assert.Equal(sightingX, spec.LastKnownTargetX, precision: 3);
                    Assert.Equal(sightingY, spec.LastKnownTargetY, precision: 3);
                    Assert.Equal(sightingZ, spec.LastKnownTargetZ, precision: 3);
                    Assert.True(spec.TimeSinceLastSeen < 0.05f);
                }
            }

            // Inside safe circle with aggro decayed below threshold: awareness reset rules still win
            var insideContacts = new[] { new RingContact(0, ring.SafeCenterX, ring.SafeCenterZ, Alive: true, Y: 2f) };
            for (int t = 0; t < 3600; t++)
            {
                ring.UpdateClearance(insideContacts, dt, static (_, _) => false);
                if (ring.GetContenderClearanceAggro(0) < SpectatorRing.ClearanceAggroThreshold)
                {
                    break;
                }
            }
            Assert.True(ring.GetContenderClearanceAggro(0) < SpectatorRing.ClearanceAggroThreshold);
            ring.ReportBroadcastSighting(0, sightingX, sightingY, sightingZ);
            ring.UpdateClearance(insideContacts, dt, static (_, _) => false);
            Assert.False(ring.TryGetContenderAwareness(0, out _, out _, out _, out _),
                "Unpressured inside-ring contender must reset awareness on UpdateClearance.");
            Assert.Equal(0, ring.CountClearedFor(0));
        }

        [Fact]
        public void SpectatorRing_WatcherWithoutLos_RefreshesFromFresherAwareness()
        {
            var ring = new SpectatorRing(seed: 202);
            float outsideX = ring.SafeCenterX + ring.SafeRadius + 200f;
            float outsideZ = ring.SafeCenterZ;
            var contacts = new[] { new RingContact(0, outsideX, outsideZ, Alive: true, Y: 2f) };

            const float dt = 1f / 60f;
            for (int t = 0; t < 120; t++)
            {
                ring.UpdateClearance(contacts, dt, static (_, _) => false);
            }

            float firstX = outsideX - 5f;
            float firstY = 3.0f;
            float firstZ = outsideZ + 4f;
            ring.ReportBroadcastSighting(0, firstX, firstY, firstZ);
            ring.UpdateClearance(contacts, dt, static (_, _) => false);

            var hunter = ring.Spectators.FirstOrDefault(s => s.Stance == SpectatorStance.Cleared && s.TargetContenderId == 0);
            Assert.NotNull(hunter);
            Assert.Equal(firstX, hunter.LastKnownTargetX, precision: 3);

            // Age watcher without LOS for 1.0s
            for (int t = 0; t < 60; t++)
            {
                ring.UpdateClearance(contacts, dt, static (_, _) => false);
            }
            Assert.True(hunter.TimeSinceLastSeen >= 1.0f);

            // Newer broadcast sighting arrives
            float secondX = outsideX + 42f;
            float secondY = 5.5f;
            float secondZ = outsideZ - 28f;
            ring.ReportBroadcastSighting(0, secondX, secondY, secondZ);
            ring.UpdateClearance(contacts, dt, static (_, _) => false);

            Assert.False(hunter.HasTargetLos);
            Assert.Equal(secondX, hunter.LastKnownTargetX, precision: 3);
            Assert.Equal(secondY, hunter.LastKnownTargetY, precision: 3);
            Assert.Equal(secondZ, hunter.LastKnownTargetZ, precision: 3);
            Assert.True(hunter.TimeSinceLastSeen < 0.05f,
                $"Expected hunter TimeSinceLastSeen to refresh from awareness, got {hunter.TimeSinceLastSeen:F3}s.");

            // Conversely, when a Provoked spectator has fresher memory than awareness, older awareness must NOT overwrite it.
            // Give contender 1 awareness at staleX, age 270 ticks (4.5s >= TargetMemoryDuration), then provoke a spectator
            // via incomingDir (TimeSinceLastSeen = 0.5s < 4.5s, distinct target X) and verify UpdateClearance preserves it.
            float c1X = ring.SafeCenterX + ring.SafeRadius + 220f;
            float c1Z = ring.SafeCenterZ + 50f;
            float staleX = c1X - 90f;
            var c1Contacts = new[]
            {
                new RingContact(0, outsideX, outsideZ, Alive: true, Y: 2f),
                new RingContact(1, c1X, c1Z, Alive: true, Y: 2f)
            };
            ring.ReportBroadcastSighting(1, staleX, 2f, c1Z - 90f);
            for (int t = 0; t < 270; t++)
            {
                ring.UpdateClearance(c1Contacts, dt, static (_, _) => false);
            }
            var provoked1 = ring.Spectators.First(s => s.Stance == SpectatorStance.Neutral);
            Assert.True(ring.OnSpectatorDamaged(provoked1, attackerContenderId: 1, incomingDirX: 1f, incomingDirZ: 0f));
            float expectedProvoked1X = provoked1.LastKnownTargetX;
            Assert.True(MathF.Abs(expectedProvoked1X - staleX) > 10f,
                "Fixture guard: provoked spectator target must differ from stale awareness coordinate.");
            ring.UpdateClearance(c1Contacts, dt, static (_, _) => false);
            Assert.Equal(expectedProvoked1X, provoked1.LastKnownTargetX, precision: 3);
        }

        [Fact]
        public void CameraDroneSwarm_TrackingDrone_LosTrue_EmitsSighting_LosFalse_None()
        {
            var state = new MatchState(seed: 42, mapKind: ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: true);
            var swarm = state.CameraDrones!;
            Assert.True(swarm.Count >= 4);

            var c0 = state.Contenders[0];
            c0.X = 120f;
            c0.Y = state.Terrain.SampleHeight(120f, -80f) + 1.5f;
            c0.Z = -80f;

            // Tick 0: reassign tick
            swarm.Step(1f / 60f, state, state.Terrain.MapHalfExtent);
            Assert.True(swarm.LastStepWasReassignTick);

            // Isolate drones to deterministic test states
            for (int i = 0; i < swarm.Count; i++)
            {
                swarm.Lifecycle[i] = (byte)CameraDroneLifecycle.Patrol;
                swarm.TargetKind[i] = (byte)CameraDroneTargetKind.PatrolRing;
                swarm.TargetIndex[i] = -1;
            }

            Span<BroadcastSighting> buf = stackalloc BroadcastSighting[MatchState.ContenderCount];
            int rays = 0;

            // 1. Patrol (non-tracking) drone right above contender emits nothing and casts no rays
            swarm.SetDronePoseForTest(0, new Vector3(c0.X + 10f, c0.Y + 18f, c0.Z), Vector3.Zero, CameraDroneLifecycle.Patrol);
            swarm.TargetKind[0] = (byte)CameraDroneTargetKind.Contender;
            swarm.TargetIndex[0] = (short)c0.Id;
            int nPatrol = swarm.CollectSightings(state, (_, _, _, _, _, _) => { rays++; return true; }, buf);
            Assert.Equal(0, nPatrol);
            Assert.Equal(0, rays);

            // 2. Tracking drone farther than OrbitRadius + 25 m emits nothing and casts no rays
            float farDist = swarm.OrbitRadius[1] + 28f;
            swarm.SetDronePoseForTest(1, new Vector3(c0.X + farDist, c0.Y + 18f, c0.Z), Vector3.Zero, CameraDroneLifecycle.Tracking);
            swarm.TargetKind[1] = (byte)CameraDroneTargetKind.Contender;
            swarm.TargetIndex[1] = (short)c0.Id;
            int nFar = swarm.CollectSightings(state, (_, _, _, _, _, _) => { rays++; return true; }, buf);
            Assert.Equal(0, nFar);
            Assert.Equal(0, rays);

            // 3. Tracking drone in range with hasLos=false emits nothing (1 ray cast to GetTargetAimY)
            float expectedAimY = MatchRules.GetTargetAimY(c0.Y, c0.Grid.Spec);
            float capturedAimY = float.NaN;
            swarm.SetDronePoseForTest(2, new Vector3(c0.X + swarm.OrbitRadius[2], c0.Y + 18f, c0.Z), Vector3.Zero, CameraDroneLifecycle.Tracking);
            swarm.TargetKind[2] = (byte)CameraDroneTargetKind.Contender;
            swarm.TargetIndex[2] = (short)c0.Id;
            int nOccluded = swarm.CollectSightings(state, (_, _, _, _, by, _) =>
            {
                rays++;
                capturedAimY = by;
                return false;
            }, buf);
            Assert.Equal(0, nOccluded);
            Assert.Equal(1, rays);
            Assert.Equal(expectedAimY, capturedAimY, precision: 3);

            // 4. Add second tracking drone in range for same contender; first LOS=true stops early (1 ray, 1 sighting)
            rays = 0;
            swarm.SetDronePoseForTest(3, new Vector3(c0.X, c0.Y + 18f, c0.Z + swarm.OrbitRadius[3]), Vector3.Zero, CameraDroneLifecycle.Tracking);
            swarm.TargetKind[3] = (byte)CameraDroneTargetKind.Contender;
            swarm.TargetIndex[3] = (short)c0.Id;
            int nSeen = swarm.CollectSightings(state, (_, _, _, _, _, _) => { rays++; return true; }, buf);
            Assert.Equal(1, nSeen);
            Assert.Equal(1, rays);
            Assert.Equal(c0.Id, buf[0].ContenderId);
            Assert.Equal(c0.X, buf[0].X, precision: 3);
            Assert.Equal(c0.Y, buf[0].Y, precision: 3);
            Assert.Equal(c0.Z, buf[0].Z, precision: 3);

            // 5. Non-reassign tick (tick 1..11) emits nothing and casts zero rays
            rays = 0;
            swarm.Step(1f / 60f, state, state.Terrain.MapHalfExtent);
            Assert.False(swarm.LastStepWasReassignTick);
            int nOffCadence = swarm.CollectSightings(state, (_, _, _, _, _, _) => { rays++; return true; }, buf);
            Assert.Equal(0, nOffCadence);
            Assert.Equal(0, rays);

            // 6. Advance to tick 12 (next reassign tick): cadence fires again
            for (int t = 2; t <= 12; t++)
            {
                swarm.Step(1f / 60f, state, state.Terrain.MapHalfExtent);
                if (t < 12)
                {
                    Assert.False(swarm.LastStepWasReassignTick);
                }
            }
            Assert.True(swarm.LastStepWasReassignTick);
        }

        [Fact]
        public void ArenaSession_SionOutsideContender_FoundByDrones()
        {
            static (float X, float Z) PickOutsidePassablePoint(MatchState state, SpectatorRing ring, float outsideOffset)
            {
                float targetR = ring.SafeRadius + outsideOffset;
                float limit = state.Terrain.MapHalfExtent - 60f;
                float toOriginAngle = MathF.Atan2(-ring.SafeCenterZ, -ring.SafeCenterX);

                for (int k = 0; k < 24; k++)
                {
                    float ang = toOriginAngle + (k % 2 == 0 ? 1f : -1f) * (k / 2) * (MathF.Tau / 24f);
                    float x = ring.SafeCenterX + MathF.Cos(ang) * targetR;
                    float z = ring.SafeCenterZ + MathF.Sin(ang) * targetR;
                    if (MathF.Abs(x) <= limit && MathF.Abs(z) <= limit &&
                        GroundTraversal.IsOpen(state, x, z) &&
                        state.Nav.IsInGiantComponent(state.Nav.WorldToCellIndex(x, z), MobilityKind.Wheeled))
                    {
                        return (x, z);
                    }
                }

                return (
                    Math.Clamp(ring.SafeCenterX + MathF.Cos(toOriginAngle) * targetR, -limit, limit),
                    Math.Clamp(ring.SafeCenterZ + MathF.Sin(toOriginAngle) * targetR, -limit, limit));
            }

            static void DrainScheduledDrops(ArenaSession sess)
            {
                sess.State.Time = SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration;
                sess.State.Spectators.UpdateSafeRadius(sess.State.Time);
                for (int t = 0; t < 1200; t++)
                {
                    sess.Step();
                    if (t > 2 && sess.State.OrbitalDrop.ActivePods.Count == 0)
                    {
                        break;
                    }
                }
            }

            // Control: drones off, spectator LOS forced false -> awareness stays false
            using (var noDronesSession = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: false,
                enableCameraDrones: false))
            {
                noDronesSession.ForceNoSpectatorLosForTest = true;
                for (int i = 1; i < noDronesSession.State.Contenders.Count; i++)
                {
                    noDronesSession.SetBotBrain(i, new IdleBotBrain());
                    if (i > 1)
                    {
                        var other = noDronesSession.State.Contenders[i];
                        other.Grid.ApplyReplicatedDamage(0, 0, 0f, 20f, 0f, other.Grid.HitSequence + 1);
                        other.RespawnsRemaining = 0;
                        other.Lifecycle = ContenderLifecycle.Eliminated;
                    }
                }
                DrainScheduledDrops(noDronesSession);
                noDronesSession.SetContenderPose(
                    1,
                    noDronesSession.State.Spectators.SafeCenterX,
                    noDronesSession.State.Spectators.SafeCenterZ,
                    0f);
                var (tx, tz) = PickOutsidePassablePoint(noDronesSession.State, noDronesSession.State.Spectators, 300f);
                noDronesSession.SetContenderPose(0, tx, tz, 0f);
                noDronesSession.SetHumanInput(0, new PlayerInput(0f, 0f, tx + 20f, tz, Fire: false, InteractPickup: false, Brake: true));

                for (int t = 0; t < 120; t++)
                {
                    noDronesSession.Step();
                }

                Assert.False(noDronesSession.State.Spectators.TryGetContenderAwareness(0, out _, out _, out _, out _));
                Assert.Equal(0, noDronesSession.State.Spectators.CountClearedFor(0));
            }

            // With drones on and spectator LOS forced false -> awareness HasKnownPos becomes true within 2 s (120 ticks)
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: false,
                enableCameraDrones: true);

            session.ForceNoSpectatorLosForTest = true;
            for (int i = 1; i < session.State.Contenders.Count; i++)
            {
                session.SetBotBrain(i, new IdleBotBrain());
                if (i > 1)
                {
                    var other = session.State.Contenders[i];
                    other.Grid.ApplyReplicatedDamage(0, 0, 0f, 20f, 0f, other.Grid.HitSequence + 1);
                    other.RespawnsRemaining = 0;
                    other.Lifecycle = ContenderLifecycle.Eliminated;
                }
            }
            DrainScheduledDrops(session);
            session.SetContenderPose(
                1,
                session.State.Spectators.SafeCenterX,
                session.State.Spectators.SafeCenterZ,
                0f);
            var (outX, outZ) = PickOutsidePassablePoint(session.State, session.State.Spectators, 300f);
            session.SetContenderPose(0, outX, outZ, 0f);
            session.SetHumanInput(0, new PlayerInput(0f, 0f, outX + 20f, outZ, Fire: false, InteractPickup: false, Brake: true));

            bool foundWithin2Sec = false;
            for (int t = 0; t < 120; t++)
            {
                session.Step();
                if (session.State.Spectators.TryGetContenderAwareness(0, out float kx, out _, out float kz, out _))
                {
                    float dx = kx - session.State.Contenders[0].X;
                    float dz = kz - session.State.Contenders[0].Z;
                    Assert.True(dx * dx + dz * dz < 40f * 40f,
                        $"Expected awareness pos ({kx:F1},{kz:F1}) near contender ({session.State.Contenders[0].X:F1},{session.State.Contenders[0].Z:F1}).");
                    foundWithin2Sec = true;
                    break;
                }
            }

            Assert.True(foundWithin2Sec, "Expected Sion camera drones to report sighting of 300m outside contender within 2s of sim.");
            // Step one more tick so UpdateRingClearance processes the sighting and assigns Cleared spectators
            session.Step();
            Assert.True(session.State.Spectators.CountClearedFor(0) >= 1,
                "Expected at least one Cleared spectator assigned once drone sighting establishes awareness.");
        }

        [Fact]
        public void CameraDroneSwarm_CollectSightings_SkipsNotGroundedActive_AndTracksAssignedContenderOnly()
        {
            var state = new MatchState(seed: 42, mapKind: ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: true);
            var swarm = state.CameraDrones!;
            Assert.True(swarm.Count >= 4);

            var c0 = state.Contenders[0];
            var c1 = state.Contenders[1];
            c0.X = 100f;
            c0.Y = state.Terrain.SampleHeight(100f, -60f) + 1.5f;
            c0.Z = -60f;
            // Park c1 right next to c0, initially grounded active
            c1.X = 102f;
            c1.Y = state.Terrain.SampleHeight(102f, -60f) + 1.5f;
            c1.Z = -60f;

            swarm.Step(1f / 60f, state, state.Terrain.MapHalfExtent);
            Assert.True(swarm.LastStepWasReassignTick);

            for (int i = 0; i < swarm.Count; i++)
            {
                swarm.Lifecycle[i] = (byte)CameraDroneLifecycle.Patrol;
                swarm.TargetKind[i] = (byte)CameraDroneTargetKind.PatrolRing;
                swarm.TargetIndex[i] = -1;
            }

            Span<BroadcastSighting> buf = stackalloc BroadcastSighting[MatchState.ContenderCount];

            // 1. Drone tracking c0 while sitting right over c1 emits ONLY c0 (never c1)
            swarm.SetDronePoseForTest(0, new Vector3(c1.X, c1.Y + 16f, c1.Z), Vector3.Zero, CameraDroneLifecycle.Tracking);
            swarm.TargetKind[0] = (byte)CameraDroneTargetKind.Contender;
            swarm.TargetIndex[0] = (short)c0.Id;
            int countOnlyA = swarm.CollectSightings(state, static (_, _, _, _, _, _) => true, buf);
            Assert.Equal(1, countOnlyA);
            Assert.Equal(c0.Id, buf[0].ContenderId);

            // 2. Add a second drone tracking c0 and a third tracking c1: stops early on c0 after 1st ray, still reports c1
            int rays = 0;
            swarm.SetDronePoseForTest(1, new Vector3(c0.X + 10f, c0.Y + 18f, c0.Z), Vector3.Zero, CameraDroneLifecycle.Tracking);
            swarm.TargetKind[1] = (byte)CameraDroneTargetKind.Contender;
            swarm.TargetIndex[1] = (short)c0.Id;
            swarm.SetDronePoseForTest(2, new Vector3(c1.X + 8f, c1.Y + 18f, c1.Z), Vector3.Zero, CameraDroneLifecycle.Tracking);
            swarm.TargetKind[2] = (byte)CameraDroneTargetKind.Contender;
            swarm.TargetIndex[2] = (short)c1.Id;

            int countBoth = swarm.CollectSightings(state, (_, _, _, _, _, _) => { rays++; return true; }, buf);
            Assert.Equal(2, countBoth);
            Assert.Equal(2, rays);
            Assert.Equal(c0.Id, buf[0].ContenderId);
            Assert.Equal(c1.Id, buf[1].ContenderId);

            // 3. When c1 becomes !IsGroundedActive (Eliminated or Deploying), CollectSightings casts 0 rays and emits 0 sightings for c1
            c1.Lifecycle = ContenderLifecycle.Eliminated;
            swarm.Lifecycle[0] = (byte)CameraDroneLifecycle.Patrol;
            swarm.Lifecycle[1] = (byte)CameraDroneLifecycle.Patrol;
            rays = 0;
            int countDead = swarm.CollectSightings(state, (_, _, _, _, _, _) => { rays++; return true; }, buf);
            Assert.Equal(0, countDead);
            Assert.Equal(0, rays);

            c1.Lifecycle = ContenderLifecycle.Deploying;
            int countDeploying = swarm.CollectSightings(state, (_, _, _, _, _, _) => { rays++; return true; }, buf);
            Assert.Equal(0, countDeploying);
            Assert.Equal(0, rays);
        }

        [Fact]
        public void ArenaSession_PerfEnabledBranch_EmitsSightings_AndMatchesSerialAndNonPerfDeterminism()
        {
            static void PrepareDesertScenario(ArenaSession s, out float outX, out float outZ)
            {
                s.ForceNoSpectatorLosForTest = true;
                for (int i = 1; i < s.State.Contenders.Count; i++)
                {
                    s.SetBotBrain(i, new IdleBotBrain());
                    if (i > 1)
                    {
                        var other = s.State.Contenders[i];
                        other.Grid.ApplyReplicatedDamage(0, 0, 0f, 20f, 0f, other.Grid.HitSequence + 1);
                        other.RespawnsRemaining = 0;
                        other.Lifecycle = ContenderLifecycle.Eliminated;
                    }
                }
                s.State.Time = SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration;
                s.State.Spectators.UpdateSafeRadius(s.State.Time);
                for (int t = 0; t < 900; t++)
                {
                    s.Step();
                    if (t > 2 && s.State.OrbitalDrop.ActivePods.Count == 0)
                    {
                        break;
                    }
                }
                s.SetContenderPose(1, s.State.Spectators.SafeCenterX, s.State.Spectators.SafeCenterZ, 0f);
                float r = s.State.Spectators.SafeRadius + 220f;
                float ang = MathF.Atan2(-s.State.Spectators.SafeCenterZ, -s.State.Spectators.SafeCenterX);
                outX = Math.Clamp(s.State.Spectators.SafeCenterX + MathF.Cos(ang) * r, -s.State.Terrain.MapHalfExtent + 60f, s.State.Terrain.MapHalfExtent - 60f);
                outZ = Math.Clamp(s.State.Spectators.SafeCenterZ + MathF.Sin(ang) * r, -s.State.Terrain.MapHalfExtent + 60f, s.State.Terrain.MapHalfExtent - 60f);
                s.SetContenderPose(0, outX, outZ, 0f);
                s.SetHumanInput(0, new PlayerInput(0f, 0f, outX + 20f, outZ, Fire: false, InteractPickup: false, Brake: true));
            }

            static (int[] dronePosXBits, int[] specCleared, float ax, float az) CaptureState(ArenaSession s)
            {
                var d = s.State.CameraDrones!;
                var px = new int[d.Count];
                for (int i = 0; i < d.Count; i++) px[i] = BitConverter.SingleToInt32Bits(d.PosX[i]);
                var specs = s.State.Spectators.Spectators;
                var st = new int[specs.Count];
                for (int i = 0; i < specs.Count; i++) st[i] = ((int)specs[i].Stance << 8) | (specs[i].TargetContenderId ?? -1);
                s.State.Spectators.TryGetContenderAwareness(0, out float ax, out _, out float az, out _);
                return (px, st, ax, az);
            }

            (int[] dronePosXBits, int[] specCleared, float ax, float az) nonPerfResult;
            (int[] dronePosXBits, int[] specCleared, float ax, float az) serialResult;
            (int[] dronePosXBits, int[] specCleared, float ax, float az) perfResult;

            ArenaSession.PerfEnabled = false;
            using (var sNonPerf = new ArenaSession(seed: 1103, mapKind: ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true, enableParallelAi: true, enableCameraDrones: true))
            {
                PrepareDesertScenario(sNonPerf, out _, out _);
                for (int t = 0; t < 360; t++) sNonPerf.Step();
                Assert.True(sNonPerf.State.Spectators.TryGetContenderAwareness(0, out _, out _, out _, out _));
                nonPerfResult = CaptureState(sNonPerf);
            }

            using (var sSerial = new ArenaSession(seed: 1103, mapKind: ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true, enableParallelAi: false, enableCameraDrones: true))
            {
                PrepareDesertScenario(sSerial, out _, out _);
                for (int t = 0; t < 360; t++) sSerial.Step();
                serialResult = CaptureState(sSerial);
            }

            bool prevPerf = ArenaSession.PerfEnabled;
            try
            {
                ArenaSession.PerfEnabled = true;
                ArenaSession.PerfDronesMs = 0.0;
                using var sPerf = new ArenaSession(seed: 1103, mapKind: ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true, enableParallelAi: true, enableCameraDrones: true);
                PrepareDesertScenario(sPerf, out _, out _);
                ArenaSession.PerfDronesMs = 0.0;
                for (int t = 0; t < 360; t++) sPerf.Step();
                Assert.True(ArenaSession.PerfDronesMs > 0.0, "Expected PerfEnabled=true to accumulate PerfDronesMs.");
                Assert.True(sPerf.State.Spectators.TryGetContenderAwareness(0, out _, out _, out _, out _),
                    "Expected PerfEnabled=true branch to report drone sightings and establish awareness.");
                Assert.True(sPerf.State.Spectators.CountClearedFor(0) >= 1,
                    "Expected PerfEnabled=true branch to clear spectators from drone sightings.");
                perfResult = CaptureState(sPerf);
            }
            finally
            {
                ArenaSession.PerfEnabled = prevPerf;
            }

            Assert.Equal(nonPerfResult.ax, perfResult.ax);
            Assert.Equal(nonPerfResult.az, perfResult.az);
            Assert.Equal(nonPerfResult.specCleared, perfResult.specCleared);
            Assert.Equal(nonPerfResult.dronePosXBits, perfResult.dronePosXBits);
            Assert.Equal(nonPerfResult.ax, serialResult.ax);
            Assert.Equal(nonPerfResult.az, serialResult.az);
            Assert.Equal(nonPerfResult.specCleared, serialResult.specCleared);
            Assert.Equal(nonPerfResult.dronePosXBits, serialResult.dronePosXBits);
        }

        [Fact]
        public void ArenaSession_SionRoofOccludedContender_NoAwareness_AndLateralMoveFreezesAfterSighting()
        {
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Sion,
                slot0Human: true,
                skipInitialDrop: true,
                enableBackgroundCollisionWarm: false,
                enableCameraDrones: true);

            session.ForceNoSpectatorLosForTest = true;
            for (int i = 1; i < session.State.Contenders.Count; i++)
            {
                session.SetBotBrain(i, new IdleBotBrain());
                if (i > 1)
                {
                    var other = session.State.Contenders[i];
                    other.Grid.ApplyReplicatedDamage(0, 0, 0f, 20f, 0f, other.Grid.HitSequence + 1);
                    other.RespawnsRemaining = 0;
                    other.Lifecycle = ContenderLifecycle.Eliminated;
                }
            }

            session.State.Time = SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration;
            session.State.Spectators.UpdateSafeRadius(session.State.Time);

            // Locate an outside-ring intact Sion building whose roof + walls block all overhead drone orbit rays
            var buildings = session.State.SionCity!.Catalog.Buildings;
            CgaBuildingMeta shelter = default;
            bool foundShelter = false;
            for (int i = 0; i < buildings.Count; i++)
            {
                var b = buildings[i];
                float bw = b.BoundsMax.X - b.BoundsMin.X;
                float bd = b.BoundsMax.Z - b.BoundsMin.Z;
                float bh = b.RoofY - b.GroundY;
                if (bw < 18f || bd < 18f || bh < 10f) continue;
                float cx = 0.5f * (b.BoundsMin.X + b.BoundsMax.X);
                float cz = 0.5f * (b.BoundsMin.Z + b.BoundsMax.Z);
                if (session.State.Spectators.OutsideDistance(cx, cz) < 80f) continue;

                float aimY = b.GroundY + 1.5f;
                bool anyDroneLos = false;
                for (int a = 0; a < 8 && !anyDroneLos; a++)
                {
                    float ang = a * (MathF.Tau / 8f);
                    if (session.HasLineOfSight(cx + MathF.Cos(ang) * 35f, b.RoofY + 16f, cz + MathF.Sin(ang) * 35f, cx, aimY, cz))
                    {
                        anyDroneLos = true;
                    }
                }
                if (!anyDroneLos)
                {
                    shelter = b;
                    foundShelter = true;
                    break;
                }
            }
            Assert.True(foundShelter, "Expected an outside-ring roofed Sion building blocking overhead drone LOS.");

            float sx = 0.5f * (shelter.BoundsMin.X + shelter.BoundsMax.X);
            float sz = 0.5f * (shelter.BoundsMin.Z + shelter.BoundsMax.Z);
            session.SetContenderPose(0, sx, sz, 0f);
            session.SetContenderPose(1, session.State.Spectators.SafeCenterX, session.State.Spectators.SafeCenterZ, 0f);
            session.SetHumanInput(0, new PlayerInput(0f, 0f, sx + 10f, sz, Fire: false, InteractPickup: false, Brake: true));

            for (int t = 0; t < 1200; t++)
            {
                session.Step();
                if (t > 2 && session.State.OrbitalDrop.ActivePods.Count == 0) break;
            }
            session.SetContenderPose(0, sx, sz, 0f);
            session.SetContenderPose(1, session.State.Spectators.SafeCenterX, session.State.Spectators.SafeCenterZ, 0f);
            session.SetHumanInput(0, new PlayerInput(0f, 0f, sx + 10f, sz, Fire: false, InteractPickup: false, Brake: true));
            Assert.True(session.State.Contenders[0].Y < shelter.RoofY - 5f,
                "Expected contender spawned on ground inside building shelter below roof.");

            // Step 2s with drones orbiting overhead: zero awareness and zero Cleared spectators
            for (int t = 0; t < 120; t++)
            {
                session.Step();
            }
            Assert.True(session.State.Spectators.GetContenderClearanceAggro(0) >= SpectatorRing.ClearanceAggroThreshold);
            Assert.False(session.State.Spectators.TryGetContenderAwareness(0, out _, out _, out _, out _),
                "Roof-occluded Sion contender must produce zero drone awareness.");
            Assert.Equal(0, session.State.Spectators.CountClearedFor(0));

            // Now seed an initial open sighting and step 1 tick to clear a hunter, then move contender laterally under roofed shelter for > 4.0s
            float initialSightX = sx + 40f;
            float initialSightZ = sz - 40f;
            session.State.Spectators.ReportBroadcastSighting(0, initialSightX, session.State.Contenders[0].Y, initialSightZ);
            session.Step();
            var hunter = session.State.Spectators.Spectators.FirstOrDefault(s => s.Stance == SpectatorStance.Cleared && s.TargetContenderId == 0);
            Assert.NotNull(hunter);

            for (int t = 0; t < 270; t++) // 4.5s > TargetMemoryDuration
            {
                float latX = shelter.BoundsMin.X + 4f + ((t % 60) / 60f) * MathF.Min(8f, (shelter.BoundsMax.X - shelter.BoundsMin.X) - 8f);
                if (t % 30 == 0)
                {
                    session.SetContenderPose(0, latX, sz, 0f);
                }
                session.SetHumanInput(0, new PlayerInput(0f, 0f, latX + 10f, sz, Fire: false, InteractPickup: false, Brake: true));
                session.Step();
            }

            Assert.False(hunter.HasTargetLos);
            Assert.True(hunter.TimeSinceLastSeen >= SpectatorRing.TargetMemoryDuration,
                $"Expected occluded hunter memory to expire (>= 4.0s), got {hunter.TimeSinceLastSeen:F2}s.");
            Assert.Equal(initialSightX, hunter.LastKnownTargetX, precision: 3);
            Assert.Equal(initialSightZ, hunter.LastKnownTargetZ, precision: 3);
        }

        [Fact]
        public void SpectatorRing_DeathClearsAwareness_RespawnCarriesNone_ChassisSwapPreservesSighting()
        {
            var ring = new SpectatorRing(seed: 303);
            float outX = ring.SafeCenterX + ring.SafeRadius + 180f;
            float outZ = ring.SafeCenterZ;
            const float dt = 1f / 60f;
            var outContacts = new[] { new RingContact(0, outX, outZ, Alive: true, Y: 2f) };

            for (int t = 0; t < 120; t++)
            {
                ring.UpdateClearance(outContacts, dt, static (_, _) => false);
            }
            ring.ReportBroadcastSighting(0, outX, 2f, outZ);
            ring.UpdateClearance(outContacts, dt, static (_, _) => false);
            Assert.True(ring.TryGetContenderAwareness(0, out _, out _, out _, out _));
            Assert.True(ring.CountClearedFor(0) >= 1);

            // Death clears awareness, aggro, and Cleared spectators
            var deadContacts = new[] { new RingContact(0, outX, outZ, Alive: false, Y: 2f) };
            ring.UpdateClearance(deadContacts, dt, static (_, _) => false);
            Assert.False(ring.TryGetContenderAwareness(0, out _, out _, out _, out _));
            Assert.Equal(0f, ring.GetContenderClearanceAggro(0));
            Assert.Equal(0, ring.CountClearedFor(0));

            // Respawn inside safe ring carries no old sighting
            var respawnInside = new[] { new RingContact(0, ring.SafeCenterX, ring.SafeCenterZ, Alive: true, Y: 2f) };
            ring.UpdateClearance(respawnInside, dt, static (_, _) => false);
            Assert.False(ring.TryGetContenderAwareness(0, out _, out _, out _, out _));
            Assert.Equal(0, ring.CountClearedFor(0));

            // Chassis swap outside ring in a live ArenaSession preserves awareness/sighting
            using var session = new ArenaSession(seed: 42, mapKind: ArenaMapKind.Desert, slot0Human: true, skipInitialDrop: true, enableCameraDrones: false);
            session.ForceNoSpectatorLosForTest = true;
            var c0 = session.State.Contenders[0];
            float sx = session.State.Spectators.SafeCenterX + session.State.Spectators.SafeRadius + 180f;
            float sz = session.State.Spectators.SafeCenterZ;
            session.SetContenderPose(0, sx, sz, 0f);
            session.SetHumanInput(0, new PlayerInput(0f, 0f, sx + 10f, sz, Fire: false, InteractPickup: false, Brake: true));
            for (int t = 0; t < 120; t++) session.Step();
            session.State.Spectators.ReportBroadcastSighting(0, sx, c0.Y, sz);
            session.Step();
            Assert.True(session.State.Spectators.TryGetContenderAwareness(0, out _, out _, out _, out _));

            c0.Grid.SwapChassis(Catalog.Anvil);
            session.Step();
            Assert.True(session.State.Spectators.TryGetContenderAwareness(0, out float kx, out _, out float kz, out _),
                "Expected chassis swap while outside ring to preserve drone awareness.");
            Assert.Equal(sx, kx, precision: 1);
            Assert.Equal(sz, kz, precision: 1);
        }

        [Fact]
        public void ArenaSession_DroneSwatBuildsClearanceAggro_AndKilledDronesStopReporting()
        {
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                slot0Human: true,
                skipInitialDrop: true,
                enableCameraDrones: true);

            session.ForceNoSpectatorLosForTest = true;
            var c0 = session.State.Contenders[0];
            session.SetContenderPose(0, session.State.Spectators.SafeCenterX, session.State.Spectators.SafeCenterZ, 0f);
            session.SetHumanInput(0, new PlayerInput(0f, 0f, c0.X + 20f, c0.Z, Fire: false, InteractPickup: false, Brake: true));
            session.Step();

            var swarm = session.State.CameraDrones!;
            var sink = (IOrdnanceTargetSink)session;
            Span<BroadcastSighting> buf = stackalloc BroadcastSighting[MatchState.ContenderCount];

            // Shoot down 3 tracking drones: each moves immediately to DestroyedPause/SwatSector, aggro reaches 24 >= 20 -> 1 Cleared hunter
            int killed = 0;
            for (int i = 0; i < swarm.Count && killed < 3; i++)
            {
                if ((CameraDroneLifecycle)swarm.Lifecycle[i] == CameraDroneLifecycle.Tracking)
                {
                    Vector3 pos = new(swarm.PosX[i], swarm.PosY[i], swarm.PosZ[i]);
                    sink.ApplyAirborneTargetImpact(TargetStableIds.ForCameraDrone((ushort)i), pos, Vector3.UnitY, 50f, c0, isSpectatorShooter: false, shooterEntityId: 0);
                    Assert.Equal((byte)CameraDroneLifecycle.DestroyedPause, swarm.Lifecycle[i]);
                    Assert.Equal((byte)CameraDroneTargetKind.SwatSector, swarm.TargetKind[i]);
                    Assert.Equal(-1, swarm.TargetIndex[i]);
                    killed++;
                }
            }
            Assert.Equal(3, killed);
            Assert.True(session.State.Spectators.GetContenderClearanceAggro(0) >= SpectatorRing.ClearanceAggroThreshold);
            session.Step();
            Assert.True(session.State.Spectators.CountClearedFor(0) >= 1,
                "Expected drone swatting inside ring to assign Cleared hunter via sky-incident awareness.");

            // Isolate swarm to check killed drones and their Reentry SwatSector replacements do not emit contender sightings
            for (int i = 0; i < swarm.Count; i++)
            {
                if ((CameraDroneLifecycle)swarm.Lifecycle[i] != CameraDroneLifecycle.DestroyedPause)
                {
                    swarm.Lifecycle[i] = (byte)CameraDroneLifecycle.Patrol;
                    swarm.TargetKind[i] = (byte)CameraDroneTargetKind.PatrolRing;
                    swarm.TargetIndex[i] = -1;
                }
            }
            for (int t = 0; t < 60; t++)
            {
                swarm.Step(1f / 60f, session.State, session.State.Terrain.MapHalfExtent);
                // Keep non-swat drones in Patrol so only the 3 killed->Reentry SwatSector drones are non-Patrol
                for (int i = 0; i < swarm.Count; i++)
                {
                    if ((CameraDroneTargetKind)swarm.TargetKind[i] != CameraDroneTargetKind.SwatSector)
                    {
                        swarm.Lifecycle[i] = (byte)CameraDroneLifecycle.Patrol;
                        swarm.TargetKind[i] = (byte)CameraDroneTargetKind.PatrolRing;
                        swarm.TargetIndex[i] = -1;
                    }
                }
                if (swarm.LastStepWasReassignTick)
                {
                    Assert.Equal(0, swarm.CollectSightings(session.State, static (_, _, _, _, _, _) => true, buf));
                }
            }
        }
    }
}
