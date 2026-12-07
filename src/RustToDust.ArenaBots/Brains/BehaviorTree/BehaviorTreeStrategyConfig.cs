using System;
using System.Text.Json.Serialization;
using RustToDust.ArenaBots.Contracts;

namespace RustToDust.ArenaBots.Brains.BehaviorTree
{
    public sealed record BehaviorTreeStrategyConfig : IBotStrategyConfig
    {
        [JsonIgnore]
        public string ArchitectureId => BrainArchitectureId.BehaviorTree;

        public string StrategyId { get; init; } = BotStrategyId.ZoneController;

        /// <summary>Safe-ring margin in meters below which the RingEscape subtree preempts [12..120].</summary>
        public float RingEscapeMarginM { get; init; } = 36f;

        /// <summary>Incoming ordnance detection radius in meters [18..90].</summary>
        public float DodgeThreatRadiusM { get; init; } = 55f;

        /// <summary>Thermal ratio that triggers pause-fire / cool subtree [0.65..0.99].</summary>
        public float ThermalPauseRatio { get; init; } = 0.90f;

        /// <summary>Thermal ratio that exits cooling state [0.35..0.95], strictly below ThermalPauseRatio.</summary>
        public float ThermalResumeRatio { get; init; } = 0.72f;

        /// <summary>Self CoreHpRatio below which cover-break subtree triggers when threatened [0.15..0.85].</summary>
        public float CoverBreakHpRatio { get; init; } = 0.45f;

        /// <summary>Enemy facing cosine above which FlankAmbush subtree repositions to flank [-0.5..0.9].</summary>
        public float FlankCosThreshold { get; init; } = 0.30f;

        /// <summary>Preferred engagement range as fraction of max weapon range [0.25..0.95].</summary>
        public float EngageRangeRatio { get; init; } = 0.68f;

        /// <summary>Duration in seconds to commit to a peek/fire window before re-evaluating cover [0.4..4.5].</summary>
        public float PeekCommitSec { get; init; } = 1.6f;

        /// <summary>Fraction of safe-ring radius swept during zone patrol [0.15..0.88].</summary>
        public float PatrolSweepRadiusRatio { get; init; } = 0.52f;

        /// <summary>Whether flank-peek sequence requires verified line of sight before firing.</summary>
        public bool RequireLosForFlankPeek { get; init; } = true;

        public void Validate() => StrategyConfigSchema.ValidateConfig(this);
    }
}
