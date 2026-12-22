using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using GameCult.Einherjar;
using RustToDust.ArenaBench;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Brains.BehaviorTree;
using RustToDust.ArenaBots.Brains.Goap;
using RustToDust.ArenaBots.Brains.Utility;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    public sealed class Cut12bBrainStrategyTests
    {
        private readonly ITestOutputHelper _output;

        public Cut12bBrainStrategyTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void BrainStrategyCompatibility_AllowsValidPairsAndRejectsExcludedPairsLoudly()
        {
            // All 9 starter presets must construct and produce finite decisions
            Assert.Equal(9, StarterPresets.All.Count);
            foreach (var preset in StarterPresets.All)
            {
                string json = BrainArchitectureRegistry.SerializeConfig(preset.Config);
                IBotBrain brain = BrainArchitectureRegistry.CreateConfiguredBrain(
                    preset.BotId,
                    preset.ArchitectureId,
                    preset.StrategyId,
                    json);
                Assert.Equal(preset.BotId, brain.Id);
            }

            // Explicit excluded pairs MUST throw IncompatibleStrategyException
            Assert.Throws<IncompatibleStrategyException>(() =>
                new UtilityStrategyConfig { StrategyId = BotStrategyId.FlankAmbush }.Validate());
            Assert.Throws<IncompatibleStrategyException>(() =>
                BrainArchitectureRegistry.CreateConfiguredBrain(
                    "bad_util_flank",
                    BrainArchitectureId.Utility,
                    BotStrategyId.FlankAmbush,
                    "{\"strategyId\":\"flank_ambush\"}"));

            Assert.Throws<IncompatibleStrategyException>(() =>
                new GoapStrategyConfig { StrategyId = BotStrategyId.KiteSniper }.Validate());
            Assert.Throws<IncompatibleStrategyException>(() =>
                BrainArchitectureRegistry.CreateConfiguredBrain(
                    "bad_goap_kite",
                    BrainArchitectureId.Goap,
                    BotStrategyId.KiteSniper,
                    "{\"strategyId\":\"kite_sniper\"}"));

            Assert.Throws<IncompatibleStrategyException>(() =>
                new BehaviorTreeStrategyConfig { StrategyId = BotStrategyId.SalvageScavenger }.Validate());
            Assert.Throws<IncompatibleStrategyException>(() =>
                new BehaviorTreeStrategyConfig { StrategyId = BotStrategyId.ThermalBrawler }.Validate());
            Assert.Throws<IncompatibleStrategyException>(() =>
                BrainArchitectureRegistry.CreateConfiguredBrain(
                    "bad_bt_scav",
                    BrainArchitectureId.BehaviorTree,
                    BotStrategyId.SalvageScavenger,
                    "{\"strategyId\":\"salvage_scavenger\"}"));

            // Unknown JSON fields MUST be rejected (zero silent ignored parameters)
            Assert.Throws<JsonException>(() =>
                BrainArchitectureRegistry.ParseConfig(
                    BrainArchitectureId.Utility,
                    BotStrategyId.KiteSniper,
                    "{\"strategyId\":\"kite_sniper\",\"silentTypoField\":999}"));

            // Out-of-bounds and NaN parameters MUST be rejected
            Assert.Throws<ArgumentException>(() =>
                new UtilityStrategyConfig { StrategyId = BotStrategyId.KiteSniper, PreferredRangeRatio = float.NaN }.Validate());
            Assert.Throws<ArgumentException>(() =>
                new UtilityStrategyConfig { StrategyId = BotStrategyId.KiteSniper, ThermalHoldRatio = 0.80f, ThermalResumeRatio = 0.82f }.Validate());
            Assert.Throws<ArgumentException>(() =>
                new GoapStrategyConfig { StrategyId = BotStrategyId.FlankAmbush, PlanHorizon = 12 }.Validate());
            Assert.Throws<ArgumentException>(() =>
                new BehaviorTreeStrategyConfig { StrategyId = BotStrategyId.ZoneController, PeekCommitSec = -1f }.Validate());
        }

        [Fact]
        public void GoapPlanner_PlansMultiStepChainsAcrossWorldStateFacts()
        {
            var ops = new GoapOperator[]
            {
                new((byte)GoapActionKind.EscapeRing, (uint)GoapFact.None, (uint)GoapFact.InsideSafeRing, (uint)GoapFact.InsideSafeRing, (uint)GoapFact.None, 0.7f),
                new((byte)GoapActionKind.VentInCover, (uint)GoapFact.InsideSafeRing, (uint)GoapFact.ThermalReady, (uint)GoapFact.ThermalReady, (uint)GoapFact.None, 1.2f),
                new((byte)GoapActionKind.AcquireChassis, (uint)(GoapFact.InsideSafeRing | GoapFact.HasChassisDropVisible), (uint)GoapFact.HasUpgradeChassis, (uint)GoapFact.HasUpgradeChassis, (uint)GoapFact.None, 1.0f),
                new((byte)GoapActionKind.FlankTarget, (uint)(GoapFact.InsideSafeRing | GoapFact.HasVisibleEnemy), (uint)GoapFact.HasFlankPosition, (uint)GoapFact.HasFlankPosition, (uint)GoapFact.None, 1.1f),
                new((byte)GoapActionKind.Assault, (uint)(GoapFact.InsideSafeRing | GoapFact.ThermalReady | GoapFact.HasVisibleEnemy | GoapFact.HasFlankPosition), (uint)GoapFact.None, (uint)GoapFact.EnemyNeutralized, (uint)GoapFact.None, 1.0f)
            };

            GoapFact start = GoapFact.HasVisibleEnemy | GoapFact.HasChassisDropVisible;
            GoapFact goal = GoapFact.InsideSafeRing | GoapFact.ThermalReady | GoapFact.HasFlankPosition | GoapFact.EnemyNeutralized;

            Span<GoapActionKind> plan = stackalloc GoapActionKind[8];
            int len = GoapPlanner.Plan((uint)start, (uint)goal, ops, maxHorizon: 5, MemoryMarshal.Cast<GoapActionKind, byte>(plan));

            Assert.Equal(4, len);
            Assert.Equal(GoapActionKind.EscapeRing, plan[0]);
            Assert.Equal(GoapActionKind.Assault, plan[3]);
            Assert.Contains(GoapActionKind.VentInCover, plan[..len].ToArray());
            Assert.Contains(GoapActionKind.FlankTarget, plan[..len].ToArray());
        }

        [Fact]
        public void StrategyConfigPerturbation_ProducesDistinctDecisionsAcrossAllThreeArchitectures()
        {
            static List<BotDecision> RecordDecisions(IBotBrain brain)
            {
                var recorded = new List<BotDecision>();
                using var session = new ArenaSession(seed: 1001, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true, recordStepEvents: false);
                var wrapper = new RecordingBrain(brain, recorded);
                session.SetBotBrain(0, wrapper);
                session.SetContenderPose(0, 0f, 0f, yaw: 0f);
                session.SetContenderPose(1, 15f, 95f, yaw: MathF.PI); // facing us directly at ~96m
                for (int i = 2; i < session.State.Contenders.Count; i++)
                {
                    session.SetContenderPose(i, -650f + i * 8f, -650f);
                }
                foreach (var d in session.State.GroundDrops)
                {
                    d.PickedUp = true;
                }

                for (int t = 0; t < 45; t++)
                {
                    session.Step();
                }
                return recorded;
            }

            // 1. UtilityBrain: long-range sniper vs close brawler config
            var utilA = RecordDecisions(new UtilityBrain("util_a", new UtilityStrategyConfig
            {
                StrategyId = BotStrategyId.KiteSniper,
                PreferredRangeRatio = 0.88f,
                RingPanicBufferM = 20f
            }));
            var utilB = RecordDecisions(new UtilityBrain("util_b", new UtilityStrategyConfig
            {
                StrategyId = BotStrategyId.ThermalBrawler,
                PreferredRangeRatio = 0.30f,
                RingPanicBufferM = 20f,
                AggressivePushHpRatio = 0.80f
            }));
            AssertDecisionsDiffer(utilA, utilB, "UtilityBrain");

            // 2. GoapBrain: FlankAmbush (flanks rear hemisphere) vs ThermalBrawler (direct assault)
            var goapA = RecordDecisions(new GoapBrain("goap_a", new GoapStrategyConfig
            {
                StrategyId = BotStrategyId.FlankAmbush,
                FlankAngleBias = -0.25f,
                ActionCostFlank = 0.5f,
                PreferRangeRatio = 0.45f
            }));
            var goapB = RecordDecisions(new GoapBrain("goap_b", new GoapStrategyConfig
            {
                StrategyId = BotStrategyId.ThermalBrawler,
                FlankAngleBias = 0.85f,
                ActionCostAssault = 0.4f,
                PreferRangeRatio = 0.78f
            }));
            AssertDecisionsDiffer(goapA, goapB, "GoapBrain");

            // 3. BehaviorTreeBrain: KiteSniper vs FlankAmbush
            var btA = RecordDecisions(new BehaviorTreeBrain("bt_a", new BehaviorTreeStrategyConfig
            {
                StrategyId = BotStrategyId.KiteSniper,
                EngageRangeRatio = 0.90f,
                FlankCosThreshold = 0.80f
            }));
            var btB = RecordDecisions(new BehaviorTreeBrain("bt_b", new BehaviorTreeStrategyConfig
            {
                StrategyId = BotStrategyId.FlankAmbush,
                EngageRangeRatio = 0.35f,
                FlankCosThreshold = -0.20f,
                PeekCommitSec = 0.6f
            }));
            AssertDecisionsDiffer(btA, btB, "BehaviorTreeBrain");
        }

        [Theory]
        [InlineData("utility__kite_sniper")]
        [InlineData("goap__flank_ambush")]
        [InlineData("bt__zone_controller")]
        public void FogOfWarIsolation_NewArchitecturesIgnoreOccludedEnemyShift(string botId)
        {
            static BotDecision RunOccludedTick(string id, float occludedEnemyOffsetX)
            {
                using var session = new ArenaSession(seed: 12, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true, recordStepEvents: false);
                var box = session.State.ArenaCoverBoxes.First(b => b.HalfY >= 2.8f);
                var recorded = new List<BotDecision>();
                session.SetBotBrain(0, new RecordingBrain(BotRegistry.Create(id), recorded));

                for (int i = 2; i < session.State.Contenders.Count; i++)
                {
                    session.SetContenderPose(i, -680f + i * 6f, -680f);
                }
                for (int i = 0; i < session.State.Spectators.Spectators.Count; i++)
                {
                    session.SetSpectatorPose(session.State.Spectators.Spectators[i].Id, 680f, 680f);
                }
                foreach (var d in session.State.GroundDrops)
                {
                    d.PickedUp = true;
                }

                float botZ = box.Z - box.HalfZ - 10f;
                float occZ = box.Z + box.HalfZ + 12f;
                session.SetContenderPose(0, box.X, botZ, yaw: 0f);
                session.SetContenderPose(1, box.X + occludedEnemyOffsetX, occZ, yaw: MathF.PI);

                session.Step();
                Assert.NotEmpty(recorded);
                return recorded[^1];
            }

            var decA = RunOccludedTick(botId, -3.5f);
            var decB = RunOccludedTick(botId, +3.5f);

            Assert.Equal(BitConverter.SingleToInt32Bits(decA.Throttle), BitConverter.SingleToInt32Bits(decB.Throttle));
            Assert.Equal(BitConverter.SingleToInt32Bits(decA.Steer), BitConverter.SingleToInt32Bits(decB.Steer));
            Assert.Equal(BitConverter.SingleToInt32Bits(decA.AimWorldX), BitConverter.SingleToInt32Bits(decB.AimWorldX));
            Assert.Equal(BitConverter.SingleToInt32Bits(decA.AimWorldZ), BitConverter.SingleToInt32Bits(decB.AimWorldZ));
            Assert.Equal(decA.Fire, decB.Fire);
        }

        [Fact]
        public void Determinism_MultiArchitectureRoster_SingleAndMultiThreadBitIdentical()
        {
            var seeds = new[]
            {
                new SeedSpec(ArenaMapKind.Desert, 1001),
                new SeedSpec(ArenaMapKind.Sion, 2001)
            };
            var bots = new[] { "v0_baseline", "utility__kite_sniper", "goap__flank_ambush", "bt__zone_controller" };

            var single = ArenaBenchRunner.Run(
                new ArenaBenchOptions
                {
                    Mode = TournamentMode.Ffa,
                    WithDrop = false,
                    Mirrors = 1,
                    MaxSeconds = 30f,
                    Threads = 1,
                    RunId = "det_test",
                    WriteJsonArtifact = false
                },
                explicitBotIds: bots,
                explicitSeeds: seeds);

            var multi = ArenaBenchRunner.Run(
                new ArenaBenchOptions
                {
                    Mode = TournamentMode.Ffa,
                    WithDrop = false,
                    Mirrors = 1,
                    MaxSeconds = 30f,
                    Threads = 4,
                    RunId = "det_test",
                    WriteJsonArtifact = false
                },
                explicitBotIds: bots,
                explicitSeeds: seeds);

            Assert.Equal(single.Leaderboard.Count, multi.Leaderboard.Count);
            for (int i = 0; i < single.Leaderboard.Count; i++)
            {
                var s = single.Leaderboard[i];
                var m = multi.Leaderboard[i];
                Assert.Equal(s.BotId, m.BotId);
                Assert.Equal(BitConverter.DoubleToInt64Bits(s.Mu), BitConverter.DoubleToInt64Bits(m.Mu));
                Assert.Equal(BitConverter.DoubleToInt64Bits(s.Sigma), BitConverter.DoubleToInt64Bits(m.Sigma));
                Assert.Equal(BitConverter.DoubleToInt64Bits(s.ConservativeScore), BitConverter.DoubleToInt64Bits(m.ConservativeScore));
                Assert.Equal(BitConverter.DoubleToInt64Bits(s.AvgDamageTaken), BitConverter.DoubleToInt64Bits(m.AvgDamageTaken));
                Assert.Equal(BitConverter.DoubleToInt64Bits(s.AvgSalvagePickups), BitConverter.DoubleToInt64Bits(m.AvgSalvagePickups));
            }

            Assert.NotNull(single.MatchTelemetryRows);
            Assert.NotNull(multi.MatchTelemetryRows);
            Assert.Equal(single.MatchTelemetryRows!.Count, multi.MatchTelemetryRows!.Count);
            for (int i = 0; i < single.MatchTelemetryRows.Count; i++)
            {
                var sr = single.MatchTelemetryRows[i];
                var mr = multi.MatchTelemetryRows[i];
                Assert.Equal(sr.BotId, mr.BotId);
                Assert.Equal(sr.Place, mr.Place);
                Assert.Equal(sr.DamageTaken, mr.DamageTaken);
                Assert.Equal(sr.SalvagePickups, mr.SalvagePickups);
                Assert.Equal(sr.HeatStalls, mr.HeatStalls);
                Assert.Equal(BitConverter.DoubleToInt64Bits(sr.PostMu), BitConverter.DoubleToInt64Bits(mr.PostMu));
                Assert.Equal(BitConverter.DoubleToInt64Bits(sr.PostSigma), BitConverter.DoubleToInt64Bits(mr.PostSigma));
            }
        }

        [Theory]
        [InlineData("utility__kite_sniper", ArenaMapKind.Desert)]
        [InlineData("utility__kite_sniper", ArenaMapKind.Sion)]
        [InlineData("goap__flank_ambush", ArenaMapKind.Desert)]
        [InlineData("goap__flank_ambush", ArenaMapKind.Sion)]
        [InlineData("bt__zone_controller", ArenaMapKind.Desert)]
        [InlineData("bt__zone_controller", ArenaMapKind.Sion)]
        public void NewArchitectures_SteadyStateCpuBudget_UnderQuarterMillisecondPerTick(string botId, ArenaMapKind mapKind)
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
            _output.WriteLine($"{botId} ({mapKind}): {avgMs:F5} ms/tick across {totalCalls:0} calls");
            Assert.True(totalCalls > 0);
            Assert.True(avgMs <= 0.25, $"{botId} exceeded 0.25 ms/tick on {mapKind}: {avgMs:F4} ms/tick");
        }

        [Fact]
        public void BehaviorTreeBrain_CoverBreak_HoldsRetreatWithoutSingleTickOscillation()
        {
            using var session = new ArenaSession(seed: 1001, ArenaMapKind.Desert, slot0Human: false, skipInitialDrop: true, recordStepEvents: false);
            var cfg = new BehaviorTreeStrategyConfig
            {
                StrategyId = BotStrategyId.ZoneController,
                CoverBreakHpRatio = 0.65f,
                EngageRangeRatio = 0.60f
            };
            var recorded = new List<BotDecision>();
            session.SetBotBrain(0, new RecordingBrain(new BehaviorTreeBrain("bt_cover_test", cfg), recorded));

            // Place enemy directly north (+Z), self facing north at low CoreHp so coverBreak triggers
            session.SetContenderPose(0, 0f, 0f, yaw: 0f);
            session.SetContenderPose(1, 0f, 80f, yaw: MathF.PI);
            for (int i = 2; i < session.State.Contenders.Count; i++)
            {
                session.SetContenderPose(i, -650f + i * 8f, -650f);
            }
            foreach (var d in session.State.GroundDrops)
            {
                d.PickedUp = true;
            }

            var self = session.State.Contenders[0];
            float lowHp = self.Grid.MaxCoreHp * 0.30f;
            self.Grid.ApplyReplicatedDamage(0, 0, 0f, 20f, lowHp, self.Grid.HitSequence + 1);
            Assert.True(self.Grid.CoreHp / self.Grid.MaxCoreHp < cfg.CoverBreakHpRatio);

            for (int t = 0; t < 10; t++)
            {
                session.Step();
            }

            Assert.Equal(10, recorded.Count);
            // Under coverBreak (enemy has high CoreHp), bot must hold retreat without firing on ANY of the 10 ticks
            // (previously BtCooldown returned Failure on ticks 2..10, falling through to combat and firing!).
            Assert.All(recorded, d => Assert.False(d.Fire));
        }

        private static void AssertDecisionsDiffer(List<BotDecision> a, List<BotDecision> b, string label)
        {
            Assert.Equal(a.Count, b.Count);
            bool anyDiff = false;
            for (int i = 0; i < a.Count; i++)
            {
                if (MathF.Abs(a[i].Steer - b[i].Steer) > 0.02f ||
                    MathF.Abs(a[i].Throttle - b[i].Throttle) > 0.02f ||
                    a[i].Fire != b[i].Fire)
                {
                    anyDiff = true;
                    break;
                }
            }
            Assert.True(anyDiff, $"{label} decisions did not change under StrategyConfig perturbation.");
        }

        private sealed class RecordingBrain : IBotBrain
        {
            private readonly IBotBrain _inner;
            private readonly List<BotDecision> _out;

            public RecordingBrain(IBotBrain inner, List<BotDecision> output)
            {
                _inner = inner;
                _out = output;
            }

            public string Id => _inner.Id;
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) => _inner.Reset(matchSeed, slotId, squadId, mapKind);

            public BotDecision Decide(in BotObservation obs)
            {
                var d = _inner.Decide(in obs);
                _out.Add(d);
                return d;
            }
        }
    }
}
