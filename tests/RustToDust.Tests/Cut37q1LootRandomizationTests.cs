using System;
using System.Collections.Generic;
using System.Linq;
using RustToDust.Core;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class Cut37q1LootRandomizationTests
    {
        private static int FBits(float v) => BitConverter.SingleToInt32Bits(v);

        private static int QuadrantOf(float x, float z) => (x >= 0f ? 1 : 0) | (z >= 0f ? 2 : 0);

        [Theory]
        [InlineData(ArenaMapKind.Desert)]
        [InlineData(ArenaMapKind.Sion)]
        public void Wave0_AcrossSeeds_ScattersChassisModulesAndRepairs_AndRelocatesKestrel(ArenaMapKind mapKind)
        {
            int[] seeds = { 42, 1337, 9001, -17 };
            var kestrelPositions = new List<(float X, float Z)>(seeds.Length);
            var chassisSignatures = new List<string>(seeds.Length);
            var moduleSignatures = new List<string>(seeds.Length);
            var repairCoordSets = new List<string>(seeds.Length);

            foreach (int seed in seeds)
            {
                var state = new MatchState(seed: seed, mapKind: mapKind, skipInitialDrop: true);
                bool isSion = mapKind == ArenaMapKind.Sion;
                Assert.Equal(isSion ? 60 : 34, state.GroundDrops.Count);

                var chassisDrops = state.GroundDrops.Where(d => d.Chassis is not null).ToList();
                var moduleDrops = state.GroundDrops.Where(d => d.Module is not null).ToList();
                var repairDrops = state.GroundDrops.Where(d => d.RepairKind == FieldRepairKind.SlowPatch).ToList();

                Assert.Equal(isSion ? 10 : 6, chassisDrops.Count);
                Assert.Equal(isSion ? 36 : 20, moduleDrops.Count);
                Assert.Equal(isSion ? 14 : 8, repairDrops.Count);

                var kestrel = Assert.Single(chassisDrops, d => string.Equals(d.Chassis!.Id, Catalog.Kestrel.Id, StringComparison.Ordinal));
                kestrelPositions.Add((kestrel.X, kestrel.Z));

                chassisSignatures.Add(string.Join("|", chassisDrops.Select(d => $"{d.Chassis!.Id}@{d.X:F1},{d.Z:F1}")));
                moduleSignatures.Add(string.Join("|", moduleDrops.Select(d => $"{d.Module!.Id}@{d.X:F1},{d.Z:F1}")));
                repairCoordSets.Add(string.Join("|", repairDrops.Select(d => $"{d.X:F1},{d.Z:F1}")));
            }

            Assert.True(
                kestrelPositions.Select(p => ($"{p.X:F1},{p.Z:F1}")).Distinct().Count() == seeds.Length,
                $"{mapKind}: Kestrel should relocate across all tested seeds, got [{string.Join("; ", kestrelPositions.Select(p => $"({p.X:F2},{p.Z:F2})"))}]");

            int distinctKestrelQuadrants = kestrelPositions.Select(p => QuadrantOf(p.X, p.Z)).Distinct().Count();
            Assert.True(distinctKestrelQuadrants >= 2,
                $"{mapKind}: Expected Kestrel across >= 2 quadrants across seeds, got {distinctKestrelQuadrants}");

            if (mapKind == ArenaMapKind.Sion)
            {
                int awayFromOldTrench = kestrelPositions.Count(p =>
                {
                    float dx = p.X - 113.457f;
                    float dz = p.Z - 54.805f;
                    return MathF.Sqrt(dx * dx + dz * dz) > 15f;
                });
                Assert.True(awayFromOldTrench >= seeds.Length - 1,
                    $"Sion: Expected Kestrel to move away from old fixed trench spot (113.5, 54.8), moved in {awayFromOldTrench}/{seeds.Length}");
            }

            Assert.Equal(seeds.Length, chassisSignatures.Distinct().Count());
            Assert.Equal(seeds.Length, moduleSignatures.Distinct().Count());
            Assert.Equal(seeds.Length, repairCoordSets.Distinct().Count());
        }

        [Theory]
        [InlineData(ArenaMapKind.Desert, 42)]
        [InlineData(ArenaMapKind.Desert, 1337)]
        [InlineData(ArenaMapKind.Sion, 42)]
        [InlineData(ArenaMapKind.Sion, 9001)]
        public void Wave0_SameSeed_IsBitIdenticalAcrossRuns(ArenaMapKind mapKind, int seed)
        {
            var a = new MatchState(seed: seed, mapKind: mapKind, skipInitialDrop: true);
            var b = new MatchState(seed: seed, mapKind: mapKind, skipInitialDrop: true);

            Assert.Equal(a.GroundDrops.Count, b.GroundDrops.Count);
            for (int i = 0; i < a.GroundDrops.Count; i++)
            {
                var da = a.GroundDrops[i];
                var db = b.GroundDrops[i];
                Assert.Equal(da.Id, db.Id);
                Assert.Equal(FBits(da.X), FBits(db.X));
                Assert.Equal(FBits(da.Z), FBits(db.Z));
                Assert.Equal(FBits(da.CachedGroundY), FBits(db.CachedGroundY));
                Assert.Equal(da.Chassis?.Id, db.Chassis?.Id);
                Assert.Equal(da.Module?.Id, db.Module?.Id);
                Assert.Equal(da.RepairKind, db.RepairKind);
            }
        }

        [Fact]
        public void Wave0_SionMidRingQuota_MeetsMinimumThreeDropsAcrossDiverseSeeds()
        {
            int[] seeds = { 42, 1337, 9001, 1, 7, 12, 77, 256, 999, -17, -4096, int.MaxValue };
            foreach (int seed in seeds)
            {
                var state = new MatchState(seed: seed, mapKind: ArenaMapKind.Sion, skipInitialDrop: true);
                int nearRingDrops = state.GroundDrops.Count(d =>
                {
                    float r = MathF.Sqrt(d.X * d.X + d.Z * d.Z);
                    return r >= 110f && r <= 190f;
                });

                Assert.True(nearRingDrops >= 3,
                    $"Sion Seed={seed}: Expected >= 3 reachable Wave 0 drops within [110f, 190f], got {nearRingDrops}");
            }
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        public void BuildEscalatingWaveGear_ShufflesOrderDeterministicallyAcrossSeeds(int waveIndex)
        {
            int[] seeds = { 42, 1337, 9001, -17 };
            var orderSignatures = new List<string>(seeds.Length);

            foreach (int seed in seeds)
            {
                var a = OrbitalDropSystem.BuildEscalatingWaveGear(waveIndex, seed);
                var b = OrbitalDropSystem.BuildEscalatingWaveGear(waveIndex, seed);

                Assert.Equal(a.Count, b.Count);
                for (int i = 0; i < a.Count; i++)
                {
                    Assert.Equal(a[i].Chassis?.Id, b[i].Chassis?.Id);
                    Assert.Equal(a[i].Module?.Id, b[i].Module?.Id);
                    Assert.Equal(a[i].RepairKind, b[i].RepairKind);
                }

                orderSignatures.Add(string.Join("|", a.Select(x =>
                    x.Chassis?.Id ?? x.Module?.Id ?? x.RepairKind.ToString())));
            }

            Assert.True(orderSignatures.Distinct().Count() >= 3,
                $"Wave {waveIndex}: Expected distinct shuffled gear orders across seeds, got {orderSignatures.Distinct().Count()}");
        }

        [Fact]
        public void LaunchScheduledWave_Wave1Pods_ScatterAcrossSectorsBySeed_AndRepeatDeterministically()
        {
            static List<(string Label, float X, float Z)> LaunchWave1(int seed)
            {
                var state = new MatchState(seed: seed, mapKind: ArenaMapKind.Desert, skipInitialDrop: true);
                state.Time = DropWaveConfig.WaveTimes[1];
                state.OrbitalDrop.Step(1f / 60f);
                return state.OrbitalDrop.ActivePods
                    .Where(p => p.WaveIndex == 1 && p.PodKind != OrbitalPodKind.Contender)
                    .Select(p => (p.Chassis?.Id ?? p.Module?.Id ?? p.RepairKind.ToString(), p.TargetX, p.TargetZ))
                    .ToList();
            }

            var s42a = LaunchWave1(42);
            var s42b = LaunchWave1(42);
            var s1337 = LaunchWave1(1337);
            var s9001 = LaunchWave1(9001);

            Assert.Equal(10, s42a.Count);
            Assert.Equal(10, s1337.Count);
            Assert.Equal(10, s9001.Count);

            for (int i = 0; i < s42a.Count; i++)
            {
                Assert.Equal(s42a[i].Label, s42b[i].Label);
                Assert.Equal(FBits(s42a[i].X), FBits(s42b[i].X));
                Assert.Equal(FBits(s42a[i].Z), FBits(s42b[i].Z));
            }

            string Sig(List<(string Label, float X, float Z)> pods) =>
                string.Join("|", pods.Select(p => $"{p.Label}@{p.X:F1},{p.Z:F1}"));

            Assert.NotEqual(Sig(s42a), Sig(s1337));
            Assert.NotEqual(Sig(s42a), Sig(s9001));
            Assert.NotEqual(Sig(s1337), Sig(s9001));
        }
    }
}
