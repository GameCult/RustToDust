using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using RustToDust.ArenaBench;
using RustToDust.ArenaBench.Evolution;
using RustToDust.ArenaBench.League;
using RustToDust.ArenaBench.Submission;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Brains;
using RustToDust.ArenaBots.Brains.BehaviorTree;
using RustToDust.ArenaBots.Brains.Goap;
using RustToDust.ArenaBots.Brains.Utility;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Net;
using RustToDust.Ymir;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    public sealed class Cut12b2EvolutionAndSyncTests
    {
        private readonly ITestOutputHelper _output;

        public Cut12b2EvolutionAndSyncTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void StrategyConfigSchema_RepairsExtremeAndNanVectorsIntoValidConfigs()
        {
            var pairs = new[]
            {
                (BrainArchitectureId.Utility, BotStrategyId.KiteSniper),
                (BrainArchitectureId.Utility, BotStrategyId.ThermalBrawler),
                (BrainArchitectureId.Utility, BotStrategyId.ZoneController),
                (BrainArchitectureId.Goap, BotStrategyId.SalvageScavenger),
                (BrainArchitectureId.Goap, BotStrategyId.FlankAmbush),
                (BrainArchitectureId.Goap, BotStrategyId.ThermalBrawler),
                (BrainArchitectureId.BehaviorTree, BotStrategyId.KiteSniper),
                (BrainArchitectureId.BehaviorTree, BotStrategyId.FlankAmbush),
                (BrainArchitectureId.BehaviorTree, BotStrategyId.ZoneController)
            };

            var extremeVectors = new[]
            {
                Enumerable.Repeat(0.0, 16).ToArray(),
                Enumerable.Repeat(1.0, 16).ToArray(),
                Enumerable.Repeat(-100.0, 16).ToArray(),
                Enumerable.Repeat(100.0, 16).ToArray(),
                Enumerable.Repeat(double.NaN, 16).ToArray(),
                Enumerable.Repeat(double.PositiveInfinity, 16).ToArray(),
                Enumerable.Repeat(double.NegativeInfinity, 16).ToArray()
            };

            foreach (var (arch, strat) in pairs)
            {
                int dim = StrategyConfigSchema.GetSchema(arch).Count;
                foreach (var src in extremeVectors)
                {
                    var vec = src[..dim];
                    IBotStrategyConfig cfg = StrategyConfigSchema.DecodeNormalized(arch, strat, vec);
                    cfg.Validate();
                    string json = BrainArchitectureRegistry.SerializeConfig(cfg);
                    IBotStrategyConfig reparsed = BrainArchitectureRegistry.ParseConfig(arch, strat, json);
                    reparsed.Validate();

                    double[] encoded = StrategyConfigSchema.EncodeNormalized(reparsed);
                    Assert.Equal(dim, encoded.Length);
                    Assert.All(encoded, v => Assert.InRange(v, 0.0, 1.0));
                }
            }

            // Specifically verify the 0.985 GOAP thermal crash case is impossible through StrategyConfigSchema
            var goapSchema = StrategyConfigSchema.GetSchema(BrainArchitectureId.Goap);
            int thermalIdx = -1;
            for (int i = 0; i < goapSchema.Count; i++)
            {
                if (goapSchema[i].Name == "ThermalVentThreshold")
                {
                    thermalIdx = i;
                    break;
                }
            }
            Assert.True(thermalIdx >= 0);
            var hotVec = Enumerable.Repeat(0.5, goapSchema.Count).ToArray();
            hotVec[thermalIdx] = 1.5; // would have exceeded 0.98 without clamping
            var goapCfg = (GoapStrategyConfig)StrategyConfigSchema.DecodeNormalized(
                BrainArchitectureId.Goap,
                BotStrategyId.FlankAmbush,
                hotVec);
            Assert.True(goapCfg.ThermalVentThreshold <= 0.98f);
            goapCfg.Validate();

            // Utility 0.985 is valid up to 0.99 and coupled resume invariant holds even at [1.0, 1.0]
            var utilSchema = StrategyConfigSchema.GetSchema(BrainArchitectureId.Utility);
            var utilMaxVec = Enumerable.Repeat(1.0, utilSchema.Count).ToArray();
            var utilCfg = (UtilityStrategyConfig)StrategyConfigSchema.DecodeNormalized(
                BrainArchitectureId.Utility,
                BotStrategyId.KiteSniper,
                utilMaxVec);
            Assert.True(utilCfg.ThermalResumeRatio < utilCfg.ThermalHoldRatio - 0.02f);
            utilCfg.Validate();

            // Direct invalid config values still fail loudly via delegated Validate()
            Assert.Throws<ArgumentException>(() =>
                new GoapStrategyConfig { StrategyId = BotStrategyId.FlankAmbush, ThermalVentThreshold = 0.985f }.Validate());
        }

        [Fact]
        public void LeagueStore_FocusedCohortCapsAt12AndTryPromotePreservesHistoryInvariant()
        {
            string tempDir = CreateTempDir();
            try
            {
                var store = new LeagueStore(tempDir);
                store.Initialize();

                // Promote 4 distinct slots first so total active champions + anchors > 12
                // (proves EvaluateCandidate caps cohort strictly at 12 instead of ballooning to 14+)
                string[] prepSlots =
                {
                    "utility__thermal_brawler",
                    "utility__zone_controller",
                    "goap__salvage_scavenger",
                    "behavior_tree__kite_sniper"
                };

                foreach (string slotKey in prepSlots)
                {
                    var rosterBefore = store.LoadRoster();
                    var slot = rosterBefore.Champions[slotKey];
                    var cand = new BotCandidateSpec(
                        BotId: $"{slot.BotId}_prep01",
                        ArchitectureId: slot.ArchitectureId,
                        StrategyId: slot.StrategyId,
                        ConfigJson: slot.ConfigJson,
                        ParentChampionId: slot.BotId,
                        Hypothesis: "Prep promotion to verify >12 active champion cohort cap");

                    var synthMeta = new BenchmarkRunMetadata("eval", "ffa", "both", false, 2, BenchClock.MaxSeconds, 4, 1.0, 1.0, 0.25, true, "20261207_000000");
                    var synthEntries = new[]
                    {
                        new LeaderboardEntry(1, cand.BotId, 1450.0, 80.0, 31.0, 3.0, 32, 32, 30, 60, 2.0, 1.1, 450, 1.5, 200, 0.01, 0.03, "desert:1#0", "OK", false, ConservativeScore: 22.0),
                        new LeaderboardEntry(2, slot.BotId, 1210.0, 80.0, 25.0, 3.0, 32, 32, 15, 40, 3.5, 0.6, 300, 1.0, 160, 0.01, 0.03, "desert:2#0", "OK", false, ConservativeScore: 16.0)
                    };
                    var synthRun = new BenchmarkRunResult(synthMeta, synthEntries, MakeCompletedSyntheticFixtures(16, 16), Array.Empty<string>(), null);

                    // Intentionally use different IncumbentConservativeScore (16.0) vs starter incumbent (Mu=25, Sigma=8.333 -> Cons=0.0)
                    bool promoted = store.TryPromote(cand, synthRun, BenchmarkSuite.Eval, strictCpu: true, minLift: 0.5, evalRunId: $"synth_{slotKey}", out _);
                    Assert.True(promoted);

                    var rosterAfter = store.LoadRoster();
                    var archived = rosterAfter.Champions[slotKey].History[0];
                    double expectedCons = archived.Mu - 3.0 * archived.Sigma;
                    Assert.Equal(expectedCons, archived.ConservativeScore, precision: 6);
                    Assert.Equal(slot.Elo, archived.Elo, precision: 6);
                }

                // Now evaluate a challenger on a slot with 14+ total bots in the ecosystem:
                // cohort MUST cap <= 12 and candidate & incumbent MUST appear in 100% of fixtures.
                var rosterNow = store.LoadRoster();
                var targetSlot = rosterNow.Champions["goap__flank_ambush"];
                var probeCand = new BotCandidateSpec(
                    BotId: "goap__flank_ambush_cohort_probe",
                    ArchitectureId: targetSlot.ArchitectureId,
                    StrategyId: targetSlot.StrategyId,
                    ConfigJson: targetSlot.ConfigJson,
                    ParentChampionId: targetSlot.BotId,
                    Hypothesis: "Verify 12-bot cohort cap and 100% paired Eval coverage");

                var (runResult, _) = store.EvaluateCandidate(
                    probeCand,
                    new ArenaBenchOptions
                    {
                        Suite = BenchmarkSuite.Quick,
                        Mode = TournamentMode.Ffa,
                        Map = MapSelection.Both,
                        Mirrors = 1,
                        MaxSeconds = 12f,
                        Threads = 2
                    },
                    attemptPromote: false);

                Assert.True(runResult.Leaderboard.Count <= LeagueStore.MaxEvalCohortSize,
                    $"Expected <= {LeagueStore.MaxEvalCohortSize} bots in cohort, got {runResult.Leaderboard.Count}");
                Assert.Contains(runResult.Leaderboard, e => e.BotId == probeCand.BotId);
                Assert.Contains(runResult.Leaderboard, e => e.BotId == targetSlot.BotId);

                foreach (var fix in runResult.Fixtures)
                {
                    Assert.Contains(probeCand.BotId, fix.Fixture.SlotBotIds);
                    Assert.Contains(targetSlot.BotId, fix.Fixture.SlotBotIds);
                }
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        [Fact]
        public async System.Threading.Tasks.Task EvolutionEngine_LoadOrInitializeState_UninitializedDirDoesNotDeadlock()
        {
            string uninitDir = CreateTempDir();
            try
            {
                var task = System.Threading.Tasks.Task.Run(() =>
                {
                    var engine = new EvolutionEngine(new LeagueStore(uninitDir));
                    return engine.LoadOrInitializeState();
                });

                var completed = await System.Threading.Tasks.Task.WhenAny(task, System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(5)));
                Assert.Same(task, completed);
                var state = await task;
                Assert.Equal(9, state.Slots.Count);
                Assert.True(File.Exists(Path.Combine(uninitDir, "champions.json")));
                Assert.True(File.Exists(Path.Combine(uninitDir, "evolver_state.json")));
            }
            finally
            {
                SafeDeleteDir(uninitDir);
            }
        }

        [Fact]
        public void EvolutionEngine_BanditColdStartScarsAndLoopStayWithinSchemaBounds()
        {
            string tempDir = CreateTempDir();
            try
            {
                var store = new LeagueStore(tempDir);
                var roster = store.Initialize();
                var engine = new EvolutionEngine(store);
                var state = engine.LoadOrInitializeState();

                // Cold-start scheduler must pick untouched slots first
                string firstCold = EvolutionEngine.SelectNextSlot(roster, state, Array.Empty<HypothesisRecord>());
                Assert.True(roster.Champions.ContainsKey(firstCold));

                // If one slot already has a hypothesis, untouched slots still take priority
                var fakeHyp = new[]
                {
                    new HypothesisRecord("h1", "2026-12-07T00:00:00Z", "op", firstCold, $"{firstCold}_x", firstCold, "h", "DevMeasured")
                };
                string secondCold = EvolutionEngine.SelectNextSlot(roster, state, fakeHyp);
                Assert.NotEqual(firstCold, secondCold);

                // Extreme telemetry scars must bias proposals cleanly without ever violating schema bounds
                var heavyScars = new TelemetryScars(
                    RingDeathPct: 18.0,
                    AvgHeatStalls: 0.85,
                    AvgDamageDealt: 180.0,
                    AvgDamageTaken: 650.0,
                    AvgSalvagePickups: 0.2,
                    HasData: true);

                foreach (var slot in roster.Champions.Values)
                {
                    var batch = engine.ProposeBatch(slot, state.Slots[slot.SlotKey], heavyScars, batchSize: 4, seed: 99, totalBatches: 5);
                    Assert.Equal(4, batch.Count);
                    foreach (var (cand, genome) in batch)
                    {
                        var validated = LeagueStore.ValidateCandidate(cand);
                        Assert.Equal(slot.SlotKey, validated.SlotKey);
                        Assert.All(genome, g => Assert.InRange(g, 0.0, 1.0));
                    }
                }

                // End-to-end 2-iteration evolution loop on Quick suite (verifies evolver_state + hypotheses + BatchDev)
                var summaries = engine.RunLoop(new EvolutionOptions
                {
                    LeagueDir = tempDir,
                    Threads = 2,
                    Iterations = 2,
                    BatchSize = 2,
                    DevSuite = BenchmarkSuite.Quick,
                    DevMirrors = 1,
                    MaxSeconds = 15f,
                    RunEvalPromotion = false,
                    Seed = 42
                });

                Assert.Equal(2, summaries.Count);
                Assert.NotEqual(summaries[0].SlotKey, summaries[1].SlotKey);
                Assert.True(File.Exists(engine.EvolverStatePath));

                var reloadedState = engine.LoadOrInitializeState();
                Assert.Equal(2, reloadedState.TotalBatches);
                Assert.Equal(1, reloadedState.Slots[summaries[0].SlotKey].Evaluations);
                Assert.Equal(1, reloadedState.Slots[summaries[1].SlotKey].Evaluations);

                var hyps = store.ReadHypotheses();
                Assert.Equal(4, hyps.Count); // 2 iterations * batchSize 2
                Assert.All(hyps, h =>
                {
                    Assert.Equal("DevMeasured", h.Status);
                    Assert.True(double.IsFinite(h.CandidateConservativeScore));
                    Assert.True(double.IsFinite(h.CandidateElo));
                });
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        [Fact]
        public void ChampionshipRunner_Runs12BotFfaAndTriosAcrossDesertAndSion()
        {
            string tempDir = CreateTempDir();
            try
            {
                var store = new LeagueStore(tempDir);
                store.Initialize();

                var report = ChampionshipRunner.Run(new ChampionshipOptions
                {
                    LeagueDir = tempDir,
                    Suite = BenchmarkSuite.Quick,
                    Mirrors = 1,
                    Threads = 2,
                    MaxSeconds = 18f,
                    OutputDir = Path.Combine(tempDir, "champs_out")
                });

                Assert.Equal(12, report.Competitors.Count);
                Assert.Contains(BotRegistry.BaselineBotId, report.Competitors);
                Assert.Contains("simple_tuned", report.Competitors);
                Assert.Contains(ChampionshipRunner.AnchorStarterBotId, report.Competitors);
                Assert.Equal(12, report.CombinedLeaderboard.Count);
                Assert.Equal(12, report.FfaLeaderboard.Count);
                Assert.Equal(12, report.TriosLeaderboard.Count);
                Assert.Equal(12, report.DesertLeaderboard.Count);
                Assert.Equal(12, report.SionLeaderboard.Count);
                Assert.Contains(report.ArchitectureBreakdown, a => a.ArchitectureId == BrainArchitectureId.Utility && a.BotCount == 3);
                Assert.Contains(report.ArchitectureBreakdown, a => a.ArchitectureId == BrainArchitectureId.Goap && a.BotCount == 3);
                Assert.Contains(report.ArchitectureBreakdown, a => a.ArchitectureId == BrainArchitectureId.BehaviorTree && a.BotCount == 3);
                Assert.Contains(report.ArchitectureBreakdown, a => a.ArchitectureId == "anchor" && a.BotCount == 3);
                Assert.True(File.Exists(report.MarkdownPath));
                Assert.True(File.Exists(report.JsonPath));

                string md = File.ReadAllText(report.MarkdownPath, Encoding.UTF8);
                Assert.Contains("Combined Overall", md);
                Assert.Contains("Per-Architecture Breakdown", md);
                Assert.Contains("FFA Breakdown", md);
                Assert.Contains("Trios Breakdown", md);
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        [Fact]
        public void PresetExporter_And_LiveBotRoster_PreserveFrozenAnchorsAndWireLiveSessions()
        {
            // 1. Frozen anchors and StarterPresets stay strictly untouched
            Assert.Equal(9, StarterPresets.All.Count);
            Assert.Equal(5, FrozenAnchorRoster.DefaultAnchorIds.Count);
            Assert.Equal(9, PromotedPresets.All.Count);

            string tempDir = CreateTempDir();
            try
            {
                var store = new LeagueStore(tempDir);
                var roster = store.Initialize();

                // Simulate a promoted champion in one slot and export
                var goapSlot = roster.Champions["goap__flank_ambush"];
                var promotedCfg = new GoapStrategyConfig
                {
                    StrategyId = BotStrategyId.FlankAmbush,
                    ReplanIntervalSec = 0.22f,
                    PlanHorizon = 4,
                    ThermalVentThreshold = 0.96f,
                    RingMarginM = 64f
                };
                var cand = new BotCandidateSpec(
                    BotId: "goap__flank_ambush_export_test",
                    ArchitectureId: BrainArchitectureId.Goap,
                    StrategyId: BotStrategyId.FlankAmbush,
                    ConfigJson: BrainArchitectureRegistry.SerializeConfig(promotedCfg));
                var synthRun = new BenchmarkRunResult(
                    new BenchmarkRunMetadata("eval", "ffa", "both", false, 2, BenchClock.MaxSeconds, 4, 1.0, 1.0, 0.25, true, "20261207_000000"),
                    new[]
                    {
                        new LeaderboardEntry(1, cand.BotId, 1610.0, 90.0, 32.0, 2.0, 32, 32, 30, 60, 2.0, 1.0, 450, 1.5, 200, 0.01, 0.03, "desert:1#0", "OK", false, ConservativeScore: 26.0),
                        new LeaderboardEntry(2, goapSlot.BotId, 1200.0, 90.0, 25.0, 2.0, 32, 32, 15, 45, 3.5, 0.6, 300, 1.0, 170, 0.01, 0.03, "desert:2#0", "OK", false, ConservativeScore: 19.0)
                    },
                    MakeCompletedSyntheticFixtures(16, 16),
                    Array.Empty<string>(),
                    null);
                Assert.True(store.TryPromote(cand, synthRun, BenchmarkSuite.Eval, strictCpu: true, minLift: 0.5, evalRunId: "eval_export_01", out _));

                string outCsA = Path.Combine(tempDir, "PromotedPresetsA.cs");
                string outCsB = Path.Combine(tempDir, "PromotedPresetsB.cs");
                var exportA = PresetExporter.Export(tempDir, outCsA);
                var exportB = PresetExporter.Export(tempDir, outCsB);
                Assert.Equal(9, exportA.SlotCount);
                Assert.Equal(File.ReadAllText(outCsA, Encoding.UTF8), File.ReadAllText(outCsB, Encoding.UTF8));
                Assert.Contains("goap__flank_ambush_export_test", File.ReadAllText(outCsA, Encoding.UTF8));
                Assert.Contains("1610", File.ReadAllText(outCsA, Encoding.UTF8));

                // Boundary 7+ digit float near 0.02f thermal hysteresis must preserve exact G9 round-trip (never truncate 0.6700001f -> 0.67f)
                var utilBoundaryCfg = new UtilityStrategyConfig
                {
                    StrategyId = BotStrategyId.KiteSniper,
                    ThermalHoldRatio = 0.6700001f,
                    ThermalResumeRatio = 0.65f
                };
                utilBoundaryCfg.Validate();
                var utilBoundarySlot = new ChampionSlot(
                    SlotKey: "utility__kite_sniper",
                    ArchitectureId: BrainArchitectureId.Utility,
                    StrategyId: BotStrategyId.KiteSniper,
                    BotId: "utility__kite_sniper_boundary",
                    ConfigJson: BrainArchitectureRegistry.SerializeConfig(utilBoundaryCfg),
                    PromotedUtc: "2026-12-08T00:00:00Z",
                    EvalRunId: "eval_boundary",
                    ConservativeScore: 10.0,
                    Elo: 1400.0,
                    Mu: 28.0,
                    Sigma: 6.0,
                    History: new List<ChampionHistoryEntry>());
                string boundarySource = PresetExporter.GeneratePromotedPresetsSource(new[] { (utilBoundarySlot, (IBotStrategyConfig)utilBoundaryCfg) });
                Assert.Contains("0.6700001f", boundarySource);
                Assert.DoesNotContain("ThermalHoldRatio = 0.67f", boundarySource);
                Assert.Contains("0.65f", boundarySource);
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }

            // 2. LiveBotRoster determinism + Mixed (75% promoted / 25% simple_tuned) + Trios diversity
            var mixedA = Enumerable.Range(0, 12).Select(s => LiveBotRoster.CreateBrainForSlot(1001, s, 1, BotDifficultyTier.Mixed).Id).ToArray();
            var mixedB = Enumerable.Range(0, 12).Select(s => LiveBotRoster.CreateBrainForSlot(1001, s, 1, BotDifficultyTier.Mixed).Id).ToArray();
            Assert.Equal(mixedA, mixedB);
            Assert.Equal(3, mixedA.Count(id => id == "simple_tuned"));
            Assert.Equal(9, mixedA.Count(id => PromotedPresets.TryGetByChampionBotId(id, out _)));

            var trios = Enumerable.Range(0, 12).Select(s => LiveBotRoster.CreateBrainForSlot(2007, s, 3, BotDifficultyTier.Mixed).Id).ToArray();
            for (int sq = 0; sq < 4; sq++)
            {
                var squadIds = trios.Skip(sq * 3).Take(3).ToArray();
                Assert.Equal(3, squadIds.Distinct(StringComparer.Ordinal).Count());
            }

            var apex = Enumerable.Range(0, 12).Select(s => LiveBotRoster.CreateBrainForSlot(42, s, 1, BotDifficultyTier.Apex).Id).ToArray();
            Assert.All(apex, id => Assert.True(PromotedPresets.TryGetByChampionBotId(id, out _)));

            // 3. LocalArenaSession & ServerMatchHost wire BotDifficultyTier.Mixed by default
            using (var local = new LocalArenaSession(seed: 42, ArenaMapKind.Desert, "Tester", skipInitialDrop: true, squadSize: 3))
            {
                Assert.Equal(BotDifficultyTier.Mixed, local.BotTier);
                Assert.Contains(local.AssignedBotIds, id => PromotedPresets.TryGetByChampionBotId(id, out _));
                Assert.DoesNotContain(BotRegistry.BaselineBotId, local.AssignedBotIds);
            }

            using (var host = new ServerMatchHost(IPAddress.Loopback, 0, seed: 42, ArenaMapKind.Desert, maxHumans: 12, autoRestartSec: 0, squadSize: 3))
            {
                Assert.Equal(BotDifficultyTier.Mixed, host.BotTier);
                Assert.Contains(host.AssignedBotIds, id => PromotedPresets.TryGetByChampionBotId(id, out _));
                Assert.DoesNotContain(BotRegistry.BaselineBotId, host.AssignedBotIds);
            }

            // 4. Raw new ArenaSession() preserves BaselineBotBrain fallback for existing deterministic sim tests
            using var rawDefault = new ArenaSession(seed: 77, ArenaMapKind.Desert, skipInitialDrop: true, recordStepEvents: false);
            using var explicitBaseline = new ArenaSession(seed: 77, ArenaMapKind.Desert, skipInitialDrop: true, botBrainFactory: _ => new BaselineBotBrain(), recordStepEvents: false);
            for (int t = 0; t < 30; t++)
            {
                rawDefault.Step();
                explicitBaseline.Step();
            }
            for (int i = 0; i < MatchState.ContenderCount; i++)
            {
                Assert.Equal(explicitBaseline.State.Contenders[i].X, rawDefault.State.Contenders[i].X);
                Assert.Equal(explicitBaseline.State.Contenders[i].Z, rawDefault.State.Contenders[i].Z);
                Assert.Equal(explicitBaseline.State.Contenders[i].Yaw, rawDefault.State.Contenders[i].Yaw);
                Assert.Equal(explicitBaseline.State.Contenders[i].Grid.CoreHp, rawDefault.State.Contenders[i].Grid.CoreHp);
            }
        }

        [Fact]
        public void CliAndLauncher_InvalidCandidateAudited_AndNewYggActionsDryRunCleanly()
        {
            string tempDir = CreateTempDir();
            try
            {
                var store = new LeagueStore(tempDir);
                store.Initialize();

                string badPath = Path.Combine(tempDir, "bad_0985.json");
                File.WriteAllText(badPath, """
                {
                  "botId": "goap__flank_ambush_bad0985",
                  "architectureId": "goap",
                  "strategyId": "flank_ambush",
                  "config": { "strategyId": "flank_ambush", "thermalVentThreshold": 0.985 }
                }
                """, new UTF8Encoding(false));

                int exit = Program.Main(new[] { "eval-candidate", "--candidate", badPath, "--league-dir", tempDir });
                Assert.NotEqual(0, exit);

                var hyps = store.ReadHypotheses();
                Assert.Single(hyps);
                Assert.Equal("InvalidCandidate", hyps[0].Status);
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }

            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            string? toolsDir = FindRepoSubdir(Path.Combine("tools", "arenabench"));
            Assert.NotNull(toolsDir);
            string ps1Path = Path.Combine(toolsDir!, "arenabench-ygg.ps1");

            foreach (string args in new[]
            {
                "evolve -Iterations 2 -Slot goap__flank_ambush -DryRun",
                "championship -Suite quick -Mirrors 1 -DryRun",
                "export-presets -DryRun"
            })
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{ps1Path}\" {args}",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                })!;
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                Assert.True(proc.WaitForExit(15_000), $"DryRun timed out: {args}");
                Assert.True(proc.ExitCode == 0, $"DryRun failed ({proc.ExitCode}) for '{args}': {stderr}");
                string transportLine = stdout.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None)
                    .First(l => l.StartsWith("TRANSPORT: ", StringComparison.Ordinal));
                Assert.DoesNotContain("\"", transportLine["TRANSPORT: ".Length..]);
            }
        }

        [Fact]
        public void PromotedPresets_AllNineValidateCleanly_CarryEvolvedChampions_AndInstantiateAcrossAllTiers()
        {
            Assert.Equal(9, PromotedPresets.All.Count);

            var starterSlots = StarterPresets.All
                .Select(s => $"{s.ArchitectureId}__{s.StrategyId}")
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToArray();
            var promotedSlots = PromotedPresets.All
                .Select(p => p.SlotKey)
                .OrderBy(s => s, StringComparer.Ordinal)
                .ToArray();
            Assert.Equal(starterSlots, promotedSlots);

            int evolvedCount = 0;
            foreach (var preset in PromotedPresets.All)
            {
                // Zero out-of-range params, zero NaN/Inf under StrategyConfigSchema
                StrategyConfigSchema.ValidateConfig(preset.Config);
                preset.Config.Validate();

                double[] normalized = StrategyConfigSchema.EncodeNormalized(preset.Config);
                Assert.NotEmpty(normalized);
                Assert.All(normalized, v =>
                {
                    Assert.True(double.IsFinite(v), $"Non-finite encoded param in {preset.SlotKey}");
                    Assert.InRange(v, 0.0, 1.0);
                });

                Assert.True(double.IsFinite(preset.Elo) && preset.Elo >= 1200.0, $"Invalid Elo {preset.Elo} for {preset.SlotKey}");
                Assert.True(double.IsFinite(preset.ConservativeScore), $"Invalid ConservativeScore for {preset.SlotKey}");

                var brain = BrainArchitectureRegistry.CreateConfiguredBrain(preset.ChampionBotId, preset.Config);
                Assert.Equal(preset.ChampionBotId, brain.Id);

                if (Regex.IsMatch(preset.ChampionBotId, @"_e\d+$") && preset.Elo > 1200.0)
                {
                    evolvedCount++;
                }
            }

            Assert.True(evolvedCount >= 8, $"Expected >= 8 evolved champions (_e\\d+ with Elo > 1200), got {evolvedCount}.");

            // All BotDifficultyTier modes instantiate all 12 slots cleanly in FFA and Trios
            foreach (var tier in new[] { BotDifficultyTier.Recruit, BotDifficultyTier.Standard, BotDifficultyTier.Mixed, BotDifficultyTier.Apex })
            {
                foreach (int squadSize in new[] { 1, 3 })
                {
                    for (int slot = 0; slot < LiveBotRoster.RosterSlotCapacity; slot++)
                    {
                        IBotBrain brain = LiveBotRoster.CreateBrainForSlot(matchSeed: 2026, slotId: slot, squadSize: squadSize, tier: tier);
                        Assert.NotNull(brain);
                        Assert.False(string.IsNullOrWhiteSpace(brain.Id));
                    }
                }
            }
        }

        [Fact]
        public void EvolutionEngine_ZeroPromoSlotNeverStarves_AndSigmaReheatsAfterConsecutiveRejections()
        {
            string tempDir = CreateTempDir();
            try
            {
                var store = new LeagueStore(tempDir);
                var roster = store.Initialize();

                // Part A: Replicate the Yggdrasil starvation scenario (utility__thermal_brawler at 5 evals, 0 promos, 1506.8 Elo, 6h stale)
                var champions = new Dictionary<string, ChampionSlot>(StringComparer.Ordinal);
                var slots = new Dictionary<string, SlotEvolutionState>(StringComparer.Ordinal);
                var skewedSpec = new Dictionary<string, (double Elo, int Evals, int Promos, int DevWins, int Rejects, string UpdatedUtc)>(StringComparer.Ordinal)
                {
                    ["behavior_tree__flank_ambush"] = (1804.0, 14, 7, 10, 1, "2026-12-08T12:37:00Z"),
                    ["behavior_tree__kite_sniper"] = (1517.3, 14, 6, 9, 2, "2026-12-08T12:09:00Z"),
                    ["behavior_tree__zone_controller"] = (1590.9, 12, 3, 7, 4, "2026-12-08T11:30:00Z"),
                    ["goap__flank_ambush"] = (1243.7, 13, 3, 6, 2, "2026-12-08T11:45:00Z"),
                    ["goap__salvage_scavenger"] = (1664.4, 14, 7, 10, 1, "2026-12-08T12:15:00Z"),
                    ["goap__thermal_brawler"] = (1439.1, 15, 8, 11, 0, "2026-12-08T12:40:00Z"),
                    ["utility__kite_sniper"] = (1475.1, 18, 8, 12, 1, "2026-12-08T12:35:00Z"),
                    ["utility__thermal_brawler"] = (1506.8, 5, 0, 2, 5, "2026-12-08T06:00:00Z"),
                    ["utility__zone_controller"] = (1582.6, 9, 1, 4, 6, "2026-12-08T08:00:00Z")
                };

                foreach (var kvp in roster.Champions)
                {
                    var spec = skewedSpec[kvp.Key];
                    int dim = StrategyConfigSchema.GetSchema(kvp.Value.ArchitectureId).Count;
                    champions[kvp.Key] = kvp.Value with { Elo = spec.Elo };
                    slots[kvp.Key] = new SlotEvolutionState(
                        SlotKey: kvp.Key,
                        LastChampionBotId: kvp.Value.BotId,
                        MeanNormalized: Enumerable.Repeat(0.5, dim).ToArray(),
                        DiagSigma: Enumerable.Repeat(0.05, dim).ToArray(),
                        Iteration: spec.Evals,
                        NextHypSeq: spec.Evals * 4 + 1,
                        ConsecRejects: spec.Rejects,
                        Evaluations: spec.Evals,
                        Promotions: spec.Promos,
                        DevWins: spec.DevWins,
                        LastUpdatedUtc: spec.UpdatedUtc);
                }

                var skewedRoster = roster with { Champions = champions };
                var skewedState = new EvolutionState(1, TotalBatches: 114, LastSlotKey: "goap__thermal_brawler", UpdatedUtc: "2026-12-08T12:40:00Z", Slots: slots);

                // Must pick the starved 0-promotion slot immediately
                string immediatePick = EvolutionEngine.SelectNextSlot(skewedRoster, skewedState, Array.Empty<HypothesisRecord>());
                Assert.Equal("utility__thermal_brawler", immediatePick);

                // Now simulate 45 batches from an equal baseline where utility__thermal_brawler NEVER promotes
                // (ConsecRejects climbs without bound, Promotions stays 0) while rivals promote regularly.
                var simSlots = new Dictionary<string, SlotEvolutionState>(StringComparer.Ordinal);
                foreach (var kvp in skewedRoster.Champions)
                {
                    int dim = StrategyConfigSchema.GetSchema(kvp.Value.ArchitectureId).Count;
                    bool isZeroPromo = kvp.Key == "utility__thermal_brawler";
                    simSlots[kvp.Key] = new SlotEvolutionState(
                        SlotKey: kvp.Key,
                        LastChampionBotId: kvp.Value.BotId,
                        MeanNormalized: Enumerable.Repeat(0.5, dim).ToArray(),
                        DiagSigma: Enumerable.Repeat(EvolutionEngine.DefaultSigma, dim).ToArray(),
                        Iteration: 10,
                        NextHypSeq: 41,
                        ConsecRejects: isZeroPromo ? 10 : 0,
                        Evaluations: 10,
                        Promotions: isZeroPromo ? 0 : 3,
                        DevWins: isZeroPromo ? 2 : 6,
                        LastUpdatedUtc: "2026-12-08T06:00:00Z");
                }
                var simState = new EvolutionState(1, TotalBatches: 90, LastSlotKey: "utility__kite_sniper", UpdatedUtc: "2026-12-08T06:00:00Z", Slots: simSlots);
                var pullCounts = simSlots.Keys.ToDictionary(k => k, _ => 0, StringComparer.Ordinal);

                for (int step = 0; step < 45; step++)
                {
                    string picked = EvolutionEngine.SelectNextSlot(skewedRoster, simState, Array.Empty<HypothesisRecord>());
                    pullCounts[picked]++;
                    var prev = simSlots[picked];
                    bool promoted = picked != "utility__thermal_brawler" && (step % 3 == 0);
                    string ts = DateTime.UnixEpoch.AddMinutes(step + 1).ToString("O");
                    simSlots[picked] = prev with
                    {
                        Iteration = prev.Iteration + 1,
                        Evaluations = prev.Evaluations + 1,
                        Promotions = prev.Promotions + (promoted ? 1 : 0),
                        ConsecRejects = promoted ? 0 : prev.ConsecRejects + 1,
                        LastUpdatedUtc = ts
                    };
                    simState = simState with { TotalBatches = simState.TotalBatches + 1, LastSlotKey = picked, UpdatedUtc = ts };
                }

                Assert.True(pullCounts["utility__thermal_brawler"] >= 3,
                    $"0-promotion slot must receive regular pulls, got only {pullCounts["utility__thermal_brawler"]} out of 45.");
                int minTotal = simSlots.Values.Min(s => s.Evaluations);
                int maxTotal = simSlots.Values.Max(s => s.Evaluations);
                Assert.True(maxTotal - minTotal <= EvolutionEngine.MaxSlotBatchLag,
                    $"Slot batch spread exceeded MaxSlotBatchLag ({EvolutionEngine.MaxSlotBatchLag}): min={minTotal}, max={maxTotal}.");

                // Part B: Sigma must reheat on stagnation instead of freezing at MinSigma (0.04)
                double[] incGenome = Enumerable.Repeat(0.5, 10).ToArray();
                double[] recomb = Enumerable.Repeat(0.53, 10).ToArray();
                double[] sigma = Enumerable.Repeat(EvolutionEngine.DefaultSigma, 10).ToArray();
                int reheatCount = 0;

                for (int reject = 1; reject <= 10; reject++)
                {
                    var (_, nextSigma, reheated) = EvolutionEngine.ComputeNextDistribution(
                        sigma,
                        incGenome,
                        recomb,
                        beatIncumbentOnDev: false,
                        promoted: false,
                        nextConsecRejects: reject);
                    sigma = nextSigma;

                    if (reject % EvolutionEngine.ReheatRejectInterval == 0)
                    {
                        Assert.True(reheated, $"Expected stagnation reheat on reject #{reject}.");
                        Assert.All(sigma, s => Assert.True(s >= EvolutionEngine.ReheatSigmaFloor - 1e-9, $"Expected reheated sigma >= {EvolutionEngine.ReheatSigmaFloor}, got {s}."));
                        reheatCount++;
                    }
                    else
                    {
                        Assert.False(reheated);
                    }
                }
                Assert.Equal(2, reheatCount);

                // Collapsed legacy sigma (e.g., 0.04 loaded from an older evolver_state.json) reheats immediately on reject >= 4
                double[] collapsedSigma = Enumerable.Repeat(EvolutionEngine.MinSigma, 10).ToArray();
                var (_, recoveredSigma, collapsedReheated) = EvolutionEngine.ComputeNextDistribution(
                    collapsedSigma,
                    incGenome,
                    recomb,
                    beatIncumbentOnDev: false,
                    promoted: false,
                    nextConsecRejects: 9);
                Assert.True(collapsedReheated);
                Assert.All(recoveredSigma, s => Assert.True(s >= EvolutionEngine.ReheatSigmaFloor - 1e-9));

                // Post-promotion sigma floor prevents newly promoted champions from inheriting collapsed sigma
                var (promoMean, promoSigma, promoReheated) = EvolutionEngine.ComputeNextDistribution(
                    collapsedSigma,
                    incGenome,
                    recomb,
                    beatIncumbentOnDev: true,
                    promoted: true,
                    nextConsecRejects: 0);
                Assert.False(promoReheated);
                Assert.Equal(incGenome, promoMean);
                Assert.All(promoSigma, s => Assert.True(s >= EvolutionEngine.PostPromotionSigmaFloor - 1e-9));
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        [Fact]
        public void LeagueStore_TryPromote_RecordsDefendingIncumbentEvalRatingWithoutAlteringChampionOrHistory()
        {
            string tempDir = CreateTempDir();
            try
            {
                var store = new LeagueStore(tempDir);
                var initialRoster = store.Initialize();
                var incumbentBefore = initialRoster.Champions["utility__thermal_brawler"];
                Assert.Equal(1200.0, incumbentBefore.Elo, precision: 6);
                Assert.Equal(0.0, incumbentBefore.ConservativeScore, precision: 6);
                Assert.Empty(incumbentBefore.History);

                var cand = new BotCandidateSpec(
                    BotId: "utility__thermal_brawler_e001",
                    ArchitectureId: incumbentBefore.ArchitectureId,
                    StrategyId: incumbentBefore.StrategyId,
                    ConfigJson: incumbentBefore.ConfigJson,
                    ParentChampionId: incumbentBefore.BotId,
                    Hypothesis: "Challenger defeated by strong starter incumbent on held-out Eval");

                // 1. Non-Eval (Dev) rejection MUST NOT overwrite incumbent rating
                var devMeta = new BenchmarkRunMetadata("dev", "ffa", "both", false, 2, BenchClock.MaxSeconds, 4, 1.0, 1.0, 0.25, true, "20261208_000001");
                var entries = new[]
                {
                    new LeaderboardEntry(1, incumbentBefore.BotId, 1506.8, 70.0, 29.5, 2.0, 32, 32, 25, 65, 2.1, 1.2, 460, 1.8, 190, 0.01, 0.03, "desert:1#0", "OK", false, ConservativeScore: 23.5),
                    new LeaderboardEntry(2, cand.BotId, 1390.0, 75.0, 26.0, 2.1, 32, 32, 18, 50, 3.0, 0.8, 350, 1.4, 210, 0.01, 0.03, "desert:2#0", "OK", false, ConservativeScore: 19.7)
                };
                var devRun = new BenchmarkRunResult(devMeta, entries, Array.Empty<MatchFixtureResult>(), Array.Empty<string>(), null);
                Assert.False(store.TryPromote(cand, devRun, BenchmarkSuite.Dev, strictCpu: true, minLift: 0.5, evalRunId: "dev_reject_01", out _));
                Assert.Equal(1200.0, store.LoadRoster().Champions["utility__thermal_brawler"].Elo, precision: 6);

                // 2. Full valid held-out Eval defense updates incumbent Elo/Cons/Mu/Sigma/EvalRunId without changing champion or history
                var evalMeta = new BenchmarkRunMetadata("eval", "ffa", "both", false, 3, BenchClock.MaxSeconds, 4, 1.0, 1.0, 0.25, true, "20261208_000002");
                var evalRun = new BenchmarkRunResult(evalMeta, entries, MakeCompletedSyntheticFixtures(16, 16), Array.Empty<string>(), null);
                bool promoted = store.TryPromote(cand, evalRun, BenchmarkSuite.Eval, strictCpu: true, minLift: 0.5, evalRunId: "eval_defense_01", out var verdict);
                Assert.False(promoted);
                Assert.False(verdict.Promoted);

                var incumbentAfter = store.LoadRoster().Champions["utility__thermal_brawler"];
                Assert.Equal(incumbentBefore.BotId, incumbentAfter.BotId);
                Assert.Equal(incumbentBefore.ConfigJson, incumbentAfter.ConfigJson);
                Assert.Equal(incumbentBefore.PromotedUtc, incumbentAfter.PromotedUtc);
                Assert.Empty(incumbentAfter.History);
                Assert.Equal("eval_defense_01", incumbentAfter.EvalRunId);
                Assert.Equal(1506.8, incumbentAfter.Elo, precision: 6);
                Assert.Equal(23.5, incumbentAfter.ConservativeScore, precision: 6);
                Assert.Equal(29.5, incumbentAfter.Mu, precision: 6);
                Assert.Equal(2.0, incumbentAfter.Sigma, precision: 6);
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        private static MatchFixtureResult[] MakeCompletedSyntheticFixtures(int desertCount, int sionCount)
        {
            var list = new List<MatchFixtureResult>(desertCount + sionCount);
            string[] slots = Enumerable.Repeat("v0_baseline", MatchState.ContenderCount).ToArray();
            string[] squads = Enumerable.Repeat("v0_baseline", 4).ToArray();
            int idx = 0;
            for (int i = 0; i < desertCount; i++)
            {
                list.Add(new MatchFixtureResult(
                    new MatchFixture(idx++, ArenaMapKind.Desert, 1000 + i, 1, false, slots, squads),
                    DurationSec: 200f,
                    EndReason: MatchEndReason.LastStanding,
                    SlotResults: Array.Empty<SlotMatchResult>(),
                    TeamPerformances: Array.Empty<RustToDust.ArenaBench.Rating.TeamPerformance>(),
                    SquadRanks: new Dictionary<byte, int>()));
            }
            for (int i = 0; i < sionCount; i++)
            {
                list.Add(new MatchFixtureResult(
                    new MatchFixture(idx++, ArenaMapKind.Sion, 2000 + i, 1, false, slots, squads),
                    DurationSec: 200f,
                    EndReason: MatchEndReason.LastStanding,
                    SlotResults: Array.Empty<SlotMatchResult>(),
                    TeamPerformances: Array.Empty<RustToDust.ArenaBench.Rating.TeamPerformance>(),
                    SquadRanks: new Dictionary<byte, int>()));
            }
            return list.ToArray();
        }

        private static string CreateTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "rtd_cut12b2a_tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            return dir;
        }

        private static void SafeDeleteDir(string dir)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
                // Best-effort temp cleanup
            }
        }

        private static string? FindRepoSubdir(string relativePath)
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null)
            {
                string candidate = Path.Combine(dir.FullName, relativePath);
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
                dir = dir.Parent;
            }
            return null;
        }
    }
}
