using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Threading;
using RustToDust.ArenaBench;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Common;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    [Collection("SionShockSolver")]
    public sealed class Cut12b3bThermalTests
    {
        private readonly ITestOutputHelper _output;

        public Cut12b3bThermalTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private static void IsolatePlayer(ArenaSession session, int playerId)
        {
            foreach (var c in session.State.Contenders)
            {
                if (c.Id == playerId) continue;
                c.Grid.ApplyHit(0f, 1f, 0.5f, 50000f, 0f);
                c.RespawnsRemaining = 0;
                c.Lifecycle = ContenderLifecycle.Eliminated;
            }
        }

        private static MountedModule FindFirstWeapon(ChassisGrid grid)
        {
            for (int i = 0; i < grid.Mounted.Count; i++)
            {
                if (grid.Mounted[i].Spec.Kind == HardpointKind.Weapon)
                {
                    return grid.Mounted[i];
                }
            }
            throw new InvalidOperationException("No weapon mounted on grid.");
        }

        private static MountedModule FindFirstEngine(ChassisGrid grid)
        {
            for (int i = 0; i < grid.Mounted.Count; i++)
            {
                if (grid.Mounted[i].Spec.Kind == HardpointKind.Engine)
                {
                    return grid.Mounted[i];
                }
            }
            throw new InvalidOperationException("No engine mounted on grid.");
        }

        [Fact]
        public void StarterJackal_SustainedFire_Crosses100CIn3Point5To5Point5Sec_AndLocksAround8To12Sec()
        {
            using var session = new ArenaSession(seed: 42, slot0Human: true, skipInitialDrop: true, recordStepEvents: true);
            var player = session.State.Contenders[0];
            IsolatePlayer(session, player.Id);
            session.SetContenderPose(player.Id, 0f, 0f, 0f);

            var weapon = FindFirstWeapon(player.Grid);
            var engine = FindFirstEngine(player.Grid);
            float timeTo100C = -1f;
            float timeToLockout = -1f;
            float lockoutStart = -1f;
            float firstLockoutDuration = -1f;
            float unlockTemp = -1f;
            int shotsFiredWhileLocked = 0;
            var stepEvents = new List<ISimEvent>(16);

            const int maxTicks = 15 * 60;
            for (int t = 1; t <= maxTicks; t++)
            {
                // Aim ahead along current facing and hold full throttle + sustained fire
                float aimX = player.X + MathF.Sin(player.Yaw) * 80f;
                float aimZ = player.Z + MathF.Cos(player.Yaw) * 80f;
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 1f,
                    Steer: 0f,
                    AimWorldX: aimX,
                    AimWorldZ: aimZ,
                    Fire: true,
                    Brake: false,
                    InteractPickup: false));

                bool wasLockedBeforeStep = weapon.ThermalLocked;
                session.Step();

                stepEvents.Clear();
                session.DrainStepEvents(stepEvents);
                if (wasLockedBeforeStep && weapon.ThermalLocked)
                {
                    for (int e = 0; e < stepEvents.Count; e++)
                    {
                        if (stepEvents[e] is ShotFiredEvent shot && !shot.IsSpectatorShooter && shot.ShooterId == player.Id)
                        {
                            shotsFiredWhileLocked++;
                        }
                    }
                }

                float simTime = t * ArenaSession.FixedDt;
                if (timeTo100C < 0f && weapon.CurrentTemp >= 100f)
                {
                    timeTo100C = simTime;
                }
                if (timeToLockout < 0f && weapon.ThermalLocked)
                {
                    timeToLockout = simTime;
                    lockoutStart = simTime;
                }
                if (lockoutStart > 0f && firstLockoutDuration < 0f && !weapon.ThermalLocked)
                {
                    firstLockoutDuration = simTime - lockoutStart;
                    unlockTemp = weapon.CurrentTemp;
                }
            }

            _output.WriteLine(
                $"Starter Jackal (CopperRad=54): t100C={timeTo100C:F2}s, tLock={timeToLockout:F2}s, " +
                $"firstLockDur={firstLockoutDuration:F2}s, unlockTemp={unlockTemp:F1}C, " +
                $"endWeaponTemp={weapon.CurrentTemp:F1}C, endEngineTemp={engine.CurrentTemp:F1}C");

            Assert.InRange(timeTo100C, 3.5f, 5.5f);
            Assert.InRange(timeToLockout, 8.0f, 12.0f);
            Assert.True(firstLockoutDuration >= 0.45f, $"Expected distinct lockout window >= 0.45s, got {firstLockoutDuration:F2}s");
            Assert.True(unlockTemp <= 130.5f, $"Expected lockout release <= 130C, got {unlockTemp:F1}C");
            Assert.Equal(0, shotsFiredWhileLocked);
        }

        [Fact]
        public void RadiatorTiers_NoRadiatorStallsFaster_GoldRadiatorSustains_AndBurstDisciplineAvoidsLockout()
        {
            static (float TimeTo100C, float TimeToLockout, float PeakWeaponTemp, float PeakEngineTemp) RunSustained(
                ModuleSpec? radiatorOverride,
                bool burstDiscipline)
            {
                using var session = new ArenaSession(seed: 42, slot0Human: true, skipInitialDrop: true);
                var player = session.State.Contenders[0];
                IsolatePlayer(session, player.Id);
                session.SetContenderPose(player.Id, 0f, 0f, 0f);

                // Configure radiator slot on starter Jackal
                var existingRad = player.Grid.GetMountedOn("hp.radiator.rear");
                if (existingRad is not null)
                {
                    player.Grid.Mounted.Remove(existingRad);
                }
                if (radiatorOverride is not null)
                {
                    Assert.True(player.Grid.TryMount(radiatorOverride, "hp.radiator.rear"));
                }
                else
                {
                    // Re-mount weapon to trigger RecalculateArmorAndThermal without radiator mass/conductivity
                    Assert.True(player.Grid.TryMount(Catalog.Mg762, "hp.weapon.roof"));
                }

                var weapon = FindFirstWeapon(player.Grid);
                var engine = FindFirstEngine(player.Grid);
                float t100 = -1f;
                float tLock = -1f;
                float peakW = 0f;
                float peakE = 0f;

                const int totalTicks = 15 * 60;
                for (int t = 1; t <= totalTicks; t++)
                {
                    float simTime = t * ArenaSession.FixedDt;
                    bool fire = !burstDiscipline || (simTime % 9.0f) < 4.5f;
                    float aimX = player.X + MathF.Sin(player.Yaw) * 80f;
                    float aimZ = player.Z + MathF.Cos(player.Yaw) * 80f;
                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: 1f,
                        Steer: 0f,
                        AimWorldX: aimX,
                        AimWorldZ: aimZ,
                        Fire: fire,
                        Brake: false,
                        InteractPickup: false));
                    session.Step();

                    if (weapon.CurrentTemp > peakW) peakW = weapon.CurrentTemp;
                    if (engine.CurrentTemp > peakE) peakE = engine.CurrentTemp;
                    if (t100 < 0f && weapon.CurrentTemp >= 100f) t100 = simTime;
                    if (tLock < 0f && weapon.ThermalLocked) tLock = simTime;
                }

                return (t100, tLock, peakW, peakE);
            }

            var noRad = RunSustained(radiatorOverride: null, burstDiscipline: false);
            var copper = RunSustained(radiatorOverride: Catalog.CopperRad, burstDiscipline: false);
            var gold = RunSustained(radiatorOverride: Catalog.GoldRadiator, burstDiscipline: false);
            var burst = RunSustained(radiatorOverride: Catalog.CopperRad, burstDiscipline: true);

            _output.WriteLine(
                $"NoRad:   t100={noRad.TimeTo100C:F2}s tLock={noRad.TimeToLockout:F2}s peakW={noRad.PeakWeaponTemp:F1}C peakE={noRad.PeakEngineTemp:F1}C");
            _output.WriteLine(
                $"Copper:  t100={copper.TimeTo100C:F2}s tLock={copper.TimeToLockout:F2}s peakW={copper.PeakWeaponTemp:F1}C peakE={copper.PeakEngineTemp:F1}C");
            _output.WriteLine(
                $"Gold:    t100={gold.TimeTo100C:F2}s tLock={gold.TimeToLockout:F2}s peakW={gold.PeakWeaponTemp:F1}C peakE={gold.PeakEngineTemp:F1}C");
            _output.WriteLine(
                $"Burst4.5:t100={burst.TimeTo100C:F2}s tLock={burst.TimeToLockout:F2}s peakW={burst.PeakWeaponTemp:F1}C peakE={burst.PeakEngineTemp:F1}C");

            Assert.True(noRad.TimeToLockout > 0f && copper.TimeToLockout > 0f);
            Assert.True(noRad.TimeToLockout < copper.TimeToLockout - 1.0f,
                $"Expected uncooled Jackal ({noRad.TimeToLockout:F2}s) to stall faster than CopperRad ({copper.TimeToLockout:F2}s)");
            Assert.True(gold.TimeToLockout < 0f,
                $"Expected GoldRadiator to sustain 15s fire without lockout, but locked at {gold.TimeToLockout:F2}s");
            Assert.True(gold.PeakEngineTemp < copper.PeakEngineTemp - 15f,
                $"Expected GoldRadiator to keep engine significantly cooler ({gold.PeakEngineTemp:F1}C vs {copper.PeakEngineTemp:F1}C)");
            Assert.True(burst.TimeToLockout < 0f,
                $"Expected disciplined 4.5s bursts with CopperRad to avoid lockout, but locked at {burst.TimeToLockout:F2}s");
        }

        [Fact]
        public void WeaponThermalLockout_Enforces25DegreeHysteresis_WithoutStutter_AndInstantCoreKitUnlocks()
        {
            using var session = new ArenaSession(seed: 42, slot0Human: true, skipInitialDrop: true, recordStepEvents: true);
            var player = session.State.Contenders[0];
            IsolatePlayer(session, player.Id);
            session.SetContenderPose(player.Id, 0f, 0f, 0f);

            var weapon = FindFirstWeapon(player.Grid);
            float expectedRelease = MathF.Max(
                weapon.Spec.OptimalTemp + weapon.Spec.PlateauWidth * 0.5f,
                weapon.Spec.MaxTemp - ChassisGrid.WeaponLockoutDropCelsius);
            Assert.Equal(130f, expectedRelease, precision: 2);

            // Force weapon into lockout (> MaxTemp)
            player.Grid.InjectHardpointHeat(weapon.HardpointId, 1200f);
            player.Grid.StepHeat(ArenaSession.FixedDt);
            Assert.True(weapon.ThermalLocked);
            Assert.True(weapon.CurrentTemp > weapon.Spec.MaxTemp);

            // Hold fire continuously while cooling across the hysteresis band (152C -> 130C)
            var stepEvents = new List<ISimEvent>(16);
            session.DrainStepEvents(stepEvents);

            int hysteresisTicksWithPerfAboveZero = 0;
            int illegalShotsInHysteresis = 0;
            bool resumedAfterUnlock = false;

            for (int t = 0; t < 12 * 60; t++)
            {
                float aimX = player.X + MathF.Sin(player.Yaw) * 80f;
                float aimZ = player.Z + MathF.Cos(player.Yaw) * 80f;
                session.SetHumanInput(0, new PlayerInput(0f, 0f, aimX, aimZ, Fire: true, Brake: true, InteractPickup: false));

                bool lockedBefore = weapon.ThermalLocked;
                float tempBefore = weapon.CurrentTemp;
                if (lockedBefore && weapon.CurrentPerformance > 0.05f && tempBefore > expectedRelease)
                {
                    hysteresisTicksWithPerfAboveZero++;
                }

                session.Step();
                stepEvents.Clear();
                session.DrainStepEvents(stepEvents);

                bool shotFired = false;
                for (int e = 0; e < stepEvents.Count; e++)
                {
                    if (stepEvents[e] is ShotFiredEvent shot && !shot.IsSpectatorShooter && shot.ShooterId == player.Id)
                    {
                        shotFired = true;
                        break;
                    }
                }

                if (lockedBefore && weapon.ThermalLocked && shotFired)
                {
                    illegalShotsInHysteresis++;
                }
                if (!weapon.ThermalLocked && shotFired)
                {
                    resumedAfterUnlock = true;
                    break;
                }
            }

            Assert.True(hysteresisTicksWithPerfAboveZero >= 10,
                $"Expected multiple ticks inside hysteresis band (perf>0.05 yet locked), got {hysteresisTicksWithPerfAboveZero}");
            Assert.Equal(0, illegalShotsInHysteresis);
            Assert.True(resumedAfterUnlock, "Expected weapon to resume firing once cooled below hysteresis release threshold");

            // Now lock weapon right near MaxTemp (~153C) and prove InstantCoreKit (-25C purge) clears ThermalLocked immediately!
            var hp = player.Grid.FindHardpoint(weapon.HardpointId)!;
            for (int dy = 0; dy < hp.Height; dy++)
            {
                for (int dx = 0; dx < hp.Width; dx++)
                {
                    player.Grid.Temperature[hp.X + dx, hp.Y + dy] = 153f;
                }
            }
            player.Grid.StepHeat(0.001f);
            Assert.True(weapon.ThermalLocked);

            player.Grid.ApplyProportionalRepair(
                MatchState.InstantCoreKitCoreFraction,
                MatchState.InstantCoreKitArmorFraction,
                MatchState.InstantCoreKitCooldownCelsius);
            Assert.True(weapon.CurrentTemp <= expectedRelease, $"Expected <= {expectedRelease}C after InstantCoreKit, got {weapon.CurrentTemp:F1}C");
            Assert.False(weapon.ThermalLocked, "Expected InstantCoreKit -25C purge to immediately clear ThermalLocked");
        }

        [Theory]
        [InlineData("jackal", MobilityKind.Wheeled)]
        [InlineData("ferret", MobilityKind.Tracked)]
        [InlineData("kestrel", MobilityKind.Walker)]
        [InlineData("hornet", MobilityKind.Vtol)]
        public void EngineOverheat_SagsSteadyStateHorizontalSpeedAcrossAllFourMobilityTypes(string chassisId, MobilityKind expectedMobility)
        {
            static float MeasureSteadySpeed(string id, bool overheatEngine)
            {
                using var session = new ArenaSession(seed: 42, slot0Human: true, skipInitialDrop: true);
                var player = session.State.Contenders[0];
                IsolatePlayer(session, player.Id);

                Assert.True(Catalog.TryGetChassisSpecOrExemplar(id, out var spec));
                if (!string.Equals(player.Grid.Spec.Id, spec.Id, StringComparison.Ordinal))
                {
                    session.SetContenderPose(player.Id, 0f, 0f, 0f);
                    session.State.SpawnChassisDrop(0f, 0f, spec);
                    Assert.True(session.TrySwapNearbyChassis(0));
                }

                // Pick a clear open flat corridor (zero mesa walls along 300m flight/drive path)
                float startX = 0f;
                float startZ = -60f;
                float yaw = 0f;
                if (spec.IsVtol)
                {
                    // Find an open heading from origin with low terrain variation over 260m
                    float bestRange = float.PositiveInfinity;
                    for (int a = 0; a < 16; a++)
                    {
                        float candYaw = (a / 16f) * MathF.Tau;
                        float sx = MathF.Sin(candYaw);
                        float sz = MathF.Cos(candYaw);
                        float minH = float.PositiveInfinity;
                        float maxH = float.NegativeInfinity;
                        for (float d = 0f; d <= 260f; d += 10f)
                        {
                            float h = session.State.Terrain.SampleHeight(sx * d, sz * d);
                            if (h < minH) minH = h;
                            if (h > maxH) maxH = h;
                        }
                        if (maxH - minH < bestRange)
                        {
                            bestRange = maxH - minH;
                            yaw = candYaw;
                        }
                    }
                    startX = 0f;
                    startZ = 0f;
                }

                session.SetContenderPose(player.Id, startX, startZ, yaw);
                if (spec.IsVtol)
                {
                    session.SetContenderPose(player.Id, startX, startZ, yaw, vtolHoverAgl: 14f);
                }

                var engine = FindFirstEngine(player.Grid);
                var engineHp = player.Grid.FindHardpoint(engine.HardpointId)!;

                float speedSum = 0f;
                int speedSamples = 0;

                // Run long enough for both cool and 0.25x-thrust overheated vehicles to reach steady cruise speed
                int totalTicks = spec.IsVtol ? 540 : 720;
                int sampleStart = spec.IsVtol ? 420 : 600;
                for (int t = 0; t < totalTicks; t++)
                {
                    // Pin engine temp cleanly: optimal plateau (perf 1.0) vs overheated (> MaxTemp -> perf 0.0)
                    float targetTemp = overheatEngine ? engine.Spec.MaxTemp + 15f : engine.Spec.OptimalTemp;
                    for (int dy = 0; dy < engineHp.Height; dy++)
                    {
                        for (int dx = 0; dx < engineHp.Width; dx++)
                        {
                            if (player.Grid.Spec.IsActive(engineHp.X + dx, engineHp.Y + dy))
                            {
                                player.Grid.Temperature[engineHp.X + dx, engineHp.Y + dy] = targetTemp;
                            }
                        }
                    }

                    session.SetHumanInput(0, new PlayerInput(
                        Throttle: 1f,
                        Steer: 0f,
                        AimWorldX: player.X + MathF.Sin(yaw) * 100f,
                        AimWorldZ: player.Z + MathF.Cos(yaw) * 100f,
                        Fire: false,
                        Brake: false,
                        InteractPickup: false));
                    session.Step();

                    if (t >= sampleStart)
                    {
                        float hSpd = MathF.Sqrt(player.VelX * player.VelX + player.VelZ * player.VelZ);
                        speedSum += hSpd;
                        speedSamples++;
                    }
                }

                if (overheatEngine)
                {
                    Assert.True(player.Grid.ComputeEngineThermalPerformance() <= 0.05f);
                    Assert.InRange(player.Grid.ComputeEngineSpeedFactor(), 0.54f, 0.58f);
                }
                else
                {
                    Assert.True(player.Grid.ComputeEngineThermalPerformance() >= 0.95f);
                    Assert.InRange(player.Grid.ComputeEngineSpeedFactor(), 0.97f, 1.01f);
                }

                return speedSum / Math.Max(1, speedSamples);
            }

            Assert.True(Catalog.TryGetChassisSpecOrExemplar(chassisId, out var chassisSpec));
            Assert.Equal(expectedMobility, chassisSpec.Mobility);

            float coolSpeed = MeasureSteadySpeed(chassisId, overheatEngine: false);
            float hotSpeed = MeasureSteadySpeed(chassisId, overheatEngine: true);
            float ratio = hotSpeed / MathF.Max(0.01f, coolSpeed);

            _output.WriteLine($"{chassisId} ({expectedMobility}): cool={coolSpeed:F2} m/s, hot={hotSpeed:F2} m/s, ratio={ratio:F3}");

            Assert.True(coolSpeed > 12f, $"Expected {chassisId} cool speed > 12 m/s, got {coolSpeed:F2}");
            Assert.InRange(ratio, 0.45f, 0.68f);
        }

        [Fact]
        public void CorePvsReplication_MirrorsThermalLockedBitWithoutExtraBytes()
        {
            Assert.Equal(14, ServerMatchHost.ProtocolVersion);

            using var host = new ServerMatchHost(IPAddress.Loopback, port: 0, seed: 42, mapKind: ArenaMapKind.Desert);
            using var remote = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "ThermalClient");
            IClientArenaSession remoteIface = remote;

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            for (int t = 0; t < 40 && !remote.IsJoined; t++)
            {
                host.StepOnce(nowMs + t * 16);
                remoteIface.BeginRenderFrame(1.0 / 60.0, 1.0f);
                Thread.Sleep(2);
            }
            Assert.True(remote.IsJoined, "Expected RemoteArenaSession to join loopback ServerMatchHost");

            var serverLocal = host.Session.State.Contenders[remote.LocalContenderId];
            var serverWeapon = FindFirstWeapon(serverLocal.Grid);
            int weaponIdx = serverLocal.Grid.Mounted.IndexOf(serverWeapon);
            Assert.True(weaponIdx >= 0);

            // Heat server weapon past MaxTemp so ThermalLocked = true
            var hp = serverLocal.Grid.FindHardpoint(serverWeapon.HardpointId)!;
            for (int dy = 0; dy < hp.Height; dy++)
            {
                for (int dx = 0; dx < hp.Width; dx++)
                {
                    serverLocal.Grid.Temperature[hp.X + dx, hp.Y + dy] = serverWeapon.Spec.MaxTemp + 10f;
                }
            }
            serverLocal.Grid.StepHeat(0.001f);
            Assert.True(serverWeapon.ThermalLocked);

            // Verify CorePvs packet encoding directly carries ThermalLocked in bit 7 within MTU
            byte[] encoded = SnapshotCodec.EncodeCorePvs(
                matchGeneration: 1,
                snapshotSeq: 10,
                simTick: 100,
                simTime: 2f,
                ackedInputSeq: 1,
                echoSendMs: 0,
                safeRadius: 400f,
                phase: MatchPhase.Active,
                winnerContenderId: null,
                detectedByCount: 0,
                contenderPvsMask: 0,
                localContender: serverLocal,
                localAngVel: Vector3.Zero,
                pvsContenders: Array.Empty<NetContenderState>(),
                pvsWalkers: Array.Empty<NetWalkerEntry>(),
                combatSpectators: Array.Empty<NetSpectatorState>(),
                out _,
                currentWaveIndex: 0,
                nextWaveAtTick: 5100,
                respawnCutoffReached: false,
                localPodPhase: OrbitalPodPhase.Popped);
            Assert.True(encoded.Length <= SnapshotCodec.MaxLatestPayloadBytes);
            Assert.True(SnapshotCodec.TryDecodeCorePvs(encoded, out var decoded));
            Assert.True(decoded.LocalMountedThermalLocked[weaponIdx]);

            // Pump network until remote mirrors ThermalLocked == true
            bool observedLocked = false;
            for (int t = 0; t < 30; t++)
            {
                for (int dy = 0; dy < hp.Height; dy++)
                {
                    for (int dx = 0; dx < hp.Width; dx++)
                    {
                        serverLocal.Grid.Temperature[hp.X + dx, hp.Y + dy] = serverWeapon.Spec.MaxTemp + 10f;
                    }
                }
                host.StepOnce(nowMs + 1000 + t * 16);
                remoteIface.BeginRenderFrame(1.0 / 60.0, 1.0f);
                if (weaponIdx < remote.LocalContender.Grid.Mounted.Count &&
                    remote.LocalContender.Grid.Mounted[weaponIdx].ThermalLocked)
                {
                    observedLocked = true;
                    break;
                }
                Thread.Sleep(2);
            }
            Assert.True(observedLocked, "Expected RemoteArenaSession to mirror ThermalLocked=true from CorePvs");

            // Cool below release temp on server -> verify remote mirrors ThermalLocked == false
            bool observedUnlocked = false;
            for (int t = 0; t < 30; t++)
            {
                for (int dy = 0; dy < hp.Height; dy++)
                {
                    for (int dx = 0; dx < hp.Width; dx++)
                    {
                        serverLocal.Grid.Temperature[hp.X + dx, hp.Y + dy] = ChassisGrid.AmbientTemp;
                    }
                }
                serverLocal.Grid.StepHeat(0.001f);
                host.StepOnce(nowMs + 2000 + t * 16);
                remoteIface.BeginRenderFrame(1.0 / 60.0, 1.0f);
                if (weaponIdx < remote.LocalContender.Grid.Mounted.Count &&
                    !remote.LocalContender.Grid.Mounted[weaponIdx].ThermalLocked)
                {
                    observedUnlocked = true;
                    break;
                }
                Thread.Sleep(2);
            }
            Assert.True(observedUnlocked, "Expected RemoteArenaSession to mirror ThermalLocked=false after cooling");
        }

        [Fact]
        public void BotThermalController_CyclesOffLockedGroup_AndFlagsAllHotWhenSoleWeaponLocked()
        {
            var ctrl = new BotThermalController();
            var self = new BotSelfState(
                SlotId: 0, SquadId: 0, SquadSize: 1, SquadRank: 0,
                Lifecycle: ContenderLifecycle.Active, RespawnsRemaining: 0, Kills: 0,
                Position: Vector3.Zero, Velocity: Vector3.Zero, Rotation: Quaternion.Identity,
                Yaw: 0f, Speed: 0f, Chassis: Catalog.Anvil,
                CoreHp: 300f, MaxCoreHp: 300f, TotalArmorRatio: 1f, MaxThermalRatio: 0.90f,
                LegIntegrity: 1f, LoadoutVersion: 1, DamageVersion: 1,
                AimX: 0f, AimY: 1f, AimZ: 80f, DetectedByCount: 0,
                AllWeaponsOutOfArc: false, InArcWeaponCount: 2, OutOfArcWeaponCount: 0, DisabledWeaponCount: 0,
                TargetHoverAltY: 0f, InDropPod: false, PodPhase: OrbitalPodPhase.Popped, PodWaveIndex: 0,
                PodPosition: Vector3.Zero, PodVelocity: Vector3.Zero, PodYaw: 0f,
                PodLookForward: Vector2.UnitY, PodLastAgl: 0f, PodTargetX: 0f, PodTargetZ: 0f,
                AllowFlatRoofLanding: false);

            // Case 1: G1 is thermally locked (even with CurrentPerformance > 0.05 inside hysteresis), G2 is cool
            var mixedMounted = new[]
            {
                new BotMountedSlot("hp.w1", Catalog.Autocannon, 0f, 150f, 0.35f, true, -15f, 45f, 0x01, ThermalLocked: true),
                new BotMountedSlot("hp.w2", Catalog.Mg762, 0f, 55f, 1.0f, true, -15f, 45f, 0x02, ThermalLocked: false)
            };
            var obsMixed = new BotObservation { Self = self, Mounted = mixedMounted };

            var planMixed = ctrl.Evaluate(in obsMixed, targetDist: 90f, aimPitchDeg: 0f, holdRatio: 0.90f, resumeRatio: 0.70f, killPush: false);
            Assert.True(planMixed.AnyWeaponToFire);
            Assert.Equal((byte)0x02, planMixed.FireGroupMask);
            Assert.False(planMixed.AllUsableWeaponsHot);

            // BotBallistics must also skip locked G1 and select G2
            var best = BotBallistics.SelectBestWeapon(mixedMounted, targetDist: 90f, pitchDeg: 0f);
            Assert.True(best.HasValue);
            Assert.Equal("hp.w2", best.Value.HardpointId);

            // Case 2: Sole weapon is thermally locked -> must hold fire and report AllUsableWeaponsHot == true
            var soleLocked = new[]
            {
                new BotMountedSlot("hp.w1", Catalog.Mg762, 0f, 140f, 0.27f, true, -15f, 45f, 0x01, ThermalLocked: true)
            };
            var obsLocked = new BotObservation { Self = self, Mounted = soleLocked };
            var planLocked = ctrl.Evaluate(in obsLocked, targetDist: 90f, aimPitchDeg: 0f, holdRatio: 0.90f, resumeRatio: 0.70f, killPush: false);
            Assert.False(planLocked.AnyWeaponToFire);
            Assert.Equal((byte)0, planLocked.FireGroupMask);
            Assert.True(planLocked.AllUsableWeaponsHot);
            Assert.Null(BotBallistics.SelectBestWeapon(soleLocked, targetDist: 90f, pitchDeg: 0f));
        }

        [Fact]
        public void LiveBotCombat_ArenaBench_ExercisesThermalCycling_WithPositiveHeatStalls()
        {
            string[] roster =
            {
                "utility__thermal_brawler",
                "utility__kite_sniper",
                "utility__zone_controller",
                "goap__thermal_brawler",
                "goap__flank_ambush",
                "goap__salvage_scavenger",
                "bt__flank_ambush",
                "bt__kite_sniper",
                "bt__zone_controller",
                "v0_baseline",
                "simple_tuned",
                "utility__thermal_brawler"
            };

            int totalHeatStalls = 0;
            int totalSlots = 0;
            float totalDamage = 0f;

            foreach (int seed in new[] { 42, 77 })
            {
                var fixture = new MatchFixture(
                    FixtureIndex: seed,
                    MapKind: ArenaMapKind.Desert,
                    Seed: seed,
                    SquadSize: 1,
                    WithDrop: false,
                    SlotBotIds: roster,
                    SquadBotIds: roster);

                var res = MatchRunner.RunFixture(fixture, BotRegistry.Create, maxSimSeconds: 120f);
                foreach (var slot in res.SlotResults)
                {
                    totalHeatStalls += slot.HeatStalls;
                    totalDamage += slot.DamageDealt;
                    totalSlots++;
                }
            }

            double avgHeatStalls = totalHeatStalls / (double)Math.Max(1, totalSlots);
            _output.WriteLine(
                $"ArenaBench 2x12 Desert (120s): totalHeatStalls={totalHeatStalls}, avgHeatStalls={avgHeatStalls:F2}/slot, totalDmg={totalDamage:F0}");

            Assert.True(totalHeatStalls > 0,
                $"Expected live bot combat to exercise thermal layer (totalHeatStalls > 0), got {totalHeatStalls}");
            Assert.True(avgHeatStalls >= 0.25,
                $"Expected meaningful avgHeatStalls >= 0.25/slot across live combat, got {avgHeatStalls:F2}");
        }

        [Fact]
        public void Anvil_NineMountedModules_CorePvsMirrorsIndex8WeaponLockoutAndEngineSagParity()
        {
            Assert.Equal(14, ServerMatchHost.ProtocolVersion);
            Assert.Equal(9, Catalog.Anvil.Hardpoints.Length);

            static ModuleSpec DefaultModuleFor(HardpointKind kind) => kind switch
            {
                HardpointKind.Weapon => Catalog.Mg762,
                HardpointKind.Engine => Catalog.DieselCore,
                HardpointKind.Radiator => Catalog.CopperRad,
                HardpointKind.Armor => Catalog.WeldedPlate,
                _ => throw new InvalidOperationException($"Unexpected hardpoint kind {kind}")
            };

            static void MountAllNineWithLastKind(ChassisGrid grid, HardpointKind lastKind)
            {
                grid.SwapChassis(Catalog.Anvil, initialArmorRatio: 1f);
                grid.Mounted.Clear();
                grid.Cargo.Clear();

                HardpointSpec? deferred = null;
                foreach (var hp in Catalog.Anvil.Hardpoints)
                {
                    if (deferred is null && hp.Kind == lastKind)
                    {
                        deferred = hp;
                        continue;
                    }
                    Assert.True(grid.TryMount(DefaultModuleFor(hp.Kind), hp.Id), $"Failed to mount {hp.Id}");
                }
                Assert.NotNull(deferred);
                Assert.True(grid.TryMount(DefaultModuleFor(deferred!.Kind), deferred.Id), $"Failed to mount index-8 {deferred.Id}");
                Assert.Equal(9, grid.Mounted.Count);
                Assert.Equal(lastKind, grid.Mounted[8].Spec.Kind);
            }

            // Subcase A: 9-module Anvil with Weapon at index 8 -> full loopback ServerMatchHost + RemoteArenaSession
            using (var host = new ServerMatchHost(IPAddress.Loopback, port: 0, seed: 42, mapKind: ArenaMapKind.Desert))
            using (var remote = new RemoteArenaSession(new IPEndPoint(IPAddress.Loopback, host.BoundPort), host.LocalPeerId, "AnvilIndex8Client"))
            {
                IClientArenaSession remoteIface = remote;
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                for (int t = 0; t < 40 && !remote.IsJoined; t++)
                {
                    host.StepOnce(nowMs + t * 16);
                    remoteIface.BeginRenderFrame(1.0 / 60.0, 1.0f);
                    Thread.Sleep(2);
                }
                Assert.True(remote.IsJoined);

                var serverLocal = host.Session.State.Contenders[remote.LocalContenderId];
                MountAllNineWithLastKind(serverLocal.Grid, HardpointKind.Weapon);
                serverLocal.LoadoutVersion++;

                // Replicate loadout to remote first via EntitySync / Loadout event
                var mountedDto = serverLocal.Grid.Mounted
                    .Select(m => (m.Spec.Id, m.HardpointId, m.FireGroupMask))
                    .ToList();
                remote.LocalContender.Grid.ApplyReplicatedLoadout(
                    Catalog.Anvil,
                    serverLocal.Grid.CoreHp,
                    serverLocal.Grid.MaxCoreHp,
                    serverLocal.Grid.QuantizeArmorBytes(),
                    mountedDto,
                    cargoIds: null,
                    id => Catalog.AllModules.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal)));
                Assert.Equal(9, remote.LocalContender.Grid.Mounted.Count);

                // Cook weapon at index 8 past MaxTemp
                var idx8Weapon = serverLocal.Grid.Mounted[8];
                var hp8 = serverLocal.Grid.FindHardpoint(idx8Weapon.HardpointId)!;
                for (int dy = 0; dy < hp8.Height; dy++)
                {
                    for (int dx = 0; dx < hp8.Width; dx++)
                    {
                        serverLocal.Grid.Temperature[hp8.X + dx, hp8.Y + dy] = idx8Weapon.Spec.MaxTemp + 12f;
                    }
                }
                serverLocal.Grid.StepHeat(0.001f);
                Assert.True(idx8Weapon.ThermalLocked);

                // Verify direct CorePvs encoding includes all 9 modules and stays well within MTU
                byte[] pktBytes = SnapshotCodec.EncodeCorePvs(
                    matchGeneration: 1, snapshotSeq: 20, simTick: 200, simTime: 3f, ackedInputSeq: 1,
                    echoSendMs: 0, safeRadius: 400f, phase: MatchPhase.Active, winnerContenderId: null,
                    detectedByCount: 0, contenderPvsMask: 0, localContender: serverLocal, localAngVel: Vector3.Zero,
                    pvsContenders: Array.Empty<NetContenderState>(), pvsWalkers: Array.Empty<NetWalkerEntry>(),
                    combatSpectators: Array.Empty<NetSpectatorState>(), out _);
                Assert.True(pktBytes.Length <= SnapshotCodec.MaxLatestPayloadBytes,
                    $"9-module Anvil CorePvs exceeded MTU: {pktBytes.Length} > {SnapshotCodec.MaxLatestPayloadBytes}");
                Assert.True(SnapshotCodec.TryDecodeCorePvs(pktBytes, out var decoded));
                Assert.Equal(9, decoded.LocalMountedTemps.Length);
                Assert.Equal(9, decoded.LocalMountedThermalLocked.Length);
                Assert.True(decoded.LocalMountedTemps[8] >= idx8Weapon.Spec.MaxTemp);
                Assert.True(decoded.LocalMountedThermalLocked[8]);

                bool remoteMirroredIdx8Lock = false;
                for (int t = 0; t < 30; t++)
                {
                    for (int dy = 0; dy < hp8.Height; dy++)
                    {
                        for (int dx = 0; dx < hp8.Width; dx++)
                        {
                            serverLocal.Grid.Temperature[hp8.X + dx, hp8.Y + dy] = idx8Weapon.Spec.MaxTemp + 12f;
                        }
                    }
                    serverLocal.Grid.StepHeat(0.001f);
                    host.StepOnce(nowMs + 1000 + t * 16);
                    remoteIface.BeginRenderFrame(1.0 / 60.0, 1.0f);
                    if (remote.LocalContender.Grid.Mounted.Count == 9 &&
                        remote.LocalContender.Grid.Mounted[8].ThermalLocked &&
                        remote.LocalContender.Grid.Mounted[8].CurrentTemp >= idx8Weapon.Spec.MaxTemp)
                    {
                        remoteMirroredIdx8Lock = true;
                        break;
                    }
                    Thread.Sleep(2);
                }
                Assert.True(remoteMirroredIdx8Lock, "Expected RemoteArenaSession to mirror index-8 Anvil weapon ThermalLocked & Temp");

                // Subcase B: 9-module Anvil with Engine at index 8 -> verify ComputeEngineSpeedFactor() parity!
                MountAllNineWithLastKind(serverLocal.Grid, HardpointKind.Engine);
                var mountedEngineDto = serverLocal.Grid.Mounted
                    .Select(m => (m.Spec.Id, m.HardpointId, m.FireGroupMask))
                    .ToList();
                remote.LocalContender.Grid.ApplyReplicatedLoadout(
                    Catalog.Anvil,
                    serverLocal.Grid.CoreHp,
                    serverLocal.Grid.MaxCoreHp,
                    serverLocal.Grid.QuantizeArmorBytes(),
                    mountedEngineDto,
                    cargoIds: null,
                    id => Catalog.AllModules.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.Ordinal)));

                var idx8Engine = serverLocal.Grid.Mounted[8];
                var engHp8 = serverLocal.Grid.FindHardpoint(idx8Engine.HardpointId)!;
                bool remoteMirroredEngineSag = false;
                for (int t = 0; t < 30; t++)
                {
                    for (int dy = 0; dy < engHp8.Height; dy++)
                    {
                        for (int dx = 0; dx < engHp8.Width; dx++)
                        {
                            serverLocal.Grid.Temperature[engHp8.X + dx, engHp8.Y + dy] = idx8Engine.Spec.MaxTemp + 15f;
                        }
                    }
                    serverLocal.Grid.StepHeat(0.001f);
                    host.StepOnce(nowMs + 2000 + t * 16);
                    remoteIface.BeginRenderFrame(1.0 / 60.0, 1.0f);
                    float serverSag = serverLocal.Grid.ComputeEngineSpeedFactor();
                    float clientSag = remote.LocalContender.Grid.ComputeEngineSpeedFactor();
                    if (serverSag <= 0.56f && MathF.Abs(serverSag - clientSag) <= 0.02f)
                    {
                        remoteMirroredEngineSag = true;
                        break;
                    }
                    Thread.Sleep(2);
                }
                Assert.True(remoteMirroredEngineSag,
                    $"Expected index-8 Anvil engine sag parity: server={serverLocal.Grid.ComputeEngineSpeedFactor():F3}, client={remote.LocalContender.Grid.ComputeEngineSpeedFactor():F3}");
            }
        }
    }
}
