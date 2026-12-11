using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using RustToDust.ArenaBench.League;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Contracts;

namespace RustToDust.ArenaBench.Evolution
{
    public sealed record EvolutionOptions
    {
        public string LeagueDir { get; init; } = Path.Combine(Environment.CurrentDirectory, "league");
        public int Threads { get; init; } = Environment.ProcessorCount;
        public int Iterations { get; init; } = 0; // 0 = continuous loop
        public int BatchSize { get; init; } = 4;
        public BenchmarkSuite DevSuite { get; init; } = BenchmarkSuite.Dev;
        public int DevMirrors { get; init; } = 2;
        public int EvalMirrors { get; init; } = 3;
        public double MinLift { get; init; } = PromotionGate.DefaultMinConservativeLift;
        public double DevMinLift { get; init; } = 0.0;
        public string? SlotFilter { get; init; }
        public bool WithDrop { get; init; }
        public int Seed { get; init; } = 1337;
        public bool RunEvalPromotion { get; init; } = true;
        public float MaxSeconds { get; init; } = BenchClock.MaxSeconds;
        public double CpuBudgetMs { get; init; } = 0.25;
    }

    public sealed record SlotEvolutionState(
        string SlotKey,
        string LastChampionBotId,
        double[] MeanNormalized,
        double[] DiagSigma,
        int Iteration,
        int NextHypSeq,
        int ConsecRejects,
        int Evaluations,
        int Promotions,
        int DevWins,
        string LastUpdatedUtc);

    public sealed record EvolutionState(
        int SchemaVersion,
        int TotalBatches,
        string? LastSlotKey,
        string UpdatedUtc,
        Dictionary<string, SlotEvolutionState> Slots);

    public sealed record EvolutionIterationSummary(
        int BatchNumber,
        string SlotKey,
        string IncumbentBotId,
        string BestCandidateBotId,
        double BestDevConservativeScore,
        double IncumbentDevConservativeScore,
        double DevLift,
        bool AttemptedEvalPromotion,
        bool Promoted,
        PromotionVerdict? EvalVerdict);

    public sealed record TelemetryScars(
        double RingDeathPct,
        double AvgHeatStalls,
        double AvgDamageDealt,
        double AvgDamageTaken,
        double AvgSalvagePickups,
        bool HasData,
        double TimeoutPct = 0.0);

    public sealed class EvolutionEngine
    {
        private static readonly JsonSerializerOptions PrettyJson = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };

        public const double DefaultSigma = 0.18;
        public const double MinSigma = 0.04;
        public const double MaxSigma = 0.32;
        public const int ReheatRejectInterval = 4;
        public const double ReheatSigmaFloor = 0.24;
        public const double CollapsedSigmaReheatThreshold = 0.08;
        public const double PostPromotionSigmaFloor = 0.14;
        public const double MinSlotShareRatio = 0.60;
        public const int MaxSlotBatchLag = 6;

        private readonly LeagueStore _store;

        public EvolutionEngine(LeagueStore store)
        {
            _store = store ?? throw new ArgumentNullException(nameof(store));
        }

        public string EvolverStatePath => Path.Combine(_store.LeagueDir, "evolver_state.json");

        public EvolutionState LoadOrInitializeState()
        {
            if (!File.Exists(_store.ChampionsPath))
            {
                _store.Initialize();
            }

            return _store.WithLeagueLock(() =>
            {
                var roster = JsonSerializer.Deserialize<LeagueRosterState>(
                    File.ReadAllText(_store.ChampionsPath, Encoding.UTF8),
                    PrettyJson)
                    ?? throw new InvalidDataException($"Corrupt league roster at '{_store.ChampionsPath}'.");

                if (File.Exists(EvolverStatePath))
                {
                    var loaded = JsonSerializer.Deserialize<EvolutionState>(File.ReadAllText(EvolverStatePath, Encoding.UTF8), PrettyJson);
                    if (loaded is not null && loaded.Slots is not null)
                    {
                        SyncSlotsWithRosterUnsafe(loaded, roster);
                        return loaded;
                    }
                }

                string nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                var fresh = new EvolutionState(
                    SchemaVersion: 1,
                    TotalBatches: 0,
                    LastSlotKey: null,
                    UpdatedUtc: nowUtc,
                    Slots: new Dictionary<string, SlotEvolutionState>(StringComparer.Ordinal));
                SyncSlotsWithRosterUnsafe(fresh, roster);
                WriteStateUnsafe(fresh);
                return fresh;
            });
        }

        public static string SelectNextSlot(
            LeagueRosterState roster,
            EvolutionState state,
            IReadOnlyList<HypothesisRecord> hypotheses,
            string? slotFilter = null)
        {
            ArgumentNullException.ThrowIfNull(roster);
            ArgumentNullException.ThrowIfNull(state);
            ArgumentNullException.ThrowIfNull(hypotheses);

            var candidates = new List<string>(roster.Champions.Keys);
            candidates.Sort(StringComparer.Ordinal);

            if (!string.IsNullOrWhiteSpace(slotFilter))
            {
                if (!roster.Champions.ContainsKey(slotFilter))
                {
                    throw new KeyNotFoundException($"Slot '{slotFilter}' not found in league roster.");
                }
                return slotFilter;
            }

            if (candidates.Count == 0)
            {
                throw new InvalidOperationException("League roster has zero champion slots.");
            }

            var hypCountBySlot = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < hypotheses.Count; i++)
            {
                string key = hypotheses[i].SlotKey;
                hypCountBySlot[key] = hypCountBySlot.GetValueOrDefault(key) + 1;
            }

            // 1. Cold-start pass: visit every untouched slot (0 evaluations, 0 history, 0 hypotheses) first.
            for (int i = 0; i < candidates.Count; i++)
            {
                string key = candidates[i];
                var champ = roster.Champions[key];
                int evals = state.Slots.TryGetValue(key, out var s) ? s.Evaluations : 0;
                int hyps = hypCountBySlot.GetValueOrDefault(key);
                if (evals == 0 && champ.History.Count == 0 && hyps == 0)
                {
                    return key;
                }
            }

            // 2. Fairness / starvation floor: no slot may fall below MinSlotShareRatio of average
            //    or lag the most-pulled slot by >= MaxSlotBatchLag batches (prevents 0-promotion starvation).
            if (candidates.Count > 1)
            {
                int totalSlotBatches = 0;
                int minBatches = int.MaxValue;
                int maxBatches = int.MinValue;
                string mostStarvedSlot = candidates[0];
                string oldestUpdatedUtc = string.Empty;

                for (int i = 0; i < candidates.Count; i++)
                {
                    string key = candidates[i];
                    state.Slots.TryGetValue(key, out var slotState);
                    int batches = slotState?.Evaluations ?? 0;
                    string updatedUtc = slotState?.LastUpdatedUtc ?? string.Empty;

                    totalSlotBatches += batches;
                    if (batches > maxBatches)
                    {
                        maxBatches = batches;
                    }

                    if (batches < minBatches ||
                        (batches == minBatches &&
                         (string.CompareOrdinal(updatedUtc, oldestUpdatedUtc) < 0 ||
                          (string.Equals(updatedUtc, oldestUpdatedUtc, StringComparison.Ordinal) &&
                           string.CompareOrdinal(key, mostStarvedSlot) < 0))))
                    {
                        minBatches = batches;
                        oldestUpdatedUtc = updatedUtc;
                        mostStarvedSlot = key;
                    }
                }

                double avgBatches = totalSlotBatches / (double)candidates.Count;
                int floorTarget = (int)Math.Floor(avgBatches * MinSlotShareRatio);
                if (minBatches < floorTarget || (maxBatches - minBatches) >= MaxSlotBatchLag)
                {
                    return mostStarvedSlot;
                }
            }

            // 3. Steady-state UCB1 bandit over Elo upside + promotion/Dev progress + exploration.
            double minElo = double.PositiveInfinity;
            double maxElo = double.NegativeInfinity;
            for (int i = 0; i < candidates.Count; i++)
            {
                double elo = roster.Champions[candidates[i]].Elo;
                if (elo < minElo) minElo = elo;
                if (elo > maxElo) maxElo = elo;
            }
            double eloSpan = Math.Max(100.0, maxElo - minElo);

            const double cUcb = 0.90;
            double logTerm = Math.Log(state.TotalBatches + 2.0);
            string bestSlot = candidates[0];
            double bestScore = double.NegativeInfinity;
            int bestBatches = int.MaxValue;

            for (int i = 0; i < candidates.Count; i++)
            {
                string key = candidates[i];
                var champ = roster.Champions[key];
                state.Slots.TryGetValue(key, out var slotState);

                int batches = slotState?.Evaluations ?? 0;
                int promotions = Math.Max(slotState?.Promotions ?? 0, champ.History.Count);
                int devWins = slotState?.DevWins ?? 0;
                int consecRejects = slotState?.ConsecRejects ?? 0;

                double normEloUpside = maxElo > minElo
                    ? Math.Clamp((maxElo - champ.Elo) / eloSpan, 0.0, 1.0)
                    : 0.5;
                double promoYield = 0.35 * (promotions + 0.5) / (batches + 1.0);
                double devYield = 0.20 * (devWins + 0.5) / (batches + 1.0);
                double ucb = cUcb * Math.Sqrt(logTerm / (batches + 1.0));
                double repeatDamping = string.Equals(key, state.LastSlotKey, StringComparison.Ordinal) && consecRejects >= 2
                    ? 0.15
                    : 0.0;
                double mildStagnationDamping = consecRejects >= 4
                    ? 0.04 * Math.Min(3, consecRejects - 3)
                    : 0.0;

                double score = 0.55 * normEloUpside + promoYield + devYield + ucb - repeatDamping - mildStagnationDamping;
                if (score > bestScore + 1e-12 ||
                    (Math.Abs(score - bestScore) <= 1e-12 &&
                     (batches < bestBatches || (batches == bestBatches && string.CompareOrdinal(key, bestSlot) < 0))))
                {
                    bestScore = score;
                    bestSlot = key;
                    bestBatches = batches;
                }
            }

            return bestSlot;
        }

        public static (double[] NextMean, double[] NextSigma, bool Reheated) ComputeNextDistribution(
            double[] currentSigma,
            double[] incumbentGenome,
            double[] recombinedMean,
            bool beatIncumbentOnDev,
            bool promoted,
            int nextConsecRejects)
        {
            ArgumentNullException.ThrowIfNull(currentSigma);
            ArgumentNullException.ThrowIfNull(incumbentGenome);
            ArgumentNullException.ThrowIfNull(recombinedMean);

            int dim = incumbentGenome.Length;
            var nextMean = new double[dim];
            var nextSigma = new double[dim];
            double sigmaSum = 0.0;
            for (int d = 0; d < dim; d++)
            {
                double s = d < currentSigma.Length && double.IsFinite(currentSigma[d])
                    ? currentSigma[d]
                    : DefaultSigma;
                nextSigma[d] = Math.Clamp(s, MinSigma, MaxSigma);
                sigmaSum += nextSigma[d];
            }
            double meanSigmaBefore = dim > 0 ? sigmaSum / dim : DefaultSigma;

            if (promoted)
            {
                Array.Copy(incumbentGenome, nextMean, dim);
                for (int d = 0; d < dim; d++)
                {
                    nextSigma[d] = Math.Clamp(Math.Max(nextSigma[d], PostPromotionSigmaFloor), MinSigma, MaxSigma);
                }
                return (nextMean, nextSigma, Reheated: false);
            }

            bool shouldReheat = nextConsecRejects >= ReheatRejectInterval &&
                (nextConsecRejects % ReheatRejectInterval == 0 || meanSigmaBefore < CollapsedSigmaReheatThreshold);

            if (shouldReheat)
            {
                for (int d = 0; d < dim; d++)
                {
                    double target = d < recombinedMean.Length && double.IsFinite(recombinedMean[d])
                        ? recombinedMean[d]
                        : incumbentGenome[d];
                    double blended = beatIncumbentOnDev
                        ? 0.50 * incumbentGenome[d] + 0.50 * target
                        : 0.80 * incumbentGenome[d] + 0.20 * target;
                    nextMean[d] = Math.Clamp(blended, 0.0, 1.0);
                    nextSigma[d] = Math.Clamp(Math.Max(nextSigma[d] * 1.65, ReheatSigmaFloor), MinSigma, MaxSigma);
                }
                return (nextMean, nextSigma, Reheated: true);
            }

            double sigmaScale = beatIncumbentOnDev ? 1.08 : 0.90;
            for (int d = 0; d < dim; d++)
            {
                double target = d < recombinedMean.Length && double.IsFinite(recombinedMean[d])
                    ? recombinedMean[d]
                    : incumbentGenome[d];
                nextMean[d] = Math.Clamp(target, 0.0, 1.0);
                nextSigma[d] = Math.Clamp(nextSigma[d] * sigmaScale, MinSigma, MaxSigma);
            }
            return (nextMean, nextSigma, Reheated: false);
        }

        public static double[] ComputeScarBiasVector(string architectureId, TelemetryScars scars)
        {
            var schema = StrategyConfigSchema.GetSchema(architectureId);
            var bias = new double[schema.Count];
            if (!scars.HasData)
            {
                return bias;
            }

            for (int i = 0; i < schema.Count; i++)
            {
                string name = schema[i].Name;
                double b = 0.0;

                if (scars.RingDeathPct > 4.0)
                {
                    if (name is "RingPanicBufferM" or "RingMarginM" or "RingEscapeMarginM") b += 0.85;
                    if (name is "ActionCostRingEscape") b -= 0.75;
                }

                if (scars.AvgHeatStalls > 0.15)
                {
                    if (name is "ThermalHoldRatio" or "ThermalResumeRatio" or "ThermalVentThreshold" or "ThermalPauseRatio") b -= 0.70;
                }
                else if (scars.AvgHeatStalls <= 0.01 && scars.AvgDamageDealt < 420.0)
                {
                    if (name is "ThermalHoldRatio" or "ThermalResumeRatio" or "ThermalVentThreshold" or "ThermalPauseRatio") b += 0.55;
                    if (name is "AggressivePushHpRatio") b += 0.50;
                    if (name is "ActionCostAssault") b -= 0.50;
                    if (name is "ActionCostVentInCover") b += 0.35;
                }

                if (scars.AvgSalvagePickups < 1.2)
                {
                    if (name is "ScavengeDesire" or "ChassisUpgradeWeight" or "TargetUpgradeCount" or "PatrolSweepRadiusRatio") b += 0.65;
                    if (name is "ActionCostScavenge" or "MinUpgradeChassisScore") b -= 0.60;
                }

                if (scars.AvgDamageTaken > scars.AvgDamageDealt * 1.1 && scars.AvgDamageTaken > 1.0)
                {
                    if (name is "OrdnanceDodgeWeight" or "PreferredRangeRatio" or "PreferRangeRatio" or "DodgeThreatRadiusM" or "CoverBreakHpRatio" or "EngageRangeRatio") b += 0.55;
                    if (name is "ActionCostFlank") b -= 0.45;
                }

                bias[i] = Math.Clamp(b, -1.0, 1.0);
            }

            return bias;
        }

        public List<(BotCandidateSpec Candidate, double[] NormalizedGenome)> ProposeBatch(
            ChampionSlot incumbent,
            SlotEvolutionState slotState,
            TelemetryScars scars,
            int batchSize,
            int seed,
            int totalBatches)
        {
            ArgumentNullException.ThrowIfNull(incumbent);
            ArgumentNullException.ThrowIfNull(slotState);

            int count = Math.Clamp(batchSize, 1, 4);
            var schema = StrategyConfigSchema.GetSchema(incumbent.ArchitectureId);
            int dim = schema.Count;

            double[] mean = slotState.MeanNormalized.Length == dim
                ? (double[])slotState.MeanNormalized.Clone()
                : StrategyConfigSchema.EncodeNormalized(
                    BrainArchitectureRegistry.ParseConfig(incumbent.ArchitectureId, incumbent.StrategyId, incumbent.ConfigJson));
            double[] sigma = slotState.DiagSigma.Length == dim
                ? (double[])slotState.DiagSigma.Clone()
                : CreateDefaultSigma(dim);

            double[] scarBias = ComputeScarBiasVector(incumbent.ArchitectureId, scars);
            double scarNorm = 0.0;
            for (int d = 0; d < dim; d++)
            {
                scarNorm += scarBias[d] * scarBias[d];
            }
            bool hasScars = scarNorm > 1e-6;
            string hypDesc = BuildHypothesisSummary(scars, count, slotState.Iteration + 1);

            var rng = new DeterministicRng(seed, incumbent.SlotKey, slotState.Iteration, totalBatches);
            var result = new List<(BotCandidateSpec, double[])>(count);
            var usedIds = new HashSet<string>(StringComparer.Ordinal);
            var roster = _store.LoadRoster();
            foreach (var s in roster.Champions.Values)
            {
                usedIds.Add(s.BotId);
            }
            foreach (var e in BotRegistry.AllEntries)
            {
                usedIds.Add(e.Id);
            }

            int seq = Math.Max(1, slotState.NextHypSeq);
            double[]? cachedMirrorZ = null;

            for (int i = 0; i < count; i++)
            {
                var vec = new double[dim];
                if (i == 0 && hasScars)
                {
                    // Direct scar-guided mean-shift probe
                    for (int d = 0; d < dim; d++)
                    {
                        double jitter = 0.25 * rng.NextGaussian();
                        vec[d] = Math.Clamp(mean[d] + sigma[d] * (0.75 * scarBias[d] + jitter), 0.0, 1.0);
                    }
                }
                else if (cachedMirrorZ is not null)
                {
                    // Antithetic mirrored sample for variance reduction
                    for (int d = 0; d < dim; d++)
                    {
                        double step = -cachedMirrorZ[d] + (hasScars ? 0.20 * scarBias[d] : 0.0);
                        vec[d] = Math.Clamp(mean[d] + sigma[d] * step, 0.0, 1.0);
                    }
                    cachedMirrorZ = null;
                }
                else
                {
                    var z = new double[dim];
                    for (int d = 0; d < dim; d++)
                    {
                        z[d] = rng.NextGaussian();
                        double step = z[d] + (hasScars ? 0.25 * scarBias[d] : 0.0);
                        vec[d] = Math.Clamp(mean[d] + sigma[d] * step, 0.0, 1.0);
                    }
                    if (i + 1 < count)
                    {
                        cachedMirrorZ = z;
                    }
                }

                IBotStrategyConfig cfg = StrategyConfigSchema.DecodeNormalized(
                    incumbent.ArchitectureId,
                    incumbent.StrategyId,
                    vec);
                double[] repairedVec = StrategyConfigSchema.EncodeNormalized(cfg);
                string cfgJson = BrainArchitectureRegistry.SerializeConfig(cfg);

                string botId = AllocateUniqueCandidateId(incumbent.SlotKey, ref seq, usedIds);
                var spec = new BotCandidateSpec(
                    BotId: botId,
                    ArchitectureId: incumbent.ArchitectureId,
                    StrategyId: incumbent.StrategyId,
                    ConfigJson: cfgJson,
                    ParentChampionId: incumbent.BotId,
                    Hypothesis: hypDesc,
                    AuthorAgent: "evolution_engine",
                    CreatedUtc: DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));

                result.Add((spec, repairedVec));
            }

            return result;
        }

        public IReadOnlyList<EvolutionIterationSummary> RunLoop(EvolutionOptions options, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(options);
            var summaries = new List<EvolutionIterationSummary>();

            if (!File.Exists(_store.ChampionsPath))
            {
                _store.Initialize();
            }

            int iteration = 0;
            while (!ct.IsCancellationRequested && (options.Iterations <= 0 || iteration < options.Iterations))
            {
                iteration++;
                var summary = RunSingleBatch(options);
                summaries.Add(summary);
                Console.Error.WriteLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "[EvolutionEngine] batch={0} slot={1} best={2} devCons={3:F3} vs inc={4:F3} (lift={5:+0.000;-0.000;0.000}) eval={6} promoted={7}",
                    summary.BatchNumber,
                    summary.SlotKey,
                    summary.BestCandidateBotId,
                    summary.BestDevConservativeScore,
                    summary.IncumbentDevConservativeScore,
                    summary.DevLift,
                    summary.AttemptedEvalPromotion,
                    summary.Promoted));
            }

            return summaries;
        }

        public EvolutionIterationSummary RunSingleBatch(EvolutionOptions options)
        {
            var roster = _store.LoadRoster();
            var state = LoadOrInitializeState();
            var hypotheses = _store.ReadHypotheses();

            string slotKey = SelectNextSlot(roster, state, hypotheses, options.SlotFilter);
            ChampionSlot incumbent = roster.Champions[slotKey];
            SlotEvolutionState slotState = state.Slots[slotKey];

            TelemetryScars scars = ExtractLatestTelemetryScars(incumbent, hypotheses);
            var batch = ProposeBatch(
                incumbent,
                slotState,
                scars,
                options.BatchSize,
                options.Seed,
                state.TotalBatches);

            var specs = new List<BotCandidateSpec>(batch.Count);
            var genomesByBotId = new Dictionary<string, double[]>(StringComparer.Ordinal);
            foreach (var (cand, genome) in batch)
            {
                specs.Add(cand);
                genomesByBotId[cand.BotId] = genome;
            }

            var devRun = _store.EvaluateBatchDev(
                specs,
                new ArenaBenchOptions
                {
                    Suite = options.DevSuite,
                    Mode = TournamentMode.Ffa,
                    Map = MapSelection.Both,
                    WithDrop = options.WithDrop,
                    Mirrors = Math.Max(1, options.DevMirrors),
                    MaxSeconds = options.MaxSeconds,
                    Threads = Math.Max(1, options.Threads),
                    StrictCpu = true,
                    CpuBudgetMs = options.CpuBudgetMs
                },
                authorAgent: "evolution_engine");

            LeaderboardEntry? incDev = FindEntry(devRun.Leaderboard, incumbent.BotId);
            double incDevCons = incDev?.ConservativeScore ?? incumbent.ConservativeScore;

            var rankedCands = new List<(LeaderboardEntry Entry, BotCandidateSpec Spec, double[] Genome)>(specs.Count);
            for (int i = 0; i < specs.Count; i++)
            {
                var spec = specs[i];
                var entry = FindEntry(devRun.Leaderboard, spec.BotId);
                if (entry is not null)
                {
                    rankedCands.Add((entry, spec, genomesByBotId[spec.BotId]));
                }
            }

            rankedCands.Sort(static (a, b) =>
            {
                int dqCmp = a.Entry.Disqualified.CompareTo(b.Entry.Disqualified);
                if (dqCmp != 0) return dqCmp;
                return b.Entry.ConservativeScore.CompareTo(a.Entry.ConservativeScore);
            });

            if (rankedCands.Count == 0)
            {
                throw new InvalidOperationException($"Dev batch returned no leaderboard entries for slot '{slotKey}'.");
            }

            var best = rankedCands[0];
            double devLift = best.Entry.ConservativeScore - incDevCons;
            bool beatIncumbentOnDev = !best.Entry.Disqualified && devLift > 0.0;

            // Update ES mean & diagonal sigma via rank-weighted (mu/mu_w, lambda) recombination
            double[] incGenome = StrategyConfigSchema.EncodeNormalized(
                BrainArchitectureRegistry.ParseConfig(incumbent.ArchitectureId, incumbent.StrategyId, incumbent.ConfigJson));
            int dim = incGenome.Length;
            double[] recombinedMean = new double[dim];

            int topK = Math.Max(1, (rankedCands.Count + 1) / 2);
            double weightSum = 0.0;
            for (int r = 0; r < topK; r++)
            {
                if (rankedCands[r].Entry.Disqualified)
                {
                    continue;
                }
                double w = Math.Log(topK + 1.0) - Math.Log(r + 1.0);
                weightSum += w;
                double[] g = rankedCands[r].Genome;
                for (int d = 0; d < dim; d++)
                {
                    recombinedMean[d] += w * g[d];
                }
            }

            if (weightSum > 1e-9)
            {
                for (int d = 0; d < dim; d++)
                {
                    recombinedMean[d] /= weightSum;
                    if (!beatIncumbentOnDev)
                    {
                        recombinedMean[d] = 0.55 * incGenome[d] + 0.45 * recombinedMean[d];
                    }
                    else
                    {
                        recombinedMean[d] = 0.20 * slotState.MeanNormalized[d] + 0.80 * recombinedMean[d];
                    }
                    recombinedMean[d] = Math.Clamp(recombinedMean[d], 0.0, 1.0);
                }
            }
            else
            {
                Array.Copy(incGenome, recombinedMean, dim);
            }

            // Held-out Eval promotion test if Dev wins (or cold-start slot within -1.0 buffer)
            double effectiveDevGate = incumbent.History.Count == 0 ? Math.Min(options.DevMinLift, -1.0) : options.DevMinLift;
            bool shouldAttemptEval = options.RunEvalPromotion && !best.Entry.Disqualified && devLift >= effectiveDevGate;
            PromotionVerdict? evalVerdict = null;
            bool promoted = false;

            if (shouldAttemptEval)
            {
                var (_, verdict) = _store.EvaluateCandidate(
                    best.Spec,
                    new ArenaBenchOptions
                    {
                        Suite = BenchmarkSuite.Eval,
                        Mode = TournamentMode.Ffa,
                        Map = MapSelection.Both,
                        WithDrop = options.WithDrop,
                        Mirrors = Math.Max(1, options.EvalMirrors),
                        MaxSeconds = options.MaxSeconds,
                        Threads = Math.Max(1, options.Threads),
                        StrictCpu = true,
                        CpuBudgetMs = options.CpuBudgetMs
                    },
                    attemptPromote: true,
                    minLift: options.MinLift,
                    minMatches: PromotionGate.DefaultMinEvalMatches);
                evalVerdict = verdict;
                promoted = verdict?.Promoted ?? false;
            }

            int updatedBatchCount = state.TotalBatches + 1;
            int nextConsecRejects = promoted ? 0 : slotState.ConsecRejects + 1;
            _store.WithLeagueLock(() =>
            {
                var latestRoster = JsonSerializer.Deserialize<LeagueRosterState>(
                    File.ReadAllText(_store.ChampionsPath, Encoding.UTF8), PrettyJson)!;
                var currentChamp = latestRoster.Champions[slotKey];
                double[] anchorGenome = promoted
                    ? StrategyConfigSchema.EncodeNormalized(
                        BrainArchitectureRegistry.ParseConfig(currentChamp.ArchitectureId, currentChamp.StrategyId, currentChamp.ConfigJson))
                    : incGenome;
                var (nextMean, nextSigma, _) = ComputeNextDistribution(
                    slotState.DiagSigma,
                    anchorGenome,
                    recombinedMean,
                    beatIncumbentOnDev,
                    promoted,
                    nextConsecRejects);

                string nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
                var updatedSlot = new SlotEvolutionState(
                    SlotKey: slotKey,
                    LastChampionBotId: currentChamp.BotId,
                    MeanNormalized: nextMean,
                    DiagSigma: nextSigma,
                    Iteration: slotState.Iteration + 1,
                    NextHypSeq: slotState.NextHypSeq + specs.Count,
                    ConsecRejects: nextConsecRejects,
                    Evaluations: slotState.Evaluations + 1,
                    Promotions: slotState.Promotions + (promoted ? 1 : 0),
                    DevWins: slotState.DevWins + (beatIncumbentOnDev ? 1 : 0),
                    LastUpdatedUtc: nowUtc);

                state.Slots[slotKey] = updatedSlot;
                var nextState = state with
                {
                    TotalBatches = updatedBatchCount,
                    LastSlotKey = slotKey,
                    UpdatedUtc = nowUtc
                };
                WriteStateUnsafe(nextState);
                return 0;
            });

            return new EvolutionIterationSummary(
                BatchNumber: updatedBatchCount,
                SlotKey: slotKey,
                IncumbentBotId: incumbent.BotId,
                BestCandidateBotId: best.Spec.BotId,
                BestDevConservativeScore: best.Entry.ConservativeScore,
                IncumbentDevConservativeScore: incDevCons,
                DevLift: devLift,
                AttemptedEvalPromotion: shouldAttemptEval,
                Promoted: promoted,
                EvalVerdict: evalVerdict);
        }

        internal TelemetryScars ExtractLatestTelemetryScars(ChampionSlot incumbent, IReadOnlyList<HypothesisRecord> hypotheses)
        {
            if (!string.IsNullOrWhiteSpace(incumbent.EvalRunId) &&
                !string.Equals(incumbent.EvalRunId, "starter_seed", StringComparison.Ordinal))
            {
                string reportPath = Path.Combine(_store.RunsDir, incumbent.EvalRunId, "report.json");
                if (TryReadLeaderboardEntryFromReport(reportPath, incumbent.BotId, out var entry, out double timeoutPct))
                {
                    return new TelemetryScars(
                        entry.RingDeathPct,
                        entry.AvgHeatStalls,
                        entry.AvgDamageDealt,
                        entry.AvgDamageTaken,
                        entry.AvgSalvagePickups,
                        HasData: true,
                        TimeoutPct: timeoutPct);
                }
            }

            for (int i = hypotheses.Count - 1; i >= 0; i--)
            {
                var h = hypotheses[i];
                if (string.Equals(h.SlotKey, incumbent.SlotKey, StringComparison.Ordinal) &&
                    h.AvgDamageDealt > 0.0)
                {
                    return new TelemetryScars(
                        h.RingDeathPct,
                        h.AvgHeatStalls,
                        h.AvgDamageDealt,
                        h.AvgDamageTaken,
                        h.AvgSalvagePickups,
                        HasData: true,
                        TimeoutPct: 0.0);
                }
            }

            return new TelemetryScars(0.0, 0.0, 0.0, 0.0, 0.0, HasData: false, TimeoutPct: 0.0);
        }

        private static bool TryReadLeaderboardEntryFromReport(string reportPath, string botId, out LeaderboardEntry entry, out double timeoutPct)
        {
            entry = null!;
            timeoutPct = 0.0;
            try
            {
                if (!File.Exists(reportPath))
                {
                    return false;
                }
                using var doc = JsonDocument.Parse(File.ReadAllText(reportPath, Encoding.UTF8));
                if (doc.RootElement.TryGetProperty("balance", out var bal) &&
                    bal.ValueKind == JsonValueKind.Object &&
                    bal.TryGetProperty("all", out var allScope) &&
                    allScope.ValueKind == JsonValueKind.Object &&
                    allScope.TryGetProperty("completion", out var comp) &&
                    comp.ValueKind == JsonValueKind.Object &&
                    comp.TryGetProperty("completionPct", out var compPctProp) &&
                    compPctProp.TryGetDouble(out double compPct))
                {
                    timeoutPct = Math.Clamp(100.0 - compPct, 0.0, 100.0);
                }
                else if (doc.RootElement.TryGetProperty("fixtures", out var fxArr) && fxArr.ValueKind == JsonValueKind.Array)
                {
                    int totalFx = 0;
                    int timedOutFx = 0;
                    foreach (var fx in fxArr.EnumerateArray())
                    {
                        totalFx++;
                        if (fx.TryGetProperty("endReason", out var erProp) &&
                            string.Equals(erProp.GetString(), nameof(MatchEndReason.Timeout), StringComparison.OrdinalIgnoreCase))
                        {
                            timedOutFx++;
                        }
                        else if (fx.TryGetProperty("timedOut", out var toProp) && toProp.ValueKind == JsonValueKind.True)
                        {
                            timedOutFx++;
                        }
                    }
                    if (totalFx > 0)
                    {
                        timeoutPct = 100.0 * timedOutFx / totalFx;
                    }
                }

                if (!doc.RootElement.TryGetProperty("leaderboard", out var lb) || lb.ValueKind != JsonValueKind.Array)
                {
                    return false;
                }
                foreach (var item in lb.EnumerateArray())
                {
                    if (item.TryGetProperty("botId", out var idProp) &&
                        string.Equals(idProp.GetString(), botId, StringComparison.Ordinal))
                    {
                        var parsed = JsonSerializer.Deserialize<LeaderboardEntry>(item.GetRawText(), PrettyJson);
                        if (parsed is not null)
                        {
                            entry = parsed;
                            return true;
                        }
                    }
                }
            }
            catch
            {
                // Best-effort scar extraction
            }
            return false;
        }

        private void SyncSlotsWithRosterUnsafe(EvolutionState state, LeagueRosterState roster)
        {
            string nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            foreach (var slot in roster.Champions.Values)
            {
                var cfg = BrainArchitectureRegistry.ParseConfig(slot.ArchitectureId, slot.StrategyId, slot.ConfigJson);
                double[] encoded = StrategyConfigSchema.EncodeNormalized(cfg);

                if (!state.Slots.TryGetValue(slot.SlotKey, out var existing) ||
                    existing.MeanNormalized.Length != encoded.Length ||
                    existing.DiagSigma.Length != encoded.Length)
                {
                    state.Slots[slot.SlotKey] = new SlotEvolutionState(
                        SlotKey: slot.SlotKey,
                        LastChampionBotId: slot.BotId,
                        MeanNormalized: encoded,
                        DiagSigma: CreateDefaultSigma(encoded.Length),
                        Iteration: existing?.Iteration ?? 0,
                        NextHypSeq: existing?.NextHypSeq ?? 1,
                        ConsecRejects: existing?.ConsecRejects ?? 0,
                        Evaluations: existing?.Evaluations ?? 0,
                        Promotions: existing?.Promotions ?? slot.History.Count,
                        DevWins: existing?.DevWins ?? 0,
                        LastUpdatedUtc: nowUtc);
                }
                else if (!string.Equals(existing.LastChampionBotId, slot.BotId, StringComparison.Ordinal))
                {
                    // Re-anchor mean when an external queue promotion replaces the slot champion
                    state.Slots[slot.SlotKey] = existing with
                    {
                        LastChampionBotId = slot.BotId,
                        MeanNormalized = encoded,
                        ConsecRejects = 0,
                        LastUpdatedUtc = nowUtc
                    };
                }
            }
        }

        private void WriteStateUnsafe(EvolutionState state)
        {
            LeagueStore.WriteTextAtomic(EvolverStatePath, JsonSerializer.Serialize(state, PrettyJson));
        }

        private string AllocateUniqueCandidateId(string slotKey, ref int seq, HashSet<string> usedIds)
        {
            string prefix = slotKey
                .Replace("behavior_tree__", "bt__", StringComparison.Ordinal);
            while (true)
            {
                string id = $"{prefix}_e{seq:D3}";
                seq++;
                string candFile = Path.Combine(_store.CandidatesDir, $"{id}.json");
                if (!usedIds.Contains(id) && !File.Exists(candFile))
                {
                    usedIds.Add(id);
                    return id;
                }
            }
        }

        internal static string BuildHypothesisSummary(TelemetryScars scars, int batchSize, int iteration)
        {
            if (!scars.HasData)
            {
                return $"Autonomous ES batch={batchSize} iter={iteration} cold-start exploration";
            }
            return string.Format(
                CultureInfo.InvariantCulture,
                "Autonomous ES batch={0} iter={1} (ringD={2:F1}%, timeout={3:F1}%, stalls={4:F2}, dmg={5:F0}/{6:F0}, pickups={7:F2})",
                batchSize,
                iteration,
                scars.RingDeathPct,
                scars.TimeoutPct,
                scars.AvgHeatStalls,
                scars.AvgDamageDealt,
                scars.AvgDamageTaken,
                scars.AvgSalvagePickups);
        }

        private static double[] CreateDefaultSigma(int dim)
        {
            var sigma = new double[dim];
            Array.Fill(sigma, DefaultSigma);
            return sigma;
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

        private struct DeterministicRng
        {
            private ulong _state;

            public DeterministicRng(int baseSeed, string slotKey, int iteration, int totalBatches)
            {
                unchecked
                {
                    ulong h = 0x9E3779B97F4A7C15UL ^ (uint)baseSeed;
                    for (int i = 0; i < slotKey.Length; i++)
                    {
                        h = (h ^ slotKey[i]) * 0xBF58476D1CE4E5B9UL;
                    }
                    h ^= (uint)iteration * 0x94D049BB133111EBUL;
                    h ^= (uint)totalBatches * 0xBF58476D1CE4E5B9UL;
                    _state = h == 0UL ? 0x9E3779B97F4A7C15UL : h;
                }
            }

            public double NextUnit()
            {
                unchecked
                {
                    _state += 0x9E3779B97F4A7C15UL;
                    ulong z = _state;
                    z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                    z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                    z ^= z >> 31;
                    return ((z >> 11) + 0.5) / (double)(1UL << 53);
                }
            }

            public double NextGaussian()
            {
                double u1 = Math.Clamp(NextUnit(), 1e-12, 1.0 - 1e-12);
                double u2 = NextUnit();
                return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
            }
        }
    }
}
