using System;
using System.Text.Json.Serialization;
using RustToDust.ArenaBots.Contracts;

namespace RustToDust.ArenaBots.Brains.Goap
{
    public sealed record GoapStrategyConfig : IBotStrategyConfig
    {
        [JsonIgnore]
        public string ArchitectureId => BrainArchitectureId.Goap;

        public string StrategyId { get; init; } = BotStrategyId.SalvageScavenger;

        /// <summary>Seconds between periodic symbolic replans when world facts have not invalidated plan [0.15..2.0].</summary>
        public float ReplanIntervalSec { get; init; } = 0.45f;

        /// <summary>Maximum number of symbolic plan steps explored by A* [2..6].</summary>
        public int PlanHorizon { get; init; } = 4;

        /// <summary>Thermal ratio above which world state marks NeedsVent [0.60..0.98].</summary>
        public float ThermalVentThreshold { get; init; } = 0.88f;

        /// <summary>Minimum chassis upgrade score before stopping aggressive chassis hunting [1..12].</summary>
        public int MinUpgradeChassisScore { get; init; } = 4;

        /// <summary>Target operational weapon count desired before full assault [1..4].</summary>
        public int TargetUpgradeCount { get; init; } = 2;

        /// <summary>Cosine threshold of enemy facing alignment; above this value target is facing us and needs flanking [-0.5..0.9].</summary>
        public float FlankAngleBias { get; init; } = 0.25f;

        /// <summary>Safe ring margin in meters required for world state InsideSafeRing [12..120].</summary>
        public float RingMarginM { get; init; } = 36f;

        /// <summary>A* cost for EscapeRing action [0.1..10.0].</summary>
        public float ActionCostRingEscape { get; init; } = 0.8f;

        /// <summary>A* cost for AcquireChassis / AcquireModule scavenge actions [0.2..10.0].</summary>
        public float ActionCostScavenge { get; init; } = 1.4f;

        /// <summary>A* cost for FlankTarget maneuver [0.2..10.0].</summary>
        public float ActionCostFlank { get; init; } = 1.6f;

        /// <summary>A* cost for VentInCover action [0.2..10.0].</summary>
        public float ActionCostVentInCover { get; init; } = 1.5f;

        /// <summary>A* cost for direct Assault action [0.2..10.0].</summary>
        public float ActionCostAssault { get; init; } = 1.2f;

        /// <summary>Preferred firing stand-off as fraction of max weapon range [0.20..0.90].</summary>
        public float PreferRangeRatio { get; init; } = 0.56f;

        public void Validate()
        {
            if (string.Equals(StrategyId, BotStrategyId.KiteSniper, StringComparison.Ordinal) ||
                !BrainArchitectureRegistry.IsCompatible(BrainArchitectureId.Goap, StrategyId))
            {
                throw new IncompatibleStrategyException(
                    BrainArchitectureId.Goap,
                    StrategyId,
                    "GoapBrain plans discrete state transitions and does not implement continuous kite-sniper spacing; use UtilityBrain or BehaviorTreeBrain.");
            }

            EnsureRange(ReplanIntervalSec, 0.15f, 2.0f, nameof(ReplanIntervalSec));
            if (PlanHorizon < 2 || PlanHorizon > 6)
            {
                throw new ArgumentException($"PlanHorizon={PlanHorizon} must be within [2, 6].", nameof(PlanHorizon));
            }
            EnsureRange(ThermalVentThreshold, 0.60f, 0.98f, nameof(ThermalVentThreshold));
            if (MinUpgradeChassisScore < 1 || MinUpgradeChassisScore > 12)
            {
                throw new ArgumentException($"MinUpgradeChassisScore={MinUpgradeChassisScore} must be within [1, 12].", nameof(MinUpgradeChassisScore));
            }
            if (TargetUpgradeCount < 1 || TargetUpgradeCount > 4)
            {
                throw new ArgumentException($"TargetUpgradeCount={TargetUpgradeCount} must be within [1, 4].", nameof(TargetUpgradeCount));
            }
            EnsureRange(FlankAngleBias, -0.50f, 0.90f, nameof(FlankAngleBias));
            EnsureRange(RingMarginM, 12f, 120f, nameof(RingMarginM));
            EnsureRange(ActionCostRingEscape, 0.1f, 10.0f, nameof(ActionCostRingEscape));
            EnsureRange(ActionCostScavenge, 0.2f, 10.0f, nameof(ActionCostScavenge));
            EnsureRange(ActionCostFlank, 0.2f, 10.0f, nameof(ActionCostFlank));
            EnsureRange(ActionCostVentInCover, 0.2f, 10.0f, nameof(ActionCostVentInCover));
            EnsureRange(ActionCostAssault, 0.2f, 10.0f, nameof(ActionCostAssault));
            EnsureRange(PreferRangeRatio, 0.20f, 0.90f, nameof(PreferRangeRatio));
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
