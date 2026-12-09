using System;
using System.Collections.Generic;
using System.Linq;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    [Collection("SionShockSolver")]
    public sealed class SionDetectionLosTests
    {
        private static (float X, float Z) FindClearBuildingAdjacentSpot(SionMapData sion, float targetX, float targetZ, float pad = 3.5f)
        {
            for (int r = 0; r <= 180; r += 6)
            {
                for (int a = 0; a < 12; a++)
                {
                    float ang = a * (MathF.PI / 6f);
                    float x = Math.Clamp(targetX + MathF.Cos(ang) * r, -1450f, 1450f);
                    float z = Math.Clamp(targetZ + MathF.Sin(ang) * r, -1450f, 1450f);
                    if (!sion.IsInsideAnyBuildingXz(x, z, pad))
                    {
                        return (x, z);
                    }
                    if (r == 0) break;
                }
            }
            throw new InvalidOperationException($"No clear Sion spot near ({targetX}, {targetZ})");
        }

        private static (float X, float Z) FindOpenLosSpotFromPlayer(
            ArenaSession session,
            ContenderState player,
            float minDist,
            float maxDist,
            float targetHalfHeight,
            float baseAngleRad,
            List<(float X, float Z)>? usedSpots = null)
        {
            var sion = session.State.SionMap!;
            var terrain = session.State.Terrain;
            float pEyeY = MatchRules.GetObserverEyeY(player.Y, player.Grid.Spec.HalfHeight);

            for (int aStep = 0; aStep < 36; aStep++)
            {
                float ang = baseAngleRad + aStep * (MathF.Tau / 36f);
                for (float r = minDist; r <= maxDist; r += 40f)
                {
                    float x = player.X + MathF.Cos(ang) * r;
                    float z = player.Z + MathF.Sin(ang) * r;
                    if (MathF.Abs(x) > 1420f || MathF.Abs(z) > 1420f)
                    {
                        continue;
                    }
                    if (sion.IsInsideAnyBuildingXz(x, z, 3.5f))
                    {
                        continue;
                    }
                    if (usedSpots is not null && usedSpots.Any(u => (u.X - x) * (u.X - x) + (u.Z - z) * (u.Z - z) < 25f * 25f))
                    {
                        continue;
                    }

                    float targetY = terrain.SampleHeight(x, z) + targetHalfHeight + 0.15f;
                    if (session.HasLineOfSight(player.X, pEyeY, player.Z, x, MatchRules.GetTargetAimY(targetY, targetHalfHeight), z))
                    {
                        return (x, z);
                    }
                }
            }

            throw new InvalidOperationException($"No open-LOS Sion spot found in [{minDist}, {maxDist}]m from ({player.X:F1}, {player.Z:F1})");
        }

        private static (SionBuildingAabb Building, float Z1, float Z2) FindOccludingOldTownBuilding(ArenaSession session, float halfHeight)
        {
            var sion = session.State.SionMap!;
            var terrain = session.State.Terrain;
            for (int i = 0; i < sion.Buildings.Count; i++)
            {
                var b = sion.Buildings[i];
                if (b.Class != "Gebaeude Einzelhaus" ||
                    b.HalfX < 6f || b.HalfZ < 6f ||
                    (b.RoofY - b.GroundY) < 9f ||
                    MathF.Abs(b.CenterX) > 600f || MathF.Abs(b.CenterZ) > 600f)
                {
                    continue;
                }

                float z1 = b.CenterZ - b.HalfZ - 5f;
                float z2 = b.CenterZ + b.HalfZ + 5f;
                if (sion.IsInsideAnyBuildingXz(b.CenterX, z1, 3.5f) ||
                    sion.IsInsideAnyBuildingXz(b.CenterX, z2, 3.5f))
                {
                    continue;
                }

                float y1 = terrain.SampleHeight(b.CenterX, z1) + halfHeight + 0.15f;
                float y2 = terrain.SampleHeight(b.CenterX, z2) + halfHeight + 0.15f;
                if (!session.HasLineOfSight(
                    b.CenterX, MatchRules.GetObserverEyeY(y1, halfHeight), z1,
                    b.CenterX, MatchRules.GetTargetAimY(y2, halfHeight), z2))
                {
                    return (b, z1, z2);
                }
            }

            throw new InvalidOperationException("Expected at least one occluding Sion Old Town building.");
        }

        private static void SwapToChassis(ArenaSession session, ContenderState c, ChassisSpec chassis, float x, float z)
        {
            session.SetContenderPose(c.Id, x, z);
            if (!string.Equals(c.Grid.Spec.Id, chassis.Id, StringComparison.OrdinalIgnoreCase))
            {
                session.State.SpawnChassisDrop(x, z, chassis);
                Assert.True(session.State.TrySwapNearbyChassis(c.Id));
            }
        }

        [Fact]
        public void Sion_Contenders_ZeroOccludedRadarLeaks_UnderAndOver350m_EveryTick()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true);
            var sion = session.State.SionMap!;
            var player = session.State.Contenders[0];
            var nearRival = session.State.Contenders[1];
            var farRival = session.State.Contenders[2];

            // Move unrelated contenders out of the test corridor
            for (int i = 3; i < session.State.Contenders.Count; i++)
            {
                var (ox, oz) = FindClearBuildingAdjacentSpot(sion, -1350f + i * 20f, -1350f);
                session.SetContenderPose(session.State.Contenders[i].Id, ox, oz);
            }

            // 1. < 350m occluded across a real Old Town building
            var (bldg, z1, z2) = FindOccludingOldTownBuilding(session, Catalog.Jackal.HalfHeight);
            SwapToChassis(session, player, Catalog.Jackal, bldg.CenterX, z1);
            SwapToChassis(session, nearRival, Catalog.Jackal, bldg.CenterX, z2);
            float nearDist = MathF.Abs(z2 - z1);
            Assert.True(nearDist < 350f, $"Expected <350m building test distance, got {nearDist:F1}m");

            // Place farRival far away temporarily while testing nearRival
            var (tempFarX, tempFarZ) = FindClearBuildingAdjacentSpot(sion, -1300f, 1300f);
            SwapToChassis(session, farRival, Catalog.Jackal, tempFarX, tempFarZ);

            var obs0 = session.State.GetOrCreateObserverState(0);
            obs0.SetContenderContact(nearRival.Id, PlayerContactMemory.Empty);
            for (int tick = 0; tick < 8; tick++)
            {
                session.SetContenderPose(player.Id, bldg.CenterX, z1);
                session.SetContenderPose(nearRival.Id, bldg.CenterX, z2);
                Assert.False(session.HasLineOfSight(
                    player.X, MatchRules.GetObserverEyeY(player.Y, player.Grid.Spec.HalfHeight), player.Z,
                    nearRival.X, MatchRules.GetTargetAimY(nearRival.Y, nearRival.Grid.Spec.HalfHeight), nearRival.Z));

                session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                session.Step();

                Assert.True(obs0.TryGetContenderContact(nearRival.Id, out var mem));
                Assert.False(mem.VisibleToPlayer, $"Occluded <350m Sion contender leaked VisibleToPlayer on tick {tick}");
                Assert.False(mem.HasEverBeenSeen, $"Occluded <350m Sion contender leaked HasEverBeenSeen on tick {tick}");
                Assert.False(MatchState.IsContactOnRadar(in mem), $"Occluded <350m Sion contender leaked onto radar on tick {tick}");
            }

            // 2. > 350m occluded across Valere hill (113, -360) vs (113, 80) => ~440m
            var (southX, southZ) = FindClearBuildingAdjacentSpot(sion, 113f, 80f);
            var (northX, northZ) = FindClearBuildingAdjacentSpot(sion, 113f, -360f);
            float farDist = MathF.Sqrt((southX - northX) * (southX - northX) + (southZ - northZ) * (southZ - northZ));
            Assert.True(farDist > 350f, $"Expected >350m Valere hill test distance, got {farDist:F1}m");

            session.SetContenderPose(player.Id, northX, northZ);
            session.SetContenderPose(farRival.Id, southX, southZ);
            obs0.SetContenderContact(farRival.Id, PlayerContactMemory.Empty);

            for (int tick = 0; tick < 8; tick++)
            {
                session.SetContenderPose(player.Id, northX, northZ);
                session.SetContenderPose(farRival.Id, southX, southZ);
                Assert.False(session.HasLineOfSight(
                    player.X, MatchRules.GetObserverEyeY(player.Y, player.Grid.Spec.HalfHeight), player.Z,
                    farRival.X, MatchRules.GetTargetAimY(farRival.Y, farRival.Grid.Spec.HalfHeight), farRival.Z));

                session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                session.Step();

                Assert.True(obs0.TryGetContenderContact(farRival.Id, out var mem));
                Assert.False(mem.VisibleToPlayer, $"Occluded >350m Sion contender leaked VisibleToPlayer on tick {tick}");
                Assert.False(mem.HasEverBeenSeen, $"Occluded >350m Sion contender leaked HasEverBeenSeen on tick {tick}");
                Assert.False(MatchState.IsContactOnRadar(in mem), $"Occluded >350m Sion contender leaked onto radar on tick {tick}");
            }
        }

        [Fact]
        public void Sion_Contenders_Over350m_OpenLosDetectedImmediatelyOnEveryTickPhase()
        {
            // Verify >350m contenders with open LOS are never delayed by mod-4 staggering across contenders 1..4 on tick 0.
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true);
            var sion = session.State.SionMap!;
            var player = session.State.Contenders[0];

            var (px, pz) = FindClearBuildingAdjacentSpot(sion, 113f, -211f);
            SwapToChassis(session, player, Catalog.Condor, px, pz);
            player.TargetHoverAltAgl = Catalog.Condor.HoverMaxAltitudeM;
            session.SetContenderPose(player.Id, px, pz);

            var tested = new List<ContenderState>();
            var used = new List<(float X, float Z)>();
            for (int i = 1; i <= 4; i++)
            {
                var c = session.State.Contenders[i];
                SwapToChassis(session, c, Catalog.Jackal, px, pz);
                var (cx, cz) = FindOpenLosSpotFromPlayer(
                    session,
                    player,
                    minDist: 380f,
                    maxDist: 900f,
                    targetHalfHeight: c.Grid.Spec.HalfHeight,
                    baseAngleRad: i * 0.45f,
                    usedSpots: used);
                used.Add((cx, cz));
                session.SetContenderPose(c.Id, cx, cz);

                float dist = MathF.Sqrt((cx - px) * (cx - px) + (cz - pz) * (cz - pz));
                Assert.True(dist > 350f, $"Expected >350m distance for contender {c.Id}, got {dist:F1}m");
                Assert.True(session.HasLineOfSight(
                    player.X, MatchRules.GetObserverEyeY(player.Y, player.Grid.Spec.HalfHeight), player.Z,
                    c.X, MatchRules.GetTargetAimY(c.Y, c.Grid.Spec.HalfHeight), c.Z),
                    $"Expected clear elevated LOS to contender {c.Id}");

                var obs0 = session.State.GetOrCreateObserverState(0);
                obs0.SetContenderContact(c.Id, PlayerContactMemory.Empty);
                tested.Add(c);
            }

            session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
            session.Step();

            var obs0After = session.State.GetOrCreateObserverState(0);
            foreach (var c in tested)
            {
                Assert.True(obs0After.TryGetContenderContact(c.Id, out var mem));
                Assert.True(mem.VisibleToPlayer, $"Contender {c.Id} >350m with open LOS missed tick-0 detection (staggering leak)");
                Assert.True(MatchState.IsContactOnRadar(in mem));
            }
        }

        [Fact]
        public void Sion_Spectators_ZeroOccludedLeaks_ZeroTick0Blindspots_AndNo950mHardCull()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true);
            var sion = session.State.SionMap!;
            var player = session.State.Contenders[0];

            // Part 1: Occluded low-signature Exemplar across Valere hill (>450m) never leaks on any tick (0..9)
            var exemplar = session.State.Spectators.Spectators.First(s => s.Tier == SpectatorTier.Exemplar);
            var (northX, northZ) = FindClearBuildingAdjacentSpot(sion, 113f, -380f);
            var (southX, southZ) = FindClearBuildingAdjacentSpot(sion, 113f, 110f);
            float occDist = MathF.Sqrt((northX - southX) * (northX - southX) + (northZ - southZ) * (northZ - southZ));
            Assert.True(occDist > 450f, $"Expected >450m Valere occlusion test distance, got {occDist:F1}m");

            SwapToChassis(session, player, Catalog.Jackal, northX, northZ);
            session.SetSpectatorPose(exemplar.Id, southX, southZ);
            var obs0 = session.State.GetOrCreateObserverState(0);
            obs0.SetSpectatorContact(exemplar.Id, PlayerContactMemory.Empty);

            for (int tick = 0; tick < 10; tick++)
            {
                session.SetContenderPose(player.Id, northX, northZ);
                session.SetSpectatorPose(exemplar.Id, southX, southZ);
                Assert.False(session.HasLineOfSight(
                    player.X, MatchRules.GetObserverEyeY(player.Y, player.Grid.Spec.HalfHeight), player.Z,
                    exemplar.X, MatchRules.GetTargetAimY(exemplar.Y, exemplar.Grid.Spec.HalfHeight), exemplar.Z));

                session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                session.Step();

                Assert.True(obs0.TryGetSpectatorContact(exemplar.Id, out var mem));
                Assert.False(mem.VisibleToPlayer, $"Occluded Sion Exemplar leaked VisibleToPlayer on tick {tick}");
                Assert.False(mem.FaintHorizonPing, $"Occluded Sion Exemplar leaked FaintHorizonPing on tick {tick}");
                Assert.False(MatchState.IsContactOnRadar(in mem), $"Occluded Sion Exemplar leaked onto radar on tick {tick}");
            }

            // Part 2: Zero tick-0 open-LOS blindspots across 8 consecutive spectator indices AND no >950m hard cull
            var (px, pz) = FindClearBuildingAdjacentSpot(sion, 113f, -211f);
            SwapToChassis(session, player, Catalog.Condor, px, pz);
            player.TargetHoverAltAgl = Catalog.Condor.HoverMaxAltitudeM;
            session.SetContenderPose(player.Id, px, pz);

            var openSpecs = new List<SpectatorState>();
            var usedSpecSpots = new List<(float X, float Z)>();
            for (int i = 0; i < 8; i++)
            {
                var s = session.State.Spectators.Spectators[i];
                // Place indices 0..3 within <450m and indices 4..7 >950m away, all with open elevated LOS
                float minD = i < 4 ? 220f : 980f;
                float maxD = i < 4 ? 440f : 1380f;
                var (sx, sz) = FindOpenLosSpotFromPlayer(
                    session,
                    player,
                    minDist: minD,
                    maxDist: maxD,
                    targetHalfHeight: s.Grid.Spec.HalfHeight,
                    baseAngleRad: i * 0.35f,
                    usedSpots: usedSpecSpots);
                usedSpecSpots.Add((sx, sz));
                session.SetSpectatorPose(s.Id, sx, sz);

                float actualDist = MathF.Sqrt((sx - px) * (sx - px) + (sz - pz) * (sz - pz));
                if (i >= 4)
                {
                    Assert.True(actualDist > 950f, $"Expected >950m spectator test distance, got {actualDist:F1}m");
                }
                Assert.True(session.HasLineOfSight(
                    player.X, MatchRules.GetObserverEyeY(player.Y, player.Grid.Spec.HalfHeight), player.Z,
                    s.X, MatchRules.GetTargetAimY(s.Y, s.Grid.Spec.HalfHeight), s.Z),
                    $"Expected open elevated LOS to spectator {s.Id} at dist={actualDist:F1}m");

                obs0.SetSpectatorContact(s.Id, PlayerContactMemory.Empty);
                openSpecs.Add(s);
            }

            // Step ONE tick: all 8 spectators (covering all %4 and %8 phases and >950m) must be visible immediately.
            session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
            session.Step();

            foreach (var s in openSpecs)
            {
                Assert.True(obs0.TryGetSpectatorContact(s.Id, out var mem));
                float d = MathF.Sqrt((s.X - player.X) * (s.X - player.X) + (s.Z - player.Z) * (s.Z - player.Z));
                Assert.True(mem.VisibleToPlayer,
                    $"Open-LOS Sion spectator {s.Id} at {d:F1}m missed tick-0 detection (blindspot or >950m hard cull)");
                Assert.True(MatchState.IsContactOnRadar(in mem));
            }
        }

        [Fact]
        public void Sion_AiContender_NoOddTickTargetDropOrTunnelVision()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true);
            var sion = session.State.SionMap!;
            var player = session.State.Contenders[0];
            var ai = session.State.Contenders[1];
            var closerRival = session.State.Contenders[2];

            // Isolate player, ai, and closerRival
            for (int i = 3; i < session.State.Contenders.Count; i++)
            {
                var (ox, oz) = FindClearBuildingAdjacentSpot(sion, -1350f + i * 20f, -1350f);
                session.SetContenderPose(session.State.Contenders[i].Id, ox, oz);
            }

            // 1. Immediate target switch on BOTH even and odd ticks when a closer threat enters open LOS (no tunnel vision)
            var (aiX, aiZ) = FindClearBuildingAdjacentSpot(sion, -60f, 360f);
            var (farX, farZ) = FindClearBuildingAdjacentSpot(sion, -60f, 250f);
            var (nearX, nearZ) = FindClearBuildingAdjacentSpot(sion, -45f, 330f);

            SwapToChassis(session, ai, Catalog.Jackal, aiX, aiZ);
            SwapToChassis(session, player, Catalog.Jackal, farX, farZ);
            var (parkX, parkZ) = FindClearBuildingAdjacentSpot(sion, -1200f, -1200f);
            SwapToChassis(session, closerRival, Catalog.Jackal, parkX, parkZ);

            Assert.True(session.HasLineOfSight(
                ai.X, MatchRules.GetObserverEyeY(ai.Y, ai.Grid.Spec.HalfHeight), ai.Z,
                player.X, MatchRules.GetTargetAimY(player.Y, player.Grid.Spec.HalfHeight), player.Z));

            // Advance 1 tick so ai locks onto player on tick 1
            session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
            session.Step();
            Assert.Equal(player.Id, ai.AiTargetContenderId);

            // On the next tick (even/odd opposite phase), bring closerRival into open LOS closer than player
            session.SetContenderPose(ai.Id, aiX, aiZ);
            session.SetContenderPose(player.Id, farX, farZ);
            session.SetContenderPose(closerRival.Id, nearX, nearZ);
            Assert.True(session.HasLineOfSight(
                ai.X, MatchRules.GetObserverEyeY(ai.Y, ai.Grid.Spec.HalfHeight), ai.Z,
                closerRival.X, MatchRules.GetTargetAimY(closerRival.Y, closerRival.Grid.Spec.HalfHeight), closerRival.Z));

            session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
            session.Step();
            Assert.Equal(closerRival.Id, ai.AiTargetContenderId);

            // 2. Immediate target drop and FireCmd=false across consecutive ticks when LOS breaks behind a Sion building
            var (bldg, z1, z2) = FindOccludingOldTownBuilding(session, Catalog.Jackal.HalfHeight);
            session.SetContenderPose(closerRival.Id, parkX, parkZ);

            for (int phase = 0; phase < 3; phase++)
            {
                session.SetContenderPose(ai.Id, bldg.CenterX, z1, yaw: 0f);
                session.SetContenderPose(player.Id, bldg.CenterX + 12f, z1, yaw: 0f);
                // Ensure open LOS on same side of building
                if (!session.HasLineOfSight(
                    ai.X, MatchRules.GetObserverEyeY(ai.Y, ai.Grid.Spec.HalfHeight), ai.Z,
                    player.X, MatchRules.GetTargetAimY(player.Y, player.Grid.Spec.HalfHeight), player.Z))
                {
                    var (openPx, openPz) = FindClearBuildingAdjacentSpot(sion, bldg.CenterX + 10f, z1);
                    session.SetContenderPose(player.Id, openPx, openPz, yaw: 0f);
                }
                float facePlayerYaw = MathF.Atan2(player.X - ai.X, player.Z - ai.Z);
                session.SetContenderPose(ai.Id, bldg.CenterX, z1, yaw: facePlayerYaw);

                for (int t = 0; t <= phase; t++)
                {
                    session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                    session.Step();
                    Assert.Equal(player.Id, ai.AiTargetContenderId);
                    Assert.True(ai.FireCmd, $"Expected AI to acquire and fire immediately on Sion (phase={phase}, t={t})");
                }

                // Break LOS across the Sion building
                session.SetContenderPose(ai.Id, bldg.CenterX, z1, yaw: 0f);
                session.SetContenderPose(player.Id, bldg.CenterX, z2, yaw: 0f);
                for (int occTick = 0; occTick < 6; occTick++)
                {
                    session.SetContenderPose(ai.Id, bldg.CenterX, z1, yaw: 0f);
                    session.SetContenderPose(player.Id, bldg.CenterX, z2, yaw: 0f);
                    session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z, false, false, true));
                    session.Step();

                    Assert.Null(ai.AiTargetContenderId);
                    Assert.False(ai.FireCmd, $"AI leaked FireCmd through Sion building on occluded tick {occTick} (phase={phase})");
                }
            }
        }
    }
}
