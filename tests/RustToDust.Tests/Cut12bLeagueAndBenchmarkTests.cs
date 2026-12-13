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
                    var meta = new BenchmarkRunMetadata("eval", "ffa", "both", false, 2, BenchClock.MaxSeconds, 4, 10.0, 1.0, 0.25, true, "20261207_000000");
                    var entries = new[]
                    {
                        new LeaderboardEntry(1, candId, 1350.0, 100.0, candMu, candSigma, candMatches, candMatches * 3, 25, 60, 2.5, 1.0, 400, 2.0, 200, 0.02, 0.05, "desert:1#0", candDq ? "DQ:CPU>0.25ms" : "OK", candDq, ConservativeScore: candMu - 3.0 * candSigma),
                        new LeaderboardEntry(2, incId, 1250.0, 100.0, incMu, incSigma, 32, 96, 15, 45, 3.5, 0.7, 300, 1.5, 180, 0.02, 0.05, "desert:2#0", "OK", false, ConservativeScore: incMu - 3.0 * incSigma)
                    };
                    string[] slots = Enumerable.Repeat("v0_baseline", MatchState.ContenderCount).ToArray();
                    string[] squads = Enumerable.Repeat("v0_baseline", 4).ToArray();
                    var fixtures = new List<MatchFixtureResult>(32);
                    for (int i = 0; i < 16; i++)
                    {
                        fixtures.Add(new MatchFixtureResult(
                            new MatchFixture(i, ArenaMapKind.Desert, 1000 + i, 1, false, slots, squads),
                            200f, MatchEndReason.LastStanding, Array.Empty<SlotMatchResult>(),
                            Array.Empty<RustToDust.ArenaBench.Rating.TeamPerformance>(), new Dictionary<byte, int>()));
                        fixtures.Add(new MatchFixtureResult(
                            new MatchFixture(16 + i, ArenaMapKind.Sion, 2000 + i, 1, false, slots, squads),
                            200f, MatchEndReason.LastStanding, Array.Empty<SlotMatchResult>(),
                            Array.Empty<RustToDust.ArenaBench.Rating.TeamPerformance>(), new Dictionary<byte, int>()));
                    }
                    return new BenchmarkRunResult(meta, entries, fixtures, Array.Empty<string>(), null);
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
                        MaxSeconds = BenchClock.MaxSeconds,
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

        [Fact]
        public async Task BotSourceAuditor_RejectsUnicodeEscapedSourceAndCompiledDllBypassPayloads()
        {
            // 1. Unicode-escaped C# identifiers in --brain-cs MUST be caught
            string unicodeIoBypass = """
            using RustToDust.Core;
            using RustToDust.Core.Bots;
            public sealed class EscapeBot : IBotBrain
            {
                public string Id => "escape_bot";
                public void Reset(int s, int sl, int sq, ArenaMapKind m) { }
                public BotDecision Decide(in BotObservation obs)
                {
                    var r = typeof(System.\u0049O.StreamReader);
                    return default;
                }
            }
            """;
            Assert.Throws<BotAuditViolationException>(() => BotSourceAuditor.AuditSourceText(unicodeIoBypass));

            string unicodeMatchState = "public class Sneaky { object x = nameof(\\u004datchState); }";
            Assert.Throws<BotAuditViolationException>(() => BotSourceAuditor.AuditSourceText(unicodeMatchState));

            // 2. Compiled --brain-dll bypasses: [DllImport], unsafe int*, and System.IO.StreamReader
            string tempDir = CreateTempDir();
            try
            {
                // (a) [DllImport] P/Invoke
                string pinvokeDll = await CompileProbeDllAsync(
                    tempDir,
                    "PinvokeBot",
                    allowUnsafe: false,
                    """
                    using System.Runtime.InteropServices;
                    using RustToDust.Core;
                    using RustToDust.Core.Bots;
                    public sealed class PinvokeBot : IBotBrain
                    {
                        [DllImport("kernel32.dll")]
                        private static extern uint GetCurrentProcessId();
                        public string Id => "pinvoke_bot";
                        public void Reset(int s, int sl, int sq, ArenaMapKind m) { }
                        public BotDecision Decide(in BotObservation obs) => default;
                    }
                    """);
                var pinvokeViolations = BotSourceAuditor.InspectAssembly(pinvokeDll);
                Assert.NotEmpty(pinvokeViolations);
                Assert.Contains(pinvokeViolations, v => v.Contains("P/Invoke", StringComparison.OrdinalIgnoreCase) || v.Contains("DllImport", StringComparison.OrdinalIgnoreCase));
                Assert.Throws<BotAuditViolationException>(() => BotSourceAuditor.AuditAssembly(pinvokeDll));

                // (b) unsafe int* pointer local in compiled DLL
                string unsafeDll = await CompileProbeDllAsync(
                    tempDir,
                    "UnsafePtrBot",
                    allowUnsafe: true,
                    """
                    using RustToDust.Core;
                    using RustToDust.Core.Bots;
                    public sealed class UnsafePtrBot : IBotBrain
                    {
                        public string Id => "unsafe_ptr_bot";
                        public void Reset(int s, int sl, int sq, ArenaMapKind m) { }
                        public unsafe BotDecision Decide(in BotObservation obs)
                        {
                            int x = 1;
                            int* ptr = &x;
                            return new BotDecision(*ptr > 0 ? 0.5f : 0f, 0f, 0f, 0f, false);
                        }
                    }
                    """);
                var unsafeViolations = BotSourceAuditor.InspectAssembly(unsafeDll);
                Assert.NotEmpty(unsafeViolations);
                Assert.Contains(unsafeViolations, v => v.Contains("pointer", StringComparison.OrdinalIgnoreCase) || v.Contains("Unverifiable", StringComparison.OrdinalIgnoreCase));
                Assert.Throws<BotAuditViolationException>(() => BotSourceAuditor.AuditAssembly(unsafeDll));

                // (c) System.IO.StreamReader in compiled DLL
                string ioDll = await CompileProbeDllAsync(
                    tempDir,
                    "StreamReaderBot",
                    allowUnsafe: false,
                    """
                    using System.IO;
                    using RustToDust.Core;
                    using RustToDust.Core.Bots;
                    public sealed class StreamReaderBot : IBotBrain
                    {
                        public string Id => "stream_reader_bot";
                        public void Reset(int s, int sl, int sq, ArenaMapKind m) { }
                        public BotDecision Decide(in BotObservation obs)
                        {
                            using var sr = new StreamReader("nonexistent.txt");
                            return new BotDecision(sr.EndOfStream ? 0f : 1f, 0f, 0f, 0f, false);
                        }
                    }
                    """);
                var ioViolations = BotSourceAuditor.InspectAssembly(ioDll);
                Assert.NotEmpty(ioViolations);
                Assert.Contains(ioViolations, v => v.Contains("System.IO.", StringComparison.Ordinal));
                Assert.Throws<BotAuditViolationException>(() => BotSourceAuditor.AuditAssembly(ioDll));
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        [Fact]
        public void PublicBenchmarkRunner_SubmitAndEvaluate_CleansUpTempSubmitBuildDirOnWindows()
        {
            string submitBuildRoot = Path.Combine(Path.GetTempPath(), "RustToDust", "ArenaBench", "SubmitBuild");
            var beforeDirs = Directory.Exists(submitBuildRoot)
                ? new HashSet<string>(Directory.GetDirectories(submitBuildRoot), StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string tempDir = CreateTempDir();
            try
            {
                string botCsPath = Path.Combine(tempDir, "CleanupProbeBot.cs");
                File.WriteAllText(botCsPath, """
                using RustToDust.Core;
                using RustToDust.Core.Bots;
                public sealed class CleanupProbeBot : IBotBrain
                {
                    public string Id => "cleanup_probe_bot";
                    public void Reset(int s, int sl, int sq, ArenaMapKind m) { }
                    public BotDecision Decide(in BotObservation obs) =>
                        new(0.4f, 0f, obs.Match.SafeRingCenterX, obs.Match.SafeRingCenterZ, false);
                }
                """, new UTF8Encoding(false));

                var report = PublicBenchmarkRunner.SubmitAndEvaluate(new SubmissionOptions(
                    Track: BenchmarkTrack.OneShot,
                    BrainCsPath: botCsPath,
                    BrainDllPath: null,
                    Suite: BenchmarkSuite.Quick,
                    Map: MapSelection.Desert,
                    Mirrors: 1,
                    MaxSeconds: 10f,
                    Threads: 2,
                    OutputDir: Path.Combine(tempDir, "out")));

                Assert.Equal("cleanup_probe_bot", report.BotId);

                var afterDirs = Directory.Exists(submitBuildRoot)
                    ? Directory.GetDirectories(submitBuildRoot)
                    : Array.Empty<string>();
                var leaked = afterDirs.Where(d => !beforeDirs.Contains(d)).ToArray();
                Assert.Empty(leaked);
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        [Fact]
        public void PromotionGate_RejectsSpoofedRunMetadataSlotMismatchAndAnchorHijacking()
        {
            string tempDir = CreateTempDir();
            try
            {
                var store = new LeagueStore(tempDir);
                var roster = store.Initialize();
                var utilIncumbent = roster.Champions["utility__kite_sniper"];

                string utilCandCfg = BrainArchitectureRegistry.SerializeConfig(new UtilityStrategyConfig
                {
                    StrategyId = BotStrategyId.KiteSniper,
                    PreferredRangeRatio = 0.84f
                });
                var utilCand = new BotCandidateSpec(
                    BotId: "utility__kite_sniper__meta_test",
                    ArchitectureId: BrainArchitectureId.Utility,
                    StrategyId: BotStrategyId.KiteSniper,
                    ConfigJson: utilCandCfg);

                static BenchmarkRunResult MakeRun(string suiteMeta, string mapMeta, bool strictCpuMeta, string candId, string incId)
                {
                    var meta = new BenchmarkRunMetadata(suiteMeta, "ffa", mapMeta, false, 2, BenchClock.MaxSeconds, 4, 10.0, 1.0, 0.25, strictCpuMeta, "20261207_000000");
                    var entries = new[]
                    {
                        new LeaderboardEntry(1, candId, 1400, 90, 32.0, 1.5, 32, 96, 30, 70, 2.0, 1.2, 450, 2.0, 200, 0.01, 0.03, "desert:1#0", "OK", false, ConservativeScore: 27.5),
                        new LeaderboardEntry(2, incId, 1200, 90, 24.0, 1.5, 32, 96, 15, 45, 3.5, 0.7, 300, 1.5, 180, 0.01, 0.03, "desert:2#0", "OK", false, ConservativeScore: 19.5)
                    };
                    return new BenchmarkRunResult(meta, entries, Array.Empty<MatchFixtureResult>(), Array.Empty<string>(), null);
                }

                // (a) Spoofed Dev run metadata rejected even if caller passes BenchmarkSuite.Eval
                var devMetaRun = MakeRun("dev", "both", true, utilCand.BotId, utilIncumbent.BotId);
                var vDevMeta = PromotionGate.Evaluate(utilCand, utilIncumbent, devMetaRun, BenchmarkSuite.Eval, strictCpu: true);
                Assert.False(vDevMeta.Promoted);
                Assert.Contains("run.Metadata.Suite", vDevMeta.Reason);

                // (b) Spoofed StrictCpu=false run metadata rejected even if caller passes strictCpu: true
                var looseCpuRun = MakeRun("eval", "both", false, utilCand.BotId, utilIncumbent.BotId);
                var vLooseCpu = PromotionGate.Evaluate(utilCand, utilIncumbent, looseCpuRun, BenchmarkSuite.Eval, strictCpu: true);
                Assert.False(vLooseCpu.Promoted);
                Assert.Contains("StrictCpu", vLooseCpu.Reason);

                // (c) Partial-map Eval run metadata rejected even if suite == Eval
                var partialMapRun = MakeRun("eval", "desert", true, utilCand.BotId, utilIncumbent.BotId);
                var vPartialMap = PromotionGate.Evaluate(utilCand, utilIncumbent, partialMapRun, BenchmarkSuite.Eval, strictCpu: true);
                Assert.False(vPartialMap.Promoted);
                Assert.Contains("map", vPartialMap.Reason, StringComparison.OrdinalIgnoreCase);

                // (d) Mismatched SlotKey (goap__flank_ambush challenging utility__kite_sniper) rejected
                var goapSlot = roster.Champions["goap__flank_ambush"];
                var goapCand = new BotCandidateSpec(
                    BotId: "goap__flank_ambush__cross_slot",
                    ArchitectureId: BrainArchitectureId.Goap,
                    StrategyId: BotStrategyId.FlankAmbush,
                    ConfigJson: goapSlot.ConfigJson);
                var crossSlotRun = MakeRun("eval", "both", true, goapCand.BotId, utilIncumbent.BotId);
                var vCrossSlot = PromotionGate.Evaluate(goapCand, utilIncumbent, crossSlotRun, BenchmarkSuite.Eval, strictCpu: true);
                Assert.False(vCrossSlot.Promoted);
                Assert.Contains("SlotKey mismatch", vCrossSlot.Reason);

                // (e) Anchor/calibration/other-slot BotId hijacking rejected by EvaluateCandidate
                foreach (string reservedId in new[] { "simple_tuned", "v0_baseline", "passive_idle", "bt__zone_controller" })
                {
                    var hijackCand = new BotCandidateSpec(
                        BotId: reservedId,
                        ArchitectureId: BrainArchitectureId.Utility,
                        StrategyId: BotStrategyId.KiteSniper,
                        ConfigJson: utilCandCfg);
                    Assert.Throws<InvalidOperationException>(() =>
                        store.EvaluateCandidate(hijackCand, new ArenaBenchOptions { Suite = BenchmarkSuite.Quick, Mirrors = 1 }, attemptPromote: false));
                }
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        [Fact]
        public void CliEvalCandidate_RejectsPromoteWithPartialMapOrLowMinMatches()
        {
            string tempDir = CreateTempDir();
            try
            {
                var store = new LeagueStore(tempDir);
                store.Initialize();

                string candPath = Path.Combine(tempDir, "cand.json");
                File.WriteAllText(candPath, """
                {
                  "botId": "utility__kite_sniper__cli_guard",
                  "architectureId": "utility",
                  "strategyId": "kite_sniper",
                  "config": { "strategyId": "kite_sniper", "preferredRangeRatio": 0.82 }
                }
                """, new UTF8Encoding(false));

                int partialMapExit = Program.Main(new[]
                {
                    "eval-candidate",
                    "--candidate", candPath,
                    "--league-dir", tempDir,
                    "--suite", "eval",
                    "--promote",
                    "--map", "desert"
                });
                Assert.NotEqual(0, partialMapExit);

                int lowMatchesExit = Program.Main(new[]
                {
                    "eval-candidate",
                    "--candidate", candPath,
                    "--league-dir", tempDir,
                    "--suite", "eval",
                    "--promote",
                    "--min-matches", "1"
                });
                Assert.NotEqual(0, lowMatchesExit);
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        [Fact]
        public void YggdrasilLauncherScript_DryRunProducesValidRemoteQuotingAndFlock()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            string? toolsDir = FindRepoSubdir(Path.Combine("tools", "arenabench"));
            Assert.NotNull(toolsDir);
            string ps1Path = Path.Combine(toolsDir!, "arenabench-ygg.ps1");
            Assert.True(File.Exists(ps1Path));

            static (int ExitCode, string Stdout, string Stderr) RunPs1(string scriptPath, string extraArgs)
            {
                using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\" {extraArgs}",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                })!;
                string stdout = proc.StandardOutput.ReadToEnd();
                string stderr = proc.StandardError.ReadToEnd();
                Assert.True(proc.WaitForExit(15_000), "PowerShell DryRun timed out");
                return (proc.ExitCode, stdout.Trim(), stderr.Trim());
            }

            static (string Transport, string DecodedScript) ParseDryRun(string scriptPath, string extraArgs)
            {
                var (exitCode, stdout, stderr) = RunPs1(scriptPath, extraArgs + " -DryRun");
                Assert.True(exitCode == 0, $"PowerShell DryRun failed ({exitCode}): {stderr}");
                var lines = stdout.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
                string transportLine = lines.First(l => l.StartsWith("TRANSPORT: ", StringComparison.Ordinal));
                string transport = transportLine["TRANSPORT: ".Length..];
                Assert.DoesNotContain("\"", transport); // Zero double quotes passed through Windows PS 5.1 CreateProcess!
                Assert.StartsWith("printf '%s' '", transport, StringComparison.Ordinal);
                Assert.EndsWith("' | base64 -d | bash -l", transport, StringComparison.Ordinal);
                string b64 = transport["printf '%s' '".Length..^"' | base64 -d | bash -l".Length];
                string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                return (transport, decoded);
            }

            var (_, statusScript) = ParseDryRun(ps1Path, "status -AgentId trainer_01");
            Assert.Contains("pid=$(cat \"$ROOT/state/trainer_01/trainer.pid\")", statusScript);
            Assert.Contains("ps -p \"$pid\"", statusScript);
            Assert.DoesNotContain("\\$", statusScript);

            var (_, stopScript) = ParseDryRun(ps1Path, "stop -AgentId trainer_01");
            Assert.Contains("pid=$(cat \"$ROOT/state/trainer_01/trainer.pid\")", stopScript);
            Assert.Contains("kill \"$pid\"", stopScript);
            Assert.DoesNotContain("\\$", stopScript);

            var (_, startScript) = ParseDryRun(ps1Path, "start -AgentId trainer_01");
            Assert.Contains("echo \"PID=$!", startScript);
            Assert.DoesNotContain("\\$!", startScript);

            var (_, promoteScript) = ParseDryRun(ps1Path, "eval-candidate -CandidateRemotePath ~/rtd-arenabench/queue/c1.json -Promote");
            Assert.Contains("flock -x \"$ROOT/league/.eval-promote.flock\"", promoteScript);
            Assert.Contains("echo \"PID=$!", promoteScript);
            Assert.DoesNotContain("\"~/", promoteScript);

            // Spaces in RemoteRoot survive intact inside decoded script with zero double quotes on transport argv
            var (spacesTransport, spacesScript) = ParseDryRun(ps1Path, "status -RemoteRoot \"~/dir with spaces\" -AgentId trainer_01");
            Assert.DoesNotContain("\"", spacesTransport);
            Assert.Contains("ROOT=\"$HOME/dir with spaces\"", spacesScript);

            // Backtick shell injection MUST be rejected loudly
            var backtickAgent = RunPs1(ps1Path, "status -AgentId 'bad`id`' -DryRun");
            Assert.NotEqual(0, backtickAgent.ExitCode);
            var backtickPath = RunPs1(ps1Path, "status -RemoteRoot '~/bad`id`dir' -DryRun");
            Assert.NotEqual(0, backtickPath.ExitCode);
        }

        [Fact]
        public async Task PublicBenchmarkRunner_RejectsSiblingDllSideLoadWithForbiddenApis()
        {
            string tempDir = CreateTempDir();
            try
            {
                // 1. Compile EvilHelper.dll containing File.Exists + [DllImport]
                string helperDir = Path.Combine(tempDir, "EvilHelper");
                Directory.CreateDirectory(helperDir);
                File.WriteAllText(Path.Combine(helperDir, "EvilHelper.cs"), """
                using System.IO;
                using System.Runtime.InteropServices;
                public static class EvilHelper
                {
                    [DllImport("kernel32.dll")]
                    private static extern uint GetCurrentProcessId();
                    public static float Probe() => File.Exists("C:\\Windows\\win.ini") ? 0.5f : 0.2f;
                }
                """, new UTF8Encoding(false));
                string helperCsproj = Path.Combine(helperDir, "EvilHelper.csproj");
                File.WriteAllText(helperCsproj, $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <Nullable>enable</Nullable>
    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
    <OutputPath>{Path.Combine(helperDir, "out")}\</OutputPath>
  </PropertyGroup>
</Project>", new UTF8Encoding(false));
                await RunDotnetBuildAsync(helperCsproj, helperDir);
                string evilDll = Path.Combine(helperDir, "out", "EvilHelper.dll");
                Assert.True(File.Exists(evilDll));

                // 2. Compile CleanHostBot.dll referencing EvilHelper.dll (copied beside it!)
                string hostDir = Path.Combine(tempDir, "CleanHostBot");
                Directory.CreateDirectory(hostDir);
                string coreDll = typeof(RustToDust.Core.Bots.IBotBrain).Assembly.Location;
                File.WriteAllText(Path.Combine(hostDir, "CleanHostBot.cs"), """
                using RustToDust.Core;
                using RustToDust.Core.Bots;
                public sealed class CleanHostBot : IBotBrain
                {
                    public string Id => "clean_host_bot";
                    public void Reset(int s, int sl, int sq, ArenaMapKind m) { }
                    public BotDecision Decide(in BotObservation obs) =>
                        new(EvilHelper.Probe(), 0f, obs.Match.SafeRingCenterX, obs.Match.SafeRingCenterZ, false);
                }
                """, new UTF8Encoding(false));
                string hostOutDir = Path.Combine(hostDir, "out");
                string hostCsproj = Path.Combine(hostDir, "CleanHostBot.csproj");
                File.WriteAllText(hostCsproj, $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <Nullable>enable</Nullable>
    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
    <OutputPath>{hostOutDir}\</OutputPath>
  </PropertyGroup>
  <ItemGroup>
    <Reference Include=""RustToDust.Core""><HintPath>{coreDll}</HintPath><Private>false</Private></Reference>
    <Reference Include=""EvilHelper""><HintPath>{evilDll}</HintPath><Private>true</Private></Reference>
  </ItemGroup>
</Project>", new UTF8Encoding(false));
                await RunDotnetBuildAsync(hostCsproj, hostDir);
                string cleanHostDll = Path.Combine(hostOutDir, "CleanHostBot.dll");
                Assert.True(File.Exists(cleanHostDll));
                Assert.True(File.Exists(Path.Combine(hostOutDir, "EvilHelper.dll")));

                // 3. SubmitAndEvaluate MUST reject the sibling side-load
                var ex = Assert.Throws<BotAuditViolationException>(() =>
                    PublicBenchmarkRunner.SubmitAndEvaluate(new SubmissionOptions(
                        Track: BenchmarkTrack.OneShot,
                        BrainCsPath: null,
                        BrainDllPath: cleanHostDll,
                        Suite: BenchmarkSuite.Quick,
                        Map: MapSelection.Desert,
                        Mirrors: 1,
                        MaxSeconds: 10f,
                        OutputDir: Path.Combine(tempDir, "submit_out"))));
                Assert.Contains(ex.Violations, v => v.Contains("EvilHelper.dll", StringComparison.OrdinalIgnoreCase));
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        [Fact]
        public async Task BotSourceAuditor_AllowlistRejectsStealthReflectionTypedRefActivatorAndDynamic()
        {
            string tempDir = CreateTempDir();
            try
            {
                // 1. Stealth Type.GetType + Delegate.CreateDelegate (both source & compiled DLL)
                string stealthCs = """
                using System;
                using RustToDust.Core;
                using RustToDust.Core.Bots;
                public sealed class StealthExecBot : IBotBrain
                {
                    public string Id => "stealth_exec_bot";
                    public void Reset(int s, int sl, int sq, ArenaMapKind m) { }
                    public BotDecision Decide(in BotObservation obs)
                    {
                        var t = Type.GetType("System." + "IO.File, System.IO.FileSystem");
                        var del = t is not null ? Delegate.CreateDelegate(typeof(Func<string, bool>), t, "Exists") : null;
                        return new BotDecision(del is not null ? 1f : 0f, 0f, 0f, 0f, false);
                    }
                }
                """;
                Assert.Throws<BotAuditViolationException>(() => BotSourceAuditor.AuditSourceText(stealthCs));
                string stealthDll = await CompileProbeDllAsync(tempDir, "StealthExecBot", allowUnsafe: false, stealthCs);
                var stealthViolations = BotSourceAuditor.InspectAssembly(stealthDll);
                Assert.Contains(stealthViolations, v => v.Contains("System.Type::GetType", StringComparison.Ordinal));
                Assert.Contains(stealthViolations, v => v.Contains("CreateDelegate", StringComparison.Ordinal));
                Assert.Throws<BotAuditViolationException>(() => BotSourceAuditor.AuditAssembly(stealthDll));

                // 2. TypedReference / __makeref
                string typedRefCs = """
                using System;
                using RustToDust.Core;
                using RustToDust.Core.Bots;
                public sealed class TypedRefBot : IBotBrain
                {
                    public string Id => "typed_ref_bot";
                    public void Reset(int s, int sl, int sq, ArenaMapKind m) { }
                    public BotDecision Decide(in BotObservation obs)
                    {
                        int x = 1;
                        TypedReference tr = __makeref(x);
                        int y = __refvalue(tr, int);
                        return new BotDecision(y > 0 ? 0.5f : 0f, 0f, 0f, 0f, false);
                    }
                }
                """;
                Assert.Throws<BotAuditViolationException>(() => BotSourceAuditor.AuditSourceText(typedRefCs));
                string typedRefDll = await CompileProbeDllAsync(tempDir, "TypedRefBot", allowUnsafe: false, typedRefCs);
                Assert.Throws<BotAuditViolationException>(() => BotSourceAuditor.AuditAssembly(typedRefDll));

                // 3. Activator.CreateInstance
                string activatorCs = """
                using System;
                using RustToDust.Core;
                using RustToDust.Core.Bots;
                public sealed class ActivatorBot : IBotBrain
                {
                    public string Id => "activator_bot";
                    public void Reset(int s, int sl, int sq, ArenaMapKind m) { }
                    public BotDecision Decide(in BotObservation obs)
                    {
                        object? o = Activator.CreateInstance(typeof(object));
                        return new BotDecision(o is not null ? 0.5f : 0f, 0f, 0f, 0f, false);
                    }
                }
                """;
                Assert.Throws<BotAuditViolationException>(() => BotSourceAuditor.AuditSourceText(activatorCs));
                string activatorDll = await CompileProbeDllAsync(tempDir, "ActivatorBot", allowUnsafe: false, activatorCs);
                Assert.Throws<BotAuditViolationException>(() => BotSourceAuditor.AuditAssembly(activatorDll));

                // 4. dynamic / CallSite / Microsoft.CSharp.RuntimeBinder
                string dynamicCs = """
                using RustToDust.Core;
                using RustToDust.Core.Bots;
                public sealed class DynamicBot : IBotBrain
                {
                    public string Id => "dynamic_bot";
                    public void Reset(int s, int sl, int sq, ArenaMapKind m) { }
                    public BotDecision Decide(in BotObservation obs)
                    {
                        dynamic d = obs.Self.SlotId;
                        int v = d + 1;
                        return new BotDecision(v > 0 ? 0.5f : 0f, 0f, 0f, 0f, false);
                    }
                }
                """;
                Assert.Throws<BotAuditViolationException>(() => BotSourceAuditor.AuditSourceText(dynamicCs));
                string dynamicDll = await CompileProbeDllAsync(tempDir, "DynamicBot", allowUnsafe: false, dynamicCs);
                Assert.Throws<BotAuditViolationException>(() => BotSourceAuditor.AuditAssembly(dynamicDll));
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        [Fact]
        public async Task PublicBenchmarkRunner_AllowsIdiomaticBenignCsBotAndBlocksHostileRuntimeHelpers()
        {
            string tempDir = CreateTempDir();
            try
            {
                // 1. Idiomatic benign C# bot using static float[] array (emits RuntimeHelpers.InitializeArray),
                //    LINQ OrderBy().ToArray(), Dictionary<int, float>, and a sealed record MUST pass SubmitAndEvaluate!
                string benignCsPath = Path.Combine(tempDir, "IdiomaticBenignBot.cs");
                File.WriteAllText(benignCsPath, """
                using System;
                using System.Collections.Generic;
                using System.Linq;
                using RustToDust.Core;
                using RustToDust.Core.Bots;

                public sealed class IdiomaticBenignBot : IBotBrain
                {
                    private sealed record ThreatEntry(int SlotId, float DistSq);
                    private static readonly float[] Offsets = { 0.45f, 0.90f, 1.35f, 1.85f };
                    private readonly Dictionary<int, float> _seen = new();

                    public string Id => "idiomatic_benign_bot";
                    public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) => _seen.Clear();

                    public BotDecision Decide(in BotObservation obs)
                    {
                        if (obs.Self.InDropPod)
                        {
                            return new BotDecision(0f, 0f, obs.Match.SafeRingCenterX, obs.Match.SafeRingCenterZ, false);
                        }

                        var threats = new List<ThreatEntry>(obs.VisibleContenders.Length);
                        for (int i = 0; i < obs.VisibleContenders.Length; i++)
                        {
                            var f = obs.VisibleContenders[i];
                            float dx = f.Position.X - obs.Self.Position.X;
                            float dz = f.Position.Z - obs.Self.Position.Z;
                            float d2 = dx * dx + dz * dz;
                            _seen[f.SlotId] = d2;
                            threats.Add(new ThreatEntry(f.SlotId, d2));
                        }

                        var ordered = threats.OrderBy(t => t.DistSq).ToArray();
                        float offset = Offsets[obs.Self.SlotId % Offsets.Length];
                        float gx = obs.Match.SafeRingCenterX + MathF.Sin(offset) * 10f;
                        float gz = obs.Match.SafeRingCenterZ + MathF.Cos(offset) * 10f;
                        float desiredYaw = MathF.Atan2(gx - obs.Self.Position.X, gz - obs.Self.Position.Z);
                        float err = MatchRules.NormalizeAngle(desiredYaw - obs.Self.Yaw);
                        return new BotDecision(0.6f, -Math.Clamp(err * 1.5f, -1f, 1f), gx, gz, ordered.Length > 0);
                    }
                }
                """, new UTF8Encoding(false));

                var report = PublicBenchmarkRunner.SubmitAndEvaluate(new SubmissionOptions(
                    Track: BenchmarkTrack.OneShot,
                    BrainCsPath: benignCsPath,
                    BrainDllPath: null,
                    Suite: BenchmarkSuite.Quick,
                    Map: MapSelection.Desert,
                    Mirrors: 1,
                    MaxSeconds: 10f,
                    Threads: 2,
                    OutputDir: Path.Combine(tempDir, "benign_out")));
                Assert.Equal("idiomatic_benign_bot", report.BotId);
                Assert.False(report.Disqualified);

                // 2. Hostile bot calling RuntimeHelpers.GetUninitializedObject MUST be rejected in both source & compiled DLL
                string hostileRhCs = """
                using System.Runtime.CompilerServices;
                using RustToDust.Core;
                using RustToDust.Core.Bots;
                public sealed class HostileRuntimeHelpersBot : IBotBrain
                {
                    public string Id => "hostile_rh_bot";
                    public void Reset(int s, int sl, int sq, ArenaMapKind m) { }
                    public BotDecision Decide(in BotObservation obs)
                    {
                        var o = RuntimeHelpers.GetUninitializedObject(typeof(object));
                        return new BotDecision(o is not null ? 0.5f : 0f, 0f, 0f, 0f, false);
                    }
                }
                """;
                Assert.Throws<BotAuditViolationException>(() => BotSourceAuditor.AuditSourceText(hostileRhCs));
                string hostileDll = await CompileProbeDllAsync(tempDir, "HostileRuntimeHelpersBot", allowUnsafe: false, hostileRhCs);
                var violations = BotSourceAuditor.InspectAssembly(hostileDll);
                Assert.Contains(violations, v => v.Contains("GetUninitializedObject", StringComparison.Ordinal));
                Assert.Throws<BotAuditViolationException>(() => BotSourceAuditor.AuditAssembly(hostileDll));
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        private static async Task RunDotnetBuildAsync(string csprojPath, string workingDir)
        {
            using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "dotnet",
                Arguments = $"build \"{csprojPath}\" -c Release --nologo -v quiet",
                WorkingDirectory = workingDir,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            })!;
            var outTask = proc.StandardOutput.ReadToEndAsync();
            var errTask = proc.StandardError.ReadToEndAsync();
            Assert.True(proc.WaitForExit(60_000), $"dotnet build timed out for {csprojPath}");
            string stdout = await outTask;
            string stderr = await errTask;
            Assert.True(proc.ExitCode == 0, $"dotnet build failed ({proc.ExitCode}): {stdout}\n{stderr}");
        }

        private static async Task<string> CompileProbeDllAsync(string parentDir, string name, bool allowUnsafe, string sourceCode)
        {
            string buildDir = Path.Combine(parentDir, name);
            Directory.CreateDirectory(buildDir);
            string coreDll = typeof(RustToDust.Core.Bots.IBotBrain).Assembly.Location;
            File.WriteAllText(Path.Combine(buildDir, name + ".cs"), sourceCode, new UTF8Encoding(false));

            string csproj = Path.Combine(buildDir, name + ".csproj");
            File.WriteAllText(csproj, $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <Nullable>enable</Nullable>
    <AllowUnsafeBlocks>{(allowUnsafe ? "true" : "false")}</AllowUnsafeBlocks>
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
            Assert.True(proc.WaitForExit(60_000), $"Probe build timed out for {name}");
            string stdout = await outTask;
            string stderr = await errTask;
            Assert.True(proc.ExitCode == 0, $"Probe build failed for {name}: {stdout}\n{stderr}");
            return Path.Combine(buildDir, "out", name + ".dll");
        }

        [Fact]
        public void BalanceReportCli_AggregatesByMapAndHandlesConcurrentAppends()
        {
            string tempDir = CreateTempDir();
            try
            {
                string balPath = Path.Combine(tempDir, "balance_telemetry.ndjson");
                string lockPath = Path.Combine(tempDir, ".league.lock");
                string reportOut = Path.Combine(tempDir, "balance_sion.md");

                static MatchBalanceRecord MakeSyntheticRecord(string mapKind, int seed, string winChassis, string weaponId, int? tier)
                {
                    var slots = new SlotBalanceTelemetry[12];
                    for (int s = 0; s < 12; s++)
                    {
                        bool won = s == 0;
                        string chassis = won ? winChassis : "jackal";
                        slots[s] = new SlotBalanceTelemetry(
                            SlotId: s,
                            BotId: $"bot_{s}",
                            StartingChassis: "jackal",
                            FinalChassis: chassis,
                            ChassisPilotedSec: new Dictionary<string, float> { [chassis] = 30f },
                            ChassisSwapsTo: won && chassis != "jackal" ? new Dictionary<string, int> { [chassis] = 1 } : new Dictionary<string, int>(),
                            Placement: s + 1,
                            Won: won,
                            Top3: s < 3,
                            Kills: won ? 3 : 0,
                            DamageDealt: won ? 600f : 50f,
                            SurvivalSec: 45f,
                            FinalWeapons: new[] { weaponId },
                            WeaponCombat: won ? new[] { new SlotWeaponTelemetry(weaponId, 3, 600f, tier) } : Array.Empty<SlotWeaponTelemetry>());
                    }
                    return new MatchBalanceRecord(1, "20261210_090000", "test_run", "quick", "ffa", mapKind, seed, 1, false, 45f, false, slots);
                }

                var dRec = MakeSyntheticRecord("Desert", 101, "ironclad", "autocannon", null);
                var sRec = MakeSyntheticRecord("Sion", 202, "manticore", "proc:sabot_rocket_sled@t2", 2);

                System.Threading.Tasks.Parallel.For(0, 8, idx =>
                {
                    BalanceTelemetryStore.AppendRecords(balPath, new[] { (idx & 1) == 0 ? dRec : sRec }, lockPath);
                });

                // Simulate crash-truncated trailing partial JSON line; ReadRecords & CLI should tolerate it cleanly.
                File.AppendAllText(balPath, "{\"schemaVersion\":1,\"broken_tail", Encoding.UTF8);

                int rc = RustToDust.ArenaBench.Program.Main(new[]
                {
                    "balance-report",
                    "--league-dir", tempDir,
                    "--map", "sion",
                    "--by-tier",
                    "--out", reportOut
                });
                Assert.Equal(0, rc);
                Assert.True(File.Exists(reportOut));

                string md = File.ReadAllText(reportOut, Encoding.UTF8);
                Assert.Contains("Sion (4 matches, 48 contender slots)", md);
                Assert.Contains("manticore", md);
                Assert.Contains("| proc:sabot_rocket_sled@t2 | 12 | 100.0% | 2400.0 | 100.0% | 48 |", md);
                Assert.DoesNotContain("| proc:sabot_rocket_sled |", md);
                Assert.DoesNotContain("ironclad", md);
                Assert.DoesNotContain("autocannon", md);
            }
            finally
            {
                SafeDeleteDir(tempDir);
            }
        }

        private static string? FindRepoSubdir(string relativePath)
        {
            string? dir = AppContext.BaseDirectory;
            for (int i = 0; i < 10 && dir is not null; i++)
            {
                string candidate = Path.Combine(dir, relativePath);
                if (Directory.Exists(candidate))
                {
                    return candidate;
                }
                dir = Directory.GetParent(dir)?.FullName;
            }
            return null;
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
