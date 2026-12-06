using System;
using System.Globalization;
using RustToDust.ArenaBots;

namespace RustToDust.ArenaBench
{
    public static class Program
    {
        public static int Main(string[] args)
        {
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
                        switch (suiteVal.ToLowerInvariant())
                        {
                            case "quick": suite = BenchmarkSuite.Quick; break;
                            case "dev": suite = BenchmarkSuite.Dev; break;
                            case "eval": suite = BenchmarkSuite.Eval; break;
                            default:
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
                        switch (modeVal.ToLowerInvariant())
                        {
                            case "ffa": mode = TournamentMode.Ffa; break;
                            case "trios": mode = TournamentMode.Trios; break;
                            default:
                                error = $"Unknown mode '{modeVal}'. Expected ffa|trios.";
                                options = new();
                                return false;
                        }
                        break;

                    case "--map":
                        if (!TryReadValue(args, ref i, out string? mapVal, out error)) { options = new(); return false; }
                        switch (mapVal.ToLowerInvariant())
                        {
                            case "both": map = MapSelection.Both; break;
                            case "desert": map = MapSelection.Desert; break;
                            case "sion": map = MapSelection.Sion; break;
                            default:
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
                InspectSeed = inspectSeed
            };
            return true;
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
            Console.WriteLine("RustToDust.ArenaBench — Headless Multi-Core Bot Tournament Runner");
            Console.WriteLine($"Registered bots: {BotRegistry.FormatAvailableIds()}");
            Console.WriteLine("Options:");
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
            Console.WriteLine("  --no-json                      Skip writing JSON artifact");
            Console.WriteLine("  --inspect-seed <seed>          Single-match timeline breakdown (defaults --map desert)");
        }
    }
}
