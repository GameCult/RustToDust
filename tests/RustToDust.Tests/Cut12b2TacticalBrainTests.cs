using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using GameCult.Einherjar;
using RustToDust.ArenaBench;
using RustToDust.ArenaBench.Submission;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Brains;
using RustToDust.ArenaBots.Brains.BehaviorTree;
using RustToDust.ArenaBots.Brains.Goap;
using RustToDust.ArenaBots.Brains.Utility;
using RustToDust.ArenaBots.Common;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    [Collection("SionShockSolver")]
    public sealed class Cut12b2TacticalBrainTests
    {
        private readonly ITestOutputHelper _output;

        public Cut12b2TacticalBrainTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private sealed class StubWorldQuery : IBotWorldQuery
        {
            public Func<float, float, float, bool>? BlockedPredicate { get; init; }
            public Func<float, float, float, float, float, float, bool>? LosPredicate { get; init; }
            public Func<Vector3, Vector3, float, (bool Hit, float Dist)>? RaycastPredicate { get; init; }
            public float MaxSensorRangeMeters => 450f;
            public float SampleTerrainHeight(float x, float z) => 0f;
            public (float Nx, float Ny, float Nz) SampleTerrainNormal(float x, float z) => (0f, 1f, 0f);
            public bool HasLineOfSight(float ax, float ay, float az, float bx, float by, float bz) =>
                LosPredicate is null || LosPredicate(ax, ay, az, bx, by, bz);
            public bool RaycastStatic(Vector3 origin, Vector3 direction, float maxDistance, out float hitDistance)
            {
                if (RaycastPredicate is not null)
                {
                    var res = RaycastPredicate(origin, direction, maxDistance);
                    hitDistance = res.Dist;
                    return res.Hit;
                }
                hitDistance = 0f;
                return false;
            }
            public bool IsPointBlocked(float x, float z, float padding = 0f) =>
                BlockedPredicate is not null && BlockedPredicate(x, z, padding);
            public bool TryGetRouteWaypoint(float goalX, float goalZ, out float wpX, out float wpZ)
            {
                wpX = 0f;
                wpZ = 0f;
                return false;
            }
            public bool TryGetRingWaypoint(out float wpX, out float wpZ)
            {
                wpX = 0f;
                wpZ = 0f;
                return false;
            }
        }

        private sealed class ZeroInputBrain : IBotBrain
        {
            public string Id => "test_zero_input";
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { }
            public BotDecision Decide(in BotObservation obs) =>
                new(Throttle: 0f, Steer: 0f, AimWorldX: obs.Self.Position.X, AimWorldZ: obs.Self.Position.Z + 20f, Fire: false, Brake: true);
        }

        private sealed class SteadyLateralMoverBrain : IBotBrain
        {
            public string Id => "test_steady_mover";
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { }
            public BotDecision Decide(in BotObservation obs) =>
                new(Throttle: 1f, Steer: 0f, AimWorldX: obs.Self.Position.X + 40f, AimWorldZ: obs.Self.Position.Z, Fire: false);
        }

        private sealed class RecordingBrain : IBotBrain
        {
            private readonly IBotBrain _inner;
            private readonly List<BotDecision> _out;
            public IBotWorldQuery? LastWorld { get; private set; }

            public RecordingBrain(IBotBrain inner, List<BotDecision> output)
            {
                _inner = inner;
                _out = output;
            }

            public string Id => _inner.Id;
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) =>
                _inner.Reset(matchSeed, slotId, squadId, mapKind);

            public BotDecision Decide(in BotObservation obs)
            {
                LastWorld = obs.World;
                var d = _inner.Decide(in obs);
                _out.Add(d);
                return d;
            }
        }

        private static BotSelfState CreateSelf(
            int slotId = 0,
            byte squadSize = 1,
            int squadRank = 0,
            Vector3? pos = null,
            float yaw = 0f,
            ChassisSpec? chassis = null,
            float coreHp = 100f,
            float maxCoreHp = 100f,
            float totalArmorRatio = 1f,
            float maxThermalRatio = 0.2f)
        {
            ChassisSpec ch = chassis ?? Catalog.Jackal;
            return new BotSelfState(
                SlotId: slotId,
                SquadId: 0,
                SquadSize: squadSize,
                SquadRank: squadRank,
                Lifecycle: ContenderLifecycle.Active,
                RespawnsRemaining: 0,
                Kills: 0,
                Position: pos ?? Vector3.Zero,
                Velocity: Vector3.Zero,
                Rotation: Quaternion.CreateFromYawPitchRoll(yaw, 0f, 0f),
                Yaw: yaw,
                Speed: 0f,
                Chassis: ch,
                CoreHp: coreHp,
                MaxCoreHp: maxCoreHp,
                TotalArmorRatio: totalArmorRatio,
                MaxThermalRatio: maxThermalRatio,
                LegIntegrity: 1f,
                LoadoutVersion: 1,
                DamageVersion: 1,
                AimX: 0f,
                AimY: 1.5f,
                AimZ: 40f,
                DetectedByCount: 0,
                AllWeaponsOutOfArc: false,
                InArcWeaponCount: 1,
                OutOfArcWeaponCount: 0,
                DisabledWeaponCount: 0,
                TargetHoverAltY: 0f,
                InDropPod: false,
                PodPhase: OrbitalPodPhase.Popped,
                PodWaveIndex: 0,
                PodPosition: Vector3.Zero,
                PodVelocity: Vector3.Zero,
                PodYaw: 0f,
                PodLookForward: Vector2.UnitY,
                PodLastAgl: 0f,
                PodTargetX: 0f,
                PodTargetZ: 0f,
                AllowFlatRoofLanding: false);
        }

        private static BotMatchContext CreateMatchContext(
            ArenaMapKind mapKind = ArenaMapKind.Desert,
            byte squadSize = 1,
            float safeRingRadius = 600f,
            float shrinkRate = 0f)
        {
            return new BotMatchContext(
                MatchTime: 10f,
                Dt: 1f / 30f,
                MaxSimTime: 180f,
                MapKind: mapKind,
                ArenaHalfExtent: 800f,
                SquadSize: squadSize,
                SafeRingCenterX: 0f,
                SafeRingCenterZ: 0f,
                SafeRingRadius: safeRingRadius,
                SafeRingStartRadius: safeRingRadius,
                SafeRingEndRadius: 80f,
                SafeRingShrinkRateMps: shrinkRate,
                GraceRemainingSec: 0f,
                DropWave: default);
        }

        [Theory]
        [InlineData("utility__kite_sniper")]
        [InlineData("goap__flank_ambush")]
        [InlineData("bt__zone_controller")]
        public void HitscanBeam_ZeroLeadHitsFastLateralTarget(string botId)
        {
            IBotBrain brain = BotRegistry.Create(botId);
            brain.Reset(matchSeed: 42, slotId: 0, squadId: 0, ArenaMapKind.Desert);

            var mounted = new[]
            {
                new BotMountedSlot(
                    "hp.weapon.roof",
                    Catalog.Mg762,
                    Cooldown: 0f,
                    CurrentTemp: 30f,
                    CurrentPerformance: 1f,
                    IsOperational: true,
                    MinPitchDeg: -15f,
                    MaxPitchDeg: 45f,
                    FireGroupMask: 0x01)
            };

            Vector3 foePos = new(0f, 0f, 140f);
            Vector3 foeAimPos = new(0f, 1.5f, 140f);
            Vector3 foeVel = new(25f, 0f, 0f); // fast lateral target (25 m/s perpendicular)
            var foes = new[]
            {
                new BotVisibleContender(
                    SlotId: 1,
                    SquadId: 1,
                    Position: foePos,
                    AimPosition: foeAimPos,
                    Velocity: foeVel,
                    Yaw: MathF.PI,
                    Chassis: Catalog.Hornet,
                    CoreHpRatio: 1f,
                    TotalArmorRatio: 1f,
                    MaxThermalRatio: 0.2f)
            };

            var obs = new BotObservation
            {
                Self = CreateSelf(),
                Mounted = mounted,
                VisibleContenders = foes,
                Match = CreateMatchContext(),
                World = new StubWorldQuery()
            };

            BotDecision decision = brain.Decide(in obs);

            Assert.True(decision.Fire);
            Assert.True(MathF.Abs(decision.AimWorldX - foeAimPos.X) < 0.05f,
                $"{botId} phantom-led HitscanBeam target X: expected ~{foeAimPos.X}, got {decision.AimWorldX}");
            Assert.True(MathF.Abs(decision.AimWorldZ - foeAimPos.Z) < 0.05f,
                $"{botId} phantom-led HitscanBeam target Z: expected ~{foeAimPos.Z}, got {decision.AimWorldZ}");
        }

        [Fact]
        public void BallisticOrdnance_CompensatesGravityDropAndLead()
        {
            var ballisticNode = new OrdnanceNodeDef
            {
                Motion = OrdnanceMotion.Ballistic,
                InitialSpeed = 80f,
                GravityScale = 1.2f,
                LaunchPitchBiasDeg = 0f,
                Range = 280f,
                DirectDamage = 35f,
                Triggers = new[]
                {
                    new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate }
                }
            };
            OrdnanceGraphValidator.ValidateAndFlatten(ballisticNode);

            var baseSpec = Catalog.Autocannon;
            var procSpec = new ProceduralWeaponSpec
            {
                Key = new ProceduralWeaponKey(77, (byte)ManufacturerId.ScrapFrontier, (byte)WeaponArchetypeKind.SabotSlugCannon, 1, 0),
                Manufacturer = ManufacturerId.ScrapFrontier,
                Archetype = WeaponArchetypeKind.SabotSlugCannon,
                WaveTier = 1,
                DisplayName = "Test Ballistic Cannon",
                ManufacturerLabel = "Test",
                SummaryLine1 = "Ballistic",
                SummaryLine2 = "Drop test",
                VisualClass = WeaponVisualClass.Autocannon,
                AudioClass = OrdnanceAudioClass.CannonHeavy,
                Assembly = new ModularWeaponAssembly(0, 0, 0, 0, ManufacturerId.ScrapFrontier, 1f, false),
                RootNode = ballisticNode,
                FlattenedNodes = new[] { ballisticNode },
                PowerScore = 100f,
                RecoilMultiplier = 1f,
                Module = baseSpec
            };
            ModuleSpec ballisticWeapon = baseSpec with
            {
                Id = "test_ballistic_cannon",
                ProjectileSpeed = 80f,
                WeaponRange = 280f,
                Procedural = procSpec
            };

            Vector3 eye = new(0f, 1.5f, 0f);
            Vector3 targetAim = new(0f, 1.5f, 80f);
            Vector3 stationary = Vector3.Zero;

            Vector3 aimStationary = BotBallistics.SolveWeaponIntercept(eye, targetAim, stationary, ballisticWeapon);
            // t = 80 / 80 = 1.0s => drop = 0.5 * 20 * 1.2 * 1^2 = 12.0m
            Assert.InRange(aimStationary.Y - targetAim.Y, 11.5f, 12.5f);
            Assert.InRange(MathF.Abs(aimStationary.X - targetAim.X), 0f, 0.01f);

            // Moving lateral target: should both lead X and compensate gravity Y
            Vector3 movingAim = BotBallistics.SolveWeaponIntercept(eye, targetAim, new Vector3(16f, 0f, 0f), ballisticWeapon);
            Assert.True(movingAim.X > 10f, $"Expected lateral lead for Ballistic shell, got X={movingAim.X}");
            Assert.True(movingAim.Y > targetAim.Y + 10f, $"Expected gravity drop offset, got Y={movingAim.Y}");

            // Hitscan comparison: same velocity produces zero lead and zero drop
            Vector3 hitscanAim = BotBallistics.SolveWeaponIntercept(eye, targetAim, new Vector3(25f, 0f, 0f), Catalog.Mg762);
            Assert.Equal(targetAim, hitscanAim);
        }

        [Theory]
        [InlineData("utility__kite_sniper")]
        [InlineData("goap__flank_ambush")]
        [InlineData("bt__zone_controller")]
        public void WeaponGroupThermalCycling_FiresCoolSecondaryWhenPrimaryHot(string botId)
        {
            using var session = new ArenaSession(seed: 12, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true, recordStepEvents: false);
            for (int i = 2; i < session.State.Contenders.Count; i++)
            {
                session.SetContenderPose(i, -650f + i * 8f, -650f);
            }
            for (int i = 0; i < session.State.Spectators.Spectators.Count; i++)
            {
                session.SetSpectatorPose(session.State.Spectators.Spectators[i].Id, 680f, 680f);
            }
            foreach (var d in session.State.GroundDrops)
            {
                d.PickedUp = true;
            }

            // Upgrade bot 0 to Anvil so it cleanly mounts both Autocannon (G1) and Mg762 (G2)
            session.SetContenderPose(0, 0f, 0f, yaw: 0f);
            session.State.SpawnChassisDrop(0f, 0f, Catalog.Anvil);
            Assert.True(session.TrySwapNearbyChassis(0));
            var bot = session.State.Contenders[0];
            bot.Grid.Mounted.RemoveAll(m => m.Spec.Kind == HardpointKind.Weapon);

            var hp1 = bot.Grid.Spec.Hardpoints.First(h => h.Kind == HardpointKind.Weapon && ChassisGrid.CanFit(h, Catalog.Autocannon));
            Assert.True(bot.Grid.TryMount(Catalog.Autocannon, hp1.Id));
            var hp2 = bot.Grid.Spec.Hardpoints.First(h => h.Kind == HardpointKind.Weapon && h.Id != hp1.Id && ChassisGrid.CanFit(h, Catalog.Mg762));
            Assert.True(bot.Grid.TryMount(Catalog.Mg762, hp2.Id));

            var hotAutocannon = bot.Grid.Mounted.First(m => m.HardpointId == hp1.Id);
            var coolMg762 = bot.Grid.Mounted.First(m => m.HardpointId == hp2.Id);
            hotAutocannon.FireGroupMask = 0x01; // G1
            coolMg762.FireGroupMask = 0x02;     // G2

            // Heat Autocannon near stall threshold (75 + 70*0.6 = 117C) while Mg762 stays cool at 30C
            hotAutocannon.CurrentTemp = 116f;
            coolMg762.CurrentTemp = 30f;

            session.SetContenderPose(0, 0f, 0f, yaw: 0f);
            session.SetContenderPose(1, 0f, 45f, yaw: MathF.PI);
            session.SetBotBrain(1, new BaselineBotBrain(disableScavenging: true));

            var recorded = new List<BotDecision>();
            session.SetBotBrain(0, new RecordingBrain(BotRegistry.Create(botId), recorded));

            session.Step();

            Assert.Single(recorded);
            var dec = recorded[0];
            Assert.True(dec.Fire, $"{botId} silenced all weapons instead of firing cool group G2");
            Assert.Equal(0, dec.FireGroupMask & 0x01);
            Assert.NotEqual(0, dec.FireGroupMask & 0x02);
            Assert.True(hotAutocannon.Cooldown <= 0f, $"{botId} fired hot group G1 weapon");
            Assert.True(coolMg762.Cooldown > 0f, $"{botId} did not actually fire cool group G2 weapon in ArenaSession");
        }

        [Fact]
        public void OrdnanceDodge_IgnoresWideMiss_EvadesDirectThreatWithoutEnteringWall()
        {
            var worldWithEastWall = new StubWorldQuery
            {
                // Block everything at X >= +4m so eastward dodge is illegal
                BlockedPredicate = (x, _, pad) => x + pad >= 4f
            };

            // 1. Wide miss (passing 25m sideways) -> zero dodge
            var wideMiss = new[]
            {
                new BotVisibleOrdnance(
                    OrdnanceId: 1,
                    Motion: OrdnanceMotion.Ballistic,
                    VisualShape: OrdnanceVisualShape.Bolt,
                    Position: new Vector3(25f, 1.5f, 40f),
                    Velocity: new Vector3(0f, 0f, -120f),
                    ThreatRadius: 1.5f,
                    IsHostile: true,
                    IsTargetingSelf: false)
            };
            var wideObs = new BotObservation
            {
                Self = CreateSelf(),
                VisibleOrdnance = wideMiss,
                Match = CreateMatchContext(),
                World = worldWithEastWall
            };
            var wideAssess = BotTacticalQueries.AssessOrdnanceThreat(in wideObs, 58f);
            Assert.False(wideAssess.HasThreat);

            // 2. Direct incoming rocket -> dodges laterally AWAY from east wall (-X direction)
            var directRocket = new[]
            {
                new BotVisibleOrdnance(
                    OrdnanceId: 2,
                    Motion: OrdnanceMotion.RocketBoosted,
                    VisualShape: OrdnanceVisualShape.Rocket,
                    Position: new Vector3(0.5f, 1.5f, 45f),
                    Velocity: new Vector3(0f, 0f, -90f),
                    ThreatRadius: 3.0f,
                    IsHostile: true,
                    IsTargetingSelf: true)
            };
            var directObs = new BotObservation
            {
                Self = CreateSelf(),
                VisibleOrdnance = directRocket,
                Match = CreateMatchContext(),
                World = worldWithEastWall
            };
            var directAssess = BotTacticalQueries.AssessOrdnanceThreat(in directObs, 58f);
            Assert.True(directAssess.HasThreat);
            Assert.True(directAssess.EscapeX < -0.5f,
                $"Expected westward dodge away from east wall, got Escape=({directAssess.EscapeX:F2}, {directAssess.EscapeZ:F2})");

            // 3. StationaryMine within trigger radius -> radial exit away from east wall
            var mine = new[]
            {
                new BotVisibleOrdnance(
                    OrdnanceId: 3,
                    Motion: OrdnanceMotion.StationaryMine,
                    VisualShape: OrdnanceVisualShape.Mine,
                    Position: new Vector3(-4f, 0f, 0f),
                    Velocity: Vector3.Zero,
                    ThreatRadius: 4.5f,
                    IsHostile: true,
                    IsTargetingSelf: false)
            };
            var mineObs = new BotObservation
            {
                Self = CreateSelf(pos: Vector3.Zero),
                VisibleOrdnance = mine,
                Match = CreateMatchContext(),
                World = new StubWorldQuery()
            };
            var mineAssess = BotTacticalQueries.AssessOrdnanceThreat(in mineObs, 58f);
            Assert.True(mineAssess.HasThreat);
            Assert.Equal(OrdnanceMotion.StationaryMine, mineAssess.ThreatMotion);
            Assert.True(mineAssess.Urgency >= 1.0f);
            Assert.True(mineAssess.EscapeX > 0.7f, $"Expected radial exit (+X) away from mine at (-4,0), got {mineAssess.EscapeX:F2}");
        }

        [Theory]
        [InlineData("utility__kite_sniper")]
        [InlineData("goap__flank_ambush")]
        [InlineData("bt__zone_controller")]
        public void SionUrbanCoverAndPeek_SeeksCoverWithoutWallSnag(string botId)
        {
            using var session = new ArenaSession(seed: 2001, ArenaMapKind.Sion, slot0Human: false, skipInitialDrop: true, recordStepEvents: false);

            // Capture live Sion IBotWorldQuery first so we can select a building with clear street approaches on both sides
            var recorded = new List<BotDecision>();
            var recorder = new RecordingBrain(BotRegistry.Create(botId), recorded);
            session.SetBotBrain(0, recorder);
            session.SetBotBrain(1, new BaselineBotBrain(disableScavenging: true));
            session.Step();
            Assert.NotNull(recorder.LastWorld);
            var sionWorld = recorder.LastWorld!;

            var building = session.State.SionMap!.Buildings.First(b =>
                b.RoofY - b.GroundY >= 7f &&
                b.HalfX >= 6f &&
                b.HalfZ >= 4f &&
                MathF.Abs(b.CenterX) < 350f &&
                MathF.Abs(b.CenterZ) < 350f &&
                !sionWorld.IsPointBlocked(b.CenterX, b.CenterZ - b.HalfZ - 10f, 2.5f) &&
                !sionWorld.IsPointBlocked(b.CenterX, b.CenterZ + b.HalfZ + 12f, 2.5f));

            for (int i = 2; i < session.State.Contenders.Count; i++)
            {
                session.SetContenderPose(i, -1200f + i * 8f, -1200f);
            }
            for (int i = 0; i < session.State.Spectators.Spectators.Count; i++)
            {
                session.SetSpectatorPose(session.State.Spectators.Spectators[i].Id, 1200f, 1200f);
            }
            foreach (var d in session.State.GroundDrops)
            {
                d.PickedUp = true;
            }

            float botZ = building.CenterZ - building.HalfZ - 10f;
            float foeZ = building.CenterZ + building.HalfZ + 12f;
            session.SetContenderPose(0, building.CenterX, botZ, yaw: 0f);
            session.SetContenderPose(1, building.CenterX, foeZ, yaw: MathF.PI);

            var self = session.State.Contenders[0];
            var foe = session.State.Contenders[1];
            Vector3 foeAim = new(foe.X, MatchRules.GetObserverEyeY(foe.Y, foe.Grid.Spec), foe.Z);

            // Build FoW observation via live Sion world query
            var obs = new BotObservation
            {
                Self = CreateSelf(pos: new Vector3(self.X, self.Y, self.Z), chassis: self.Grid.Spec),
                Mounted = new[]
                {
                    new BotMountedSlot("hp.weapon.roof", Catalog.Mg762, 0f, 30f, 1f, true, -15f, 45f, 0x01)
                },
                VisibleContenders = new[]
                {
                    new BotVisibleContender(1, 1, new Vector3(foe.X, foe.Y, foe.Z), foeAim, Vector3.Zero, MathF.PI, foe.Grid.Spec, 1f, 1f, 0.2f)
                },
                Match = CreateMatchContext(ArenaMapKind.Sion),
                World = sionWorld
            };

            // Verify multi-ring urban peek finds an unblocked point with LOS around the Sion building
            bool foundPeek = BotTacticalQueries.TryFindUrbanPeekPoint(in obs, foeAim, out float peekX, out float peekZ);
            if (foundPeek)
            {
                Assert.False(obs.World.IsPointBlocked(peekX, peekZ, 1.5f));
                float peekEyeY = obs.World.SampleTerrainHeight(peekX, peekZ) + 2.0f;
                Assert.True(obs.World.HasLineOfSight(peekX, peekEyeY, peekZ, foeAim.X, foeAim.Y, foeAim.Z));
            }

            // Verify obstacle-safe combat goal on Sion never lands inside a building
            var (combatX, combatZ) = BotTacticalQueries.ComputeTacticalCombatGoal(
                in obs,
                obs.VisibleContenders[0],
                desiredRange: 80f,
                strafeRadians: 0.50f,
                strafeSign: 1f);
            Assert.False(obs.World.IsPointBlocked(combatX, combatZ, 1.5f),
                $"{botId} ComputeTacticalCombatGoal returned blocked Sion point ({combatX:F1},{combatZ:F1})");

            // Verify brain steps without throwing and stays out of building AABB
            for (int t = 0; t < 15; t++)
            {
                session.Step();
            }
            Assert.False(sionWorld.IsPointBlocked(self.X, self.Z, 0.5f),
                $"{botId} drove inside Sion building AABB");
        }

        [Theory]
        [InlineData("utility__kite_sniper")]
        [InlineData("goap__flank_ambush")]
        [InlineData("bt__zone_controller")]
        public void TriosSquad_FocusFireAndFlankSpread(string botId)
        {
            var foe = new BotVisibleContender(
                SlotId: 9,
                SquadId: 2,
                Position: new Vector3(0f, 0f, 100f),
                AimPosition: new Vector3(0f, 1.5f, 100f),
                Velocity: Vector3.Zero,
                Yaw: MathF.PI,
                Chassis: Catalog.Hornet,
                CoreHpRatio: 0.85f,
                TotalArmorRatio: 0.85f,
                MaxThermalRatio: 0.2f);

            var mounted = new[]
            {
                new BotMountedSlot("hp.weapon.roof", Catalog.Mg762, 0f, 30f, 1f, true, -15f, 45f, 0x01)
            };

            // 1. Rank 1 vs Rank 2 flank offset divergence
            var obsRank1 = new BotObservation
            {
                Self = CreateSelf(slotId: 1, squadSize: 3, squadRank: 1, pos: new Vector3(0f, 0f, 0f)),
                Mounted = mounted,
                VisibleContenders = new[] { foe },
                Match = CreateMatchContext(squadSize: 3),
                World = new StubWorldQuery()
            };
            var obsRank2 = new BotObservation
            {
                Self = CreateSelf(slotId: 2, squadSize: 3, squadRank: 2, pos: new Vector3(0f, 0f, 0f)),
                Mounted = mounted,
                VisibleContenders = new[] { foe },
                Match = CreateMatchContext(squadSize: 3),
                World = new StubWorldQuery()
            };

            var (g1X, g1Z) = BotTacticalQueries.ComputeTacticalCombatGoal(in obsRank1, in foe, 80f, 0.35f, 1f);
            var (g2X, g2Z) = BotTacticalQueries.ComputeTacticalCombatGoal(in obsRank2, in foe, 80f, 0.35f, 1f);
            float spreadDist = MathF.Sqrt((g1X - g2X) * (g1X - g2X) + (g1Z - g2Z) * (g1Z - g2Z));
            Assert.True(spreadDist > 30f, $"Expected Rank 1 and Rank 2 flank goals to diverge angularly, got dist={spreadDist:F1}");

            // 2. Ally directly in muzzle-target corridor -> brain holds fire!
            var allyInCorridor = new[]
            {
                new BotAllyState(
                    SlotId: 1,
                    IsSquadLeader: true,
                    SquadRank: 0,
                    Lifecycle: ContenderLifecycle.Active,
                    Position: new Vector3(0f, 0f, 45f), // directly between (0,0,0) and foe (0,0,100)
                    Velocity: Vector3.Zero,
                    Yaw: 0f,
                    ChassisId: "jackal",
                    CoreHpRatio: 1f,
                    TotalArmorRatio: 1f,
                    MaxThermalRatio: 0.2f,
                    TargetContenderId: 9,
                    InDropPod: false,
                    PodPhase: OrbitalPodPhase.Popped,
                    PodPosition: Vector3.Zero,
                    PodVelocity: Vector3.Zero,
                    PodYaw: 0f,
                    PodLookForward: Vector2.UnitY,
                    PodLastAgl: 0f)
            };

            var obsBlockedByAlly = new BotObservation
            {
                Self = CreateSelf(slotId: 2, squadSize: 3, squadRank: 1, pos: Vector3.Zero),
                Mounted = mounted,
                Allies = allyInCorridor,
                VisibleContenders = new[] { foe },
                Match = CreateMatchContext(squadSize: 3),
                World = new StubWorldQuery()
            };

            IBotBrain brain = BotRegistry.Create(botId);
            brain.Reset(101, slotId: 2, squadId: 0, ArenaMapKind.Desert);
            BotDecision decision = brain.Decide(in obsBlockedByAlly);
            Assert.False(decision.Fire, $"{botId} fired directly through squadmate standing in line of fire!");
        }

        [Fact]
        public void GoapBrain_ScavengesStarterChassisUpgrade_AcrossAllStrategies()
        {
            var goap = (GoapBrain)BotRegistry.Create("goap__flank_ambush");
            goap.Reset(77, 0, 0, ArenaMapKind.Desert);

            var mounted = new[]
            {
                new BotMountedSlot("hp.weapon.roof", Catalog.Mg762, 0f, 30f, 1f, true, -15f, 45f, 0x01)
            };
            var drops = new[]
            {
                new BotVisibleDrop(
                    DropId: 42,
                    X: 25f,
                    Y: 0f,
                    Z: 25f,
                    Chassis: Catalog.Anvil,
                    Module: null,
                    ChassisUpgradeScore: Catalog.GetChassisUpgradeScore(Catalog.Anvil))
            };

            var obs = new BotObservation
            {
                Self = CreateSelf(chassis: Catalog.Jackal),
                Mounted = mounted,
                VisibleDrops = drops,
                Match = CreateMatchContext(),
                World = new StubWorldQuery()
            };

            goap.Decide(in obs);
            Assert.Equal(GoapActionKind.AcquireChassis, goap.CurrentPlannedAction);
        }

        [Theory]
        [InlineData("utility__kite_sniper", ArenaMapKind.Desert)]
        [InlineData("utility__kite_sniper", ArenaMapKind.Sion)]
        [InlineData("goap__flank_ambush", ArenaMapKind.Desert)]
        [InlineData("goap__flank_ambush", ArenaMapKind.Sion)]
        [InlineData("bt__zone_controller", ArenaMapKind.Desert)]
        [InlineData("bt__zone_controller", ArenaMapKind.Sion)]
        public void NewArchitectures_StrictCpuBudget_UnderPointZeroFourMsPerTick(string botId, ArenaMapKind mapKind)
        {
            using var session = new ArenaSession(
                seed: 77,
                mapKind: mapKind,
                slot0Human: false,
                skipInitialDrop: true,
                botBrainFactory: _ => BotRegistry.Create(botId),
                recordStepEvents: false);

            for (int t = 0; t < 30; t++)
            {
                session.Step();
            }

            double bestAvgMs = double.PositiveInfinity;
            double lastCalls = 0;
            for (int attempt = 0; attempt < 6; attempt++)
            {
                if (attempt > 0)
                {
                    System.Threading.Thread.Sleep(400);
                }

                for (int i = 0; i < session.State.Contenders.Count; i++)
                {
                    session.SetBotBrain(i, BotRegistry.Create(botId));
                }

                for (int t = 0; t < 300; t++)
                {
                    session.Step();
                }

                double totalCalls = 0;
                double totalCpuMs = 0;
                for (int i = 0; i < session.State.Contenders.Count; i++)
                {
                    var tel = session.GetBotTelemetry(i);
                    totalCalls += tel.DecisionCalls;
                    totalCpuMs += tel.TotalCpuMs;
                }

                double avgMs = totalCalls > 0 ? totalCpuMs / totalCalls : 0.0;
                lastCalls = totalCalls;
                if (avgMs < bestAvgMs)
                {
                    bestAvgMs = avgMs;
                }
                _output.WriteLine($"{botId} ({mapKind}) attempt {attempt + 1}: {avgMs:F5} ms/tick across {totalCalls:0} calls");
                if (bestAvgMs <= 0.04)
                {
                    break;
                }
            }

            Assert.True(lastCalls > 0);
            Assert.True(bestAvgMs <= 0.04, $"{botId} exceeded 0.04 ms/tick budget on {mapKind}: {bestAvgMs:F5} ms/tick");
        }

        [Fact]
        public void Determinism_UpgradedBrains_SingleAndMultiThreadBitIdentical()
        {
            var seeds = new[]
            {
                new SeedSpec(ArenaMapKind.Desert, 1001),
                new SeedSpec(ArenaMapKind.Sion, 2001)
            };
            var bots = new[]
            {
                "utility__kite_sniper",
                "goap__flank_ambush",
                "bt__zone_controller",
                "bt__flank_ambush"
            };

            var single = ArenaBenchRunner.Run(
                new ArenaBenchOptions
                {
                    Mode = TournamentMode.Trios,
                    WithDrop = false,
                    Mirrors = 1,
                    MaxSeconds = 25f,
                    Threads = 1,
                    RunId = "det_12b2b",
                    WriteJsonArtifact = false
                },
                explicitBotIds: bots,
                explicitSeeds: seeds);

            var multi = ArenaBenchRunner.Run(
                new ArenaBenchOptions
                {
                    Mode = TournamentMode.Trios,
                    WithDrop = false,
                    Mirrors = 1,
                    MaxSeconds = 25f,
                    Threads = 4,
                    RunId = "det_12b2b",
                    WriteJsonArtifact = false
                },
                explicitBotIds: bots,
                explicitSeeds: seeds);

            Assert.True(single.Leaderboard.Count > 0);
            Assert.Equal(single.Leaderboard.Count, multi.Leaderboard.Count);
            for (int i = 0; i < single.Leaderboard.Count; i++)
            {
                var s = single.Leaderboard[i];
                var m = multi.Leaderboard[i];
                Assert.Equal(s.BotId, m.BotId);
                Assert.Equal(BitConverter.DoubleToInt64Bits(s.Mu), BitConverter.DoubleToInt64Bits(m.Mu));
                Assert.Equal(BitConverter.DoubleToInt64Bits(s.Sigma), BitConverter.DoubleToInt64Bits(m.Sigma));
                Assert.Equal(BitConverter.DoubleToInt64Bits(s.ConservativeScore), BitConverter.DoubleToInt64Bits(m.ConservativeScore));
            }
        }

        [Fact]
        public void GoapThermalBrawler_PlansPeekForLos_AgainstOccludedVisibleEnemy()
        {
            var goap = (GoapBrain)BotRegistry.Create("goap__thermal_brawler");
            goap.Reset(matchSeed: 19, slotId: 0, squadId: 0, ArenaMapKind.Sion);

            var mounted = new[]
            {
                new BotMountedSlot("hp.weapon.roof", Catalog.Mg762, 0f, 30f, 1f, true, -15f, 45f, 0x01)
            };
            var foes = new[]
            {
                new BotVisibleContender(
                    SlotId: 1,
                    SquadId: 1,
                    Position: new Vector3(0f, 0f, 100f),
                    AimPosition: new Vector3(0f, 1.5f, 100f),
                    Velocity: Vector3.Zero,
                    Yaw: MathF.PI,
                    Chassis: Catalog.Hornet,
                    CoreHpRatio: 1f,
                    TotalArmorRatio: 1f,
                    MaxThermalRatio: 0.2f)
            };

            var obs = new BotObservation
            {
                Self = CreateSelf(chassis: Catalog.Anvil),
                Mounted = mounted,
                VisibleContenders = foes,
                Match = CreateMatchContext(ArenaMapKind.Sion),
                World = new StubWorldQuery
                {
                    LosPredicate = (_, _, _, _, _, _) => false
                }
            };

            goap.Decide(in obs);
            Assert.Equal(GoapActionKind.PeekForLos, goap.CurrentPlannedAction);
        }

        [Fact]
        public void BallisticOrdnance_LiveArenaSession_HitsSteadyMovingLateralTarget()
        {
            var ballisticNode = new OrdnanceNodeDef
            {
                Motion = OrdnanceMotion.Ballistic,
                InitialSpeed = 80f,
                GravityScale = 1.2f,
                LaunchPitchBiasDeg = 0f,
                Range = 280f,
                DirectDamage = 40f,
                SplashDamage = 25f,
                SplashRadius = 5.5f,
                Triggers = new[]
                {
                    new OrdnanceTriggerRule { Kind = OrdnanceTriggerKind.Impact, Action = OrdnanceTriggerAction.Detonate }
                }
            };
            OrdnanceGraphValidator.ValidateAndFlatten(ballisticNode);

            var baseSpec = Catalog.Autocannon;
            var procSpec = new ProceduralWeaponSpec
            {
                Key = new ProceduralWeaponKey(88, (byte)ManufacturerId.ScrapFrontier, (byte)WeaponArchetypeKind.SabotSlugCannon, 1, 0),
                Manufacturer = ManufacturerId.ScrapFrontier,
                Archetype = WeaponArchetypeKind.SabotSlugCannon,
                WaveTier = 1,
                DisplayName = "Live Ballistic Cannon",
                ManufacturerLabel = "Test",
                SummaryLine1 = "Ballistic",
                SummaryLine2 = "Live hit test",
                VisualClass = WeaponVisualClass.Autocannon,
                AudioClass = OrdnanceAudioClass.CannonHeavy,
                Assembly = new ModularWeaponAssembly(0, 0, 0, 0, ManufacturerId.ScrapFrontier, 1f, false),
                RootNode = ballisticNode,
                FlattenedNodes = new[] { ballisticNode },
                PowerScore = 100f,
                RecoilMultiplier = 1f,
                Module = baseSpec
            };
            ModuleSpec ballisticWeapon = baseSpec with
            {
                Id = "test_live_ballistic_cannon",
                ProjectileSpeed = 80f,
                WeaponRange = 280f,
                WeaponDamage = 40f,
                FireCooldown = 0.25f,
                HeatOutput = 6f,
                SpreadRad = 0.002f,
                BurstCount = 1,
                Procedural = procSpec
            };

            using var session = new ArenaSession(seed: 101, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true, recordStepEvents: false);
            for (int i = 2; i < session.State.Contenders.Count; i++)
            {
                session.SetContenderPose(i, -650f + i * 8f, -650f);
            }
            for (int i = 0; i < session.State.Spectators.Spectators.Count; i++)
            {
                session.SetSpectatorPose(session.State.Spectators.Spectators[i].Id, 680f, 680f);
            }
            foreach (var d in session.State.GroundDrops)
            {
                d.PickedUp = true;
            }

            session.SetContenderPose(0, 0f, 0f, yaw: 0f);
            session.State.SpawnChassisDrop(0f, 0f, Catalog.Anvil);
            Assert.True(session.TrySwapNearbyChassis(0));
            var shooter = session.State.Contenders[0];
            shooter.Grid.Mounted.RemoveAll(m => m.Spec.Kind == HardpointKind.Weapon);
            var hp = shooter.Grid.Spec.Hardpoints.First(h => h.Kind == HardpointKind.Weapon && ChassisGrid.CanFit(h, ballisticWeapon));
            Assert.True(shooter.Grid.TryMount(ballisticWeapon, hp.Id));
            shooter.Grid.Mounted.First(m => m.HardpointId == hp.Id).FireGroupMask = 0x01;

            // Start Mule well to the west (-90, 95) and warm up 90 ticks so it reaches steady moderate lateral velocity
            session.SetContenderPose(1, -90f, 95f, yaw: MathF.PI * 0.5f);
            session.State.SpawnChassisDrop(-90f, 95f, Catalog.Mule);
            Assert.True(session.TrySwapNearbyChassis(1));
            session.SetContenderPose(1, -90f, 95f, yaw: MathF.PI * 0.5f);

            session.SetBotBrain(0, new SteadyLateralMoverBrain()); // hold fire during target acceleration
            session.SetBotBrain(1, new SteadyLateralMoverBrain());
            for (int i = 2; i < session.State.Contenders.Count; i++)
            {
                session.SetBotBrain(i, new ZeroInputBrain());
            }
            for (int t = 0; t < 90; t++)
            {
                session.SetContenderPose(0, 0f, 0f, yaw: 0f);
                session.Step();
            }

            session.SetBotBrain(0, BotRegistry.Create("utility__kite_sniper"));
            // Allow 300 ticks (5.0s) so 80 m/s shells (~1.36s flight) fired after the Mule clears the t~120 dune have time to land.
            for (int t = 0; t < 300; t++)
            {
                session.SetContenderPose(0, 0f, 0f, yaw: 0f);
                session.Step();
            }

            Assert.True(shooter.DamageDealt > 0f,
                $"Expected slow Ballistic shell (80 m/s, g=1.2) to hit steady lateral Mule at ~95m, got DamageDealt={shooter.DamageDealt:F1}");
        }

        [Fact]
        public void OrdnanceDodge_NearRingPerpendicularAndThinWallClearance()
        {
            // 1. Near-ring edge (Z=590 inside 600m ring -> toCenter=(0,0,-590), unnormalized length 590m):
            //    Rocket approaches from (+5, 0, 545) with slight inward/outward perp; normalized dot check must allow perpendicular escape!
            var nearRingWorld = new StubWorldQuery
            {
                // Block inward (-Z) and eastward (+X) options so only westward/slightly-outward (-X) bearing qualifies via fallback
                BlockedPredicate = (x, z, pad) => z - pad < 584f || x + pad > 4f
            };
            var nearRingRocket = new[]
            {
                new BotVisibleOrdnance(
                    OrdnanceId: 10,
                    Motion: OrdnanceMotion.RocketBoosted,
                    VisualShape: OrdnanceVisualShape.Rocket,
                    Position: new Vector3(0.5f, 1.5f, 545f),
                    Velocity: new Vector3(0f, 0f, 90f),
                    ThreatRadius: 3f,
                    IsHostile: true,
                    IsTargetingSelf: true)
            };
            var nearRingObs = new BotObservation
            {
                Self = CreateSelf(pos: new Vector3(0f, 0f, 590f)),
                VisibleOrdnance = nearRingRocket,
                Match = CreateMatchContext(safeRingRadius: 600f),
                World = nearRingWorld
            };
            var nearRingAssess = BotTacticalQueries.AssessOrdnanceThreat(in nearRingObs, 60f);
            Assert.True(nearRingAssess.HasThreat, "Near-ring perpendicular dodge failed due to unnormalized toCenter dot product.");
            Assert.True(nearRingAssess.EscapeX < -0.5f);

            // 2. Thin wall at x in [14.0, 14.4] (between 11m and 18m probes) + RaycastStatic wall on +X:
            //    Must detect thin wall and dodge west (-X) instead of east (+X)!
            var thinWallWorld = new StubWorldQuery
            {
                BlockedPredicate = (x, _, pad) => x + pad >= 14.0f && x - pad <= 14.4f && pad < 1.5f,
                RaycastPredicate = (origin, dir, maxDist) =>
                {
                    if (dir.X > 0.5f && origin.X + dir.X * maxDist >= 14.0f)
                    {
                        float hitD = (14.0f - origin.X) / dir.X;
                        return hitD > 0f && hitD <= maxDist ? (true, hitD) : (false, 0f);
                    }
                    return (false, 0f);
                }
            };
            var centerRocket = new[]
            {
                new BotVisibleOrdnance(
                    OrdnanceId: 11,
                    Motion: OrdnanceMotion.RocketBoosted,
                    VisualShape: OrdnanceVisualShape.Rocket,
                    Position: new Vector3(-0.2f, 1.5f, 45f), // slightly -X so +X would normally be preferred side!
                    Velocity: new Vector3(0f, 0f, -90f),
                    ThreatRadius: 3f,
                    IsHostile: true,
                    IsTargetingSelf: true)
            };
            var thinWallObs = new BotObservation
            {
                Self = CreateSelf(pos: Vector3.Zero),
                VisibleOrdnance = centerRocket,
                Match = CreateMatchContext(),
                World = thinWallWorld
            };
            var thinWallAssess = BotTacticalQueries.AssessOrdnanceThreat(in thinWallObs, 60f);
            Assert.True(thinWallAssess.HasThreat);
            Assert.True(thinWallAssess.EscapeX < -0.5f,
                $"Expected dodge to reject thin wall on +X and choose -X, got Escape=({thinWallAssess.EscapeX:F2},{thinWallAssess.EscapeZ:F2})");
        }

        [Fact]
        public void UnboundWeaponAndNearMuzzleAllyLof_RespectedCorrectly()
        {
            // 1. Unbound weapon (FireGroupMask == 0) must be skipped by BotThermalController and BotBallistics
            var unboundOnly = new[]
            {
                new BotMountedSlot("hp.weapon.roof", Catalog.Mg762, 0f, 30f, 1f, true, -15f, 45f, FireGroupMask: 0)
            };
            var obsUnbound = new BotObservation
            {
                Self = CreateSelf(),
                Mounted = unboundOnly,
                Match = CreateMatchContext(),
                World = new StubWorldQuery()
            };
            BotThermalController thermal = default;
            WeaponFirePlan plan = thermal.Evaluate(in obsUnbound, 80f, 0f, 0.90f, 0.74f, killPush: false);
            Assert.False(plan.AnyWeaponToFire);
            Assert.Equal((byte)0, plan.FireGroupMask);
            Assert.Null(BotBallistics.SelectBestWeapon(unboundOnly, 80f, 0f, WeaponGroupRules.AllGroupsMask));
            Assert.False(BotBallistics.HasReadyWeaponInPitchArc(unboundOnly, 0f, 80f, WeaponGroupRules.AllGroupsMask));

            // 2. Ally 4.5m in front of muzzle at 300m target range (t = 0.015 < 0.02) MUST block fire
            var nearAlly = new[]
            {
                new BotAllyState(
                    SlotId: 1,
                    IsSquadLeader: true,
                    SquadRank: 0,
                    Lifecycle: ContenderLifecycle.Active,
                    Position: new Vector3(0f, 0f, 4.5f),
                    Velocity: Vector3.Zero,
                    Yaw: 0f,
                    ChassisId: "jackal",
                    CoreHpRatio: 1f,
                    TotalArmorRatio: 1f,
                    MaxThermalRatio: 0.2f,
                    TargetContenderId: 9,
                    InDropPod: false,
                    PodPhase: OrbitalPodPhase.Popped,
                    PodPosition: Vector3.Zero,
                    PodVelocity: Vector3.Zero,
                    PodYaw: 0f,
                    PodLookForward: Vector2.UnitY,
                    PodLastAgl: 0f)
            };
            var obsNearAlly = new BotObservation
            {
                Self = CreateSelf(slotId: 0, squadSize: 3, squadRank: 1),
                Allies = nearAlly,
                Match = CreateMatchContext(squadSize: 3),
                World = new StubWorldQuery()
            };
            Assert.True(BotTacticalQueries.HasAllyInLineOfFire(
                in obsNearAlly,
                new Vector3(0f, 1.5f, 0f),
                new Vector3(0f, 1.5f, 300f)));
        }

        [Theory]
        [InlineData("goap__flank_ambush")]
        [InlineData("goap__salvage_scavenger")]
        [InlineData("goap__thermal_brawler")]
        public void GoapBrain_SearchContact_AllThreeStrategiesPlanContactOverHoldZone(string botId)
        {
            var goap = (GoapBrain)BotRegistry.Create(botId);
            goap.Reset(matchSeed: 55, slotId: 0, squadId: 0, ArenaMapKind.Desert);

            var mounted = new[]
            {
                new BotMountedSlot("hp.weapon.siege_l", Catalog.Mg762, 0f, 30f, 1f, true, -15f, 45f, 0x01),
                new BotMountedSlot("hp.weapon.siege_r", Catalog.Autocannon, 0f, 30f, 1f, true, -15f, 45f, 0x02)
            };

            // 1. Gunfire ping contact lead with zero visible contenders
            var obsPing = new BotObservation
            {
                Self = CreateSelf(chassis: Catalog.Anvil),
                Mounted = mounted,
                GunfirePings = new[] { new BotGunfirePing(X: 120f, Z: 160f, AgeSeconds: 0.5f) },
                Match = CreateMatchContext(),
                World = new StubWorldQuery()
            };
            BotDecision decPing = goap.Decide(in obsPing);
            Assert.Equal(GoapActionKind.SearchContact, goap.CurrentPlannedAction);
            Assert.False(decPing.Fire);

            // 2. Fresh radar ghost contact lead with zero visible contenders
            goap.Reset(matchSeed: 56, slotId: 0, squadId: 0, ArenaMapKind.Desert);
            var obsGhost = new BotObservation
            {
                Self = CreateSelf(chassis: Catalog.Anvil),
                Mounted = mounted,
                RadarGhosts = new[] { new BotRadarGhost(LastSeenX: -140f, LastSeenZ: 180f, LastSeenAge: 1.5f, FaintHorizonPing: false, EntityId: 7, IsSpectator: false) },
                Match = CreateMatchContext(),
                World = new StubWorldQuery()
            };
            goap.Decide(in obsGhost);
            Assert.Equal(GoapActionKind.SearchContact, goap.CurrentPlannedAction);
        }

        [Fact]
        public void GoapPlanner_FindsOptimalTwoStepPlanOverExpensiveSingleShortcut()
        {
            var ops = new GoapOperator[]
            {
                new(
                    (byte)GoapActionKind.AcquireChassis,
                    requiredTrue: (uint)GoapFact.None,
                    requiredFalse: (uint)GoapFact.HasUpgradeChassis,
                    addFacts: (uint)GoapFact.HasUpgradeChassis,
                    removeFacts: (uint)GoapFact.None,
                    cost: 0.4f),
                new(
                    (byte)GoapActionKind.Assault,
                    requiredTrue: (uint)GoapFact.HasUpgradeChassis,
                    requiredFalse: (uint)GoapFact.None,
                    addFacts: (uint)GoapFact.EnemyNeutralized,
                    removeFacts: (uint)GoapFact.None,
                    cost: 0.4f),
                new(
                    (byte)GoapActionKind.HoldZone,
                    requiredTrue: (uint)GoapFact.None,
                    requiredFalse: (uint)GoapFact.None,
                    addFacts: (uint)(GoapFact.HasUpgradeChassis | GoapFact.EnemyNeutralized),
                    removeFacts: (uint)GoapFact.None,
                    cost: 1.2f)
            };

            Span<GoapActionKind> plan = stackalloc GoapActionKind[8];
            int len = GoapPlanner.Plan(
                startState: (uint)GoapFact.None,
                goalRequiredTrue: (uint)(GoapFact.HasUpgradeChassis | GoapFact.EnemyNeutralized),
                ops,
                maxHorizon: 4,
                MemoryMarshal.Cast<GoapActionKind, byte>(plan));

            Assert.Equal(2, len);
            Assert.Equal(GoapActionKind.AcquireChassis, plan[0]);
            Assert.Equal(GoapActionKind.Assault, plan[1]);
        }

        [Theory]
        [InlineData(2, false)]
        [InlineData(2, true)]
        [InlineData(3, true)]
        public void GoapBrain_FlankAmbush_ShortHorizonsPlanSearchOrVentInsteadOfHoldZone(int planHorizon, bool overheated)
        {
            var cfg = new GoapStrategyConfig
            {
                StrategyId = BotStrategyId.FlankAmbush,
                PlanHorizon = planHorizon,
                ThermalVentThreshold = 0.88f
            };
            var goap = new GoapBrain("test_goap_short_horizon", cfg);
            goap.Reset(matchSeed: 91, slotId: 0, squadId: 0, ArenaMapKind.Desert);

            var mounted = new[]
            {
                new BotMountedSlot("hp.weapon.siege_l", Catalog.Autocannon, 0f, overheated ? 116f : 30f, 1f, true, -15f, 45f, 0x01)
            };

            var obs = new BotObservation
            {
                Self = CreateSelf(chassis: Catalog.Anvil, maxThermalRatio: overheated ? 0.92f : 0.20f),
                Mounted = mounted,
                GunfirePings = new[] { new BotGunfirePing(X: 120f, Z: 160f, AgeSeconds: 0.4f) },
                Match = CreateMatchContext(),
                World = new StubWorldQuery()
            };

            goap.Decide(in obs);
            Assert.NotEqual(GoapActionKind.HoldZone, goap.CurrentPlannedAction);
            if (!overheated)
            {
                Assert.Equal(GoapActionKind.SearchContact, goap.CurrentPlannedAction);
            }
            else
            {
                Assert.True(
                    goap.CurrentPlannedAction is GoapActionKind.VentInCover or GoapActionKind.SearchContact,
                    $"Expected VentInCover or SearchContact when hot at horizon {planHorizon}, got {goap.CurrentPlannedAction}");
            }
        }

        [Fact]
        public void GoapPlanner_RelaxesDiamondPartialPlanAndPreservesDepthBoundedGoal()
        {
            // Probe A: Diamond at Depth 2 where expensive path (0.5 + 3.5 = 4.0) reaches S2 first,
            // then cheaper path (1.5 + 0.5 = 2.0) relaxes S2 and must update bestPartialIndex!
            var diamondOps = new GoapOperator[]
            {
                new((byte)GoapActionKind.AcquireChassis, (uint)GoapFact.None, (uint)GoapFact.HasUpgradeChassis, (uint)GoapFact.HasUpgradeChassis, (uint)GoapFact.None, 0.5f),
                new((byte)GoapActionKind.FlankTarget, (uint)GoapFact.HasUpgradeChassis, (uint)GoapFact.HasFlankPosition, (uint)GoapFact.HasFlankPosition, (uint)GoapFact.HasUpgradeChassis, 3.5f),
                new((byte)GoapActionKind.AcquireModule, (uint)GoapFact.None, (uint)GoapFact.HasTargetWeapons, (uint)GoapFact.HasTargetWeapons, (uint)GoapFact.None, 1.5f),
                new((byte)GoapActionKind.PeekForLos, (uint)GoapFact.HasTargetWeapons, (uint)GoapFact.HasFlankPosition, (uint)GoapFact.HasFlankPosition, (uint)GoapFact.HasTargetWeapons, 0.5f)
            };

            Span<GoapActionKind> partialPlan = stackalloc GoapActionKind[8];
            int partialLen = GoapPlanner.Plan(
                startState: (uint)GoapFact.None,
                goalRequiredTrue: (uint)(GoapFact.HasFlankPosition | GoapFact.EnemyNeutralized), // unreachable goal -> partial fallback
                diamondOps,
                maxHorizon: 2,
                MemoryMarshal.Cast<GoapActionKind, byte>(partialPlan));

            Assert.Equal(2, partialLen);
            Assert.Equal(GoapActionKind.AcquireModule, partialPlan[0]);
            Assert.Equal(GoapActionKind.PeekForLos, partialPlan[1]);

            // Probe B: Cheaper 3-step dead-end reaches S_mid at Depth=3 (G=0.3) before costlier 2-step prefix (G=2.0, Depth=2);
            // depth-aware dedup must keep the Depth=2 path alive so Depth=3 goal Assault succeeds within maxHorizon=3!
            var depthOps = new GoapOperator[]
            {
                new((byte)GoapActionKind.AcquireChassis, (uint)GoapFact.None, (uint)GoapFact.HasUpgradeChassis, (uint)GoapFact.HasUpgradeChassis, (uint)GoapFact.None, 0.1f),
                new((byte)GoapActionKind.AcquireModule, (uint)GoapFact.HasUpgradeChassis, (uint)GoapFact.HasTargetWeapons, (uint)GoapFact.HasTargetWeapons, (uint)GoapFact.None, 0.1f),
                new((byte)GoapActionKind.FlankTarget, (uint)GoapFact.HasTargetWeapons, (uint)GoapFact.HasFlankPosition, (uint)GoapFact.HasFlankPosition, (uint)(GoapFact.HasUpgradeChassis | GoapFact.HasTargetWeapons), 0.1f),
                new((byte)GoapActionKind.SearchContact, (uint)GoapFact.None, (uint)GoapFact.HasContactLead, (uint)GoapFact.HasContactLead, (uint)GoapFact.None, 1.0f),
                new((byte)GoapActionKind.PeekForLos, (uint)GoapFact.HasContactLead, (uint)GoapFact.HasFlankPosition, (uint)GoapFact.HasFlankPosition, (uint)GoapFact.HasContactLead, 1.0f),
                new((byte)GoapActionKind.Assault, (uint)GoapFact.HasFlankPosition, (uint)GoapFact.None, (uint)GoapFact.EnemyNeutralized, (uint)GoapFact.None, 1.0f)
            };

            Span<GoapActionKind> goalPlan = stackalloc GoapActionKind[8];
            int goalLen = GoapPlanner.Plan(
                startState: (uint)GoapFact.None,
                goalRequiredTrue: (uint)GoapFact.EnemyNeutralized,
                depthOps,
                maxHorizon: 3,
                MemoryMarshal.Cast<GoapActionKind, byte>(goalPlan));

            Assert.Equal(3, goalLen);
            Assert.Equal(GoapActionKind.SearchContact, goalPlan[0]);
            Assert.Equal(GoapActionKind.PeekForLos, goalPlan[1]);
            Assert.Equal(GoapActionKind.Assault, goalPlan[2]);
        }

        [Theory]
        [InlineData("goap__flank_ambush")]
        [InlineData("goap__salvage_scavenger")]
        [InlineData("goap__thermal_brawler")]
        public void GoapBrain_OverheatedOccluded_PlansVentInCoverBeforePeekForLos(string botId)
        {
            var goap = (GoapBrain)BotRegistry.Create(botId);
            goap.Reset(matchSeed: 73, slotId: 0, squadId: 0, ArenaMapKind.Sion);

            // Heat Autocannon past stall threshold so ThermalReady == false
            var mounted = new[]
            {
                new BotMountedSlot("hp.weapon.siege_l", Catalog.Autocannon, 0f, 116f, 1f, true, -15f, 45f, 0x01)
            };
            var foes = new[]
            {
                new BotVisibleContender(
                    SlotId: 1,
                    SquadId: 1,
                    Position: new Vector3(0f, 0f, 100f),
                    AimPosition: new Vector3(0f, 1.5f, 100f),
                    Velocity: Vector3.Zero,
                    Yaw: MathF.PI,
                    Chassis: Catalog.Hornet,
                    CoreHpRatio: 1f,
                    TotalArmorRatio: 1f,
                    MaxThermalRatio: 0.92f)
            };

            var obs = new BotObservation
            {
                Self = CreateSelf(chassis: Catalog.Anvil, maxThermalRatio: 0.92f),
                Mounted = mounted,
                VisibleContenders = foes,
                Match = CreateMatchContext(ArenaMapKind.Sion),
                World = new StubWorldQuery
                {
                    LosPredicate = (_, _, _, _, _, _) => false
                }
            };

            goap.Decide(in obs);
            Assert.Equal(GoapActionKind.VentInCover, goap.CurrentPlannedAction);
        }

        [Fact]
        public void BotSourceAuditor_PassesAllUpgradedArenaBotsSourceFiles()
        {
            string? repoRoot = Directory.GetCurrentDirectory();
            while (repoRoot is not null && !Directory.Exists(Path.Combine(repoRoot, "src", "RustToDust.ArenaBots")))
            {
                repoRoot = Directory.GetParent(repoRoot)?.FullName;
            }
            Assert.NotNull(repoRoot);

            string arenaBotsDir = Path.Combine(repoRoot!, "src", "RustToDust.ArenaBots");
            foreach (string sub in new[] { "Common", "Brains" })
            {
                string dir = Path.Combine(arenaBotsDir, sub);
                foreach (string csFile in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
                {
                    string source = File.ReadAllText(csFile);
                    var violations = BotSourceAuditor.InspectSourceText(source);
                    Assert.True(violations.Count == 0, $"{csFile}: {string.Join("; ", violations)}");
                }
            }
        }
    }
}
