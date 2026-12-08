using System;
using System.Collections.Generic;
using RustToDust.ArenaBots.Brains.BehaviorTree;
using RustToDust.ArenaBots.Brains.Goap;
using RustToDust.ArenaBots.Brains.Utility;

namespace RustToDust.ArenaBots.Contracts
{
    public sealed record PromotedPresetSpec(
        string SlotKey,
        string ChampionBotId,
        string ArchitectureId,
        string StrategyId,
        double Elo,
        double ConservativeScore,
        string PromotedUtc,
        IBotStrategyConfig Config);

    public static class PromotedPresets
    {
        public static readonly IReadOnlyList<PromotedPresetSpec> All = BuildAll();

        public static bool TryGetBySlotKey(string slotKey, out PromotedPresetSpec spec)
        {
            if (!string.IsNullOrWhiteSpace(slotKey))
            {
                for (int i = 0; i < All.Count; i++)
                {
                    if (string.Equals(All[i].SlotKey, slotKey, StringComparison.Ordinal))
                    {
                        spec = All[i];
                        return true;
                    }
                }
            }
            spec = null!;
            return false;
        }

        public static bool TryGetByChampionBotId(string botId, out PromotedPresetSpec spec)
        {
            if (!string.IsNullOrWhiteSpace(botId))
            {
                for (int i = 0; i < All.Count; i++)
                {
                    if (string.Equals(All[i].ChampionBotId, botId, StringComparison.Ordinal))
                    {
                        spec = All[i];
                        return true;
                    }
                }
            }
            spec = null!;
            return false;
        }

        private static IReadOnlyList<PromotedPresetSpec> BuildAll()
        {
            var presets = new PromotedPresetSpec[]
            {
                new(
                    SlotKey: "behavior_tree__flank_ambush",
                    ChampionBotId: "bt__flank_ambush_e050",
                    ArchitectureId: BrainArchitectureId.BehaviorTree,
                    StrategyId: BotStrategyId.FlankAmbush,
                    Elo: 1803.9715,
                    ConservativeScore: 17.4385,
                    PromotedUtc: "2026-12-08T12:37:38.3648600Z",
                    Config: new BehaviorTreeStrategyConfig
                    {
                        StrategyId = BotStrategyId.FlankAmbush,
                        RingEscapeMarginM = 119.6414f,
                        DodgeThreatRadiusM = 76.6099f,
                        ThermalPauseRatio = 0.99f,
                        ThermalResumeRatio = 0.95f,
                        CoverBreakHpRatio = 0.7197f,
                        FlankCosThreshold = 0.9f,
                        EngageRangeRatio = 0.9037f,
                        PeekCommitSec = 3.0216f,
                        PatrolSweepRadiusRatio = 0.4661f,
                        RequireLosForFlankPeek = false
                    }),
                new(
                    SlotKey: "behavior_tree__kite_sniper",
                    ChampionBotId: "bt__kite_sniper_e054",
                    ArchitectureId: BrainArchitectureId.BehaviorTree,
                    StrategyId: BotStrategyId.KiteSniper,
                    Elo: 1517.2776,
                    ConservativeScore: 12.0757,
                    PromotedUtc: "2026-12-08T12:09:47.6921000Z",
                    Config: new BehaviorTreeStrategyConfig
                    {
                        StrategyId = BotStrategyId.KiteSniper,
                        RingEscapeMarginM = 120.0f,
                        DodgeThreatRadiusM = 32.7411f,
                        ThermalPauseRatio = 0.99f,
                        ThermalResumeRatio = 0.95f,
                        CoverBreakHpRatio = 0.2002f,
                        FlankCosThreshold = 0.1961f,
                        EngageRangeRatio = 0.95f,
                        PeekCommitSec = 3.6056f,
                        PatrolSweepRadiusRatio = 0.2542f,
                        RequireLosForFlankPeek = true
                    }),
                new(
                    SlotKey: "behavior_tree__zone_controller",
                    ChampionBotId: "bt__zone_controller_e022",
                    ArchitectureId: BrainArchitectureId.BehaviorTree,
                    StrategyId: BotStrategyId.ZoneController,
                    Elo: 1590.8885,
                    ConservativeScore: 12.9414,
                    PromotedUtc: "2026-12-08T06:01:06.7347756Z",
                    Config: new BehaviorTreeStrategyConfig
                    {
                        StrategyId = BotStrategyId.ZoneController,
                        RingEscapeMarginM = 120.0f,
                        DodgeThreatRadiusM = 90.0f,
                        ThermalPauseRatio = 0.99f,
                        ThermalResumeRatio = 0.95f,
                        CoverBreakHpRatio = 0.15f,
                        FlankCosThreshold = 0.2663f,
                        EngageRangeRatio = 0.95f,
                        PeekCommitSec = 2.8655f,
                        PatrolSweepRadiusRatio = 0.2856f,
                        RequireLosForFlankPeek = true
                    }),
                new(
                    SlotKey: "goap__flank_ambush",
                    ChampionBotId: "goap__flank_ambush_e018",
                    ArchitectureId: BrainArchitectureId.Goap,
                    StrategyId: BotStrategyId.FlankAmbush,
                    Elo: 1243.6534,
                    ConservativeScore: 6.9858,
                    PromotedUtc: "2026-12-08T10:14:49.5565194Z",
                    Config: new GoapStrategyConfig
                    {
                        StrategyId = BotStrategyId.FlankAmbush,
                        ReplanIntervalSec = 0.5258f,
                        PlanHorizon = 4,
                        ThermalVentThreshold = 0.9149f,
                        MinUpgradeChassisScore = 3,
                        TargetUpgradeCount = 1,
                        FlankAngleBias = -0.1336f,
                        RingMarginM = 98.8062f,
                        ActionCostRingEscape = 1.1687f,
                        ActionCostScavenge = 0.6199f,
                        ActionCostFlank = 2.1347f,
                        ActionCostVentInCover = 4.9487f,
                        ActionCostAssault = 0.2f,
                        PreferRangeRatio = 0.2044f
                    }),
                new(
                    SlotKey: "goap__salvage_scavenger",
                    ChampionBotId: "goap__salvage_scavenger_e057",
                    ArchitectureId: BrainArchitectureId.Goap,
                    StrategyId: BotStrategyId.SalvageScavenger,
                    Elo: 1664.4107,
                    ConservativeScore: 17.5317,
                    PromotedUtc: "2026-12-08T10:05:48.8214592Z",
                    Config: new GoapStrategyConfig
                    {
                        StrategyId = BotStrategyId.SalvageScavenger,
                        ReplanIntervalSec = 0.5264f,
                        PlanHorizon = 5,
                        ThermalVentThreshold = 0.92f,
                        MinUpgradeChassisScore = 3,
                        TargetUpgradeCount = 3,
                        FlankAngleBias = 0.8256f,
                        RingMarginM = 120.0f,
                        ActionCostRingEscape = 0.1f,
                        ActionCostScavenge = 6.4208f,
                        ActionCostFlank = 2.8682f,
                        ActionCostVentInCover = 7.1005f,
                        ActionCostAssault = 3.1217f,
                        PreferRangeRatio = 0.7659f
                    }),
                new(
                    SlotKey: "goap__thermal_brawler",
                    ChampionBotId: "goap__thermal_brawler_e101",
                    ArchitectureId: BrainArchitectureId.Goap,
                    StrategyId: BotStrategyId.ThermalBrawler,
                    Elo: 1439.0958,
                    ConservativeScore: 10.9378,
                    PromotedUtc: "2026-12-08T14:14:43.2198730Z",
                    Config: new GoapStrategyConfig
                    {
                        StrategyId = BotStrategyId.ThermalBrawler,
                        ReplanIntervalSec = 1.0054f,
                        PlanHorizon = 4,
                        ThermalVentThreshold = 0.98f,
                        MinUpgradeChassisScore = 1,
                        TargetUpgradeCount = 4,
                        FlankAngleBias = 0.8159f,
                        RingMarginM = 120.0f,
                        ActionCostRingEscape = 0.1f,
                        ActionCostScavenge = 0.2f,
                        ActionCostFlank = 7.1325f,
                        ActionCostVentInCover = 4.5796f,
                        ActionCostAssault = 0.2f,
                        PreferRangeRatio = 0.2f
                    }),
                new(
                    SlotKey: "utility__kite_sniper",
                    ChampionBotId: "utility__kite_sniper_e046",
                    ArchitectureId: BrainArchitectureId.Utility,
                    StrategyId: BotStrategyId.KiteSniper,
                    Elo: 1475.0996,
                    ConservativeScore: 11.5748,
                    PromotedUtc: "2026-12-08T08:22:47.7873563Z",
                    Config: new UtilityStrategyConfig
                    {
                        StrategyId = BotStrategyId.KiteSniper,
                        PreferredRangeRatio = 0.6937f,
                        ThermalHoldRatio = 0.99f,
                        ThermalResumeRatio = 0.9038f,
                        ScavengeDesire = 2.5f,
                        ChassisUpgradeWeight = 2.6714f,
                        OrdnanceDodgeWeight = 2.3218f,
                        RingPanicBufferM = 120.0f,
                        FocusFireBonus = 2.5f,
                        ActionHysteresis = 0.2451f,
                        AggressivePushHpRatio = 0.3252f
                    }),
                new(
                    SlotKey: "utility__thermal_brawler",
                    ChampionBotId: "utility__thermal_brawler",
                    ArchitectureId: BrainArchitectureId.Utility,
                    StrategyId: BotStrategyId.ThermalBrawler,
                    Elo: 1200.0,
                    ConservativeScore: 0.0,
                    PromotedUtc: "2026-12-07T16:26:22.9560726Z",
                    Config: new UtilityStrategyConfig
                    {
                        StrategyId = BotStrategyId.ThermalBrawler,
                        PreferredRangeRatio = 0.48f,
                        ThermalHoldRatio = 0.94f,
                        ThermalResumeRatio = 0.79f,
                        ScavengeDesire = 0.85f,
                        ChassisUpgradeWeight = 1.35f,
                        OrdnanceDodgeWeight = 1.05f,
                        RingPanicBufferM = 34.0f,
                        FocusFireBonus = 1.25f,
                        ActionHysteresis = 0.07f,
                        AggressivePushHpRatio = 0.45f
                    }),
                new(
                    SlotKey: "utility__zone_controller",
                    ChampionBotId: "utility__zone_controller_e002",
                    ArchitectureId: BrainArchitectureId.Utility,
                    StrategyId: BotStrategyId.ZoneController,
                    Elo: 1582.6078,
                    ConservativeScore: 14.4193,
                    PromotedUtc: "2026-12-08T01:46:10.7324602Z",
                    Config: new UtilityStrategyConfig
                    {
                        StrategyId = BotStrategyId.ZoneController,
                        PreferredRangeRatio = 0.6395f,
                        ThermalHoldRatio = 0.9294f,
                        ThermalResumeRatio = 0.8193f,
                        ScavengeDesire = 0.8681f,
                        ChassisUpgradeWeight = 1.0653f,
                        OrdnanceDodgeWeight = 0.5187f,
                        RingPanicBufferM = 33.8301f,
                        FocusFireBonus = 1.1253f,
                        ActionHysteresis = 0.0114f,
                        AggressivePushHpRatio = 0.3217f
                    })
            };

            for (int i = 0; i < presets.Length; i++)
            {
                presets[i].Config.Validate();
            }

            return presets;
        }
    }
}
