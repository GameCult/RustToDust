using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using RustToDust.ArenaBench.Evolution;
using RustToDust.ArenaBench.League;
using RustToDust.ArenaBench.Submission;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Contracts;

namespace RustToDust.ArenaBench
{
    public static class Program
    {
        public static int Main(string[] args)
        {
            if (args.Length > 0)
            {
                string cmd = args[0].ToLowerInvariant();
                switch (cmd)
                {
                    case "league":
                        return RunLeagueCommand(args[1..]);
                    case "eval-candidate":
                        return RunEvalCandidateCommand(args[1..]);
                    case "submit":
                        return RunSubmitCommand(args[1..]);
                    case "evolve":
                        return RunEvolveCommand(args[1..]);
                    case "championship":
                        return RunChampionshipCommand(args[1..]);
                    case "export-presets":
                        return RunExportPresetsCommand(args[1..]);
                    case "balance-report":
                        return RunBalanceReportCommand(args[1..]);
                    case "map-audit":
                        return MapAuditCommand.Run(args[1..]);
                    case "nav-crossings":
                        return NavCrossingsCommand.Run(args[1..]);
                    case "hamr":
                        return HamrCommand.Run(args[1..]);
                    case "render-batch":
                        return RenderBatchCommand.Run(args[1..]);
                    case "export-rcga-clod-input":
                        return ExportRcgaClodInputCommand.Run(args[1..]);
                }
            }

            if (!TryParseArgs(args, out var options, out bool showHelp, out string? error))
            {
                Console.Error.WriteLine($"Error: {error}");
                PrintUsage();
                return 1;
            }

            if (showHelp)
            {
                PrintUsage();
                return 0;
            }

            try
            {
                if (options.InspectSeed.HasValue)
                {
                    var inspect = ArenaBenchRunner.RunInspect(options);
                    Console.WriteLine(BenchmarkReportWriter.FormatInspectReport(inspect));
                    return 0;
                }

                var result = ArenaBenchRunner.Run(options);
                if (result.Warnings.Count > 0)
                {
                    foreach (string w in result.Warnings)
                    {
                        Console.Error.WriteLine($"[ArenaBench] {w}");
                    }
                }
                Console.WriteLine(BenchmarkReportWriter.FormatMarkdown(result));
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"ArenaBench failed: {ex.Message}");
                return 1;
            }
        }

        private static int RunLeagueCommand(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                Console.WriteLine("Usage: arenabench league <init|status|roster|history> [--league-dir <dir>] [--overwrite]");
                return 0;
            }

            string action = args[0].ToLowerInvariant();
            string leagueDir = Path.Combine(Environment.CurrentDirectory, "league");
            bool overwrite = false;

            for (int i = 1; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--league-dir":
                        if (!TryReadValue(args, ref i, out leagueDir, out string? err))
                        {
                            Console.Error.WriteLine($"Error: {err}");
                            return 1;
                        }
                        break;
                    case "--overwrite":
                        overwrite = true;
                        break;
                    default:
                        Console.Error.WriteLine($"Error: Unknown league argument '{args[i]}'.");
                        return 1;
                }
            }

            try
            {
                var store = new LeagueStore(leagueDir);
                switch (action)
                {
                    case "init":
                    {
                        var roster = store.Initialize(overwrite);
                        Console.WriteLine($"Initialized ArenaBench league at '{store.LeagueDir}' ({roster.Champions.Count} champion slots).");
                        Console.WriteLine(LeagueStore.FormatRosterMarkdown(roster));
                        return 0;
                    }

                    case "status":
                    case "roster":
                    {
                        var roster = store.LoadRoster();
                        Console.WriteLine(LeagueStore.FormatRosterMarkdown(roster));
                        Console.WriteLine("Supported Brain Architectures:");
                        foreach (var arch in BrainArchitectureRegistry.All)
                        {
                            Console.WriteLine($"- `{arch.ArchitectureId}` ({arch.DisplayName}): [{string.Join(", ", arch.SupportedStrategies)}]");
                        }
                        return 0;
                    }

                    case "history":
                    {
                        var hyps = store.ReadHypotheses();
                        Console.WriteLine($"# League Hypothesis History ({hyps.Count} records)");
                        if (hyps.Count == 0)
                        {
                            Console.WriteLine("(none)");
                            return 0;
                        }
                        Console.WriteLine("| Timestamp | Agent | Slot | Candidate | Status | Lift(u-3s) | CandElo | CpuMs | Reason |");
                        Console.WriteLine("|---|---|---|---|---|---:|---:|---:|---|");
                        foreach (var h in hyps)
                        {
                            Console.WriteLine(string.Format(
                                CultureInfo.InvariantCulture,
                                "| {0} | {1} | {2} | {3} | {4} | {5:+0.00;-0.00;0.00} | {6:F1} | {7:F4} | {8} |",
                                h.TimestampUtc,
                                h.AuthorAgent,
                                h.SlotKey,
                                h.CandidateBotId,
                                h.Status,
                                h.ConservativeLift,
                                h.CandidateElo,
                                h.AvgCpuMsPerTick,
                                h.Reason ?? "-"));
                        }
                        return 0;
                    }

                    default:
                        Console.Error.WriteLine($"Error: Unknown league action '{action}'. Expected init|status|roster|history.");
                        return 1;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"League command failed: {ex.Message}");
                return 1;
            }
        }

        private static int RunEvalCandidateCommand(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                Console.WriteLine("Usage: arenabench eval-candidate --candidate <path.json> [--league-dir <dir>] [--suite <quick|dev|eval>] [--promote] [--min-lift <double>] [--min-matches <int>] [--threads <N>] [--mode <ffa|trios>] [--map <both|desert|sion>] [--with-drop] [--mirrors <N>] [--max-seconds <float>] [--cpu-budget-ms <double>]");
                return 0;
            }

            string? candidatePath = null;
            string leagueDir = Path.Combine(Environment.CurrentDirectory, "league");
            BenchmarkSuite? explicitSuite = null;
            bool promote = false;
            double minLift = PromotionGate.DefaultMinConservativeLift;
            int minMatches = PromotionGate.DefaultMinEvalMatches;
            var mode = TournamentMode.Ffa;
            var map = MapSelection.Both;
            bool withDrop = false;
            int mirrors = 2;
            float maxSeconds = BenchClock.MaxSeconds;
            int threads = Environment.ProcessorCount;
            double cpuBudgetMs = 0.25;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                switch (arg)
                {
                    case "--candidate":
                        if (!TryReadValue(args, ref i, out candidatePath, out string? e1)) { Console.Error.WriteLine($"Error: {e1}"); return 1; }
                        break;
                    case "--league-dir":
                        if (!TryReadValue(args, ref i, out leagueDir, out string? e2)) { Console.Error.WriteLine($"Error: {e2}"); return 1; }
                        break;
                    case "--suite":
                        if (!TryReadValue(args, ref i, out string sv, out string? e3)) { Console.Error.WriteLine($"Error: {e3}"); return 1; }
                        if (!TryParseSuite(sv, out var parsedSuite)) { Console.Error.WriteLine($"Error: Unknown suite '{sv}'."); return 1; }
                        explicitSuite = parsedSuite;
                        break;
                    case "--promote":
                        promote = true;
                        break;
                    case "--min-lift":
                        if (!TryReadValue(args, ref i, out string mlv, out string? e4)) { Console.Error.WriteLine($"Error: {e4}"); return 1; }
                        if (!double.TryParse(mlv, NumberStyles.Float, CultureInfo.InvariantCulture, out minLift) || !double.IsFinite(minLift) || minLift < 0.0)
                        {
                            Console.Error.WriteLine($"Error: Invalid --min-lift '{mlv}'.");
                            return 1;
                        }
                        break;
                    case "--min-matches":
                        if (!TryReadValue(args, ref i, out string mmv, out string? e5)) { Console.Error.WriteLine($"Error: {e5}"); return 1; }
                        if (!int.TryParse(mmv, NumberStyles.Integer, CultureInfo.InvariantCulture, out minMatches) || minMatches < 1)
                        {
                            Console.Error.WriteLine($"Error: Invalid --min-matches '{mmv}'.");
                            return 1;
                        }
                        break;
                    case "--mode":
                        if (!TryReadValue(args, ref i, out string mv, out string? e6)) { Console.Error.WriteLine($"Error: {e6}"); return 1; }
                        if (!TryParseMode(mv, out mode)) { Console.Error.WriteLine($"Error: Unknown mode '{mv}'."); return 1; }
                        break;
                    case "--map":
                        if (!TryReadValue(args, ref i, out string mapV, out string? e7)) { Console.Error.WriteLine($"Error: {e7}"); return 1; }
                        if (!TryParseMap(mapV, out map)) { Console.Error.WriteLine($"Error: Unknown map '{mapV}'."); return 1; }
                        break;
                    case "--with-drop":
                        withDrop = true;
                        break;
                    case "--mirrors":
                        if (!TryReadValue(args, ref i, out string mirV, out string? e8)) { Console.Error.WriteLine($"Error: {e8}"); return 1; }
                        if (!int.TryParse(mirV, NumberStyles.Integer, CultureInfo.InvariantCulture, out mirrors) || mirrors < 1)
                        {
                            Console.Error.WriteLine($"Error: Invalid --mirrors '{mirV}'.");
                            return 1;
                        }
                        break;
                    case "--max-seconds":
                        if (!TryReadValue(args, ref i, out string secV, out string? e9)) { Console.Error.WriteLine($"Error: {e9}"); return 1; }
                        if (!float.TryParse(secV, NumberStyles.Float, CultureInfo.InvariantCulture, out maxSeconds) || !float.IsFinite(maxSeconds) || maxSeconds < BenchClock.MaxSeconds)
                        {
                            Console.Error.WriteLine($"Error: Invalid --max-seconds '{secV}' (must be >= {BenchClock.MaxSeconds:F0}).");
                            return 1;
                        }
                        break;
                    case "--threads":
                        if (!TryReadValue(args, ref i, out string thrV, out string? e10)) { Console.Error.WriteLine($"Error: {e10}"); return 1; }
                        if (!int.TryParse(thrV, NumberStyles.Integer, CultureInfo.InvariantCulture, out threads) || threads < 1)
                        {
                            Console.Error.WriteLine($"Error: Invalid --threads '{thrV}'.");
                            return 1;
                        }
                        break;
                    case "--cpu-budget-ms":
                        if (!TryReadValue(args, ref i, out string cpuV, out string? e11)) { Console.Error.WriteLine($"Error: {e11}"); return 1; }
                        if (!double.TryParse(cpuV, NumberStyles.Float, CultureInfo.InvariantCulture, out cpuBudgetMs) || !double.IsFinite(cpuBudgetMs) || cpuBudgetMs <= 0.0)
                        {
                            Console.Error.WriteLine($"Error: Invalid --cpu-budget-ms '{cpuV}'.");
                            return 1;
                        }
                        break;
                    default:
                        Console.Error.WriteLine($"Error: Unknown eval-candidate argument '{arg}'.");
                        return 1;
                }
            }

            if (string.IsNullOrWhiteSpace(candidatePath))
            {
                Console.Error.WriteLine("Error: --candidate <path.json> is required.");
                return 1;
            }

            if (promote)
            {
                if (minMatches < PromotionGate.DefaultMinEvalMatches)
                {
                    Console.Error.WriteLine($"Error: --promote requires --min-matches >= {PromotionGate.DefaultMinEvalMatches} (got {minMatches}).");
                    return 1;
                }
                if (map != MapSelection.Both)
                {
                    Console.Error.WriteLine($"Error: --promote requires full Eval map mix (--map both); partial map '{map}' is forbidden.");
                    return 1;
                }
            }

            try
            {
                var candidate = LeagueStore.LoadCandidateFile(candidatePath);
                var store = new LeagueStore(leagueDir);
                BenchmarkSuite suite = explicitSuite ?? (promote ? BenchmarkSuite.Eval : BenchmarkSuite.Dev);

                var benchOpts = new ArenaBenchOptions
                {
                    Suite = suite,
                    Mode = mode,
                    Map = map,
                    WithDrop = withDrop,
                    Mirrors = mirrors,
                    MaxSeconds = maxSeconds,
                    Threads = threads,
                    StrictCpu = true,
                    CpuBudgetMs = cpuBudgetMs
                };

                var (runResult, verdict) = store.EvaluateCandidate(
                    candidate,
                    benchOpts,
                    attemptPromote: promote,
                    minLift: minLift,
                    minMatches: minMatches);

                Console.WriteLine(BenchmarkReportWriter.FormatMarkdown(runResult));
                if (verdict is not null)
                {
                    Console.WriteLine();
                    Console.WriteLine($"## Promotion Gate Verdict: {(verdict.Promoted ? "PROMOTED" : "REJECTED")}");
                    Console.WriteLine($"- Slot: `{verdict.SlotKey}` | Candidate: `{verdict.CandidateBotId}` vs Incumbent: `{verdict.IncumbentBotId}`");
                    Console.WriteLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "- Conservative (u-3s): `{0:F3}` vs `{1:F3}` (lift `{2:+0.000;-0.000;0.000}`, minLift `{3:F3}`)",
                        verdict.CandidateConservativeScore,
                        verdict.IncumbentConservativeScore,
                        verdict.ConservativeLift,
                        verdict.MinLift));
                    Console.WriteLine($"- Reason: {verdict.Reason}");
                }
                return 0;
            }
            catch (Exception ex)
            {
                new LeagueStore(leagueDir).AppendInvalidHypothesisSafe(candidatePath, ex.Message);
                Console.Error.WriteLine($"eval-candidate failed: {ex.Message}");
                return 1;
            }
        }

        private static int RunSubmitCommand(string[] args)
        {
            if (args.Length == 0 || args[0] is "-h" or "--help")
            {
                Console.WriteLine("Usage: arenabench submit --track <one_shot|iterative> (--brain-cs <path.cs> | --brain-dll <path.dll>) [--bot-id <id>] [--suite <quick|dev|eval>] [--mode <ffa|trios>] [--map <both|desert|sion>] [--with-drop] [--threads <N>] [--mirrors <N>] [--max-seconds <float>] [--out <dir>] [--cpu-budget-ms <double>]");
                return 0;
            }

            BenchmarkTrack? track = null;
            string? brainCs = null;
            string? brainDll = null;
            string? botId = null;
            var suite = BenchmarkSuite.Eval;
            var mode = TournamentMode.Ffa;
            var map = MapSelection.Both;
            bool withDrop = false;
            int mirrors = 2;
            float maxSeconds = BenchClock.MaxSeconds;
            int threads = Environment.ProcessorCount;
            double cpuBudgetMs = 0.25;
            string? outDir = null;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                switch (arg)
                {
                    case "--track":
                        if (!TryReadValue(args, ref i, out string tv, out string? e1)) { Console.Error.WriteLine($"Error: {e1}"); return 1; }
                        switch (tv.ToLowerInvariant())
                        {
                            case "one_shot":
                            case "oneshot":
                                track = BenchmarkTrack.OneShot;
                                break;
                            case "iterative":
                                track = BenchmarkTrack.Iterative;
                                break;
                            default:
                                Console.Error.WriteLine($"Error: Unknown --track '{tv}'. Expected one_shot|iterative.");
                                return 1;
                        }
                        break;
                    case "--brain-cs":
                        if (!TryReadValue(args, ref i, out brainCs, out string? e2)) { Console.Error.WriteLine($"Error: {e2}"); return 1; }
                        break;
                    case "--brain-dll":
                        if (!TryReadValue(args, ref i, out brainDll, out string? e3)) { Console.Error.WriteLine($"Error: {e3}"); return 1; }
                        break;
                    case "--bot-id":
                        if (!TryReadValue(args, ref i, out botId, out string? e4)) { Console.Error.WriteLine($"Error: {e4}"); return 1; }
                        break;
                    case "--suite":
                        if (!TryReadValue(args, ref i, out string sv, out string? e5)) { Console.Error.WriteLine($"Error: {e5}"); return 1; }
                        if (!TryParseSuite(sv, out suite)) { Console.Error.WriteLine($"Error: Unknown suite '{sv}'."); return 1; }
                        break;
                    case "--mode":
                        if (!TryReadValue(args, ref i, out string mv, out string? e6)) { Console.Error.WriteLine($"Error: {e6}"); return 1; }
                        if (!TryParseMode(mv, out mode)) { Console.Error.WriteLine($"Error: Unknown mode '{mv}'."); return 1; }
                        break;
                    case "--map":
                        if (!TryReadValue(args, ref i, out string mapV, out string? e7)) { Console.Error.WriteLine($"Error: {e7}"); return 1; }
                        if (!TryParseMap(mapV, out map)) { Console.Error.WriteLine($"Error: Unknown map '{mapV}'."); return 1; }
                        break;
                    case "--with-drop":
                        withDrop = true;
                        break;
                    case "--mirrors":
                        if (!TryReadValue(args, ref i, out string mirV, out string? e8)) { Console.Error.WriteLine($"Error: {e8}"); return 1; }
                        if (!int.TryParse(mirV, NumberStyles.Integer, CultureInfo.InvariantCulture, out mirrors) || mirrors < 1)
                        {
                            Console.Error.WriteLine($"Error: Invalid --mirrors '{mirV}'.");
                            return 1;
                        }
                        break;
                    case "--max-seconds":
                        if (!TryReadValue(args, ref i, out string secV, out string? e9)) { Console.Error.WriteLine($"Error: {e9}"); return 1; }
                        if (!float.TryParse(secV, NumberStyles.Float, CultureInfo.InvariantCulture, out maxSeconds) || !float.IsFinite(maxSeconds) || maxSeconds < BenchClock.MaxSeconds)
                        {
                            Console.Error.WriteLine($"Error: Invalid --max-seconds '{secV}' (must be >= {BenchClock.MaxSeconds:F0}).");
                            return 1;
                        }
                        break;
                    case "--threads":
                        if (!TryReadValue(args, ref i, out string thrV, out string? e10)) { Console.Error.WriteLine($"Error: {e10}"); return 1; }
                        if (!int.TryParse(thrV, NumberStyles.Integer, CultureInfo.InvariantCulture, out threads) || threads < 1)
                        {
                            Console.Error.WriteLine($"Error: Invalid --threads '{thrV}'.");
                            return 1;
                        }
                        break;
                    case "--out":
                        if (!TryReadValue(args, ref i, out outDir, out string? e11)) { Console.Error.WriteLine($"Error: {e11}"); return 1; }
                        break;
                    case "--cpu-budget-ms":
                        if (!TryReadValue(args, ref i, out string cpuV, out string? e12)) { Console.Error.WriteLine($"Error: {e12}"); return 1; }
                        if (!double.TryParse(cpuV, NumberStyles.Float, CultureInfo.InvariantCulture, out cpuBudgetMs) || !double.IsFinite(cpuBudgetMs) || cpuBudgetMs <= 0.0)
                        {
                            Console.Error.WriteLine($"Error: Invalid --cpu-budget-ms '{cpuV}'.");
                            return 1;
                        }
                        break;
                    default:
                        Console.Error.WriteLine($"Error: Unknown submit argument '{arg}'.");
                        return 1;
                }
            }

            if (!track.HasValue)
            {
                Console.Error.WriteLine("Error: --track <one_shot|iterative> is required.");
                return 1;
            }
            if (string.IsNullOrWhiteSpace(brainCs) == string.IsNullOrWhiteSpace(brainDll))
            {
                Console.Error.WriteLine("Error: Specify exactly one of --brain-cs or --brain-dll.");
                return 1;
            }

            try
            {
                var report = PublicBenchmarkRunner.SubmitAndEvaluate(new SubmissionOptions(
                    Track: track.Value,
                    BrainCsPath: brainCs,
                    BrainDllPath: brainDll,
                    BotIdOverride: botId,
                    Suite: suite,
                    Mode: mode,
                    Map: map,
                    WithDrop: withDrop,
                    Mirrors: mirrors,
                    MaxSeconds: maxSeconds,
                    Threads: threads,
                    CpuBudgetMs: cpuBudgetMs,
                    OutputDir: outDir));

                if (!string.IsNullOrWhiteSpace(report.MarkdownPath) && File.Exists(report.MarkdownPath))
                {
                    Console.WriteLine(File.ReadAllText(report.MarkdownPath));
                }
                Console.WriteLine($"Submission JSON: `{report.JsonPath}`");
                Console.WriteLine($"Submission Card: `{report.MarkdownPath}`");
                Console.WriteLine($"Telemetry NDJSON: `{report.TelemetryNdjsonPath}`");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Submission failed: {ex.Message}");
                return 1;
            }
        }

        public static bool TryParseArgs(
            string[] args,
            out ArenaBenchOptions options,
            out bool showHelp,
            out string? error)
        {
            showHelp = false;
            error = null;
            var suite = BenchmarkSuite.Dev;
            string botsArg = "all";
            bool includeCalibration = false;
            var mode = TournamentMode.Ffa;
            var map = MapSelection.Both;
            bool withDrop = false;
            int mirrors = 4;
            float maxSeconds = BenchClock.MaxSeconds;
            int threads = Environment.ProcessorCount;
            bool strictCpu = false;
            double cpuBudgetMs = 0.25;
            string? outPath = null;
            bool noJson = false;
            string? telemetryNdjsonPath = null;
            string? balanceNdjsonPath = null;
            string? leagueDir = null;
            int? inspectSeed = null;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                switch (arg)
                {
                    case "--help":
                    case "-h":
                        showHelp = true;
                        options = new ArenaBenchOptions();
                        return true;

                    case "--suite":
                        if (!TryReadValue(args, ref i, out string? suiteVal, out error)) { options = new(); return false; }
                        if (!TryParseSuite(suiteVal, out suite))
                        {
                            error = $"Unknown suite '{suiteVal}'. Expected quick|dev|eval.";
                            options = new();
                            return false;
                        }
                        break;

                    case "--bots":
                        if (!TryReadValue(args, ref i, out botsArg, out error)) { options = new(); return false; }
                        if (string.IsNullOrWhiteSpace(botsArg))
                        {
                            error = "Invalid --bots '': bot selection cannot be empty.";
                            options = new();
                            return false;
                        }
                        break;

                    case "--include-calibration":
                        includeCalibration = true;
                        break;

                    case "--mode":
                        if (!TryReadValue(args, ref i, out string? modeVal, out error)) { options = new(); return false; }
                        if (!TryParseMode(modeVal, out mode))
                        {
                            error = $"Unknown mode '{modeVal}'. Expected ffa|trios.";
                            options = new();
                            return false;
                        }
                        break;

                    case "--map":
                        if (!TryReadValue(args, ref i, out string? mapVal, out error)) { options = new(); return false; }
                        if (!TryParseMap(mapVal, out map))
                        {
                            error = $"Unknown map '{mapVal}'. Expected both|desert|sion.";
                            options = new();
                            return false;
                        }
                        break;

                    case "--with-drop":
                        withDrop = true;
                        break;

                    case "--mirrors":
                        if (!TryReadValue(args, ref i, out string? mirVal, out error)) { options = new(); return false; }
                        if (!int.TryParse(mirVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out mirrors) || mirrors < 1)
                        {
                            error = $"Invalid --mirrors '{mirVal}'.";
                            options = new();
                            return false;
                        }
                        break;

                    case "--max-seconds":
                        if (!TryReadValue(args, ref i, out string? secVal, out error)) { options = new(); return false; }
                        if (!float.TryParse(secVal, NumberStyles.Float, CultureInfo.InvariantCulture, out maxSeconds) || !float.IsFinite(maxSeconds) || maxSeconds < BenchClock.MaxSeconds)
                        {
                            error = $"Invalid --max-seconds '{secVal}': must be >= {BenchClock.MaxSeconds:F0}.";
                            options = new();
                            return false;
                        }
                        break;

                    case "--threads":
                        if (!TryReadValue(args, ref i, out string? thrVal, out error)) { options = new(); return false; }
                        if (!int.TryParse(thrVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out threads) || threads < 1)
                        {
                            error = $"Invalid --threads '{thrVal}'.";
                            options = new();
                            return false;
                        }
                        break;

                    case "--strict-cpu":
                        strictCpu = true;
                        break;

                    case "--cpu-budget-ms":
                        if (!TryReadValue(args, ref i, out string? cpuVal, out error)) { options = new(); return false; }
                        if (!double.TryParse(cpuVal, NumberStyles.Float, CultureInfo.InvariantCulture, out cpuBudgetMs) || !double.IsFinite(cpuBudgetMs) || cpuBudgetMs <= 0.0)
                        {
                            error = $"Invalid --cpu-budget-ms '{cpuVal}'.";
                            options = new();
                            return false;
                        }
                        break;

                    case "--out":
                        if (!TryReadValue(args, ref i, out outPath, out error)) { options = new(); return false; }
                        break;

                    case "--no-json":
                        noJson = true;
                        break;

                    case "--telemetry-ndjson":
                        if (!TryReadValue(args, ref i, out telemetryNdjsonPath, out error)) { options = new(); return false; }
                        break;

                    case "--balance-ndjson":
                        if (!TryReadValue(args, ref i, out balanceNdjsonPath, out error)) { options = new(); return false; }
                        break;

                    case "--league-dir":
                        if (!TryReadValue(args, ref i, out leagueDir, out error)) { options = new(); return false; }
                        break;

                    case "--inspect-seed":
                        if (!TryReadValue(args, ref i, out string? seedVal, out error)) { options = new(); return false; }
                        if (!int.TryParse(seedVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedSeed))
                        {
                            error = $"Invalid --inspect-seed '{seedVal}'.";
                            options = new();
                            return false;
                        }
                        inspectSeed = parsedSeed;
                        break;

                    default:
                        error = $"Unknown argument '{arg}'.";
                        options = new();
                        return false;
                }
            }

            string? resolvedBalancePath = !string.IsNullOrWhiteSpace(balanceNdjsonPath)
                ? balanceNdjsonPath
                : (!string.IsNullOrWhiteSpace(leagueDir) ? Path.Combine(Path.GetFullPath(leagueDir), "balance_telemetry.ndjson") : null);
            string? resolvedBalanceLock = !string.IsNullOrWhiteSpace(leagueDir)
                ? Path.Combine(Path.GetFullPath(leagueDir), ".league.lock")
                : null;

            options = new ArenaBenchOptions
            {
                Suite = suite,
                BotsArg = botsArg,
                IncludeCalibration = includeCalibration,
                Mode = mode,
                Map = map,
                WithDrop = withDrop,
                Mirrors = mirrors,
                MaxSeconds = maxSeconds,
                Threads = threads,
                StrictCpu = strictCpu,
                CpuBudgetMs = cpuBudgetMs,
                OutputJsonPath = outPath,
                WriteJsonArtifact = !noJson,
                TelemetryNdjsonPath = telemetryNdjsonPath,
                BalanceNdjsonPath = resolvedBalancePath,
                BalanceLockPath = resolvedBalanceLock,
                InspectSeed = inspectSeed
            };
            return true;
        }

        private static bool TryParseSuite(string value, out BenchmarkSuite suite)
        {
            switch (value.ToLowerInvariant())
            {
                case "quick": suite = BenchmarkSuite.Quick; return true;
                case "dev": suite = BenchmarkSuite.Dev; return true;
                case "eval": suite = BenchmarkSuite.Eval; return true;
                default: suite = BenchmarkSuite.Dev; return false;
            }
        }

        private static bool TryParseMode(string value, out TournamentMode mode)
        {
            switch (value.ToLowerInvariant())
            {
                case "ffa": mode = TournamentMode.Ffa; return true;
                case "trios": mode = TournamentMode.Trios; return true;
                default: mode = TournamentMode.Ffa; return false;
            }
        }

        private static bool TryParseMap(string value, out MapSelection map)
        {
            switch (value.ToLowerInvariant())
            {
                case "both": map = MapSelection.Both; return true;
                case "desert": map = MapSelection.Desert; return true;
                case "sion": map = MapSelection.Sion; return true;
                default: map = MapSelection.Both; return false;
            }
        }

        private static bool TryReadValue(string[] args, ref int index, out string value, out string? error)
        {
            if (index + 1 >= args.Length)
            {
                value = string.Empty;
                error = $"Missing value after '{args[index]}'.";
                return false;
            }
            value = args[++index];
            error = null;
            return true;
        }

        private static int RunEvolveCommand(string[] args)
        {
            if (args.Length > 0 && args[0] is "-h" or "--help")
            {
                Console.WriteLine("Usage: arenabench evolve [--league-dir <dir>] [--threads <N>] [--iterations <N>] [--batch-size <4>] [--dev-suite <quick|dev>] [--dev-mirrors <2>] [--eval-mirrors <3>] [--min-lift <0.5>] [--slot <slotKey>] [--with-drop] [--seed <int>] [--no-eval]");
                return 0;
            }

            string leagueDir = Path.Combine(Environment.CurrentDirectory, "league");
            int threads = Environment.ProcessorCount;
            int iterations = 0;
            int batchSize = 4;
            var devSuite = BenchmarkSuite.Dev;
            int devMirrors = 2;
            int evalMirrors = 3;
            double minLift = PromotionGate.DefaultMinConservativeLift;
            string? slotFilter = null;
            bool withDrop = false;
            int seed = 1337;
            bool runEval = true;
            float maxSeconds = BenchClock.MaxSeconds;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                switch (arg)
                {
                    case "--max-seconds":
                        if (!TryReadValue(args, ref i, out string secV, out string? e11)) { Console.Error.WriteLine($"Error: {e11}"); return 1; }
                        if (!float.TryParse(secV, NumberStyles.Float, CultureInfo.InvariantCulture, out maxSeconds) || !float.IsFinite(maxSeconds) || maxSeconds < BenchClock.MaxSeconds)
                        {
                            Console.Error.WriteLine($"Error: Invalid --max-seconds '{secV}' (must be >= {BenchClock.MaxSeconds:F0}).");
                            return 1;
                        }
                        break;
                    case "--league-dir":
                        if (!TryReadValue(args, ref i, out leagueDir, out string? e1)) { Console.Error.WriteLine($"Error: {e1}"); return 1; }
                        break;
                    case "--threads":
                        if (!TryReadValue(args, ref i, out string tv, out string? e2)) { Console.Error.WriteLine($"Error: {e2}"); return 1; }
                        if (!int.TryParse(tv, NumberStyles.Integer, CultureInfo.InvariantCulture, out threads) || threads < 1) { Console.Error.WriteLine($"Error: Invalid --threads '{tv}'."); return 1; }
                        break;
                    case "--iterations":
                        if (!TryReadValue(args, ref i, out string iv, out string? e3)) { Console.Error.WriteLine($"Error: {e3}"); return 1; }
                        if (!int.TryParse(iv, NumberStyles.Integer, CultureInfo.InvariantCulture, out iterations) || iterations < 0) { Console.Error.WriteLine($"Error: Invalid --iterations '{iv}'."); return 1; }
                        break;
                    case "--batch-size":
                        if (!TryReadValue(args, ref i, out string bv, out string? e4)) { Console.Error.WriteLine($"Error: {e4}"); return 1; }
                        if (!int.TryParse(bv, NumberStyles.Integer, CultureInfo.InvariantCulture, out batchSize) || batchSize < 1 || batchSize > 4) { Console.Error.WriteLine($"Error: Invalid --batch-size '{bv}' (1..4)."); return 1; }
                        break;
                    case "--dev-suite":
                        if (!TryReadValue(args, ref i, out string dsv, out string? e5)) { Console.Error.WriteLine($"Error: {e5}"); return 1; }
                        if (!TryParseSuite(dsv, out devSuite) || devSuite == BenchmarkSuite.Eval) { Console.Error.WriteLine($"Error: Invalid --dev-suite '{dsv}'. Expected quick|dev."); return 1; }
                        break;
                    case "--dev-mirrors":
                        if (!TryReadValue(args, ref i, out string dmv, out string? e6)) { Console.Error.WriteLine($"Error: {e6}"); return 1; }
                        if (!int.TryParse(dmv, NumberStyles.Integer, CultureInfo.InvariantCulture, out devMirrors) || devMirrors < 1) { Console.Error.WriteLine($"Error: Invalid --dev-mirrors '{dmv}'."); return 1; }
                        break;
                    case "--eval-mirrors":
                        if (!TryReadValue(args, ref i, out string emv, out string? e7)) { Console.Error.WriteLine($"Error: {e7}"); return 1; }
                        if (!int.TryParse(emv, NumberStyles.Integer, CultureInfo.InvariantCulture, out evalMirrors) || evalMirrors < 1) { Console.Error.WriteLine($"Error: Invalid --eval-mirrors '{emv}'."); return 1; }
                        break;
                    case "--min-lift":
                        if (!TryReadValue(args, ref i, out string mlv, out string? e8)) { Console.Error.WriteLine($"Error: {e8}"); return 1; }
                        if (!double.TryParse(mlv, NumberStyles.Float, CultureInfo.InvariantCulture, out minLift) || !double.IsFinite(minLift) || minLift < 0.0) { Console.Error.WriteLine($"Error: Invalid --min-lift '{mlv}'."); return 1; }
                        break;
                    case "--slot":
                        if (!TryReadValue(args, ref i, out slotFilter, out string? e9)) { Console.Error.WriteLine($"Error: {e9}"); return 1; }
                        break;
                    case "--with-drop":
                        withDrop = true;
                        break;
                    case "--seed":
                        if (!TryReadValue(args, ref i, out string sv, out string? e10)) { Console.Error.WriteLine($"Error: {e10}"); return 1; }
                        if (!int.TryParse(sv, NumberStyles.Integer, CultureInfo.InvariantCulture, out seed)) { Console.Error.WriteLine($"Error: Invalid --seed '{sv}'."); return 1; }
                        break;
                    case "--no-eval":
                        runEval = false;
                        break;
                    default:
                        Console.Error.WriteLine($"Error: Unknown evolve argument '{arg}'.");
                        return 1;
                }
            }

            try
            {
                using var cts = new CancellationTokenSource();
                ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; cts.Cancel(); };
                Console.CancelKeyPress += handler;
                try
                {
                    var store = new LeagueStore(leagueDir);
                    var engine = new EvolutionEngine(store);
                    var summaries = engine.RunLoop(new EvolutionOptions
                    {
                        LeagueDir = leagueDir,
                        Threads = threads,
                        Iterations = iterations,
                        BatchSize = batchSize,
                        DevSuite = devSuite,
                        DevMirrors = devMirrors,
                        EvalMirrors = evalMirrors,
                        MinLift = minLift,
                        SlotFilter = slotFilter,
                        WithDrop = withDrop,
                        Seed = seed,
                        RunEvalPromotion = runEval,
                        MaxSeconds = maxSeconds
                    }, cts.Token);

                    Console.WriteLine($"# ArenaBench Evolution Complete ({summaries.Count} batch(es))");
                    foreach (var s in summaries)
                    {
                        Console.WriteLine(string.Format(
                            CultureInfo.InvariantCulture,
                            "- Batch {0}: `{1}` best=`{2}` devCons={3:F3} vs inc={4:F3} ({5:+0.000;-0.000;0.000}) | eval={6} | promoted={7}",
                            s.BatchNumber,
                            s.SlotKey,
                            s.BestCandidateBotId,
                            s.BestDevConservativeScore,
                            s.IncumbentDevConservativeScore,
                            s.DevLift,
                            s.AttemptedEvalPromotion,
                            s.Promoted));
                    }
                    return 0;
                }
                finally
                {
                    Console.CancelKeyPress -= handler;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"evolve failed: {ex.Message}");
                return 1;
            }
        }

        private static int RunChampionshipCommand(string[] args)
        {
            if (args.Length > 0 && args[0] is "-h" or "--help")
            {
                Console.WriteLine("Usage: arenabench championship [--league-dir <dir>] [--suite <quick|dev|eval>] [--mirrors <3>] [--threads <N>] [--with-drop] [--out <dir>]");
                return 0;
            }

            string leagueDir = Path.Combine(Environment.CurrentDirectory, "league");
            var suite = BenchmarkSuite.Eval;
            int mirrors = 3;
            int threads = Environment.ProcessorCount;
            bool withDrop = false;
            string? outDir = null;
            float maxSeconds = BenchClock.MaxSeconds;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                switch (arg)
                {
                    case "--max-seconds":
                        if (!TryReadValue(args, ref i, out string secV, out string? e6)) { Console.Error.WriteLine($"Error: {e6}"); return 1; }
                        if (!float.TryParse(secV, NumberStyles.Float, CultureInfo.InvariantCulture, out maxSeconds) || !float.IsFinite(maxSeconds) || maxSeconds < BenchClock.MaxSeconds)
                        {
                            Console.Error.WriteLine($"Error: Invalid --max-seconds '{secV}' (must be >= {BenchClock.MaxSeconds:F0}).");
                            return 1;
                        }
                        break;
                    case "--league-dir":
                        if (!TryReadValue(args, ref i, out leagueDir, out string? e1)) { Console.Error.WriteLine($"Error: {e1}"); return 1; }
                        break;
                    case "--suite":
                        if (!TryReadValue(args, ref i, out string sv, out string? e2)) { Console.Error.WriteLine($"Error: {e2}"); return 1; }
                        if (!TryParseSuite(sv, out suite)) { Console.Error.WriteLine($"Error: Unknown suite '{sv}'."); return 1; }
                        break;
                    case "--mirrors":
                        if (!TryReadValue(args, ref i, out string mv, out string? e3)) { Console.Error.WriteLine($"Error: {e3}"); return 1; }
                        if (!int.TryParse(mv, NumberStyles.Integer, CultureInfo.InvariantCulture, out mirrors) || mirrors < 1) { Console.Error.WriteLine($"Error: Invalid --mirrors '{mv}'."); return 1; }
                        break;
                    case "--threads":
                        if (!TryReadValue(args, ref i, out string tv, out string? e4)) { Console.Error.WriteLine($"Error: {e4}"); return 1; }
                        if (!int.TryParse(tv, NumberStyles.Integer, CultureInfo.InvariantCulture, out threads) || threads < 1) { Console.Error.WriteLine($"Error: Invalid --threads '{tv}'."); return 1; }
                        break;
                    case "--with-drop":
                        withDrop = true;
                        break;
                    case "--out":
                        if (!TryReadValue(args, ref i, out outDir, out string? e5)) { Console.Error.WriteLine($"Error: {e5}"); return 1; }
                        break;
                    default:
                        Console.Error.WriteLine($"Error: Unknown championship argument '{arg}'.");
                        return 1;
                }
            }

            try
            {
                var report = ChampionshipRunner.Run(new ChampionshipOptions
                {
                    LeagueDir = leagueDir,
                    Suite = suite,
                    Mirrors = mirrors,
                    Threads = threads,
                    WithDrop = withDrop,
                    MaxSeconds = maxSeconds,
                    OutputDir = outDir
                });

                Console.WriteLine(ChampionshipRunner.FormatMarkdown(report));
                Console.WriteLine($"Championship Markdown: `{report.MarkdownPath}`");
                Console.WriteLine($"Championship JSON: `{report.JsonPath}`");
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"championship failed: {ex.Message}");
                return 1;
            }
        }

        private static int RunExportPresetsCommand(string[] args)
        {
            if (args.Length > 0 && args[0] is "-h" or "--help")
            {
                Console.WriteLine("Usage: arenabench export-presets [--league-dir <dir>] [--out-cs <path>]");
                return 0;
            }

            string leagueDir = Path.Combine(Environment.CurrentDirectory, "league");
            string? outCs = null;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                switch (arg)
                {
                    case "--league-dir":
                        if (!TryReadValue(args, ref i, out leagueDir, out string? e1)) { Console.Error.WriteLine($"Error: {e1}"); return 1; }
                        break;
                    case "--out-cs":
                        if (!TryReadValue(args, ref i, out outCs, out string? e2)) { Console.Error.WriteLine($"Error: {e2}"); return 1; }
                        break;
                    default:
                        Console.Error.WriteLine($"Error: Unknown export-presets argument '{arg}'.");
                        return 1;
                }
            }

            try
            {
                string resolvedOut = outCs ?? PresetExporter.TryFindDefaultPromotedPresetsPath()
                    ?? throw new InvalidOperationException("Could not locate 'src/RustToDust.ArenaBots/Contracts/PromotedPresets.cs'; specify --out-cs <path> explicitly.");
                var res = PresetExporter.Export(leagueDir, resolvedOut);
                Console.WriteLine($"Exported {res.SlotCount} promoted champion slot(s) to '{res.OutputPath}':");
                foreach (var s in res.ExportedSlots)
                {
                    Console.WriteLine(string.Format(
                        CultureInfo.InvariantCulture,
                        "- {0}: {1} (Elo={2:F1}, Cons={3:F3})",
                        s.SlotKey,
                        s.BotId,
                        s.Elo,
                        s.ConservativeScore));
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"export-presets failed: {ex.Message}");
                return 1;
            }
        }

        private static int RunBalanceReportCommand(string[] args)
        {
            if (args.Length > 0 && args[0] is "-h" or "--help")
            {
                Console.WriteLine("Usage: arenabench balance-report [--league-dir <dir>] [--ndjson <path>] [--map <all|desert|sion>] [--by-tier] [--verbose] [--json] [--out <path>]");
                return 0;
            }

            string leagueDir = Path.Combine(Environment.CurrentDirectory, "league");
            string? ndjsonPath = null;
            string mapFilter = "all";
            bool byTier = false;
            bool verbose = false;
            bool asJson = false;
            string? outPath = null;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                switch (arg)
                {
                    case "--league-dir":
                        if (!TryReadValue(args, ref i, out leagueDir, out string? e1)) { Console.Error.WriteLine($"Error: {e1}"); return 1; }
                        break;
                    case "--ndjson":
                        if (!TryReadValue(args, ref i, out ndjsonPath, out string? e2)) { Console.Error.WriteLine($"Error: {e2}"); return 1; }
                        break;
                    case "--map":
                        if (!TryReadValue(args, ref i, out string mv, out string? e3)) { Console.Error.WriteLine($"Error: {e3}"); return 1; }
                        if (!string.Equals(mv, "all", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(mv, "desert", StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(mv, "sion", StringComparison.OrdinalIgnoreCase))
                        {
                            Console.Error.WriteLine($"Error: Unknown --map '{mv}'. Expected all|desert|sion.");
                            return 1;
                        }
                        mapFilter = mv.ToLowerInvariant();
                        break;
                    case "--by-tier":
                        byTier = true;
                        break;
                    case "--verbose":
                        verbose = true;
                        break;
                    case "--json":
                        asJson = true;
                        break;
                    case "--out":
                        if (!TryReadValue(args, ref i, out outPath, out string? e4)) { Console.Error.WriteLine($"Error: {e4}"); return 1; }
                        break;
                    default:
                        Console.Error.WriteLine($"Error: Unknown balance-report argument '{arg}'.");
                        return 1;
                }
            }

            try
            {
                string resolvedPath = !string.IsNullOrWhiteSpace(ndjsonPath)
                    ? Path.GetFullPath(ndjsonPath)
                    : Path.Combine(Path.GetFullPath(leagueDir), "balance_telemetry.ndjson");

                var records = BalanceTelemetryStore.ReadRecords(resolvedPath, mapFilter);
                var summary = BalanceTelemetryAggregator.Summarize(records, byTier);

                string output;
                if (asJson)
                {
                    object payload = mapFilter switch
                    {
                        "desert" => summary.Desert ?? new MapBalanceReport("Desert", 0, 0, CompletionRow.Empty("Desert"), Array.Empty<ChassisBalanceRow>(), Array.Empty<WeaponBalanceRow>()),
                        "sion" => summary.Sion ?? new MapBalanceReport("Sion", 0, 0, CompletionRow.Empty("Sion"), Array.Empty<ChassisBalanceRow>(), Array.Empty<WeaponBalanceRow>()),
                        _ => summary
                    };
                    output = JsonSerializer.Serialize(payload, new JsonSerializerOptions
                    {
                        WriteIndented = true,
                        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                    });
                }
                else
                {
                    output = BalanceReportFormatter.FormatMarkdown(summary, includePilotedSec: verbose);
                }

                Console.WriteLine(output);
                if (!string.IsNullOrWhiteSpace(outPath))
                {
                    string fullOut = Path.GetFullPath(outPath);
                    string? outDir = Path.GetDirectoryName(fullOut);
                    if (!string.IsNullOrEmpty(outDir))
                    {
                        Directory.CreateDirectory(outDir);
                    }
                    File.WriteAllText(fullOut, output + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"balance-report failed: {ex.Message}");
                return 1;
            }
        }

        private static void PrintUsage()
        {
            Console.WriteLine("RustToDust.ArenaBench — Headless Multi-Core Bot League & Benchmark Runner");
            Console.WriteLine($"Registered bots ({BotRegistry.AllEntries.Count}): {BotRegistry.FormatAvailableIds()}");
            Console.WriteLine("Subcommands:");
            Console.WriteLine("  league <init|status|roster|history> [--league-dir <dir>] [--overwrite]");
            Console.WriteLine("  eval-candidate --candidate <path.json> [--league-dir <dir>] [--suite <quick|dev|eval>] [--promote] [--min-lift <double>] [--threads <N>]");
            Console.WriteLine("  evolve [--league-dir <dir>] [--threads <N>] [--iterations <N>] [--batch-size <4>] [--dev-suite <quick|dev>] [--dev-mirrors <2>] [--eval-mirrors <3>] [--min-lift <double>] [--slot <slotKey>] [--with-drop]");
            Console.WriteLine("  championship [--league-dir <dir>] [--suite <quick|dev|eval>] [--mirrors <3>] [--threads <N>] [--with-drop] [--out <dir>]");
            Console.WriteLine("  export-presets [--league-dir <dir>] [--out-cs <path>]");
            Console.WriteLine("  balance-report [--league-dir <dir>] [--ndjson <path>] [--map <all|desert|sion>] [--by-tier] [--verbose] [--json] [--out <path>]");
            Console.WriteLine("  map-audit --map <sion|desert> --out <dir> [--crop x0,x1,z0,z1] [--seed <N>]");
            Console.WriteLine("  nav-crossings --map sion --out <json>");
            Console.WriteLine("  submit --track <one_shot|iterative> (--brain-cs <path.cs> | --brain-dll <path.dll>) [--bot-id <id>] [--suite <quick|dev|eval>] [--out <dir>]");
            Console.WriteLine("Root Tournament Options:");
            Console.WriteLine("  --suite <quick|dev|eval>       Seed suite (default: dev)");
            Console.WriteLine("  --bots <all|id1,id2,...>       Bots to include (default: all non-calibration)");
            Console.WriteLine("  --include-calibration          Include [BotMetadata(IsCalibration=true)] with --bots all");
            Console.WriteLine("  --mode <ffa|trios>             Tournament mode (default: ffa)");
            Console.WriteLine("  --map <both|desert|sion>       Map filter (default: both)");
            Console.WriteLine("  --with-drop                    Start with orbital drop pod wave instead of grounded start");
            Console.WriteLine("  --mirrors <N>                  Slot/squad mirrors per seed (default: 4)");
            Console.WriteLine($"  --max-seconds <float>          Sim timeout per match (default: {BenchClock.MaxSeconds:F0}, final ring + {BenchClock.PostFinalRingGraceSec:F0}s; values below refused)");
            Console.WriteLine("  --threads <N>                  Worker threads (default: ProcessorCount)");
            Console.WriteLine("  --strict-cpu                   Forfeit/disqualify bots averaging > 0.25 ms/tick");
            Console.WriteLine("  --cpu-budget-ms <double>       CPU budget threshold in ms/tick (default: 0.25)");
            Console.WriteLine("  --out <path>                   JSON artifact output path");
            Console.WriteLine("  --telemetry-ndjson <path>      Per-match slot telemetry NDJSON output path");
            Console.WriteLine("  --balance-ndjson <path>        Per-match chassis/weapon balance NDJSON output path");
            Console.WriteLine("  --league-dir <dir>             Append balance telemetry to <dir>/balance_telemetry.ndjson");
            Console.WriteLine("  --no-json                      Skip writing JSON artifact");
            Console.WriteLine("  --inspect-seed <seed>          Single-match timeline breakdown (defaults --map desert)");
        }
    }
}
