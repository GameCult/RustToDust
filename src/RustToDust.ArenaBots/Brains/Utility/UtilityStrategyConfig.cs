using System;
using System.Text.Json.Serialization;
using RustToDust.ArenaBots.Contracts;

namespace RustToDust.ArenaBots.Brains.Utility
{
    public sealed record UtilityStrategyConfig : IBotStrategyConfig
    {
        [JsonIgnore]
        public string ArchitectureId => BrainArchitectureId.Utility;

        public string StrategyId { get; init; } = BotStrategyId.KiteSniper;

        /// <summary>Preferred engagement distance as fraction of max weapon range [0.22..0.95].</summary>
        public float PreferredRangeRatio { get; init; } = 0.72f;

        /// <summary>Thermal ratio above which weapon fire pauses [0.65..0.99].</summary>
        public float ThermalHoldRatio { get; init; } = 0.90f;

        /// <summary>Thermal ratio below which weapon fire resumes [0.35..0.95], strictly below ThermalHoldRatio.</summary>
        public float ThermalResumeRatio { get; init; } = 0.74f;

        /// <summary>Utility weight multiplier for scavenging module drops [0.10..2.50].</summary>
        public float ScavengeDesire { get; init; } = 0.85f;

        /// <summary>Utility multiplier for chassis upgrades [0.20..3.00].</summary>
        public float ChassisUpgradeWeight { get; init; } = 1.25f;

        /// <summary>Utility multiplier for evading incoming hostile ordnance [0.10..2.50].</summary>
        public float OrdnanceDodgeWeight { get; init; } = 1.15f;

        /// <summary>Safe-ring buffer in meters that triggers ring escape consideration [10..120].</summary>
        public float RingPanicBufferM { get; init; } = 36f;

        /// <summary>Score multiplier favoring squadmates' current target in Trios [1.0..2.5].</summary>
        public float FocusFireBonus { get; init; } = 1.30f;

        /// <summary>Hysteresis bonus added to currently active utility action [0.0..0.35].</summary>
        public float ActionHysteresis { get; init; } = 0.08f;

        /// <summary>Enemy CoreHpRatio threshold triggering aggressive EngagePress consideration [0.10..0.85].</summary>
        public float AggressivePushHpRatio { get; init; } = 0.35f;

        public void Validate() => StrategyConfigSchema.ValidateConfig(this);
    }
}
