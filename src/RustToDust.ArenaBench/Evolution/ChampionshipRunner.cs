using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using RustToDust.ArenaBench.League;
using RustToDust.ArenaBench.Rating;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Contracts;
using RustToDust.Core;
using RustToDust.Core.Bots;

namespace RustToDust.ArenaBench.Evolution
{
    public sealed record ChampionshipOptions
    {
        public string LeagueDir { get; init; } = Path.Combine(Environment.CurrentDirectory, "league");
        public BenchmarkSuite Suite { get; init; } = BenchmarkSuite.Eval;
        public int Mirrors { get; init; } = 3;
        public int Threads { get; init; } = Environment.ProcessorCount;
        public bool WithDrop { get; init; }
        public float MaxSeconds { get; init; } = BenchClock.MaxSeconds;
        public double CpuBudgetMs { get; init; } = 0.25;
        public string? OutputDir { get; init; }
    }

    public sealed record ArchitectureSummaryRow(
        string ArchitectureId,
        int BotCount,
        double MeanElo,
        double BestElo,
        double MeanConservativeScore,
        double MeanWinPct,
        double MeanDamageDealt,
        double MeanCpuMsPerTick);

    public sealed record ChampionshipReport(
        string TimestampUtc,
        string Suite,
        int Mirrors,
        bool WithDrop,
        IReadOnlyList<string> Competitors,
        IReadOnlyList<LeaderboardEntry> CombinedLeaderboard,
        IReadOnlyList<LeaderboardEntry> FfaLeaderboard,
        IReadOnlyList<LeaderboardEntry> TriosLeaderboard,
        IReadOnlyList<LeaderboardEntry> DesertLeaderboard,
        IReadOnlyList<LeaderboardEntry> SionLeaderboard,
        IReadOnlyList<ArchitectureSummaryRow> ArchitectureBreakdown,
        string MarkdownPath,
        string JsonPath);

    public static class ChampionshipRunner
    {
        public const string AnchorStarterBotId = "anchor__utility__kite_sniper";

        private static readonly JsonSerializerOptions PrettyJson = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        public static ChampionshipReport Run(ChampionshipOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);
            var store = new LeagueStore(options.LeagueDir);
            if (!File.Exists(store.ChampionsPath))
            {
                store.Initialize();
            }
            var roster = store.LoadRoster();

            var botIds = new List<string>(12);
            var factories = new Dictionary<string, Func<IBotBrain>>(StringComparer.Ordinal);
            var metaOverrides = new Dictionary<string, (string Arch, string Strat)>(StringComparer.Ordinal);

            // 1. All 9 active league champions (sorted by SlotKey)
            var slotKeys = new List<string>(roster.Champions.Keys);
            slotKeys.Sort(StringComparer.Ordinal);
            foreach (string key in slotKeys)
            {
                var slot = roster.Champions[key];
                if (factories.ContainsKey(slot.BotId))
                {
                    continue;
                }
                var captured = slot;
                botIds.Add(captured.BotId);
                factories[captured.BotId] = () => BrainArchitectureRegistry.CreateConfiguredBrain(
                    captured.BotId, captured.ArchitectureId, captured.StrategyId, captured.ConfigJson);
                metaOverrides[captured.BotId] = (captured.ArchitectureId, captured.StrategyId);
            }

            // 2. Plus 3 frozen anchors -> exact 12 contenders (v0_baseline, simple_tuned, anchor__utility__kite_sniper)
            foreach (string anchorId in new[] { BotRegistry.BaselineBotId, "simple_tuned" })
            {
                if (!factories.ContainsKey(anchorId) && BotRegistry.TryGetEntry(anchorId, out var entry))
                {
                    botIds.Add(entry.Id);
                    factories[entry.Id] = entry.Create;
                    metaOverrides[entry.Id] = (entry.ArchitectureId, entry.StrategyId);
                }
            }

            StarterPresetSpec? kiteStarter = null;
            for (int i = 0; i < StarterPresets.All.Count; i++)
            {
                if (string.Equals(StarterPresets.All[i].BotId, "utility__kite_sniper", StringComparison.Ordinal))
                {
                    kiteStarter = StarterPresets.All[i];
                    break;
                }
            }
            if (kiteStarter is null)
            {
                throw new InvalidOperationException("Missing starter preset 'utility__kite_sniper' for ChampionshipRunner.");
            }
            botIds.Add(AnchorStarterBotId);
            factories[AnchorStarterBotId] = () => BrainArchitectureRegistry.CreateConfiguredBrain(AnchorStarterBotId, kiteStarter.Config);
            metaOverrides[AnchorStarterBotId] = (kiteStarter.ArchitectureId, kiteStarter.StrategyId);

            Func<string, IBotBrain> brainFactory = id => factories.TryGetValue(id, out var f) ? f() : BotRegistry.Create(id);

            var ffaRun = ArenaBenchRunner.Run(
                new ArenaBenchOptions
                {
                    Suite = options.Suite,
                    Mode = TournamentMode.Ffa,
                    Map = MapSelection.Both,
                    WithDrop = options.WithDrop,
                    Mirrors = Math.Max(1, options.Mirrors),
                    MaxSeconds = options.MaxSeconds,
                    Threads = Math.Max(1, options.Threads),
                    StrictCpu = true,
                    CpuBudgetMs = options.CpuBudgetMs,
                    WriteJsonArtifact = false,
                    BalanceNdjsonPath = store.BalanceTelemetryPath,
                    BalanceLockPath = Path.Combine(store.LeagueDir, ".league.lock")
                },
                explicitBotIds: botIds,
                customBrainFactory: brainFactory,
                botMetaOverrides: metaOverrides);

            var triosRun = ArenaBenchRunner.Run(
                new ArenaBenchOptions
                {
                    Suite = options.Suite,
                    Mode = TournamentMode.Trios,
                    Map = MapSelection.Both,
                    WithDrop = options.WithDrop,
                    Mirrors = Math.Max(1, options.Mirrors),
                    MaxSeconds = options.MaxSeconds,
                    Threads = Math.Max(1, options.Threads),
                    StrictCpu = true,
                    CpuBudgetMs = options.CpuBudgetMs,
                    WriteJsonArtifact = false,
                    BalanceNdjsonPath = store.BalanceTelemetryPath,
                    BalanceLockPath = Path.Combine(store.LeagueDir, ".league.lock")
                },
                explicitBotIds: botIds,
                customBrainFactory: brainFactory,
                botMetaOverrides: metaOverrides);

            var allFixtures = new List<MatchFixtureResult>(ffaRun.Fixtures.Count + triosRun.Fixtures.Count);
            allFixtures.AddRange(ffaRun.Fixtures);
            allFixtures.AddRange(triosRun.Fixtures);

            var desertFixtures = new List<MatchFixtureResult>();
            var sionFixtures = new List<MatchFixtureResult>();
            for (int i = 0; i < allFixtures.Count; i++)
            {
                if (allFixtures[i].Fixture.MapKind == ArenaMapKind.Desert)
                {
                    desertFixtures.Add(allFixtures[i]);
                }
                else
                {
                    sionFixtures.Add(allFixtures[i]);
                }
            }

            var combined = AggregateFixtures(botIds, allFixtures, metaOverrides, options.CpuBudgetMs);
            var desert = AggregateFixtures(botIds, desertFixtures, metaOverrides, options.CpuBudgetMs);
            var sion = AggregateFixtures(botIds, sionFixtures, metaOverrides, options.CpuBudgetMs);
            var archBreakdown = BuildArchitectureBreakdown(combined);

            string ts = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            string suiteLower = options.Suite.ToString().ToLowerInvariant();
            string outDir = string.IsNullOrWhiteSpace(options.OutputDir)
                ? Path.Combine(store.LeagueDir, "championships")
                : Path.GetFullPath(options.OutputDir);
            Directory.CreateDirectory(outDir);

            string mdPath = Path.Combine(outDir, $"championship_{suiteLower}_{ts}.md");
            string jsonPath = Path.Combine(outDir, $"championship_{suiteLower}_{ts}.json");

            var report = new ChampionshipReport(
                TimestampUtc: ts,
                Suite: suiteLower,
                Mirrors: Math.Max(1, options.Mirrors),
                WithDrop: options.WithDrop,
                Competitors: botIds,
                CombinedLeaderboard: combined,
                FfaLeaderboard: ffaRun.Leaderboard,
                TriosLeaderboard: triosRun.Leaderboard,
                DesertLeaderboard: desert,
                SionLeaderboard: sion,
                ArchitectureBreakdown: archBreakdown,
                MarkdownPath: mdPath,
                JsonPath: jsonPath);

            LeagueStore.WriteTextAtomic(mdPath, FormatMarkdown(report));
            LeagueStore.WriteTextAtomic(jsonPath, JsonSerializer.Serialize(report, PrettyJson));
            return report;
        }

        public static string FormatMarkdown(ChampionshipReport report)
        {
            var sb = new StringBuilder(4096);
            sb.AppendLine($"# ArenaBench Cross-Architecture Championship (`{report.Suite}`, `{report.TimestampUtc}`)");
            sb.AppendLine($"- Competitors: `{report.Competitors.Count}` (9 league champions + 3 frozen anchors) | Mirrors: `{report.Mirrors}` | WithDrop: `{report.WithDrop}`");
            sb.AppendLine();

            AppendTable(sb, "Combined Overall (FFA + Trios, Desert + Sion)", report.CombinedLeaderboard);
            AppendArchTable(sb, report.ArchitectureBreakdown);
            AppendTable(sb, "FFA Breakdown", report.FfaLeaderboard);
            AppendTable(sb, "Trios Breakdown", report.TriosLeaderboard);
            AppendTable(sb, "Desert Breakdown", report.DesertLeaderboard);
            AppendTable(sb, "Sion Breakdown", report.SionLeaderboard);
            return sb.ToString();
        }

        private static void AppendTable(StringBuilder sb, string title, IReadOnlyList<LeaderboardEntry> entries)
        {
            sb.AppendLine($"## {title}");
            sb.AppendLine("| Rank | BotId | Arch | Strategy | Elo | Cons(u-3s) | Matches | Win% | Top3% | DmgDealt | Pickups | RingD% | CpuMs/Tick | Status |");
            sb.AppendLine("|---:|---|---|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|");
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2} | {3} | {4:F1} | {5:F2} | {6} | {7:F1}% | {8:F1}% | {9:F1} | {10:F2} | {11:F1}% | {12:F4} | {13} |",
                    e.Rank,
                    e.BotId,
                    e.ArchitectureId,
                    e.StrategyId,
                    e.Elo,
                    e.ConservativeScore,
                    e.Matches,
                    e.WinPct,
                    e.Top3Pct,
                    e.AvgDamageDealt,
                    e.AvgSalvagePickups,
                    e.RingDeathPct,
                    e.AvgCpuMsPerTick,
                    e.Status));
            }
            sb.AppendLine();
        }

        private static void AppendArchTable(StringBuilder sb, IReadOnlyList<ArchitectureSummaryRow> rows)
        {
            sb.AppendLine("## Per-Architecture Breakdown");
            sb.AppendLine("| Architecture | Bots | Mean Elo | Best Elo | Mean Cons | Mean Win% | Mean Dmg | Mean CpuMs |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|");
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2:F1} | {3:F1} | {4:F2} | {5:F1}% | {6:F1} | {7:F4} |",
                    r.ArchitectureId,
                    r.BotCount,
                    r.MeanElo,
                    r.BestElo,
                    r.MeanConservativeScore,
                    r.MeanWinPct,
                    r.MeanDamageDealt,
                    r.MeanCpuMsPerTick));
            }
            sb.AppendLine();
        }

        private static IReadOnlyList<LeaderboardEntry> AggregateFixtures(
            IReadOnlyList<string> botIds,
            IReadOnlyList<MatchFixtureResult> fixtures,
            IReadOnlyDictionary<string, (string Arch, string Strat)> metaOverrides,
            double cpuBudgetMs)
        {
            var stats = new Dictionary<string, ChampAccumulator>(botIds.Count, StringComparer.Ordinal);
            foreach (string id in botIds)
            {
                stats[id] = new ChampAccumulator();
            }

            for (int i = 0; i < fixtures.Count; i++)
            {
                var res = fixtures[i];
                var fix = res.Fixture;
                bool isTrios = fix.SquadSize > 1;
                if (isTrios)
                {
                    for (byte sq = 0; sq < fix.SquadBotIds.Length; sq++)
                    {
                        string sqBot = fix.SquadBotIds[sq];
                        if (!stats.TryGetValue(sqBot, out var acc)) continue;
                        int rank = res.SquadRanks.TryGetValue(sq, out int r) ? r : 4;
                        acc.TeamMatches++;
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
                        acc.TeamMatches++;
                        acc.TeamPlaceSum += sr.Place;
                        if (sr.Place == 1) acc.Wins++;
                        if (sr.Place <= 3) acc.Top3s++;
                    }
                    acc.Kills += sr.ContenderKills;
                    acc.DamageDealt += sr.DamageDealt;
                    acc.DamageTaken += sr.DamageTaken;
                    acc.HeatStalls += sr.HeatStalls;
                    acc.SalvagePickups += sr.SalvagePickups;
                    acc.RingDeaths += sr.RingDeaths;
                    if (sr.EngagementHitCount > 0)
                    {
                        acc.EngRangeWeighted += sr.MeanEngagementRangeM * sr.EngagementHitCount;
                        acc.EngHits += sr.EngagementHitCount;
                    }
                    acc.Upgrades += sr.UpgradesCompleted;
                    acc.SurvivalSec += sr.SurvivalSec;
                    acc.DecisionTicks += sr.DecisionStopwatchTicks;
                    acc.DecisionCalls += sr.DecisionCalls;
                    if (sr.MaxDecisionMs > acc.MaxDecisionMs) acc.MaxDecisionMs = sr.MaxDecisionMs;
                }
            }

            double tickMsFactor = 1000.0 / Stopwatch.Frequency;
            var dqBots = new HashSet<string>(StringComparer.Ordinal);
            foreach (string id in botIds)
            {
                var acc = stats[id];
                double avgCpu = acc.DecisionCalls > 0 ? (acc.DecisionTicks * tickMsFactor) / acc.DecisionCalls : 0.0;
                if (avgCpu > cpuBudgetMs)
                {
                    dqBots.Add(id);
                }
            }

            var openSkill = new OpenSkillEngine();
            foreach (string id in botIds)
            {
                openSkill.EnsureBot(id);
            }

            for (int i = 0; i < fixtures.Count; i++)
            {
                var perfs = fixtures[i].TeamPerformances;
                if (perfs.Count == 0)
                {
                    continue;
                }
                if (dqBots.Count == 0)
                {
                    openSkill.UpdateMatch(perfs);
                }
                else
                {
                    var adjusted = new TeamPerformance[perfs.Count];
                    for (int t = 0; t < perfs.Count; t++)
                    {
                        var tp = perfs[t];
                        bool hasDq = false;
                        for (int m = 0; m < tp.BotIds.Count; m++)
                        {
                            if (dqBots.Contains(tp.BotIds[m])) { hasDq = true; break; }
                        }
                        adjusted[t] = hasDq ? new TeamPerformance(999, tp.BotIds) : tp;
                    }
                    openSkill.UpdateMatch(adjusted);
                }
            }

            var entries = new List<LeaderboardEntry>(botIds.Count);
            foreach (string id in botIds)
            {
                var acc = stats[id];
                var rating = openSkill.GetRating(id);
                double avgCpu = acc.DecisionCalls > 0 ? (acc.DecisionTicks * tickMsFactor) / acc.DecisionCalls : 0.0;
                bool dq = dqBots.Contains(id);
                int denomTeam = Math.Max(1, acc.TeamMatches);
                int denomSlot = Math.Max(1, acc.SlotAppearances);
                var metaTuple = metaOverrides.TryGetValue(id, out var mt) ? mt : (Arch: "legacy", Strat: "custom");

                entries.Add(new LeaderboardEntry(
                    Rank: 0,
                    BotId: id,
                    Elo: openSkill.GetElo(id, BotRegistry.BaselineBotId),
                    Uncertainty95: openSkill.GetUncertainty95(id),
                    Mu: rating.Mu,
                    Sigma: rating.Sigma,
                    Matches: rating.MatchesPlayed,
                    SlotAppearances: acc.SlotAppearances,
                    WinPct: 100.0 * acc.Wins / denomTeam,
                    Top3Pct: 100.0 * acc.Top3s / denomTeam,
                    AvgPlace: (double)acc.TeamPlaceSum / denomTeam,
                    KillsPerMatch: (double)acc.Kills / denomSlot,
                    AvgDamageDealt: acc.DamageDealt / denomSlot,
                    AvgUpgrades: (double)acc.Upgrades / denomSlot,
                    AvgSurvivalSec: acc.SurvivalSec / denomSlot,
                    AvgCpuMsPerTick: avgCpu,
                    MaxTickMs: acc.MaxDecisionMs,
                    WorstSeed: "-",
                    Status: dq ? $"DQ:CPU>{cpuBudgetMs:0.####}ms" : (string.Equals(id, BotRegistry.BaselineBotId, StringComparison.Ordinal) ? "ANCHOR" : "OK"),
                    Disqualified: dq,
                    ConservativeScore: openSkill.GetConservativeMu(id),
                    AvgDamageTaken: acc.DamageTaken / denomSlot,
                    AvgHeatStalls: (double)acc.HeatStalls / denomSlot,
                    AvgSalvagePickups: (double)acc.SalvagePickups / denomSlot,
                    RingDeathPct: 100.0 * acc.RingDeaths / denomSlot,
                    AvgEngagementRangeM: acc.EngHits > 0 ? acc.EngRangeWeighted / acc.EngHits : 0.0,
                    ArchitectureId: metaTuple.Arch,
                    StrategyId: metaTuple.Strat));
            }

            entries.Sort(static (a, b) =>
            {
                int dqCmp = a.Disqualified.CompareTo(b.Disqualified);
                if (dqCmp != 0) return dqCmp;
                int eloCmp = b.Elo.CompareTo(a.Elo);
                return eloCmp != 0 ? eloCmp : string.CompareOrdinal(a.BotId, b.BotId);
            });

            for (int i = 0; i < entries.Count; i++)
            {
                entries[i] = entries[i] with { Rank = i + 1 };
            }

            return entries;
        }

        private static IReadOnlyList<ArchitectureSummaryRow> BuildArchitectureBreakdown(IReadOnlyList<LeaderboardEntry> combined)
        {
            var groups = new Dictionary<string, List<LeaderboardEntry>>(StringComparer.Ordinal);
            for (int i = 0; i < combined.Count; i++)
            {
                var e = combined[i];
                bool isAnchor = string.Equals(e.BotId, AnchorStarterBotId, StringComparison.Ordinal) ||
                                string.Equals(e.BotId, BotRegistry.BaselineBotId, StringComparison.Ordinal) ||
                                string.Equals(e.BotId, "simple_tuned", StringComparison.Ordinal);
                string groupKey = isAnchor ? "anchor" : e.ArchitectureId;
                if (!groups.TryGetValue(groupKey, out var list))
                {
                    list = new List<LeaderboardEntry>();
                    groups[groupKey] = list;
                }
                list.Add(e);
            }

            var rows = new List<ArchitectureSummaryRow>(groups.Count);
            foreach (var (arch, list) in groups)
            {
                double sumElo = 0, bestElo = double.NegativeInfinity, sumCons = 0, sumWin = 0, sumDmg = 0, sumCpu = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    var e = list[i];
                    sumElo += e.Elo;
                    if (e.Elo > bestElo) bestElo = e.Elo;
                    sumCons += e.ConservativeScore;
                    sumWin += e.WinPct;
                    sumDmg += e.AvgDamageDealt;
                    sumCpu += e.AvgCpuMsPerTick;
                }
                int n = Math.Max(1, list.Count);
                rows.Add(new ArchitectureSummaryRow(
                    ArchitectureId: arch,
                    BotCount: list.Count,
                    MeanElo: sumElo / n,
                    BestElo: bestElo,
                    MeanConservativeScore: sumCons / n,
                    MeanWinPct: sumWin / n,
                    MeanDamageDealt: sumDmg / n,
                    MeanCpuMsPerTick: sumCpu / n));
            }

            rows.Sort(static (a, b) => b.MeanElo.CompareTo(a.MeanElo));
            return rows;
        }

        private sealed class ChampAccumulator
        {
            public int TeamMatches;
            public int SlotAppearances;
            public int Wins;
            public int Top3s;
            public long TeamPlaceSum;
            public int Kills;
            public double DamageDealt;
            public double DamageTaken;
            public int HeatStalls;
            public int SalvagePickups;
            public int RingDeaths;
            public double EngRangeWeighted;
            public int EngHits;
            public int Upgrades;
            public double SurvivalSec;
            public long DecisionTicks;
            public int DecisionCalls;
            public double MaxDecisionMs;
        }
    }
}
