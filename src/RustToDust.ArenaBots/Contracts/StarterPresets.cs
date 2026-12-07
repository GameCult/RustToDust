using System;
using System.Collections.Generic;
using RustToDust.ArenaBots.Brains.BehaviorTree;
using RustToDust.ArenaBots.Brains.Goap;
using RustToDust.ArenaBots.Brains.Utility;

namespace RustToDust.ArenaBots.Contracts
{
    public sealed record StarterPresetSpec(
        string BotId,
        string ArchitectureId,
        string StrategyId,
        IBotStrategyConfig Config,
        bool IsPublicBenchAnchor = false);

    public static class StarterPresets
    {
        public static readonly IReadOnlyList<StarterPresetSpec> All = BuildAll();

        private static IReadOnlyList<StarterPresetSpec> BuildAll()
        {
            var presets = new StarterPresetSpec[]
            {
                // Utility AI (3 active starters)
                new(
                    BotId: "utility__kite_sniper",
                    ArchitectureId: BrainArchitectureId.Utility,
                    StrategyId: BotStrategyId.KiteSniper,
                    Config: new UtilityStrategyConfig
                    {
                        StrategyId = BotStrategyId.KiteSniper,
                        PreferredRangeRatio = 0.80f,
                        ThermalHoldRatio = 0.88f,
                        ThermalResumeRatio = 0.70f,
                        ScavengeDesire = 0.75f,
                        ChassisUpgradeWeight = 1.15f,
                        OrdnanceDodgeWeight = 1.35f,
                        RingPanicBufferM = 40f,
                        FocusFireBonus = 1.35f,
                        ActionHysteresis = 0.08f,
                        AggressivePushHpRatio = 0.25f
                    },
                    IsPublicBenchAnchor: true),

                new(
                    BotId: "utility__thermal_brawler",
                    ArchitectureId: BrainArchitectureId.Utility,
                    StrategyId: BotStrategyId.ThermalBrawler,
                    Config: new UtilityStrategyConfig
                    {
                        StrategyId = BotStrategyId.ThermalBrawler,
                        PreferredRangeRatio = 0.48f,
                        ThermalHoldRatio = 0.94f,
                        ThermalResumeRatio = 0.79f,
                        ScavengeDesire = 0.85f,
                        ChassisUpgradeWeight = 1.35f,
                        OrdnanceDodgeWeight = 1.05f,
                        RingPanicBufferM = 34f,
                        FocusFireBonus = 1.25f,
                        ActionHysteresis = 0.07f,
                        AggressivePushHpRatio = 0.45f
                    }),

                new(
                    BotId: "utility__zone_controller",
                    ArchitectureId: BrainArchitectureId.Utility,
                    StrategyId: BotStrategyId.ZoneController,
                    Config: new UtilityStrategyConfig
                    {
                        StrategyId = BotStrategyId.ZoneController,
                        PreferredRangeRatio = 0.66f,
                        ThermalHoldRatio = 0.90f,
                        ThermalResumeRatio = 0.74f,
                        ScavengeDesire = 0.95f,
                        ChassisUpgradeWeight = 1.25f,
                        OrdnanceDodgeWeight = 1.20f,
                        RingPanicBufferM = 52f,
                        FocusFireBonus = 1.40f,
                        ActionHysteresis = 0.10f,
                        AggressivePushHpRatio = 0.32f
                    }),

                // Symbolic A* GOAP (3 active starters)
                new(
                    BotId: "goap__salvage_scavenger",
                    ArchitectureId: BrainArchitectureId.Goap,
                    StrategyId: BotStrategyId.SalvageScavenger,
                    Config: new GoapStrategyConfig
                    {
                        StrategyId = BotStrategyId.SalvageScavenger,
                        ReplanIntervalSec = 0.40f,
                        PlanHorizon = 5,
                        ThermalVentThreshold = 0.88f,
                        MinUpgradeChassisScore = 5,
                        TargetUpgradeCount = 2,
                        FlankAngleBias = 0.35f,
                        RingMarginM = 38f,
                        ActionCostRingEscape = 0.6f,
                        ActionCostScavenge = 0.9f,
                        ActionCostFlank = 1.8f,
                        ActionCostVentInCover = 1.4f,
                        ActionCostAssault = 1.3f,
                        PreferRangeRatio = 0.58f
                    }),

                new(
                    BotId: "goap__flank_ambush",
                    ArchitectureId: BrainArchitectureId.Goap,
                    StrategyId: BotStrategyId.FlankAmbush,
                    Config: new GoapStrategyConfig
                    {
                        StrategyId = BotStrategyId.FlankAmbush,
                        ReplanIntervalSec = 0.35f,
                        PlanHorizon = 5,
                        ThermalVentThreshold = 0.86f,
                        MinUpgradeChassisScore = 4,
                        TargetUpgradeCount = 2,
                        FlankAngleBias = 0.15f,
                        RingMarginM = 36f,
                        ActionCostRingEscape = 0.7f,
                        ActionCostScavenge = 1.5f,
                        ActionCostFlank = 1.1f,
                        ActionCostVentInCover = 1.3f,
                        ActionCostAssault = 1.1f,
                        PreferRangeRatio = 0.52f
                    },
                    IsPublicBenchAnchor: true),

                new(
                    BotId: "goap__thermal_brawler",
                    ArchitectureId: BrainArchitectureId.Goap,
                    StrategyId: BotStrategyId.ThermalBrawler,
                    Config: new GoapStrategyConfig
                    {
                        StrategyId = BotStrategyId.ThermalBrawler,
                        ReplanIntervalSec = 0.45f,
                        PlanHorizon = 4,
                        ThermalVentThreshold = 0.93f,
                        MinUpgradeChassisScore = 4,
                        TargetUpgradeCount = 2,
                        FlankAngleBias = 0.50f,
                        RingMarginM = 32f,
                        ActionCostRingEscape = 0.7f,
                        ActionCostScavenge = 1.4f,
                        ActionCostFlank = 2.0f,
                        ActionCostVentInCover = 1.6f,
                        ActionCostAssault = 0.9f,
                        PreferRangeRatio = 0.45f
                    }),

                // Compositional Behavior Tree (3 active starters)
                new(
                    BotId: "bt__kite_sniper",
                    ArchitectureId: BrainArchitectureId.BehaviorTree,
                    StrategyId: BotStrategyId.KiteSniper,
                    Config: new BehaviorTreeStrategyConfig
                    {
                        StrategyId = BotStrategyId.KiteSniper,
                        RingEscapeMarginM = 40f,
                        DodgeThreatRadiusM = 60f,
                        ThermalPauseRatio = 0.88f,
                        ThermalResumeRatio = 0.70f,
                        CoverBreakHpRatio = 0.50f,
                        FlankCosThreshold = 0.40f,
                        EngageRangeRatio = 0.82f,
                        PeekCommitSec = 1.4f,
                        PatrolSweepRadiusRatio = 0.62f,
                        RequireLosForFlankPeek = true
                    }),

                new(
                    BotId: "bt__flank_ambush",
                    ArchitectureId: BrainArchitectureId.BehaviorTree,
                    StrategyId: BotStrategyId.FlankAmbush,
                    Config: new BehaviorTreeStrategyConfig
                    {
                        StrategyId = BotStrategyId.FlankAmbush,
                        RingEscapeMarginM = 36f,
                        DodgeThreatRadiusM = 56f,
                        ThermalPauseRatio = 0.89f,
                        ThermalResumeRatio = 0.72f,
                        CoverBreakHpRatio = 0.44f,
                        FlankCosThreshold = 0.20f,
                        EngageRangeRatio = 0.54f,
                        PeekCommitSec = 1.8f,
                        PatrolSweepRadiusRatio = 0.56f,
                        RequireLosForFlankPeek = true
                    }),

                new(
                    BotId: "bt__zone_controller",
                    ArchitectureId: BrainArchitectureId.BehaviorTree,
                    StrategyId: BotStrategyId.ZoneController,
                    Config: new BehaviorTreeStrategyConfig
                    {
                        StrategyId = BotStrategyId.ZoneController,
                        RingEscapeMarginM = 50f,
                        DodgeThreatRadiusM = 55f,
                        ThermalPauseRatio = 0.90f,
                        ThermalResumeRatio = 0.74f,
                        CoverBreakHpRatio = 0.42f,
                        FlankCosThreshold = 0.35f,
                        EngageRangeRatio = 0.66f,
                        PeekCommitSec = 1.5f,
                        PatrolSweepRadiusRatio = 0.40f,
                        RequireLosForFlankPeek = true
                    },
                    IsPublicBenchAnchor: true)
            };

            for (int i = 0; i < presets.Length; i++)
            {
                presets[i].Config.Validate();
            }

            return presets;
        }

        public static IReadOnlyList<BotRegistryEntry> BuildRegistryEntries()
        {
            var entries = new List<BotRegistryEntry>(All.Count);
            for (int i = 0; i < All.Count; i++)
            {
                StarterPresetSpec preset = All[i];
                var desc = BrainArchitectureRegistry.GetRequired(preset.ArchitectureId);
                entries.Add(new BotRegistryEntry(
                    Id: preset.BotId,
                    IsCalibration: false,
                    BrainType: desc.BrainType,
                    Create: () => BrainArchitectureRegistry.CreateConfiguredBrain(preset.BotId, preset.Config),
                    ArchitectureId: preset.ArchitectureId,
                    StrategyId: preset.StrategyId,
                    IsFrozenAnchor: preset.IsPublicBenchAnchor));
            }
            return entries;
        }
    }
}
