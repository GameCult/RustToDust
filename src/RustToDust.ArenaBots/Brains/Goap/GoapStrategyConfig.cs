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

        public void Validate() => StrategyConfigSchema.ValidateConfig(this);
    }
}
