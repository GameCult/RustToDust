using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBench.League
{
    public static class PromotionGate
    {
        public const double DefaultMinConservativeLift = 0.5;
        public const int DefaultMinEvalMatches = 16;
        public const double MinCompletionRate = 0.95;

        public static PromotionVerdict Evaluate(
            BotCandidateSpec candidate,
            ChampionSlot incumbent,
            BenchmarkRunResult evalRun,
            BenchmarkSuite suite,
            bool strictCpu,
            double minLift = DefaultMinConservativeLift,
            int minMatches = DefaultMinEvalMatches)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            ArgumentNullException.ThrowIfNull(incumbent);
            ArgumentNullException.ThrowIfNull(evalRun);

            if (!double.IsFinite(minLift) || minLift < 0.0)
            {
                throw new ArgumentOutOfRangeException(nameof(minLift), "MinLift must be finite and >= 0.");
            }
            if (minMatches < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(minMatches), "MinMatches must be >= 1.");
            }

            LeaderboardEntry? candEntry = FindEntry(evalRun.Leaderboard, candidate.BotId);
            LeaderboardEntry? incEntry = FindEntry(evalRun.Leaderboard, incumbent.BotId);

            double candCons = candEntry?.ConservativeScore ?? double.NegativeInfinity;
            double incCons = incEntry?.ConservativeScore ?? incumbent.ConservativeScore;
            double lift = double.IsFinite(candCons) && double.IsFinite(incCons)
                ? candCons - incCons
                : double.NegativeInfinity;
            double candElo = candEntry?.Elo ?? 0.0;
            double incElo = incEntry?.Elo ?? incumbent.Elo;
            int candMatches = candEntry?.Matches ?? 0;
            bool candDq = candEntry?.Disqualified ?? true;

            if (!string.Equals(candidate.SlotKey, incumbent.SlotKey, StringComparison.Ordinal))
            {
                return new PromotionVerdict(
                    Promoted: false,
                    SlotKey: candidate.SlotKey,
                    CandidateBotId: candidate.BotId,
                    IncumbentBotId: incumbent.BotId,
                    Suite: suite,
                    StrictCpu: strictCpu,
                    MinLift: minLift,
                    CandidateConservativeScore: candCons,
                    IncumbentConservativeScore: incCons,
                    ConservativeLift: lift,
                    CandidateElo: candElo,
                    IncumbentElo: incElo,
                    CandidateMatches: candMatches,
                    Disqualified: candDq,
                    Reason: $"SlotKey mismatch: candidate '{candidate.SlotKey}' cannot challenge incumbent slot '{incumbent.SlotKey}'.");
            }

            if (suite != BenchmarkSuite.Eval ||
                !string.Equals(evalRun.Metadata.Suite, "eval", StringComparison.OrdinalIgnoreCase))
            {
                return new PromotionVerdict(
                    Promoted: false,
                    SlotKey: candidate.SlotKey,
                    CandidateBotId: candidate.BotId,
                    IncumbentBotId: incumbent.BotId,
                    Suite: suite,
                    StrictCpu: strictCpu,
                    MinLift: minLift,
                    CandidateConservativeScore: candCons,
                    IncumbentConservativeScore: incCons,
                    ConservativeLift: lift,
                    CandidateElo: candElo,
                    IncumbentElo: incElo,
                    CandidateMatches: candMatches,
                    Disqualified: candDq,
                    Reason: $"Promotion gate requires held-out Eval suite (32 seeds); received arg='{suite}', run.Metadata.Suite='{evalRun.Metadata.Suite}'.");
            }

            if (!string.Equals(evalRun.Metadata.Map, "both", StringComparison.OrdinalIgnoreCase))
            {
                return new PromotionVerdict(
                    Promoted: false,
                    SlotKey: candidate.SlotKey,
                    CandidateBotId: candidate.BotId,
                    IncumbentBotId: incumbent.BotId,
                    Suite: suite,
                    StrictCpu: strictCpu,
                    MinLift: minLift,
                    CandidateConservativeScore: candCons,
                    IncumbentConservativeScore: incCons,
                    ConservativeLift: lift,
                    CandidateElo: candElo,
                    IncumbentElo: incElo,
                    CandidateMatches: candMatches,
                    Disqualified: candDq,
                    Reason: $"Promotion gate requires full Eval map mix ('both'); received run.Metadata.Map='{evalRun.Metadata.Map}'.");
            }

            if (!strictCpu || !evalRun.Metadata.StrictCpu)
            {
                return new PromotionVerdict(
                    Promoted: false,
                    SlotKey: candidate.SlotKey,
                    CandidateBotId: candidate.BotId,
                    IncumbentBotId: incumbent.BotId,
                    Suite: suite,
                    StrictCpu: strictCpu && evalRun.Metadata.StrictCpu,
                    MinLift: minLift,
                    CandidateConservativeScore: candCons,
                    IncumbentConservativeScore: incCons,
                    ConservativeLift: lift,
                    CandidateElo: candElo,
                    IncumbentElo: incElo,
                    CandidateMatches: candMatches,
                    Disqualified: candDq,
                    Reason: $"Promotion gate requires StrictCpu=true on both gate and run metadata (arg={strictCpu}, run.Metadata.StrictCpu={evalRun.Metadata.StrictCpu}).");
            }

            if (candEntry is null)
            {
                return new PromotionVerdict(
                    Promoted: false,
                    SlotKey: candidate.SlotKey,
                    CandidateBotId: candidate.BotId,
                    IncumbentBotId: incumbent.BotId,
                    Suite: suite,
                    StrictCpu: strictCpu,
                    MinLift: minLift,
                    CandidateConservativeScore: 0.0,
                    IncumbentConservativeScore: incCons,
                    ConservativeLift: double.NegativeInfinity,
                    CandidateElo: 0.0,
                    IncumbentElo: incElo,
                    CandidateMatches: 0,
                    Disqualified: true,
                    Reason: $"Candidate '{candidate.BotId}' not present in Eval leaderboard.");
            }

            if (incEntry is null)
            {
                return new PromotionVerdict(
                    Promoted: false,
                    SlotKey: candidate.SlotKey,
                    CandidateBotId: candidate.BotId,
                    IncumbentBotId: incumbent.BotId,
                    Suite: suite,
                    StrictCpu: strictCpu,
                    MinLift: minLift,
                    CandidateConservativeScore: candCons,
                    IncumbentConservativeScore: incCons,
                    ConservativeLift: double.NegativeInfinity,
                    CandidateElo: candElo,
                    IncumbentElo: incElo,
                    CandidateMatches: candMatches,
                    Disqualified: candDq,
                    Reason: $"Incumbent '{incumbent.BotId}' not present in Eval leaderboard for head-to-head comparison.");
            }

            if (candEntry.Disqualified)
            {
                return new PromotionVerdict(
                    Promoted: false,
                    SlotKey: candidate.SlotKey,
                    CandidateBotId: candidate.BotId,
                    IncumbentBotId: incumbent.BotId,
                    Suite: suite,
                    StrictCpu: strictCpu,
                    MinLift: minLift,
                    CandidateConservativeScore: candCons,
                    IncumbentConservativeScore: incCons,
                    ConservativeLift: lift,
                    CandidateElo: candElo,
                    IncumbentElo: incElo,
                    CandidateMatches: candMatches,
                    Disqualified: true,
                    Reason: $"Candidate '{candidate.BotId}' disqualified ({candEntry.Status}, {candEntry.AvgCpuMsPerTick:F4} ms/tick).");
            }

            if (candEntry.Matches < minMatches)
            {
                return new PromotionVerdict(
                    Promoted: false,
                    SlotKey: candidate.SlotKey,
                    CandidateBotId: candidate.BotId,
                    IncumbentBotId: incumbent.BotId,
                    Suite: suite,
                    StrictCpu: strictCpu,
                    MinLift: minLift,
                    CandidateConservativeScore: candCons,
                    IncumbentConservativeScore: incCons,
                    ConservativeLift: lift,
                    CandidateElo: candElo,
                    IncumbentElo: incElo,
                    CandidateMatches: candMatches,
                    Disqualified: false,
                    Reason: $"Insufficient Eval matches for '{candidate.BotId}': {candEntry.Matches} < required {minMatches}.");
            }

            var completionFailures = CheckPerMapCompletion(evalRun.Fixtures);

            if (completionFailures.Count > 0)
            {
                return new PromotionVerdict(
                    Promoted: false,
                    SlotKey: candidate.SlotKey,
                    CandidateBotId: candidate.BotId,
                    IncumbentBotId: incumbent.BotId,
                    Suite: suite,
                    StrictCpu: strictCpu,
                    MinLift: minLift,
                    CandidateConservativeScore: candCons,
                    IncumbentConservativeScore: incCons,
                    ConservativeLift: lift,
                    CandidateElo: candElo,
                    IncumbentElo: incElo,
                    CandidateMatches: candMatches,
                    Disqualified: false,
                    Reason: string.Format(
                        CultureInfo.InvariantCulture,
                        "Insufficient match completion (< {0:P0}): {1}.",
                        MinCompletionRate,
                        string.Join(", ", completionFailures)));
            }

            if (lift < minLift)
            {
                return new PromotionVerdict(
                    Promoted: false,
                    SlotKey: candidate.SlotKey,
                    CandidateBotId: candidate.BotId,
                    IncumbentBotId: incumbent.BotId,
                    Suite: suite,
                    StrictCpu: strictCpu,
                    MinLift: minLift,
                    CandidateConservativeScore: candCons,
                    IncumbentConservativeScore: incCons,
                    ConservativeLift: lift,
                    CandidateElo: candElo,
                    IncumbentElo: incElo,
                    CandidateMatches: candMatches,
                    Disqualified: false,
                    Reason: string.Format(
                        CultureInfo.InvariantCulture,
                        "Conservative score lift {0:F3} < required minLift {1:F3} (cand={2:F3}, inc={3:F3}).",
                        lift, minLift, candCons, incCons));
            }

            return new PromotionVerdict(
                Promoted: true,
                SlotKey: candidate.SlotKey,
                CandidateBotId: candidate.BotId,
                IncumbentBotId: incumbent.BotId,
                Suite: suite,
                StrictCpu: strictCpu,
                MinLift: minLift,
                CandidateConservativeScore: candCons,
                IncumbentConservativeScore: incCons,
                ConservativeLift: lift,
                CandidateElo: candElo,
                IncumbentElo: incElo,
                CandidateMatches: candMatches,
                Disqualified: false,
                Reason: string.Format(
                    CultureInfo.InvariantCulture,
                    "PROMOTED on Eval: cand(u-3s)={0:F3} >= inc(u-3s)={1:F3} + {2:F3} (lift=+{3:F3}, Elo={4:F1} vs {5:F1}).",
                    candCons, incCons, minLift, lift, candElo, incElo));
        }

        internal static IReadOnlyList<string> CheckPerMapCompletion(IReadOnlyList<MatchFixtureResult> fixtures)
        {
            var failures = new List<string>(2);
            foreach (var mapKind in new[] { Core.ArenaMapKind.Desert, Core.ArenaMapKind.Sion })
            {
                int totalMap = 0;
                int completedMap = 0;
                for (int i = 0; i < fixtures.Count; i++)
                {
                    var fx = fixtures[i];
                    if (fx.Fixture.MapKind == mapKind)
                    {
                        totalMap++;
                        if (fx.EndReason == MatchEndReason.LastStanding)
                        {
                            completedMap++;
                        }
                    }
                }

                double rate = totalMap > 0 ? (double)completedMap / totalMap : 0.0;
                if (totalMap == 0 || rate < MinCompletionRate)
                {
                    failures.Add(string.Format(
                        CultureInfo.InvariantCulture,
                        "{0} {1}/{2} ({3:P1})",
                        mapKind, completedMap, totalMap, rate));
                }
            }
            return failures;
        }

        private static LeaderboardEntry? FindEntry(IReadOnlyList<LeaderboardEntry> entries, string botId)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (string.Equals(entries[i].BotId, botId, StringComparison.Ordinal))
                {
                    return entries[i];
                }
            }
            return null;
        }
    }

    public sealed class LeagueStore
    {
        public const int MaxEvalCohortSize = Core.MatchState.ContenderCount;
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

        private static readonly JsonSerializerOptions PrettyJson = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() }
        };

        private static readonly JsonSerializerOptions CompactJson = new()
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() }
        };

        public LeagueStore(string leagueDir)
        {
            if (string.IsNullOrWhiteSpace(leagueDir))
            {
                throw new ArgumentException("League directory cannot be empty.", nameof(leagueDir));
            }
            LeagueDir = Path.GetFullPath(leagueDir);
        }

        public string LeagueDir { get; }
        public string ChampionsPath => Path.Combine(LeagueDir, "champions.json");
        public string HypothesesPath => Path.Combine(LeagueDir, "hypotheses.ndjson");
        public string BalanceTelemetryPath => Path.Combine(LeagueDir, "balance_telemetry.ndjson");
        public string CandidatesDir => Path.Combine(LeagueDir, "candidates");
        public string RunsDir => Path.Combine(LeagueDir, "runs");
        private string LockPath => Path.Combine(LeagueDir, ".league.lock");

        public LeagueRosterState Initialize(bool overwrite = false)
        {
            Directory.CreateDirectory(LeagueDir);
            Directory.CreateDirectory(CandidatesDir);
            Directory.CreateDirectory(RunsDir);

            return WithFileLock(() =>
            {
                if (!overwrite && File.Exists(ChampionsPath))
                {
                    return ReadRosterUnsafe();
                }

                string nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                var champions = new Dictionary<string, ChampionSlot>(StringComparer.Ordinal);
                foreach (var preset in StarterPresets.All)
                {
                    string slotKey = $"{preset.ArchitectureId}__{preset.StrategyId}";
                    string cfgJson = BrainArchitectureRegistry.SerializeConfig(preset.Config);
                    champions[slotKey] = new ChampionSlot(
                        SlotKey: slotKey,
                        ArchitectureId: preset.ArchitectureId,
                        StrategyId: preset.StrategyId,
                        BotId: preset.BotId,
                        ConfigJson: cfgJson,
                        PromotedUtc: nowUtc,
                        EvalRunId: "starter_seed",
                        ConservativeScore: 0.0,
                        Elo: 1200.0,
                        Mu: 25.0,
                        Sigma: 25.0 / 3.0,
                        History: new List<ChampionHistoryEntry>());
                }

                var roster = new LeagueRosterState(1, nowUtc, champions);
                WriteRosterAtomicUnsafe(roster);
                if (!File.Exists(HypothesesPath))
                {
                    File.WriteAllText(HypothesesPath, string.Empty, Utf8NoBom);
                }
                return roster;
            });
        }

        public LeagueRosterState LoadRoster()
        {
            return WithFileLock(() =>
            {
                if (!File.Exists(ChampionsPath))
                {
                    throw new FileNotFoundException($"League roster not initialized at '{ChampionsPath}'. Run 'league init' first.");
                }
                return ReadRosterUnsafe();
            });
        }

        public static BotCandidateSpec ValidateCandidate(BotCandidateSpec spec)
        {
            ArgumentNullException.ThrowIfNull(spec);
            if (!BotRegistry.IsValidBotId(spec.BotId))
            {
                throw new ArgumentException($"Invalid candidate botId '{spec.BotId}'. Must match ^[a-z0-9_]+$.");
            }
            if (string.IsNullOrWhiteSpace(spec.ArchitectureId))
            {
                throw new ArgumentException("Candidate architectureId is required.");
            }
            if (string.IsNullOrWhiteSpace(spec.StrategyId))
            {
                throw new ArgumentException("Candidate strategyId is required.");
            }
            if (string.IsNullOrWhiteSpace(spec.ConfigJson))
            {
                throw new ArgumentException("Candidate configJson is required.");
            }

            // Fail loudly on incompatible (ArchitectureId, StrategyId), unknown JSON fields, NaNs, or out-of-range params
            _ = BrainArchitectureRegistry.CreateConfiguredBrain(spec.BotId, spec.ArchitectureId, spec.StrategyId, spec.ConfigJson);
            return spec;
        }

        public static BotCandidateSpec LoadCandidateFile(string candidatePath)
        {
            string fullPath = Path.GetFullPath(candidatePath);
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException($"Candidate file not found: '{fullPath}'.", fullPath);
            }

            string raw = File.ReadAllText(fullPath, Encoding.UTF8);
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new ArgumentException("Candidate JSON root must be an object.");
            }

            string botId = GetRequiredString(root, "botId");
            string archId = GetRequiredString(root, "architectureId");
            string stratId = GetRequiredString(root, "strategyId");

            string configJson;
            if (root.TryGetProperty("configJson", out var cfgJsonProp) && cfgJsonProp.ValueKind == JsonValueKind.String)
            {
                configJson = cfgJsonProp.GetString()!;
            }
            else if (root.TryGetProperty("config", out var cfgObjProp) && cfgObjProp.ValueKind == JsonValueKind.Object)
            {
                configJson = cfgObjProp.GetRawText();
            }
            else
            {
                throw new ArgumentException("Candidate JSON must contain either 'config' (object) or 'configJson' (string).");
            }

            var spec = new BotCandidateSpec(
                BotId: botId,
                ArchitectureId: archId,
                StrategyId: stratId,
                ConfigJson: configJson,
                ParentChampionId: TryGetOptionalString(root, "parentChampionId"),
                Hypothesis: TryGetOptionalString(root, "hypothesis"),
                AuthorAgent: TryGetOptionalString(root, "authorAgent"),
                CreatedUtc: TryGetOptionalString(root, "createdUtc") ?? DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));

            return ValidateCandidate(spec);
        }

        public string SaveCandidate(BotCandidateSpec spec)
        {
            ValidateCandidate(spec);
            Directory.CreateDirectory(CandidatesDir);
            string path = Path.Combine(CandidatesDir, $"{spec.BotId}.json");
            WriteTextAtomic(path, JsonSerializer.Serialize(spec, PrettyJson));
            return path;
        }

        public void AppendHypothesis(HypothesisRecord record)
        {
            ArgumentNullException.ThrowIfNull(record);
            Directory.CreateDirectory(LeagueDir);
            WithFileLock(() =>
            {
                string line = JsonSerializer.Serialize(record, CompactJson) + "\n";
                File.AppendAllText(HypothesesPath, line, Utf8NoBom);
                return 0;
            });
        }

        public IReadOnlyList<HypothesisRecord> ReadHypotheses()
        {
            return WithFileLock(() =>
            {
                var list = new List<HypothesisRecord>();
                if (!File.Exists(HypothesesPath))
                {
                    return (IReadOnlyList<HypothesisRecord>)list;
                }
                foreach (string line in File.ReadLines(HypothesesPath, Encoding.UTF8))
                {
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }
                    var rec = JsonSerializer.Deserialize<HypothesisRecord>(line, CompactJson);
                    if (rec is not null)
                    {
                        list.Add(rec);
                    }
                }
                return list;
            });
        }

        public (BenchmarkRunResult RunResult, PromotionVerdict? Verdict) EvaluateCandidate(
            BotCandidateSpec candidate,
            ArenaBenchOptions baseOptions,
            bool attemptPromote,
            double minLift = PromotionGate.DefaultMinConservativeLift,
            int minMatches = PromotionGate.DefaultMinEvalMatches)
        {
            ValidateCandidate(candidate);
            var roster = LoadRoster();

            if (!roster.Champions.TryGetValue(candidate.SlotKey, out var incumbent))
            {
                throw new KeyNotFoundException(
                    $"No champion slot '{candidate.SlotKey}' found in league '{LeagueDir}'. Available slots: {string.Join(", ", roster.Champions.Keys)}.");
            }

            EnsureCandidateIdNotReserved(candidate, roster, incumbent);

            string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string uniqueSuffix = Guid.NewGuid().ToString("N")[..6];
            string runId = $"eval_{candidate.BotId}_{baseOptions.Suite.ToString().ToLowerInvariant()}_{stamp}_{uniqueSuffix}";
            string runDir = Path.Combine(RunsDir, runId);
            Directory.CreateDirectory(runDir);

            // Build focused head-to-head roster strictly capped at MaxEvalCohortSize (12):
            // candidate + incumbent + frozen anchors + diverse active rival champions (zero >12 subsetting!)
            var botIds = new List<string>(MaxEvalCohortSize) { candidate.BotId, incumbent.BotId };
            var metaOverrides = new Dictionary<string, (string Arch, string Strat)>(StringComparer.Ordinal)
            {
                [candidate.BotId] = (candidate.ArchitectureId, candidate.StrategyId),
                [incumbent.BotId] = (incumbent.ArchitectureId, incumbent.StrategyId)
            };

            var factories = new Dictionary<string, Func<IBotBrain>>(StringComparer.Ordinal)
            {
                [candidate.BotId] = () => BrainArchitectureRegistry.CreateConfiguredBrain(candidate.BotId, candidate.ArchitectureId, candidate.StrategyId, candidate.ConfigJson),
                [incumbent.BotId] = () => BrainArchitectureRegistry.CreateConfiguredBrain(incumbent.BotId, incumbent.ArchitectureId, incumbent.StrategyId, incumbent.ConfigJson)
            };

            AddAnchorEntriesToCohort(botIds, factories, metaOverrides, MaxEvalCohortSize);
            AddDiverseRivalChampionsToCohort(roster, botIds, factories, metaOverrides, MaxEvalCohortSize);

            var runOptions = baseOptions with
            {
                StrictCpu = attemptPromote || baseOptions.StrictCpu,
                RunId = runId,
                WriteJsonArtifact = true,
                OutputJsonPath = Path.Combine(runDir, "report.json"),
                TelemetryNdjsonPath = Path.Combine(runDir, "matches.ndjson"),
                BalanceNdjsonPath = BalanceTelemetryPath,
                BalanceLockPath = LockPath
            };

            SaveCandidate(candidate);

            var runResult = ArenaBenchRunner.Run(
                runOptions,
                explicitBotIds: botIds,
                customBrainFactory: id => factories.TryGetValue(id, out var f) ? f() : BotRegistry.Create(id),
                botMetaOverrides: metaOverrides);

            PromotionVerdict? verdict = null;
            if (attemptPromote)
            {
                TryPromote(
                    candidate,
                    runResult,
                    runOptions.Suite,
                    runOptions.StrictCpu,
                    minLift,
                    runId,
                    out var v,
                    minMatches);
                verdict = v;
            }
            else
            {
                RecordDevMeasurement(candidate, incumbent, runResult, runId);
            }

            return (runResult, verdict);
        }

        public BenchmarkRunResult EvaluateBatchDev(
            IReadOnlyList<BotCandidateSpec> candidates,
            ArenaBenchOptions baseOptions,
            string authorAgent = "evolution_engine")
        {
            ArgumentNullException.ThrowIfNull(candidates);
            ArgumentNullException.ThrowIfNull(baseOptions);
            if (candidates.Count == 0 || candidates.Count > 4)
            {
                throw new ArgumentOutOfRangeException(nameof(candidates), "EvaluateBatchDev accepts 1..4 candidates per batch.");
            }

            var roster = LoadRoster();
            string slotKey = candidates[0].SlotKey;
            if (!roster.Champions.TryGetValue(slotKey, out var incumbent))
            {
                throw new KeyNotFoundException($"No champion slot '{slotKey}' found in league '{LeagueDir}'.");
            }

            var botIds = new List<string>(MaxEvalCohortSize);
            var metaOverrides = new Dictionary<string, (string Arch, string Strat)>(StringComparer.Ordinal);
            var factories = new Dictionary<string, Func<IBotBrain>>(StringComparer.Ordinal);

            for (int i = 0; i < candidates.Count; i++)
            {
                var cand = candidates[i];
                ValidateCandidate(cand);
                if (!string.Equals(cand.SlotKey, slotKey, StringComparison.Ordinal))
                {
                    throw new ArgumentException($"All batch candidates must share SlotKey '{slotKey}' (saw '{cand.SlotKey}').", nameof(candidates));
                }
                EnsureCandidateIdNotReserved(cand, roster, incumbent);
                if (factories.ContainsKey(cand.BotId))
                {
                    throw new InvalidOperationException($"Duplicate candidate botId '{cand.BotId}' inside batch.");
                }

                var capturedCand = cand;
                botIds.Add(capturedCand.BotId);
                metaOverrides[capturedCand.BotId] = (capturedCand.ArchitectureId, capturedCand.StrategyId);
                factories[capturedCand.BotId] = () => BrainArchitectureRegistry.CreateConfiguredBrain(
                    capturedCand.BotId, capturedCand.ArchitectureId, capturedCand.StrategyId, capturedCand.ConfigJson);
            }

            botIds.Add(incumbent.BotId);
            metaOverrides[incumbent.BotId] = (incumbent.ArchitectureId, incumbent.StrategyId);
            factories[incumbent.BotId] = () => BrainArchitectureRegistry.CreateConfiguredBrain(
                incumbent.BotId, incumbent.ArchitectureId, incumbent.StrategyId, incumbent.ConfigJson);

            // Include core calibration anchors (v0_baseline, simple_tuned) first, then fill up to 12 with diverse rivals
            AddCoreAnchorsFirst(botIds, factories, metaOverrides, MaxEvalCohortSize);
            AddDiverseRivalChampionsToCohort(roster, botIds, factories, metaOverrides, MaxEvalCohortSize);

            string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string uniqueSuffix = Guid.NewGuid().ToString("N")[..6];
            string runId = $"devbatch_{slotKey}_{baseOptions.Suite.ToString().ToLowerInvariant()}_{stamp}_{uniqueSuffix}";
            string runDir = Path.Combine(RunsDir, runId);
            Directory.CreateDirectory(runDir);

            for (int i = 0; i < candidates.Count; i++)
            {
                SaveCandidate(candidates[i]);
            }

            var runOptions = baseOptions with
            {
                StrictCpu = true,
                RunId = runId,
                WriteJsonArtifact = true,
                OutputJsonPath = Path.Combine(runDir, "report.json"),
                TelemetryNdjsonPath = Path.Combine(runDir, "matches.ndjson"),
                BalanceNdjsonPath = BalanceTelemetryPath,
                BalanceLockPath = LockPath
            };

            var runResult = ArenaBenchRunner.Run(
                runOptions,
                explicitBotIds: botIds,
                customBrainFactory: id => factories.TryGetValue(id, out var f) ? f() : BotRegistry.Create(id),
                botMetaOverrides: metaOverrides);

            for (int i = 0; i < candidates.Count; i++)
            {
                var cand = candidates[i];
                RecordDevMeasurement(
                    cand with { AuthorAgent = cand.AuthorAgent ?? authorAgent },
                    incumbent,
                    runResult,
                    runId);
            }

            return runResult;
        }

        public void AppendInvalidHypothesisSafe(
            string candidatePath,
            string reason,
            string authorAgent = "operator")
        {
            try
            {
                if (!Directory.Exists(LeagueDir))
                {
                    return;
                }
                string baseId = SanitizeToken(Path.GetFileNameWithoutExtension(candidatePath));
                if (string.IsNullOrWhiteSpace(baseId))
                {
                    baseId = "invalid_candidate";
                }
                AppendHypothesis(new HypothesisRecord(
                    HypothesisId: BuildHypothesisId(authorAgent),
                    TimestampUtc: DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    AuthorAgent: authorAgent,
                    SlotKey: "invalid",
                    CandidateBotId: baseId,
                    ParentChampionId: null,
                    Hypothesis: $"Validation failed for '{Path.GetFileName(candidatePath)}'",
                    Status: "InvalidCandidate",
                    Reason: reason));
            }
            catch
            {
                // Best-effort audit logging only
            }
        }

        public bool TryPromote(
            BotCandidateSpec candidate,
            BenchmarkRunResult evalRun,
            BenchmarkSuite suite,
            bool strictCpu,
            double minLift,
            string evalRunId,
            out PromotionVerdict verdict,
            int minMatches = PromotionGate.DefaultMinEvalMatches)
        {
            ValidateCandidate(candidate);
            PromotionVerdict capturedVerdict = null!;

            bool promoted = WithFileLock(() =>
            {
                if (!File.Exists(ChampionsPath))
                {
                    throw new FileNotFoundException($"League roster not initialized at '{ChampionsPath}'.");
                }

                var roster = ReadRosterUnsafe();
                if (!roster.Champions.TryGetValue(candidate.SlotKey, out var incumbent))
                {
                    throw new KeyNotFoundException($"Unknown league slot '{candidate.SlotKey}'.");
                }

                var v = PromotionGate.Evaluate(candidate, incumbent, evalRun, suite, strictCpu, minLift, minMatches);
                capturedVerdict = v;

                string nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                LeaderboardEntry? candEntry = FindLeaderboardEntry(evalRun.Leaderboard, candidate.BotId);
                LeaderboardEntry? incEntry = FindLeaderboardEntry(evalRun.Leaderboard, incumbent.BotId);

                if (v.Promoted && candEntry is not null)
                {
                    double histCons = incumbent.ConservativeScore != 0.0
                        ? incumbent.ConservativeScore
                        : incumbent.Mu - 3.0 * incumbent.Sigma;
                    if (double.IsFinite(incumbent.Mu) && double.IsFinite(incumbent.Sigma) &&
                        Math.Abs(histCons - (incumbent.Mu - 3.0 * incumbent.Sigma)) > 1e-4)
                    {
                        histCons = incumbent.Mu - 3.0 * incumbent.Sigma;
                    }

                    var history = new List<ChampionHistoryEntry>(incumbent.History)
                    {
                        new ChampionHistoryEntry(
                            BotId: incumbent.BotId,
                            ArchitectureId: incumbent.ArchitectureId,
                            StrategyId: incumbent.StrategyId,
                            ConfigJson: incumbent.ConfigJson,
                            PromotedUtc: incumbent.PromotedUtc,
                            ReplacedUtc: nowUtc,
                            EvalRunId: incumbent.EvalRunId,
                            ConservativeScore: histCons,
                            Elo: incumbent.Elo,
                            Mu: incumbent.Mu,
                            Sigma: incumbent.Sigma)
                    };

                    roster.Champions[candidate.SlotKey] = new ChampionSlot(
                        SlotKey: candidate.SlotKey,
                        ArchitectureId: candidate.ArchitectureId,
                        StrategyId: candidate.StrategyId,
                        BotId: candidate.BotId,
                        ConfigJson: candidate.ConfigJson,
                        PromotedUtc: nowUtc,
                        EvalRunId: evalRunId,
                        ConservativeScore: candEntry.ConservativeScore,
                        Elo: candEntry.Elo,
                        Mu: candEntry.Mu,
                        Sigma: candEntry.Sigma,
                        History: history);

                    WriteRosterAtomicUnsafe(roster with { UpdatedUtc = nowUtc });
                }
                else if (suite == BenchmarkSuite.Eval &&
                    strictCpu &&
                    evalRun.Metadata.StrictCpu &&
                    string.Equals(evalRun.Metadata.Suite, "eval", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(evalRun.Metadata.Map, "both", StringComparison.OrdinalIgnoreCase) &&
                    incEntry is not null &&
                    !incEntry.Disqualified &&
                    incEntry.Matches >= minMatches &&
                    PromotionGate.CheckPerMapCompletion(evalRun.Fixtures).Count == 0 &&
                    double.IsFinite(incEntry.Elo) &&
                    double.IsFinite(incEntry.Mu) &&
                    double.IsFinite(incEntry.Sigma) &&
                    double.IsFinite(incEntry.ConservativeScore))
                {
                    // Record fresh held-out Eval measurement on a defending incumbent without
                    // altering BotId, ConfigJson, PromotedUtc, or promotion History.
                    roster.Champions[candidate.SlotKey] = incumbent with
                    {
                        EvalRunId = evalRunId,
                        ConservativeScore = incEntry.ConservativeScore,
                        Elo = incEntry.Elo,
                        Mu = incEntry.Mu,
                        Sigma = incEntry.Sigma
                    };
                    WriteRosterAtomicUnsafe(roster with { UpdatedUtc = nowUtc });
                }

                var hyp = new HypothesisRecord(
                    HypothesisId: BuildHypothesisId(candidate.AuthorAgent),
                    TimestampUtc: nowUtc,
                    AuthorAgent: candidate.AuthorAgent ?? "operator",
                    SlotKey: candidate.SlotKey,
                    CandidateBotId: candidate.BotId,
                    ParentChampionId: candidate.ParentChampionId ?? incumbent.BotId,
                    Hypothesis: candidate.Hypothesis ?? "(none)",
                    Status: v.Promoted ? "EvalPromoted" : "EvalRejected",
                    DevRunId: null,
                    EvalRunId: evalRunId,
                    CandidateConservativeScore: v.CandidateConservativeScore,
                    IncumbentConservativeScore: v.IncumbentConservativeScore,
                    ConservativeLift: v.ConservativeLift,
                    CandidateElo: v.CandidateElo,
                    IncumbentElo: v.IncumbentElo,
                    AvgDamageDealt: candEntry?.AvgDamageDealt ?? 0.0,
                    AvgDamageTaken: candEntry?.AvgDamageTaken ?? 0.0,
                    AvgHeatStalls: candEntry?.AvgHeatStalls ?? 0.0,
                    AvgSalvagePickups: candEntry?.AvgSalvagePickups ?? 0.0,
                    RingDeathPct: candEntry?.RingDeathPct ?? 0.0,
                    AvgEngagementRangeM: candEntry?.AvgEngagementRangeM ?? 0.0,
                    AvgCpuMsPerTick: candEntry?.AvgCpuMsPerTick ?? 0.0,
                    Reason: v.Reason);

                File.AppendAllText(HypothesesPath, JsonSerializer.Serialize(hyp, CompactJson) + "\n", Utf8NoBom);
                return v.Promoted;
            });

            verdict = capturedVerdict;
            return promoted;
        }

        private void RecordDevMeasurement(
            BotCandidateSpec candidate,
            ChampionSlot incumbent,
            BenchmarkRunResult runResult,
            string devRunId)
        {
            var candEntry = FindLeaderboardEntry(runResult.Leaderboard, candidate.BotId);
            var incEntry = FindLeaderboardEntry(runResult.Leaderboard, incumbent.BotId);
            double candCons = candEntry?.ConservativeScore ?? 0.0;
            double incCons = incEntry?.ConservativeScore ?? incumbent.ConservativeScore;

            AppendHypothesis(new HypothesisRecord(
                HypothesisId: BuildHypothesisId(candidate.AuthorAgent),
                TimestampUtc: DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                AuthorAgent: candidate.AuthorAgent ?? "operator",
                SlotKey: candidate.SlotKey,
                CandidateBotId: candidate.BotId,
                ParentChampionId: candidate.ParentChampionId ?? incumbent.BotId,
                Hypothesis: candidate.Hypothesis ?? "(none)",
                Status: "DevMeasured",
                DevRunId: devRunId,
                EvalRunId: null,
                CandidateConservativeScore: candCons,
                IncumbentConservativeScore: incCons,
                ConservativeLift: candCons - incCons,
                CandidateElo: candEntry?.Elo ?? 0.0,
                IncumbentElo: incEntry?.Elo ?? incumbent.Elo,
                AvgDamageDealt: candEntry?.AvgDamageDealt ?? 0.0,
                AvgDamageTaken: candEntry?.AvgDamageTaken ?? 0.0,
                AvgHeatStalls: candEntry?.AvgHeatStalls ?? 0.0,
                AvgSalvagePickups: candEntry?.AvgSalvagePickups ?? 0.0,
                RingDeathPct: candEntry?.RingDeathPct ?? 0.0,
                AvgEngagementRangeM: candEntry?.AvgEngagementRangeM ?? 0.0,
                AvgCpuMsPerTick: candEntry?.AvgCpuMsPerTick ?? 0.0,
                Reason: $"Measured on {runResult.Metadata.Suite} (non-promoting)."));
        }

        public static string FormatRosterMarkdown(LeagueRosterState roster)
        {
            var sb = new StringBuilder(1024);
            sb.AppendLine($"# ArenaBench League Champions (updated `{roster.UpdatedUtc}`)");
            sb.AppendLine();
            sb.AppendLine("| SlotKey | Architecture | Strategy | Champion BotId | Cons(u-3s) | Elo | Mu | Sigma | History | EvalRunId |");
            sb.AppendLine("|---|---|---|---|---:|---:|---:|---:|---:|---|");

            var keys = new List<string>(roster.Champions.Keys);
            keys.Sort(StringComparer.Ordinal);
            foreach (string key in keys)
            {
                var c = roster.Champions[key];
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2} | {3} | {4:F2} | {5:F1} | {6:F2} | {7:F2} | {8} | {9} |",
                    c.SlotKey,
                    c.ArchitectureId,
                    c.StrategyId,
                    c.BotId,
                    c.ConservativeScore,
                    c.Elo,
                    c.Mu,
                    c.Sigma,
                    c.History.Count,
                    c.EvalRunId ?? "-"));
            }
            return sb.ToString();
        }

        private LeagueRosterState ReadRosterUnsafe()
        {
            string json = File.ReadAllText(ChampionsPath, Encoding.UTF8);
            var roster = JsonSerializer.Deserialize<LeagueRosterState>(json, PrettyJson);
            if (roster is null || roster.Champions is null)
            {
                throw new InvalidDataException($"Corrupt league roster at '{ChampionsPath}'.");
            }
            return roster;
        }

        private void WriteRosterAtomicUnsafe(LeagueRosterState roster)
        {
            WriteTextAtomic(ChampionsPath, JsonSerializer.Serialize(roster, PrettyJson));
        }

        internal static void WriteTextAtomic(string destPath, string content)
        {
            string? dir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
            string tmpPath = destPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmpPath, content, Utf8NoBom);
            File.Move(tmpPath, destPath, overwrite: true);
        }

        internal T WithLeagueLock<T>(Func<T> action) => WithFileLock(action);

        private static void EnsureCandidateIdNotReserved(
            BotCandidateSpec candidate,
            LeagueRosterState roster,
            ChampionSlot incumbent)
        {
            if (string.Equals(candidate.BotId, incumbent.BotId, StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Candidate botId '{candidate.BotId}' collides with active incumbent '{incumbent.BotId}'. Assign a new revision botId.");
            }

            if (string.Equals(candidate.BotId, "passive_idle", StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Candidate botId '{candidate.BotId}' is reserved for calibration bot 'passive_idle'.");
            }
            foreach (var entry in BotRegistry.AllEntries)
            {
                if ((entry.IsFrozenAnchor || entry.IsCalibration || string.Equals(entry.Id, BotRegistry.BaselineBotId, StringComparison.Ordinal)) &&
                    string.Equals(candidate.BotId, entry.Id, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Candidate botId '{candidate.BotId}' collides with reserved anchor/calibration bot '{entry.Id}'. Assign a unique revision botId.");
                }
            }
            foreach (var otherSlot in roster.Champions.Values)
            {
                if (string.Equals(candidate.BotId, otherSlot.BotId, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Candidate botId '{candidate.BotId}' collides with active champion '{otherSlot.BotId}' in slot '{otherSlot.SlotKey}'. Assign a unique revision botId.");
                }
            }
        }

        private static void AddCoreAnchorsFirst(
            List<string> botIds,
            Dictionary<string, Func<IBotBrain>> factories,
            Dictionary<string, (string Arch, string Strat)> metaOverrides,
            int maxCohortSize)
        {
            foreach (string anchorId in new[] { BotRegistry.BaselineBotId, "simple_tuned" })
            {
                if (botIds.Count >= maxCohortSize)
                {
                    return;
                }
                if (!factories.ContainsKey(anchorId) && BotRegistry.TryGetEntry(anchorId, out var entry))
                {
                    botIds.Add(entry.Id);
                    factories[entry.Id] = entry.Create;
                    metaOverrides[entry.Id] = (entry.ArchitectureId, entry.StrategyId);
                }
            }
        }

        private static void AddAnchorEntriesToCohort(
            List<string> botIds,
            Dictionary<string, Func<IBotBrain>> factories,
            Dictionary<string, (string Arch, string Strat)> metaOverrides,
            int maxCohortSize)
        {
            AddCoreAnchorsFirst(botIds, factories, metaOverrides, maxCohortSize);
            foreach (var anchor in BotRegistry.FrozenAnchorEntries)
            {
                if (botIds.Count >= maxCohortSize)
                {
                    break;
                }
                if (!factories.ContainsKey(anchor.Id))
                {
                    botIds.Add(anchor.Id);
                    factories[anchor.Id] = anchor.Create;
                    metaOverrides[anchor.Id] = (anchor.ArchitectureId, anchor.StrategyId);
                }
            }
        }

        private static void AddDiverseRivalChampionsToCohort(
            LeagueRosterState roster,
            List<string> botIds,
            Dictionary<string, Func<IBotBrain>> factories,
            Dictionary<string, (string Arch, string Strat)> metaOverrides,
            int maxCohortSize)
        {
            if (botIds.Count >= maxCohortSize)
            {
                return;
            }

            // Group rival champions by architecture in deterministic order and interleave round-robin
            // so capped cohorts always cover utility, goap, and behavior_tree opponents.
            var byArch = new Dictionary<string, List<ChampionSlot>>(StringComparer.Ordinal);
            foreach (var slot in roster.Champions.Values)
            {
                if (factories.ContainsKey(slot.BotId))
                {
                    continue;
                }
                if (!byArch.TryGetValue(slot.ArchitectureId, out var list))
                {
                    list = new List<ChampionSlot>();
                    byArch[slot.ArchitectureId] = list;
                }
                list.Add(slot);
            }

            foreach (var list in byArch.Values)
            {
                list.Sort(static (a, b) =>
                {
                    int eloCmp = b.Elo.CompareTo(a.Elo);
                    return eloCmp != 0 ? eloCmp : string.CompareOrdinal(a.SlotKey, b.SlotKey);
                });
            }

            var archOrder = new List<string>();
            foreach (string preferred in new[] { BrainArchitectureId.Utility, BrainArchitectureId.Goap, BrainArchitectureId.BehaviorTree })
            {
                if (byArch.ContainsKey(preferred))
                {
                    archOrder.Add(preferred);
                }
            }
            var extraArchs = new List<string>();
            foreach (string arch in byArch.Keys)
            {
                if (!archOrder.Contains(arch))
                {
                    extraArchs.Add(arch);
                }
            }
            extraArchs.Sort(StringComparer.Ordinal);
            archOrder.AddRange(extraArchs);

            int round = 0;
            bool addedAny = true;
            while (botIds.Count < maxCohortSize && addedAny)
            {
                addedAny = false;
                for (int i = 0; i < archOrder.Count && botIds.Count < maxCohortSize; i++)
                {
                    var list = byArch[archOrder[i]];
                    if (round < list.Count)
                    {
                        var captured = list[round];
                        if (!factories.ContainsKey(captured.BotId))
                        {
                            botIds.Add(captured.BotId);
                            factories[captured.BotId] = () => BrainArchitectureRegistry.CreateConfiguredBrain(
                                captured.BotId, captured.ArchitectureId, captured.StrategyId, captured.ConfigJson);
                            metaOverrides[captured.BotId] = (captured.ArchitectureId, captured.StrategyId);
                        }
                        addedAny = true;
                    }
                }
                round++;
            }
        }

        private T WithFileLock<T>(Func<T> action)
        {
            Directory.CreateDirectory(LeagueDir);
            const int maxAttempts = 200;
            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                try
                {
                    using var lockStream = new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    return action();
                }
                catch (IOException) when (attempt + 1 < maxAttempts)
                {
                    Thread.Sleep(25);
                }
            }
            throw new TimeoutException($"Timed out acquiring league lock '{LockPath}'.");
        }

        private static string BuildHypothesisId(string? authorAgent)
        {
            string agent = string.IsNullOrWhiteSpace(authorAgent) ? "op" : SanitizeToken(authorAgent);
            string ts = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string seq = Guid.NewGuid().ToString("N")[..6];
            return $"hyp_{ts}_{agent}_{seq}";
        }

        private static string SanitizeToken(string value)
        {
            var sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length && sb.Length < 16; i++)
            {
                char c = char.ToLowerInvariant(value[i]);
                if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_')
                {
                    sb.Append(c);
                }
            }
            return sb.Length > 0 ? sb.ToString() : "op";
        }

        private static LeaderboardEntry? FindLeaderboardEntry(IReadOnlyList<LeaderboardEntry> entries, string botId)
        {
            for (int i = 0; i < entries.Count; i++)
            {
                if (string.Equals(entries[i].BotId, botId, StringComparison.Ordinal))
                {
                    return entries[i];
                }
            }
            return null;
        }

        private static string GetRequiredString(JsonElement obj, string prop)
        {
            if (!obj.TryGetProperty(prop, out var el) || el.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(el.GetString()))
            {
                throw new ArgumentException($"Candidate JSON missing required string property '{prop}'.");
            }
            return el.GetString()!;
        }

        private static string? TryGetOptionalString(JsonElement obj, string prop)
        {
            if (obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
            {
                return el.GetString();
            }
            return null;
        }
    }
}
