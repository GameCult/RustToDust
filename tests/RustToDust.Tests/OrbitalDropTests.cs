using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Threading;
using RustToDust.Core;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    public sealed class OrbitalDropTests
    {
        private readonly ITestOutputHelper _output;

        public OrbitalDropTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void HoverSlam_FlatDesertAnd30DegSionSlope_TouchdownUnder3MsAndZeroPenetration()
        {
            // 1. Flat Desert trajectory & cross-range steering
            {
                using var session = new ArenaSession(seed: 42, ArenaMapKind.Desert, slot0Human: true);
                var player = session.State.Contenders[0];
                float startX = player.X;
                float startZ = player.Z;
                // Steer straight across the arena center so boundary clamp does not reverse heading
                float dirLen = MathF.Max(1f, MathF.Sqrt(startX * startX + startZ * startZ));
                float dirX = -startX / dirLen;
                float dirZ = -startZ / dirLen;

                int maxTicks = 1200;
                float impactSpeed = -1f;
                float touchTime = -1f;
                float snapDiffAtTouchdown = float.NaN;
                session.State.ContenderPodTouchedDown += c =>
                {
                    if (c.Id == 0)
                    {
                        snapDiffAtTouchdown = MathF.Abs(c.PrevY - c.Y);
                    }
                };
                for (int t = 0; t < maxTicks; t++)
                {
                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: 1.0f,
                        Steer: 0f,
                        AimWorldX: player.X + dirX * 100f,
                        AimWorldZ: player.Z + dirZ * 100f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false));
                    session.Step();

                    if (player.IsGroundedActive)
                    {
                        touchTime = session.State.Time;
                        var tdEvent = session.State.PodEvents.LastOrDefault(e =>
                            e.Kind == DropPodEventKind.PodTouchdownBlowPetals && e.ContenderId == 0);
                        impactSpeed = MathF.Abs(tdEvent.VelY);
                        break;
                    }
                }

                Assert.True(player.IsGroundedActive, "Player pod failed to touch down within 20s on Desert");
                Assert.InRange(impactSpeed, 0.5f, 2.49f);
                Assert.InRange(touchTime, 7.5f, 9.8f);

                float glideDist = MathF.Sqrt((player.X - startX) * (player.X - startX) + (player.Z - startZ) * (player.Z - startZ));
                Assert.True(glideDist >= 800f, $"Expected cross-arena Desert glide >= 800m, got {glideDist:F1}m");

                // Verify PrevY == Y right at touchdown SnapPreviousPose() and continuous post-Step settlement (< 0.06m, zero sky pop)
                Assert.True(snapDiffAtTouchdown < 1e-4f,
                    $"Expected SnapPreviousPose clean right at touchdown: diff={snapDiffAtTouchdown:F6}");
                Assert.True(MathF.Abs(player.PrevY - player.Y) < 0.06f,
                    $"Expected smooth 1-tick settlement post-touchdown: PrevY={player.PrevY:F5}, Y={player.Y:F5}");
                AssertZeroChassisPenetration(session.State, player);
                _output.WriteLine($"Desert flat glide: touchTime={touchTime:F2}s, impactSpeed={impactSpeed:F2} m/s, glide={glideDist:F1}m");
            }

            // 2. ~30 deg Sion mountain slope (uphill + downhill)
            {
                using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true);
                var sion = session.State.SionMap!;

                // Find a steep Sion mountain slope spot (~25-33 deg, Ny in [0.83, 0.90]) outside buildings
                float slopeX = 0f;
                float slopeZ = 0f;
                float bestDiff = float.PositiveInfinity;
                float targetNy = MathF.Cos(30f * MathF.PI / 180f); // ~0.866
                for (float z = -1200f; z <= 1200f; z += 24f)
                {
                    for (float x = -1200f; x <= 1200f; x += 24f)
                    {
                        if (sion.IsInsideAnyBuildingXz(x, z, 14f)) continue;
                        var (_, ny, _) = session.State.Terrain.SampleNormal(x, z);
                        if (ny >= 0.80f && ny <= 0.91f)
                        {
                            float diff = MathF.Abs(ny - targetNy);
                            if (diff < bestDiff)
                            {
                                bestDiff = diff;
                                slopeX = x;
                                slopeZ = z;
                            }
                        }
                    }
                }
                Assert.True(bestDiff < 0.08f, "Expected to find a ~30 deg Sion slope test site");

                var (snx, sny, snz) = session.State.Terrain.SampleNormal(slopeX, slopeZ);
                float slopeDeg = MathF.Acos(Math.Clamp(sny, -1f, 1f)) * (180f / MathF.PI);

                // Test launching pod directly above slope with uphill lateral input
                var c = session.State.Contenders[1];
                float uphillYaw = MathF.Atan2(-snx, -snz);
                var pod = session.State.OrbitalDrop.LaunchContenderPod(
                    c, waveIndex: 0, slopeX, slopeZ, uphillYaw, session.QueryDropSurface, isRespawn: false);
                pod.AllowFlatRoofLanding = false;

                float snapDiffAtTouchdown = float.NaN;
                session.State.ContenderPodTouchedDown += tc =>
                {
                    if (tc.Id == c.Id) snapDiffAtTouchdown = MathF.Abs(tc.PrevY - tc.Y);
                };

                float impactSpeed = -1f;
                for (int t = 0; t < 2000; t++)
                {
                    pod.LookForwardX = -snx;
                    pod.LookForwardZ = -snz;
                    pod.SteerForwardCmd = 0.8f;
                    session.Step();
                    if (c.IsGroundedActive)
                    {
                        var td = session.State.PodEvents.Last(e =>
                            e.Kind == DropPodEventKind.PodTouchdownBlowPetals && e.PodId == pod.PodId);
                        impactSpeed = MathF.Abs(td.VelY);
                        break;
                    }
                }

                Assert.True(c.IsGroundedActive, $"Pod failed to land on {slopeDeg:F1} deg Sion slope");
                Assert.InRange(impactSpeed, 0.5f, 2.49f);
                Assert.True(snapDiffAtTouchdown < 1e-4f);
                Assert.True(MathF.Abs(c.PrevY - c.Y) < 0.06f);
                AssertZeroChassisPenetration(session.State, c);
                _output.WriteLine($"Sion {slopeDeg:F1} deg slope: impactSpeed={impactSpeed:F2} m/s, terrainY={session.State.Terrain.SampleHeight(c.X, c.Z):F2}, chassisY={c.Y:F2}");
            }
        }

        [Fact]
        public void Wave0_GearPodsTouchDownAheadOfContenders_Around3Point3Seconds()
        {
            foreach (var map in new[] { ArenaMapKind.Desert, ArenaMapKind.Sion })
            {
                using var session = new ArenaSession(seed: 42, map, slot0Human: true);
                Assert.True(session.State.OrbitalDrop.ActivePods.Count >= 46,
                    $"Expected 12 contender + 34 gear pods at t=0, got {session.State.OrbitalDrop.ActivePods.Count}");
                Assert.Empty(session.State.GroundDrops);

                float maxGearTouchTime = 0f;
                float minContenderTouchTime = float.PositiveInfinity;

                for (int t = 0; t < 2000; t++)
                {
                    session.Step();
                    if (session.State.OrbitalDrop.ActivePods.Count == 0)
                    {
                        break;
                    }
                }

                Assert.Empty(session.State.OrbitalDrop.ActivePods);
                Assert.True(session.State.GroundDrops.Count >= 34,
                    $"Expected >= 34 GroundDrops after Wave 0, got {session.State.GroundDrops.Count}");
                Assert.Equal(34, session.State.PodEvents.Count(e =>
                    e.Kind == DropPodEventKind.PodTouchdownBlowPetals && e.PodKind != OrbitalPodKind.Contender));

                foreach (var ev in session.State.PodEvents)
                {
                    if (ev.Kind != DropPodEventKind.PodTouchdownBlowPetals) continue;
                    // Use Wave 0 launch time (0s) and PodEvents order/timestamps via simulation
                }

                // Re-measure exact per-pod FlightTime on a MatchState sweep
                var state = new MatchState(seed: 42, map);
                var gearTouchTimes = new List<float>();
                var contenderTouchTimes = new List<float>();
                for (int t = 0; t < 2000; t++)
                {
                    state.Time += ArenaSession.FixedDt;
                    state.OrbitalDrop.Step(ArenaSession.FixedDt, state.DefaultDropSurfaceQuery, (pod, _) =>
                    {
                        if (pod.PodKind == OrbitalPodKind.Contender) contenderTouchTimes.Add(pod.FlightTime);
                        else gearTouchTimes.Add(pod.FlightTime);
                    });
                }

                maxGearTouchTime = gearTouchTimes.Max();
                minContenderTouchTime = contenderTouchTimes.Min();
                float lead = minContenderTouchTime - maxGearTouchTime;
                _output.WriteLine($"{map}: maxGearTouch={maxGearTouchTime:F2}s, minContenderTouch={minContenderTouchTime:F2}s, lead={lead:F2}s");

                Assert.Equal(34, gearTouchTimes.Count);
                Assert.Equal(12, contenderTouchTimes.Count);
                Assert.InRange(lead, 2.5f, 4.2f);
            }
        }

        [Fact]
        public void Sion64TargetSweep_ZeroBuildingInteriorLandings_AndZeroHoverStalls()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true);
            var sion = session.State.SionMap!;

            // Pick 64 targets deliberately across Old Town dense buildings (center & towers) + valley
            var rng = new Random(101);
            int tested = 0;
            int buildingOverTargets = 0;
            float worstTouchTime = 0f;
            float worstImpactSpeed = 0f;

            for (int i = 0; i < 64; i++)
            {
                float tx;
                float tz;
                if (i < 32)
                {
                    // Aim directly onto real Sion building rooftops in Old Town & towers to stress deflection!
                    var b = sion.Buildings[(i * 71) % sion.Buildings.Count];
                    tx = Math.Clamp(b.CenterX, -1350f, 1350f);
                    tz = Math.Clamp(b.CenterZ, -1350f, 1350f);
                    buildingOverTargets++;
                }
                else
                {
                    tx = (float)(rng.NextDouble() * 1800.0 - 900.0);
                    tz = (float)(rng.NextDouble() * 1800.0 - 900.0);
                }

                var pod = session.State.OrbitalDrop.LaunchGearPod(0, tx, tz, null, Catalog.Autocannon, session.QueryDropSurface);
                bool landed = false;
                for (int t = 0; t < 1800; t++)
                {
                    bool touched = OrbitalDropKinematics.StepPod(
                        pod,
                        ArenaSession.FixedDt,
                        session.State.Terrain,
                        session.QueryDropSurface,
                        session.State.FindClearDropPoint,
                        out _,
                        out var touchSample);
                    if (touched)
                    {
                        landed = true;
                        worstTouchTime = MathF.Max(worstTouchTime, pod.FlightTime);
                        worstImpactSpeed = MathF.Max(worstImpactSpeed, pod.TouchdownSpeed);
                        var skyCheck = session.QueryDropSurface(pod.X, pod.Z, 0f, 500f);
                        Assert.False(skyCheck.IsBuildingRoof,
                            $"Target #{i} ({tx:F1},{tz:F1}) landed inside solid Sion building at ({pod.X:F1},{pod.Z:F1})!");
                        Assert.False(touchSample.IsInsideSolidBuilding,
                            $"Target #{i} ({tx:F1},{tz:F1}) landed with IsInsideSolidBuilding=true at ({pod.X:F1},{pod.Z:F1})!");
                        Assert.False(touchSample.IsBuildingRoof);
                        Assert.InRange(pod.TouchdownSpeed, 0.5f, 2.5f);
                        break;
                    }
                }
                Assert.True(landed, $"Target #{i} ({tx:F1},{tz:F1}) hover-stalled!");
                Assert.True(pod.FlightTime <= 16.0f, $"Target #{i} took too long: {pod.FlightTime:F2}s");
                tested++;
            }

            _output.WriteLine($"Sion 64-target sweep ({buildingOverTargets} directly over buildings): {tested}/64 clear street landings, maxFlight={worstTouchTime:F2}s, maxImpact={worstImpactSpeed:F2} m/s");
        }

        [Fact]
        public void SionHumanPod_FlatRoofValidLanding_AndSkyscraperLateralWallGuard()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true);
            var sion = session.State.SionMap!;

            // 1. Find a tall wide flat-roofed Sion building (HalfX >= 7m, HalfZ >= 7m, height >= 10m)
            SionBuildingAabb? flatRoofBldg = null;
            for (int i = 0; i < sion.Buildings.Count; i++)
            {
                var b = sion.Buildings[i];
                if (b.Class == "Gebaeude Einzelhaus" &&
                    b.HalfX >= 7f && b.HalfZ >= 7f &&
                    (b.RoofY - b.GroundY) >= 10f &&
                    MathF.Abs(b.CenterX) < 800f && MathF.Abs(b.CenterZ) < 800f)
                {
                    var sample = session.QueryDropSurface(b.CenterX, b.CenterZ, 1.65f, b.RoofY + 20f);
                    if (sample.IsBuildingRoof && sample.IsFlatRoofValid)
                    {
                        flatRoofBldg = b;
                        break;
                    }
                }
            }
            Assert.NotNull(flatRoofBldg);
            var fr = flatRoofBldg!.Value;

            // Land human player pod on that flat roof and verify driving on roof works!
            var player = session.State.Contenders[0];
            var roofPod = session.State.OrbitalDrop.LaunchContenderPod(
                player, 0, fr.CenterX, fr.CenterZ, 0f, session.QueryDropSurface, isRespawn: false);
            roofPod.AllowFlatRoofLanding = true;

            for (int t = 0; t < 2000 && !player.IsGroundedActive; t++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, player.X, player.Z + 20f, false, false, false));
                session.Step();
            }

            Assert.True(player.IsGroundedActive);
            Assert.True(player.TouchdownOnRoof);
            float terrainUnder = session.State.Terrain.SampleHeight(player.X, player.Z);
            Assert.True(player.Y > terrainUnder + 6f, $"Expected player seated on roof above terrain ({player.Y:F2} > {terrainUnder + 6f:F2})");

            // Drive forward slightly on roof -> stays supported on roof (doesn't fall through roof)
            float yStartOnRoof = player.Y;
            for (int t = 0; t < 20; t++)
            {
                session.SetHumanInput(0, new PlayerInput(0.4f, 0f, player.X, player.Z + 20f, false, false, false));
                session.Step();
            }
            Assert.True(player.Y >= yStartOnRoof - 0.6f, $"Player sank through flat Sion roof: {yStartOnRoof:F2} -> {player.Y:F2}");

            // 2. Lateral Building Wall Guard: steer straight into a tall Sion building face at mid-height
            SionBuildingAabb? tallBldg = null;
            for (int i = 0; i < sion.Buildings.Count; i++)
            {
                var b = sion.Buildings[i];
                if ((b.RoofY - b.GroundY) >= 22f && MathF.Abs(b.CenterX) < 900f && MathF.Abs(b.CenterZ) < 900f)
                {
                    if (!sion.IsInsideAnyBuildingXz(b.CenterX, b.CenterZ - b.HalfZ - 12f, 3f))
                    {
                        tallBldg = b;
                        break;
                    }
                }
            }
            Assert.NotNull(tallBldg);
            var tb = tallBldg!.Value;

            var c2 = session.State.Contenders[2];
            c2.IsHuman = true;
            float wallStartX = tb.CenterX;
            float wallStartZ = tb.CenterZ - tb.HalfZ - 10f;
            var wallPod = session.State.OrbitalDrop.LaunchContenderPod(
                c2, 0, wallStartX, wallStartZ, 0f, session.QueryDropSurface, isRespawn: false);
            // Position pod below roof height (~mid-wall) with high speed straight into the building wall
            wallPod.Y = tb.GroundY + (tb.RoofY - tb.GroundY) * 0.5f + 45f;
            wallPod.VelY = -30f;

            for (int t = 0; t < 360 && !c2.IsGroundedActive; t++)
            {
                session.SetHumanInput(c2.Id, new PlayerInput(
                    Throttle: 1f,
                    Steer: 0f,
                    AimWorldX: tb.CenterX,
                    AimWorldZ: tb.CenterZ + 50f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false));
                session.Step();

                if (wallPod.Phase != OrbitalPodPhase.Popped && wallPod.Y < tb.RoofY - 1.0f)
                {
                    Assert.False(sion.IsInsideAnyBuildingXz(wallPod.X, wallPod.Z, 0f),
                        $"Pod clipped laterally inside tall building {tb.Id} at y={wallPod.Y:F1}m (roof={tb.RoofY:F1}m)");
                }
            }

            Assert.True(c2.IsGroundedActive, "Pod stalled against building wall");
            Assert.False(sion.IsInsideAnyBuildingXz(c2.X, c2.Z, 0f), "Pod ended inside tall building interior!");
            _output.WriteLine($"Wall guard verified against {tb.Id} (height={tb.RoofY - tb.GroundY:F1}m): landed outside at ({c2.X:F1}, {c2.Z:F1})");
        }

        [Fact]
        public void Wave1To3Respawns_AndFinalRingCutoff_CompletesMatchCleanly()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Desert, slot0Human: true);
            var state = session.State;
            var player = state.Contenders[0];

            // Step until Wave 0 contenders touch down (~15s on Desert)
            for (int t = 0; t < 1200 && !state.Contenders.All(c => c.IsGroundedActive); t++)
            {
                session.Step();
            }
            Assert.All(state.Contenders, c => Assert.True(c.IsGroundedActive));

            // 1. Kill 11 AIs at t = 20s -> must enter WaitingForRespawnWave and match stays Active!
            while (state.Time < 20f)
            {
                session.Step();
            }
            for (int i = 1; i < state.Contenders.Count; i++)
            {
                session.ForceEliminateContender(i);
            }
            MatchRules.UpdateMatchOutcome(state);
            Assert.Equal(MatchPhase.Active, state.Phase);
            for (int i = 1; i < state.Contenders.Count; i++)
            {
                Assert.Equal(ContenderLifecycle.WaitingForRespawnWave, state.Contenders[i].Lifecycle);
                Assert.True(state.Contenders[i].WaitingForRespawn);
            }

            // 2. Step past Wave 1 (t = 85s) + drop time -> all 11 AIs re-drop in stock Jackals with RespawnsRemaining == 0!
            while (state.Time < 85.5f)
            {
                session.Step();
            }
            Assert.Equal(1, state.OrbitalDrop.CurrentWaveIndex);
            for (int i = 1; i < state.Contenders.Count; i++)
            {
                Assert.Equal(ContenderLifecycle.Deploying, state.Contenders[i].Lifecycle);
                Assert.Equal(0, state.Contenders[i].RespawnsRemaining);
                Assert.Equal(Catalog.Jackal.Id, state.Contenders[i].Grid.Spec.Id);
            }
            for (int t = 0; t < 1200; t++)
            {
                session.Step();
                if (state.Contenders.All(c => c.IsGroundedActive)) break;
            }
            Assert.All(state.Contenders, c => Assert.True(c.IsGroundedActive));

            // 3. Kill Player before Wave 2 (t = 130s) -> match MUST stay Active (Player.WaitingForRespawn == true)
            while (state.Time < 130f)
            {
                session.Step();
            }
            session.ForceEliminateContender(0);
            MatchRules.UpdateMatchOutcome(state);

            Assert.Equal(MatchPhase.Active, state.Phase);
            Assert.True(player.WaitingForRespawn);

            // Step past Wave 2 (t = 165s) -> Player re-drops in stock Jackal (RespawnsRemaining == 0), RespawnCutoffReached == true!
            while (state.Time < 165.5f)
            {
                session.Step();
            }
            Assert.Equal(2, state.OrbitalDrop.CurrentWaveIndex);
            Assert.True(state.OrbitalDrop.RespawnCutoffReached);
            Assert.Equal(ContenderLifecycle.Deploying, player.Lifecycle);
            Assert.Equal(0, player.RespawnsRemaining);

            // 4. Kill an AI at t = 168.1s (after Wave 2 cutoff) -> immediately Eliminated (never WaitingForRespawnWave)!
            while (state.Time < 168.1f)
            {
                session.Step();
            }
            var aiLate = state.Contenders[1];
            session.ForceEliminateContender(1);
            Assert.Equal(ContenderLifecycle.Eliminated, aiLate.Lifecycle);

            // Kill all remaining rivals after cutoff -> MatchPhase becomes Completed, WinnerContenderId == 0!
            for (int i = 2; i < state.Contenders.Count; i++)
            {
                session.ForceEliminateContender(i);
            }
            MatchRules.UpdateMatchOutcome(state);
            Assert.Equal(MatchPhase.Completed, state.Phase);
            Assert.Equal(0, state.WinnerContenderId);

            // 5. Verify SetContenderPose mid-drop cleanly cancels active pod
            using var midDropSession = new ArenaSession(seed: 77, ArenaMapKind.Desert, slot0Human: true);
            Assert.True(midDropSession.State.Contenders[0].IsInDropPod);
            midDropSession.SetContenderPose(0, 15f, -20f, 0.5f);
            Assert.True(midDropSession.State.Contenders[0].IsGroundedActive);
            Assert.Null(midDropSession.State.Contenders[0].ActivePodId);
            Assert.DoesNotContain(midDropSession.State.OrbitalDrop.ActivePods,
                p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == 0);
        }

        [Fact]
        public void NetworkSync_Wave0OrbitalPods_ReplicateUnder1152ByteUdpCap()
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, maxHumans: 12, autoRestartSec: 0);
            var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);

            using var client = new RemoteArenaSession(ep, host.LocalPeerId, "DropPilot");
            IClientArenaSession clientIface = client;

            int maxUdpBytes = 0;
            int latestPacketsSeen = 0;
            client.DebugInboundLatestDropFilter = payload =>
            {
                maxUdpBytes = Math.Max(maxUdpBytes, payload.Length);
                latestPacketsSeen++;
                return false;
            };

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
            while (DateTimeOffset.UtcNow < deadline && !client.IsJoined)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                Thread.Sleep(2);
            }
            Assert.True(client.IsJoined);
            Assert.True(clientIface.LocalContender.IsInDropPod);
            Assert.True(clientIface.ActivePods.Count >= 12,
                $"Expected active Wave 0 pods on RemoteArenaSession join, got {clientIface.ActivePods.Count}");

            // Step through full Wave 0 orbital drop (~15s = 900 ticks) with steering input
            var simEvents = new List<ISimEvent>();
            for (int t = 0; t < 1100; t++)
            {
                nowMs += 16;
                clientIface.SubmitLocalInput(new PlayerInput(
                    Throttle: 0.7f,
                    Steer: 0f,
                    AimWorldX: clientIface.LocalContender.X,
                    AimWorldZ: clientIface.LocalContender.Z + 50f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false), isPhysicsTick: true);
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                clientIface.DrainSimEvents(simEvents);
                if (clientIface.LocalContender.IsGroundedActive &&
                    host.Session.State.Contenders[clientIface.LocalContenderId].IsGroundedActive)
                {
                    break;
                }
            }

            Assert.True(latestPacketsSeen > 10);
            Assert.True(maxUdpBytes > 0 && maxUdpBytes <= SnapshotCodec.MaxLatestDatagramBytes,
                $"UDP latest datagram exceeded {SnapshotCodec.MaxLatestDatagramBytes}B cap: max={maxUdpBytes}B");
            Assert.True(clientIface.LocalContender.IsGroundedActive,
                $"Expected RemoteArenaSession LocalContender grounded after drop, lifecycle={clientIface.LocalContender.Lifecycle}");
            Assert.Contains(simEvents, e => e is DropPodEvent dpe && dpe.Kind == (byte)DropPodEventKind.PodTouchdownBlowPetals && dpe.ContenderId == clientIface.LocalContenderId);

            _output.WriteLine($"Network orbital drop: maxUdpBytes={maxUdpBytes}B (cap {SnapshotCodec.MaxLatestDatagramBytes}B), packets={latestPacketsSeen}, podEvents={simEvents.OfType<DropPodEvent>().Count()}");
        }

        [Fact]
        public void RemoteArenaSession_Wave0Pods_AdvanceSmoothlyAndZeroGhostPodsAfterTouchdown()
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion, maxHumans: 12, autoRestartSec: 0);
            var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);

            using var client = new RemoteArenaSession(ep, host.LocalPeerId, "SionDropPilot");
            IClientArenaSession clientIface = client;

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (DateTimeOffset.UtcNow < deadline && !client.IsJoined)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                Thread.Sleep(2);
            }
            Assert.True(client.IsJoined);
            Assert.True(clientIface.LocalContender.IsInDropPod);

            var initialLocalPod = clientIface.ActivePods.FirstOrDefault(
                p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == clientIface.LocalContenderId);
            var initialGearPod = clientIface.ActivePods.FirstOrDefault(p => p.PodKind != OrbitalPodKind.Contender);
            Assert.NotNull(initialLocalPod);
            Assert.NotNull(initialGearPod);

            float localY0 = initialLocalPod!.Y;
            float localAgl0 = initialLocalPod.LastAgl;
            int trackedGearId = initialGearPod!.PodId;
            float gearY0 = initialGearPod.Y;
            float gearAgl0 = initialGearPod.LastAgl;
            Assert.True(localAgl0 > 50f, $"Expected initialized local LastAgl > 50m, got {localAgl0:F2}");
            Assert.True(gearAgl0 > 50f, $"Expected initialized gear LastAgl > 50m, got {gearAgl0:F2}");

            // Step 60 ticks (1.0s) and verify BOTH local pod and replicated gear pods descend smoothly and update LastAgl
            for (int t = 0; t < 60; t++)
            {
                nowMs += 16;
                clientIface.SubmitLocalInput(new PlayerInput(
                    Throttle: 0.4f,
                    Steer: 0f,
                    AimWorldX: clientIface.LocalContender.X,
                    AimWorldZ: clientIface.LocalContender.Z + 50f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false), isPhysicsTick: true);
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                clientIface.BeginRenderFrame(ArenaSession.FixedDt, 1.0f);
            }

            var midLocalPod = clientIface.ActivePods.FirstOrDefault(
                p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == clientIface.LocalContenderId);
            var midGearPod = clientIface.ActivePods.FirstOrDefault(p => p.PodId == trackedGearId);
            Assert.NotNull(midLocalPod);
            Assert.NotNull(midGearPod);
            Assert.True(midLocalPod!.Y < localY0 - 15f, $"Local pod froze on client: {localY0:F2} -> {midLocalPod.Y:F2}");
            Assert.True(midLocalPod.LastAgl < localAgl0 - 15f && midLocalPod.LastAgl > 0f,
                $"Local pod LastAgl failed to update: {localAgl0:F2} -> {midLocalPod.LastAgl:F2}");
            Assert.True(midGearPod!.Y < gearY0 - 20f, $"Gear pod froze on client: {gearY0:F2} -> {midGearPod.Y:F2}");
            Assert.True(midGearPod.LastAgl < gearAgl0 - 20f && midGearPod.LastAgl > 0f,
                $"Gear pod LastAgl failed to update: {gearAgl0:F2} -> {midGearPod.LastAgl:F2}");

            // Step through remainder of Wave 0 + 30 settle ticks so all pods touch down across Sion PVS (~15s = 900 ticks)
            var simEvents = new List<ISimEvent>();
            for (int t = 0; t < 1900; t++)
            {
                nowMs += 16;
                clientIface.SubmitLocalInput(new PlayerInput(
                    Throttle: 0f,
                    Steer: 0f,
                    AimWorldX: clientIface.LocalContender.X,
                    AimWorldZ: clientIface.LocalContender.Z + 50f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false), isPhysicsTick: true);
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                clientIface.BeginRenderFrame(ArenaSession.FixedDt, 1.0f);
                clientIface.DrainSimEvents(simEvents);
            }

            Assert.True(clientIface.LocalContender.IsGroundedActive,
                $"Expected LocalContender grounded after Wave 0, lifecycle={clientIface.LocalContender.Lifecycle}");
            Assert.Empty(host.Session.State.OrbitalDrop.ActivePods);
            Assert.Empty(clientIface.ActivePods);
            _output.WriteLine($"Sion net Wave 0: local {localY0:F1}->{midLocalPod.Y:F1}, gear {gearY0:F1}->{midGearPod.Y:F1}, final ActivePods={clientIface.ActivePods.Count}");
        }

        [Fact]
        public void RemoteArenaSession_Wave1Respawn_ReplicatesResetJackalChassisToLocalClient()
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, maxHumans: 12, autoRestartSec: 0);
            var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);

            using var client = new RemoteArenaSession(ep, host.LocalPeerId, "RespawnPilot");
            IClientArenaSession clientIface = client;

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (DateTimeOffset.UtcNow < deadline && !client.IsJoined)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                Thread.Sleep(2);
            }
            Assert.True(client.IsJoined);
            int localId = clientIface.LocalContenderId;

            void PumpStep(int ticks)
            {
                var evs = new List<ISimEvent>();
                for (int t = 0; t < ticks; t++)
                {
                    nowMs += 16;
                    clientIface.SubmitLocalInput(new PlayerInput(
                        Throttle: 0f,
                        Steer: 0f,
                        AimWorldX: clientIface.LocalContender.X,
                        AimWorldZ: clientIface.LocalContender.Z + 50f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false), isPhysicsTick: true);
                    host.StepOnce(nowMs);
                    client.PumpNetwork(nowMs);
                    clientIface.BeginRenderFrame(ArenaSession.FixedDt, 1.0f);
                    clientIface.DrainSimEvents(evs);
                }
            }

            // 1. Land Wave 0
            for (int i = 0; i < 1100 && !clientIface.LocalContender.IsGroundedActive; i++)
            {
                PumpStep(1);
            }
            Assert.True(clientIface.LocalContender.IsGroundedActive);

            // 2. Swap local player to Paladin on server and replicate to client
            var serverLocal = host.Session.State.Contenders[localId];
            host.Session.State.SpawnChassisDrop(serverLocal.X, serverLocal.Z, Catalog.Paladin);
            Assert.True(host.Session.TrySwapNearbyChassis(localId));
            PumpStep(12);
            Assert.Equal(Catalog.Paladin.Id, clientIface.LocalContender.Grid.Spec.Id);

            // 3. Eliminate local player -> WaitingForRespawnWave
            host.Session.ForceEliminateContender(localId);
            PumpStep(12);
            Assert.Equal(ContenderLifecycle.WaitingForRespawnWave, clientIface.LocalContender.Lifecycle);

            // 4. Advance past Wave 1 (85.0s) -> server resets local player to Jackal (256/256) and launches Wave 1 pod
            host.Session.State.Time = 84.85f;
            PumpStep(30);

            Assert.Equal(ContenderLifecycle.Deploying, clientIface.LocalContender.Lifecycle);
            Assert.Equal(Catalog.Jackal.Id, clientIface.LocalContender.Grid.Spec.Id);
            Assert.Equal(256f, clientIface.LocalContender.Grid.MaxCoreHp);
            Assert.Equal(256f, clientIface.LocalContender.Grid.CoreHp);
            _output.WriteLine($"Wave 1 respawn replicated: chassis={clientIface.LocalContender.Grid.Spec.Id}, core={clientIface.LocalContender.Grid.CoreHp}/{clientIface.LocalContender.Grid.MaxCoreHp}");
        }

        [Fact]
        public void SionQueryDropSurface_1mOutsideBuildingWall_DoesNotReturnPhantomRoofAbovePod()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true);
            var sion = session.State.SionMap!;

            var alleySpots = new List<(SionBuildingAabb Bldg, float X, float Z)>();
            for (int i = 0; i < sion.Buildings.Count && alleySpots.Count < 10; i++)
            {
                var b = sion.Buildings[i];
                if ((b.RoofY - b.GroundY) < 8f || MathF.Abs(b.CenterX) > 1000f || MathF.Abs(b.CenterZ) > 1000f)
                {
                    continue;
                }
                float px = b.CenterX;
                float pz = b.CenterZ - b.HalfZ - 1.0f;
                if (!sion.IsInsideAnyBuildingXz(px, pz, 0f))
                {
                    alleySpots.Add((b, px, pz));
                }
            }
            Assert.Equal(10, alleySpots.Count);

            for (int i = 0; i < alleySpots.Count; i++)
            {
                var (b, px, pz) = alleySpots[i];
                float terrainY = session.State.Terrain.SampleHeight(px, pz);
                float midWallY = terrainY + (b.RoofY - terrainY) * 0.5f;

                var simSample = session.QueryDropSurface(px, pz, OrbitalPodPreset.GetContender(ArenaMapKind.Sion).PodFootRadius, midWallY + 1.0f);
                var coreSample = session.State.DefaultDropSurfaceQuery(px, pz, OrbitalPodPreset.GetContender(ArenaMapKind.Sion).PodFootRadius, midWallY + 1.0f);

                Assert.False(simSample.IsBuildingRoof, $"Point {i} 1.0m outside {b.Id} returned IsBuildingRoof=true!");
                Assert.True(simSample.SurfaceY <= midWallY,
                    $"Point {i} 1.0m outside {b.Id}: QueryDropSurface returned phantom SurfaceY={simSample.SurfaceY:F2} > midWallY={midWallY:F2} (roof={b.RoofY:F2})");
                Assert.False(coreSample.IsBuildingRoof);
                Assert.True(coreSample.SurfaceY <= midWallY,
                    $"Point {i} 1.0m outside {b.Id}: DefaultDropSurfaceQuery returned phantom SurfaceY={coreSample.SurfaceY:F2} > midWallY={midWallY:F2}");

                // Verify a descending pod 1.0m outside the wall does NOT mid-air instant-pop at 33.67 m/s
                var pod = new OrbitalPod
                {
                    PodId = 9000 + i,
                    PodKind = OrbitalPodKind.Contender,
                    MapKind = ArenaMapKind.Sion,
                    Phase = OrbitalPodPhase.Freefall,
                    X = px,
                    Y = midWallY + 18f,
                    Z = pz,
                    VelY = -33.67f,
                    AllowFlatRoofLanding = true
                };
                bool touched = false;
                for (int t = 0; t < 360; t++)
                {
                    if (OrbitalDropKinematics.StepPod(
                        pod,
                        ArenaSession.FixedDt,
                        session.State.Terrain,
                        session.QueryDropSurface,
                        session.State.FindClearDropPoint,
                        out _,
                        out _))
                    {
                        touched = true;
                        break;
                    }
                }
                Assert.True(touched, $"Pod {i} outside {b.Id} failed to land");
                float finalTerrain = session.State.Terrain.SampleHeight(pod.X, pod.Z);
                Assert.True(pod.Y <= finalTerrain + 0.5f,
                    $"Pod {i} outside {b.Id} popped in mid-air at Y={pod.Y:F2} vs terrain={finalTerrain:F2}");
                Assert.InRange(pod.TouchdownSpeed, 0.5f, 2.99f);
            }
        }

        [Fact]
        public void SionRoofEdgeAndSteppedRoof_HorizontalSteering_AlwaysLandsUnder3MsWithoutWarp()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true);
            var sion = session.State.SionMap!;

            // 1. Test horizontal entry onto flat Sion roofs (including sion_0146, sion_0665) at 1..3m above roof edge during RetroBurn
            var targetRoofs = new List<SionBuildingAabb>();
            foreach (var targetId in new[] { "sion_0146", "sion_0665" })
            {
                var found = sion.Buildings.FirstOrDefault(b => b.Id == targetId);
                Assert.Equal(targetId, found.Id);
                targetRoofs.Add(found);
            }

            foreach (var b in targetRoofs)
            {
                // Find a clear approach side 1.0m outside the building AABB and sample actual roof height inside the edge
                float probeInX = b.CenterX;
                float probeInZ = b.CenterZ - b.HalfZ + 4.0f;
                var roofSample = session.QueryDropSurface(probeInX, probeInZ, 1.65f, b.RoofY + 20f);
                float edgeRoofY = roofSample.IsBuildingRoof ? roofSample.SurfaceY : b.RoofY;

                float startX = b.CenterX;
                float startZ = b.CenterZ - b.HalfZ - 0.8f;
                if (sion.IsInsideAnyBuildingXz(startX, startZ, 0f)) continue;

                foreach (float hAboveEdge in new[] { 1.0f, 2.0f, 3.0f })
                {
                    foreach (float vyDown in new[] { 12f, 22f, 35f })
                    {
                        var pod = new OrbitalPod
                        {
                            PodId = 9100,
                            PodKind = OrbitalPodKind.Contender,
                            MapKind = ArenaMapKind.Sion,
                            Phase = OrbitalPodPhase.RetroBurn,
                            AllowFlatRoofLanding = true,
                            X = startX,
                            Y = edgeRoofY + hAboveEdge,
                            Z = startZ,
                            VelX = 0f,
                            VelY = -vyDown,
                            VelZ = 18f
                        };

                        bool landed = false;
                        float maxStepDeltaY = 0f;
                        for (int t = 0; t < 360; t++)
                        {
                            float prevY = pod.Y;
                            bool touched = OrbitalDropKinematics.StepPod(
                                pod,
                                ArenaSession.FixedDt,
                                session.State.Terrain,
                                session.QueryDropSurface,
                                session.State.FindClearDropPoint,
                                out _,
                                out _);
                            maxStepDeltaY = MathF.Max(maxStepDeltaY, MathF.Abs(pod.Y - prevY));
                            if (touched)
                            {
                                landed = true;
                                break;
                            }
                        }

                        Assert.True(landed, $"Pod near {b.Id} (h={hAboveEdge}m, vy={vyDown}) failed to land");
                        Assert.InRange(pod.TouchdownSpeed, 0.5f, 2.99f);
                        Assert.True(maxStepDeltaY <= 2.0f,
                            $"Pod near {b.Id} (h={hAboveEdge}m, vy={vyDown}) warped vertically by {maxStepDeltaY:F2}m");
                    }
                }
            }

            // 2. Test AllowFlatRoofLanding = false near stepped Old Town roofs -> never warps > 2m and always < 3.0 m/s
            int steppedTested = 0;
            for (int i = 0; i < sion.Buildings.Count && steppedTested < 12; i++)
            {
                var b = sion.Buildings[(i * 53) % sion.Buildings.Count];
                if ((b.RoofY - b.GroundY) < 10f || MathF.Abs(b.CenterX) > 900f || MathF.Abs(b.CenterZ) > 900f)
                {
                    continue;
                }
                float startX = b.CenterX;
                float startZ = b.CenterZ - b.HalfZ - 1.2f;
                if (sion.IsInsideAnyBuildingXz(startX, startZ, 0f)) continue;

                foreach (float startOffset in new[] { 2.0f, 18.0f, 55.0f })
                {
                    var pod = new OrbitalPod
                    {
                        PodId = 9200 + steppedTested,
                        PodKind = OrbitalPodKind.Contender,
                        MapKind = ArenaMapKind.Sion,
                        Phase = startOffset < 10f ? OrbitalPodPhase.RetroBurn : OrbitalPodPhase.Freefall,
                        AllowFlatRoofLanding = false,
                        X = startX,
                        Y = b.RoofY + startOffset,
                        Z = startZ,
                        VelX = 0f,
                        VelY = -28f,
                        VelZ = 16f,
                        LookForwardX = 0f,
                        LookForwardZ = 1f,
                        SteerForwardCmd = 1f
                    };

                    bool landed = false;
                    float maxStepDeltaY = 0f;
                    for (int t = 0; t < 480; t++)
                    {
                        float prevY = pod.Y;
                        bool touched = OrbitalDropKinematics.StepPod(
                            pod,
                            ArenaSession.FixedDt,
                            session.State.Terrain,
                            session.QueryDropSurface,
                            session.State.FindClearDropPoint,
                            out _,
                            out var touchSample);
                        maxStepDeltaY = MathF.Max(maxStepDeltaY, MathF.Abs(pod.Y - prevY));
                        if (touched)
                        {
                            landed = true;
                            Assert.False(touchSample.IsBuildingRoof, $"AllowFlatRoofLanding=false pod landed on roof of {b.Id}");
                            Assert.False(touchSample.IsInsideSolidBuilding, $"Pod touched down inside solid building {b.Id}");
                            var skyProbe = session.QueryDropSurface(pod.X, pod.Z, 0f, b.RoofY + 60f);
                            Assert.False(skyProbe.IsBuildingRoof || skyProbe.IsInsideSolidBuilding,
                                $"Pod landed inside/under solid geometry of {b.Id} (skySurf={skyProbe.SurfaceY:F2}, podY={pod.Y:F2})");
                            break;
                        }
                    }

                    Assert.True(landed, $"AllowFlatRoofLanding=false pod near {b.Id} failed to land");
                    Assert.InRange(pod.TouchdownSpeed, 0.5f, 2.99f);
                    Assert.True(maxStepDeltaY <= 2.0f,
                        $"AllowFlatRoofLanding=false pod near {b.Id} (offset={startOffset}m) warped by {maxStepDeltaY:F2}m");
                }
                steppedTested++;
            }
            Assert.Equal(12, steppedTested);
        }

        [Fact]
        public void Sion410mDrop_SteeringIntoTallWallAndSteepTerrain_NeverBreachesWallOrIgnitesStratosphericRetro()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true);
            var sion = session.State.SionMap!;
            var tall = sion.Buildings.First(b => b.Id == "sion_1365");
            Assert.True((tall.RoofY - tall.GroundY) > 60f, $"Expected sion_1365 H>60m, got {tall.RoofY - tall.GroundY:F1}m");

            // 1. 410m AGL human drop outside sion_1365 steering straight toward sion_1365 center, plus low wall-approach & roof-edge sweeps
            var sionPreset = OrbitalPodPreset.GetContender(ArenaMapKind.Sion);
            var approachStarts = new (float X, float Z, float StartAgl, float Vy0)[]
            {
                (tall.CenterX, tall.CenterZ - tall.HalfZ - 18f, 410f, sionPreset.InitialVelY),
                (tall.CenterX - tall.HalfX - 18f, tall.CenterZ, 410f, sionPreset.InitialVelY),
                (tall.CenterX, tall.CenterZ + tall.HalfZ + 4.5f, 35f, -35f),
                (tall.CenterX + tall.HalfX + 1.2f, tall.CenterZ, tall.RoofY - session.State.Terrain.SampleHeight(tall.CenterX + tall.HalfX + 1.2f, tall.CenterZ) + 2.0f, -22f),
            };

            for (int c = 0; c < approachStarts.Length; c++)
            {
                var (sx, sz, agl0, vy0) = approachStarts[c];
                float terrain0 = session.State.Terrain.SampleHeight(sx, sz);
                float dx = tall.CenterX - sx;
                float dz = tall.CenterZ - sz;
                float len = MathF.Sqrt(dx * dx + dz * dz);
                float dirX = dx / len;
                float dirZ = dz / len;

                var pod = new OrbitalPod
                {
                    PodId = 9500 + c,
                    PodKind = OrbitalPodKind.Contender,
                    MapKind = ArenaMapKind.Sion,
                    Phase = OrbitalPodPhase.Freefall,
                    AllowFlatRoofLanding = true,
                    X = sx,
                    Y = terrain0 + agl0,
                    Z = sz,
                    VelY = vy0,
                    LookForwardX = dirX,
                    LookForwardZ = dirZ,
                    SteerForwardCmd = 1f,
                    Yaw = MathF.Atan2(dirX, dirZ)
                };

                bool landed = false;
                float maxStepDeltaY = 0f;
                for (int t = 0; t < 720; t++)
                {
                    float prevY = pod.Y;
                    bool touched = OrbitalDropKinematics.StepPod(
                        pod,
                        ArenaSession.FixedDt,
                        session.State.Terrain,
                        session.QueryDropSurface,
                        session.State.FindClearDropPoint,
                        out bool retroStarted,
                        out _);
                    maxStepDeltaY = MathF.Max(maxStepDeltaY, MathF.Abs(pod.Y - prevY));

                    if (retroStarted)
                    {
                        float surfY = session.QueryDropSurface(pod.X, pod.Z, sionPreset.PodFootRadius, pod.Y + 1.0f).SurfaceY;
                        float startAgl = pod.Y - MathF.Max(session.State.Terrain.SampleHeight(pod.X, pod.Z), surfY);
                        Assert.True(startAgl <= 160f, $"Case {c}: RetroBurn ignited in stratosphere at {startAgl:F1}m AGL");
                    }

                    var wallSurf = session.QueryDropSurface(pod.X, pod.Z, 0.15f, 400f);
                    if (wallSurf.IsBuildingRoof)
                    {
                        Assert.True(pod.Y >= wallSurf.SurfaceY - 0.1f,
                            $"Case {c} tick {t}: pod breached wall/roof of {tall.Id} at Y={pod.Y:F2} < SurfaceY={wallSurf.SurfaceY:F2}");
                    }

                    if (touched)
                    {
                        landed = true;
                        break;
                    }
                }

                Assert.True(landed, $"Case {c} pod near sion_1365 failed to land");
                Assert.True(pod.FlightTime <= 10.5f, $"Case {c} exceeded 10.5s flight time: {pod.FlightTime:F2}s");
                Assert.True(maxStepDeltaY <= 2.0f, $"Case {c} had vertical teleport step {maxStepDeltaY:F2}m");
                Assert.InRange(pod.TouchdownSpeed, 0.5f, 2.99f);
            }

            // 2. Full Sion Wave 0 drop steering human toward sion_1365 + steep Sion terrain checks across all 12 contenders
            var maxBurnStartAgl = new Dictionary<int, float>();
            for (int t = 0; t < 2200; t++)
            {
                var p0 = session.State.Contenders[0];
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 1f,
                    Steer: 0f,
                    AimWorldX: tall.CenterX,
                    AimWorldZ: tall.CenterZ,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false));
                session.Step();

                foreach (var pod in session.State.OrbitalDrop.ActivePods)
                {
                    if (pod.Y <= 170f && session.State.IsSolidBuildingAtXz(pod.X, pod.Z, 0f))
                    {
                        var podSurf = session.QueryDropSurface(pod.X, pod.Z, 0.15f, 400f);
                        if (podSurf.IsBuildingRoof)
                        {
                            Assert.True(pod.Y >= podSurf.SurfaceY - 0.1f,
                                $"Wave 0 pod {pod.PodId} breached building wall/roof at Y={pod.Y:F2} < SurfaceY={podSurf.SurfaceY:F2}");
                        }
                    }
                    if (pod.Phase == OrbitalPodPhase.RetroBurn && !maxBurnStartAgl.ContainsKey(pod.PodId))
                    {
                        maxBurnStartAgl[pod.PodId] = pod.LastAgl;
                        Assert.True(pod.LastAgl <= 160f, $"Wave 0 pod {pod.PodId} ignited RetroBurn at {pod.LastAgl:F1}m AGL");
                    }
                    Assert.True(pod.FlightTime <= 20.0f, $"Wave 0 pod {pod.PodId} exceeded 20.0s flight time: {pod.FlightTime:F2}s");
                }

                if (session.State.OrbitalDrop.ActivePods.Count == 0 && p0.IsGroundedActive)
                {
                    break;
                }
            }

            Assert.Empty(session.State.OrbitalDrop.ActivePods);
            Assert.True(session.State.Contenders[0].IsGroundedActive);
        }

        [Fact]
        public void RemoteArenaSession_RivalEntersPvsMidDrop_BecomesVisibleWithActivePod()
        {
            using var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Sion, maxHumans: 12, autoRestartSec: 0);
            var ep = new IPEndPoint(IPAddress.Loopback, host.BoundPort);

            using var client = new RemoteArenaSession(ep, host.LocalPeerId, "PvsObserver");
            IClientArenaSession clientIface = client;

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
            while (DateTimeOffset.UtcNow < deadline && !client.IsJoined)
            {
                nowMs += 16;
                host.StepOnce(nowMs);
                client.PumpNetwork(nowMs);
                Thread.Sleep(2);
            }
            Assert.True(client.IsJoined);
            int localId = clientIface.LocalContenderId;
            int rivalId = localId == 0 ? 1 : 0;

            void PumpStep(int ticks)
            {
                var evs = new List<ISimEvent>();
                for (int t = 0; t < ticks; t++)
                {
                    nowMs += 16;
                    clientIface.SubmitLocalInput(new PlayerInput(
                        Throttle: 0f,
                        Steer: 0f,
                        AimWorldX: clientIface.LocalContender.X,
                        AimWorldZ: clientIface.LocalContender.Z + 50f,
                        Fire: false,
                        InteractPickup: false,
                        Brake: false), isPhysicsTick: true);
                    host.StepOnce(nowMs);
                    client.PumpNetwork(nowMs);
                    clientIface.BeginRenderFrame(ArenaSession.FixedDt, 1.0f);
                    clientIface.DrainSimEvents(evs);
                }
            }

            // Land Wave 0 immediately and place observer far away from rival's Wave 1 drop
            host.Session.State.OrbitalDrop.DeployAllPodsImmediately(host.Session.QueryDropSurface);
            PumpStep(5);
            Assert.True(clientIface.LocalContender.IsGroundedActive);

            // Eliminate rival -> WaitingForRespawnWave, then move observer to a street spot occluded from rival's Wave 1 drop
            host.Session.ForceEliminateContender(rivalId);
            float approxSafeR = MathF.Max(65f, host.Session.State.Spectators.SafeRadius * 0.68f);
            float approxWave1R = MathF.Min(approxSafeR * 0.72f, MathF.Max(80f, approxSafeR * 0.48f));
            var (approxRivX, approxRivZ) = host.Session.State.FindClearDropPoint(MathF.Cos(0.9f) * approxWave1R, MathF.Sin(0.9f) * approxWave1R, 4.0f);
            float approxRivY = host.Session.State.Terrain.SampleHeight(approxRivX, approxRivZ) + OrbitalPodPreset.GetContender(ArenaMapKind.Sion).StartAltAgl;
            var obsSpecInit = host.Session.State.Contenders[localId].Grid.Spec;
            float occlX = -900f, occlZ = -900f;
            bool foundOccluded = false;
            foreach (var b in host.Session.State.SionMap!.Buildings)
            {
                if ((b.RoofY - b.GroundY) < 40f) continue;
                foreach (var (ox, oz) in new[]
                {
                    (b.CenterX - b.HalfX - 4.0f, b.CenterZ),
                    (b.CenterX + b.HalfX + 4.0f, b.CenterZ),
                    (b.CenterX, b.CenterZ - b.HalfZ - 4.0f),
                    (b.CenterX, b.CenterZ + b.HalfZ + 4.0f)
                })
                {
                    if (host.Session.State.IsSolidBuildingAtXz(ox, oz, 2.5f)) continue;
                    float gY = host.Session.State.Terrain.SampleHeight(ox, oz) + MatchRules.GetRideHeight(obsSpecInit) + (obsSpecInit.IsWalker ? 0.02f : 0.15f);
                    float eY = MatchRules.GetObserverEyeY(gY, obsSpecInit);
                    if (!host.Session.HasLineOfSight(ox, eY + 1.0f, oz, approxRivX, approxRivY, approxRivZ) &&
                        !host.Session.HasLineOfSight(ox, eY, oz, approxRivX, approxRivY, approxRivZ))
                    {
                        occlX = ox;
                        occlZ = oz;
                        foundOccluded = true;
                        break;
                    }
                }
                if (foundOccluded) break;
            }
            Assert.True(foundOccluded, "Expected a clear street spot occluded from Wave 1 drop");
            host.Session.State.Contenders[localId].HasTouchdownPose = false;
            host.Session.SetContenderPose(localId, occlX, occlZ, 0f);
            PumpStep(5);

            // Trigger Wave 1 (85.0s) so rival launches its drop pod out of observer PVS
            host.Session.State.Time = 84.9f;
            for (int i = 0; i < 20 && host.Session.State.Contenders[rivalId].Lifecycle != ContenderLifecycle.Deploying; i++)
            {
                PumpStep(1);
            }
            Assert.Equal(ContenderLifecycle.Deploying, host.Session.State.Contenders[rivalId].Lifecycle);
            PumpStep(5);

            var rivalPod = host.Session.State.OrbitalDrop.ActivePods.FirstOrDefault(
                p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == rivalId);
            Assert.NotNull(rivalPod);
            Assert.False(host.Session.IsEntityInPeerPvs(localId, true, rivalId), "Rival should start out of observer PVS");
            Assert.False(clientIface.IsContenderVisible(rivalId), "Rival should not be visible on client before entering PVS");

            // Move observer near rival's pod at an unobstructed point with clear LOS across its descent window, then step 15 ticks
            float obsX = rivalPod!.X + 18f;
            float obsZ = rivalPod.Z;
            bool foundClear = false;
            var obsSpec = host.Session.State.Contenders[localId].Grid.Spec;
            float[] radii = { 12f, 18f, 24f, 32f, 44f };
            for (int r = 0; r < radii.Length && !foundClear; r++)
            {
                for (int a = 0; a < 16; a++)
                {
                    float ang = a * (MathF.Tau / 16f);
                    float cx = rivalPod.X + MathF.Cos(ang) * radii[r];
                    float cz = rivalPod.Z + MathF.Sin(ang) * radii[r];
                    if (host.Session.State.IsSolidBuildingAtXz(cx, cz, 2.5f))
                    {
                        continue;
                    }
                    float obsGroundY = host.Session.State.Terrain.SampleHeight(cx, cz) + MatchRules.GetRideHeight(obsSpec) + (obsSpec.IsWalker ? 0.02f : 0.15f);
                    float eyeY = MatchRules.GetObserverEyeY(obsGroundY, obsSpec);
                    if (host.Session.HasLineOfSight(cx, eyeY + 1.0f, cz, rivalPod.X, rivalPod.Y + 2.0f, rivalPod.Z) &&
                        host.Session.HasLineOfSight(cx, eyeY + 1.0f, cz, rivalPod.X, MathF.Max(eyeY + 10f, rivalPod.Y - 25f), rivalPod.Z))
                    {
                        obsX = cx;
                        obsZ = cz;
                        foundClear = true;
                        break;
                    }
                }
            }
            Assert.True(foundClear, "Expected an unobstructed street point with LOS to rival's mid-drop pod");
            host.Session.State.Contenders[localId].HasTouchdownPose = false;
            host.Session.SetContenderPose(localId, obsX, obsZ, 0f);
            PumpStep(15);

            Assert.True(clientIface.IsContenderVisible(rivalId), "Rival should become visible on client after entering PVS mid-drop");
            Assert.Contains(clientIface.ActivePods,
                p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == rivalId);
        }

        [Fact]
        public void Sion0005_LShapedCornerAndWallSteering_ZeroWallBreachesAndZeroTouchdownWarps()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true);
            var sion = session.State.SionMap!;
            var b = sion.Buildings.First(x => x.Id == "sion_0005");

            // Find an open-sky AABB corner inside sion_0005 (IsInsideAnyBuildingXz == true, no solid roof overhead)
            // and a solid-roof interior target inside sion_0005 to steer toward.
            float? openCornerX = null, openCornerZ = null;
            float? solidTargetX = null, solidTargetZ = null;
            float solidTargetRoofY = b.RoofY;
            for (float z = b.CenterZ - b.HalfZ + 1.5f; z <= b.CenterZ + b.HalfZ - 1.5f; z += 2.0f)
            {
                for (float x = b.CenterX - b.HalfX + 1.5f; x <= b.CenterX + b.HalfX - 1.5f; x += 2.0f)
                {
                    var sky = session.QueryDropSurface(x, z, 0f, b.RoofY + 50f);
                    if (!sky.IsBuildingRoof)
                    {
                        openCornerX ??= x;
                        openCornerZ ??= z;
                    }
                    else if (solidTargetX is null && sky.SurfaceY > session.State.Terrain.SampleHeight(x, z) + 2f)
                    {
                        solidTargetX = x;
                        solidTargetZ = z;
                        solidTargetRoofY = sky.SurfaceY;
                    }
                }
            }

            Assert.True(solidTargetX.HasValue, "Expected solid roof interior point on sion_0005");
            float tx = solidTargetX!.Value;
            float tz = solidTargetZ!.Value;

            var startPoints = new List<(string Label, float X, float Z)>();
            if (openCornerX.HasValue)
            {
                startPoints.Add(("L-corner", openCornerX.Value, openCornerZ!.Value));
            }
            foreach (float offset in new[] { 1.2f, 5.0f, 18.0f, 35.0f })
            {
                startPoints.Add(($"+{offset:F1}m_W", b.CenterX - b.HalfX - offset, tx != b.CenterX ? tz : b.CenterZ));
                startPoints.Add(($"+{offset:F1}m_S", tx, b.CenterZ - b.HalfZ - offset));
            }

            int totalCases = 0;
            int wallBreachFrames = 0;
            int touchdownWarps = 0;
            float maxHorizStep = 0f;
            float maxTouchdownStep = 0f;
            float maxTouchSpeed = 0f;

            foreach (bool allowFlat in new[] { false, true })
            {
                foreach (float startAgl in new[] { OrbitalPodPreset.GetContender(ArenaMapKind.Sion).StartAltAgl, 80f })
                {
                    foreach (var (label, sx, sz) in startPoints)
                    {
                        float terrain0 = session.State.Terrain.SampleHeight(sx, sz);
                        float dx = tx - sx;
                        float dz = tz - sz;
                        float len = MathF.Max(0.001f, MathF.Sqrt(dx * dx + dz * dz));
                        float dirX = dx / len;
                        float dirZ = dz / len;

                        var pod = new OrbitalPod
                        {
                            PodId = 9800 + totalCases,
                            PodKind = OrbitalPodKind.Contender,
                            MapKind = ArenaMapKind.Sion,
                            Phase = OrbitalPodPhase.Freefall,
                            AllowFlatRoofLanding = allowFlat,
                            X = sx,
                            Y = terrain0 + startAgl,
                            Z = sz,
                            VelY = startAgl > 200f ? OrbitalPodPreset.GetContender(ArenaMapKind.Sion).InitialVelY : -28f,
                            LookForwardX = dirX,
                            LookForwardZ = dirZ,
                            SteerForwardCmd = 1f,
                            Yaw = MathF.Atan2(dirX, dirZ)
                        };

                        bool landed = false;
                        for (int t = 0; t < 2200; t++)
                        {
                            float prevX = pod.X;
                            float prevY = pod.Y;
                            float prevZ = pod.Z;

                            bool touched = OrbitalDropKinematics.StepPod(
                                pod,
                                ArenaSession.FixedDt,
                                session.State.Terrain,
                                session.QueryDropSurface,
                                session.State.FindClearDropPoint,
                                out _,
                                out _);

                            float horizStep = MathF.Sqrt((pod.X - prevX) * (pod.X - prevX) + (pod.Z - prevZ) * (pod.Z - prevZ));
                            maxHorizStep = MathF.Max(maxHorizStep, horizStep);

                            var skyProbe = session.QueryDropSurface(pod.X, pod.Z, 0f, solidTargetRoofY + 60f);
                            if (skyProbe.IsBuildingRoof && pod.Y < skyProbe.SurfaceY - 0.1f)
                            {
                                wallBreachFrames++;
                            }

                            if (touched)
                            {
                                float tdStep3D = MathF.Sqrt(
                                    (pod.X - prevX) * (pod.X - prevX) +
                                    (pod.Y - prevY) * (pod.Y - prevY) +
                                    (pod.Z - prevZ) * (pod.Z - prevZ));
                                maxTouchdownStep = MathF.Max(maxTouchdownStep, tdStep3D);
                                if (tdStep3D > 1.0f || horizStep > 3.00f)
                                {
                                    touchdownWarps++;
                                }
                                maxTouchSpeed = MathF.Max(maxTouchSpeed, pod.TouchdownSpeed);
                                landed = true;
                                break;
                            }
                        }

                        Assert.True(landed, $"sion_0005 case {label} (agl={startAgl}, flat={allowFlat}) failed to land");
                        totalCases++;
                    }
                }
            }

            _output.WriteLine(
                $"sion_0005 sweep: cases={totalCases}, hasLCorner={openCornerX.HasValue}, " +
                $"wallBreachFrames={wallBreachFrames}, touchdownWarps={touchdownWarps}, " +
                $"maxHorizStep={maxHorizStep:F3}m, maxTouchdownStep={maxTouchdownStep:F3}m, maxTouchSpeed={maxTouchSpeed:F2} m/s");

            Assert.Equal(0, wallBreachFrames);
            Assert.Equal(0, touchdownWarps);
            Assert.True(maxHorizStep <= 3.00f, $"Horizontal warp {maxHorizStep:F3}m > 3.00m/tick");
            Assert.True(maxTouchSpeed < 2.5f, $"Touchdown speed {maxTouchSpeed:F2} m/s >= 2.5 m/s");
        }

        [Fact]
        public void HoverSlam_CrossZoneDrop_SionAndDesert()
        {
            // Large synthetic flat terrain to measure unobstructed max-burn cross-zone horizontal glide
            var largeHeights = new float[17 * 17];
            var largeFlat = TerrainField.LoadHeightmap(sizeMeters: 10000f, gridRes: 17, largeHeights, minY: 0f, maxY: 0f, seed: 1);
            DropSurfaceSample FlatQuery(float x, float z, float footR, float refMaxY) =>
                new(0f, Vector3.UnitY, false, false, false, false);
            (float X, float Z) FlatClear(float x, float z, float pad) => (x, z);

            foreach (var (map, minGlideM, maxGlideM, minFlightS, maxFlightS) in new[]
            {
                (ArenaMapKind.Sion, 2100f, 2350f, 13.5f, 16.5f),
                (ArenaMapKind.Desert, 1020f, 1150f, 7.8f, 9.5f)
            })
            {
                var preset = OrbitalPodPreset.GetContender(map);
                var pod = new OrbitalPod
                {
                    PodId = 100 + (int)map,
                    PodKind = OrbitalPodKind.Contender,
                    MapKind = map,
                    Phase = OrbitalPodPhase.Freefall,
                    X = 0f,
                    Y = preset.StartAltAgl,
                    Z = 0f,
                    VelY = preset.InitialVelY,
                    LookForwardX = 0f,
                    LookForwardZ = 1f,
                    SteerForwardCmd = 1.0f,
                    Yaw = 0f
                };

                float burnStartAgl = -1f;
                bool touched = false;
                for (int t = 0; t < 2400; t++)
                {
                    if (OrbitalDropKinematics.StepPod(pod, ArenaSession.FixedDt, largeFlat, FlatQuery, FlatClear, out bool retroStarted, out _))
                    {
                        touched = true;
                        break;
                    }
                    if (retroStarted)
                    {
                        burnStartAgl = pod.Y;
                    }
                }

                Assert.True(touched, $"{map} cross-zone pod failed to touch down");
                Assert.InRange(pod.Z, minGlideM, maxGlideM);
                Assert.InRange(pod.FlightTime, minFlightS, maxFlightS);
                Assert.True(pod.TouchdownSpeed < 2.5f, $"{map} flat touchdown speed {pod.TouchdownSpeed:F2} >= 2.5 m/s");
                Assert.InRange(burnStartAgl, 8f, 160f);
                Assert.Equal(0f, pod.Y, precision: 3);
                _output.WriteLine($"{map} flat cross-zone: glide={pod.Z:F1}m, flight={pod.FlightTime:F2}s, retroAgl={burnStartAgl:F2}m, tdVel={pod.TouchdownSpeed:F2} m/s");
            }

            // +-30 deg slope hover-slam verification
            float slopeTan = MathF.Tan(30f * MathF.PI / 180f); // ~0.57735
            foreach (float sign in new[] { 1f, -1f })
            {
                const int res = 129;
                const float size = 8000f;
                var slopeHeights = new float[res * res];
                for (int gz = 0; gz < res; gz++)
                {
                    float wz = -size * 0.5f + (gz / (float)(res - 1)) * size;
                    float h = sign > 0f ? MathF.Max(0f, wz * slopeTan) : MathF.Max(0f, (1000f - wz) * slopeTan);
                    for (int gx = 0; gx < res; gx++)
                    {
                        slopeHeights[gz * res + gx] = h;
                    }
                }
                var slopeTerrain = TerrainField.LoadHeightmap(size, res, slopeHeights, 0f, 3000f, 2UL);
                DropSurfaceSample SlopeQuery(float x, float z, float footR, float refMaxY)
                {
                    float sy = slopeTerrain.SampleHeight(x, z);
                    var (nx, ny, nz) = slopeTerrain.SampleNormal(x, z);
                    return new DropSurfaceSample(sy, Vector3.Normalize(new Vector3(nx, ny, nz)), false, false, false, false);
                }

                var sionPreset = OrbitalPodPreset.GetContender(ArenaMapKind.Sion);
                float startZ = -400f;
                float startSurf = slopeTerrain.SampleHeight(0f, startZ);
                var pod = new OrbitalPod
                {
                    PodId = 300 + (sign > 0 ? 1 : 2),
                    PodKind = OrbitalPodKind.Contender,
                    MapKind = ArenaMapKind.Sion,
                    Phase = OrbitalPodPhase.Freefall,
                    X = 0f,
                    Y = startSurf + sionPreset.StartAltAgl,
                    Z = startZ,
                    VelY = sionPreset.InitialVelY,
                    LookForwardX = 0f,
                    LookForwardZ = 1f,
                    SteerForwardCmd = 1.0f,
                    Yaw = 0f
                };

                float burnStartAgl = -1f;
                bool touched = false;
                for (int t = 0; t < 3000; t++)
                {
                    if (OrbitalDropKinematics.StepPod(pod, ArenaSession.FixedDt, slopeTerrain, SlopeQuery, FlatClear, out bool retroStarted, out _))
                    {
                        touched = true;
                        break;
                    }
                    if (retroStarted)
                    {
                        burnStartAgl = pod.Y - slopeTerrain.SampleHeight(pod.X, pod.Z);
                    }
                }

                Assert.True(touched, $"Slope sign={sign} pod failed to touch down");
                Assert.True(pod.TouchdownSpeed < 2.5f, $"Slope sign={sign} touchdown speed {pod.TouchdownSpeed:F2} >= 2.5 m/s");
                Assert.InRange(burnStartAgl, 5f, 160f);
                float endTerrain = slopeTerrain.SampleHeight(pod.X, pod.Z);
                Assert.True(MathF.Abs(pod.Y - endTerrain) < 0.001f, $"Slope sign={sign} penetration/hover error {pod.Y - endTerrain:F5}m");
                _output.WriteLine($"Slope sign={sign:+#;-#}: flight={pod.FlightTime:F2}s, retroAgl={burnStartAgl:F2}m, tdVel={pod.TouchdownSpeed:F2} m/s");
            }
        }

        [Fact]
        public void SquadFormation_TrioDrop_ZeroPodOverlapAndFormationVisible()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, squadSize: 3);
            var state = session.State;
            Assert.Equal(3, state.SquadSize);

            // Verify 4 squads of 3; inter-squad anchors >= 220m apart, intra-squad pods >= 14m apart at launch
            var squadGroups = state.Contenders.GroupBy(c => c.SquadId).ToList();
            Assert.Equal(4, squadGroups.Count);
            foreach (var grp in squadGroups)
            {
                var members = grp.ToList();
                Assert.Equal(3, members.Count);
                for (int a = 0; a < members.Count; a++)
                {
                    for (int b = a + 1; b < members.Count; b++)
                    {
                        float d = MathF.Sqrt(
                            (members[a].X - members[b].X) * (members[a].X - members[b].X) +
                            (members[a].Z - members[b].Z) * (members[a].Z - members[b].Z));
                        Assert.True(d >= 14f, $"Same-squad launch separation too small: {d:F2}m");
                    }
                }
            }

            // Different squad leaders >= 200m apart (anchors >= 220m, leaders +8m fwd)
            for (int i = 0; i < squadGroups.Count; i++)
            {
                var li = state.GetSquadLeader(squadGroups[i].Key)!;
                for (int j = i + 1; j < squadGroups.Count; j++)
                {
                    var lj = state.GetSquadLeader(squadGroups[j].Key)!;
                    float d = MathF.Sqrt((li.X - lj.X) * (li.X - lj.X) + (li.Z - lj.Z) * (li.Z - lj.Z));
                    Assert.True(d >= 195f, $"Inter-squad separation too small: {d:F1}m");
                }
            }

            // Allied persistent PVS + zero false DetectedBy from allies
            Assert.True(session.IsEntityInPeerPvs(0, true, 1));
            Assert.True(session.IsEntityInPeerPvs(0, true, 2));
            Assert.Equal(0, state.GetOrCreateObserverState(0).DetectedByCount);

            // Step Wave 0 drop while player glides gently forward; track formation and touchdown separation
            for (int t = 0; t < 2200; t++)
            {
                var p0 = state.Contenders[0];
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 0.45f,
                    Steer: 0f,
                    AimWorldX: p0.X + MathF.Sin(p0.Yaw) * 100f,
                    AimWorldZ: p0.Z + MathF.Cos(p0.Yaw) * 100f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false));
                session.Step();

                if (state.Contenders.All(c => c.IsGroundedActive))
                {
                    break;
                }
            }

            Assert.All(state.Contenders, c => Assert.True(c.IsGroundedActive));

            // Wingmen (1, 2) landed >= 12m apart from player (0) and each other, with 0 penetration
            for (int a = 0; a < 3; a++)
            {
                AssertZeroChassisPenetration(state, state.Contenders[a]);
                for (int b = a + 1; b < 3; b++)
                {
                    float d = MathF.Sqrt(
                        (state.Contenders[a].X - state.Contenders[b].X) * (state.Contenders[a].X - state.Contenders[b].X) +
                        (state.Contenders[a].Z - state.Contenders[b].Z) * (state.Contenders[a].Z - state.Contenders[b].Z));
                    Assert.True(d >= 11.5f, $"Squadmates {a} & {b} landed too close: {d:F2}m");
                }
            }

            // Verify AI allies do not target allies and friendly fire does 0 damage
            var ally1 = state.Contenders[1];
            float allyHpBefore = ally1.Grid.CoreHp;
            session.SetContenderPose(0, 0f, 0f, 0f);
            session.SetContenderPose(1, 0f, 20f, MathF.PI);
            for (int t = 0; t < 30; t++)
            {
                session.SetHumanInput(0, new PlayerInput(0f, 0f, ally1.X, ally1.Z, Fire: true, InteractPickup: false, Brake: true));
                session.Step();
                Assert.False(ally1.AiTargetContenderId.HasValue && state.AreAllies(1, ally1.AiTargetContenderId.Value),
                    "AI wingman targeted an allied squadmate!");
            }
            Assert.Equal(allyHpBefore, ally1.Grid.CoreHp);

            // Advance past Wave 2 cutoff and eliminate all 9 non-Squad-0 contenders -> Squad 0 wins!
            state.Time = 250f;
            session.Step();
            Assert.True(state.OrbitalDrop.RespawnCutoffReached);
            for (int i = 3; i < state.Contenders.Count; i++)
            {
                session.ForceEliminateContender(i);
            }
            MatchRules.UpdateMatchOutcome(state);
            Assert.Equal(MatchPhase.Completed, state.Phase);
            Assert.Equal(0, state.WinnerContenderId);
        }

        [Fact]
        public void CorePvs_MaxDatagramCap_StrictlyUnder1152B()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Desert, skipInitialDrop: true, squadSize: 3);
            var local = state.Contenders[0];
            local.Grid.SwapChassis(Catalog.Bastion);

            var contenders = new List<NetContenderState>(12);
            var walkers = new List<NetWalkerEntry>(12);
            var specs = new List<NetSpectatorState>(10);

            for (int i = 0; i < 12; i++)
            {
                contenders.Add(new NetContenderState
                {
                    SlotId = (byte)i,
                    Alive = true,
                    IsHuman = i < 3,
                    Lifecycle = ContenderLifecycle.Active,
                    Pos = new Vector3(i * 12f, 3f, -i * 6f),
                    Rot = Quaternion.Identity,
                    Vel = Vector3.Zero,
                    CoreHpRatio = 1f
                });
                walkers.Add(new NetWalkerEntry
                {
                    IsContender = true,
                    EntityId = (byte)i,
                    Snapshot = new WalkerVisualSnapshot { LegCount = 4 }
                });
            }

            byte[] payload = SnapshotCodec.EncodeCorePvs(
                1, 10, 20, 12.5f, 0, 0, 772f, MatchPhase.Active, null, 0, 0xFFF,
                local, Vector3.Zero, contenders, walkers, specs);
            Assert.True(payload.Length <= SnapshotCodec.MaxLatestDatagramBytes,
                $"CorePvs QUIC datagram {payload.Length}B > {SnapshotCodec.MaxLatestDatagramBytes}B");
        }

        [Fact]
        public void SquadTrioDrop_AllSeedsAndMaps_AllLandedSquadmatesSeparatedAtLeast12Meters()
        {
            int[] seeds = { 1, 7, 42, 1337 };
            ArenaMapKind[] maps = { ArenaMapKind.Sion, ArenaMapKind.Desert };

            foreach (var mapKind in maps)
            {
                foreach (int seed in seeds)
                {
                    using var session = new ArenaSession(seed: seed, mapKind: mapKind, slot0Human: false, squadSize: 3);
                    var state = session.State;

                    var tdPos = new (float X, float Z, int Tick)[MatchState.ContenderCount];
                    var landed = new bool[MatchState.ContenderCount];
                    for (int t = 0; t < 2400; t++)
                    {
                        session.Step();
                        for (int i = 0; i < state.Contenders.Count; i++)
                        {
                            var c = state.Contenders[i];
                            if (!landed[i] && c.IsGroundedActive)
                            {
                                landed[i] = true;
                                tdPos[i] = (c.X, c.Z, t);
                            }
                        }
                        if (state.Contenders.All(c => c.IsGroundedActive))
                        {
                            break;
                        }
                    }

                    Assert.All(state.Contenders, c => Assert.True(c.IsGroundedActive,
                        $"Map={mapKind} Seed={seed} contender {c.Id} failed to land"));

                    foreach (var grp in state.Contenders.GroupBy(c => c.SquadId))
                    {
                        var members = grp.ToList();
                        for (int a = 0; a < members.Count; a++)
                        {
                            for (int b = a + 1; b < members.Count; b++)
                            {
                                var ma = members[a];
                                var mb = members[b];
                                float tdDx = tdPos[ma.Id].X - tdPos[mb.Id].X;
                                float tdDz = tdPos[ma.Id].Z - tdPos[mb.Id].Z;
                                float tdDist = MathF.Sqrt(tdDx * tdDx + tdDz * tdDz);
                                float dx = ma.X - mb.X;
                                float dz = ma.Z - mb.Z;
                                float d = MathF.Sqrt(dx * dx + dz * dz);
                                Assert.True(tdDist >= 12.0f,
                                    $"Map={mapKind} Seed={seed} Squad={grp.Key} pair ({ma.Id}@t{tdPos[ma.Id].Tick},{mb.Id}@t{tdPos[mb.Id].Tick}) touchdown too close: td={tdDist:F2}m (now={d:F2}m)");
                                Assert.True(d >= 12.0f,
                                    $"Map={mapKind} Seed={seed} Squad={grp.Key} pair ({ma.Id}@t{tdPos[ma.Id].Tick},{mb.Id}@t{tdPos[mb.Id].Tick}) landed too close: now={d:F2}m (td={tdDist:F2}m)");
                            }
                        }
                    }
                }
            }
        }

        private static void AssertZeroChassisPenetration(MatchState state, ContenderState c)
        {
            var spec = c.Grid.Spec;
            float physHalfH = ArenaSession.GetPhysicsHalfHeight(spec);
            Quaternion q = Quaternion.Normalize(new Quaternion(c.CurrRotX, c.CurrRotY, c.CurrRotZ, c.CurrRotW));
            Vector3 center = new(c.X, c.Y, c.Z);

            float groundCenter = state.Terrain.SampleHeight(c.X, c.Z);
            float centerClearance = (c.Y - physHalfH) - groundCenter;
            Assert.True(centerClearance >= 0f,
                $"Chassis center penetrated terrain: bottom={c.Y - physHalfH:F4} < ground={groundCenter:F4} (clearance={centerClearance:F4}m)");
            if (spec.IsWalker)
            {
                Vector3 walkerUp = Vector3.Transform(Vector3.UnitY, q);
                Assert.True(walkerUp.Y >= 0.999f, $"Expected upright walker capsule at touchdown check, got up.Y={walkerUp.Y:F5}");
                return;
            }

            Span<Vector3> localCorners = stackalloc Vector3[4]
            {
                new Vector3(-spec.HalfWidth, -physHalfH, -spec.HalfLength),
                new Vector3( spec.HalfWidth, -physHalfH, -spec.HalfLength),
                new Vector3(-spec.HalfWidth, -physHalfH,  spec.HalfLength),
                new Vector3( spec.HalfWidth, -physHalfH,  spec.HalfLength)
            };
            for (int k = 0; k < 4; k++)
            {
                Vector3 wp = center + Vector3.Transform(localCorners[k], q);
                float gh = state.Terrain.SampleHeight(wp.X, wp.Z);
                float clearance = wp.Y - gh;
                Assert.True(clearance >= 0f,
                    $"Chassis corner {k} penetrated terrain: cornerY={wp.Y:F4} < ground={gh:F4} (clearance={clearance:F4}m)");
            }
        }

        [Fact]
        public void SionHighAltitude_CrossCityHorizontalSteer_ZeroInvisibleWallDrops_AndCleanTouchdown()
        {
            using var session = new ArenaSession(seed: 3201, ArenaMapKind.Sion, slot0Human: true);
            var sion = session.State.SionMap;
            Assert.NotNull(sion);

            var trajectories = new (float StartX, float StartZ, float DirX, float DirZ)[]
            {
                (-220f, -180f, 0.78f, 0.625f),
                (190f, -210f, -0.707f, 0.707f),
                (20f, 220f, -0.25f, -0.968f),
                (-160f, 160f, 0.85f, -0.526f),
            };

            float worstHorizDrop = 0f;
            int highAltSurfaceQueries = 0;
            int highAltTileLoads = 0;
            int interiorTouchdowns = 0;

            for (int idx = 0; idx < trajectories.Length; idx++)
            {
                var (sx, sz, dx, dz) = trajectories[idx];
                float terrain0 = session.State.Terrain.SampleHeight(sx, sz);
                var pod = new OrbitalPod
                {
                    PodId = 9950 + idx,
                    PodKind = OrbitalPodKind.Contender,
                    MapKind = ArenaMapKind.Sion,
                    Phase = OrbitalPodPhase.Freefall,
                    AllowFlatRoofLanding = false,
                    X = sx,
                    Y = terrain0 + 1250f,
                    Z = sz,
                    VelY = OrbitalPodPreset.GetContender(ArenaMapKind.Sion).InitialVelY,
                    LookForwardX = dx,
                    LookForwardZ = dz,
                    SteerForwardCmd = 1f,
                    Yaw = MathF.Atan2(dx, dz)
                };

                int residentAtStart = session.TileSync.ResidentBuildingTileCount;
                float prevHorizSpeed = 0f;
                bool hasEnteredBand = false;
                bool landed = false;
                DropSurfaceSample touchSample = default;

                DropSurfaceSample CountingQuery(float qx, float qz, float r, float refMaxY)
                {
                    float tH = session.State.Terrain.SampleHeight(qx, qz);
                    if (refMaxY - tH > 143.0f)
                    {
                        highAltSurfaceQueries++;
                    }
                    return session.QueryDropSurface(qx, qz, r, refMaxY);
                }

                for (int t = 0; t < 2400; t++)
                {
                    float aglBefore = pod.Y - session.State.Terrain.SampleHeight(pod.X, pod.Z);
                    bool touched = OrbitalDropKinematics.StepPod(
                        pod,
                        ArenaSession.FixedDt,
                        session.State.Terrain,
                        CountingQuery,
                        session.State.FindClearDropPoint,
                        out _,
                        out touchSample);

                    if (aglBefore > 142.0f && session.TileSync.ResidentBuildingTileCount > residentAtStart)
                    {
                        highAltTileLoads += session.TileSync.ResidentBuildingTileCount - residentAtStart;
                        residentAtStart = session.TileSync.ResidentBuildingTileCount;
                    }

                    float aglAfter = pod.Y - session.State.Terrain.SampleHeight(pod.X, pod.Z);
                    float horizSpeed = MathF.Sqrt(pod.VelX * pod.VelX + pod.VelZ * pod.VelZ);
                    if (aglAfter >= 400f && aglAfter <= 1200f)
                    {
                        if (hasEnteredBand)
                        {
                            float drop = prevHorizSpeed - horizSpeed;
                            if (drop > worstHorizDrop)
                            {
                                worstHorizDrop = drop;
                            }
                        }
                        prevHorizSpeed = horizSpeed;
                        hasEnteredBand = true;
                    }

                    if (touched)
                    {
                        landed = true;
                        break;
                    }
                }

                Assert.True(landed, $"Trajectory {idx} failed to touch down within 2400 ticks.");
                Assert.True(pod.TouchdownSpeed < 4.5f, $"Trajectory {idx} touchdown too fast: {pod.TouchdownSpeed:F2}m/s");
                if (touchSample.IsInsideSolidBuilding ||
                    session.State.IsSolidBuildingAtXz(pod.X, pod.Z, 0.5f))
                {
                    interiorTouchdowns++;
                }
            }

            // Also verify direct over-building IsBlockedHorizontalMove gating when pod is above BuildingTopY
            // inside the 85..140m AGL surfaceQuery window (outside the < 55m roof-deflection magnet).
            SionBuildingAabb? midRiseBldg = null;
            for (int i = 0; i < sion!.Buildings.Count; i++)
            {
                var cand = sion.Buildings[i];
                float h = cand.RoofY - session.State.Terrain.SampleHeight(cand.CenterX, cand.CenterZ);
                if (h >= 30f && h <= 70f && cand.HalfX >= 4f && cand.HalfZ >= 4f)
                {
                    midRiseBldg = cand;
                    break;
                }
            }
            Assert.NotNull(midRiseBldg);
            var abovePod = new OrbitalPod
            {
                PodId = 9999,
                PodKind = OrbitalPodKind.Contender,
                MapKind = ArenaMapKind.Sion,
                Phase = OrbitalPodPhase.Freefall,
                AllowFlatRoofLanding = false,
                X = midRiseBldg!.Value.CenterX - midRiseBldg.Value.HalfX - 0.8f,
                Y = midRiseBldg.Value.RoofY + 60f,
                Z = midRiseBldg.Value.CenterZ,
                VelX = 45f,
                VelY = -30f,
                LookForwardX = 1f,
                LookForwardZ = 0f,
                SteerForwardCmd = 1f,
                Yaw = MathF.PI * 0.5f
            };
            float speedBeforeWallCheck = abovePod.VelX;
            OrbitalDropKinematics.StepPod(
                abovePod,
                ArenaSession.FixedDt,
                session.State.Terrain,
                session.QueryDropSurface,
                session.State.FindClearDropPoint,
                out _,
                out _);
            Assert.True(abovePod.VelX >= speedBeforeWallCheck - 0.5f,
                $"Pod 60m above building roof stalled horizontally: {speedBeforeWallCheck:F2} -> {abovePod.VelX:F2}");

            Assert.True(worstHorizDrop < 1.0f,
                $"Observed horizontal speed drop in 400..1200m AGL band: {worstHorizDrop:F3}m/s");
            Assert.Equal(0, highAltSurfaceQueries);
            Assert.Equal(0, highAltTileLoads);
            Assert.Equal(0, interiorTouchdowns);

            _output.WriteLine(
                $"Sion high-alt drop steer (400..1200m): trajectories={trajectories.Length}, worstHorizDrop={worstHorizDrop:F4}m/s, " +
                $"highAltQueries={highAltSurfaceQueries}, highAltTileLoads={highAltTileLoads}, interiorTouchdowns={interiorTouchdowns}");
        }

        [Fact]
        public void SionWallCollar_FastDescentAtRoofPlus1Point6m_NeverEntersFootprintBelowRoofY()
        {
            using var session = new ArenaSession(seed: 3202, ArenaMapKind.Sion, slot0Human: true);
            var sion = session.State.SionMap!;
            var preset = OrbitalPodPreset.GetContender(ArenaMapKind.Sion);

            SionBuildingAabb? target = null;
            float startX = 0f, startZ = 0f;
            foreach (var b in sion.Buildings)
            {
                if (b.HalfX < 4f || b.HalfZ < 4f) continue;
                float edgeX = b.CenterX - b.HalfX;
                float sx = edgeX - preset.PodFootRadius - 0.35f;
                float sz = b.CenterZ;
                float tH = session.State.Terrain.SampleHeight(sx, sz);
                if (b.RoofY - tH < 12f) continue;

                var outside = session.QueryDropSurface(sx, sz, preset.PodFootRadius, b.RoofY + 1.6f);
                var collar = session.QueryDropSurface(edgeX - 0.8f, sz, preset.PodFootRadius, b.RoofY + 1.6f);
                if (!outside.IsInsideBuildingFootprint &&
                    collar.IsInsideBuildingFootprint && !collar.IsBuildingRoof)
                {
                    target = b;
                    startX = sx;
                    startZ = sz;
                    break;
                }
            }

            Assert.NotNull(target);
            float roofY = target!.Value.RoofY;
            var pod = new OrbitalPod
            {
                PodId = 9991,
                PodKind = OrbitalPodKind.Contender,
                MapKind = ArenaMapKind.Sion,
                Phase = OrbitalPodPhase.Freefall,
                AllowFlatRoofLanding = false,
                X = startX,
                Y = roofY + 1.6f,
                Z = startZ,
                VelX = 35f,
                VelY = -120f,
                LookForwardX = 1f,
                LookForwardZ = 0f,
                SteerForwardCmd = 1f,
                Yaw = MathF.PI * 0.5f
            };

            for (int t = 0; t < 10; t++)
            {
                bool touched = OrbitalDropKinematics.StepPod(
                    pod,
                    ArenaSession.FixedDt,
                    session.State.Terrain,
                    session.QueryDropSurface,
                    session.State.FindClearDropPoint,
                    out _,
                    out _);

                if (pod.Y <= roofY)
                {
                    var sample = session.QueryDropSurface(pod.X, pod.Z, preset.PodFootRadius, pod.Y + 1.0f);
                    Assert.False(sample.IsInsideBuildingFootprint && !sample.IsBuildingRoof,
                        $"Tick {t}: fast-falling pod penetrated wall collar below RoofY ({pod.Y:F3} <= {roofY:F3}) at X={pod.X:F2}");
                    Assert.False(session.State.IsSolidBuildingAtXz(pod.X, pod.Z, 0.25f),
                        $"Tick {t}: fast-falling pod ended inside solid building below RoofY ({pod.Y:F3} <= {roofY:F3})");
                }
                if (touched) break;
            }
        }

        [Fact]
        public void SionWallCollar_OverRoofAtPlus10m_FreefallAndRetroBurn_ZeroLateralReboundOrPushout()
        {
            using var session = new ArenaSession(seed: 3203, ArenaMapKind.Sion, slot0Human: true);
            var sion = session.State.SionMap!;
            var preset = OrbitalPodPreset.GetContender(ArenaMapKind.Sion);

            SionBuildingAabb? target = null;
            float startX = 0f, startZ = 0f, collarX = 0f;
            foreach (var b in sion.Buildings)
            {
                if (b.HalfX < 4f || b.HalfZ < 4f) continue;
                float edgeX = b.CenterX - b.HalfX;
                float sx = edgeX - preset.PodFootRadius - 0.35f;
                float cx = edgeX - 0.8f;
                float sz = b.CenterZ;
                float tH = session.State.Terrain.SampleHeight(sx, sz);
                if (b.RoofY - tH < 12f) continue;

                var outside = session.QueryDropSurface(sx, sz, preset.PodFootRadius, b.RoofY + 10.0f);
                var collar = session.QueryDropSurface(cx, sz, preset.PodFootRadius, b.RoofY + 10.0f);
                if (!outside.IsInsideBuildingFootprint &&
                    collar.IsInsideBuildingFootprint && !collar.IsBuildingRoof)
                {
                    target = b;
                    startX = sx;
                    startZ = sz;
                    collarX = cx;
                    break;
                }
            }

            Assert.NotNull(target);
            float roofY = target!.Value.RoofY;

            foreach (var startPhase in new[] { OrbitalPodPhase.Freefall, OrbitalPodPhase.RetroBurn })
            {
                var pod = new OrbitalPod
                {
                    PodId = 9992 + (int)startPhase,
                    PodKind = OrbitalPodKind.Contender,
                    MapKind = ArenaMapKind.Sion,
                    Phase = startPhase,
                    AllowFlatRoofLanding = false,
                    X = startX,
                    Y = roofY + 10.0f,
                    Z = startZ,
                    VelX = startPhase == OrbitalPodPhase.Freefall ? 35f : 28f,
                    VelY = -36f,
                    LookForwardX = 1f,
                    LookForwardZ = 0f,
                    SteerForwardCmd = 1f,
                    Yaw = MathF.PI * 0.5f
                };

                bool sawCollar = false;
                for (int t = 0; t < 4; t++)
                {
                    float prevX = pod.X;
                    OrbitalDropKinematics.StepPod(
                        pod,
                        ArenaSession.FixedDt,
                        session.State.Terrain,
                        session.QueryDropSurface,
                        session.State.FindClearDropPoint,
                        out _,
                        out _);

                    Assert.True(pod.VelX > 15f,
                        $"Phase {startPhase} tick {t}: +10m over-roof wall collar caused lateral stall/rebound: VelX={pod.VelX:F2}");
                    Assert.True(pod.X > prevX,
                        $"Phase {startPhase} tick {t}: pod did not advance past wall collar ({prevX:F2} -> {pod.X:F2})");

                    var s = session.QueryDropSurface(pod.X, pod.Z, preset.PodFootRadius, pod.Y + 1.0f);
                    if (s.IsInsideBuildingFootprint && !s.IsBuildingRoof)
                    {
                        sawCollar = true;
                    }
                    if (pod.X >= collarX + 0.5f && sawCollar)
                    {
                        break;
                    }
                }

                Assert.True(sawCollar, $"Phase {startPhase}: expected pod to cross the wall collar cleanly.");
            }
        }

        [Fact]
        public void SionCrossZone_PerimeterToOppositePerimeter_JustBarelyCrossesZoneAndLandsBriskly()
        {
            RunCrossZonePerimeterToOppositePerimeter(
                ArenaMapKind.Sion,
                minGlideM: 2000f,
                maxGlideM: 2350f,
                minFlightS: 13.0f,
                maxFlightS: 17.0f);
        }

        [Fact]
        public void DesertCrossZone_PerimeterToOppositePerimeter_JustBarelyCrossesZoneAndLandsBriskly()
        {
            RunCrossZonePerimeterToOppositePerimeter(
                ArenaMapKind.Desert,
                minGlideM: 1000f,
                maxGlideM: 1160f,
                minFlightS: 7.0f,
                maxFlightS: 10.0f);
        }

        private void RunCrossZonePerimeterToOppositePerimeter(
            ArenaMapKind mapKind,
            float minGlideM,
            float maxGlideM,
            float minFlightS,
            float maxFlightS)
        {
            using var session = new ArenaSession(seed: 42, mapKind, slot0Human: true);
            var player = session.State.Contenders[0];
            var pod0 = session.State.OrbitalDrop.ActivePods.First(p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == 0);
            float startX = player.X;
            float startZ = player.Z;
            float startR = MathF.Sqrt(startX * startX + startZ * startZ);
            float dirLen = MathF.Max(1f, startR);
            float dirX = -startX / dirLen;
            float dirZ = -startZ / dirLen;

            for (int t = 0; t < 1500; t++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 1.0f,
                    Steer: 0f,
                    AimWorldX: player.X + dirX * 100f,
                    AimWorldZ: player.Z + dirZ * 100f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false));
                session.Step();
                if (player.IsGroundedActive)
                {
                    break;
                }
            }

            Assert.True(player.IsGroundedActive, $"{mapKind} contender 0 failed to land within 1500 ticks");
            float glideDist = MathF.Sqrt((player.X - startX) * (player.X - startX) + (player.Z - startZ) * (player.Z - startZ));
            float landR = MathF.Sqrt(player.X * player.X + player.Z * player.Z);
            _output.WriteLine(
                $"{mapKind} cross-zone perimeter-to-opposite-perimeter: start=({startX:F1},{startZ:F1}, r={startR:F1}m) -> " +
                $"land=({player.X:F1},{player.Z:F1}, r={landR:F1}m), glide={glideDist:F1}m, flight={pod0.FlightTime:F2}s, tdSpeed={pod0.TouchdownSpeed:F2}m/s");

            Assert.InRange(glideDist, minGlideM, maxGlideM);
            Assert.InRange(pod0.FlightTime, minFlightS, maxFlightS);
            Assert.True(pod0.TouchdownSpeed < 2.5f, $"{mapKind} touchdown speed {pod0.TouchdownSpeed:F2} >= 2.5 m/s");
        }

        [Fact]
        public void PerimeterScatter_10Seeds_RandomizesQuadrantsOnSionAndDesert_PreservingDeterminismAndSeparation()
        {
            foreach (var mapKind in new[] { ArenaMapKind.Sion, ArenaMapKind.Desert })
            {
                float minAllowedR = mapKind == ArenaMapKind.Sion ? 735f : 390f;
                float maxAllowedR = mapKind == ArenaMapKind.Sion ? 1120f : 545f;

                foreach (byte squadSize in new byte[] { 1, 3 })
                {
                    var quadCounts = new int[4];
                    float minSlot0R = float.PositiveInfinity;
                    float maxSlot0R = 0f;
                    float worstPairDist = float.PositiveInfinity;

                    for (int seed = 1; seed <= 10; seed++)
                    {
                        var state = new MatchState(seed, mapKind, skipInitialDrop: true, squadSize: squadSize);
                        var dup = new MatchState(seed, mapKind, skipInitialDrop: true, squadSize: squadSize);

                        Assert.Equal(MatchState.ContenderCount, state.Contenders.Count);
                        for (int i = 0; i < state.Contenders.Count; i++)
                        {
                            var a = state.Contenders[i];
                            var b = dup.Contenders[i];
                            Assert.Equal(a.X, b.X);
                            Assert.Equal(a.Z, b.Z);
                            Assert.Equal(a.Yaw, b.Yaw);
                        }

                        var slot0 = state.Contenders[0];
                        float slot0R = MathF.Sqrt(slot0.X * slot0.X + slot0.Z * slot0.Z);
                        minSlot0R = MathF.Min(minSlot0R, slot0R);
                        maxSlot0R = MathF.Max(maxSlot0R, slot0R);
                        Assert.InRange(slot0R, minAllowedR, maxAllowedR);

                        int qIdx = (slot0.X >= 0f ? 1 : 0) + (slot0.Z >= 0f ? 2 : 0);
                        quadCounts[qIdx]++;

                        if (squadSize == 1)
                        {
                            for (int i = 0; i < state.Contenders.Count; i++)
                            {
                                var ci = state.Contenders[i];
                                float ri = MathF.Sqrt(ci.X * ci.X + ci.Z * ci.Z);
                                Assert.InRange(ri, minAllowedR, maxAllowedR);
                                if (mapKind == ArenaMapKind.Sion)
                                {
                                    Assert.False(state.IsSolidBuildingAtXz(ci.X, ci.Z, 0.5f),
                                        $"Sion Solo seed={seed} slot={i} spawned inside building at ({ci.X:F1},{ci.Z:F1})");
                                }
                                else
                                {
                                    Assert.False(state.IsNearCoverBox(ci.X, ci.Z, 3.5f),
                                        $"Desert Solo seed={seed} slot={i} spawned inside cover box at ({ci.X:F1},{ci.Z:F1})");
                                }
                                for (int j = i + 1; j < state.Contenders.Count; j++)
                                {
                                    var cj = state.Contenders[j];
                                    float d = MathF.Sqrt((ci.X - cj.X) * (ci.X - cj.X) + (ci.Z - cj.Z) * (ci.Z - cj.Z));
                                    worstPairDist = MathF.Min(worstPairDist, d);
                                    Assert.True(d >= 220f,
                                        $"{mapKind} Solo seed={seed} pair ({i},{j}) separation {d:F1}m < 220m");
                                }
                            }
                        }
                        else
                        {
                            var leaders = state.Contenders
                                .GroupBy(c => c.SquadId)
                                .Select(g => state.GetSquadLeader(g.Key)!)
                                .ToList();
                            Assert.Equal(4, leaders.Count);
                            for (int i = 0; i < leaders.Count; i++)
                            {
                                var li = leaders[i];
                                float ri = MathF.Sqrt(li.X * li.X + li.Z * li.Z);
                                Assert.InRange(ri, minAllowedR, maxAllowedR);
                                for (int j = i + 1; j < leaders.Count; j++)
                                {
                                    var lj = leaders[j];
                                    float d = MathF.Sqrt((li.X - lj.X) * (li.X - lj.X) + (li.Z - lj.Z) * (li.Z - lj.Z));
                                    worstPairDist = MathF.Min(worstPairDist, d);
                                    Assert.True(d >= 195f,
                                        $"{mapKind} Trios seed={seed} squad leader pair ({i},{j}) separation {d:F1}m < 195m");
                                }
                            }
                        }
                    }

                    int visitedQuads = quadCounts.Count(c => c > 0);
                    _output.WriteLine(
                        $"{mapKind} sq={squadSize}: quads=[{string.Join(",", quadCounts)}] (visited={visitedQuads}/4), " +
                        $"slot0R=[{minSlot0R:F1}, {maxSlot0R:F1}]m, minPair={worstPairDist:F1}m");
                    Assert.True(visitedQuads >= 3,
                        $"{mapKind} sq={squadSize} Slot 0 visited only {visitedQuads}/4 quadrants across seeds 1..10: [{string.Join(",", quadCounts)}]");
                }
            }
        }

        [Fact]
        public void Wave1Respawn_SyntheticContenderPod_UsesNegativeIdAndAdoptsServerPodIdWithoutGearCollision()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var state = session.State;
            var drop = state.OrbitalDrop;
            var local = state.Contenders[0];
            // Put local contender on a higher-tier chassis then eliminate
            local.Grid = new ChassisGrid(Catalog.Paladin);
            local.Grid.ApplyReplicatedDamage(0, 0, 0f, 0f, 0f, 1);
            local.Lifecycle = ContenderLifecycle.WaitingForRespawnWave;

            // Simulate a server gear pod already occupying PodId = 1 (the first positive ID)
            var gearEv = new DropPodEvent
            {
                EventId = 10,
                Kind = (byte)DropPodEventKind.PodLaunched,
                WaveIndex = 1,
                PodId = 1,
                PodKind = (byte)OrbitalPodKind.Chassis,
                ContenderId = -1,
                X = 120f,
                Y = 900f,
                Z = -80f,
                VelY = -60f,
                ChassisId = Catalog.Ironclad.Id
            };
            drop.ApplyReplicatedDropPodEvent(gearEv);

            // Out-of-order CorePvs arrives before PodLaunched -> synthesizes provisional contender pod
            var synth = drop.SynthesizeReplicatedContenderPod(
                contenderId: 0,
                x: -45f, y: 1120f, z: 60f,
                velX: 0f, velY: -80f, velZ: 0f,
                rot: Quaternion.Identity,
                yaw: 0.5f,
                phase: OrbitalPodPhase.Freefall,
                lastAgl: 980f);

            Assert.True(synth.PodId < 0, $"Expected negative synthetic PodId, got {synth.PodId}");
            Assert.Equal(-1, synth.PodId);
            Assert.True(synth.AllowFlatRoofLanding, "Expected human Sion synthetic pod to preserve AllowFlatRoofLanding");
            Assert.Equal(2, drop.ActivePods.Count);

            // Now server PodLaunched arrives with PodId = 7 for contender 0 -> must adopt synth pod by ContenderId, NOT touch gear pod 1
            var launchEv = new DropPodEvent
            {
                EventId = 11,
                Kind = (byte)DropPodEventKind.PodLaunched,
                WaveIndex = 1,
                PodId = 7,
                PodKind = (byte)OrbitalPodKind.Contender,
                ContenderId = 0,
                X = -45f,
                Y = 1100f,
                Z = 60f,
                VelY = -82f,
                ChassisId = Catalog.Jackal.Id
            };
            drop.ApplyReplicatedDropPodEvent(launchEv);

            Assert.Equal(2, drop.ActivePods.Count);
            Assert.Equal(7, synth.PodId);
            Assert.Equal(7, local.ActivePodId);
            Assert.Equal(Catalog.Jackal.Id, synth.Chassis?.Id);
            Assert.Equal(1, synth.WaveIndex);
            var gearPod = drop.ActivePods.Single(p => p.PodId == 1);
            Assert.Equal(OrbitalPodKind.Chassis, gearPod.PodKind);
            Assert.Equal(-1, gearPod.ContenderId);
        }

        [Fact]
        public void Wave1Respawn_SionDescendingContenderPod_PreWarmsBuildingTilesWhileBotsGrounded()
        {
            using var session = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: true, skipInitialDrop: true);
            var sion = session.State.SionMap!;

            // Verify bots are grounded active
            Assert.True(session.State.Contenders.Skip(1).Any(c => !c.IsHuman && c.IsGroundedActive),
                "Expected grounded bots active in Sion");

            // Find a Sion building tile that is NOT yet activated in Box3DPhysicsTileSync
            int targetTileIdx = -1;
            float targetX = 0f, targetZ = 0f;
            for (int i = 0; i < sion.Buildings.Count; i++)
            {
                var b = sion.Buildings[i];
                if (MathF.Abs(b.CenterX) > 1200f || MathF.Abs(b.CenterZ) > 1200f) continue;
                session.State.Terrain.MapWorldToTile(b.CenterX, b.CenterZ, out int tx, out int tz);
                int tIdx = tz * session.State.Terrain.TileGridCount + tx;
                if (!session.TileSync.IsBuildingTileActivated(tIdx))
                {
                    targetTileIdx = tIdx;
                    targetX = b.CenterX;
                    targetZ = b.CenterZ;
                    break;
                }
            }
            Assert.True(targetTileIdx >= 0, "Expected at least one inactive Sion building tile for Wave 1 respawn pre-warm test");

            // Eliminate human contender and launch Wave 1 respawn pod at 350m AGL (between 220m and 400m) above targetTileIdx
            session.ForceEliminateContender(0);
            var local = session.State.Contenders[0];
            float groundY = session.State.Terrain.SampleHeight(targetX, targetZ);
            local.ResetForRedrop(Catalog.CreateStarterBuggy(), targetX, groundY + 350f, targetZ, yaw: 0f);
            session.State.OrbitalDrop.LaunchContenderPod(
                c: local,
                waveIndex: 1,
                targetX: targetX,
                targetZ: targetZ,
                yaw: 0f,
                surfaceQuery: session.QueryDropSurface,
                isRespawn: true);
            var pod = session.State.OrbitalDrop.ActivePods.Single(p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == 0);
            pod.Y = groundY + 350f;
            pod.SnapPreviousPose();

            // Step enough ticks for background flush to activate the descending pod's target building tile BEFORE touchdown
            bool activatedWhileDescending = false;
            for (int step = 0; step < 90 && local.IsInDropPod; step++)
            {
                session.Step();
                if (session.TileSync.IsBuildingTileActivated(targetTileIdx))
                {
                    activatedWhileDescending = true;
                    break;
                }
            }
            Assert.True(activatedWhileDescending,
                $"Expected Wave 1 descending contender pod at 350m AGL to pre-warm Sion building tile {targetTileIdx} before touchdown while bots are grounded");
            _output.WriteLine($"Wave 1 Sion building tile {targetTileIdx} pre-warmed while descending (podY={pod.Y:F1}, groundY={groundY:F1})");
        }

        [Fact]
        public void Wave1Respawn_RemoteHigherTierContender_ResetsToStarterBuggyAndEarlyLocalLoadoutNotClobbered()
        {
            using var remote = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, 1), callsign: "Cut36cTest");
            var state = remote.ViewState;

            // Case A: Remote contender c2 died in Paladin (HalfHeight=5.658m); CorePvs Deploying arrives before Loadout.
            var c2 = state.Contenders[2];
            c2.Grid = new ChassisGrid(Catalog.Paladin);
            c2.Grid.ApplyReplicatedDamage(0, 0, 0f, 0f, 0f, 1);
            c2.Lifecycle = ContenderLifecycle.WaitingForRespawnWave;
            Assert.True(c2.Grid.IsDestroyed);

            // Case B: Remote contender c3 died in Paladin; PodLaunched arrives before both CorePvs and Loadout.
            var c3 = state.Contenders[3];
            c3.Grid = new ChassisGrid(Catalog.Paladin);
            c3.Grid.ApplyReplicatedDamage(0, 0, 0f, 0f, 0f, 1);
            c3.Lifecycle = ContenderLifecycle.WaitingForRespawnWave;
            Assert.True(c3.Grid.IsDestroyed);

            // Case C: Local contender died in Paladin; ContenderLoadoutEvent arrives BEFORE CorePvs while PodLaunched is delayed.
            var local = state.Contenders[0];
            local.Grid = new ChassisGrid(Catalog.Paladin);
            local.Grid.ApplyReplicatedDamage(0, 0, 0f, 0f, 0f, 1);
            local.Lifecycle = ContenderLifecycle.WaitingForRespawnWave;
            Assert.True(local.Grid.IsDestroyed);

            float jackalMaxHp = Catalog.CreateStarterBuggy().MaxCoreHp;
            var earlyLocalLoadout = new ContenderLoadoutEvent
            {
                ContenderId = 0,
                LoadoutVersion = 7,
                ChassisId = Catalog.Jackal.Id,
                CoreHp = jackalMaxHp,
                MaxCoreHp = jackalMaxHp,
                ArmorBytes = new byte[Catalog.Jackal.Width * Catalog.Jackal.Height],
                Mounted = new List<MountedSlotDto>
                {
                    new() { ModuleId = "autocannon", HardpointId = Catalog.Jackal.Hardpoints[0].Id, FireGroupMask = 1 }
                },
                CargoIds = new List<string> { "mg_762" }
            };
            RemoteArenaSession.ApplyLoadoutToContender(local, earlyLocalLoadout);
            Assert.False(local.Alive, "Local Lifecycle is still WaitingForRespawnWave until CorePvs/PodLaunched arrives");
            Assert.False(local.Grid.IsDestroyed, "Early ContenderLoadoutEvent restored non-destroyed grid");

            float expectedRemotePodY = 1080f;
            var pvs = new DecodedCorePvsSnapshot
            {
                MatchGeneration = 1,
                SnapshotSeq = 10,
                SimTick = 600,
                SimTime = 10f,
                Phase = MatchPhase.Active,
                CurrentWaveIndex = 1,
                ContenderPvsMask = (ushort)((1 << 0) | (1 << 2)),
                LocalAlive = true,
                LocalLifecycle = ContenderLifecycle.Deploying,
                LocalPodPhase = OrbitalPodPhase.Freefall,
                LocalPos = new Vector3(-20f, 1080f + Catalog.Jackal.HalfHeight, 30f),
                LocalRot = Quaternion.Identity,
                LocalVel = new Vector3(0f, -80f, 0f),
                LocalCoreHp = jackalMaxHp,
                Contenders = new List<NetContenderState>
                {
                    new()
                    {
                        SlotId = 2,
                        Alive = true,
                        IsHuman = true,
                        Lifecycle = ContenderLifecycle.Deploying,
                        Pos = new Vector3(50f, expectedRemotePodY + Catalog.Jackal.HalfHeight, -40f),
                        Rot = Quaternion.Identity,
                        Vel = new Vector3(0f, -80f, 0f),
                        CoreHpRatio = 1f
                    }
                }
            };
            remote.ApplyCorePvsSnapshot(pvs);

            // Verify Case A: remote c2 reset to StarterBuggy (Jackal) before pod synthesis and CoreHpRatio
            Assert.Equal(Catalog.Jackal.Id, c2.Grid.Spec.Id);
            Assert.InRange(c2.Grid.CoreHp, jackalMaxHp - 0.1f, jackalMaxHp + 0.1f);
            var c2Pod = state.OrbitalDrop.ActivePods.Single(p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == 2);
            Assert.Equal(-3, c2Pod.PodId);
            Assert.Equal(Catalog.Jackal.Id, c2Pod.Chassis?.Id);
            Assert.InRange(MathF.Abs(c2Pod.Y - expectedRemotePodY), 0f, 0.01f);

            // Verify Case C: local early ContenderLoadoutEvent was NOT clobbered back to StarterBuggy
            Assert.Equal(7, local.LoadoutVersion);
            Assert.Contains(local.Grid.Mounted, m => m.Spec.Id == "autocannon");
            Assert.Single(local.Grid.Cargo);
            Assert.Equal("mg_762", local.Grid.Cargo[0].Id);

            // Verify Case B: remote c3 PodLaunched before Loadout & CorePvs resets to StarterBuggy before computing c3.Y
            var c3Launch = new DropPodEvent
            {
                EventId = 101,
                Kind = (byte)DropPodEventKind.PodLaunched,
                WaveIndex = 1,
                PodId = 19,
                PodKind = (byte)OrbitalPodKind.Contender,
                ContenderId = 3,
                X = -90f,
                Y = 1100f,
                Z = 75f,
                VelY = -80f,
                ChassisId = Catalog.Jackal.Id
            };
            remote.ApplyReplicatedDropPodEventSmoothed(c3Launch);
            Assert.Equal(Catalog.Jackal.Id, c3.Grid.Spec.Id);
            Assert.InRange(MathF.Abs(c3.Y - (1100f + Catalog.Jackal.HalfHeight)), 0f, 0.01f);
        }

        [Fact]
        public void Wave0GearDropStagger_SpansOneToTwoBaseGapAndTouchdownsCleanly_AndWave1PlusUnchanged()
        {
            foreach (var map in new[] { ArenaMapKind.Desert, ArenaMapKind.Sion })
            {
                var contenderPreset = OrbitalPodPreset.GetContender(map);
                var gearPreset = OrbitalPodPreset.GetGear(map);
                float baseGap = MathF.Max(60f, contenderPreset.StartAltAgl - gearPreset.StartAltAgl);
                float expectedMinAgl = MathF.Max(160f, gearPreset.StartAltAgl - baseGap);
                float expectedMaxAgl = gearPreset.StartAltAgl;

                var state = new MatchState(seed: 42, map);
                var gearPods = state.OrbitalDrop.ActivePods
                    .Where(p => p.PodKind != OrbitalPodKind.Contender && p.WaveIndex == 0)
                    .ToList();
                Assert.True(gearPods.Count >= 34, $"Expected >= 34 Wave 0 gear pods on {map}, got {gearPods.Count}");

                float minAgl = float.PositiveInfinity;
                float maxAgl = float.NegativeInfinity;
                float chassisMinAgl = float.PositiveInfinity;
                float chassisMaxAgl = float.NegativeInfinity;
                float nonChassisMinAgl = float.PositiveInfinity;
                float nonChassisMaxAgl = float.NegativeInfinity;

                foreach (var pod in gearPods)
                {
                    float agl = pod.LastAgl;
                    Assert.True(float.IsFinite(agl) && float.IsFinite(pod.Y), $"Non-finite Wave-0 pod altitude on {map}");
                    Assert.InRange(agl, expectedMinAgl - 0.05f, expectedMaxAgl + 0.05f);
                    Assert.True(agl >= 160f - 0.05f, $"Expected pod AGL >= 160m on {map}, got {agl:F2}m");

                    if (agl < minAgl) minAgl = agl;
                    if (agl > maxAgl) maxAgl = agl;
                    if (pod.Chassis is not null)
                    {
                        if (agl < chassisMinAgl) chassisMinAgl = agl;
                        if (agl > chassisMaxAgl) chassisMaxAgl = agl;
                    }
                    else
                    {
                        if (agl < nonChassisMinAgl) nonChassisMinAgl = agl;
                        if (agl > nonChassisMaxAgl) nonChassisMaxAgl = agl;
                    }
                }

                float fullSpan = expectedMaxAgl - expectedMinAgl;
                Assert.True((maxAgl - minAgl) >= fullSpan * 0.85f,
                    $"{map} Wave-0 gear stagger span too narrow: [{minAgl:F1}, {maxAgl:F1}] vs [{expectedMinAgl:F1}, {expectedMaxAgl:F1}]");
                Assert.True((chassisMaxAgl - chassisMinAgl) >= fullSpan * 0.50f,
                    $"{map} Wave-0 chassis stagger span too narrow: [{chassisMinAgl:F1}, {chassisMaxAgl:F1}]");
                Assert.True((nonChassisMaxAgl - nonChassisMinAgl) >= fullSpan * 0.80f,
                    $"{map} Wave-0 module/repair stagger span too narrow: [{nonChassisMinAgl:F1}, {nonChassisMaxAgl:F1}]");

                // Verify DropPodEvent & RemoteArenaSession replicate the exact staggered Y and item metadata
                using var remote = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, 1), callsign: $"Stagger_{map}");
                var launchedGearEvents = state.PodEvents
                    .Where(e => e.Kind == DropPodEventKind.PodLaunched && e.PodKind != OrbitalPodKind.Contender)
                    .ToList();
                Assert.Equal(gearPods.Count, launchedGearEvents.Count);
                foreach (var ev in launchedGearEvents)
                {
                    remote.ApplyReplicatedDropPodEventSmoothed(new DropPodEvent
                    {
                        EventId = ev.EventId,
                        Kind = (byte)ev.Kind,
                        WaveIndex = ev.WaveIndex,
                        PodId = ev.PodId,
                        PodKind = (byte)ev.PodKind,
                        ContenderId = ev.ContenderId,
                        X = ev.X,
                        Y = ev.Y,
                        Z = ev.Z,
                        VelX = ev.VelX,
                        VelY = ev.VelY,
                        VelZ = ev.VelZ,
                        NormalX = ev.SurfaceNormal.X,
                        NormalY = ev.SurfaceNormal.Y,
                        NormalZ = ev.SurfaceNormal.Z,
                        ChassisId = ev.ChassisId,
                        ModuleId = ev.ModuleId,
                        DropId = ev.DropId,
                        RespawnsClosed = ev.RespawnsClosed,
                        GearCount = ev.GearCount,
                        RespawnCount = ev.RespawnCount,
                        RepairKind = (byte)ev.RepairKind,
                        IsContested = ev.IsContested
                    });
                }

                foreach (var srcPod in gearPods)
                {
                    var repPod = remote.ActivePods.Single(p => p.PodId == srcPod.PodId);
                    Assert.InRange(MathF.Abs(repPod.Y - srcPod.Y), 0f, 0.01f);
                    Assert.Equal(srcPod.Chassis?.Id, repPod.Chassis?.Id);
                    Assert.Equal(srcPod.Module?.Id, repPod.Module?.Id);
                    Assert.Equal(srcPod.RepairKind, repPod.RepairKind);
                }

                // Step all Wave-0 pods to touchdown: zero NaNs, clean deceleration
                int landedGearCount = 0;
                float maxGearTouchdownSpeed = 0f;
                for (int t = 0; t < 2000 && state.OrbitalDrop.ActivePods.Count > 0; t++)
                {
                    state.Time += ArenaSession.FixedDt;
                    state.OrbitalDrop.Step(ArenaSession.FixedDt, state.DefaultDropSurfaceQuery, (pod, _) =>
                    {
                        Assert.True(float.IsFinite(pod.X) && float.IsFinite(pod.Y) && float.IsFinite(pod.Z),
                            $"Non-finite touchdown pose on {map} pod {pod.PodId}");
                        Assert.True(float.IsFinite(pod.TouchdownSpeed),
                            $"Non-finite touchdown speed on {map} pod {pod.PodId}");
                        if (pod.PodKind != OrbitalPodKind.Contender)
                        {
                            landedGearCount++;
                            if (pod.TouchdownSpeed > maxGearTouchdownSpeed)
                            {
                                maxGearTouchdownSpeed = pod.TouchdownSpeed;
                            }
                        }
                    });
                }

                Assert.Empty(state.OrbitalDrop.ActivePods);
                Assert.Equal(gearPods.Count, landedGearCount);
                Assert.InRange(maxGearTouchdownSpeed, 0.5f, 3.5f);

                // Wave 1+ gear pods remain unchanged at exact gearPreset.StartAltAgl
                var w1Chassis = state.OrbitalDrop.LaunchGearPod(1, 0f, 0f, Catalog.Condor, null, state.DefaultDropSurfaceQuery, isContested: true);
                var w1Module = state.OrbitalDrop.LaunchGearPod(1, 20f, 20f, null, Catalog.Recoilless, state.DefaultDropSurfaceQuery, isContested: true);
                var w2Repair = state.OrbitalDrop.LaunchGearPod(2, -20f, 20f, null, null, state.DefaultDropSurfaceQuery, FieldRepairKind.InstantCoreKit, isContested: true);
                Assert.InRange(MathF.Abs(w1Chassis.LastAgl - gearPreset.StartAltAgl), 0f, 0.05f);
                Assert.InRange(MathF.Abs(w1Module.LastAgl - gearPreset.StartAltAgl), 0f, 0.05f);
                Assert.InRange(MathF.Abs(w2Repair.LastAgl - gearPreset.StartAltAgl), 0f, 0.05f);

                _output.WriteLine($"{map}: Wave-0 gear AGL [{minAgl:F1}, {maxAgl:F1}]m (band [{expectedMinAgl:F1}, {expectedMaxAgl:F1}]m), maxTdSpeed={maxGearTouchdownSpeed:F2} m/s");
            }
        }
    }
}
