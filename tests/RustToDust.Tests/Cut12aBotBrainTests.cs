using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using RustToDust.ArenaBots.Brains;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    public sealed class Cut12aBotBrainTests
    {
        private readonly ITestOutputHelper _output;

        public Cut12aBotBrainTests(ITestOutputHelper output)
        {
            _output = output;
        }
        private sealed class SpyBotBrain : IBotBrain
        {
            public string Id => "spy_audit";
            public int VisibleContenderCount { get; private set; }
            public int VisibleSpectatorCount { get; private set; }
            public int VisibleDropCount { get; private set; }
            public int VisibleOrdnanceCount { get; private set; }
            public int RadarGhostCount { get; private set; }
            public BotRadarGhost[] LastRadarGhosts { get; private set; } = Array.Empty<BotRadarGhost>();
            public int GunfirePingCount { get; private set; }
            public float LastObservedGunfireX { get; private set; }
            public float LastObservedGunfireZ { get; private set; }

            public BotVisiblePod[] LastVisiblePods { get; private set; } = Array.Empty<BotVisiblePod>();
            public float? ExtremeTerrainSampleY { get; private set; }
            public float? ClampedTerrainSampleY { get; private set; }
            public Vector3? ExtremeTerrainProbeOffset { get; set; }

            public bool ProbeLosOver450 { get; private set; }
            public bool ProbeRaycastHitStatic { get; private set; }
            public float ProbeRaycastHitDist { get; private set; }
            public Vector3? RaycastProbeOrigin { get; set; }
            public Vector3 RaycastProbeDir { get; set; } = Vector3.UnitZ;
            public float RaycastProbeMaxDist { get; set; } = 100f;
            public Vector3? LosProbeTarget { get; set; }

            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { }

            public BotDecision Decide(in BotObservation obs)
            {
                VisibleContenderCount = obs.VisibleContenders.Length;
                VisibleSpectatorCount = obs.VisibleSpectators.Length;
                VisibleDropCount = obs.VisibleDrops.Length;
                VisibleOrdnanceCount = obs.VisibleOrdnance.Length;
                RadarGhostCount = obs.RadarGhosts.Length;
                LastRadarGhosts = obs.RadarGhosts.ToArray();
                LastVisiblePods = obs.VisiblePods.ToArray();

                if (ExtremeTerrainProbeOffset is { } off)
                {
                    ExtremeTerrainSampleY = obs.World.SampleTerrainHeight(off.X, off.Z);
                    ClampedTerrainSampleY = obs.World.SampleTerrainHeight(
                        obs.Self.Position.X + obs.World.MaxSensorRangeMeters,
                        obs.Self.Position.Z);
                }

                GunfirePingCount = obs.GunfirePings.Length;
                if (obs.GunfirePings.Length > 0)
                {
                    LastObservedGunfireX = obs.GunfirePings[0].X;
                    LastObservedGunfireZ = obs.GunfirePings[0].Z;
                }

                float eyeY = MatchRules.GetObserverEyeY(obs.Self.Position.Y, obs.Self.Chassis);
                ProbeLosOver450 = obs.World.HasLineOfSight(
                    obs.Self.Position.X, eyeY, obs.Self.Position.Z,
                    obs.Self.Position.X + 460f, eyeY, obs.Self.Position.Z);

                if (LosProbeTarget is { } lt)
                {
                    ProbeLosOver450 = obs.World.HasLineOfSight(
                        obs.Self.Position.X, eyeY, obs.Self.Position.Z,
                        lt.X, lt.Y, lt.Z);
                }

                if (RaycastProbeOrigin is { } ro)
                {
                    ProbeRaycastHitStatic = obs.World.RaycastStatic(ro, RaycastProbeDir, RaycastProbeMaxDist, out float hitDist);
                    ProbeRaycastHitDist = hitDist;
                }

                return new BotDecision(
                    Throttle: 0f,
                    Steer: 0f,
                    AimWorldX: obs.Self.Position.X + MathF.Sin(obs.Self.Yaw) * 20f,
                    AimWorldZ: obs.Self.Position.Z + MathF.Cos(obs.Self.Yaw) * 20f,
                    Fire: false,
                    Brake: true);
            }
        }

        [Fact]
        public void FogOfWar_AntiCheatAudit_HiddenEntitiesNeverAppearInObservation_DesertAndSion()
        {
            // 1. Desert bunker occlusion + dynamic raycast immunity + frozen radar ghosts
            using (var session = new ArenaSession(seed: 12, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true))
            {
                var box = session.State.ArenaCoverBoxes.First(b => b.HalfY >= 2.8f);
                var spy = new SpyBotBrain();
                var bot = session.State.Contenders[0];
                var enemy = session.State.Contenders[1];
                session.SetBotBrain(bot.Id, spy);
                session.SetBotBrain(enemy.Id, new BaselineBotBrain(disableScavenging: true));

                for (int i = 2; i < session.State.Contenders.Count; i++)
                {
                    session.SetContenderPose(i, -680f + i * 6f, -680f);
                    session.SetBotBrain(i, new BaselineBotBrain(disableScavenging: true));
                }
                for (int i = 0; i < session.State.Spectators.Spectators.Count; i++)
                {
                    session.SetSpectatorPose(session.State.Spectators.Spectators[i].Id, 680f, 680f);
                }
                foreach (var d in session.State.GroundDrops)
                {
                    d.PickedUp = true;
                }

                // Step 1: briefly place enemy in open LOS to create a radar contact, then move behind cover
                float botX = box.X;
                float botZ = box.Z - box.HalfZ - 10f;
                session.SetContenderPose(bot.Id, botX, botZ, yaw: 0f);
                session.SetContenderPose(enemy.Id, box.X + 12f, botZ, yaw: 0f);
                session.Step();
                Assert.Equal(1, spy.VisibleContenderCount);

                float frozenSeenX = enemy.X;
                float frozenSeenZ = enemy.Z;

                // Now occlude enemy, a spectator, a ground drop, and an active rocket behind the bunker
                float occX = box.X;
                float occZ = box.Z + box.HalfZ + 12f;
                session.SetContenderPose(bot.Id, box.X, box.Z - box.HalfZ - 10f, yaw: 0f);
                session.SetContenderPose(enemy.Id, occX, occZ, yaw: 0f);
                var spec = session.State.Spectators.Spectators[0];
                session.SetSpectatorPose(spec.Id, box.X + 2f, occZ + 2f, yaw: 0f);
                session.State.SpawnChassisDrop(box.X - 2f, occZ + 3f, Catalog.Anvil);

                var sabot = ProceduralWeaponGenerator.CreateDreamSabotSled();
                var sabotMounted = new MountedModule(sabot.Module, "hp.weapon.roof", 20f);
                session.Ordnance.FireWeapon(new OrdnanceFireRequest(
                    Module: sabotMounted,
                    ShooterStableId: ArenaSession.ContenderStableIdBase + (ulong)enemy.Id,
                    ShooterContender: enemy,
                    ShooterLabel: enemy.Name,
                    IsSpectatorShooter: false,
                    ShooterEntityId: enemy.Id,
                    ShooterPos: new Vector3(occX, enemy.Y, occZ),
                    MuzzlePos: new Vector3(occX, enemy.Y + 2.5f, occZ + 3f),
                    AimDir: Vector3.Normalize(new Vector3(0f, 0.08f, 1f)),
                    AimDist: 140f,
                    SpreadRad: 0f,
                    TargetEntityStableId: 0,
                    RootDef: OrdnanceCatalogMapper.ResolveRoot(sabot.Module),
                    WeaponKey: sabot.Key));
                Assert.True(session.Ordnance.ActiveCount > 0, "Expected live occluded ordnance in pool");

                // Step across 8 ticks while enemy shifts behind cover; verify zero leaks and frozen ghost coords

                for (int t = 0; t < 8; t++)
                {
                    float shiftedX = box.X + (t % 2 == 0 ? 3.5f : -3.5f);
                    session.SetContenderPose(bot.Id, box.X, box.Z - box.HalfZ - 10f, yaw: 0f);
                    session.SetContenderPose(enemy.Id, shiftedX, occZ, yaw: 0f);
                    session.SetSpectatorPose(spec.Id, box.X + 2f, occZ + 2f, yaw: 0f);
                    session.Step();

                    Assert.Equal(0, spy.VisibleContenderCount);
                    Assert.Equal(0, spy.VisibleSpectatorCount);
                    Assert.Equal(0, spy.VisibleDropCount);
                    Assert.Equal(0, spy.VisibleOrdnanceCount);
                    Assert.False(spy.ProbeLosOver450, "World.HasLineOfSight must return false past 450m");

                    // Radar ghost must stay frozen at pre-occlusion coords (never leak live shiftedX)
                    Assert.Contains(spy.LastRadarGhosts, g =>
                        !g.IsSpectator &&
                        g.EntityId == enemy.Id &&
                        MathF.Abs(g.LastSeenX - frozenSeenX) < 0.5f &&
                        MathF.Abs(g.LastSeenZ - frozenSeenZ) < 0.5f);
                }

                // Verify RaycastStatic skips dynamic contenders in open air!
                session.SetContenderPose(bot.Id, -120f, -120f, yaw: 0f);
                session.SetContenderPose(enemy.Id, -120f, -95f, yaw: MathF.PI); // 25m directly in front (+Z)
                float botEyeY = MatchRules.GetObserverEyeY(bot.Y, bot.Grid.Spec);
                spy.RaycastProbeOrigin = new Vector3(-120f, botEyeY, -120f);
                spy.RaycastProbeDir = Vector3.UnitZ;
                spy.RaycastProbeMaxDist = 40f;
                session.Step();

                if (spy.ProbeRaycastHitStatic)
                {
                    // If terrain wasn't hit, it certainly didn't hit at 25m on the contender!
                    Assert.True(MathF.Abs(spy.ProbeRaycastHitDist - 25f) > 2f,
                        $"RaycastStatic hit dynamic contender at {spy.ProbeRaycastHitDist:F2}m!");
                }
            }

            // 2. Sion building occlusion + 340m gunfire filter
            using (var session = new ArenaSession(seed: 12, ArenaMapKind.Sion, slot0Human: false, skipInitialDrop: true))
            {
                var sion = session.State.SionMap!;
                var bldg = sion.Buildings.First(b =>
                    b.RoofY - b.GroundY >= 7f &&
                    b.HalfX >= 6f &&
                    b.HalfZ >= 4f &&
                    MathF.Abs(b.CenterX) < 700f &&
                    MathF.Abs(b.CenterZ) < 700f);

                var spy = new SpyBotBrain();
                var bot = session.State.Contenders[0];
                var enemy = session.State.Contenders[1];
                session.SetBotBrain(bot.Id, spy);

                for (int i = 2; i < session.State.Contenders.Count; i++)
                {
                    session.SetContenderPose(i, -1200f + i * 10f, -1200f);
                }
                for (int i = 0; i < session.State.Spectators.Spectators.Count; i++)
                {
                    session.SetSpectatorPose(session.State.Spectators.Spectators[i].Id, 1200f, 1200f);
                }
                foreach (var d in session.State.GroundDrops)
                {
                    d.PickedUp = true;
                }

                float z1 = bldg.CenterZ - bldg.HalfZ - 8f;
                float z2 = bldg.CenterZ + bldg.HalfZ + 8f;
                session.SetContenderPose(bot.Id, bldg.CenterX, z1, yaw: 0f);
                session.SetContenderPose(enemy.Id, bldg.CenterX, z2, yaw: MathF.PI);

                // Verify gunfire > 340m is excluded, <= 340m is included
                session.State.RecordGunfire(bot.X + 420f, bot.Z);
                session.Step();
                Assert.Equal(0, spy.VisibleContenderCount);
                Assert.Equal(0, spy.GunfirePingCount);

                session.State.RecordGunfire(bot.X + 120f, bot.Z);
                session.Step();
                Assert.Equal(0, spy.VisibleContenderCount);
                Assert.Equal(1, spy.GunfirePingCount);
                Assert.Equal(bot.X + 120f, spy.LastObservedGunfireX, 1);
            }
        }

        [Theory]
        [InlineData(ArenaMapKind.Desert, 42)]
        [InlineData(ArenaMapKind.Sion, 107)]
        public void Determinism_IdenticalSeedAndBrains_ProduceByteIdenticalState(ArenaMapKind mapKind, int seed)
        {
            static (float[] Pos, float[] Hp, float[] Dmg, int[] Kills, int[] Upgrades) RunMatch(ArenaMapKind map, int s, bool recordEvents)
            {
                using var session = new ArenaSession(
                    seed: s,
                    mapKind: map,
                    slot0Human: false,
                    skipInitialDrop: true,
                    recordStepEvents: recordEvents);

                for (int t = 0; t < 300; t++)
                {
                    session.Step();
                }

                int n = session.State.Contenders.Count;
                var pos = new float[n * 3];
                var hp = new float[n];
                var dmg = new float[n];
                var kills = new int[n];
                var upgrades = new int[n];
                for (int i = 0; i < n; i++)
                {
                    var c = session.State.Contenders[i];
                    pos[i * 3 + 0] = c.X;
                    pos[i * 3 + 1] = c.Y;
                    pos[i * 3 + 2] = c.Z;
                    hp[i] = c.Grid.CoreHp + c.Grid.TotalArmorRatio();
                    dmg[i] = c.DamageDealt;
                    kills[i] = c.ContenderKills;
                    upgrades[i] = c.UpgradesCompleted;
                }
                return (pos, hp, dmg, kills, upgrades);
            }

            var runA = RunMatch(mapKind, seed, recordEvents: true);
            var runB = RunMatch(mapKind, seed, recordEvents: false);

            for (int i = 0; i < runA.Pos.Length; i++)
            {
                Assert.Equal(BitConverter.SingleToInt32Bits(runA.Pos[i]), BitConverter.SingleToInt32Bits(runB.Pos[i]));
            }
            for (int i = 0; i < runA.Hp.Length; i++)
            {
                Assert.Equal(BitConverter.SingleToInt32Bits(runA.Hp[i]), BitConverter.SingleToInt32Bits(runB.Hp[i]));
                Assert.Equal(BitConverter.SingleToInt32Bits(runA.Dmg[i]), BitConverter.SingleToInt32Bits(runB.Dmg[i]));
                Assert.Equal(runA.Kills[i], runB.Kills[i]);
                Assert.Equal(runA.Upgrades[i], runB.Upgrades[i]);
            }
        }

        [Theory]
        [InlineData(ArenaMapKind.Desert)]
        [InlineData(ArenaMapKind.Sion)]
        public void BaselineBotBrain_CpuBudget_StaysUnderQuarterMillisecondPerTick(ArenaMapKind mapKind)
        {
            ArenaSession.PerfEnabled = false;
            ArenaSession.PerfAiMs = 0.0;

            using var session = new ArenaSession(
                seed: 77,
                mapKind: mapKind,
                slot0Human: false,
                skipInitialDrop: true,
                recordStepEvents: false);

            // Warm 30 ticks so JIT doesn't skew steady-state measurement
            for (int t = 0; t < 30; t++)
            {
                session.Step();
            }

            // Reset telemetry via SetBotBrain to measure steady-state 300 ticks
            for (int i = 0; i < session.State.Contenders.Count; i++)
            {
                session.SetBotBrain(i, new BaselineBotBrain());
            }

            for (int t = 0; t < 300; t++)
            {
                session.Step();
            }

            Assert.Equal(0.0, ArenaSession.PerfAiMs);

            double totalCalls = 0;
            double totalCpuMs = 0;
            for (int i = 0; i < session.State.Contenders.Count; i++)
            {
                var tel = session.GetBotTelemetry(i);
                totalCalls += tel.DecisionCalls;
                totalCpuMs += tel.TotalCpuMs;
            }

            double avgMs = totalCalls > 0 ? totalCpuMs / totalCalls : 0.0;
            _output.WriteLine($"BaselineBotBrain steady-state CPU ({mapKind}): {avgMs:F5} ms/tick across {totalCalls:0} calls");
            Assert.True(totalCalls > 0);
            Assert.True(avgMs <= 0.25, $"Expected BaselineBotBrain steady-state CPU <= 0.25 ms/tick on {mapKind}, got {avgMs:F4} ms/tick");
        }

        [Fact]
        public void EndToEnd_DropPodSteeringCargoEquipAndCombatKills_FlowThroughIBotBrain()
        {
            // 1. Squad drop pod steering + touchdown separation via IBotBrain
            using (var dropSession = new ArenaSession(seed: 42, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: false, squadSize: 3, recordStepEvents: false))
            {
                for (int t = 0; t < 2200; t++)
                {
                    dropSession.Step();
                    if (dropSession.State.Contenders.All(c => c.IsGroundedActive))
                    {
                        break;
                    }
                }
                Assert.All(dropSession.State.Contenders, c => Assert.True(c.IsGroundedActive));
                for (int s = 0; s < 4; s++)
                {
                    int b0 = s * 3;
                    for (int a = 0; a < 3; a++)
                    {
                        for (int b = a + 1; b < 3; b++)
                        {
                            var ca = dropSession.State.Contenders[b0 + a];
                            var cb = dropSession.State.Contenders[b0 + b];
                            float d = MathF.Sqrt((ca.X - cb.X) * (ca.X - cb.X) + (ca.Z - cb.Z) * (ca.Z - cb.Z));
                            Assert.True(d >= 11.5f, $"Squad {s} bots {a} & {b} landed too close: {d:F2}m");
                        }
                    }
                }
            }

            // 2. Cargo equip + combat kill + elimination telemetry via IBotBrain
            using (var combatSession = new ArenaSession(seed: 12, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true, recordStepEvents: false))
            {
                var attacker = combatSession.State.Contenders[0];
                var victim = combatSession.State.Contenders[1];
                combatSession.SetBotBrain(attacker.Id, new BaselineBotBrain(disableScavenging: true));
                combatSession.SetBotBrain(victim.Id, new BaselineBotBrain(disableScavenging: true));

                for (int i = 2; i < combatSession.State.Contenders.Count; i++)
                {
                    combatSession.SetContenderPose(i, -680f + i * 6f, -680f);
                    combatSession.SetBotBrain(i, new BaselineBotBrain(disableScavenging: true));
                }

                // Equip autocannon from cargo via BotDecision
                combatSession.SetContenderPose(attacker.Id, 0f, 0f, yaw: 0f);
                attacker.Grid.Cargo.Add(Catalog.Autocannon);
                combatSession.SetBotBrain(victim.Id, new SpyBotBrain());
                combatSession.SetContenderPose(victim.Id, 0f, 35f, yaw: MathF.PI);
                victim.RespawnsRemaining = 0;
                // Weaken victim core/armor so combat finishes cleanly within 8s
                for (int y = 0; y < victim.Grid.Spec.Height; y++)
                {
                    for (int x = 0; x < victim.Grid.Spec.Width; x++)
                    {
                        victim.Grid.Armor[x, y] = 0f;
                    }
                }
                victim.Grid.ApplyReplicatedDamage(0, 0, 0f, 20f, 18f, victim.Grid.HitSequence + 1);
                Assert.True(victim.Alive);

                int upgradesBefore = attacker.UpgradesCompleted;
                for (int t = 0; t < 480 && victim.Alive; t++)
                {
                    combatSession.Step();
                }

                Assert.True(attacker.UpgradesCompleted > upgradesBefore, "Expected cargo equip via BotDecision to increment UpgradesCompleted");
                Assert.Contains(attacker.Grid.Mounted, m => m.Spec.Id == Catalog.Autocannon.Id);
                Assert.True(attacker.DamageDealt > 0f, "Expected DamageDealt telemetry from IBotBrain combat");
                Assert.False(victim.Alive);
                Assert.Equal(ContenderLifecycle.Eliminated, victim.Lifecycle);
                Assert.NotNull(victim.EliminatedAtTime);
                Assert.True(victim.EliminationOrder > 0);
                Assert.True(attacker.ContenderKills >= 1);
            }
        }

        [Fact]
        public void NegativeAuthorityCheck_ObsoleteSplitBrainSymbolsRemovedFromCore()
        {
            var binding = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

            Assert.Null(typeof(MatchRules).GetMethod("UpdateAiContenders", binding));
            Assert.Null(typeof(MatchRules).GetMethod("AutoEquipAiCargo", binding));
            Assert.Null(typeof(OrbitalDropSystem).GetMethod("UpdateAiPodSteering", binding));
            Assert.Null(typeof(OrbitalDropSystem).GetMethod("IsGroundDropClaimedBySquadmate", binding));
            Assert.Null(typeof(ContenderState).GetProperty("AiScavengeCooldown", binding));
            Assert.Null(typeof(MatchState).GetProperty("LastGunfireX", binding));
            Assert.Null(typeof(MatchState).GetProperty("LastGunfireZ", binding));
            Assert.Null(typeof(MatchState).GetProperty("LastGunfireTime", binding));
        }

        private sealed class AdversarialDecisionBrain : IBotBrain
        {
            private int _step;
            public string Id => "adversarial_nan";
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { _step = 0; }

            public BotDecision Decide(in BotObservation obs)
            {
                int k = _step++;
                return (k % 5) switch
                {
                    0 => new BotDecision(float.NaN, float.NaN, float.NaN, float.NaN, Fire: true, AimWorldY: float.NaN, VerticalThrottle: float.NaN, ExtraSpreadRad: float.NaN),
                    1 => new BotDecision(float.PositiveInfinity, float.NegativeInfinity, float.PositiveInfinity, float.NegativeInfinity, Fire: true, AimWorldY: float.PositiveInfinity, VerticalThrottle: float.PositiveInfinity, ExtraSpreadRad: float.PositiveInfinity),
                    2 => new BotDecision(float.NegativeInfinity, float.PositiveInfinity, float.MaxValue, float.MaxValue, Fire: true, AimWorldY: float.MaxValue, VerticalThrottle: float.NegativeInfinity, ExtraSpreadRad: float.NegativeInfinity),
                    3 => new BotDecision(1e9f, -1e9f, -float.MaxValue, -float.MaxValue, Fire: true, AimWorldY: -float.MaxValue, VerticalThrottle: 1e9f, ExtraSpreadRad: 1e9f),
                    _ => new BotDecision(0.5f, -0.5f, float.MaxValue, -float.MaxValue, Fire: true, AimWorldY: float.NaN, VerticalThrottle: 0.5f, ExtraSpreadRad: float.NaN)
                };
            }
        }

        [Fact]
        public void AdversarialBotDecision_NaNInfinityAndMaxValue_NeverCrashesBox3DOrCorruptsDropPods()
        {
            static void AssertAllPosesAndPodsFinite(ArenaSession s)
            {
                foreach (var c in s.State.Contenders)
                {
                    Assert.True(float.IsFinite(c.X) && float.IsFinite(c.Y) && float.IsFinite(c.Z),
                        $"Contender {c.Id} ({c.Grid.Spec.Id}) non-finite pos ({c.X},{c.Y},{c.Z})");
                    Assert.True(float.IsFinite(c.VelX) && float.IsFinite(c.VelY) && float.IsFinite(c.VelZ),
                        $"Contender {c.Id} non-finite vel");
                    Assert.True(float.IsFinite(c.Yaw) && float.IsFinite(c.AimX) && float.IsFinite(c.AimZ),
                        $"Contender {c.Id} non-finite yaw/aim");
                }
                foreach (var pod in s.State.OrbitalDrop.ActivePods)
                {
                    Assert.True(float.IsFinite(pod.X) && float.IsFinite(pod.Y) && float.IsFinite(pod.Z),
                        $"Pod {pod.PodId} non-finite pos ({pod.X},{pod.Y},{pod.Z})");
                    Assert.True(float.IsFinite(pod.VelX) && float.IsFinite(pod.VelY) && float.IsFinite(pod.VelZ),
                        $"Pod {pod.PodId} non-finite vel");
                    Assert.True(float.IsFinite(pod.Yaw), $"Pod {pod.PodId} non-finite yaw");
                }
            }

            // 1. DropPod adversarial NaN/Inf/MaxValue across multiple ticks
            using (var podSession = new ArenaSession(seed: 19, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: false, recordStepEvents: false))
            {
                podSession.SetBotBrain(0, new AdversarialDecisionBrain());
                for (int t = 0; t < 20; t++)
                {
                    podSession.Step();
                    AssertAllPosesAndPodsFinite(podSession);
                }
            }

            // 2. Grounded chassis: Jackal, Anvil, Hornet, Raptor
            var chassisList = new[] { Catalog.Jackal, Catalog.Anvil, Catalog.Hornet, Catalog.Raptor };
            foreach (var spec in chassisList)
            {
                using var session = new ArenaSession(seed: 19, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true, recordStepEvents: false);
                var c = session.State.Contenders[0];
                session.SetContenderPose(0, 0f, 0f, yaw: 0f);
                if (spec.Id != Catalog.Jackal.Id)
                {
                    session.State.SpawnChassisDrop(0f, 0f, spec);
                    Assert.True(session.TrySwapNearbyChassis(0), $"Failed to swap to {spec.Id}");
                }
                session.SetBotBrain(0, new AdversarialDecisionBrain());
                for (int t = 0; t < 15; t++)
                {
                    session.Step();
                    AssertAllPosesAndPodsFinite(session);
                }
            }
        }

        [Fact]
        public void FogOfWar_VisiblePods_Wave0Ghosts_RaycastSphere_AndExtremeTerrainClamp_NeverLeak()
        {
            // (2a) Solo mode (EnableNetworkPvs = false) must NOT leak occluded enemy drop pods in VisiblePods
            using (var podLeakSession = new ArenaSession(seed: 12, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: false, recordStepEvents: false))
            {
                podLeakSession.EnableNetworkPvs = false;
                var box = podLeakSession.State.ArenaCoverBoxes.First(b => b.HalfY >= 2.8f);
                var spy = new SpyBotBrain();
                podLeakSession.SetBotBrain(0, spy);
                // Ground slot 0 on north side of bunker; place enemy contender 1's drop pod low on south side behind bunker
                podLeakSession.SetContenderPose(0, box.X, box.Z - box.HalfZ - 10f, yaw: 0f);
                var enemyPod = podLeakSession.State.OrbitalDrop.ActivePods.First(p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == 1);
                enemyPod.X = box.X;
                enemyPod.Z = box.Z + box.HalfZ + 10f;
                enemyPod.Y = podLeakSession.State.Terrain.SampleHeight(enemyPod.X, enemyPod.Z) + 0.5f;
                podLeakSession.State.Contenders[1].X = enemyPod.X;
                podLeakSession.State.Contenders[1].Y = enemyPod.Y + podLeakSession.State.Contenders[1].Grid.Spec.HalfHeight;
                podLeakSession.State.Contenders[1].Z = enemyPod.Z;

                podLeakSession.Step();
                Assert.DoesNotContain(spy.LastVisiblePods, p => p.PodKind == OrbitalPodKind.Contender && p.ContenderId == 1);
            }

            // (2b) Wave-0 Orbital Drop on Sion: zero cross-map enemy drop ghosts on first post-landing tick
            using (var sionDropSession = new ArenaSession(seed: 42, ArenaMapKind.Sion, slot0Human: false, skipInitialDrop: false, recordStepEvents: false))
            {
                var spy = new SpyBotBrain();
                sionDropSession.SetBotBrain(0, spy);
                var self = sionDropSession.State.Contenders[0];

                bool landed = false;
                for (int t = 0; t < 2400; t++)
                {
                    sionDropSession.Step();
                    if (self.IsGroundedActive)
                    {
                        landed = true;
                        break;
                    }
                }
                Assert.True(landed, "Slot 0 did not land within 2400 ticks");
                // Step one post-landing tick so SpyBotBrain observes the first grounded BotObservation
                sionDropSession.Step();
                int crossMapEnemyGhosts = spy.LastRadarGhosts.Count(g =>
                    !g.IsSpectator &&
                    ((g.LastSeenX - self.X) * (g.LastSeenX - self.X) + (g.LastSeenZ - self.Z) * (g.LastSeenZ - self.Z)) > 200f * 200f);
                Assert.Equal(0, crossMapEnemyGhosts);
            }

            // (2c & 2d) RaycastStatic analytical 450m sphere cap & ClampHorizontal extreme coordinate (1e20f)
            using (var worldSession = new ArenaSession(seed: 12, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true, recordStepEvents: false))
            {
                var spy = new SpyBotBrain();
                worldSession.SetBotBrain(0, spy);
                worldSession.SetContenderPose(0, 0f, 0f, yaw: 0f);
                for (int i = 1; i < worldSession.State.Contenders.Count; i++)
                {
                    worldSession.SetContenderPose(i, -650f + i * 8f, -650f);
                }

                float eyeY = MatchRules.GetObserverEyeY(worldSession.State.Contenders[0].Y, worldSession.State.Contenders[0].Grid.Spec);
                spy.RaycastProbeOrigin = new Vector3(448f, eyeY, 0f);
                spy.RaycastProbeDir = Vector3.UnitX;
                spy.RaycastProbeMaxDist = 450f; // would reach +898m (past +772m boundary) without sphere cap!
                spy.ExtremeTerrainProbeOffset = new Vector3(1e20f, 0f, 0f);

                worldSession.Step();

                Assert.False(spy.ProbeRaycastHitStatic,
                    $"RaycastStatic from +448m along +X hit static geometry at +{448f + spy.ProbeRaycastHitDist:F1}m outside 450m sphere");
                Assert.NotNull(spy.ExtremeTerrainSampleY);
                Assert.NotNull(spy.ClampedTerrainSampleY);
                Assert.Equal(spy.ClampedTerrainSampleY!.Value, spy.ExtremeTerrainSampleY!.Value, precision: 3);
            }
        }

        [Fact]
        public void SetHumanSlot_DisconnectReclaim_ResetsStaleBotBrainState()
        {
            using var session = new ArenaSession(seed: 12, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true, recordStepEvents: false);
            var bot = session.State.Contenders[0];
            session.SetContenderPose(0, 0f, 0f, yaw: 0f);
            for (int i = 1; i < session.State.Contenders.Count; i++)
            {
                session.SetContenderPose(i, -650f + i * 10f, -650f);
            }
            foreach (var d in session.State.GroundDrops)
            {
                d.PickedUp = true;
            }

            // Bot scavenges Hornet, arming BaselineBotBrain._scavengeCooldown = 4.0s
            session.State.SpawnChassisDrop(0f, 2f, Catalog.Hornet);
            for (int t = 0; t < 20 && bot.Grid.Spec.Id != Catalog.Hornet.Id; t++)
            {
                session.Step();
            }
            Assert.Equal(Catalog.Hornet.Id, bot.Grid.Spec.Id);

            // Human takes slot 0 briefly and disconnects; resumed bot must reset cooldown and pick up better Anvil 2m away immediately
            session.SetHumanSlot(0, true, "HumanPilot");
            session.Step();
            session.SetHumanSlot(0, false);

            session.State.SpawnChassisDrop(bot.X, bot.Z + 2f, Catalog.Anvil);
            for (int t = 0; t < 30 && bot.Grid.Spec.Id != Catalog.Anvil.Id; t++)
            {
                session.Step();
            }
            Assert.Equal(Catalog.Anvil.Id, bot.Grid.Spec.Id);
        }

        [Fact]
        public void Sion_BaselineBotBrains_NavigateEngageAndDealRealDamage()
        {
            using var session = new ArenaSession(
                seed: 107,
                ArenaMapKind.Sion,
                slot0Human: false,
                skipInitialDrop: true,
                recordStepEvents: false);

            // Cut 25 heavier turning/braking inertia extends travel & engagement cadence on the 1.6 km Sion map (180 s window).
            for (int t = 0; t < 10800; t++)
            {
                session.Step();
                if (session.State.Phase == MatchPhase.Completed)
                {
                    break;
                }
            }

            float totalDmg = session.State.Contenders.Sum(c => c.DamageDealt);
            int totalKills = session.State.Contenders.Sum(c => c.ContenderKills);
            int totalUpgrades = session.State.Contenders.Sum(c => c.UpgradesCompleted);
            _output.WriteLine($"Sion 10800-tick combat: dmg={totalDmg:F1}, kills={totalKills}, upgrades={totalUpgrades}");
            Assert.True(totalDmg >= 500f, $"Expected >= 500 total damage on Sion within 10800 ticks, got {totalDmg:F1}");
            Assert.True(totalUpgrades >= 4, $"Expected >= 4 upgrades on Sion within 10800 ticks, got {totalUpgrades}");
        }
    }
}
