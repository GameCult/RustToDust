using System;
using System.Collections.Generic;

namespace RustToDust.ArenaBench.League
{
    public enum BenchmarkTrack
    {
        OneShot,
        Iterative
    }

    public sealed record BotCandidateSpec(
        string BotId,
        string ArchitectureId,
        string StrategyId,
        string ConfigJson,
        string? ParentChampionId = null,
        string? Hypothesis = null,
        string? AuthorAgent = null,
        string? CreatedUtc = null)
    {
        public string SlotKey => $"{ArchitectureId}__{StrategyId}";
    }

    public sealed record ChampionHistoryEntry(
        string BotId,
        string ArchitectureId,
        string StrategyId,
        string ConfigJson,
        string PromotedUtc,
        string ReplacedUtc,
        string? EvalRunId,
        double ConservativeScore,
        double Elo,
        double Mu,
        double Sigma);

    public sealed record ChampionSlot(
        string SlotKey,
        string ArchitectureId,
        string StrategyId,
        string BotId,
        string ConfigJson,
        string PromotedUtc,
        string? EvalRunId,
        double ConservativeScore,
        double Elo,
        double Mu,
        double Sigma,
        List<ChampionHistoryEntry> History);

    public sealed record LeagueRosterState(
        int SchemaVersion,
        string UpdatedUtc,
        Dictionary<string, ChampionSlot> Champions);

    public sealed record HypothesisRecord(
        string HypothesisId,
        string TimestampUtc,
        string AuthorAgent,
        string SlotKey,
        string CandidateBotId,
        string? ParentChampionId,
        string Hypothesis,
        string Status,
        string? DevRunId = null,
        string? EvalRunId = null,
        double CandidateConservativeScore = 0.0,
        double IncumbentConservativeScore = 0.0,
        double ConservativeLift = 0.0,
        double CandidateElo = 0.0,
        double IncumbentElo = 0.0,
        double AvgDamageDealt = 0.0,
        double AvgDamageTaken = 0.0,
        double AvgHeatStalls = 0.0,
        double AvgSalvagePickups = 0.0,
        double RingDeathPct = 0.0,
        double AvgEngagementRangeM = 0.0,
        double AvgCpuMsPerTick = 0.0,
        string? Reason = null);

    public sealed record PromotionVerdict(
        bool Promoted,
        string SlotKey,
        string CandidateBotId,
        string IncumbentBotId,
        BenchmarkSuite Suite,
        bool StrictCpu,
        double MinLift,
        double CandidateConservativeScore,
        double IncumbentConservativeScore,
        double ConservativeLift,
        double CandidateElo,
        double IncumbentElo,
        int CandidateMatches,
        bool Disqualified,
        string Reason);

    public sealed record MatchSlotTelemetryRow(
        string RunId,
        int FixtureIndex,
        string Map,
        int Seed,
        byte SquadSize,
        bool WithDrop,
        int SlotId,
        byte SquadId,
        string BotId,
        string ArchitectureId,
        string StrategyId,
        int Place,
        bool Survived,
        int ContenderKills,
        int SpectatorKills,
        float DamageDealt,
        float DamageTaken,
        int UpgradesCompleted,
        float SurvivalSec,
        int HeatStalls,
        int SalvagePickups,
        int RingDeaths,
        string EliminationCause,
        double MeanEngagementRangeM,
        int EngagementHitCount,
        double AvgCpuMsPerTick,
        double MaxDecisionMs,
        double PreMu,
        double PreSigma,
        double PostMu,
        double PostSigma,
        float HealingDone = 0f,
        int RepairPickups = 0,
        int ContestedPickups = 0);

    public sealed record BenchmarkSubmissionReport(
        string SubmissionId,
        string BotId,
        BenchmarkTrack Track,
        string SourcePath,
        string SourceKind,
        string SourceSha256,
        string Suite,
        string TimestampUtc,
        double Elo,
        double Uncertainty95,
        double Mu,
        double Sigma,
        double ConservativeScore,
        int Rank,
        int TotalCompetitors,
        double WinPct,
        double Top3Pct,
        double KillsPerMatch,
        double AvgDamageDealt,
        double AvgDamageTaken,
        double AvgHeatStalls,
        double AvgSalvagePickups,
        double RingDeathPct,
        double AvgEngagementRangeM,
        double AvgCpuMsPerTick,
        double MaxTickMs,
        bool Disqualified,
        string Status,
        IReadOnlyList<string> AnchorBots,
        string? JsonPath = null,
        string? MarkdownPath = null,
        string? TelemetryNdjsonPath = null);
}
