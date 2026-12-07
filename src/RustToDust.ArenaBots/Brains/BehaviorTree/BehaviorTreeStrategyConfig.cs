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

        public void Validate()
        {
            if (string.Equals(StrategyId, BotStrategyId.SalvageScavenger, StringComparison.Ordinal) ||
                string.Equals(StrategyId, BotStrategyId.ThermalBrawler, StringComparison.Ordinal) ||
                !BrainArchitectureRegistry.IsCompatible(BrainArchitectureId.BehaviorTree, StrategyId))
            {
                throw new IncompatibleStrategyException(
                    BrainArchitectureId.BehaviorTree,
                    StrategyId,
                    "BehaviorTreeBrain does not support salvage_scavenger or thermal_brawler doctrines; use GoapBrain or UtilityBrain.");
            }

            EnsureRange(RingEscapeMarginM, 12f, 120f, nameof(RingEscapeMarginM));
            EnsureRange(DodgeThreatRadiusM, 18f, 90f, nameof(DodgeThreatRadiusM));
            EnsureRange(ThermalPauseRatio, 0.65f, 0.99f, nameof(ThermalPauseRatio));
            EnsureRange(ThermalResumeRatio, 0.35f, 0.95f, nameof(ThermalResumeRatio));
            if (ThermalResumeRatio >= ThermalPauseRatio - 0.02f)
            {
                throw new ArgumentException("ThermalResumeRatio must be at least 0.02 below ThermalPauseRatio.");
            }
            EnsureRange(CoverBreakHpRatio, 0.15f, 0.85f, nameof(CoverBreakHpRatio));
            EnsureRange(FlankCosThreshold, -0.50f, 0.90f, nameof(FlankCosThreshold));
            EnsureRange(EngageRangeRatio, 0.25f, 0.95f, nameof(EngageRangeRatio));
            EnsureRange(PeekCommitSec, 0.4f, 4.5f, nameof(PeekCommitSec));
            EnsureRange(PatrolSweepRadiusRatio, 0.15f, 0.88f, nameof(PatrolSweepRadiusRatio));
        }

        private static void EnsureRange(float val, float min, float max, string name)
        {
            if (!float.IsFinite(val) || val < min || val > max)
            {
                throw new ArgumentException($"Parameter '{name}'={val} must be finite within [{min}, {max}].", name);
            }
        }
    }
}
