using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using RustToDust.ArenaBench.League;
using RustToDust.ArenaBench.Rating;
using RustToDust.ArenaBots;
using RustToDust.Core;
using RustToDust.Core.Bots;
using Ymir.Box3D;

namespace RustToDust.ArenaBench
{
    public sealed record ArenaBenchOptions
    {
        public BenchmarkSuite Suite { get; init; } = BenchmarkSuite.Dev;
        public string BotsArg { get; init; } = "all";
        public bool IncludeCalibration { get; init; }
        public TournamentMode Mode { get; init; } = TournamentMode.Ffa;
        public MapSelection Map { get; init; } = MapSelection.Both;
        public bool WithDrop { get; init; }
        public int Mirrors { get; init; } = 4;
        public float MaxSeconds { get; init; } = BenchClock.MaxSeconds;
        public int Threads { get; init; } = Environment.ProcessorCount;
        public bool StrictCpu { get; init; }
        public double CpuBudgetMs { get; init; } = 0.25;
        public string? OutputJsonPath { get; init; }
        public bool WriteJsonArtifact { get; init; } = true;
        public string? TelemetryNdjsonPath { get; init; }
        public string? BalanceNdjsonPath { get; init; }
        public string? BalanceLockPath { get; init; }
        public string? RunId { get; init; }
        public int? InspectSeed { get; init; }
    }

    public static class ArenaBenchRunner
    {
        private static readonly object WarmupLock = new();

        public static void PreflightWarmup(bool includeSion)
        {
            lock (WarmupLock)
            {
                _ = Catalog.AllChassis;
                _ = Catalog.AllModules;
                _ = ProceduralWeaponGenerator.RollForWave(0, 1UL, 0);
                if (includeSion)
                {
                    _ = SionMapLoader.Load();
                }
                using var probe = new Box3DSoaWorld(8);
            }
        }

        public static BenchmarkRunResult Run(
            ArenaBenchOptions options,
            IReadOnlyList<string>? explicitBotIds = null,
            Func<string, IBotBrain>? customBrainFactory = null,
            IReadOnlyList<SeedSpec>? explicitSeeds = null,
            IReadOnlyDictionary<string, (string ArchitectureId, string StrategyId)>? botMetaOverrides = null)
        {
            ArgumentNullException.ThrowIfNull(options);

            List<string> botIds;
            if (explicitBotIds is not null)
            {
                botIds = new List<string>(explicitBotIds);
            }
            else
            {
                var selected = BotRegistry.ResolveSelection(
                    options.BotsArg,
                    includeCalibration: options.IncludeCalibration,
                    includeBaseline: true);
                botIds = new List<string>(selected.Count);
                foreach (var entry in selected)
                {
                    botIds.Add(entry.Id);
                }
            }

            if (botIds.Count == 0)
            {
                throw new ArgumentException("No bots resolved for ArenaBench run.");
            }

            Func<string, IBotBrain> brainFactory = customBrainFactory ?? BotRegistry.Create;

            var seeds = explicitSeeds ?? SuiteCatalog.GetSeeds(options.Suite, options.Map);
            var fixtures = TournamentScheduler.BuildSchedule(
                seeds,
                botIds,
                options.Mode,
                options.WithDrop,
                options.Mirrors);

            bool hasSion = false;
            for (int i = 0; i < fixtures.Count; i++)
            {
                if (fixtures[i].MapKind == ArenaMapKind.Sion)
                {
                    hasSion = true;
                    break;
                }
            }
            PreflightWarmup(hasSion);

            int threads = Math.Max(1, options.Threads);
            var results = new MatchFixtureResult[fixtures.Count];
            var sw = Stopwatch.StartNew();
            int completed = 0;
            int totalFixtures = fixtures.Count;
            int reportStep = Math.Max(1, totalFixtures / 10);

            if (threads == 1 || fixtures.Count <= 1)
            {
                for (int i = 0; i < fixtures.Count; i++)
                {
                    results[i] = MatchRunner.RunFixture(fixtures[i], brainFactory, options.MaxSeconds, enableParallelAi: true);
                    int done = System.Threading.Interlocked.Increment(ref completed);
                    if (totalFixtures > 1 && (done % reportStep == 0 || done == totalFixtures))
                    {
                        Console.Error.WriteLine($"[ArenaBench] Progress: {done}/{totalFixtures} fixtures ({sw.Elapsed.TotalSeconds:F1}s)");
                    }
                }
            }
            else
            {
                Parallel.For(
                    0,
                    fixtures.Count,
                    new ParallelOptions { MaxDegreeOfParallelism = threads },
                    i =>
                    {
                        results[i] = MatchRunner.RunFixture(fixtures[i], brainFactory, options.MaxSeconds, enableParallelAi: false);
                        int done = System.Threading.Interlocked.Increment(ref completed);
                        if (totalFixtures > 1 && (done % reportStep == 0 || done == totalFixtures))
                        {
                            Console.Error.WriteLine($"[ArenaBench] Progress: {done}/{totalFixtures} fixtures ({sw.Elapsed.TotalSeconds:F1}s)");
                        }
                    });
            }

            sw.Stop();
            double elapsedSec = Math.Max(1e-6, sw.Elapsed.TotalSeconds);
            double matchesPerSec = fixtures.Count / elapsedSec;

            // Aggregate per-bot stats & check CPU budgets before OpenSkill scoring
            var stats = new Dictionary<string, BotAccumulator>(StringComparer.Ordinal);
            foreach (string id in botIds)
            {
                stats[id] = new BotAccumulator(id);
            }

            bool isTrios = options.Mode == TournamentMode.Trios;
            for (int i = 0; i < results.Length; i++)
            {
                var res = results[i];
                var fix = res.Fixture;

                if (isTrios)
                {
                    for (byte sq = 0; sq < fix.SquadBotIds.Length; sq++)
                    {
                        string sqBot = fix.SquadBotIds[sq];
                        if (!stats.TryGetValue(sqBot, out var acc)) continue;
                        int rank = res.SquadRanks.TryGetValue(sq, out int r) ? r : 4;
                        acc.TeamMatchesCount++;
                        acc.TeamPlaceSum += rank;
                        if (rank == 1) acc.Wins++;
                        if (rank <= 3) acc.Top3s++;
                    }
                }

                for (int s = 0; s < res.SlotResults.Length; s++)
                {
                    var sr = res.SlotResults[s];
                    if (!stats.TryGetValue(sr.BotId, out var acc)) continue;

                    acc.SlotAppearances++;
                    if (!isTrios)
                    {
                        acc.TeamMatchesCount++;
                        acc.TeamPlaceSum += sr.Place;
                        if (sr.Place == 1) acc.Wins++;
                        if (sr.Place <= 3) acc.Top3s++;
                    }

                    acc.ContenderKills += sr.ContenderKills;
                    acc.DamageDealtSum += sr.DamageDealt;
                    acc.DamageTakenSum += sr.DamageTaken;
                    acc.HeatStalls += sr.HeatStalls;
                    acc.SalvagePickups += sr.SalvagePickups;
                    acc.HealingDoneSum += sr.HealingDone;
                    acc.RepairPickups += sr.RepairPickups;
                    acc.ContestedPickups += sr.ContestedPickups;
                    acc.RingDeaths += sr.RingDeaths;
                    if (sr.EngagementHitCount > 0)
                    {
                        acc.EngagementRangeWeightedSum += sr.MeanEngagementRangeM * sr.EngagementHitCount;
                        acc.EngagementHits += sr.EngagementHitCount;
                    }
                    acc.UpgradesSum += sr.UpgradesCompleted;
                    acc.SurvivalSecSum += sr.SurvivalSec;
                    acc.DecisionTicks += sr.DecisionStopwatchTicks;
                    acc.DecisionCalls += sr.DecisionCalls;
                    if (sr.MaxDecisionMs > acc.MaxDecisionMs)
                    {
                        acc.MaxDecisionMs = sr.MaxDecisionMs;
                    }

                    acc.ConsiderWorst(fix.MapKind, fix.Seed, sr.SlotId, sr.Place, sr.DamageDealt, sr.SurvivalSec);
                }
            }

            var warnings = new List<string>();
            var dqBots = new HashSet<string>(StringComparer.Ordinal);
            double tickMsFactor = 1000.0 / Stopwatch.Frequency;

            foreach (string id in botIds)
            {
                var acc = stats[id];
                double avgCpuMs = acc.DecisionCalls > 0
                    ? (acc.DecisionTicks * tickMsFactor) / acc.DecisionCalls
                    : 0.0;
                if (avgCpuMs > options.CpuBudgetMs)
                {
                    string action = options.StrictCpu ? "DISQUALIFIED (--strict-cpu)" : "CPU BUDGET EXCEEDED";
                    warnings.Add(string.Format(
                        CultureInfo.InvariantCulture,
                        "{0}: Bot '{1}' averaged {2:F4} ms/tick (budget {3:F2} ms/tick, max {4:F4} ms).",
                        action,
                        id,
                        avgCpuMs,
                        options.CpuBudgetMs,
                        acc.MaxDecisionMs));
                    if (options.StrictCpu)
                    {
                        dqBots.Add(id);
                    }
                }
            }

            // Resolve architecture/strategy tags per botId
            var botMeta = new Dictionary<string, (string Arch, string Strat)>(StringComparer.Ordinal);
            foreach (string id in botIds)
            {
                if (botMetaOverrides is not null && botMetaOverrides.TryGetValue(id, out var ov))
                {
                    botMeta[id] = ov;
                }
                else if (BotRegistry.TryGetEntry(id, out var regEntry))
                {
                    botMeta[id] = (regEntry.ArchitectureId, regEntry.StrategyId);
                }
                else
                {
                    botMeta[id] = ("external", "custom");
                }
            }

            // Sequential OpenSkill update in canonical 0..N-1 order with per-match telemetry trajectory snapshots
            var openSkill = new OpenSkillEngine();
            foreach (string id in botIds)
            {
                openSkill.EnsureBot(id);
            }

            string timestampUtc = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string runId = !string.IsNullOrWhiteSpace(options.RunId)
                ? options.RunId!
                : $"run_{options.Suite.ToString().ToLowerInvariant()}_{options.Mode.ToString().ToLowerInvariant()}_{timestampUtc}";

            var telemetryRows = new List<MatchSlotTelemetryRow>(results.Length * 12);
            var preRatings = new Dictionary<string, SkillRating>(botIds.Count, StringComparer.Ordinal);

            for (int i = 0; i < results.Length; i++)
            {
                var res = results[i];
                var fix = res.Fixture;

                preRatings.Clear();
                for (int s = 0; s < res.SlotResults.Length; s++)
                {
                    string bId = res.SlotResults[s].BotId;
                    if (!preRatings.ContainsKey(bId))
                    {
                        preRatings[bId] = openSkill.GetRating(bId);
                    }
                }

                var perfs = res.TeamPerformances;
                if (perfs.Count > 0)
                {
                    if (dqBots.Count == 0)
                    {
                        openSkill.UpdateMatch(perfs);
                    }
                    else
                    {
                        // Forfeit DQ bots to last rank so slow/cheating brains cannot steal Elo from legal bots
                        var adjusted = new TeamPerformance[perfs.Count];
                        for (int t = 0; t < perfs.Count; t++)
                        {
                            var tp = perfs[t];
                            bool hasDq = false;
                            for (int m = 0; m < tp.BotIds.Count; m++)
                            {
                                if (dqBots.Contains(tp.BotIds[m]))
                                {
                                    hasDq = true;
                                    break;
                                }
                            }
                            adjusted[t] = hasDq ? new TeamPerformance(999, tp.BotIds) : tp;
                        }
                        openSkill.UpdateMatch(adjusted);
                    }
                }

                string mapLower = fix.MapKind.ToString().ToLowerInvariant();
                for (int s = 0; s < res.SlotResults.Length; s++)
                {
                    var sr = res.SlotResults[s];
                    var pre = preRatings.TryGetValue(sr.BotId, out var pr) ? pr : openSkill.GetRating(sr.BotId);
                    var post = openSkill.GetRating(sr.BotId);
                    var metaTuple = botMeta.TryGetValue(sr.BotId, out var mt) ? mt : (Arch: "external", Strat: "custom");
                    double slotCpuMs = sr.DecisionCalls > 0
                        ? (sr.DecisionStopwatchTicks * tickMsFactor) / sr.DecisionCalls
                        : 0.0;

                    telemetryRows.Add(new MatchSlotTelemetryRow(
                        RunId: runId,
                        FixtureIndex: fix.FixtureIndex,
                        Map: mapLower,
                        Seed: fix.Seed,
                        SquadSize: fix.SquadSize,
                        WithDrop: fix.WithDrop,
                        SlotId: sr.SlotId,
                        SquadId: sr.SquadId,
                        BotId: sr.BotId,
                        ArchitectureId: metaTuple.Arch,
                        StrategyId: metaTuple.Strat,
                        Place: sr.Place,
                        Survived: sr.Survived,
                        ContenderKills: sr.ContenderKills,
                        SpectatorKills: sr.SpectatorKills,
                        DamageDealt: sr.DamageDealt,
                        DamageTaken: sr.DamageTaken,
                        UpgradesCompleted: sr.UpgradesCompleted,
                        SurvivalSec: sr.SurvivalSec,
                        HeatStalls: sr.HeatStalls,
                        SalvagePickups: sr.SalvagePickups,
                        RingDeaths: sr.RingDeaths,
                        EliminationCause: sr.EliminationCause,
                        MeanEngagementRangeM: sr.MeanEngagementRangeM,
                        EngagementHitCount: sr.EngagementHitCount,
                        AvgCpuMsPerTick: slotCpuMs,
                        MaxDecisionMs: sr.MaxDecisionMs,
                        PreMu: pre.Mu,
                        PreSigma: pre.Sigma,
                        PostMu: post.Mu,
                        PostSigma: post.Sigma,
                        HealingDone: sr.HealingDone,
                        RepairPickups: sr.RepairPickups,
                        ContestedPickups: sr.ContestedPickups));
                }
            }

            var leaderboard = new List<LeaderboardEntry>(botIds.Count);
            foreach (string id in botIds)
            {
                var acc = stats[id];
                var rating = openSkill.GetRating(id);
                double elo = openSkill.GetElo(id, BotRegistry.BaselineBotId);
                double unc95 = openSkill.GetUncertainty95(id);
                double conservativeScore = openSkill.GetConservativeMu(id);
                double avgCpuMs = acc.DecisionCalls > 0
                    ? (acc.DecisionTicks * tickMsFactor) / acc.DecisionCalls
                    : 0.0;
                bool overBudget = avgCpuMs > options.CpuBudgetMs;
                bool dq = options.StrictCpu && overBudget;

                string budgetTag = options.CpuBudgetMs.ToString("0.####", CultureInfo.InvariantCulture);
                string status = dq
                    ? $"DQ:CPU>{budgetTag}ms"
                    : (overBudget
                        ? $"WARN:CPU>{budgetTag}ms"
                        : (string.Equals(id, BotRegistry.BaselineBotId, StringComparison.Ordinal) ? "ANCHOR" : "OK"));

                int denomTeam = Math.Max(1, acc.TeamMatchesCount);
                int denomSlot = Math.Max(1, acc.SlotAppearances);
                double avgEngRange = acc.EngagementHits > 0
                    ? acc.EngagementRangeWeightedSum / acc.EngagementHits
                    : 0.0;
                var metaTuple = botMeta.TryGetValue(id, out var mt) ? mt : (Arch: "external", Strat: "custom");

                leaderboard.Add(new LeaderboardEntry(
                    Rank: 0,
                    BotId: id,
                    Elo: elo,
                    Uncertainty95: unc95,
                    Mu: rating.Mu,
                    Sigma: rating.Sigma,
                    Matches: rating.MatchesPlayed,
                    SlotAppearances: acc.SlotAppearances,
                    WinPct: 100.0 * acc.Wins / denomTeam,
                    Top3Pct: 100.0 * acc.Top3s / denomTeam,
                    AvgPlace: (double)acc.TeamPlaceSum / denomTeam,
                    KillsPerMatch: (double)acc.ContenderKills / denomSlot,
                    AvgDamageDealt: acc.DamageDealtSum / denomSlot,
                    AvgUpgrades: (double)acc.UpgradesSum / denomSlot,
                    AvgSurvivalSec: acc.SurvivalSecSum / denomSlot,
                    AvgCpuMsPerTick: avgCpuMs,
                    MaxTickMs: acc.MaxDecisionMs,
                    WorstSeed: acc.FormatWorstSeed(),
                    Status: status,
                    Disqualified: dq,
                    ConservativeScore: conservativeScore,
                    AvgDamageTaken: acc.DamageTakenSum / denomSlot,
                    AvgHeatStalls: (double)acc.HeatStalls / denomSlot,
                    AvgSalvagePickups: (double)acc.SalvagePickups / denomSlot,
                    RingDeathPct: 100.0 * acc.RingDeaths / denomSlot,
                    AvgEngagementRangeM: avgEngRange,
                    ArchitectureId: metaTuple.Arch,
                    StrategyId: metaTuple.Strat,
                    AvgHealingDone: acc.HealingDoneSum / denomSlot,
                    AvgRepairPickups: (double)acc.RepairPickups / denomSlot,
                    AvgContestedPickups: (double)acc.ContestedPickups / denomSlot));
            }

            leaderboard.Sort(static (a, b) =>
            {
                int dqCmp = a.Disqualified.CompareTo(b.Disqualified);
                if (dqCmp != 0) return dqCmp;
                int eloCmp = b.Elo.CompareTo(a.Elo);
                if (eloCmp != 0) return eloCmp;
                return string.CompareOrdinal(a.BotId, b.BotId);
            });

            for (int i = 0; i < leaderboard.Count; i++)
            {
                leaderboard[i] = leaderboard[i] with { Rank = i + 1 };
            }

            var metadata = new BenchmarkRunMetadata(
                Suite: options.Suite.ToString().ToLowerInvariant(),
                Mode: options.Mode.ToString().ToLowerInvariant(),
                Map: options.Map.ToString().ToLowerInvariant(),
                WithDrop: options.WithDrop,
                Mirrors: options.Mirrors,
                MaxSeconds: options.MaxSeconds,
                Threads: threads,
                ElapsedSec: elapsedSec,
                MatchesPerSec: matchesPerSec,
                CpuBudgetMs: options.CpuBudgetMs,
                StrictCpu: options.StrictCpu,
                TimestampUtc: timestampUtc);

            string? jsonPath = null;
            string? ndjsonPath = null;
            string? balanceNdjsonPath = null;

            var balanceRecords = new List<MatchBalanceRecord>(results.Length);
            for (int i = 0; i < results.Length; i++)
            {
                if (results[i].BalanceRecord is { } br)
                {
                    balanceRecords.Add(br with
                    {
                        TimestampUtc = timestampUtc,
                        RunId = runId,
                        Suite = metadata.Suite,
                        Mode = metadata.Mode
                    });
                }
            }
            BalanceSummary? balanceSummary = balanceRecords.Count > 0
                ? BalanceTelemetryAggregator.Summarize(balanceRecords)
                : null;

            var preliminary = new BenchmarkRunResult(
                metadata,
                leaderboard,
                results,
                warnings,
                null,
                telemetryRows,
                null,
                balanceSummary,
                null);
            if (options.WriteJsonArtifact)
            {
                string targetPath = !string.IsNullOrWhiteSpace(options.OutputJsonPath)
                    ? options.OutputJsonPath!
                    : Path.Combine(
                        Path.GetTempPath(),
                        "RustToDust",
                        "ArenaBench",
                        $"arenabench_{metadata.Suite}_{metadata.Mode}_{timestampUtc}.json");
                jsonPath = BenchmarkReportWriter.WriteJsonArtifact(preliminary, targetPath);

                string targetNdjson = !string.IsNullOrWhiteSpace(options.TelemetryNdjsonPath)
                    ? options.TelemetryNdjsonPath!
                    : Path.ChangeExtension(jsonPath, ".matches.ndjson");
                ndjsonPath = BenchmarkReportWriter.WriteTelemetryNdjson(telemetryRows, targetNdjson);
            }
            else if (!string.IsNullOrWhiteSpace(options.TelemetryNdjsonPath))
            {
                ndjsonPath = BenchmarkReportWriter.WriteTelemetryNdjson(telemetryRows, options.TelemetryNdjsonPath!);
            }

            if (!string.IsNullOrWhiteSpace(options.BalanceNdjsonPath) && balanceRecords.Count > 0)
            {
                balanceNdjsonPath = BalanceTelemetryStore.AppendRecords(
                    options.BalanceNdjsonPath!,
                    balanceRecords,
                    options.BalanceLockPath);
            }

            return preliminary with
            {
                JsonArtifactPath = jsonPath,
                TelemetryNdjsonPath = ndjsonPath,
                BalanceNdjsonPath = balanceNdjsonPath
            };
        }

        public static InspectMatchReport RunInspect(
            ArenaBenchOptions options,
            IReadOnlyList<string>? explicitBotIds = null,
            Func<string, IBotBrain>? customBrainFactory = null)
        {
            ArgumentNullException.ThrowIfNull(options);
            if (!options.InspectSeed.HasValue)
            {
                throw new ArgumentException("InspectSeed must be specified.", nameof(options));
            }

            ArenaMapKind mapKind = options.Map == MapSelection.Sion ? ArenaMapKind.Sion : ArenaMapKind.Desert;
            PreflightWarmup(mapKind == ArenaMapKind.Sion);

            List<string> botIds;
            if (explicitBotIds is not null)
            {
                botIds = new List<string>(explicitBotIds);
            }
            else
            {
                var selected = BotRegistry.ResolveSelection(
                    options.BotsArg,
                    includeCalibration: options.IncludeCalibration,
                    includeBaseline: true);
                botIds = new List<string>(selected.Count);
                foreach (var entry in selected)
                {
                    botIds.Add(entry.Id);
                }
            }

            var fixtures = TournamentScheduler.BuildSchedule(
                new[] { new SeedSpec(mapKind, options.InspectSeed.Value) },
                botIds,
                options.Mode,
                options.WithDrop,
                mirrors: 1);

            Func<string, IBotBrain> brainFactory = customBrainFactory ?? BotRegistry.Create;
            return MatchRunner.RunInspect(fixtures[0], brainFactory, options.MaxSeconds);
        }

        private sealed class BotAccumulator
        {
            private bool _hasWorst;
            private ArenaMapKind _worstMap;
            private int _worstSeed;
            private int _worstSlot;
            private int _worstPlace;
            private float _worstDmg;
            private float _worstSurv;

            public BotAccumulator(string botId)
            {
                BotId = botId;
            }

            public string BotId { get; }
            public int TeamMatchesCount { get; set; }
            public int SlotAppearances { get; set; }
            public int Wins { get; set; }
            public int Top3s { get; set; }
            public long TeamPlaceSum { get; set; }
            public int ContenderKills { get; set; }
            public double DamageDealtSum { get; set; }
            public double DamageTakenSum { get; set; }
            public int HeatStalls { get; set; }
            public int SalvagePickups { get; set; }
            public double HealingDoneSum { get; set; }
            public int RepairPickups { get; set; }
            public int ContestedPickups { get; set; }
            public int RingDeaths { get; set; }
            public double EngagementRangeWeightedSum { get; set; }
            public int EngagementHits { get; set; }
            public int UpgradesSum { get; set; }
            public double SurvivalSecSum { get; set; }
            public long DecisionTicks { get; set; }
            public int DecisionCalls { get; set; }
            public double MaxDecisionMs { get; set; }

            public void ConsiderWorst(ArenaMapKind map, int seed, int slotId, int place, float dmg, float surv)
            {
                if (!_hasWorst ||
                    place > _worstPlace ||
                    (place == _worstPlace && (dmg < _worstDmg || (MathF.Abs(dmg - _worstDmg) < 1e-3f && surv < _worstSurv))))
                {
                    _hasWorst = true;
                    _worstMap = map;
                    _worstSeed = seed;
                    _worstSlot = slotId;
                    _worstPlace = place;
                    _worstDmg = dmg;
                    _worstSurv = surv;
                }
            }

            public string FormatWorstSeed() => _hasWorst
                ? $"{_worstMap.ToString().ToLowerInvariant()}:{_worstSeed}#{_worstSlot}"
                : "-";
        }
    }
}
