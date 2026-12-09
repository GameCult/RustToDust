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
                    ChampionBotId: "bt__flank_ambush_e169",
                    ArchitectureId: BrainArchitectureId.BehaviorTree,
                    StrategyId: BotStrategyId.FlankAmbush,
                    Elo: 1424.9330,
                    ConservativeScore: 12.5624,
                    PromotedUtc: "2026-12-09T23:01:21.2386157Z",
                    Config: new BehaviorTreeStrategyConfig
                    {
                        StrategyId = BotStrategyId.FlankAmbush,
                        RingEscapeMarginM = 104.743f,
                        DodgeThreatRadiusM = 90.0f,
                        ThermalPauseRatio = 0.6948f,
                        ThermalResumeRatio = 0.35f,
                        CoverBreakHpRatio = 0.8437f,
                        FlankCosThreshold = 0.9f,
                        EngageRangeRatio = 0.95f,
                        PeekCommitSec = 4.1214f,
                        PatrolSweepRadiusRatio = 0.3312f,
                        RequireLosForFlankPeek = false
                    }),
                new(
                    SlotKey: "behavior_tree__kite_sniper",
                    ChampionBotId: "bt__kite_sniper_e181",
                    ArchitectureId: BrainArchitectureId.BehaviorTree,
                    StrategyId: BotStrategyId.KiteSniper,
                    Elo: 1437.2148,
                    ConservativeScore: 14.3440,
                    PromotedUtc: "2026-12-09T22:22:34.5292677Z",
                    Config: new BehaviorTreeStrategyConfig
                    {
                        StrategyId = BotStrategyId.KiteSniper,
                        RingEscapeMarginM = 47.21f,
                        DodgeThreatRadiusM = 90.0f,
                        ThermalPauseRatio = 0.65f,
                        ThermalResumeRatio = 0.5485f,
                        CoverBreakHpRatio = 0.85f,
                        FlankCosThreshold = 0.4066f,
                        EngageRangeRatio = 0.9052f,
                        PeekCommitSec = 2.0923f,
                        PatrolSweepRadiusRatio = 0.347f,
                        RequireLosForFlankPeek = false
                    }),
                new(
                    SlotKey: "behavior_tree__zone_controller",
                    ChampionBotId: "bt__zone_controller_e169",
                    ArchitectureId: BrainArchitectureId.BehaviorTree,
                    StrategyId: BotStrategyId.ZoneController,
                    Elo: 1408.3307,
                    ConservativeScore: 12.6247,
                    PromotedUtc: "2026-12-09T22:31:33.7908819Z",
                    Config: new BehaviorTreeStrategyConfig
                    {
                        StrategyId = BotStrategyId.ZoneController,
                        RingEscapeMarginM = 120.0f,
                        DodgeThreatRadiusM = 77.2304f,
                        ThermalPauseRatio = 0.7451f,
                        ThermalResumeRatio = 0.4129f,
                        CoverBreakHpRatio = 0.257f,
                        FlankCosThreshold = 0.1916f,
                        EngageRangeRatio = 0.8313f,
                        PeekCommitSec = 3.9255f,
                        PatrolSweepRadiusRatio = 0.2551f,
                        RequireLosForFlankPeek = true
                    }),
                new(
                    SlotKey: "goap__flank_ambush",
                    ChampionBotId: "goap__flank_ambush_e109",
                    ArchitectureId: BrainArchitectureId.Goap,
                    StrategyId: BotStrategyId.FlankAmbush,
                    Elo: 1365.5016,
                    ConservativeScore: 11.9242,
                    PromotedUtc: "2026-12-09T07:17:31.3465021Z",
                    Config: new GoapStrategyConfig
                    {
                        StrategyId = BotStrategyId.FlankAmbush,
                        ReplanIntervalSec = 1.6112f,
                        PlanHorizon = 4,
                        ThermalVentThreshold = 0.98f,
                        MinUpgradeChassisScore = 1,
                        TargetUpgradeCount = 4,
                        FlankAngleBias = 0.2035f,
                        RingMarginM = 120.0f,
                        ActionCostRingEscape = 0.1f,
                        ActionCostScavenge = 0.2f,
                        ActionCostFlank = 4.344f,
                        ActionCostVentInCover = 1.9948f,
                        ActionCostAssault = 0.2f,
                        PreferRangeRatio = 0.708f
                    }),
                new(
                    SlotKey: "goap__salvage_scavenger",
                    ChampionBotId: "goap__salvage_scavenger_e163",
                    ArchitectureId: BrainArchitectureId.Goap,
                    StrategyId: BotStrategyId.SalvageScavenger,
                    Elo: 1531.5273,
                    ConservativeScore: 12.1420,
                    PromotedUtc: "2026-12-09T22:41:18.3857333Z",
                    Config: new GoapStrategyConfig
                    {
                        StrategyId = BotStrategyId.SalvageScavenger,
                        ReplanIntervalSec = 1.3502f,
                        PlanHorizon = 3,
                        ThermalVentThreshold = 0.98f,
                        MinUpgradeChassisScore = 1,
                        TargetUpgradeCount = 3,
                        FlankAngleBias = 0.9f,
                        RingMarginM = 80.1544f,
                        ActionCostRingEscape = 1.9033f,
                        ActionCostScavenge = 4.6323f,
                        ActionCostFlank = 6.2735f,
                        ActionCostVentInCover = 0.2f,
                        ActionCostAssault = 2.361f,
                        PreferRangeRatio = 0.8103f
                    }),
                new(
                    SlotKey: "goap__thermal_brawler",
                    ChampionBotId: "goap__thermal_brawler_e125",
                    ArchitectureId: BrainArchitectureId.Goap,
                    StrategyId: BotStrategyId.ThermalBrawler,
                    Elo: 1451.4268,
                    ConservativeScore: 12.4820,
                    PromotedUtc: "2026-12-09T13:37:01.6231546Z",
                    Config: new GoapStrategyConfig
                    {
                        StrategyId = BotStrategyId.ThermalBrawler,
                        ReplanIntervalSec = 1.4213f,
                        PlanHorizon = 4,
                        ThermalVentThreshold = 0.98f,
                        MinUpgradeChassisScore = 2,
                        TargetUpgradeCount = 4,
                        FlankAngleBias = 0.3006f,
                        RingMarginM = 120.0f,
                        ActionCostRingEscape = 0.1f,
                        ActionCostScavenge = 0.2f,
                        ActionCostFlank = 8.2166f,
                        ActionCostVentInCover = 4.5931f,
                        ActionCostAssault = 0.2f,
                        PreferRangeRatio = 0.2976f
                    }),
                new(
                    SlotKey: "utility__kite_sniper",
                    ChampionBotId: "utility__kite_sniper_e149",
                    ArchitectureId: BrainArchitectureId.Utility,
                    StrategyId: BotStrategyId.KiteSniper,
                    Elo: 1454.2636,
                    ConservativeScore: 13.0904,
                    PromotedUtc: "2026-12-09T20:02:00.4082837Z",
                    Config: new UtilityStrategyConfig
                    {
                        StrategyId = BotStrategyId.KiteSniper,
                        PreferredRangeRatio = 0.5873f,
                        ThermalHoldRatio = 0.9191f,
                        ThermalResumeRatio = 0.7182f,
                        ScavengeDesire = 2.0184f,
                        ChassisUpgradeWeight = 0.9712f,
                        OrdnanceDodgeWeight = 0.6354f,
                        RingPanicBufferM = 39.478f,
                        FocusFireBonus = 2.5f,
                        ActionHysteresis = 0.111f,
                        AggressivePushHpRatio = 0.7782f
                    }),
                new(
                    SlotKey: "utility__thermal_brawler",
                    ChampionBotId: "utility__thermal_brawler_e137",
                    ArchitectureId: BrainArchitectureId.Utility,
                    StrategyId: BotStrategyId.ThermalBrawler,
                    Elo: 1454.8787,
                    ConservativeScore: 12.5862,
                    PromotedUtc: "2026-12-09T17:46:33.2117478Z",
                    Config: new UtilityStrategyConfig
                    {
                        StrategyId = BotStrategyId.ThermalBrawler,
                        PreferredRangeRatio = 0.3175f,
                        ThermalHoldRatio = 0.9549f,
                        ThermalResumeRatio = 0.7875f,
                        ScavengeDesire = 1.8864f,
                        ChassisUpgradeWeight = 2.738f,
                        OrdnanceDodgeWeight = 0.1f,
                        RingPanicBufferM = 120.0f,
                        FocusFireBonus = 1.0405f,
                        ActionHysteresis = 0.2862f,
                        AggressivePushHpRatio = 0.85f
                    }),
                new(
                    SlotKey: "utility__zone_controller",
                    ChampionBotId: "utility__zone_controller_e189",
                    ArchitectureId: BrainArchitectureId.Utility,
                    StrategyId: BotStrategyId.ZoneController,
                    Elo: 1456.9345,
                    ConservativeScore: 14.0978,
                    PromotedUtc: "2026-12-09T21:28:45.0905861Z",
                    Config: new UtilityStrategyConfig
                    {
                        StrategyId = BotStrategyId.ZoneController,
                        PreferredRangeRatio = 0.22f,
                        ThermalHoldRatio = 0.7267f,
                        ThermalResumeRatio = 0.4364f,
                        ScavengeDesire = 1.8851f,
                        ChassisUpgradeWeight = 2.5922f,
                        OrdnanceDodgeWeight = 0.9032f,
                        RingPanicBufferM = 120.0f,
                        FocusFireBonus = 2.1082f,
                        ActionHysteresis = 0.1652f,
                        AggressivePushHpRatio = 0.77f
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
