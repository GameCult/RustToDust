using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using RustToDust.ArenaBench;
using RustToDust.ArenaBench.League;
using RustToDust.ArenaBench.Rating;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Brains.Utility;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class Cut33aBenchSeesLiveTests
    {
        [Fact]
        public void BenchClock_MaxSeconds_IsFinalRingPlusGrace()
        {
            Assert.Equal(SpectatorRing.GraceDuration + SpectatorRing.ShrinkDuration, BenchClock.FinalRingSec);
            Assert.Equal(120f, BenchClock.PostFinalRingGraceSec);
            Assert.Equal(BenchClock.FinalRingSec + BenchClock.PostFinalRingGraceSec, BenchClock.MaxSeconds);
            Assert.Equal(45f + 360f + 120f, BenchClock.MaxSeconds);
        }

        [Fact]
        public void TryParseArgs_MaxSecondsBelowFinalRing_Refused()
        {
            Assert.False(Program.TryParseArgs(new[] { "--max-seconds", "320" }, out _, out _, out _));
            Assert.False(Program.TryParseArgs(new[] { "--max-seconds", "524" }, out _, out _, out _));
            Assert.True(Program.TryParseArgs(new[] { "--max-seconds", "600" }, out var opts, out _, out _));
            Assert.Equal(600f, opts.MaxSeconds);

            Assert.True(Program.TryParseArgs(Array.Empty<string>(), out var defaultOpts, out _, out _));
            Assert.Equal(BenchClock.MaxSeconds, defaultOpts.MaxSeconds);

            Assert.NotEqual(0, Program.Main(new[] { "eval-candidate", "--max-seconds", "320" }));
            Assert.NotEqual(0, Program.Main(new[] { "submit", "--max-seconds", "320" }));
            Assert.NotEqual(0, Program.Main(new[] { "evolve", "--max-seconds", "320" }));
            Assert.NotEqual(0, Program.Main(new[] { "championship", "--max-seconds", "320" }));
        }

        [Fact]
        public void MatchRunner_TimedOutFixture_HasTimeoutEndReason_AndNoTeamPerformances()
        {
            string[] roster = Enumerable.Repeat("v0_baseline", MatchState.ContenderCount).ToArray();
            string[] squads = Enumerable.Repeat("v0_baseline", 4).ToArray();
            var fixture = new MatchFixture(
                FixtureIndex: 0,
                MapKind: ArenaMapKind.Desert,
                Seed: 1001,
                SquadSize: 1,
                WithDrop: false,
                SlotBotIds: roster,
                SquadBotIds: squads);

            var res = MatchRunner.RunFixture(fixture, BotRegistry.Create, maxSimSeconds: 1.0f, enableParallelAi: false);
            Assert.Equal(MatchEndReason.Timeout, res.EndReason);
            Assert.True(res.TimedOut);
            Assert.Empty(res.TeamPerformances);
            Assert.NotNull(res.BalanceRecord);
            Assert.Equal(2, res.BalanceRecord!.SchemaVersion);
            Assert.Equal("Timeout", res.BalanceRecord.EndReason);
            Assert.True(res.BalanceRecord.AliveAtEnd > 1);

            var run = ArenaBenchRunner.Run(
                new ArenaBenchOptions
                {
                    Mode = TournamentMode.Ffa,
                    WithDrop = false,
                    Mirrors = 1,
                    MaxSeconds = 1.0f,
                    Threads = 1,
                    WriteJsonArtifact = false
                },
                explicitBotIds: new[] { "v0_baseline", "simple_tuned" },
                explicitSeeds: new[] { new SeedSpec(ArenaMapKind.Desert, 1001) });

            Assert.All(run.Leaderboard, e => Assert.Equal(0, e.Matches));
            Assert.All(run.Leaderboard, e => Assert.Equal(25.0, e.Mu, precision: 6));
        }

        [Fact]
        public void PromotionGate_SionCompletionBelow95_Rejects()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "rtd_cut33a_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var store = new LeagueStore(tempDir);
                var roster = store.Initialize();
                var incumbent = roster.Champions["utility__kite_sniper"];
                string cfg = BrainArchitectureRegistry.SerializeConfig(new UtilityStrategyConfig
                {
                    StrategyId = BotStrategyId.KiteSniper,
                    PreferredRangeRatio = 0.84f
                });
                var cand = new BotCandidateSpec(
                    BotId: "utility__kite_sniper_c33a",
                    ArchitectureId: BrainArchitectureId.Utility,
                    StrategyId: BotStrategyId.KiteSniper,
                    ConfigJson: cfg,
                    ParentChampionId: incumbent.BotId);

                var meta = new BenchmarkRunMetadata("eval", "ffa", "both", false, 2, BenchClock.MaxSeconds, 4, 10.0, 1.0, 0.25, true, "20261211_000000");
                var entries = new[]
                {
                    new LeaderboardEntry(1, cand.BotId, 1450.0, 80.0, 32.0, 1.5, 32, 96, 30, 60, 2.0, 1.0, 400, 1.5, 200, 0.01, 0.03, "desert:1#0", "OK", false, ConservativeScore: 27.5),
                    new LeaderboardEntry(2, incumbent.BotId, 1250.0, 80.0, 24.0, 1.5, 32, 96, 15, 40, 3.5, 0.7, 300, 1.0, 180, 0.01, 0.03, "desert:2#0", "OK", false, ConservativeScore: 19.5)
                };

                var fixtures = MakeMixedFixtures(desertCompleted: 15, desertTotal: 16, sionCompleted: 10, sionTotal: 16);
                var evalRun = new BenchmarkRunResult(meta, entries, fixtures, Array.Empty<string>(), null);

                var verdict = PromotionGate.Evaluate(cand, incumbent, evalRun, BenchmarkSuite.Eval, strictCpu: true);
                Assert.False(verdict.Promoted);
                Assert.Contains("Sion", verdict.Reason, StringComparison.Ordinal);
                Assert.Contains("10/16", verdict.Reason, StringComparison.Ordinal);

                var passingFixtures = MakeMixedFixtures(desertCompleted: 16, desertTotal: 16, sionCompleted: 16, sionTotal: 16);
                var passingRun = new BenchmarkRunResult(meta, entries, passingFixtures, Array.Empty<string>(), null);
                var passingVerdict = PromotionGate.Evaluate(cand, incumbent, passingRun, BenchmarkSuite.Eval, strictCpu: true);
                Assert.True(passingVerdict.Promoted);

                var emptyFixturesRun = new BenchmarkRunResult(meta, entries, Array.Empty<MatchFixtureResult>(), Array.Empty<string>(), null);
                var emptyVerdict = PromotionGate.Evaluate(cand, incumbent, emptyFixturesRun, BenchmarkSuite.Eval, strictCpu: true);
                Assert.False(emptyVerdict.Promoted);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void BalanceRecord_V2_RoundTrip_AndV1_StillReads()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "rtd_cut33a_bal_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string path = Path.Combine(tempDir, "balance.ndjson");
                string v1Line = """
                {"schemaVersion":1,"timestampUtc":"20261207_000000","runId":"r1","suite":"dev","mode":"ffa","mapKind":"Desert","seed":1001,"squadSize":1,"withDrop":false,"durationSec":180.0,"timedOut":false,"contenders":[{"slotId":0,"botId":"v0_baseline","startingChassis":"jackal","finalChassis":"jackal","chassisPilotedSec":{"jackal":180.0},"chassisSwapsTo":{},"placement":1,"won":true,"top3":true,"kills":2,"damageDealt":300.0,"survivalSec":180.0,"finalWeapons":["mg_762"],"weaponCombat":[]}]}
                """;
                File.WriteAllText(path, v1Line.Trim() + Environment.NewLine, new UTF8Encoding(false));

                var v2Slot = new SlotBalanceTelemetry(
                    SlotId: 0,
                    BotId: "v0_baseline",
                    StartingChassis: "jackal",
                    FinalChassis: "jackal",
                    ChassisPilotedSec: new Dictionary<string, float> { ["jackal"] = 410f },
                    ChassisSwapsTo: new Dictionary<string, int>(),
                    Placement: 1,
                    Won: true,
                    Top3: true,
                    Kills: 1,
                    DamageDealt: 250f,
                    SurvivalSec: 410f,
                    FinalWeapons: new[] { "mg_762" },
                    WeaponCombat: Array.Empty<SlotWeaponTelemetry>(),
                    TimeOutsideRingSec: 22.5f,
                    StalledOutsideSec: 9.25f,
                    RingEntrySec: 65.0f);
                var v2Record = new MatchBalanceRecord(
                    SchemaVersion: 2,
                    TimestampUtc: "20261211_000000",
                    RunId: "r2",
                    Suite: "dev",
                    Mode: "ffa",
                    MapKind: "Desert",
                    Seed: 1003,
                    SquadSize: 1,
                    WithDrop: false,
                    DurationSec: 410f,
                    TimedOut: false,
                    Contenders: new[] { v2Slot },
                    EndReason: "LastStanding",
                    AliveAtEnd: 1);

                BalanceTelemetryStore.AppendRecords(path, new[] { v2Record });
                var loaded = BalanceTelemetryStore.ReadRecords(path);
                Assert.Equal(2, loaded.Count);
                Assert.Equal(1, loaded[0].SchemaVersion);
                Assert.Null(loaded[0].EndReason);
                Assert.Null(loaded[0].AliveAtEnd);
                Assert.Null(loaded[0].Contenders[0].TimeOutsideRingSec);

                Assert.Equal(2, loaded[1].SchemaVersion);
                Assert.Equal("LastStanding", loaded[1].EndReason);
                Assert.Equal(1, loaded[1].AliveAtEnd);
                Assert.Equal(22.5f, loaded[1].Contenders[0].TimeOutsideRingSec);
                Assert.Equal(9.25f, loaded[1].Contenders[0].StalledOutsideSec);
                Assert.Equal(65.0f, loaded[1].Contenders[0].RingEntrySec);

                var summary = BalanceTelemetryAggregator.Summarize(loaded);
                Assert.Equal(2, summary.All.Completion.Matches);
                Assert.Equal(2, summary.All.Completion.Completed);
                Assert.Equal(100.0, summary.All.Completion.CompletionPct, precision: 4);
                Assert.Equal(1.0, summary.All.Completion.MedianAliveAtEnd, precision: 4);
                Assert.Equal(22.5, summary.All.Completion.MeanTimeOutsideRingSec, precision: 4);
                Assert.Equal(9.25, summary.All.Completion.P95StalledOutsideSec, precision: 4);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void BalanceSummary_CompletionRow_PerMap()
        {
            static SlotBalanceTelemetry Slot(float outside, float stalled) => new(
                SlotId: 0,
                BotId: "v0_baseline",
                StartingChassis: "jackal",
                FinalChassis: "jackal",
                ChassisPilotedSec: new Dictionary<string, float> { ["jackal"] = 100f },
                ChassisSwapsTo: new Dictionary<string, int>(),
                Placement: 1,
                Won: true,
                Top3: true,
                Kills: 0,
                DamageDealt: 0f,
                SurvivalSec: 100f,
                FinalWeapons: new[] { "mg_762" },
                WeaponCombat: Array.Empty<SlotWeaponTelemetry>(),
                TimeOutsideRingSec: outside,
                StalledOutsideSec: stalled,
                RingEntrySec: null);

            var records = new[]
            {
                new MatchBalanceRecord(2, "t", "r", "dev", "ffa", "Desert", 1001, 1, false, 200f, false, new[] { Slot(10f, 2f) }, "LastStanding", 1),
                new MatchBalanceRecord(2, "t", "r", "dev", "ffa", "Desert", 1003, 1, false, 525f, true, new[] { Slot(30f, 10f) }, "Timeout", 3),
                new MatchBalanceRecord(2, "t", "r", "dev", "ffa", "Sion", 2001, 1, false, 525f, true, new[] { Slot(80f, 40f) }, "Timeout", 7)
            };

            var summary = BalanceTelemetryAggregator.Summarize(records);
            Assert.NotNull(summary.Desert);
            Assert.NotNull(summary.Sion);

            Assert.Equal(2, summary.Desert!.Completion.Matches);
            Assert.Equal(1, summary.Desert.Completion.Completed);
            Assert.Equal(50.0, summary.Desert.Completion.CompletionPct, precision: 4);
            Assert.Equal(2.0, summary.Desert.Completion.MedianAliveAtEnd, precision: 4);
            Assert.Equal(20.0, summary.Desert.Completion.MeanTimeOutsideRingSec, precision: 4);

            Assert.Equal(1, summary.Sion!.Completion.Matches);
            Assert.Equal(0, summary.Sion.Completion.Completed);
            Assert.Equal(0.0, summary.Sion.Completion.CompletionPct, precision: 4);
            Assert.Equal(7.0, summary.Sion.Completion.MedianAliveAtEnd, precision: 4);
            Assert.Equal(80.0, summary.Sion.Completion.MeanTimeOutsideRingSec, precision: 4);
            Assert.Equal(40.0, summary.Sion.Completion.P95StalledOutsideSec, precision: 4);

            string md = BalanceReportFormatter.FormatMarkdown(summary);
            int completionIdx = md.IndexOf("## Completion", StringComparison.Ordinal);
            int balanceIdx = md.IndexOf("## Chassis & Weapon Balance", StringComparison.Ordinal);
            Assert.True(completionIdx >= 0 && balanceIdx > completionIdx);
            Assert.Contains("| Desert | 2 | 1 | 50.0% | 2.0 | 20.00 |", md);
            Assert.Contains("| Sion | 1 | 0 | 0.0% | 7.0 | 80.00 | 40.00 |", md);

            string json = JsonSerializer.Serialize(summary.Desert, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            Assert.Contains("\"completion\":", json);
            Assert.True(json.IndexOf("\"completion\":", StringComparison.Ordinal) < json.IndexOf("\"chassis\":", StringComparison.Ordinal));

            var meta = new BenchmarkRunMetadata("dev", "ffa", "both", false, 1, BenchClock.MaxSeconds, 1, 10.0, 0.2, 0.25, true, "20261211_000000");
            var fixtures = MakeMixedFixtures(desertCompleted: 2, desertTotal: 2, sionCompleted: 0, sionTotal: 1);
            var runResult = new BenchmarkRunResult(meta, Array.Empty<LeaderboardEntry>(), fixtures, Array.Empty<string>(), null, BalanceSummary: summary);
            string runMd = BenchmarkReportWriter.FormatMarkdown(runResult);
            Assert.Contains("- Completion (Desert): `1/2` (`50.0%`)", runMd);
            Assert.Contains("- Completion (Sion): `0/1` (`0.0%`)", runMd);

            string tempJson = Path.Combine(Path.GetTempPath(), "rtd_cut33a_rep_" + Guid.NewGuid().ToString("N") + ".json");
            try
            {
                BenchmarkReportWriter.WriteJsonArtifact(runResult, tempJson);
                string artifactText = File.ReadAllText(tempJson, Encoding.UTF8);
                Assert.Contains("\"endReason\": \"LastStanding\"", artifactText);
                Assert.Contains("\"endReason\": \"Timeout\"", artifactText);
            }
            finally
            {
                try { if (File.Exists(tempJson)) File.Delete(tempJson); } catch { }
            }
        }

        [Fact]
        public void EvolutionEngine_TelemetryScars_ReadsTimeoutPctIntoHypothesisSummary()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "rtd_cut33a_evo_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var store = new LeagueStore(tempDir);
                var roster = store.Initialize();
                var incumbent = roster.Champions["utility__kite_sniper"] with { EvalRunId = "eval_timeout_probe" };
                string runDir = Path.Combine(store.RunsDir, incumbent.EvalRunId);
                Directory.CreateDirectory(runDir);
                File.WriteAllText(Path.Combine(runDir, "report.json"), $$"""
                {
                  "leaderboard": [
                    {
                      "rank": 1,
                      "botId": "{{incumbent.BotId}}",
                      "elo": 1200.0,
                      "uncertainty95": 100.0,
                      "mu": 25.0,
                      "sigma": 8.33,
                      "matches": 10,
                      "slotAppearances": 10,
                      "winPct": 10.0,
                      "top3Pct": 30.0,
                      "avgPlace": 5.0,
                      "killsPerMatch": 0.5,
                      "avgDamageDealt": 250.0,
                      "avgUpgrades": 1.0,
                      "avgSurvivalSec": 300.0,
                      "avgCpuMsPerTick": 0.01,
                      "maxTickMs": 0.05,
                      "worstSeed": "sion:2001#0",
                      "status": "OK",
                      "disqualified": false,
                      "avgDamageTaken": 400.0,
                      "avgHeatStalls": 1.2,
                      "avgSalvagePickups": 2.0,
                      "ringDeathPct": 15.0
                    }
                  ],
                  "balance": {
                    "all": {
                      "completion": {
                        "completionPct": 55.0
                      }
                    }
                  }
                }
                """, new UTF8Encoding(false));

                var engine = new RustToDust.ArenaBench.Evolution.EvolutionEngine(store);
                var scars = engine.ExtractLatestTelemetryScars(incumbent, Array.Empty<HypothesisRecord>());
                Assert.True(scars.HasData);
                Assert.Equal(45.0, scars.TimeoutPct, precision: 4);

                string summary = RustToDust.ArenaBench.Evolution.EvolutionEngine.BuildHypothesisSummary(scars, batchSize: 4, iteration: 1);
                Assert.Contains("timeout=45.0%", summary);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void MatchRunner_DronesEnabled_InBench()
        {
            string[] roster = Enumerable.Repeat("v0_baseline", MatchState.ContenderCount).ToArray();
            string[] squads = Enumerable.Repeat("v0_baseline", 4).ToArray();
            var fixture = new MatchFixture(
                FixtureIndex: 0,
                MapKind: ArenaMapKind.Desert,
                Seed: 1001,
                SquadSize: 1,
                WithDrop: false,
                SlotBotIds: roster,
                SquadBotIds: squads);

            bool hasDrones = false;
            int droneCount = 0;
            MatchRunner.RunFixture(
                fixture,
                BotRegistry.Create,
                maxSimSeconds: 0.25f,
                enableParallelAi: false,
                onSessionCreated: session =>
                {
                    hasDrones = session.State.CameraDrones is not null;
                    droneCount = session.State.CameraDrones?.Count ?? 0;
                });

            Assert.True(hasDrones, "Expected session.State.CameraDrones to be non-null in ArenaBench MatchRunner.");
            Assert.True(droneCount > 0);
        }

        private static MatchFixtureResult[] MakeMixedFixtures(int desertCompleted, int desertTotal, int sionCompleted, int sionTotal)
        {
            var list = new List<MatchFixtureResult>(desertTotal + sionTotal);
            string[] slots = Enumerable.Repeat("v0_baseline", MatchState.ContenderCount).ToArray();
            string[] squads = Enumerable.Repeat("v0_baseline", 4).ToArray();
            int idx = 0;
            for (int i = 0; i < desertTotal; i++)
            {
                var reason = i < desertCompleted ? MatchEndReason.LastStanding : MatchEndReason.Timeout;
                list.Add(new MatchFixtureResult(
                    new MatchFixture(idx++, ArenaMapKind.Desert, 1000 + i, 1, false, slots, squads),
                    DurationSec: reason == MatchEndReason.LastStanding ? 200f : BenchClock.MaxSeconds,
                    EndReason: reason,
                    SlotResults: Array.Empty<SlotMatchResult>(),
                    TeamPerformances: Array.Empty<TeamPerformance>(),
                    SquadRanks: new Dictionary<byte, int>()));
            }
            for (int i = 0; i < sionTotal; i++)
            {
                var reason = i < sionCompleted ? MatchEndReason.LastStanding : MatchEndReason.Timeout;
                list.Add(new MatchFixtureResult(
                    new MatchFixture(idx++, ArenaMapKind.Sion, 2000 + i, 1, false, slots, squads),
                    DurationSec: reason == MatchEndReason.LastStanding ? 200f : BenchClock.MaxSeconds,
                    EndReason: reason,
                    SlotResults: Array.Empty<SlotMatchResult>(),
                    TeamPerformances: Array.Empty<TeamPerformance>(),
                    SquadRanks: new Dictionary<byte, int>()));
            }
            return list.ToArray();
        }
    }
}
