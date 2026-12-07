using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using RustToDust.ArenaBench;
using RustToDust.ArenaBench.League;
using RustToDust.ArenaBench.Rating;
using RustToDust.ArenaBench.Submission;
using RustToDust.ArenaBots.Brains.Utility;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    public sealed class Cut12bLeagueAndBenchmarkTests
    {
        private readonly ITestOutputHelper _output;

        public Cut12bLeagueAndBenchmarkTests(ITestOutputHelper output)
        {
            _output = output;
        }

        [Fact]
        public void OpenSkillConservativeScoring_MatchesMuMinus3SigmaAndAnchorElo()
        {
            var engine = new OpenSkillEngine();
            engine.SetRating("v0_baseline", mu: 20.0, sigma: 2.0, matchesPlayed: 32);
            engine.SetRating("cand_steady", mu: 26.0, sigma: 1.5, matchesPlayed: 32);
            engine.SetRating("cand_noisy", mu: 28.0, sigma: 4.0, matchesPlayed: 4);

            Assert.Equal(26.0 - 4.5, engine.GetConservativeMu("cand_steady"), precision: 6);
            Assert.Equal(28.0 - 12.0, engine.GetConservativeMu("cand_noisy"), precision: 6);
            Assert.True(engine.GetConservativeMu("cand_steady") > engine.GetConservativeMu("cand_noisy"));
            Assert.Equal(1200.0 + ((21.5 - 20.0) * 30.0), engine.GetConservativeElo("cand_steady", "v0_baseline"), precision: 6);
        }

        [Fact]
        public void PromotionGate_EnforcesEvalOnlyStrictCpuZeroDqAndConservativeLiftMargin()
        {
            string tempDir = CreateTempDir();
            try
            {
                var store = new LeagueStore(tempDir);
                var roster = store.Initialize();
                Assert.Equal(9, roster.Champions.Count);

                var incumbent = roster.Champions["utility__kite_sniper"];
                string candCfg = BrainArchitectureRegistry.SerializeConfig(new UtilityStrategyConfig
                {
                    StrategyId = BotStrategyId.KiteSniper,
                    PreferredRangeRatio = 0.84f
                });
                var cand = new BotCandidateSpec(
                    BotId: "utility__kite_sniper__h01",
                    ArchitectureId: BrainArchitectureId.Utility,
                    StrategyId: BotStrategyId.KiteSniper,
                    ConfigJson: candCfg,
                    ParentChampionId: incumbent.BotId,
                    Hypothesis: "Higher kite standoff reduces damage taken",
                    AuthorAgent: "test_agent");

                static BenchmarkRunResult MakeSyntheticRun(
                    string candId, double candMu, double candSigma, int candMatches, bool candDq,
                    string incId, double incMu, double incSigma)
                {
                    var meta = new BenchmarkRunMetadata("eval", "ffa", "both", false, 2, 320f, 4, 10.0, 1.0, 0.25, true, "20261207_000000");
                    var entries = new[]
                    {
                        new LeaderboardEntry(1, candId, 1350.0, 100.0, candMu, candSigma, candMatches, candMatches * 3, 25, 60, 2.5, 1.0, 400, 2.0, 200, 0.02, 0.05, "desert:1#0", candDq ? "DQ:CPU>0.25ms" : "OK", candDq, ConservativeScore: candMu - 3.0 * candSigma),
                        new LeaderboardEntry(2, incId, 1250.0, 100.0, incMu, incSigma, 32, 96, 15, 45, 3.5, 0.7, 300, 1.5, 180, 0.02, 0.05, "desert:2#0", "OK", false, ConservativeScore: incMu - 3.0 * incSigma)
                    };
                    return new BenchmarkRunResult(meta, entries, Array.Empty<MatchFixtureResult>(), Array.Empty<string>(), null);
                }

                // 1. Refuses promotion on Dev even with huge lead
                var dominantRun = MakeSyntheticRun(cand.BotId, 32.0, 1.5, 32, false, incumbent.BotId, 24.0, 1.5);
                var devVerdict = PromotionGate.Evaluate(cand, incumbent, dominantRun, BenchmarkSuite.Dev, strictCpu: true);
                Assert.False(devVerdict.Promoted);
                Assert.Contains("Eval", devVerdict.Reason, StringComparison.OrdinalIgnoreCase);

                // 2. Refuses promotion on Quick
                var quickVerdict = PromotionGate.Evaluate(cand, incumbent, dominantRun, BenchmarkSuite.Quick, strictCpu: true);
                Assert.False(quickVerdict.Promoted);

                // 3. Refuses when StrictCpu is false
                var noStrictVerdict = PromotionGate.Evaluate(cand, incumbent, dominantRun, BenchmarkSuite.Eval, strictCpu: false);
                Assert.False(noStrictVerdict.Promoted);

                // 4. Refuses when candidate is CPU-disqualified
                var dqRun = MakeSyntheticRun(cand.BotId, 32.0, 1.5, 32, true, incumbent.BotId, 24.0, 1.5);
                var dqVerdict = PromotionGate.Evaluate(cand, incumbent, dqRun, BenchmarkSuite.Eval, strictCpu: true);
                Assert.False(dqVerdict.Promoted);
                Assert.True(dqVerdict.Disqualified);

                // 5. Refuses when Cand.Mu > Inc.Mu BUT Cand(Mu - 3*Sigma) - Inc(Mu - 3*Sigma) < MinLift
                // Cand: 28 - 3*3.0 = 19.0; Inc: 25 - 3*1.8 = 19.6 (lift = -0.6 < 0.5)
                var noisyRun = MakeSyntheticRun(cand.BotId, 28.0, 3.0, 32, false, incumbent.BotId, 25.0, 1.8);
                var noisyVerdict = PromotionGate.Evaluate(cand, incumbent, noisyRun, BenchmarkSuite.Eval, strictCpu: true, minLift: 0.5);
                Assert.False(noisyVerdict.Promoted);

                // 6. Admits promotion on Eval when Cand(u-3s) >= Inc(u-3s) + MinLift and archives incumbent in LeagueStore
                bool promoted = store.TryPromote(cand, dominantRun, BenchmarkSuite.Eval, strictCpu: true, minLift: 0.5, evalRunId: "eval_run_001", out var passVerdict);
                Assert.True(promoted);
                Assert.True(passVerdict.Promoted);

                var updated = store.LoadRoster();
                var slot = updated.Champions["utility__kite_sniper"];
                Assert.Equal("utility__kite_sniper__h01", slot.BotId);
                Assert.Single(slot.History);
                Assert.Equal("utility__kite_sniper", slot.History[0].BotId);

                var hyps = store.ReadHypotheses();
                Assert.Single(hyps);
                Assert.Equal("EvalPromoted", hyps[0].Status);
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        [Fact]
        public void LeagueStore_RejectsIncompatibleCandidateJsonAndHandlesConcurrentAppends()
        {
            string tempDir = CreateTempDir();
            try
            {
                var store = new LeagueStore(tempDir);
                store.Initialize();

                // Incompatible candidate JSON must fail loudly
                string badPath = Path.Combine(tempDir, "bad_cand.json");
                File.WriteAllText(badPath, """
                {
                  "botId": "goap__kite_illegal",
                  "architectureId": "goap",
                  "strategyId": "kite_sniper",
                  "config": { "strategyId": "kite_sniper" }
                }
                """);
                Assert.Throws<IncompatibleStrategyException>(() => LeagueStore.LoadCandidateFile(badPath));

                // Concurrent hypothesis appends under OS file lock must not lose or corrupt lines
                Parallel.For(0, 16, i =>
                {
                    store.AppendHypothesis(new HypothesisRecord(
                        HypothesisId: $"hyp_conc_{i:D2}",
                        TimestampUtc: "2026-12-07T00:00:00Z",
                        AuthorAgent: $"agent_{i % 2}",
                        SlotKey: "utility__kite_sniper",
                        CandidateBotId: $"utility__kite_sniper__c{i:D2}",
                        ParentChampionId: "utility__kite_sniper",
                        Hypothesis: "Concurrent lock verification",
                        Status: "DevMeasured"));
                });

                var allHyps = store.ReadHypotheses();
                Assert.Equal(16, allHyps.Count);
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        [Fact]
        public void TelemetryNdjsonExport_CapturesRealCombatMetricsAndRatingTrajectories()
        {
            string tempDir = CreateTempDir();
            try
            {
                string jsonPath = Path.Combine(tempDir, "bench.json");
                string ndjsonPath = Path.Combine(tempDir, "matches.ndjson");

                var run = ArenaBenchRunner.Run(
                    new ArenaBenchOptions
                    {
                        Suite = BenchmarkSuite.Quick,
                        Mode = TournamentMode.Ffa,
                        Map = MapSelection.Desert,
                        WithDrop = false,
                        Mirrors = 1,
                        MaxSeconds = 75f,
                        Threads = 2,
                        WriteJsonArtifact = true,
                        OutputJsonPath = jsonPath,
                        TelemetryNdjsonPath = ndjsonPath
                    },
                    explicitBotIds: new[] { "v0_baseline", "utility__kite_sniper", "goap__flank_ambush", "bt__zone_controller" });

                Assert.True(File.Exists(jsonPath));
                Assert.True(File.Exists(ndjsonPath));

                string[] lines = File.ReadAllLines(ndjsonPath, Encoding.UTF8);
                Assert.Equal(run.Fixtures.Count * 12, lines.Length);

                var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var parsed = lines.Select(l => JsonSerializer.Deserialize<MatchSlotTelemetryRow>(l, opts)!).ToList();

                Assert.True(parsed.Sum(r => r.DamageTaken) > 0f, "Expected non-zero DamageTaken in real combat telemetry");
                Assert.True(parsed.Sum(r => r.DamageDealt) > 0f, "Expected non-zero DamageDealt in real combat telemetry");
                Assert.True(parsed.Sum(r => r.SalvagePickups) > 0, "Expected non-zero SalvagePickups in real combat telemetry");
                Assert.True(parsed.Any(r => r.EngagementHitCount > 0 && r.MeanEngagementRangeM > 1.0), "Expected non-zero MeanEngagementRangeM");
                Assert.Contains(parsed, r => Math.Abs(r.PostMu - r.PreMu) > 1e-6);

                string md = BenchmarkReportWriter.FormatMarkdown(run);
                Assert.Contains("Cons(u-3s)", md);
                Assert.Contains("DmgTaken", md);
                Assert.Contains("Pickups", md);
                Assert.Contains("RingD%", md);
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        [Fact]
        public void BotSourceAuditor_RejectsForbiddenCheatAndIoApis_AllowsPureFogOfWarBot()
        {
            string[] badSnippets =
            {
                "using RustToDust.Core; public class X { MatchState s; }",
                "public class X { void F() { var a = nameof(ArenaSession); } }",
                "using System.Reflection; public class X {}",
                "using System.IO; public class X { void F() { File.ReadAllText(\"a\"); } }",
                "using System.Diagnostics; public class X { void F() { Process.Start(\"cmd\"); } }",
                "using System.Net.Http; public class X { HttpClient c = new(); }",
                "using System.Runtime.InteropServices; public class X { [DllImport(\"kernel32\")] static extern void A(); }",
                "public class X { unsafe void F() { } }"
            };

            foreach (string bad in badSnippets)
            {
                Assert.Throws<BotAuditViolationException>(() => BotSourceAuditor.AuditSourceText(bad));
            }

            string cleanBot = """
            using System;
            using RustToDust.Core;
            using RustToDust.Core.Bots;

            public sealed class CleanProbeBot : IBotBrain
            {
                public string Id => "clean_probe_bot";
                public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { }
                public BotDecision Decide(in BotObservation obs)
                {
                    return new BotDecision(0.5f, 0f, obs.Match.SafeRingCenterX, obs.Match.SafeRingCenterZ, Fire: false);
                }
            }
            """;

            Assert.Empty(BotSourceAuditor.InspectSourceText(cleanBot));
        }

        [Fact]
        public void PublicBenchmarkRunner_CompilesAuditsAndEvaluatesCsSubmissionEndToEnd()
        {
            string tempDir = CreateTempDir();
            try
            {
                string botCsPath = Path.Combine(tempDir, "OneShotSampleBot.cs");
                File.WriteAllText(botCsPath, """
                using System;
                using RustToDust.Core;
                using RustToDust.Core.Bots;

                public sealed class OneShotSampleBot : IBotBrain
                {
                    public string Id => "oneshot_sample_bot";
                    public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { }

                    public BotDecision Decide(in BotObservation obs)
                    {
                        if (obs.Self.InDropPod)
                        {
                            return new BotDecision(0f, 0f, obs.Match.SafeRingCenterX, obs.Match.SafeRingCenterZ, false);
                        }
                        float gx = obs.Match.SafeRingCenterX;
                        float gz = obs.Match.SafeRingCenterZ;
                        float ax = gx;
                        float az = gz;
                        bool fire = false;
                        if (obs.VisibleContenders.Length > 0)
                        {
                            var foe = obs.VisibleContenders[0];
                            ax = foe.AimPosition.X;
                            az = foe.AimPosition.Z;
                            fire = true;
                        }
                        float desiredYaw = MathF.Atan2(gx - obs.Self.Position.X, gz - obs.Self.Position.Z);
                        float err = MatchRules.NormalizeAngle(desiredYaw - obs.Self.Yaw);
                        float steer = -Math.Clamp(err * 1.8f, -1f, 1f);
                        return new BotDecision(0.75f, steer, ax, az, fire);
                    }
                }
                """, new UTF8Encoding(false));

                string outDir = Path.Combine(tempDir, "submit_out");
                var report = PublicBenchmarkRunner.SubmitAndEvaluate(new SubmissionOptions(
                    Track: BenchmarkTrack.OneShot,
                    BrainCsPath: botCsPath,
                    BrainDllPath: null,
                    Suite: BenchmarkSuite.Quick,
                    Map: MapSelection.Desert,
                    Mirrors: 1,
                    MaxSeconds: 40f,
                    Threads: 2,
                    OutputDir: outDir));

                _output.WriteLine($"OneShot submission: rank={report.Rank}/{report.TotalCompetitors}, Elo={report.Elo:F1}, Cons={report.ConservativeScore:F2}, CPU={report.AvgCpuMsPerTick:F5} ms/tick");

                Assert.Equal("oneshot_sample_bot", report.BotId);
                Assert.Equal(BenchmarkTrack.OneShot, report.Track);
                Assert.Equal("cs", report.SourceKind);
                Assert.False(report.Disqualified);
                Assert.True(report.AvgCpuMsPerTick <= 0.25);
                Assert.True(File.Exists(report.JsonPath));
                Assert.True(File.Exists(report.MarkdownPath));
                Assert.True(File.Exists(report.TelemetryNdjsonPath));
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        [Fact]
        public async Task PublicBenchmarkRunner_AuditsAndEvaluatesDllSubmissionEndToEnd()
        {
            string tempDir = CreateTempDir();
            try
            {
                string buildDir = Path.Combine(tempDir, "dll_build");
                Directory.CreateDirectory(buildDir);
                string coreDll = typeof(RustToDust.Core.Bots.IBotBrain).Assembly.Location;
                File.WriteAllText(Path.Combine(buildDir, "DllSampleBot.cs"), """
                using RustToDust.Core;
                using RustToDust.Core.Bots;

                public sealed class DllSampleBot : IBotBrain
                {
                    public string Id => "dll_sample_bot";
                    public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { }
                    public BotDecision Decide(in BotObservation obs) =>
                        new(0.4f, 0f, obs.Match.SafeRingCenterX, obs.Match.SafeRingCenterZ, Fire: false);
                }
                """, new UTF8Encoding(false));

                string csproj = Path.Combine(buildDir, "DllSampleBot.csproj");
                File.WriteAllText(csproj, $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <Nullable>enable</Nullable>
    <AllowUnsafeBlocks>false</AllowUnsafeBlocks>
    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
    <OutputPath>{Path.Combine(buildDir, "out")}\</OutputPath>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include=""RustToDust.Core""><HintPath>{coreDll}</HintPath><Private>false</Private></Reference>
  </ItemGroup>
</Project>", new UTF8Encoding(false));

                using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "dotnet",
                    Arguments = $"build \"{csproj}\" -c Release --nologo -v quiet",
                    WorkingDirectory = buildDir,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                })!;
                var outTask = proc.StandardOutput.ReadToEndAsync();
                var errTask = proc.StandardError.ReadToEndAsync();
                Assert.True(proc.WaitForExit(60_000), "dotnet build timed out");
                string buildOut = await outTask;
                string buildErr = await errTask;
                Assert.True(proc.ExitCode == 0, $"dotnet build failed ({proc.ExitCode}): {buildOut}\n{buildErr}");

                string dllPath = Path.Combine(buildDir, "out", "DllSampleBot.dll");
                Assert.True(File.Exists(dllPath));

                var report = PublicBenchmarkRunner.SubmitAndEvaluate(new SubmissionOptions(
                    Track: BenchmarkTrack.Iterative,
                    BrainCsPath: null,
                    BrainDllPath: dllPath,
                    Suite: BenchmarkSuite.Quick,
                    Map: MapSelection.Desert,
                    Mirrors: 1,
                    MaxSeconds: 25f,
                    Threads: 2,
                    OutputDir: Path.Combine(tempDir, "dll_out")));

                Assert.Equal("dll_sample_bot", report.BotId);
                Assert.Equal(BenchmarkTrack.Iterative, report.Track);
                Assert.Equal("dll", report.SourceKind);
                Assert.False(report.Disqualified);
                Assert.True(File.Exists(report.JsonPath));
                Assert.True(File.Exists(report.MarkdownPath));
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        [Fact]
        public void CliTryParseArgs_AcceptsTelemetryNdjsonAndPreservesValidation()
        {
            Assert.True(Program.TryParseArgs(
                new[] { "--suite", "quick", "--telemetry-ndjson", "out/matches.ndjson", "--no-json" },
                out var opts,
                out bool help,
                out string? err));
            Assert.False(help);
            Assert.Null(err);
            Assert.Equal("out/matches.ndjson", opts.TelemetryNdjsonPath);
            Assert.False(opts.WriteJsonArtifact);
        }

        private static string CreateTempDir()
        {
            string dir = Path.Combine(Path.GetTempPath(), "RustToDustTests", "Cut12b_" + Guid.NewGuid().ToString("N"));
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
                // Best-effort cleanup
            }
        }
    }
}
