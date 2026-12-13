using System;
using System.Linq;
using System.Numerics;
using System.Reflection;
using RustToDust.ArenaBots.Brains;
using RustToDust.ArenaBots.Common;
using RustToDust.Core;
using RustToDust.Core.Bots;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class Cut33cLocomotionCollapseTests
    {
        private sealed class SpyNavWorldQuery : IBotWorldQuery, IBotRouteFeedback
        {
            public bool ReturnRingWaypoint { get; set; }
            public float RingWaypointX { get; set; }
            public float RingWaypointZ { get; set; }
            public int RingWaypointQueries { get; private set; }

            public bool ReturnRouteWaypoint { get; set; }
            public float RouteWaypointX { get; set; }
            public float RouteWaypointZ { get; set; }
            public int RouteWaypointQueries { get; private set; }
            public float LastRouteGoalX { get; private set; }
            public float LastRouteGoalZ { get; private set; }

            public float RouteCostToGo { get; set; } = 100f;
            public int PenalizedCalls { get; private set; }

            public float MaxSensorRangeMeters => 450f;
            public float SampleTerrainHeight(float x, float z) => 0f;
            public (float Nx, float Ny, float Nz) SampleTerrainNormal(float x, float z) => (0f, 1f, 0f);
            public bool HasLineOfSight(float ax, float ay, float az, float bx, float by, float bz) => true;
            public bool RaycastStatic(Vector3 origin, Vector3 direction, float maxDistance, out float hitDistance)
            {
                hitDistance = 0f;
                return false;
            }
            public bool IsPointBlocked(float x, float z, float padding = 0f) => false;

            public bool TryGetRouteWaypoint(float goalX, float goalZ, out float wpX, out float wpZ)
            {
                RouteWaypointQueries++;
                LastRouteGoalX = goalX;
                LastRouteGoalZ = goalZ;
                wpX = RouteWaypointX;
                wpZ = RouteWaypointZ;
                return ReturnRouteWaypoint;
            }

            public bool TryGetRingWaypoint(out float wpX, out float wpZ)
            {
                RingWaypointQueries++;
                wpX = RingWaypointX;
                wpZ = RingWaypointZ;
                return ReturnRingWaypoint;
            }

            public bool TryGetRouteCostToGo(float goalX, float goalZ, bool ringGoal, out float costToGoMeters)
            {
                costToGoMeters = RouteCostToGo;
                return true;
            }

            public void PenalizeBlockedRouteCell(float worldX, float worldZ, float penaltyMeters)
            {
                PenalizedCalls++;
            }
        }

        private static BotSelfState CreateSelf(
            Vector3 position,
            float yaw = 0f,
            float speed = 0f,
            bool inDropPod = false,
            float ringClearanceAggro = 0f)
        {
            return new BotSelfState(
                SlotId: 0,
                SquadId: 0,
                SquadSize: 1,
                SquadRank: 0,
                Lifecycle: ContenderLifecycle.Active,
                RespawnsRemaining: 0,
                Kills: 0,
                Position: position,
                Velocity: Vector3.Zero,
                Rotation: Quaternion.CreateFromYawPitchRoll(yaw, 0f, 0f),
                Yaw: yaw,
                Speed: speed,
                Chassis: Catalog.Jackal,
                CoreHp: 100f,
                MaxCoreHp: 100f,
                TotalArmorRatio: 1f,
                MaxThermalRatio: 0.1f,
                LegIntegrity: 1f,
                LoadoutVersion: 1,
                DamageVersion: 1,
                AimX: position.X + MathF.Sin(yaw) * 40f,
                AimY: 1.5f,
                AimZ: position.Z + MathF.Cos(yaw) * 40f,
                DetectedByCount: 0,
                AllWeaponsOutOfArc: false,
                InArcWeaponCount: 1,
                OutOfArcWeaponCount: 0,
                DisabledWeaponCount: 0,
                TargetHoverAltY: 0f,
                InDropPod: inDropPod,
                PodPhase: inDropPod ? OrbitalPodPhase.Freefall : OrbitalPodPhase.Popped,
                PodWaveIndex: 0,
                PodPosition: inDropPod ? new Vector3(position.X, 180f, position.Z) : Vector3.Zero,
                PodVelocity: Vector3.Zero,
                PodYaw: yaw,
                PodLookForward: new Vector2(MathF.Sin(yaw), MathF.Cos(yaw)),
                PodLastAgl: inDropPod ? 180f : 0f,
                PodTargetX: 0f,
                PodTargetZ: 0f,
                AllowFlatRoofLanding: false,
                ActiveHoTRemainingSec: 0f,
                RingClearanceAggro: ringClearanceAggro);
        }

        private static BotMatchContext CreateMatchContext(float safeRadius = 200f, float shrinkRate = 0f)
        {
            return new BotMatchContext(
                MatchTime: 60f,
                Dt: 1f / 30f,
                MaxSimTime: 480f,
                MapKind: ArenaMapKind.Sion,
                ArenaHalfExtent: 800f,
                SquadSize: 1,
                SafeRingCenterX: 0f,
                SafeRingCenterZ: 0f,
                SafeRingRadius: safeRadius,
                SafeRingStartRadius: 560f,
                SafeRingEndRadius: 85f,
                SafeRingShrinkRateMps: shrinkRate,
                GraceRemainingSec: 0f,
                DropWave: default,
                SafeRingFinalCenterX: 0f,
                SafeRingFinalCenterZ: 0f);
        }

        private static IBotBrain CreateBrain(string kind) => kind switch
        {
            "simple_tuned" => new SimpleTunedBotBrain(),
            "v0_baseline" => new BaselineBotBrain(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

        [Theory]
        [InlineData("simple_tuned")]
        [InlineData("v0_baseline")]
        public void Cut33c_SimpleTunedAndBaseline_ConsumeNavFieldRingAndRouteWaypoints(string brainKind)
        {
            BotMatchContext match = CreateMatchContext(safeRadius: 200f, shrinkRate: 0f);
            var mounted = new[]
            {
                new BotMountedSlot("hp.weapon.roof", Catalog.Mg762, 0f, 0.1f, 1f, true, -10f, 30f)
            };

            // 1. Outside safe ring -> queries TryGetRingWaypoint and follows detour waypoint instead of straight line to ring center
            {
                IBotBrain brain = CreateBrain(brainKind);
                brain.Reset(matchSeed: 1, slotId: 0, squadId: 0, ArenaMapKind.Sion);

                var world = new SpyNavWorldQuery
                {
                    ReturnRingWaypoint = true,
                    RingWaypointX = 300f,
                    RingWaypointZ = 40f
                };
                var obs = new BotObservation
                {
                    Self = CreateSelf(new Vector3(260f, 0f, 0f), yaw: 0f),
                    Mounted = mounted,
                    Match = match,
                    World = world
                };

                BotDecision decision = brain.Decide(in obs);
                Assert.True(world.RingWaypointQueries > 0, $"{brainKind} did not query TryGetRingWaypoint when outside safe ring");
                Assert.True(decision.Steer <= -0.5f,
                    $"{brainKind} should steer right/east toward TryGetRingWaypoint (300, 40) rather than left/west toward (0, 0), got Steer={decision.Steer:F3}");
            }

            // 2. Inside safe ring chasing drop -> queries TryGetRouteWaypoint and follows detour waypoint
            {
                IBotBrain brain = CreateBrain(brainKind);
                brain.Reset(matchSeed: 2, slotId: 0, squadId: 0, ArenaMapKind.Sion);

                var world = new SpyNavWorldQuery
                {
                    ReturnRouteWaypoint = true,
                    RouteWaypointX = 40f,
                    RouteWaypointZ = 40f
                };
                var drop = new BotVisibleDrop(
                    DropId: 77,
                    X: 0f,
                    Y: 0f,
                    Z: 120f,
                    Chassis: Catalog.Raptor,
                    Module: null,
                    ChassisUpgradeScore: Catalog.GetChassisUpgradeScore(Catalog.Raptor));
                var obs = new BotObservation
                {
                    Self = CreateSelf(Vector3.Zero, yaw: 0f),
                    Mounted = mounted,
                    VisibleDrops = new[] { drop },
                    Match = match,
                    World = world
                };

                BotDecision decision = brain.Decide(in obs);
                Assert.True(world.RouteWaypointQueries > 0, $"{brainKind} did not query TryGetRouteWaypoint for in-ring drop goal");
                Assert.Equal(0f, world.LastRouteGoalX, 2);
                Assert.Equal(120f, world.LastRouteGoalZ, 2);
                Assert.True(decision.Steer <= -0.5f,
                    $"{brainKind} should steer toward TryGetRouteWaypoint (40, 40) on drop chase, got Steer={decision.Steer:F3}");
            }

            // 3. Inside safe ring pursuing combat target -> queries TryGetRouteWaypoint
            {
                IBotBrain brain = CreateBrain(brainKind);
                brain.Reset(matchSeed: 3, slotId: 0, squadId: 0, ArenaMapKind.Sion);

                var world = new SpyNavWorldQuery
                {
                    ReturnRouteWaypoint = true,
                    RouteWaypointX = 40f,
                    RouteWaypointZ = 40f
                };
                var enemy = new BotVisibleContender(
                    SlotId: 1,
                    SquadId: 1,
                    Position: new Vector3(0f, 0f, 220f),
                    AimPosition: new Vector3(0f, 1.5f, 220f),
                    Velocity: Vector3.Zero,
                    Yaw: MathF.PI,
                    Chassis: Catalog.Jackal,
                    CoreHpRatio: 1f,
                    TotalArmorRatio: 1f,
                    MaxThermalRatio: 0f);
                var obs = new BotObservation
                {
                    Self = CreateSelf(Vector3.Zero, yaw: 0f),
                    Mounted = mounted,
                    VisibleContenders = new[] { enemy },
                    Match = match,
                    World = world
                };

                BotDecision decision = brain.Decide(in obs);
                Assert.True(world.RouteWaypointQueries > 0, $"{brainKind} did not query TryGetRouteWaypoint for in-ring combat goal");
                Assert.True(decision.Steer <= -0.5f,
                    $"{brainKind} should steer toward TryGetRouteWaypoint (40, 40) on combat approach, got Steer={decision.Steer:F3}");
            }

            // 4. Inside safe ring chasing outside gunfire ping -> RingRisk.ClampDriftGoal clamps drift goal inside FutureSafeDisk
            {
                IBotBrain brain = CreateBrain(brainKind);
                brain.Reset(matchSeed: 4, slotId: 0, squadId: 0, ArenaMapKind.Desert);

                var shrinkingMatch = CreateMatchContext(safeRadius: 200f, shrinkRate: 15f);
                var world = new SpyNavWorldQuery();
                var obs = new BotObservation
                {
                    Self = CreateSelf(new Vector3(160f, 0f, 0f), yaw: MathF.PI * 0.5f),
                    Mounted = mounted,
                    GunfirePings = new[] { new BotGunfirePing(400f, 0f, 0.2f) },
                    Match = shrinkingMatch,
                    World = world
                };

                BotDecision decision = brain.Decide(in obs);
                Assert.True(MathF.Abs(decision.Steer) >= 0.5f,
                    $"{brainKind} should turn away from outside gunfire ping once RingRisk.ClampDriftGoal pulls goal inside FutureSafeDisk, got Steer={decision.Steer:F3}");
                if (brainKind == "simple_tuned")
                {
                    Assert.True(decision.AimWorldX < 160f,
                        $"simple_tuned look-ahead AimWorldX should point back inside safe ring, got {decision.AimWorldX:F1}");
                }
            }
        }

        [Theory]
        [InlineData("simple_tuned")]
        [InlineData("v0_baseline")]
        public void Cut33c_SimpleTunedAndBaseline_RecoverFromStallAndRouteDropPodViaController(string brainKind)
        {
            BotMatchContext match = CreateMatchContext(safeRadius: 200f, shrinkRate: 0f);
            var mounted = new[]
            {
                new BotMountedSlot("hp.weapon.roof", Catalog.Mg762, 0f, 0.1f, 1f, true, -10f, 30f)
            };

            // 1. Stall recovery through BotNavigationController
            IBotBrain brain = CreateBrain(brainKind);
            brain.Reset(matchSeed: 5, slotId: 0, squadId: 0, ArenaMapKind.Sion);

            var world = new SpyNavWorldQuery { RouteCostToGo = 120f };
            var obs = new BotObservation
            {
                Self = CreateSelf(new Vector3(0f, 0f, 0f), yaw: 0f, speed: 0.1f),
                Mounted = mounted,
                GunfirePings = new[] { new BotGunfirePing(0f, 100f, 0.2f) },
                Match = match,
                World = world
            };

            bool enteredReverse = false;
            for (int tick = 0; tick < 60; tick++)
            {
                BotDecision d = brain.Decide(in obs);
                if (d.Throttle < -0.5f)
                {
                    enteredReverse = true;
                }
            }
            Assert.True(enteredReverse, $"{brainKind} failed to enter reverse unstuck recovery via BotNavigationController");
            Assert.True(world.PenalizedCalls > 0, $"{brainKind} unstuck recovery did not penalize blocked route cell");

            // 2. Drop-pod delegation matches BotNavigationController.DecideDropPod
            var dropObs = new BotObservation
            {
                Self = CreateSelf(new Vector3(260f, 0f, 0f), yaw: 0f, inDropPod: true),
                Mounted = mounted,
                Match = match,
                World = world
            };
            BotDecision expectedPod = BotNavigationController.DecideDropPod(in dropObs, chassisBias: 0.45f);
            BotDecision actualPod = brain.Decide(in dropObs);
            Assert.Equal(expectedPod.Throttle, actualPod.Throttle, 4);
            Assert.Equal(expectedPod.AimWorldX, actualPod.AimWorldX, 4);
            Assert.Equal(expectedPod.AimWorldZ, actualPod.AimWorldZ, 4);
        }

        [Theory]
        [InlineData("simple_tuned")]
        [InlineData("v0_baseline")]
        public void Cut33c_SimpleTunedAndBaseline_RespectRingRiskOutsideLootRuling(string brainKind)
        {
            BotMatchContext match = CreateMatchContext(safeRadius: 300f, shrinkRate: 1.32f);
            var mounted = new[]
            {
                new BotMountedSlot("hp.weapon.roof", Catalog.Mg762, 0f, 0.1f, 1f, true, -10f, 30f)
            };
            var raptorUpgrade = new BotVisibleDrop(
                DropId: 91,
                X: 0f,
                Y: 0f,
                Z: 315f,
                Chassis: Catalog.Raptor,
                Module: null,
                ChassisUpgradeScore: Catalog.GetChassisUpgradeScore(Catalog.Raptor));
            var weakModule = new BotVisibleDrop(
                DropId: 92,
                X: 0f,
                Y: 0f,
                Z: 315f,
                Chassis: null,
                Module: Catalog.Flak,
                ChassisUpgradeScore: 0);

            // 1. Low aggro inside ring near edge (Z=285) -> dips out for Raptor upgrade at Z=315
            {
                IBotBrain brain = CreateBrain(brainKind);
                brain.Reset(matchSeed: 10, slotId: 0, squadId: 0, ArenaMapKind.Desert);
                var world = new SpyNavWorldQuery();
                var obs = new BotObservation
                {
                    Self = CreateSelf(new Vector3(0f, 0f, 285f), yaw: MathF.PI * 0.5f, ringClearanceAggro: 0f),
                    Mounted = mounted,
                    VisibleDrops = new[] { raptorUpgrade },
                    Match = match,
                    World = world
                };
                BotDecision decision = brain.Decide(in obs);
                Assert.True(world.RouteWaypointQueries > 0 && MathF.Abs(world.LastRouteGoalZ - 315f) < 0.1f,
                    $"{brainKind} should pursue outside Raptor upgrade at Z=315 when aggro=0 (got RouteQueries={world.RouteWaypointQueries}, LastGoalZ={world.LastRouteGoalZ:F1})");
                Assert.True(decision.Steer >= 0.5f,
                    $"{brainKind} facing +X should steer left/+Z toward outside Raptor upgrade, got Steer={decision.Steer:F3}");
            }

            // 2. Low aggro slightly outside ring (Z=302) -> still finishes Raptor dip at Z=315 via route waypoint
            {
                IBotBrain brain = CreateBrain(brainKind);
                brain.Reset(matchSeed: 11, slotId: 0, squadId: 0, ArenaMapKind.Desert);
                var world = new SpyNavWorldQuery();
                var obs = new BotObservation
                {
                    Self = CreateSelf(new Vector3(0f, 0f, 302f), yaw: MathF.PI * 0.5f, ringClearanceAggro: 0f),
                    Mounted = mounted,
                    VisibleDrops = new[] { raptorUpgrade },
                    Match = match,
                    World = world
                };
                BotDecision decision = brain.Decide(in obs);
                Assert.Equal(0, world.RingWaypointQueries);
                Assert.True(world.RouteWaypointQueries > 0 && MathF.Abs(world.LastRouteGoalZ - 315f) < 0.1f,
                    $"{brainKind} at Z=302 aggro=0 should continue Raptor excursion to Z=315");
                Assert.True(decision.Steer >= 0.5f,
                    $"{brainKind} should steer toward Z=315, got Steer={decision.Steer:F3}");
            }

            // 3. Weak module outside ring at Z=315 -> refused (from Z=285 and Z=302 returns inside ring)
            {
                IBotBrain brain = CreateBrain(brainKind);
                brain.Reset(matchSeed: 12, slotId: 0, squadId: 0, ArenaMapKind.Desert);
                var world = new SpyNavWorldQuery();
                var obs = new BotObservation
                {
                    Self = CreateSelf(new Vector3(0f, 0f, 302f), yaw: MathF.PI * 0.5f, ringClearanceAggro: 0f),
                    Mounted = mounted,
                    VisibleDrops = new[] { weakModule },
                    Match = match,
                    World = world
                };
                BotDecision decision = brain.Decide(in obs);
                Assert.True(world.RingWaypointQueries > 0, $"{brainKind} should escape ring instead of chasing outside weak module");
                Assert.True(decision.Steer <= -0.5f,
                    $"{brainKind} should turn south toward ring center, got Steer={decision.Steer:F3}");
            }

            // 4. High aggro (50f) inside ring (Z=250) with Raptor upgrade at Z=350 -> refused
            {
                IBotBrain brain = CreateBrain(brainKind);
                brain.Reset(matchSeed: 13, slotId: 0, squadId: 0, ArenaMapKind.Desert);
                var world = new SpyNavWorldQuery();
                var farUpgrade = raptorUpgrade with { DropId = 93, Z = 350f };
                var obs = new BotObservation
                {
                    Self = CreateSelf(new Vector3(0f, 0f, 250f), yaw: MathF.PI * 0.5f, ringClearanceAggro: 50f),
                    Mounted = mounted,
                    VisibleDrops = new[] { farUpgrade },
                    Match = match,
                    World = world
                };
                brain.Decide(in obs);
                Assert.False(world.RouteWaypointQueries > 0 && MathF.Abs(world.LastRouteGoalZ - 350f) < 1f,
                    $"{brainKind} must refuse outside Raptor upgrade at Z=350 when RingClearanceAggro=50");
            }

            // 5. Intermediate aggro (17f) outside ring (Z=320, ComputeEscapeUrgency >= 1.10) -> forces ring return despite positive drop utility
            {
                IBotBrain brain = CreateBrain(brainKind);
                brain.Reset(matchSeed: 14, slotId: 0, squadId: 0, ArenaMapKind.Desert);
                var world = new SpyNavWorldQuery();
                var nearUpgrade = raptorUpgrade with { DropId = 94, Z = 326f };
                var obs = new BotObservation
                {
                    Self = CreateSelf(new Vector3(0f, 0f, 320f), yaw: MathF.PI * 0.5f, ringClearanceAggro: 17f),
                    Mounted = mounted,
                    VisibleDrops = new[] { nearUpgrade },
                    Match = match,
                    World = world
                };
                BotDecision decision = brain.Decide(in obs);
                Assert.True(world.RingWaypointQueries > 0, $"{brainKind} at Z=320 aggro=17 should escape via TryGetRingWaypoint");
                Assert.True(decision.Steer <= -0.5f,
                    $"{brainKind} should turn back into ring at Z=320 aggro=17, got Steer={decision.Steer:F3}");
            }
        }

        [Fact]
        public void Cut33c_NegativeAuthorityChecks_NoPrivateLocomotionOrCoreBrain()
        {
            var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
            Type[] collapsedBrains = { typeof(SimpleTunedBotBrain), typeof(BaselineBotBrain) };

            foreach (Type brainType in collapsedBrains)
            {
                Assert.Null(brainType.GetMethod("SteerAroundStaticObstacles", flags));
                Assert.Null(brainType.GetMethod("IsHeadingPassable", flags));
                Assert.Null(brainType.GetMethod("ApplyStuckRecovery", flags));
                Assert.Null(brainType.GetMethod("DecideDropPod", flags));
            }

            Assert.Equal("RustToDust.ArenaBots.Brains", typeof(BaselineBotBrain).Namespace);
            Assert.Equal(typeof(BotNavigationController).Assembly, typeof(BaselineBotBrain).Assembly);

            Type[] coreBrainTypes = typeof(IBotBrain).Assembly.GetTypes()
                .Where(t => !t.IsAbstract && !t.IsInterface && typeof(IBotBrain).IsAssignableFrom(t))
                .ToArray();
            Assert.Empty(coreBrainTypes);
        }
    }
}
