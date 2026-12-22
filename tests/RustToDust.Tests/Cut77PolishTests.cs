using System;
using System.Linq;
using RustToDust.Core;
using RustToDust.Ymir;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class Cut77PolishTests
    {
        [Fact]
        public void BroadcastOverheat_EnforcesFifteenSecondPerActorCooldown()
        {
            var feed = new BroadcastFeed();
            feed.BindContenderNameLookup(id => id == 3 ? "IRONMAW" : "KESTREL");
            feed.EmitOverheat(timestamp: 1.0f, contenderId: 3);
            Assert.Single(feed.Lines);
            Assert.Contains("thermal plateau", feed.Lines[^1].Text, StringComparison.OrdinalIgnoreCase);

            // Repeat triggers within 15s for same contenderId must be suppressed (stops 6x-in-6s spam)
            for (float t = 2.0f; t <= 15.5f; t += 1.0f)
            {
                feed.EmitOverheat(timestamp: t, contenderId: 3);
            }
            Assert.Single(feed.Lines);

            // A different contenderId is not blocked by actor 3's cooldown
            feed.EmitOverheat(timestamp: 5.0f, contenderId: 7);
            Assert.Equal(2, feed.Lines.Count);

            // Actor 3 is allowed again after >= 15.0s elapsed
            feed.EmitOverheat(timestamp: 16.05f, contenderId: 3);
            Assert.Equal(3, feed.Lines.Count);
        }

        [Fact]
        public void BroadcastQuickBolt_HumanizesInternalHardpointIds()
        {
            var feed = new BroadcastFeed();
            feed.BindContenderNameLookup(_ => "VANDAL");
            string[] rawIds =
            {
                "hp.weapon.turret",
                "hp.weapon.main",
                "hp.weapon.sponson_l",
                "hp.weapon.sponson_r",
                "hp.weapon.chin",
                "hp.weapon.wing_l",
                "hp.weapon.wing_r",
                "hp.engine.main",
                "hp.rad.rear"
            };

            for (int i = 0; i < rawIds.Length; i++)
            {
                feed.EmitQuickBolt(timestamp: i + 1f, contenderId: 0, moduleName: "Twin 20mm", hardpointId: rawIds[i]);
            }

            Assert.Equal(rawIds.Length, feed.Lines.Count);
            foreach (var item in feed.Lines)
            {
                Assert.DoesNotContain("hp.", item.Text, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("_", item.Text, StringComparison.Ordinal);
            }
            Assert.Contains("turret", feed.Lines[0].Text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("main mount", feed.Lines[1].Text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("left sponson", feed.Lines[2].Text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("right sponson", feed.Lines[3].Text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("chin mount", feed.Lines[4].Text, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData(ArenaMapKind.Desert)]
        [InlineData(ArenaMapKind.Sion)]
        public void OrbitalDropPod_HorizontalSpeedClampedTo45Mps(ArenaMapKind mapKind)
        {
            using var session = new ArenaSession(seed: 123, mapKind: mapKind, skipInitialDrop: true);
            var terrain = session.State.Terrain;
            var preset = OrbitalPodPreset.GetContender(mapKind);
            var pod = new OrbitalPod
            {
                PodId = 101,
                PodKind = OrbitalPodKind.Contender,
                MapKind = mapKind,
                Phase = OrbitalPodPhase.Freefall,
                X = 0f,
                Y = terrain.SampleHeight(0f, 0f) + 1250f,
                Z = 0f,
                VelY = preset.InitialVelY,
                LookForwardX = 0.7071f,
                LookForwardZ = 0.7071f,
                SteerForwardCmd = 1f,
                SteerRightCmd = 1f
            };

            float maxHoriz = 0f;
            for (int t = 0; t < 400; t++)
            {
                OrbitalDropKinematics.StepPod(
                    pod,
                    ArenaSession.FixedDt,
                    terrain,
                    session.QueryDropSurface,
                    session.State.FindClearDropPoint,
                    out _,
                    out _);
                float h = MathF.Sqrt(pod.VelX * pod.VelX + pod.VelZ * pod.VelZ);
                if (h > maxHoriz)
                {
                    maxHoriz = h;
                }
                if (pod.Phase != OrbitalPodPhase.Freefall)
                {
                    break;
                }
            }

            Assert.True(maxHoriz <= OrbitalDropKinematics.MaxContenderHorizontalSpeedMps + 0.05f,
                $"Expected contender drop pod horizontal speed <= {OrbitalDropKinematics.MaxContenderHorizontalSpeedMps:F1} m/s, got {maxHoriz:F2} m/s on {mapKind}");
        }

        [Fact]
        public void EngineThermal_ColdSpawnAndNormalCruise_StayCoolAndNeverTriggerEngHotOrRedGlow()
        {
            // 1. Cold spawn check (TurboCore & NobleCore start at 20C < OptimalTemp plateau; must NOT trigger ENG HOT!)
            foreach (var engine in new[] { Catalog.DieselCore, Catalog.TurboCore, Catalog.NobleCore })
            {
                var grid = new ChassisGrid(Catalog.Jackal);
                var engineHp = grid.Spec.Hardpoints.First(hp => hp.Kind == HardpointKind.Engine);
                Assert.True(grid.TryMount(engine, engineHp.Id));
                Assert.False(grid.IsEngineOverheating(0.70f),
                    $"False ENG HOT at t=0.0s cold spawn on engine {engine.Id} (perf={grid.ComputeEngineThermalPerformance():F3})");
                Assert.Equal(0f, grid.ComputeMaxHullHeatGlowRatio());
            }

            // 2. Live normal driving in ArenaSession stays net-cool without ENG HOT or chassis red glow
            using var session = new ArenaSession(seed: 77, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var player = session.State.Contenders[0];
            player.IsHuman = true;
            session.SetContenderPose(0, 0f, 0f, 0f);

            for (int t = 0; t < 240; t++) // 4 seconds full forward driving on TurboCore/DieselCore
            {
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 1f,
                    Steer: 0f,
                    AimWorldX: player.X,
                    AimWorldZ: player.Z + 100f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false));
                session.Step();
            }

            Assert.False(player.Grid.IsEngineOverheating(0.70f),
                $"Normal Jackal cruising tripped ENG HOT (maxThermal={player.MaxThermalRatio:F3}, engPerf={player.Grid.ComputeEngineThermalPerformance():F3})");
            Assert.Equal(0f, player.Grid.ComputeMaxHullHeatGlowRatio());

            // 2b. Even a hot-tier TurboCore cruising for 10 seconds must stay below ENG HOT & chassis red glow
            string turboHp = player.Grid.Spec.Hardpoints.First(hp => hp.Kind == HardpointKind.Engine).Id;
            player.Grid.TryMount(Catalog.TurboCore, turboHp);
            for (int t = 0; t < 600; t++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 1f,
                    Steer: 0f,
                    AimWorldX: player.X,
                    AimWorldZ: player.Z + 100f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false));
                session.Step();
            }
            Assert.False(player.Grid.IsEngineOverheating(0.70f),
                $"Normal TurboCore cruising tripped ENG HOT (maxThermal={player.MaxThermalRatio:F3}, engPerf={player.Grid.ComputeEngineThermalPerformance():F3})");
            Assert.Equal(0f, player.Grid.ComputeMaxHullHeatGlowRatio());

            // 3. Cooldown recovery after radiator heat spike must clear chassis glow back to 0
            string playerEngineHp = player.Grid.Spec.Hardpoints.First(hp => hp.Kind == HardpointKind.Engine).Id;
            for (int t = 0; t < 60; t++)
            {
                player.Grid.InjectHardpointHeat(playerEngineHp, 180f);
                player.Grid.StepHeat(0.1f);
            }
            Assert.True(player.Grid.ComputeMaxHullHeatGlowRatio() > 0f);
            for (int t = 0; t < 600; t++)
            {
                player.Grid.StepHeat(0.1f);
            }
            Assert.Equal(0f, player.Grid.ComputeMaxHullHeatGlowRatio());
        }

        [Fact]
        public void Jackal_ReverseSpeedCappedUnder12Mps_AndHighSpeedSteeringDampedAbove18Mps()
        {
            using var session = new ArenaSession(seed: 78, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var player = session.State.Contenders[0];
            player.IsHuman = true;
            Assert.Equal(Catalog.Jackal.Id, player.Grid.Spec.Id);
            session.SetContenderPose(0, 0f, 0f, 0f);

            float maxReverseObserved = 0f;
            for (int t = 0; t < 360; t++) // 6 seconds full reverse throttle
            {
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: -1f,
                    Steer: 0f,
                    AimWorldX: 0f,
                    AimWorldZ: 50f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false));
                session.Step();
                if (player.Speed > maxReverseObserved)
                {
                    maxReverseObserved = player.Speed;
                }
            }

            Assert.True(maxReverseObserved <= 12.0f,
                $"Expected Jackal reverse speed <= 12.0 m/s, observed {maxReverseObserved:F2} m/s");
            Assert.True(maxReverseObserved >= 6.0f,
                $"Expected Jackal to still accelerate cleanly in reverse, got {maxReverseObserved:F2} m/s");

            // High-speed steering damping above 18 m/s reduces yaw rate smoothly compared to 15 m/s
            float turnRate = player.Grid.ComputeTurnRate();
            float yawRateAt15 = MathF.Abs(MatchRules.ComputeWheeledTargetYawRate(Catalog.Jackal, 15f, 0.4f, turnRate));
            float yawRateAt30 = MathF.Abs(MatchRules.ComputeWheeledTargetYawRate(Catalog.Jackal, 30f, 0.4f, turnRate));
            Assert.True(yawRateAt30 < yawRateAt15,
                $"Expected high-speed steering damping above 18 m/s (at 15 m/s={yawRateAt15:F3}, at 30 m/s={yawRateAt30:F3})");
        }

        [Fact]
        public void Hornet_AcceptsMinus30DegreeDownwardAimPitchWithoutOutOfArc()
        {
            using var session = new ArenaSession(seed: 79, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
            var player = session.State.Contenders[0];
            player.IsHuman = true;
            session.SetContenderPose(0, 0f, 0f, 0f);
            session.State.SpawnChassisDrop(0f, 0f, Catalog.Hornet);
            Assert.True(session.State.TrySwapNearbyChassis(0));
            Assert.Equal(Catalog.Hornet.Id, player.Grid.Spec.Id);

            // Elevate Hornet ~35m AGL and aim at a ground point ~60m ahead => atan2(-35, 60) ~= -30.2 deg pitch
            session.SetContenderPose(0, 0f, 0f, 0f, vtolHoverAgl: 35f);
            float groundY = session.State.Terrain.SampleHeight(0f, 60f);
            for (int t = 0; t < 15; t++)
            {
                session.SetHumanInput(0, new PlayerInput(
                    Throttle: 0f,
                    Steer: 0f,
                    AimWorldX: 0f,
                    AimWorldZ: 60f,
                    Fire: false,
                    InteractPickup: false,
                    Brake: false,
                    AimWorldY: groundY));
                session.Step();
            }

            Assert.True(player.InArcWeaponCount > 0,
                $"Expected Hornet weapon(s) to cover -30 deg downward aim (in={player.InArcWeaponCount}, out={player.OutOfArcWeaponCount})");
            Assert.False(player.AllWeaponsOutOfArc,
                $"Expected Hornet NOT to report OUT OF ARC at -30 deg pitch (in={player.InArcWeaponCount}, out={player.OutOfArcWeaponCount})");
        }

        [Fact]
        public void MatchState_CountAliveAndRepairFailReasons_ReportAccurately()
        {
            var state = new MatchState(seed: 80, skipInitialDrop: true);
            Assert.Equal(state.Contenders.Count, state.CountAliveContenders());
            Assert.True(state.CountAliveContenders() <= state.Contenders.Count);

            var c = state.Contenders[0];
            c.StoredRepairPatches = 0;
            c.StoredNanokits = 0;
            Assert.Equal("NO REPAIR PATCH", MatchState.GetRepairAttemptFailureReason(c, FieldRepairKind.SlowPatch, 0f, 0f));
            Assert.Equal("NO REPAIR KIT", MatchState.GetRepairAttemptFailureReason(c, FieldRepairKind.InstantCoreKit, 0f, 0f));

            c.StoredRepairPatches = 1;
            c.StoredNanokits = 1;
            Assert.Equal("FULL HP", MatchState.GetRepairAttemptFailureReason(c, FieldRepairKind.SlowPatch, 0f, 0f));
            Assert.Equal("FULL HP", MatchState.GetRepairAttemptFailureReason(c, FieldRepairKind.InstantCoreKit, 0f, 0f));

            c.Grid.ApplyReplicatedCoreHp(c.Grid.MaxCoreHp * 0.5f);
            Assert.Equal("BRAKE TO REPAIR", MatchState.GetRepairAttemptFailureReason(c, FieldRepairKind.InstantCoreKit, throttleCmd: 1f, verticalThrottleCmd: 0f));
            Assert.Null(MatchState.GetRepairAttemptFailureReason(c, FieldRepairKind.InstantCoreKit, throttleCmd: 0f, verticalThrottleCmd: 0f));
        }
    }
}
