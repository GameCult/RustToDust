using System;
using System.Globalization;
using System.IO;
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
            float maxSeconds = 320f;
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
                        if (!float.TryParse(secV, NumberStyles.Float, CultureInfo.InvariantCulture, out maxSeconds) || !float.IsFinite(maxSeconds) || maxSeconds <= 0f)
                        {
                            Console.Error.WriteLine($"Error: Invalid --max-seconds '{secV}'.");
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
            float maxSeconds = 320f;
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
                        if (!float.TryParse(secV, NumberStyles.Float, CultureInfo.InvariantCulture, out maxSeconds) || !float.IsFinite(maxSeconds) || maxSeconds <= 0f)
                        {
                            Console.Error.WriteLine($"Error: Invalid --max-seconds '{secV}'.");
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
            float maxSeconds = 320f;
            int threads = Environment.ProcessorCount;
            bool strictCpu = false;
            double cpuBudgetMs = 0.25;
            string? outPath = null;
            bool noJson = false;
            string? telemetryNdjsonPath = null;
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
                        if (!float.TryParse(secVal, NumberStyles.Float, CultureInfo.InvariantCulture, out maxSeconds) || !float.IsFinite(maxSeconds) || maxSeconds <= 0f)
                        {
                            error = $"Invalid --max-seconds '{secVal}'.";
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

        private static void PrintUsage()
        {
            Console.WriteLine("RustToDust.ArenaBench — Headless Multi-Core Bot League & Benchmark Runner");
            Console.WriteLine($"Registered bots ({BotRegistry.AllEntries.Count}): {BotRegistry.FormatAvailableIds()}");
            Console.WriteLine("Subcommands:");
            Console.WriteLine("  league <init|status|roster|history> [--league-dir <dir>] [--overwrite]");
            Console.WriteLine("  eval-candidate --candidate <path.json> [--league-dir <dir>] [--suite <quick|dev|eval>] [--promote] [--min-lift <double>] [--threads <N>]");
            Console.WriteLine("  submit --track <one_shot|iterative> (--brain-cs <path.cs> | --brain-dll <path.dll>) [--bot-id <id>] [--suite <quick|dev|eval>] [--out <dir>]");
            Console.WriteLine("Root Tournament Options:");
            Console.WriteLine("  --suite <quick|dev|eval>       Seed suite (default: dev)");
            Console.WriteLine("  --bots <all|id1,id2,...>       Bots to include (default: all non-calibration)");
            Console.WriteLine("  --include-calibration          Include [BotMetadata(IsCalibration=true)] with --bots all");
            Console.WriteLine("  --mode <ffa|trios>             Tournament mode (default: ffa)");
            Console.WriteLine("  --map <both|desert|sion>       Map filter (default: both)");
            Console.WriteLine("  --with-drop                    Start with orbital drop pod wave instead of grounded start");
            Console.WriteLine("  --mirrors <N>                  Slot/squad mirrors per seed (default: 4)");
            Console.WriteLine("  --max-seconds <float>          Sim timeout per match (default: 320)");
            Console.WriteLine("  --threads <N>                  Worker threads (default: ProcessorCount)");
            Console.WriteLine("  --strict-cpu                   Forfeit/disqualify bots averaging > 0.25 ms/tick");
            Console.WriteLine("  --cpu-budget-ms <double>       CPU budget threshold in ms/tick (default: 0.25)");
            Console.WriteLine("  --out <path>                   JSON artifact output path");
            Console.WriteLine("  --telemetry-ndjson <path>      Per-match slot telemetry NDJSON output path");
            Console.WriteLine("  --no-json                      Skip writing JSON artifact");
            Console.WriteLine("  --inspect-seed <seed>          Single-match timeline breakdown (defaults --map desert)");
        }
    }
}
