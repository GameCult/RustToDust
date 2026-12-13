using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using RustToDust.ArenaBench.League;

namespace RustToDust.ArenaBench
{
    public sealed record LeaderboardEntry(
        int Rank,
        string BotId,
        double Elo,
        double Uncertainty95,
        double Mu,
        double Sigma,
        int Matches,
        int SlotAppearances,
        double WinPct,
        double Top3Pct,
        double AvgPlace,
        double KillsPerMatch,
        double AvgDamageDealt,
        double AvgUpgrades,
        double AvgSurvivalSec,
        double AvgCpuMsPerTick,
        double MaxTickMs,
        string WorstSeed,
        string Status,
        bool Disqualified,
        double ConservativeScore = 0.0,
        double AvgDamageTaken = 0.0,
        double AvgHeatStalls = 0.0,
        double AvgSalvagePickups = 0.0,
        double RingDeathPct = 0.0,
        double AvgEngagementRangeM = 0.0,
        string ArchitectureId = "legacy",
        string StrategyId = "custom",
        double AvgHealingDone = 0.0,
        double AvgRepairPickups = 0.0,
        double AvgContestedPickups = 0.0);

    public sealed record BenchmarkRunMetadata(
        string Suite,
        string Mode,
        string Map,
        bool WithDrop,
        int Mirrors,
        float MaxSeconds,
        int Threads,
        double ElapsedSec,
        double MatchesPerSec,
        double CpuBudgetMs,
        bool StrictCpu,
        string TimestampUtc);

    public sealed record BenchmarkRunResult(
        BenchmarkRunMetadata Metadata,
        IReadOnlyList<LeaderboardEntry> Leaderboard,
        IReadOnlyList<MatchFixtureResult> Fixtures,
        IReadOnlyList<string> Warnings,
        string? JsonArtifactPath,
        IReadOnlyList<MatchSlotTelemetryRow>? MatchTelemetryRows = null,
        string? TelemetryNdjsonPath = null,
        BalanceSummary? BalanceSummary = null,
        string? BalanceNdjsonPath = null);

    public static class BenchmarkReportWriter
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        };

        private static readonly JsonSerializerOptions CompactJsonOptions = new()
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        };

        public static string FormatMarkdown(BenchmarkRunResult run)
        {
            var sb = new StringBuilder(2048);
            var m = run.Metadata;
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"# ArenaBench Report — suite `{m.Suite}` | mode `{m.Mode}` | map `{m.Map}` | withDrop `{m.WithDrop}`");
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"- Fixtures: `{run.Fixtures.Count}` | Threads: `{m.Threads}` | Elapsed: `{m.ElapsedSec:F2}s` | Throughput: `{m.MatchesPerSec:F2} matches/sec` | CPU budget: `{m.CpuBudgetMs:F2} ms/tick`");
            AppendCompletionHeaderLines(sb, run);

            if (run.Warnings.Count > 0)
            {
                sb.AppendLine();
                foreach (string w in run.Warnings)
                {
                    sb.AppendLine($"**! {w}**");
                }
            }

            sb.AppendLine();
            sb.AppendLine("| Rank | BotId | Elo (±95%) | Cons(u-3s) | Mu | Sigma | Matches | Win% | Top3% | AvgPlace | Kills/M | DmgDealt | DmgTaken | Heal | Repairs | Contested | Stalls | Pickups | RingD% | EngRange | Upgrades | SurvSec | CpuMs/Tick | WorstSeed | Status |");
            sb.AppendLine("|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---:|---|---|");

            foreach (var e in run.Leaderboard)
            {
                string eloStr = string.Format(CultureInfo.InvariantCulture, "{0:F1} (±{1:F1})", e.Elo, e.Uncertainty95);
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2} | {3:F2} | {4:F2} | {5:F2} | {6} | {7:F1}% | {8:F1}% | {9:F2} | {10:F2} | {11:F1} | {12:F1} | {13:F1} | {14:F2} | {15:F2} | {16:F2} | {17:F2} | {18:F1}% | {19:F1} | {20:F2} | {21:F1} | {22:F4} | {23} | {24} |",
                    e.Rank,
                    e.BotId,
                    eloStr,
                    e.ConservativeScore,
                    e.Mu,
                    e.Sigma,
                    e.Matches,
                    e.WinPct,
                    e.Top3Pct,
                    e.AvgPlace,
                    e.KillsPerMatch,
                    e.AvgDamageDealt,
                    e.AvgDamageTaken,
                    e.AvgHealingDone,
                    e.AvgRepairPickups,
                    e.AvgContestedPickups,
                    e.AvgHeatStalls,
                    e.AvgSalvagePickups,
                    e.RingDeathPct,
                    e.AvgEngagementRangeM,
                    e.AvgUpgrades,
                    e.AvgSurvivalSec,
                    e.AvgCpuMsPerTick,
                    e.WorstSeed,
                    e.Status));
            }

            if (!string.IsNullOrWhiteSpace(run.JsonArtifactPath))
            {
                sb.AppendLine();
                sb.AppendLine($"JSON artifact: `{run.JsonArtifactPath}`");
            }
            if (!string.IsNullOrWhiteSpace(run.TelemetryNdjsonPath))
            {
                sb.AppendLine($"Telemetry NDJSON: `{run.TelemetryNdjsonPath}`");
            }
            if (!string.IsNullOrWhiteSpace(run.BalanceNdjsonPath))
            {
                sb.AppendLine($"Balance NDJSON: `{run.BalanceNdjsonPath}`");
            }
            if (run.BalanceSummary is { } bal)
            {
                sb.AppendLine();
                sb.AppendLine(BalanceReportFormatter.FormatMarkdown(bal));
            }

            return sb.ToString();
        }

        public static string WriteJsonArtifact(BenchmarkRunResult run, string outputPath)
        {
            string fullPath = Path.GetFullPath(outputPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var payload = new
            {
                metadata = run.Metadata,
                warnings = run.Warnings,
                leaderboard = run.Leaderboard,
                balance = run.BalanceSummary,
                fixtures = BuildFixtureSummaries(run.Fixtures)
            };

            string json = JsonSerializer.Serialize(payload, JsonOptions);
            File.WriteAllText(fullPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            return fullPath;
        }

        public static string WriteTelemetryNdjson(IReadOnlyList<MatchSlotTelemetryRow> rows, string outputPath)
        {
            ArgumentNullException.ThrowIfNull(rows);
            string fullPath = Path.GetFullPath(outputPath);
            string? dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            var utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            using var writer = new StreamWriter(fullPath, append: false, encoding: utf8NoBom);
            for (int i = 0; i < rows.Count; i++)
            {
                writer.WriteLine(JsonSerializer.Serialize(rows[i], CompactJsonOptions));
            }
            return fullPath;
        }

        public static string FormatInspectReport(InspectMatchReport report)
        {
            var sb = new StringBuilder(4096);
            var res = report.Result;
            var fix = res.Fixture;

            sb.AppendLine(string.Format(
                CultureInfo.InvariantCulture,
                "# ArenaBench Seed Inspection — {0} seed={1} squadSize={2} withDrop={3} duration={4:F2}s timedOut={5}",
                fix.MapKind.ToString().ToLowerInvariant(),
                fix.Seed,
                fix.SquadSize,
                fix.WithDrop,
                res.DurationSec,
                res.TimedOut));

            sb.AppendLine();
            sb.AppendLine("## Spawn Grid & Slot Mapping");
            foreach (string line in report.SpawnLines)
            {
                sb.AppendLine(line);
            }

            sb.AppendLine();
            sb.AppendLine("## Upgrade Log");
            if (report.Upgrades.Count == 0)
            {
                sb.AppendLine("(none)");
            }
            else
            {
                foreach (var up in report.Upgrades)
                {
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "[{0,6:F2}s] {1}: {2}", up.TimeSec, up.Kind, up.Summary));
                }
            }

            sb.AppendLine();
            sb.AppendLine("## Kill Feed");
            if (report.KillFeed.Count == 0)
            {
                sb.AppendLine("(none)");
            }
            else
            {
                foreach (var k in report.KillFeed)
                {
                    sb.AppendLine(string.Format(CultureInfo.InvariantCulture, "[{0,6:F2}s] {1}", k.TimeSec, k.Summary));
                }
            }

            sb.AppendLine();
            sb.AppendLine("## Slot Summary");
            sb.AppendLine("| Slot | Squad | BotId | Place | Kills | Dmg | Upgrades | SurvSec | CpuMs/Tick | MaxTickMs | Outcome |");
            sb.AppendLine("|---:|---:|---|---:|---:|---:|---:|---:|---:|---:|---|");

            var sortedSlots = new List<SlotMatchResult>(res.SlotResults);
            sortedSlots.Sort(static (a, b) =>
            {
                int cmp = a.Place.CompareTo(b.Place);
                return cmp != 0 ? cmp : a.SlotId.CompareTo(b.SlotId);
            });

            foreach (var s in sortedSlots)
            {
                double cpuMs = s.DecisionCalls > 0
                    ? (s.DecisionStopwatchTicks * (1000.0 / System.Diagnostics.Stopwatch.Frequency)) / s.DecisionCalls
                    : 0.0;
                string cause = s.SlotId >= 0 && s.SlotId < report.EliminationCauses.Count
                    ? report.EliminationCauses[s.SlotId]
                    : string.Empty;
                sb.AppendLine(string.Format(
                    CultureInfo.InvariantCulture,
                    "| {0} | {1} | {2} | {3} | {4} | {5:F1} | {6} | {7:F1} | {8:F4} | {9:F4} | {10} |",
                    s.SlotId,
                    s.SquadId,
                    s.BotId,
                    s.Place,
                    s.ContenderKills,
                    s.DamageDealt,
                    s.UpgradesCompleted,
                    s.SurvivalSec,
                    cpuMs,
                    s.MaxDecisionMs,
                    cause));
            }

            return sb.ToString();
        }

        private static List<object> BuildFixtureSummaries(IReadOnlyList<MatchFixtureResult> fixtures)
        {
            var list = new List<object>(fixtures.Count);
            foreach (var f in fixtures)
            {
                var slots = new List<object>(f.SlotResults.Length);
                foreach (var s in f.SlotResults)
                {
                    slots.Add(new
                    {
                        slotId = s.SlotId,
                        squadId = s.SquadId,
                        botId = s.BotId,
                        place = s.Place,
                        survived = s.Survived,
                        contenderKills = s.ContenderKills,
                        spectatorKills = s.SpectatorKills,
                        damageDealt = s.DamageDealt,
                        damageTaken = s.DamageTaken,
                        heatStalls = s.HeatStalls,
                        salvagePickups = s.SalvagePickups,
                        healingDone = s.HealingDone,
                        repairPickups = s.RepairPickups,
                        contestedPickups = s.ContestedPickups,
                        ringDeaths = s.RingDeaths,
                        eliminationCause = s.EliminationCause,
                        meanEngagementRangeM = s.MeanEngagementRangeM,
                        upgradesCompleted = s.UpgradesCompleted,
                        survivalSec = s.SurvivalSec
                    });
                }

                list.Add(new
                {
                    fixtureIndex = f.Fixture.FixtureIndex,
                    map = f.Fixture.MapKind.ToString().ToLowerInvariant(),
                    seed = f.Fixture.Seed,
                    squadSize = f.Fixture.SquadSize,
                    withDrop = f.Fixture.WithDrop,
                    durationSec = f.DurationSec,
                    endReason = f.EndReason.ToString(),
                    timedOut = f.TimedOut,
                    placements = slots
                });
            }
            return list;
        }

        private static void AppendCompletionHeaderLines(StringBuilder sb, BenchmarkRunResult run)
        {
            if (run.BalanceSummary is { } bal)
            {
                if (bal.Desert is { } d)
                {
                    var c = d.Completion;
                    sb.AppendLine(CultureInfo.InvariantCulture,
                        $"- Completion (Desert): `{c.Completed}/{c.Matches}` (`{c.CompletionPct:F1}%`) | Median alive at end: `{c.MedianAliveAtEnd:F1}`");
                }
                if (bal.Sion is { } s)
                {
                    var c = s.Completion;
                    sb.AppendLine(CultureInfo.InvariantCulture,
                        $"- Completion (Sion): `{c.Completed}/{c.Matches}` (`{c.CompletionPct:F1}%`) | Median alive at end: `{c.MedianAliveAtEnd:F1}`");
                }
                return;
            }

            if (run.Fixtures.Count == 0)
            {
                return;
            }

            foreach (var mapKind in new[] { Core.ArenaMapKind.Desert, Core.ArenaMapKind.Sion })
            {
                int total = 0;
                int completed = 0;
                var aliveCounts = new List<int>();
                for (int i = 0; i < run.Fixtures.Count; i++)
                {
                    var fx = run.Fixtures[i];
                    if (fx.Fixture.MapKind != mapKind) continue;
                    total++;
                    if (fx.EndReason == MatchEndReason.LastStanding) completed++;
                    int alive = 0;
                    for (int s = 0; s < fx.SlotResults.Length; s++)
                    {
                        if (fx.SlotResults[s].Survived) alive++;
                    }
                    aliveCounts.Add(alive);
                }
                if (total == 0) continue;
                aliveCounts.Sort();
                int mid = aliveCounts.Count / 2;
                double medianAlive = (aliveCounts.Count & 1) == 1
                    ? aliveCounts[mid]
                    : (aliveCounts[mid - 1] + aliveCounts[mid]) / 2.0;
                double pct = 100.0 * completed / total;
                sb.AppendLine(CultureInfo.InvariantCulture,
                    $"- Completion ({mapKind}): `{completed}/{total}` (`{pct:F1}%`) | Median alive at end: `{medianAlive:F1}`");
            }
        }
    }
}
