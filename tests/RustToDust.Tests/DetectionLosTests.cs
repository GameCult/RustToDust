using System;
using System.Collections.Generic;
using System.Linq;
using RustToDust.ArenaBots.Brains;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    [Collection("SionShockSolver")]
    public sealed class DetectionLosTests
    {
        private static TerrainBrush FindTallMesa(TerrainField terrain)
        {
            for (int i = 0; i < terrain.Brushes.Count; i++)
            {
                var b = terrain.Brushes[i];
                if (b.Kind == TerrainBrushKind.Mesa && b.HeightDelta >= 22f)
                {
                    return b;
                }
            }
            throw new InvalidOperationException("Expected at least one tall Mesa in generated terrain.");
        }

        [Fact]
        public void MesaBetweenSpectatorAndContender_BlocksLosAndPreventsFiringThroughTerrain()
        {
            using var session = new ArenaSession(seed: 42, slot0Human: true);
            var mesa = FindTallMesa(session.State.Terrain);
            var player = session.State.Contenders[0];
            var spec = session.State.Spectators.Spectators.First(s => s.Tier == SpectatorTier.Patron);

            // Place player and spectator on opposite sides of the tall mesa
            float playerX = mesa.X - mesa.RadiusX - 18f;
            float specX = mesa.X + mesa.RadiusX + 18f;
            session.SetContenderPose(player.Id, playerX, mesa.Z);
            session.SetSpectatorPose(spec.Id, specX, mesa.Z);

            // Provoke this spectator onto the player so it actively hunts, while terrain blocks sightline
            session.State.Spectators.OnSpectatorDamaged(spec, player.Id);
            float initialCoreHp = player.Grid.CoreHp;

            for (int tick = 0; tick < 10; tick++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                session.Step();

                Assert.False(session.HasLineOfSight(
                    spec.X, MatchRules.GetObserverEyeY(spec.Y, spec.Grid.Spec.HalfHeight), spec.Z,
                    player.X, MatchRules.GetTargetAimY(player.Y, player.Grid.Spec), player.Z));
                Assert.False(spec.HasTargetLos);
                Assert.False(spec.FireCmd, "Occluded spectator must NOT fire through a mesa");
            }

            Assert.Equal(initialCoreHp, player.Grid.CoreHp);
        }

        [Fact]
        public void CrestingRidge_RestoresLosAndAllowsSpectatorEngagement()
        {
            using var session = new ArenaSession(seed: 42, slot0Human: true);
            var mesa = FindTallMesa(session.State.Terrain);
            var player = session.State.Contenders[0];
            var spec = session.State.Spectators.Spectators.First(s => s.Tier == SpectatorTier.Patron);

            // Align test along the mesa's local X axis, placing the spectator on the lobe-free -localX side
            float cosR = MathF.Cos(mesa.RotationRad);
            float sinR = MathF.Sin(mesa.RotationRad);
            float specX = mesa.X - cosR * (mesa.RadiusX + 28f);
            float specZ = mesa.Z - sinR * (mesa.RadiusX + 28f);

            // Start occluded across the mesa
            session.SetContenderPose(player.Id, mesa.X + cosR * (mesa.RadiusX + 18f), mesa.Z + sinR * (mesa.RadiusX + 18f));
            session.SetSpectatorPose(spec.Id, specX, specZ);
            session.State.Spectators.OnSpectatorDamaged(spec, player.Id);

            session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
            session.Step();
            Assert.False(spec.HasTargetLos);

            // Now player crests onto the high mesa rim overlooking the spectator
            session.SetContenderPose(player.Id, mesa.X - cosR * (mesa.RadiusX * 0.50f), mesa.Z - sinR * (mesa.RadiusX * 0.50f));
            session.SetSpectatorPose(spec.Id, specX, specZ);

            bool sawTracer = false;
            bool sawFireCmd = false;
            for (int tick = 0; tick < 30; tick++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                session.Step();
                if (spec.FireCmd)
                {
                    sawFireCmd = true;
                }
                if (session.State.Tracers.Count > 0)
                {
                    sawTracer = true;
                }
            }

            Assert.True(spec.HasTargetLos, "Cresting the mesa must restore spectator LOS");
            Assert.True(sawFireCmd, "Spectator with restored LOS within range should be cleared to fire");
            Assert.True(sawTracer, "Expected spectator to fire weapons once LOS was restored");
        }

        [Fact]
        public void LowSignatureExemplar_HiddenBehindRidge_IsInvisibleOnRadar_WhileInLosContactIsVisible()
        {
            using var session = new ArenaSession(seed: 42, slot0Human: true);
            var mesa = FindTallMesa(session.State.Terrain);
            var player = session.State.Contenders[0];
            var exemplar = session.State.Spectators.Spectators.First(s => s.Tier == SpectatorTier.Exemplar);
            var visibleRival = session.State.Contenders[1];

            Assert.True(exemplar.RadarSignature <= 0.25f);

            // Reset memory so exemplar has never been seen yet, then hide it on the far side of the mesa
            var obs0 = session.State.GetOrCreateObserverState(0);
            obs0.SetSpectatorContact(exemplar.Id, PlayerContactMemory.Empty);
            session.SetContenderPose(player.Id, mesa.X - mesa.RadiusX - 18f, mesa.Z);
            session.SetSpectatorPose(exemplar.Id, mesa.X + mesa.RadiusX + 18f, mesa.Z);

            // Place rival contender nearby in clear open LOS on the player's side of the mesa
            session.SetContenderPose(visibleRival.Id, mesa.X - mesa.RadiusX - 50f, mesa.Z + 12f);

            session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
            session.Step();

            Assert.True(obs0.TryGetSpectatorContact(exemplar.Id, out var exMem));
            Assert.False(exMem.VisibleToPlayer);
            Assert.False(exMem.FaintHorizonPing);
            Assert.False(MatchState.IsContactOnRadar(in exMem), "Hidden low-signature Exemplar must vanish off player radar");

            Assert.True(obs0.TryGetContenderContact(visibleRival.Id, out var rivalMem));
            Assert.True(rivalMem.VisibleToPlayer, "In-LOS contact must be live-visible to player");
            Assert.True(MatchState.IsContactOnRadar(in rivalMem));
        }

        [Fact]
        public void StaticCoverWall_BlocksLineOfSight()
        {
            using var session = new ArenaSession(seed: 12, slot0Human: true);
            var box = session.State.ArenaCoverBoxes[0];
            var player = session.State.Contenders[0];
            var rival = session.State.Contenders[1];

            // Ensure rival is a low-profile ground vehicle shorter than the 4m ruin cover wall
            if (rival.Grid.Spec.IsVtol || rival.Grid.Spec.HalfHeight * 2f >= box.HalfY * 2f)
            {
                session.SetContenderPose(rival.Id, box.X, box.Z + box.HalfZ + 4f);
                session.State.SpawnChassisDrop(box.X, box.Z + box.HalfZ + 4f, Catalog.Jackal);
                Assert.True(session.State.TrySwapNearbyChassis(rival.Id));
            }

            session.SetContenderPose(player.Id, box.X, box.Z - box.HalfZ - 4f);
            session.SetContenderPose(rival.Id, box.X, box.Z + box.HalfZ + 4f);

            bool los = session.HasLineOfSight(
                player.X, MatchRules.GetObserverEyeY(player.Y, player.Grid.Spec), player.Z,
                rival.X, MatchRules.GetTargetAimY(rival.Y, rival.Grid.Spec), rival.Z);

            Assert.False(los, "Static cover ruin wall between two vehicles must block HasLineOfSight");
        }

        [Fact]
        public void NeutralTierPositioning_PatronsClaimHigherGroundThanTouristsAndExemplars_AndHoldSpots()
        {
            using var session = new ArenaSession(
                seed: 42,
                mapKind: ArenaMapKind.Desert,
                slot0Human: false,
                skipInitialDrop: true,
                botBrainFactory: _ => new PassiveBotBrain(),
                recordStepEvents: false,
                enableBackgroundCollisionWarm: false);

            var state = session.State;
            var ring = state.Spectators;

            // Step 30s (1800 ticks) so Neutral Patrons & Exemplars reach and settle on their chosen vantage / ambush perches
            // while still inside the 45s safe-ring grace period.
            for (int tick = 0; tick < 1800; tick++)
            {
                session.Step();
            }

            var touristHeights = new List<float>();
            var patronHeights = new List<float>();
            var exemplarHeights = new List<float>();
            var settledPositions = new Dictionary<int, (float X, float Z)>();

            for (int i = 0; i < ring.Spectators.Count; i++)
            {
                var s = ring.Spectators[i];
                settledPositions[s.Id] = (s.X, s.Z);
                float h = state.Terrain.SampleHeight(s.X, s.Z);

                switch (s.Tier)
                {
                    case SpectatorTier.Tourist: touristHeights.Add(h); break;
                    case SpectatorTier.Patron: patronHeights.Add(h); break;
                    case SpectatorTier.Exemplar: exemplarHeights.Add(h); break;
                }
            }

            float avgPatronH = patronHeights.Average();
            float avgTouristH = touristHeights.Average();
            float avgExemplarH = exemplarHeights.Average();

            Assert.True(avgPatronH > avgTouristH + 1.0f,
                $"Expected Patrons ({avgPatronH:F2}m) to claim higher ground than Tourists ({avgTouristH:F2}m)");
            Assert.True(avgPatronH > avgExemplarH + 1.0f,
                $"Expected Patrons ({avgPatronH:F2}m) to claim higher ground than Exemplars ({avgExemplarH:F2}m)");

            // Step another 10s (600 ticks, ending at 40s within 45s grace period):
            // Tourists keep orbiting perimeter, while settled Patrons & quiet Exemplars hold their perches!
            for (int tick = 0; tick < 600; tick++)
            {
                session.Step();
            }

            int touristsOrbiting = 0;
            int totalTourists = 0;
            for (int i = 0; i < ring.Spectators.Count; i++)
            {
                var s = ring.Spectators[i];
                var prev = settledPositions[s.Id];
                float moved = MathF.Sqrt((s.X - prev.X) * (s.X - prev.X) + (s.Z - prev.Z) * (s.Z - prev.Z));

                if (s.Tier == SpectatorTier.Tourist)
                {
                    totalTourists++;
                    if (moved > 10f)
                    {
                        touristsOrbiting++;
                    }
                }
                else
                {
                    Assert.True(moved < 0.5f, $"Expected Neutral {s.Tier} {s.Id} to hold chosen vantage/ambush spot, moved {moved:F2}m");
                }
            }

            Assert.True(touristsOrbiting >= totalTourists - 1,
                $"Expected Neutral Tourists to keep orbiting perimeter ({touristsOrbiting}/{totalTourists} moved >10m)");
        }

        [Fact]
        public void OccludedSpectators_DoNotLeakLiveTargetAfterMemoryExpires_FiveSeconds()
        {
            using var session = new ArenaSession(seed: 42, slot0Human: true, enableCameraDrones: false);
            // Shrink safe circle so the tall mesa perimeter is outside SafeRadius
            session.State.Time = 360f;
            session.State.Spectators.UpdateSafeRadius(session.State.Time);

            TerrainBrush mesa = default;
            float bestMinRadius = -1f;
            for (int i = 0; i < session.State.Terrain.Brushes.Count; i++)
            {
                var b = session.State.Terrain.Brushes[i];
                if (b.Kind == TerrainBrushKind.Mesa && b.HeightDelta >= 22f)
                {
                    float minR = MathF.Min(b.RadiusX, b.RadiusZ);
                    if (minR > bestMinRadius)
                    {
                        bestMinRadius = minR;
                        mesa = b;
                    }
                }
            }
            Assert.True(bestMinRadius > 0f, "Expected at least one tall Mesa in generated terrain.");

            var player = session.State.Contenders[0];
            var tourists = session.State.Spectators.Spectators.Where(s => s.Tier == SpectatorTier.Tourist).ToList();
            var provokedSpec = tourists[0];
            var clearedSpec = tourists[1];

            // Place player on the side of the mesa further from center (strictly outside SafeRadius)
            float xNeg = mesa.X - mesa.RadiusX - 18f;
            float xPos = mesa.X + mesa.RadiusX + 18f;
            bool negIsFurther = (xNeg * xNeg + mesa.Z * mesa.Z) >= (xPos * xPos + mesa.Z * mesa.Z);
            float occludedX = negIsFurther ? xNeg : xPos;
            float specSideX = negIsFurther ? (mesa.X + mesa.RadiusX + 45f) : (mesa.X - mesa.RadiusX - 45f);

            // Keep AI contenders safely inside the safe circle and other spectators behind the mesa shadow so they don't peek around the flank
            for (int i = 1; i < session.State.Contenders.Count; i++)
            {
                session.SetContenderPose(session.State.Contenders[i].Id, (i - 6) * 12f, 0f);
            }
            for (int i = 0; i < session.State.Spectators.Spectators.Count; i++)
            {
                var other = session.State.Spectators.Spectators[i];
                if (other.Id != provokedSpec.Id && other.Id != clearedSpec.Id)
                {
                    // Space bystanders in a non-overlapping grid at the far corner so Box3D never stacks them into a tower peeking over the mesa
                    float signX = mesa.X >= 0f ? -1f : 1f;
                    float signZ = mesa.Z >= 0f ? -1f : 1f;
                    float farX = signX * (730f - (i % 8) * 16f);
                    float farZ = signZ * (730f - (i / 8) * 16f);
                    session.SetSpectatorPose(other.Id, farX, farZ);
                }
            }

            // Briefly establish visual contact for provokedSpec at initial spot, then move player behind the mesa
            session.SetContenderPose(player.Id, specSideX - (negIsFurther ? 12f : -12f), mesa.Z);
            session.SetSpectatorPose(provokedSpec.Id, specSideX, mesa.Z);
            session.State.Spectators.OnSpectatorDamaged(provokedSpec, player.Id);
            session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
            session.Step();
            Assert.True(provokedSpec.HasTargetLos, "Expected initial LOS before player drops behind cover");

            float provokedKnownX = provokedSpec.LastKnownTargetX;
            float provokedKnownZ = provokedSpec.LastKnownTargetZ;

            // Now hide player behind the mesa and place clearedSpec on the opposite side closest to the breach
            session.SetContenderPose(player.Id, occludedX, mesa.Z - 14f);
            session.SetSpectatorPose(provokedSpec.Id, specSideX, mesa.Z - 4f);
            session.SetSpectatorPose(clearedSpec.Id, specSideX, mesa.Z + 4f);

            // Verify clearedSpec gets Pass-2 Cleared assignment without LOS
            session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
            session.Step();
            Assert.False(provokedSpec.HasTargetLos);
            Assert.Equal(SpectatorStance.Cleared, clearedSpec.Stance);
            Assert.False(clearedSpec.HasTargetLos);

            float clearedInitialKnownX = clearedSpec.LastKnownTargetX;
            float clearedInitialKnownZ = clearedSpec.LastKnownTargetZ;

            // Run 300 ticks (5.0s > 4.0s TargetMemoryDuration) while player moves laterally behind cover
            for (int tick = 0; tick < 300; tick++)
            {
                float latZ = mesa.Z - 14f + (tick / 299f) * 28f;
                if (tick % 10 == 0)
                {
                    session.SetContenderPose(player.Id, occludedX, latZ);
                }

                session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                session.Step();

                Assert.False(provokedSpec.HasTargetLos, $"Provoked spectator regained unexpected LOS at tick {tick}");
                Assert.False(clearedSpec.HasTargetLos, $"Cleared spectator regained unexpected LOS at tick {tick}");

                if (tick == 270) // 4.5s > 4.0s memory window
                {
                    Assert.True(provokedSpec.TimeSinceLastSeen >= 4.5f,
                        $"Provoked TimeSinceLastSeen reset unexpectedly: {provokedSpec.TimeSinceLastSeen:F2}s");
                    Assert.True(clearedSpec.TimeSinceLastSeen >= 4.5f,
                        $"Cleared TimeSinceLastSeen reset unexpectedly: {clearedSpec.TimeSinceLastSeen:F2}s");
                }
            }

            // Neither spectator's LastKnownTarget or aim vector may track the player's new occluded position
            float provokedDistToPlayer = MathF.Sqrt(
                (provokedSpec.LastKnownTargetX - player.X) * (provokedSpec.LastKnownTargetX - player.X) +
                (provokedSpec.LastKnownTargetZ - player.Z) * (provokedSpec.LastKnownTargetZ - player.Z));
            Assert.Equal(provokedKnownX, provokedSpec.LastKnownTargetX, precision: 3);
            Assert.Equal(provokedKnownZ, provokedSpec.LastKnownTargetZ, precision: 3);
            Assert.True(provokedDistToPlayer > 25f,
                $"Provoked LastKnownTarget leaked live player position (dist={provokedDistToPlayer:F2}m)");

            float clearedDistToPlayer = MathF.Sqrt(
                (clearedSpec.LastKnownTargetX - player.X) * (clearedSpec.LastKnownTargetX - player.X) +
                (clearedSpec.LastKnownTargetZ - player.Z) * (clearedSpec.LastKnownTargetZ - player.Z));
            Assert.Equal(clearedInitialKnownX, clearedSpec.LastKnownTargetX, precision: 3);
            Assert.Equal(clearedInitialKnownZ, clearedSpec.LastKnownTargetZ, precision: 3);
            Assert.True(clearedDistToPlayer > 20f,
                $"Cleared LastKnownTarget leaked live player position (dist={clearedDistToPlayer:F2}m)");

            Assert.False(provokedSpec.FireCmd);
            Assert.Equal(provokedKnownX, provokedSpec.AimX, precision: 3);
            Assert.Equal(provokedKnownZ, provokedSpec.AimZ, precision: 3);

            Assert.False(clearedSpec.FireCmd);
            Assert.Equal(clearedInitialKnownX, clearedSpec.AimX, precision: 3);
            Assert.Equal(clearedInitialKnownZ, clearedSpec.AimZ, precision: 3);
        }

        [Fact]
        public void Probe2_OccludedLateralArc_FullRingDoesNotLeakOrTrackPlayerPosition()
        {
            var ring = new SpectatorRing(seed: 42);
            Assert.Equal(56, ring.Spectators.Count);
            const float dt = 1f / 60f;

            // Phase 1 (10 ticks): Player pops out of safe circle briefly at 0 degrees with LOS to nearby 0-deg watchers.
            float startR = ring.SafeRadius + 15f;
            for (int tick = 0; tick < 10; tick++)
            {
                var contact = new RingContact(0, startR, 0f, true);
                ring.UpdateClearance(new[] { contact }, dt, (spec, _) =>
                {
                    float specAng = MathF.Atan2(spec.Z, spec.X);
                    return MathF.Abs(specAng) < 0.45f;
                });
            }

            int initialCleared = ring.CountClearedFor(0);
            Assert.True(initialCleared >= 1, "Expected at least one Cleared spectator at 0 degrees during initial pop-out");
            Assert.Contains(ring.Spectators, s => s.Stance == SpectatorStance.Cleared && s.HasTargetLos);

            // Phase 2 (600 ticks = 10s): 100% occlusion while player moves laterally 0 -> 80 deg and steps further out.
            float playerX = startR;
            float playerZ = 0f;
            float maxArcRad = 80f * (MathF.PI / 180f);

            for (int tick = 0; tick < 600; tick++)
            {
                float t = tick / 599f;
                float angle = t * maxArcRad;
                float r = ring.SafeRadius + 15f + t * 70f;
                playerX = MathF.Cos(angle) * r;
                playerZ = MathF.Sin(angle) * r;

                var contact = new RingContact(0, playerX, playerZ, true);
                ring.UpdateClearance(new[] { contact }, dt, static (_, _) => false);

                foreach (var s in ring.Spectators)
                {
                    Assert.False(s.HasTargetLos, $"No spectator may have LOS during occluded arc (tick {tick}, spec {s.Id})");
                    if (s.Stance == SpectatorStance.Cleared)
                    {
                        float targetAngle = MathF.Atan2(s.LastKnownTargetZ, s.LastKnownTargetX);
                        Assert.True(MathF.Abs(targetAngle) < 0.35f,
                            $"Cleared spectator {s.Id} leaked lateral angle {targetAngle * 180f / MathF.PI:F1} deg at tick {tick}");
                    }
                }
            }

            // At end of 80-deg hidden move, no spectator has LastKnownTarget near the player's hidden position,
            // and spectators stationed along 35..90 degrees remain Neutral.
            foreach (var s in ring.Spectators)
            {
                if (s.Stance == SpectatorStance.Cleared)
                {
                    float dx = s.LastKnownTargetX - playerX;
                    float dz = s.LastKnownTargetZ - playerZ;
                    float distToHiddenPlayer = MathF.Sqrt(dx * dx + dz * dz);
                    Assert.True(distToHiddenPlayer > 400f,
                        $"Cleared spectator {s.Id} LastKnownTarget ({s.LastKnownTargetX:F1}, {s.LastKnownTargetZ:F1}) too close to hidden player ({distToHiddenPlayer:F1}m)");
                }

                float specAngleDeg = MathF.Atan2(s.Z, s.X) * (180f / MathF.PI);
                if (specAngleDeg >= 35f && specAngleDeg <= 95f)
                {
                    Assert.Equal(SpectatorStance.Neutral, s.Stance);
                }
            }
        }

        [Fact]
        public void OnSpectatorDamaged_WithoutLos_SeedsIncomingDirectionInsteadOfStaleTarget()
        {
            var ring = new SpectatorRing(seed: 77);
            var spec = ring.Spectators[0];
            spec.LastKnownTargetX = 0f;
            spec.LastKnownTargetZ = 0f;

            bool provoked = ring.OnSpectatorDamaged(spec, attackerContenderId: 0, incomingDirX: 0f, incomingDirZ: 1f);
            Assert.True(provoked);
            Assert.Equal(SpectatorStance.Provoked, spec.Stance);
            Assert.False(spec.HasTargetLos);
            Assert.True(spec.LastKnownTargetZ > spec.Z + 10f,
                $"Expected LastKnownTarget to point along incoming +Z direction, got Z={spec.LastKnownTargetZ:F1} vs spec.Z={spec.Z:F1}");
        }

        [Fact]
        public void AiContender_ImmediatelyDropsTrackingAndFiring_OnExactTickLosBreaks()
        {
            using var session = new ArenaSession(seed: 12, slot0Human: true);
            var box = session.State.ArenaCoverBoxes[0];
            var player = session.State.Contenders[0];
            var ai = session.State.Contenders[1];

            // Move other rivals far away so only ai <-> player interaction is isolated
            for (int i = 2; i < session.State.Contenders.Count; i++)
            {
                session.SetContenderPose(session.State.Contenders[i].Id, -680f + i * 8f, -680f);
            }

            // Ensure both player and AI are low-profile ground vehicles shorter than the cover wall
            if (player.Grid.Spec.IsVtol || player.Grid.Spec.HalfHeight * 2f >= box.HalfY * 2f)
            {
                session.SetContenderPose(player.Id, box.X, box.Z - box.HalfZ - 8f);
                session.State.SpawnChassisDrop(box.X, box.Z - box.HalfZ - 8f, Catalog.Jackal);
                Assert.True(session.State.TrySwapNearbyChassis(player.Id));
            }
            if (ai.Grid.Spec.IsVtol || ai.Grid.Spec.HalfHeight * 2f >= box.HalfY * 2f)
            {
                session.SetContenderPose(ai.Id, box.X + 8f, box.Z - box.HalfZ - 8f);
                session.State.SpawnChassisDrop(box.X + 8f, box.Z - box.HalfZ - 8f, Catalog.Jackal);
                Assert.True(session.State.TrySwapNearbyChassis(ai.Id));
            }

            // Test breaking LOS across multiple step-tick phases (would catch any % 3 stagger!)
            for (int phase = 0; phase < 3; phase++)
            {
                // Place both on the same open side of the cover box within firing range (< 165m), AI facing player
                float openAiX = box.X;
                float openAiZ = box.Z - box.HalfZ - 14f;
                float openPlayerX = box.X + 18f;
                float openPlayerZ = box.Z - box.HalfZ - 14f;
                float facePlayerYaw = MathF.Atan2(openPlayerX - openAiX, openPlayerZ - openAiZ);
                session.SetContenderPose(ai.Id, openAiX, openAiZ, yaw: facePlayerYaw);
                session.SetContenderPose(player.Id, openPlayerX, openPlayerZ, yaw: 0f);

                // Advance `phase` ticks in open LOS; open-LOS acquisition must be immediate on tick 0!
                for (int t = 0; t <= phase; t++)
                {
                    session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                    session.Step();
                    Assert.Equal(player.Id, ai.AiTargetContenderId);
                    Assert.True(ai.FireCmd, $"Expected AI to acquire open-LOS target and fire immediately (phase={phase}, t={t})");
                }

                // Now break LOS behind the static cover wall while staying within weapon range
                session.SetContenderPose(ai.Id, box.X, box.Z - box.HalfZ - 8f, yaw: 0f);
                session.SetContenderPose(player.Id, box.X, box.Z + box.HalfZ + 8f, yaw: 0f);
                session.State.Tracers.Clear();

                for (int occTick = 0; occTick < 6; occTick++)
                {
                    if (occTick > 0)
                    {
                        // Move laterally behind cover to verify AI never steers/aims toward hidden coords
                        session.SetContenderPose(player.Id, box.X + (occTick % 2 == 0 ? 1.5f : -1.5f), box.Z + box.HalfZ + 8f, yaw: 0f);
                    }
                    session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                    session.Step();

                    Assert.Null(ai.AiTargetContenderId);
                    Assert.False(ai.FireCmd, $"AI leaked FireCmd on occluded tick {occTick} (phase={phase})");
                    float aimToHidden = MathF.Sqrt((ai.AimX - player.X) * (ai.AimX - player.X) + (ai.AimZ - player.Z) * (ai.AimZ - player.Z));
                    Assert.True(aimToHidden > 5f, $"AI aim leaked hidden player coords on occluded tick {occTick} (dist={aimToHidden:F2}m)");
                }
            }
        }

        [Fact]
        public void PlayerDetectedByCount_StaysExactZero_UnderAsymmetricCover_NoFlicker()
        {
            using var session = new ArenaSession(seed: 12, slot0Human: true);
            var box = session.State.ArenaCoverBoxes.First(b => b.HalfY >= 2.8f);
            var player = session.State.Contenders[0];
            var rival = session.State.Contenders[1];

            // Move all other rivals and spectators far away (> 500m) so only rival <-> player is tested
            for (int i = 2; i < session.State.Contenders.Count; i++)
            {
                session.SetContenderPose(session.State.Contenders[i].Id, -680f + i * 8f, -680f);
            }
            for (int i = 0; i < session.State.Spectators.Spectators.Count; i++)
            {
                var s = session.State.Spectators.Spectators[i];
                session.SetSpectatorPose(s.Id, (box.X >= 0f ? -1f : 1f) * 680f, (box.Z >= 0f ? -1f : 1f) * 680f);
            }

            // Medium-tall player (Breaker) right next to the 5.6m bunker sees over it onto a low rival (Jackal) 40m on the far side,
            // while the low rival's eye cannot see the Breaker's lower target center behind the bunker.
            session.SetContenderPose(player.Id, box.X, box.Z - box.HalfZ - 4f);
            session.State.SpawnChassisDrop(player.X, player.Z, Catalog.Breaker);
            Assert.True(session.State.TrySwapNearbyChassis(player.Id));

            session.SetContenderPose(rival.Id, box.X, box.Z + box.HalfZ + 40f);
            session.State.SpawnChassisDrop(rival.X, rival.Z, Catalog.Jackal);
            Assert.True(session.State.TrySwapNearbyChassis(rival.Id));

            // Confirm asymmetric LOS precondition
            Assert.True(session.HasLineOfSight(
                player.X, MatchRules.GetObserverEyeY(player.Y, player.Grid.Spec), player.Z,
                rival.X, MatchRules.GetTargetAimY(rival.Y, rival.Grid.Spec), rival.Z));
            Assert.False(session.HasLineOfSight(
                rival.X, MatchRules.GetObserverEyeY(rival.Y, rival.Grid.Spec), rival.Z,
                player.X, MatchRules.GetTargetAimY(player.Y, player.Grid.Spec), player.Z));

            for (int tick = 0; tick < 18; tick++)
            {
                // Re-pin poses each tick so drift never alters cover geometry
                session.SetContenderPose(player.Id, box.X, box.Z - box.HalfZ - 4f);
                session.SetContenderPose(rival.Id, box.X, box.Z + box.HalfZ + 40f);
                session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                session.Step();

                var obs0 = session.State.GetOrCreateObserverState(0);
                Assert.True(obs0.TryGetContenderContact(rival.Id, out var rMem) && rMem.VisibleToPlayer);
                Assert.Equal(0, obs0.DetectedByCount);
            }
        }

        [Fact]
        public void SpectatorRing_ClearsNearestOpenLosNeutralWatcher_OnFirstTickOutsideSafeRadius()
        {
            // Test every tick phase 0..5 so % 6 staggering cannot hide
            for (int tickIndex = 0; tickIndex < 6; tickIndex++)
            {
                var ring = new SpectatorRing(seed: 42);
                // Pick a spectator whose (Id + tickIndex) % 6 != 0 so % 6 staggering would have skipped it
                var targetNearest = ring.Spectators.First(s => (s.Id + tickIndex) % 6 != 0);

                // Place contender just outside SafeRadius directly beside targetNearest (within 12m outside => allowedCleared = 1)
                float len = MathF.Sqrt(targetNearest.X * targetNearest.X + targetNearest.Z * targetNearest.Z);
                float nx = targetNearest.X / len;
                float nz = targetNearest.Z / len;
                float outR = ring.SafeRadius + 4f;
                float cx = nx * outR;
                float cz = nz * outR;

                ring.UpdateClearance(
                    new[] { new RingContact(0, cx, cz, true) },
                    1f / 60f,
                    static (_, _) => true,
                    tickIndex: tickIndex);

                Assert.Equal(1, ring.CountClearedFor(0));
                Assert.Equal(SpectatorStance.Cleared, targetNearest.Stance);
                Assert.Equal(0, targetNearest.TargetContenderId);
            }
        }

        [Fact]
        public void DeadObserver_ClearsSpectatorContactsVisibleToPlayer()
        {
            using var session = new ArenaSession(seed: 12, slot0Human: true);
            var player = session.State.Contenders[0];
            var spec = session.State.Spectators.Spectators.First(s => s.Alive);

            session.SetContenderPose(player.Id, 0f, 0f);
            session.SetSpectatorPose(spec.Id, 0f, 35f);
            session.State.Spectators.OnSpectatorDamaged(spec, player.Id);

            session.Step();
            var obs0 = session.State.GetOrCreateObserverState(0);
            Assert.True(obs0.TryGetSpectatorContact(spec.Id, out var memBefore) && memBefore.VisibleToPlayer,
                "Expected living observer in open LOS to mark provoked spectator VisibleToPlayer=true");

            // Kill observer and step once; stale SpectatorContacts must clear VisibleToPlayer
            player.Grid.ApplyReplicatedDamage(0, 0, 0f, 20f, 0f, player.Grid.HitSequence + 1);
            Assert.False(player.Alive);

            session.Step();
            Assert.True(obs0.TryGetSpectatorContact(spec.Id, out var memAfter));
            Assert.False(memAfter.VisibleToPlayer,
                "Expected dead observer to clear SpectatorContacts.VisibleToPlayer");
        }
    }
}
