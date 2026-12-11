using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using RustToDust.ArenaBench;
using RustToDust.ArenaBench.Evolution;
using RustToDust.ArenaBench.League;
using RustToDust.ArenaBench.Rating;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Brains.Utility;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;
using RustToDust.Ymir;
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

            // Trios timeout must also emit empty TeamPerformances and leave SquadRanks populated
            string[] triosSquads = Enumerable.Repeat("v0_baseline", 4).ToArray();
            var triosFixture = new MatchFixture(
                FixtureIndex: 1,
                MapKind: ArenaMapKind.Sion,
                Seed: 2001,
                SquadSize: 3,
                WithDrop: false,
                SlotBotIds: roster,
                SquadBotIds: triosSquads);
            var triosRes = MatchRunner.RunFixture(triosFixture, BotRegistry.Create, maxSimSeconds: 1.0f, enableParallelAi: false);
            Assert.Equal(MatchEndReason.Timeout, triosRes.EndReason);
            Assert.Empty(triosRes.TeamPerformances);
            Assert.Equal(4, triosRes.SquadRanks.Count);

            var triosRun = ArenaBenchRunner.Run(
                new ArenaBenchOptions
                {
                    Mode = TournamentMode.Trios,
                    WithDrop = false,
                    Mirrors = 1,
                    MaxSeconds = 1.0f,
                    Threads = 1,
                    WriteJsonArtifact = false
                },
                explicitBotIds: new[] { "v0_baseline", "simple_tuned" },
                explicitSeeds: new[] { new SeedSpec(ArenaMapKind.Desert, 1001) });
            Assert.All(triosRun.Leaderboard, e =>
            {
                Assert.Equal(0, e.Matches);
                Assert.Equal(25.0, e.Mu, precision: 6);
                Assert.Equal(0.0, e.ConservativeScore, precision: 6);
                Assert.Equal(1200.0, e.Elo, precision: 6);
            });
        }

        [Fact]
        public void ChampionshipRunner_TimedOutMatches_SuppressRatingUpdatesAcrossAllLeaderboards()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "rtd_cut33a_champ_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                var report = ChampionshipRunner.Run(new ChampionshipOptions
                {
                    LeagueDir = tempDir,
                    Suite = BenchmarkSuite.Quick,
                    Mirrors = 1,
                    Threads = 2,
                    WithDrop = false,
                    MaxSeconds = 1.0f,
                    OutputDir = Path.Combine(tempDir, "out")
                });

                foreach (var lb in new[]
                {
                    report.CombinedLeaderboard,
                    report.FfaLeaderboard,
                    report.TriosLeaderboard,
                    report.DesertLeaderboard,
                    report.SionLeaderboard
                })
                {
                    Assert.NotEmpty(lb);
                    Assert.All(lb, e =>
                    {
                        Assert.Equal(0, e.Matches);
                        Assert.Equal(25.0, e.Mu, precision: 6);
                        Assert.Equal(0.0, e.ConservativeScore, precision: 6);
                        Assert.Equal(1200.0, e.Elo, precision: 6);
                    });
                }
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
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

                // 0/0 Desert with 16/16 Sion must reject and name Desert 0/0
                var zeroDesertFixtures = MakeMixedFixtures(desertCompleted: 0, desertTotal: 0, sionCompleted: 16, sionTotal: 16);
                var zeroDesertVerdict = PromotionGate.Evaluate(cand, incumbent,
                    new BenchmarkRunResult(meta, entries, zeroDesertFixtures, Array.Empty<string>(), null),
                    BenchmarkSuite.Eval, strictCpu: true);
                Assert.False(zeroDesertVerdict.Promoted);
                Assert.Contains("Desert", zeroDesertVerdict.Reason, StringComparison.Ordinal);
                Assert.Contains("0/0", zeroDesertVerdict.Reason, StringComparison.Ordinal);

                // Boundary: 18/20 (90%) rejects, 19/20 (95.0%) promotes
                var below95Verdict = PromotionGate.Evaluate(cand, incumbent,
                    new BenchmarkRunResult(meta, entries, MakeMixedFixtures(18, 20, 19, 20), Array.Empty<string>(), null),
                    BenchmarkSuite.Eval, strictCpu: true);
                Assert.False(below95Verdict.Promoted);
                Assert.Contains("Desert", below95Verdict.Reason, StringComparison.Ordinal);
                Assert.Contains("18/20", below95Verdict.Reason, StringComparison.Ordinal);

                var exact95Verdict = PromotionGate.Evaluate(cand, incumbent,
                    new BenchmarkRunResult(meta, entries, MakeMixedFixtures(19, 20, 19, 20), Array.Empty<string>(), null),
                    BenchmarkSuite.Eval, strictCpu: true);
                Assert.True(exact95Verdict.Promoted);

                // Defending incumbent rating in champions.json MUST NOT be overwritten when completion fails (< 95%)
                // even when incEntry.Matches >= minMatches from completed Desert fixtures.
                var defenseEntries = new[]
                {
                    new LeaderboardEntry(1, incumbent.BotId, 1380.0, 75.0, 29.0, 2.0, 16, 16, 25, 60, 2.1, 1.1, 420, 1.6, 200, 0.01, 0.03, "desert:1#0", "OK", false, ConservativeScore: 23.0),
                    new LeaderboardEntry(2, cand.BotId, 1260.0, 75.0, 26.0, 2.0, 16, 16, 15, 45, 3.0, 0.8, 320, 1.2, 180, 0.01, 0.03, "desert:2#0", "OK", false, ConservativeScore: 20.0)
                };
                var partialCompletionRun = new BenchmarkRunResult(meta, defenseEntries, MakeMixedFixtures(16, 16, 0, 16), Array.Empty<string>(), null);
                bool promotedPartial = store.TryPromote(cand, partialCompletionRun, BenchmarkSuite.Eval, strictCpu: true, minLift: 0.5, evalRunId: "eval_partial_timeout", out var partialVerdict);
                Assert.False(promotedPartial);
                Assert.Contains("Sion", partialVerdict.Reason, StringComparison.Ordinal);

                var incumbentAfterPartial = store.LoadRoster().Champions[incumbent.SlotKey];
                Assert.Equal(incumbent.EvalRunId, incumbentAfterPartial.EvalRunId);
                Assert.Equal(incumbent.Elo, incumbentAfterPartial.Elo, precision: 6);
                Assert.Equal(incumbent.ConservativeScore, incumbentAfterPartial.ConservativeScore, precision: 6);
                Assert.Equal(incumbent.Mu, incumbentAfterPartial.Mu, precision: 6);
                Assert.Equal(incumbent.Sigma, incumbentAfterPartial.Sigma, precision: 6);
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

                var engine = new EvolutionEngine(store);
                var scars = engine.ExtractLatestTelemetryScars(incumbent, Array.Empty<HypothesisRecord>());
                Assert.True(scars.HasData);
                Assert.Equal(45.0, scars.TimeoutPct, precision: 4);

                string summary = EvolutionEngine.BuildHypothesisSummary(scars, batchSize: 4, iteration: 1);
                Assert.Contains("timeout=45.0%", summary);

                // Fallback path when report.json has fixtures[] but no balance.all.completion
                var incumbentFallback = roster.Champions["utility__kite_sniper"] with { EvalRunId = "eval_timeout_fixtures_fallback" };
                string fbDir = Path.Combine(store.RunsDir, incumbentFallback.EvalRunId);
                Directory.CreateDirectory(fbDir);
                File.WriteAllText(Path.Combine(fbDir, "report.json"), $$"""
                {
                  "leaderboard": [
                    {
                      "rank": 1,
                      "botId": "{{incumbentFallback.BotId}}",
                      "elo": 1200.0,
                      "uncertainty95": 100.0,
                      "mu": 25.0,
                      "sigma": 8.33,
                      "matches": 2,
                      "slotAppearances": 2,
                      "winPct": 50.0,
                      "top3Pct": 50.0,
                      "avgPlace": 3.0,
                      "killsPerMatch": 1.0,
                      "avgDamageDealt": 300.0,
                      "avgUpgrades": 1.0,
                      "avgSurvivalSec": 250.0,
                      "avgCpuMsPerTick": 0.01,
                      "maxTickMs": 0.05,
                      "worstSeed": "sion:2001#0",
                      "status": "OK",
                      "disqualified": false,
                      "avgDamageTaken": 350.0,
                      "avgHeatStalls": 0.5,
                      "avgSalvagePickups": 1.5,
                      "ringDeathPct": 10.0
                    }
                  ],
                  "fixtures": [
                    { "endReason": "LastStanding", "timedOut": false },
                    { "endReason": "Timeout", "timedOut": true }
                  ]
                }
                """, new UTF8Encoding(false));

                var fbScars = engine.ExtractLatestTelemetryScars(incumbentFallback, Array.Empty<HypothesisRecord>());
                Assert.True(fbScars.HasData);
                Assert.Equal(50.0, fbScars.TimeoutPct, precision: 4);
                Assert.Contains("timeout=50.0%", EvolutionEngine.BuildHypothesisSummary(fbScars, 4, 2));
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void BalanceTelemetryAccumulator_ComputesLiveRingOutsideStallAndEntryMetrics()
        {
            var state = new MatchState(seed: 42, ArenaMapKind.Desert, skipInitialDrop: true, enableCameraDrones: false);
            var acc = new BalanceTelemetryAccumulator(state.Contenders, squadSize: 1);
            var events = new List<ISimEvent>();

            // Advance just past GraceDuration (45s) and update ring radius
            state.Time = SpectatorRing.GraceDuration + 1.0f;
            state.Spectators.UpdateSafeRadius(state.Time);
            float safeR = state.Spectators.SafeRadius;

            // Slot 0: stationary outside ring (dist > safeR, speed = 0 < 1.35 m/s)
            state.Contenders[0].X = safeR + 25f;
            state.Contenders[0].Z = 0f;
            state.Contenders[0].VelX = 0f;
            state.Contenders[0].VelZ = 0f;

            // Slot 1: moving fast outside ring (dist > safeR, speed = 5.0 >= 1.35 m/s)
            state.Contenders[1].X = -(safeR + 25f);
            state.Contenders[1].Z = 0f;
            state.Contenders[1].VelX = 5.0f;
            state.Contenders[1].VelZ = 0f;

            // Slot 2: inside SafeRadius after GraceDuration
            state.Contenders[2].X = 10f;
            state.Contenders[2].Z = 0f;
            state.Contenders[2].VelX = 0f;
            state.Contenders[2].VelZ = 0f;

            for (int t = 0; t < 60; t++)
            {
                state.Time += ArenaSession.FixedDt;
                acc.RecordTickAndEvents(state, events);
            }

            string[] roster = Enumerable.Repeat("v0_baseline", MatchState.ContenderCount).ToArray();
            string[] squads = Enumerable.Repeat("v0_baseline", 4).ToArray();
            var fixture = new MatchFixture(0, ArenaMapKind.Desert, 42, 1, false, roster, squads);
            var slotResults = Enumerable.Range(0, MatchState.ContenderCount)
                .Select(i => new SlotMatchResult(i, (byte)i, "v0_baseline", i + 1, true, 0, 0, 0f, 0, state.Time, 0, 1, 0.01, 0))
                .ToArray();

            var rec = acc.BuildMatchRecord(fixture, state.Time, MatchEndReason.Timeout, slotResults, state.Contenders, "run", "dev", "ffa", "20261211_000000");
            Assert.Equal(2, rec.SchemaVersion);
            Assert.Equal("Timeout", rec.EndReason);
            Assert.Equal(MatchState.ContenderCount, rec.AliveAtEnd);

            // Slot 0: 1.0s outside and 1.0s stalled, never entered ring
            Assert.InRange(rec.Contenders[0].TimeOutsideRingSec!.Value, 0.99f, 1.01f);
            Assert.InRange(rec.Contenders[0].StalledOutsideSec!.Value, 0.99f, 1.01f);
            Assert.Null(rec.Contenders[0].RingEntrySec);

            // Slot 1: 1.0s outside, 0s stalled, never entered ring
            Assert.InRange(rec.Contenders[1].TimeOutsideRingSec!.Value, 0.99f, 1.01f);
            Assert.Equal(0f, rec.Contenders[1].StalledOutsideSec!.Value, precision: 3);
            Assert.Null(rec.Contenders[1].RingEntrySec);

            // Slot 2: 0s outside, entered ring immediately at first post-grace tick
            Assert.Equal(0f, rec.Contenders[2].TimeOutsideRingSec!.Value, precision: 3);
            Assert.Equal(0f, rec.Contenders[2].StalledOutsideSec!.Value, precision: 3);
            Assert.NotNull(rec.Contenders[2].RingEntrySec);
            Assert.True(rec.Contenders[2].RingEntrySec!.Value > SpectatorRing.GraceDuration);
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
