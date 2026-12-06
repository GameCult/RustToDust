using System;
using System.Collections.Generic;
using RustToDust.ArenaBench.Rating;
using Xunit;

namespace RustToDust.Tests
{
    public sealed class OpenSkillTests
    {
        [Fact]
        public void ConvergenceOrder_RecoversTrueLatentSkillOrder()
        {
            var bots = new[]
            {
                ("bot_10", 10.0),
                ("bot_20", 20.0),
                ("v0_baseline", 25.0),
                ("bot_30", 30.0),
                ("bot_35", 35.0)
            };

            var engine = new OpenSkillEngine();
            var rng = new Random(12345);

            // Simulate 150 deterministic 5-way Plackett-Luce / Gumbel races
            for (int match = 0; match < 150; match++)
            {
                var scores = new List<(string Id, double Score)>(bots.Length);
                foreach (var (id, trueSkill) in bots)
                {
                    // Box-Muller normal noise (sigma = 4.0)
                    double u1 = Math.Max(1e-12, rng.NextDouble());
                    double u2 = rng.NextDouble();
                    double z = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
                    scores.Add((id, trueSkill + z * 4.0));
                }
                scores.Sort(static (a, b) => b.Score.CompareTo(a.Score));

                var teams = new List<TeamPerformance>(scores.Count);
                for (int r = 0; r < scores.Count; r++)
                {
                    teams.Add(new TeamPerformance(r + 1, new[] { scores[r].Id }));
                }
                engine.UpdateMatch(teams);
            }

            double mu10 = engine.GetRating("bot_10").Mu;
            double mu20 = engine.GetRating("bot_20").Mu;
            double mu25 = engine.GetRating("v0_baseline").Mu;
            double mu30 = engine.GetRating("bot_30").Mu;
            double mu35 = engine.GetRating("bot_35").Mu;

            Assert.True(mu10 < mu20 && mu20 < mu25 && mu25 < mu30 && mu30 < mu35,
                $"Expected strict order 10 < 20 < 25 < 30 < 35, got [{mu10:F2}, {mu20:F2}, {mu25:F2}, {mu30:F2}, {mu35:F2}]");

            Assert.Equal(1200.0, engine.GetElo("v0_baseline"), precision: 10);
            Assert.Equal(
                2.0 * engine.GetRating("bot_30").Sigma * engine.Config.EloScale,
                engine.GetUncertainty95("bot_30"),
                precision: 10);
        }

        [Fact]
        public void PermutationInvariance_IsBitIdenticalAcrossTeamAndMemberOrders()
        {
            var baseEngine = new OpenSkillEngine();
            baseEngine.SetRating("a", 27.1, 6.4);
            baseEngine.SetRating("b", 22.8, 7.2);
            baseEngine.SetRating("c", 25.0, 5.1);
            baseEngine.SetRating("d", 24.3, 8.0);
            baseEngine.SetRating("e", 28.5, 4.9);
            baseEngine.SetRating("f", 21.7, 6.9);

            var permEngine = new OpenSkillEngine();
            foreach (var kv in baseEngine.Ratings)
            {
                permEngine.SetRating(kv.Key, kv.Value.Mu, kv.Value.Sigma, kv.Value.MatchesPlayed);
            }

            baseEngine.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "a", "b" }),
                new TeamPerformance(2, new[] { "c", "d" }),
                new TeamPerformance(2, new[] { "e", "f" })
            });

            // Reverse team order AND reverse member order within each team
            permEngine.UpdateMatch(new[]
            {
                new TeamPerformance(2, new[] { "f", "e" }),
                new TeamPerformance(2, new[] { "d", "c" }),
                new TeamPerformance(1, new[] { "b", "a" })
            });

            foreach (string id in new[] { "a", "b", "c", "d", "e", "f" })
            {
                var r1 = baseEngine.GetRating(id);
                var r2 = permEngine.GetRating(id);
                Assert.Equal(BitConverter.DoubleToInt64Bits(r1.Mu), BitConverter.DoubleToInt64Bits(r2.Mu));
                Assert.Equal(BitConverter.DoubleToInt64Bits(r1.Sigma), BitConverter.DoubleToInt64Bits(r2.Sigma));
            }
        }

        [Fact]
        public void TieSymmetry_EqualTeamsRemainZeroDeltaMuAndShrinkSigmaSymmetrically()
        {
            var engine = new OpenSkillEngine();
            engine.EnsureBot("alpha");
            engine.EnsureBot("beta");

            double sigmaBefore = engine.GetRating("alpha").Sigma;
            engine.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "alpha" }),
                new TeamPerformance(1, new[] { "beta" })
            });

            var ra = engine.GetRating("alpha");
            var rb = engine.GetRating("beta");

            Assert.Equal(25.0, ra.Mu, precision: 12);
            Assert.Equal(25.0, rb.Mu, precision: 12);
            Assert.True(ra.Sigma < sigmaBefore);
            Assert.Equal(ra.Sigma, rb.Sigma, precision: 12);
        }

        [Fact]
        public void StrongerFieldBonus_BeatingStrongerOpponentYieldsGreaterMuGain()
        {
            var weakField = new OpenSkillEngine();
            weakField.SetRating("hero", 25.0, 6.0);
            weakField.SetRating("foe", 15.0, 6.0);
            weakField.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "hero" }),
                new TeamPerformance(2, new[] { "foe" })
            });

            var strongField = new OpenSkillEngine();
            strongField.SetRating("hero", 25.0, 6.0);
            strongField.SetRating("foe", 35.0, 6.0);
            strongField.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "hero" }),
                new TeamPerformance(2, new[] { "foe" })
            });

            double gainWeak = weakField.GetRating("hero").Mu - 25.0;
            double gainStrong = strongField.GetRating("hero").Mu - 25.0;
            Assert.True(gainStrong > gainWeak * 1.5,
                $"Expected beating stronger field to yield larger gain ({gainStrong:F4} vs {gainWeak:F4})");
        }

        [Fact]
        public void TriosMixedSquad_CreditsAllAndWeightsByVariance()
        {
            var engine = new OpenSkillEngine();
            engine.SetRating("high_sigma", 25.0, 8.0);
            engine.SetRating("low_sigma", 25.0, 2.0);
            engine.SetRating("opp_1", 25.0, 5.0);
            engine.SetRating("opp_2", 25.0, 5.0);

            engine.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "high_sigma", "low_sigma" }),
                new TeamPerformance(2, new[] { "opp_1", "opp_2" })
            });

            double highGain = engine.GetRating("high_sigma").Mu - 25.0;
            double lowGain = engine.GetRating("low_sigma").Mu - 25.0;

            Assert.True(highGain > 0.0 && lowGain > 0.0);
            // Delta mu is proportional to sigma_p^2: (8^2)/(2^2) = 16x
            Assert.Equal(16.0, highGain / lowGain, precision: 6);
        }

        [Fact]
        public void MultiSlotAndExtremeGapGuards_StayFiniteAndZeroSum()
        {
            var engine = new OpenSkillEngine();
            engine.SetRating("giant", 5000.0, 8.0);
            engine.SetRating("ant", -5000.0, 8.0);
            engine.SetRating("mid", 25.0, 8.0);

            // Multi-slot FFA: each bot appears in multiple slots
            engine.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "giant" }),
                new TeamPerformance(2, new[] { "mid" }),
                new TeamPerformance(3, new[] { "mid" }),
                new TeamPerformance(4, new[] { "ant" })
            });

            foreach (var kv in engine.Ratings)
            {
                Assert.True(double.IsFinite(kv.Value.Mu));
                Assert.True(double.IsFinite(kv.Value.Sigma) && kv.Value.Sigma > 0.0);
            }

            // Equal-sigma zero-sum conservation check across fresh bots with multi-slot occupancy
            var zeroSum = new OpenSkillEngine();
            zeroSum.UpdateMatch(new[]
            {
                new TeamPerformance(1, new[] { "a" }),
                new TeamPerformance(2, new[] { "a" }),
                new TeamPerformance(3, new[] { "b" }),
                new TeamPerformance(4, new[] { "c" })
            });
            double muSum = zeroSum.GetRating("a").Mu + zeroSum.GetRating("b").Mu + zeroSum.GetRating("c").Mu;
            Assert.Equal(3.0 * zeroSum.Config.InitialMu, muSum, precision: 10);

            // Single-team call should safely no-op without throwing
            zeroSum.UpdateMatch(new[] { new TeamPerformance(1, new[] { "a" }) });
            Assert.Throws<ArgumentException>(() => zeroSum.UpdateMatch(new[] { new TeamPerformance(1, Array.Empty<string>()) }));
        }
    }
}
