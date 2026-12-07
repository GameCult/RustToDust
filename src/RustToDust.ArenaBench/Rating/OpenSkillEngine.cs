using System;
using System.Collections.Generic;

namespace RustToDust.ArenaBench.Rating
{
    public sealed record OpenSkillConfig(
        double InitialMu = 25.0,
        double InitialSigma = 25.0 / 3.0,
        double Beta = 25.0 / 6.0,
        double Tau = 0.0,
        double Kappa = 0.0001,
        double EloScale = 30.0,
        double BaselineElo = 1200.0);

    public readonly record struct SkillRating(
        string BotId,
        double Mu,
        double Sigma,
        int MatchesPlayed);

    public readonly record struct TeamPerformance(
        int Rank,
        IReadOnlyList<string> BotIds);

    /// <summary>
    /// Weng &amp; Lin (2011) Algorithm 4: Plackett-Luce Bayesian online ranking with team aggregation
    /// and variance damping gamma_i = sigma_i / c.
    /// </summary>
    public sealed class OpenSkillEngine
    {
        private readonly Dictionary<string, SkillRating> _ratings = new(StringComparer.Ordinal);

        public OpenSkillEngine(OpenSkillConfig? config = null)
        {
            Config = config ?? new OpenSkillConfig();
            if (!double.IsFinite(Config.InitialMu) ||
                !double.IsFinite(Config.InitialSigma) || Config.InitialSigma <= 0.0 ||
                !double.IsFinite(Config.Beta) || Config.Beta < 0.0 ||
                !double.IsFinite(Config.Tau) || Config.Tau < 0.0 ||
                !double.IsFinite(Config.Kappa) || Config.Kappa <= 0.0 || Config.Kappa >= 1.0 ||
                !double.IsFinite(Config.EloScale) || Config.EloScale <= 0.0 ||
                !double.IsFinite(Config.BaselineElo))
            {
                throw new ArgumentException("Invalid OpenSkillConfig parameters.", nameof(config));
            }
        }

        public OpenSkillConfig Config { get; }

        public SkillRating EnsureBot(string botId)
        {
            if (string.IsNullOrWhiteSpace(botId))
            {
                throw new ArgumentException("BotId cannot be null or whitespace.", nameof(botId));
            }

            if (!_ratings.TryGetValue(botId, out var existing))
            {
                existing = new SkillRating(botId, Config.InitialMu, Config.InitialSigma, 0);
                _ratings[botId] = existing;
            }
            return existing;
        }

        public SkillRating GetRating(string botId)
        {
            if (_ratings.TryGetValue(botId, out var r))
            {
                return r;
            }
            return new SkillRating(botId, Config.InitialMu, Config.InitialSigma, 0);
        }

        public IReadOnlyDictionary<string, SkillRating> Ratings => _ratings;

        public void SetRating(string botId, double mu, double sigma, int matchesPlayed = 0)
        {
            if (string.IsNullOrWhiteSpace(botId))
            {
                throw new ArgumentException("BotId cannot be null or whitespace.", nameof(botId));
            }
            if (!double.IsFinite(mu) || !double.IsFinite(sigma) || sigma <= 0.0 || matchesPlayed < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(sigma), "Rating values must be finite with positive sigma.");
            }
            _ratings[botId] = new SkillRating(botId, mu, sigma, matchesPlayed);
        }

        public double GetElo(string botId, string anchorBotId = "v0_baseline")
        {
            double anchorMu = _ratings.TryGetValue(anchorBotId, out var anchor)
                ? anchor.Mu
                : Config.InitialMu;
            double mu = _ratings.TryGetValue(botId, out var rating)
                ? rating.Mu
                : Config.InitialMu;
            return Config.BaselineElo + (mu - anchorMu) * Config.EloScale;
        }

        public double GetUncertainty95(string botId)
        {
            double sigma = _ratings.TryGetValue(botId, out var rating)
                ? rating.Sigma
                : Config.InitialSigma;
            return 2.0 * sigma * Config.EloScale;
        }

        public double GetConservativeMu(string botId)
        {
            var r = GetRating(botId);
            return r.Mu - 3.0 * r.Sigma;
        }

        public double GetConservativeElo(string botId, string anchorBotId = "v0_baseline")
        {
            double anchorMu = _ratings.TryGetValue(anchorBotId, out var anchor)
                ? anchor.Mu
                : Config.InitialMu;
            return Config.BaselineElo + (GetConservativeMu(botId) - anchorMu) * Config.EloScale;
        }

        public void UpdateMatch(IReadOnlyList<TeamPerformance> teams)
        {
            ArgumentNullException.ThrowIfNull(teams);
            if (teams.Count == 0)
            {
                return;
            }

            // Validate and collect canonical per-team data
            var uniqueBots = new SortedSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < teams.Count; i++)
            {
                var team = teams[i];
                if (team.BotIds is null || team.BotIds.Count == 0)
                {
                    throw new ArgumentException($"Team at index {i} has zero BotIds.", nameof(teams));
                }
                for (int j = 0; j < team.BotIds.Count; j++)
                {
                    string id = team.BotIds[j];
                    if (string.IsNullOrWhiteSpace(id))
                    {
                        throw new ArgumentException("Team contains null or whitespace BotId.", nameof(teams));
                    }
                    uniqueBots.Add(id);
                }
            }

            // 1-2. Ensure bots, apply optional Tau dynamics once per unique bot, and snapshot
            var preMatch = new Dictionary<string, (double Mu, double SigmaSq, int MatchesPlayed)>(uniqueBots.Count, StringComparer.Ordinal);
            double tauSq = Config.Tau * Config.Tau;
            foreach (string botId in uniqueBots)
            {
                var r = EnsureBot(botId);
                double sigmaSq = r.Sigma * r.Sigma;
                if (tauSq > 0.0)
                {
                    sigmaSq += tauSq;
                }
                preMatch[botId] = (r.Mu, sigmaSq, r.MatchesPlayed);
            }

            if (teams.Count == 1)
            {
                return;
            }

            // 3. Canonical sort of teams AND intra-team member ordering for bit-identical permutation invariance
            var canonicalTeams = new CanonicalTeam[teams.Count];
            for (int i = 0; i < teams.Count; i++)
            {
                var src = teams[i];
                var sortedIds = new string[src.BotIds.Count];
                for (int j = 0; j < src.BotIds.Count; j++)
                {
                    sortedIds[j] = src.BotIds[j];
                }
                Array.Sort(sortedIds, StringComparer.Ordinal);

                double muSum = 0.0;
                double sigmaSqSum = 0.0;
                for (int j = 0; j < sortedIds.Length; j++)
                {
                    var snap = preMatch[sortedIds[j]];
                    muSum += snap.Mu;
                    sigmaSqSum += snap.SigmaSq;
                }

                canonicalTeams[i] = new CanonicalTeam(
                    src.Rank,
                    string.Join('\0', sortedIds),
                    sortedIds,
                    muSum,
                    sigmaSqSum);
            }

            Array.Sort(canonicalTeams, static (a, b) =>
            {
                int cmp = a.Rank.CompareTo(b.Rank);
                return cmp != 0 ? cmp : string.CompareOrdinal(a.Key, b.Key);
            });

            // 4. Match scale factor c
            int k = canonicalTeams.Length;
            double betaSq = Config.Beta * Config.Beta;
            double cSq = 0.0;
            for (int q = 0; q < k; q++)
            {
                cSq += canonicalTeams[q].SigmaSq + canonicalTeams[q].BotIds.Length * betaSq;
            }
            if (cSq <= 1e-18 || !double.IsFinite(cSq))
            {
                return;
            }
            double c = Math.Sqrt(cSq);

            // 5. Log-sum-exp stabilized exponentials, tie multiplicities, and suffix sums
            double muMax = double.NegativeInfinity;
            for (int m = 0; m < k; m++)
            {
                if (canonicalTeams[m].Mu > muMax)
                {
                    muMax = canonicalTeams[m].Mu;
                }
            }

            Span<double> e = k <= 64 ? stackalloc double[k] : new double[k];
            Span<int> aCount = k <= 64 ? stackalloc int[k] : new int[k];
            Span<double> sDenom = k <= 64 ? stackalloc double[k] : new double[k];

            for (int m = 0; m < k; m++)
            {
                double exponent = Math.Max((canonicalTeams[m].Mu - muMax) / c, -500.0);
                e[m] = Math.Exp(exponent);
            }

            for (int q = 0; q < k; q++)
            {
                int rankQ = canonicalTeams[q].Rank;
                int ties = 0;
                double suffix = 0.0;
                for (int m = 0; m < k; m++)
                {
                    int rankM = canonicalTeams[m].Rank;
                    if (rankM == rankQ)
                    {
                        ties++;
                    }
                    if (rankM >= rankQ)
                    {
                        suffix += e[m];
                    }
                }
                aCount[q] = Math.Max(1, ties);
                sDenom[q] = Math.Max(suffix, 1e-300);
            }

            // 6-7. Compute team Omega_i / Delta_i and accumulate per-bot updates across slots
            var accum = new Dictionary<string, (double DeltaMu, double ShrinkSum, int SlotCount)>(uniqueBots.Count, StringComparer.Ordinal);
            foreach (string botId in uniqueBots)
            {
                accum[botId] = (0.0, 0.0, 0);
            }

            for (int i = 0; i < k; i++)
            {
                int rankI = canonicalTeams[i].Rank;
                double omega = 0.0;
                double deltaSum = 0.0;

                for (int q = 0; q < k; q++)
                {
                    if (canonicalTeams[q].Rank > rankI)
                    {
                        continue;
                    }
                    double invA = 1.0 / aCount[q];
                    double p = e[i] / sDenom[q];
                    omega += invA * ((q == i ? 1.0 : 0.0) - p);
                    deltaSum += invA * p * (1.0 - p);
                }

                double teamSigma = Math.Sqrt(Math.Max(0.0, canonicalTeams[i].SigmaSq));
                double delta = (teamSigma / c) * deltaSum;

                string[] members = canonicalTeams[i].BotIds;
                for (int m = 0; m < members.Length; m++)
                {
                    string botId = members[m];
                    double slotSigmaSq = preMatch[botId].SigmaSq;
                    double dMu = (slotSigmaSq / c) * omega;
                    double f = (slotSigmaSq / cSq) * delta;

                    var cur = accum[botId];
                    accum[botId] = (cur.DeltaMu + dMu, cur.ShrinkSum + f, cur.SlotCount + 1);
                }
            }

            // Apply simultaneously in canonical BotId order
            foreach (string botId in uniqueBots)
            {
                var prev = preMatch[botId];
                var upd = accum[botId];
                if (upd.SlotCount == 0)
                {
                    continue;
                }

                double newMu = prev.Mu + upd.DeltaMu;
                double avgShrink = upd.ShrinkSum / upd.SlotCount;
                double factor = Math.Max(1.0 - avgShrink, Config.Kappa);
                double newSigmaSq = Math.Max(prev.SigmaSq * factor, 1e-12);
                double newSigma = Math.Sqrt(newSigmaSq);

                if (double.IsFinite(newMu) && double.IsFinite(newSigma) && newSigma > 0.0)
                {
                    _ratings[botId] = new SkillRating(botId, newMu, newSigma, prev.MatchesPlayed + 1);
                }
            }
        }

        private readonly record struct CanonicalTeam(
            int Rank,
            string Key,
            string[] BotIds,
            double Mu,
            double SigmaSq);
    }
}
