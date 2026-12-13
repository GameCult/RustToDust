using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using RustToDust.ArenaBench;
using RustToDust.ArenaBots;
using RustToDust.ArenaBots.Brains;
using RustToDust.Core;
using RustToDust.Core.Bots;
using Xunit;
using Xunit.Abstractions;

namespace RustToDust.Tests
{
    public sealed class ArenaBenchHarnessTests
    {
        private readonly ITestOutputHelper _output;

        public ArenaBenchHarnessTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private sealed class SlowDummyBrain : IBotBrain
        {
            private readonly IBotBrain _inner = new BaselineBotBrain(disableScavenging: true);
            private readonly double _spinMs;

            public SlowDummyBrain(double spinMs)
            {
                _spinMs = spinMs;
            }

            public string Id => "slow_dummy";

            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind)
                => _inner.Reset(matchSeed, slotId, squadId, mapKind);

            public BotDecision Decide(in BotObservation obs)
            {
                long targetTicks = (long)(Stopwatch.Frequency * (_spinMs / 1000.0));
                long start = Stopwatch.GetTimestamp();
                while (Stopwatch.GetTimestamp() - start < targetTicks)
                {
                    // Intentional busy-spin to falsify CPU budget guard
                }
                return _inner.Decide(in obs);
            }
        }

        private sealed class DuplicateIdProbeA : IBotBrain
        {
            public string Id => "dup_id";
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { }
            public BotDecision Decide(in BotObservation obs) => default;
        }

        private sealed class DuplicateIdProbeB : IBotBrain
        {
            public string Id => "dup_id";
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { }
            public BotDecision Decide(in BotObservation obs) => default;
        }

        private sealed class InvalidIdProbe : IBotBrain
        {
            public string Id => "Bad-Id!";
            public void Reset(int matchSeed, int slotId, int squadId, ArenaMapKind mapKind) { }
            public BotDecision Decide(in BotObservation obs) => default;
        }

        [Fact]
        public void AntiCheatAudit_ArenaBotsHasZeroPhysicsOrInternalDependencies()
        {
            var referencedNames = typeof(BotRegistry).Assembly
                .GetReferencedAssemblies()
                .Select(a => a.Name)
                .ToArray();

            Assert.Contains("RustToDust.Core", referencedNames);
            Assert.DoesNotContain("RustToDust.Ymir", referencedNames);
            Assert.DoesNotContain("Ymir.Box3D", referencedNames);
            Assert.DoesNotContain("RustToDust.Net", referencedNames);
            Assert.DoesNotContain("RustToDust.Server", referencedNames);
            Assert.DoesNotContain("RustToDust.Directory", referencedNames);

            string? arenaBotsDir = FindRepoSubdir(Path.Combine("src", "RustToDust.ArenaBots"));
            Assert.NotNull(arenaBotsDir);

            var forbidden = new Regex(
                @"MatchState|ArenaSession|Box3DSoaWorld|ContenderState|System\.Reflection|Unsafe",
                RegexOptions.CultureInvariant);

            foreach (string csFile in Directory.EnumerateFiles(arenaBotsDir!, "*.cs", SearchOption.AllDirectories))
            {
                string rel = Path.GetRelativePath(arenaBotsDir!, csFile);
                if (rel.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    rel.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    rel.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    rel.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                string text = File.ReadAllText(csFile);
                Assert.False(forbidden.IsMatch(text),
                    $"Forbidden reference/symbol matched in {csFile}");
            }
        }

        [Fact]
        public void BotRegistry_DiscoversSortsFiltersAndRejectsCollisions()
        {
            var all = BotRegistry.AllEntries;
            Assert.Contains(all, e => e.Id == "v0_baseline" && !e.IsCalibration);
            Assert.Contains(all, e => e.Id == "passive_idle" && e.IsCalibration);
            Assert.Contains(all, e => e.Id == "simple_tuned" && !e.IsCalibration);
            Assert.Contains(all, e => e.Id == "utility__kite_sniper" && e.ArchitectureId == "utility" && e.StrategyId == "kite_sniper");
            Assert.Contains(all, e => e.Id == "utility__thermal_brawler" && e.ArchitectureId == "utility");
            Assert.Contains(all, e => e.Id == "utility__zone_controller" && e.ArchitectureId == "utility");
            Assert.Contains(all, e => e.Id == "goap__salvage_scavenger" && e.ArchitectureId == "goap");
            Assert.Contains(all, e => e.Id == "goap__flank_ambush" && e.ArchitectureId == "goap");
            Assert.Contains(all, e => e.Id == "goap__thermal_brawler" && e.ArchitectureId == "goap");
            Assert.Contains(all, e => e.Id == "bt__kite_sniper" && e.ArchitectureId == "behavior_tree");
            Assert.Contains(all, e => e.Id == "bt__flank_ambush" && e.ArchitectureId == "behavior_tree");
            Assert.Contains(all, e => e.Id == "bt__zone_controller" && e.ArchitectureId == "behavior_tree");
            Assert.True(all.Count >= 12);

            var competitive = BotRegistry.CompetitiveEntries;
            Assert.DoesNotContain(competitive, e => e.Id == "passive_idle");

            var defaultAll = BotRegistry.ResolveSelection("all", includeCalibration: false);
            Assert.DoesNotContain(defaultAll, e => e.Id == "passive_idle");

            var explicitCal = BotRegistry.ResolveSelection("passive_idle,v0_baseline,simple_tuned", includeCalibration: false);
            Assert.Equal(3, explicitCal.Count);

            // Sorted deterministically by Ordinal Id
            var sorted = all.Select(e => e.Id).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            Assert.Equal(sorted, all.Select(e => e.Id).ToArray());

            Assert.Throws<InvalidOperationException>(() =>
                BotRegistry.BuildValidatedEntries(new (Type, Func<IBotBrain>)[]
                {
                    (typeof(DuplicateIdProbeA), () => new DuplicateIdProbeA()),
                    (typeof(DuplicateIdProbeB), () => new DuplicateIdProbeB())
                }));

            Assert.Throws<InvalidOperationException>(() =>
                BotRegistry.BuildValidatedEntries(new (Type, Func<IBotBrain>)[]
                {
                    (typeof(InvalidIdProbe), () => new InvalidIdProbe())
                }));
        }

        [Fact]
        public void SuiteCatalog_SeedsAreStrictlyDisjointAcrossSuitesAndMaps()
        {
            var quick = SuiteCatalog.GetSeeds(BenchmarkSuite.Quick, MapSelection.Both);
            var dev = SuiteCatalog.GetSeeds(BenchmarkSuite.Dev, MapSelection.Both);
            var eval = SuiteCatalog.GetSeeds(BenchmarkSuite.Eval, MapSelection.Both);

            Assert.Equal(4, quick.Count);
            Assert.Equal(20, dev.Count);
            Assert.Equal(32, eval.Count);

            var qSet = quick.Select(s => s.Seed).ToHashSet();
            var dSet = dev.Select(s => s.Seed).ToHashSet();
            var eSet = eval.Select(s => s.Seed).ToHashSet();

            Assert.Equal(quick.Count, qSet.Count);
            Assert.Equal(dev.Count, dSet.Count);
            Assert.Equal(eval.Count, eSet.Count);

            Assert.Empty(qSet.Intersect(dSet));
            Assert.Empty(qSet.Intersect(eSet));
            Assert.Empty(dSet.Intersect(eSet));
        }

        [Fact]
        public void TournamentScheduler_SymmetricMirrorBalance_HoldsForFfaAndTrios()
        {
            var seeds = SuiteCatalog.GetSeeds(BenchmarkSuite.Dev, MapSelection.Both); // 20 seeds

            // FFA B=4, mirrors=4 -> exact per-seed Slot 0 balance & total slot balance
            var ffa4 = TournamentScheduler.BuildSchedule(seeds, new[] { "b0", "b1", "b2", "b3" }, TournamentMode.Ffa, withDrop: false, mirrors: 4);
            var slot0Counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var totalCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var f in ffa4)
            {
                slot0Counts[f.SlotBotIds[0]] = slot0Counts.GetValueOrDefault(f.SlotBotIds[0]) + 1;
                foreach (var b in f.SlotBotIds)
                {
                    totalCounts[b] = totalCounts.GetValueOrDefault(b) + 1;
                }
            }
            Assert.All(slot0Counts.Values, c => Assert.Equal(20, c));
            Assert.All(totalCounts.Values, c => Assert.Equal(240, c));

            // Trios B=2, mirrors=4 -> exact Squad 0..3 balance per seed
            var trios2 = TournamentScheduler.BuildSchedule(seeds, new[] { "a", "b" }, TournamentMode.Trios, withDrop: true, mirrors: 4);
            var sq0Counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var sqTotalCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var f in trios2)
            {
                sq0Counts[f.SquadBotIds[0]] = sq0Counts.GetValueOrDefault(f.SquadBotIds[0]) + 1;
                foreach (var b in f.SquadBotIds)
                {
                    sqTotalCounts[b] = sqTotalCounts.GetValueOrDefault(b) + 1;
                }
            }
            Assert.Equal(40, sq0Counts["a"]);
            Assert.Equal(40, sq0Counts["b"]);
            Assert.Equal(160, sqTotalCounts["a"]);
            Assert.Equal(160, sqTotalCounts["b"]);

            // Trios B=4, mirrors=4 -> exact Squad 0..3 balance
            var trios4 = TournamentScheduler.BuildSchedule(seeds, new[] { "b0", "b1", "b2", "b3" }, TournamentMode.Trios, withDrop: false, mirrors: 4);
            var sq0Counts4 = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var f in trios4)
            {
                sq0Counts4[f.SquadBotIds[0]] = sq0Counts4.GetValueOrDefault(f.SquadBotIds[0]) + 1;
            }
            Assert.All(sq0Counts4.Values, c => Assert.Equal(20, c));
        }

        [Theory]
        [InlineData(BenchmarkSuite.Dev)]
        [InlineData(BenchmarkSuite.Quick)]
        public void TournamentScheduler_TriosBalance_AllBotCountsAcrossDevAndQuick(BenchmarkSuite suite)
        {
            var seeds = SuiteCatalog.GetSeeds(suite, MapSelection.Both);
            int desertSeedCount = seeds.Count(s => s.MapKind == ArenaMapKind.Desert);
            int sionSeedCount = seeds.Count(s => s.MapKind == ArenaMapKind.Sion);

            foreach (int botCount in new[] { 1, 2, 3, 4, 6, 12, 16 })
            {
                string[] bots = Enumerable.Range(0, botCount).Select(i => $"bot_{i:D2}").ToArray();
                var fixtures = TournamentScheduler.BuildSchedule(seeds, bots, TournamentMode.Trios, withDrop: false, mirrors: 4);

                var totalCounts = bots.ToDictionary(b => b, _ => 0, StringComparer.Ordinal);
                var desertCounts = bots.ToDictionary(b => b, _ => 0, StringComparer.Ordinal);
                var sionCounts = bots.ToDictionary(b => b, _ => 0, StringComparer.Ordinal);
                var squad0Counts = bots.ToDictionary(b => b, _ => 0, StringComparer.Ordinal);
                var squad1Counts = bots.ToDictionary(b => b, _ => 0, StringComparer.Ordinal);
                var squad2Counts = bots.ToDictionary(b => b, _ => 0, StringComparer.Ordinal);
                var squad3Counts = bots.ToDictionary(b => b, _ => 0, StringComparer.Ordinal);

                foreach (var f in fixtures)
                {
                    if (botCount >= 4)
                    {
                        Assert.Equal(4, f.SquadBotIds.Distinct(StringComparer.Ordinal).Count());
                    }

                    squad0Counts[f.SquadBotIds[0]]++;
                    squad1Counts[f.SquadBotIds[1]]++;
                    squad2Counts[f.SquadBotIds[2]]++;
                    squad3Counts[f.SquadBotIds[3]]++;

                    foreach (string b in f.SquadBotIds)
                    {
                        totalCounts[b]++;
                        if (f.MapKind == ArenaMapKind.Desert)
                        {
                            desertCounts[b]++;
                        }
                        else
                        {
                            sionCounts[b]++;
                        }
                    }
                }

                int totalSpread = totalCounts.Values.Max() - totalCounts.Values.Min();
                int desertSpread = desertCounts.Values.Max() - desertCounts.Values.Min();
                int sionSpread = sionCounts.Values.Max() - sionCounts.Values.Min();

                _output.WriteLine(
                    $"suite={suite}, B={botCount}: total=[{totalCounts.Values.Min()}..{totalCounts.Values.Max()}], " +
                    $"desert=[{desertCounts.Values.Min()}..{desertCounts.Values.Max()}], " +
                    $"sion=[{sionCounts.Values.Min()}..{sionCounts.Values.Max()}]");

                Assert.True(totalSpread <= 4, $"suite={suite}, B={botCount}: total spread {totalSpread} > 4");
                Assert.True(desertSpread <= 4, $"suite={suite}, B={botCount}: desert spread {desertSpread} > 4");
                Assert.True(sionSpread <= 4, $"suite={suite}, B={botCount}: sion spread {sionSpread} > 4");

                int minSeedsForFullCoverage = botCount <= 4 ? 1 : (botCount + 3) / 4;
                if (desertSeedCount >= minSeedsForFullCoverage)
                {
                    Assert.All(desertCounts.Values, c => Assert.True(c >= 1, $"suite={suite}, B={botCount}: bot missed Desert"));
                }
                if (sionSeedCount >= minSeedsForFullCoverage)
                {
                    Assert.All(sionCounts.Values, c => Assert.True(c >= 1, $"suite={suite}, B={botCount}: bot missed Sion"));
                }

                if (botCount >= 4)
                {
                    foreach (string b in bots)
                    {
                        Assert.Equal(squad0Counts[b], squad1Counts[b]);
                        Assert.Equal(squad0Counts[b], squad2Counts[b]);
                        Assert.Equal(squad0Counts[b], squad3Counts[b]);
                    }
                }
            }
        }

        [Fact]
        public void CliValidation_RejectsNonFiniteThresholdsAndEmptyBots()
        {
            Assert.False(Program.TryParseArgs(new[] { "--max-seconds", "NaN" }, out _, out _, out _));
            Assert.False(Program.TryParseArgs(new[] { "--max-seconds", "Infinity" }, out _, out _, out _));
            Assert.False(Program.TryParseArgs(new[] { "--cpu-budget-ms", "NaN" }, out _, out _, out _));
            Assert.False(Program.TryParseArgs(new[] { "--cpu-budget-ms", "-Infinity" }, out _, out _, out _));
            Assert.False(Program.TryParseArgs(new[] { "--bots", "" }, out _, out _, out _));
            Assert.False(Program.TryParseArgs(new[] { "--bots", "   " }, out _, out _, out _));

            Assert.Throws<ArgumentException>(() => BotRegistry.ResolveSelection(""));
            Assert.Throws<ArgumentException>(() => BotRegistry.ResolveSelection("   "));
        }

        [Fact]
        public void CpuBudgetGuard_FormatsSubHundredthMsThresholdWithoutRoundingToZero()
        {
            var seeds = new[] { new SeedSpec(ArenaMapKind.Desert, 1001) };
            var bots = new[] { "v0_baseline", "slow_dummy" };

            Func<string, IBotBrain> resolver = id => id == "slow_dummy"
                ? new SlowDummyBrain(spinMs: 0.05)
                : BotRegistry.Create(id);

            var run = ArenaBenchRunner.Run(
                new ArenaBenchOptions
                {
                    Mode = TournamentMode.Ffa,
                    WithDrop = false,
                    Mirrors = 1,
                    MaxSeconds = 1.0f,
                    Threads = 1,
                    StrictCpu = true,
                    CpuBudgetMs = 0.004,
                    WriteJsonArtifact = false
                },
                explicitBotIds: bots,
                customBrainFactory: resolver,
                explicitSeeds: seeds);

            var slowEntry = run.Leaderboard.Single(e => e.BotId == "slow_dummy");
            Assert.True(slowEntry.Disqualified);
            Assert.Equal("DQ:CPU>0.004ms", slowEntry.Status);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Determinism_SingleThreadAndMultiThread_ByteIdenticalPlacementsAndRatings(bool withDrop)
        {
            var seeds = new[]
            {
                new SeedSpec(ArenaMapKind.Desert, 1001),
                new SeedSpec(ArenaMapKind.Sion, 2001)
            };
            var bots = new[] { "v0_baseline", "simple_tuned" };

            var single = ArenaBenchRunner.Run(
                new ArenaBenchOptions
                {
                    Mode = TournamentMode.Ffa,
                    WithDrop = withDrop,
                    Mirrors = 2,
                    MaxSeconds = 35f,
                    Threads = 1,
                    WriteJsonArtifact = false
                },
                explicitBotIds: bots,
                explicitSeeds: seeds);

            var multi = ArenaBenchRunner.Run(
                new ArenaBenchOptions
                {
                    Mode = TournamentMode.Ffa,
                    WithDrop = withDrop,
                    Mirrors = 2,
                    MaxSeconds = 35f,
                    Threads = 4,
                    WriteJsonArtifact = false
                },
                explicitBotIds: bots,
                explicitSeeds: seeds);

            Assert.Equal(single.Fixtures.Count, multi.Fixtures.Count);
            for (int f = 0; f < single.Fixtures.Count; f++)
            {
                var sf = single.Fixtures[f];
                var mf = multi.Fixtures[f];
                Assert.Equal(sf.DurationSec, mf.DurationSec);
                Assert.Equal(sf.TimedOut, mf.TimedOut);
                for (int s = 0; s < sf.SlotResults.Length; s++)
                {
                    Assert.Equal(sf.SlotResults[s].Place, mf.SlotResults[s].Place);
                    Assert.Equal(sf.SlotResults[s].ContenderKills, mf.SlotResults[s].ContenderKills);
                    Assert.Equal(sf.SlotResults[s].DamageDealt, mf.SlotResults[s].DamageDealt);
                    Assert.Equal(sf.SlotResults[s].UpgradesCompleted, mf.SlotResults[s].UpgradesCompleted);
                    Assert.Equal(sf.SlotResults[s].SurvivalSec, mf.SlotResults[s].SurvivalSec);
                }
            }

            Assert.Equal(single.Leaderboard.Count, multi.Leaderboard.Count);
            for (int i = 0; i < single.Leaderboard.Count; i++)
            {
                var sl = single.Leaderboard[i];
                var ml = multi.Leaderboard[i];
                Assert.Equal(sl.BotId, ml.BotId);
                Assert.Equal(BitConverter.DoubleToInt64Bits(sl.Mu), BitConverter.DoubleToInt64Bits(ml.Mu));
                Assert.Equal(BitConverter.DoubleToInt64Bits(sl.Sigma), BitConverter.DoubleToInt64Bits(ml.Sigma));
                Assert.Equal(BitConverter.DoubleToInt64Bits(sl.Elo), BitConverter.DoubleToInt64Bits(ml.Elo));
            }
        }

        [Fact]
        public void CpuBudgetGuard_FlagsSlowBrainOverQuarterMsPerTick()
        {
            var seeds = new[] { new SeedSpec(ArenaMapKind.Desert, 1001) };
            var bots = new[] { "v0_baseline", "slow_dummy" };

            Func<string, IBotBrain> resolver = id => id == "slow_dummy"
                ? new SlowDummyBrain(spinMs: 0.40)
                : BotRegistry.Create(id);

            var run = ArenaBenchRunner.Run(
                new ArenaBenchOptions
                {
                    Mode = TournamentMode.Ffa,
                    WithDrop = false,
                    Mirrors = 1,
                    MaxSeconds = 2.0f,
                    Threads = 1,
                    StrictCpu = true,
                    CpuBudgetMs = 0.25,
                    WriteJsonArtifact = false
                },
                explicitBotIds: bots,
                customBrainFactory: resolver,
                explicitSeeds: seeds);

            var slowEntry = run.Leaderboard.Single(e => e.BotId == "slow_dummy");
            _output.WriteLine($"slow_dummy AvgCpuMs={slowEntry.AvgCpuMsPerTick:F4}, Status={slowEntry.Status}");

            Assert.True(slowEntry.AvgCpuMsPerTick > 0.25, $"Expected > 0.25 ms/tick, got {slowEntry.AvgCpuMsPerTick:F4}");
            Assert.True(slowEntry.Disqualified);
            Assert.Equal("DQ:CPU>0.25ms", slowEntry.Status);
            Assert.NotEmpty(run.Warnings);
            Assert.Equal(run.Leaderboard.Count, slowEntry.Rank);
        }

        [Fact]
        public void InspectSeed_GeneratesPlayByPlayAndJsonArtifact()
        {
            var inspect = ArenaBenchRunner.RunInspect(
                new ArenaBenchOptions
                {
                    Map = MapSelection.Desert,
                    Mode = TournamentMode.Ffa,
                    WithDrop = false,
                    MaxSeconds = 30f,
                    InspectSeed = 1001
                },
                explicitBotIds: new[] { "v0_baseline", "simple_tuned" });

            string text = BenchmarkReportWriter.FormatInspectReport(inspect);
            Assert.Contains("Spawn Grid & Slot Mapping", text);
            Assert.Contains("Upgrade Log", text);
            Assert.Contains("Kill Feed", text);
            Assert.Contains("Slot Summary", text);
            Assert.Equal(12, inspect.Result.SlotResults.Length);
        }

        [Fact]
        public void BalanceTelemetry_TracksInitialSwapFinalChassisAndWeaponKillsWithoutPerturbingDeterminism()
        {
            Assert.Equal("proc:sabot_rocket_sled", BalanceTelemetryNormalizer.CanonicalizeWeaponId("proc:KOR:04:21:000000000000ABCD"));
            Assert.Equal("proc:loitering_laser_drone", BalanceTelemetryNormalizer.CanonicalizeWeaponId("proc:AUR:08:00:0000000000001234"));
            Assert.Equal("recoilless", BalanceTelemetryNormalizer.CanonicalizeWeaponId("Recoilless"));

            string tempDir = Path.Combine(Path.GetTempPath(), "RustToDustTests", "Bal_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string balSinglePath = Path.Combine(tempDir, "single_balance.ndjson");
                string balMultiPath = Path.Combine(tempDir, "multi_balance.ndjson");
                var seeds = new[]
                {
                    new SeedSpec(ArenaMapKind.Desert, 1001),
                    new SeedSpec(ArenaMapKind.Sion, 2001)
                };
                var bots = new[] { "v0_baseline", "utility__kite_sniper", "goap__flank_ambush", "bt__zone_controller" };

                var single = ArenaBenchRunner.Run(
                    new ArenaBenchOptions
                    {
                        Mode = TournamentMode.Ffa,
                        WithDrop = false,
                        Mirrors = 1,
                        MaxSeconds = 75f,
                        Threads = 1,
                        WriteJsonArtifact = false,
                        BalanceNdjsonPath = balSinglePath
                    },
                    explicitBotIds: bots,
                    explicitSeeds: seeds);

                var multi = ArenaBenchRunner.Run(
                    new ArenaBenchOptions
                    {
                        Mode = TournamentMode.Ffa,
                        WithDrop = false,
                        Mirrors = 1,
                        MaxSeconds = 75f,
                        Threads = 2,
                        WriteJsonArtifact = false,
                        BalanceNdjsonPath = balMultiPath
                    },
                    explicitBotIds: bots,
                    explicitSeeds: seeds);

                Assert.Equal(single.Fixtures.Count, multi.Fixtures.Count);
                for (int i = 0; i < single.Leaderboard.Count; i++)
                {
                    Assert.Equal(BitConverter.DoubleToInt64Bits(single.Leaderboard[i].Mu), BitConverter.DoubleToInt64Bits(multi.Leaderboard[i].Mu));
                    Assert.Equal(BitConverter.DoubleToInt64Bits(single.Leaderboard[i].Elo), BitConverter.DoubleToInt64Bits(multi.Leaderboard[i].Elo));
                }

                var records = BalanceTelemetryStore.ReadRecords(balSinglePath);
                Assert.Equal(single.Fixtures.Count, records.Count);
                for (int i = 0; i < records.Count; i++)
                {
                    var rec = records[i];
                    var fixRes = single.Fixtures[i];
                    Assert.Equal(12, rec.Contenders.Count);
                    Assert.Equal(1, rec.Contenders.Count(c => c.Won && c.Placement == 1));
                    Assert.True(rec.Contenders.Sum(c => c.ChassisPilotedSec.Values.Sum()) > 0f);

                    for (int s = 0; s < 12; s++)
                    {
                        var sc = rec.Contenders[s];
                        var sr = fixRes.SlotResults[s];
                        Assert.Equal(sr.ContenderKills, sc.WeaponCombat.Sum(w => w.Kills));
                        Assert.True(MathF.Abs(sr.DamageDealt - sc.WeaponCombat.Sum(w => w.Damage)) < 0.05f,
                            $"Expected WeaponCombat damage parity for slot {s}: DamageDealt={sr.DamageDealt:F2} vs WeaponSum={sc.WeaponCombat.Sum(w => w.Damage):F2}");
                    }
                }

                string md = BenchmarkReportWriter.FormatMarkdown(single);
                Assert.Contains("## Chassis & Weapon Balance", md);
                Assert.Contains("Desert", md);
                Assert.Contains("Sion", md);
                Assert.Contains("FinalPicks", md);
                Assert.Contains("KillShare%", md);
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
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
    }
}
