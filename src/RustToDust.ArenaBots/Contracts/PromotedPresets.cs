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
                    ChampionBotId: "bt__flank_ambush",
                    ArchitectureId: BrainArchitectureId.BehaviorTree,
                    StrategyId: BotStrategyId.FlankAmbush,
                    Elo: 1200.0,
                    ConservativeScore: 0.0,
                    PromotedUtc: "2026-12-07T16:26:22.9560726Z",
                    Config: new BehaviorTreeStrategyConfig
                    {
                        StrategyId = BotStrategyId.FlankAmbush,
                        RingEscapeMarginM = 36f,
                        DodgeThreatRadiusM = 56f,
                        ThermalPauseRatio = 0.89f,
                        ThermalResumeRatio = 0.72f,
                        CoverBreakHpRatio = 0.44f,
                        FlankCosThreshold = 0.2f,
                        EngageRangeRatio = 0.54f,
                        PeekCommitSec = 1.8f,
                        PatrolSweepRadiusRatio = 0.56f,
                        RequireLosForFlankPeek = true
                    }),
                new(
                    SlotKey: "behavior_tree__kite_sniper",
                    ChampionBotId: "bt__kite_sniper",
                    ArchitectureId: BrainArchitectureId.BehaviorTree,
                    StrategyId: BotStrategyId.KiteSniper,
                    Elo: 1200.0,
                    ConservativeScore: 0.0,
                    PromotedUtc: "2026-12-07T16:26:22.9560726Z",
                    Config: new BehaviorTreeStrategyConfig
                    {
                        StrategyId = BotStrategyId.KiteSniper,
                        RingEscapeMarginM = 40f,
                        DodgeThreatRadiusM = 60f,
                        ThermalPauseRatio = 0.88f,
                        ThermalResumeRatio = 0.7f,
                        CoverBreakHpRatio = 0.5f,
                        FlankCosThreshold = 0.4f,
                        EngageRangeRatio = 0.82f,
                        PeekCommitSec = 1.4f,
                        PatrolSweepRadiusRatio = 0.62f,
                        RequireLosForFlankPeek = true
                    }),
                new(
                    SlotKey: "behavior_tree__zone_controller",
                    ChampionBotId: "bt__zone_controller",
                    ArchitectureId: BrainArchitectureId.BehaviorTree,
                    StrategyId: BotStrategyId.ZoneController,
                    Elo: 1200.0,
                    ConservativeScore: 0.0,
                    PromotedUtc: "2026-12-07T16:26:22.9560726Z",
                    Config: new BehaviorTreeStrategyConfig
                    {
                        StrategyId = BotStrategyId.ZoneController,
                        RingEscapeMarginM = 50f,
                        DodgeThreatRadiusM = 55f,
                        ThermalPauseRatio = 0.9f,
                        ThermalResumeRatio = 0.74f,
                        CoverBreakHpRatio = 0.42f,
                        FlankCosThreshold = 0.35f,
                        EngageRangeRatio = 0.66f,
                        PeekCommitSec = 1.5f,
                        PatrolSweepRadiusRatio = 0.4f,
                        RequireLosForFlankPeek = true
                    }),
                new(
                    SlotKey: "goap__flank_ambush",
                    ChampionBotId: "goap__flank_ambush_h06b",
                    ArchitectureId: BrainArchitectureId.Goap,
                    StrategyId: BotStrategyId.FlankAmbush,
                    Elo: 1607.1911,
                    ConservativeScore: 13.5292,
                    PromotedUtc: "2026-12-07T21:22:21.8745454Z",
                    Config: new GoapStrategyConfig
                    {
                        StrategyId = BotStrategyId.FlankAmbush,
                        ReplanIntervalSec = 0.16f,
                        PlanHorizon = 4,
                        ThermalVentThreshold = 0.98f,
                        MinUpgradeChassisScore = 2,
                        TargetUpgradeCount = 1,
                        FlankAngleBias = 0.24f,
                        RingMarginM = 76f,
                        ActionCostRingEscape = 0.16f,
                        ActionCostScavenge = 0.82f,
                        ActionCostFlank = 0.65f,
                        ActionCostVentInCover = 2.15f,
                        ActionCostAssault = 0.52f,
                        PreferRangeRatio = 0.42f
                    }),
                new(
                    SlotKey: "goap__salvage_scavenger",
                    ChampionBotId: "goap__salvage_scavenger",
                    ArchitectureId: BrainArchitectureId.Goap,
                    StrategyId: BotStrategyId.SalvageScavenger,
                    Elo: 1200.0,
                    ConservativeScore: 0.0,
                    PromotedUtc: "2026-12-07T16:26:22.9560726Z",
                    Config: new GoapStrategyConfig
                    {
                        StrategyId = BotStrategyId.SalvageScavenger,
                        ReplanIntervalSec = 0.4f,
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
                    SlotKey: "goap__thermal_brawler",
                    ChampionBotId: "goap__thermal_brawler",
                    ArchitectureId: BrainArchitectureId.Goap,
                    StrategyId: BotStrategyId.ThermalBrawler,
                    Elo: 1200.0,
                    ConservativeScore: 0.0,
                    PromotedUtc: "2026-12-07T16:26:22.9560726Z",
                    Config: new GoapStrategyConfig
                    {
                        StrategyId = BotStrategyId.ThermalBrawler,
                        ReplanIntervalSec = 0.45f,
                        PlanHorizon = 4,
                        ThermalVentThreshold = 0.93f,
                        MinUpgradeChassisScore = 4,
                        TargetUpgradeCount = 2,
                        FlankAngleBias = 0.5f,
                        RingMarginM = 32f,
                        ActionCostRingEscape = 0.7f,
                        ActionCostScavenge = 1.4f,
                        ActionCostFlank = 2f,
                        ActionCostVentInCover = 1.6f,
                        ActionCostAssault = 0.9f,
                        PreferRangeRatio = 0.45f
                    }),
                new(
                    SlotKey: "utility__kite_sniper",
                    ChampionBotId: "utility__kite_sniper_h06",
                    ArchitectureId: BrainArchitectureId.Utility,
                    StrategyId: BotStrategyId.KiteSniper,
                    Elo: 1562.0055,
                    ConservativeScore: 12.1654,
                    PromotedUtc: "2026-12-07T21:15:04.4189475Z",
                    Config: new UtilityStrategyConfig
                    {
                        StrategyId = BotStrategyId.KiteSniper,
                        PreferredRangeRatio = 0.78f,
                        ThermalHoldRatio = 0.985f,
                        ThermalResumeRatio = 0.87f,
                        ScavengeDesire = 1.4f,
                        ChassisUpgradeWeight = 1.9f,
                        OrdnanceDodgeWeight = 1.45f,
                        RingPanicBufferM = 76f,
                        FocusFireBonus = 2.15f,
                        ActionHysteresis = 0.05f,
                        AggressivePushHpRatio = 0.38f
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
                        RingPanicBufferM = 34f,
                        FocusFireBonus = 1.25f,
                        ActionHysteresis = 0.07f,
                        AggressivePushHpRatio = 0.45f
                    }),
                new(
                    SlotKey: "utility__zone_controller",
                    ChampionBotId: "utility__zone_controller",
                    ArchitectureId: BrainArchitectureId.Utility,
                    StrategyId: BotStrategyId.ZoneController,
                    Elo: 1200.0,
                    ConservativeScore: 0.0,
                    PromotedUtc: "2026-12-07T16:26:22.9560726Z",
                    Config: new UtilityStrategyConfig
                    {
                        StrategyId = BotStrategyId.ZoneController,
                        PreferredRangeRatio = 0.66f,
                        ThermalHoldRatio = 0.9f,
                        ThermalResumeRatio = 0.74f,
                        ScavengeDesire = 0.95f,
                        ChassisUpgradeWeight = 1.25f,
                        OrdnanceDodgeWeight = 1.2f,
                        RingPanicBufferM = 52f,
                        FocusFireBonus = 1.4f,
                        ActionHysteresis = 0.1f,
                        AggressivePushHpRatio = 0.32f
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
