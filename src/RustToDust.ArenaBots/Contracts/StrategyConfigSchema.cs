using System;
using System.Collections.Generic;
using RustToDust.ArenaBots.Brains.BehaviorTree;
using RustToDust.ArenaBots.Brains.Goap;
using RustToDust.ArenaBots.Brains.Utility;

namespace RustToDust.ArenaBots.Contracts
{
    public sealed record ParamSpec(
        string Name,
        float Min,
        float Max,
        bool IsInteger = false,
        bool IsBoolean = false,
        string TelemetryHint = "");

    public static class StrategyConfigSchema
    {
        public static readonly IReadOnlyList<ParamSpec> UtilityParams = new ParamSpec[]
        {
            new("PreferredRangeRatio", 0.22f, 0.95f, TelemetryHint: "range"),
            new("ThermalHoldRatio", 0.65f, 0.99f, TelemetryHint: "thermal_hold"),
            new("ThermalResumeRatio", 0.35f, 0.95f, TelemetryHint: "thermal_resume"),
            new("ScavengeDesire", 0.10f, 2.50f, TelemetryHint: "scavenge"),
            new("ChassisUpgradeWeight", 0.20f, 3.00f, TelemetryHint: "chassis_upgrade"),
            new("OrdnanceDodgeWeight", 0.10f, 2.50f, TelemetryHint: "dodge"),
            new("RingPanicBufferM", 10f, 120f, TelemetryHint: "ring_margin"),
            new("FocusFireBonus", 1.0f, 2.50f, TelemetryHint: "focus_fire"),
            new("ActionHysteresis", 0.0f, 0.35f, TelemetryHint: "hysteresis"),
            new("AggressivePushHpRatio", 0.10f, 0.85f, TelemetryHint: "aggression")
        };

        public static readonly IReadOnlyList<ParamSpec> GoapParams = new ParamSpec[]
        {
            new("ReplanIntervalSec", 0.15f, 2.0f, TelemetryHint: "replan"),
            new("PlanHorizon", 2f, 6f, IsInteger: true, TelemetryHint: "horizon"),
            new("ThermalVentThreshold", 0.60f, 0.98f, TelemetryHint: "thermal_hold"),
            new("MinUpgradeChassisScore", 1f, 12f, IsInteger: true, TelemetryHint: "chassis_score"),
            new("TargetUpgradeCount", 1f, 4f, IsInteger: true, TelemetryHint: "upgrade_count"),
            new("FlankAngleBias", -0.50f, 0.90f, TelemetryHint: "flank"),
            new("RingMarginM", 12f, 120f, TelemetryHint: "ring_margin"),
            new("ActionCostRingEscape", 0.1f, 10.0f, TelemetryHint: "cost_ring"),
            new("ActionCostScavenge", 0.2f, 10.0f, TelemetryHint: "cost_scavenge"),
            new("ActionCostFlank", 0.2f, 10.0f, TelemetryHint: "cost_flank"),
            new("ActionCostVentInCover", 0.2f, 10.0f, TelemetryHint: "cost_vent"),
            new("ActionCostAssault", 0.2f, 10.0f, TelemetryHint: "cost_assault"),
            new("PreferRangeRatio", 0.20f, 0.90f, TelemetryHint: "range")
        };

        public static readonly IReadOnlyList<ParamSpec> BehaviorTreeParams = new ParamSpec[]
        {
            new("RingEscapeMarginM", 12f, 120f, TelemetryHint: "ring_margin"),
            new("DodgeThreatRadiusM", 18f, 90f, TelemetryHint: "dodge"),
            new("ThermalPauseRatio", 0.65f, 0.99f, TelemetryHint: "thermal_hold"),
            new("ThermalResumeRatio", 0.35f, 0.95f, TelemetryHint: "thermal_resume"),
            new("CoverBreakHpRatio", 0.15f, 0.85f, TelemetryHint: "cover_hp"),
            new("FlankCosThreshold", -0.50f, 0.90f, TelemetryHint: "flank"),
            new("EngageRangeRatio", 0.25f, 0.95f, TelemetryHint: "range"),
            new("PeekCommitSec", 0.4f, 4.5f, TelemetryHint: "peek"),
            new("PatrolSweepRadiusRatio", 0.15f, 0.88f, TelemetryHint: "patrol"),
            new("RequireLosForFlankPeek", 0f, 1f, IsBoolean: true, TelemetryHint: "los_peek")
        };

        public static IReadOnlyList<ParamSpec> GetSchema(string architectureId)
        {
            return architectureId switch
            {
                BrainArchitectureId.Utility => UtilityParams,
                BrainArchitectureId.Goap => GoapParams,
                BrainArchitectureId.BehaviorTree => BehaviorTreeParams,
                _ => throw new KeyNotFoundException($"No StrategyConfigSchema defined for architecture '{architectureId}'.")
            };
        }

        public static double[] EncodeNormalized(IBotStrategyConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);
            ValidateConfig(config);

            switch (config)
            {
                case UtilityStrategyConfig u:
                    return new[]
                    {
                        Norm(u.PreferredRangeRatio, UtilityParams[0]),
                        Norm(u.ThermalHoldRatio, UtilityParams[1]),
                        Norm(u.ThermalResumeRatio, UtilityParams[2]),
                        Norm(u.ScavengeDesire, UtilityParams[3]),
                        Norm(u.ChassisUpgradeWeight, UtilityParams[4]),
                        Norm(u.OrdnanceDodgeWeight, UtilityParams[5]),
                        Norm(u.RingPanicBufferM, UtilityParams[6]),
                        Norm(u.FocusFireBonus, UtilityParams[7]),
                        Norm(u.ActionHysteresis, UtilityParams[8]),
                        Norm(u.AggressivePushHpRatio, UtilityParams[9])
                    };

                case GoapStrategyConfig g:
                    return new[]
                    {
                        Norm(g.ReplanIntervalSec, GoapParams[0]),
                        Norm(g.PlanHorizon, GoapParams[1]),
                        Norm(g.ThermalVentThreshold, GoapParams[2]),
                        Norm(g.MinUpgradeChassisScore, GoapParams[3]),
                        Norm(g.TargetUpgradeCount, GoapParams[4]),
                        Norm(g.FlankAngleBias, GoapParams[5]),
                        Norm(g.RingMarginM, GoapParams[6]),
                        Norm(g.ActionCostRingEscape, GoapParams[7]),
                        Norm(g.ActionCostScavenge, GoapParams[8]),
                        Norm(g.ActionCostFlank, GoapParams[9]),
                        Norm(g.ActionCostVentInCover, GoapParams[10]),
                        Norm(g.ActionCostAssault, GoapParams[11]),
                        Norm(g.PreferRangeRatio, GoapParams[12])
                    };

                case BehaviorTreeStrategyConfig b:
                    return new[]
                    {
                        Norm(b.RingEscapeMarginM, BehaviorTreeParams[0]),
                        Norm(b.DodgeThreatRadiusM, BehaviorTreeParams[1]),
                        Norm(b.ThermalPauseRatio, BehaviorTreeParams[2]),
                        Norm(b.ThermalResumeRatio, BehaviorTreeParams[3]),
                        Norm(b.CoverBreakHpRatio, BehaviorTreeParams[4]),
                        Norm(b.FlankCosThreshold, BehaviorTreeParams[5]),
                        Norm(b.EngageRangeRatio, BehaviorTreeParams[6]),
                        Norm(b.PeekCommitSec, BehaviorTreeParams[7]),
                        Norm(b.PatrolSweepRadiusRatio, BehaviorTreeParams[8]),
                        b.RequireLosForFlankPeek ? 1.0 : 0.0
                    };

                default:
                    throw new ArgumentException($"Unsupported strategy config type '{config.GetType().Name}'.", nameof(config));
            }
        }

        public static IBotStrategyConfig DecodeNormalized(
            string architectureId,
            string strategyId,
            ReadOnlySpan<double> normalized)
        {
            var descriptor = BrainArchitectureRegistry.GetRequired(architectureId);
            descriptor.EnsureCompatible(strategyId);

            var schema = GetSchema(architectureId);
            if (normalized.Length != schema.Count)
            {
                throw new ArgumentException(
                    $"Expected normalized vector of length {schema.Count} for architecture '{architectureId}', got {normalized.Length}.",
                    nameof(normalized));
            }

            IBotStrategyConfig config;
            switch (architectureId)
            {
                case BrainArchitectureId.Utility:
                {
                    float hold = DenormFloat(normalized[1], UtilityParams[1]);
                    float resumeRaw = DenormFloat(normalized[2], UtilityParams[2]);
                    float resumeMax = MathF.Min(UtilityParams[2].Max, hold - 0.025f);
                    float resume = Math.Clamp(resumeRaw, UtilityParams[2].Min, MathF.Max(UtilityParams[2].Min, resumeMax));
                    config = new UtilityStrategyConfig
                    {
                        StrategyId = strategyId,
                        PreferredRangeRatio = DenormFloat(normalized[0], UtilityParams[0]),
                        ThermalHoldRatio = hold,
                        ThermalResumeRatio = resume,
                        ScavengeDesire = DenormFloat(normalized[3], UtilityParams[3]),
                        ChassisUpgradeWeight = DenormFloat(normalized[4], UtilityParams[4]),
                        OrdnanceDodgeWeight = DenormFloat(normalized[5], UtilityParams[5]),
                        RingPanicBufferM = DenormFloat(normalized[6], UtilityParams[6]),
                        FocusFireBonus = DenormFloat(normalized[7], UtilityParams[7]),
                        ActionHysteresis = DenormFloat(normalized[8], UtilityParams[8]),
                        AggressivePushHpRatio = DenormFloat(normalized[9], UtilityParams[9])
                    };
                    break;
                }

                case BrainArchitectureId.Goap:
                {
                    config = new GoapStrategyConfig
                    {
                        StrategyId = strategyId,
                        ReplanIntervalSec = DenormFloat(normalized[0], GoapParams[0]),
                        PlanHorizon = DenormInt(normalized[1], GoapParams[1]),
                        ThermalVentThreshold = DenormFloat(normalized[2], GoapParams[2]),
                        MinUpgradeChassisScore = DenormInt(normalized[3], GoapParams[3]),
                        TargetUpgradeCount = DenormInt(normalized[4], GoapParams[4]),
                        FlankAngleBias = DenormFloat(normalized[5], GoapParams[5]),
                        RingMarginM = DenormFloat(normalized[6], GoapParams[6]),
                        ActionCostRingEscape = DenormFloat(normalized[7], GoapParams[7]),
                        ActionCostScavenge = DenormFloat(normalized[8], GoapParams[8]),
                        ActionCostFlank = DenormFloat(normalized[9], GoapParams[9]),
                        ActionCostVentInCover = DenormFloat(normalized[10], GoapParams[10]),
                        ActionCostAssault = DenormFloat(normalized[11], GoapParams[11]),
                        PreferRangeRatio = DenormFloat(normalized[12], GoapParams[12])
                    };
                    break;
                }

                case BrainArchitectureId.BehaviorTree:
                {
                    float pause = DenormFloat(normalized[2], BehaviorTreeParams[2]);
                    float resumeRaw = DenormFloat(normalized[3], BehaviorTreeParams[3]);
                    float resumeMax = MathF.Min(BehaviorTreeParams[3].Max, pause - 0.025f);
                    float resume = Math.Clamp(resumeRaw, BehaviorTreeParams[3].Min, MathF.Max(BehaviorTreeParams[3].Min, resumeMax));
                    config = new BehaviorTreeStrategyConfig
                    {
                        StrategyId = strategyId,
                        RingEscapeMarginM = DenormFloat(normalized[0], BehaviorTreeParams[0]),
                        DodgeThreatRadiusM = DenormFloat(normalized[1], BehaviorTreeParams[1]),
                        ThermalPauseRatio = pause,
                        ThermalResumeRatio = resume,
                        CoverBreakHpRatio = DenormFloat(normalized[4], BehaviorTreeParams[4]),
                        FlankCosThreshold = DenormFloat(normalized[5], BehaviorTreeParams[5]),
                        EngageRangeRatio = DenormFloat(normalized[6], BehaviorTreeParams[6]),
                        PeekCommitSec = DenormFloat(normalized[7], BehaviorTreeParams[7]),
                        PatrolSweepRadiusRatio = DenormFloat(normalized[8], BehaviorTreeParams[8]),
                        RequireLosForFlankPeek = ClampUnit(normalized[9]) >= 0.5
                    };
                    break;
                }

                default:
                    throw new KeyNotFoundException($"No StrategyConfigSchema defined for architecture '{architectureId}'.");
            }

            ValidateConfig(config);
            return config;
        }

        public static void ValidateConfig(IBotStrategyConfig config)
        {
            ArgumentNullException.ThrowIfNull(config);

            switch (config)
            {
                case UtilityStrategyConfig u:
                    if (string.Equals(u.StrategyId, BotStrategyId.FlankAmbush, StringComparison.Ordinal) ||
                        !BrainArchitectureRegistry.IsCompatible(BrainArchitectureId.Utility, u.StrategyId))
                    {
                        throw new IncompatibleStrategyException(
                            BrainArchitectureId.Utility,
                            u.StrategyId,
                            "UtilityBrain does not implement stealth flank-ambush state machines; use GoapBrain or BehaviorTreeBrain.");
                    }

                    EnsureRange(u.PreferredRangeRatio, UtilityParams[0]);
                    EnsureRange(u.ThermalHoldRatio, UtilityParams[1]);
                    EnsureRange(u.ThermalResumeRatio, UtilityParams[2]);
                    if (u.ThermalResumeRatio >= u.ThermalHoldRatio - 0.02f)
                    {
                        throw new ArgumentException("ThermalResumeRatio must be at least 0.02 below ThermalHoldRatio.");
                    }
                    EnsureRange(u.ScavengeDesire, UtilityParams[3]);
                    EnsureRange(u.ChassisUpgradeWeight, UtilityParams[4]);
                    EnsureRange(u.OrdnanceDodgeWeight, UtilityParams[5]);
                    EnsureRange(u.RingPanicBufferM, UtilityParams[6]);
                    EnsureRange(u.FocusFireBonus, UtilityParams[7]);
                    EnsureRange(u.ActionHysteresis, UtilityParams[8]);
                    EnsureRange(u.AggressivePushHpRatio, UtilityParams[9]);
                    break;

                case GoapStrategyConfig g:
                    if (string.Equals(g.StrategyId, BotStrategyId.KiteSniper, StringComparison.Ordinal) ||
                        !BrainArchitectureRegistry.IsCompatible(BrainArchitectureId.Goap, g.StrategyId))
                    {
                        throw new IncompatibleStrategyException(
                            BrainArchitectureId.Goap,
                            g.StrategyId,
                            "GoapBrain plans discrete state transitions and does not implement continuous kite-sniper spacing; use UtilityBrain or BehaviorTreeBrain.");
                    }

                    EnsureRange(g.ReplanIntervalSec, GoapParams[0]);
                    EnsureIntRange(g.PlanHorizon, GoapParams[1]);
                    EnsureRange(g.ThermalVentThreshold, GoapParams[2]);
                    EnsureIntRange(g.MinUpgradeChassisScore, GoapParams[3]);
                    EnsureIntRange(g.TargetUpgradeCount, GoapParams[4]);
                    EnsureRange(g.FlankAngleBias, GoapParams[5]);
                    EnsureRange(g.RingMarginM, GoapParams[6]);
                    EnsureRange(g.ActionCostRingEscape, GoapParams[7]);
                    EnsureRange(g.ActionCostScavenge, GoapParams[8]);
                    EnsureRange(g.ActionCostFlank, GoapParams[9]);
                    EnsureRange(g.ActionCostVentInCover, GoapParams[10]);
                    EnsureRange(g.ActionCostAssault, GoapParams[11]);
                    EnsureRange(g.PreferRangeRatio, GoapParams[12]);
                    break;

                case BehaviorTreeStrategyConfig b:
                    if (string.Equals(b.StrategyId, BotStrategyId.SalvageScavenger, StringComparison.Ordinal) ||
                        string.Equals(b.StrategyId, BotStrategyId.ThermalBrawler, StringComparison.Ordinal) ||
                        !BrainArchitectureRegistry.IsCompatible(BrainArchitectureId.BehaviorTree, b.StrategyId))
                    {
                        throw new IncompatibleStrategyException(
                            BrainArchitectureId.BehaviorTree,
                            b.StrategyId,
                            "BehaviorTreeBrain does not support salvage_scavenger or thermal_brawler doctrines; use GoapBrain or UtilityBrain.");
                    }

                    EnsureRange(b.RingEscapeMarginM, BehaviorTreeParams[0]);
                    EnsureRange(b.DodgeThreatRadiusM, BehaviorTreeParams[1]);
                    EnsureRange(b.ThermalPauseRatio, BehaviorTreeParams[2]);
                    EnsureRange(b.ThermalResumeRatio, BehaviorTreeParams[3]);
                    if (b.ThermalResumeRatio >= b.ThermalPauseRatio - 0.02f)
                    {
                        throw new ArgumentException("ThermalResumeRatio must be at least 0.02 below ThermalPauseRatio.");
                    }
                    EnsureRange(b.CoverBreakHpRatio, BehaviorTreeParams[4]);
                    EnsureRange(b.FlankCosThreshold, BehaviorTreeParams[5]);
                    EnsureRange(b.EngageRangeRatio, BehaviorTreeParams[6]);
                    EnsureRange(b.PeekCommitSec, BehaviorTreeParams[7]);
                    EnsureRange(b.PatrolSweepRadiusRatio, BehaviorTreeParams[8]);
                    break;

                default:
                    throw new ArgumentException($"Unsupported strategy config type '{config.GetType().Name}'.", nameof(config));
            }
        }

        private static double Norm(float val, ParamSpec spec)
        {
            if (!float.IsFinite(val))
            {
                return 0.5;
            }
            double span = spec.Max - (double)spec.Min;
            if (span <= 1e-12)
            {
                return 0.5;
            }
            return Math.Clamp((val - (double)spec.Min) / span, 0.0, 1.0);
        }

        private static double ClampUnit(double t)
        {
            if (double.IsNaN(t))
            {
                return 0.5;
            }
            if (double.IsPositiveInfinity(t))
            {
                return 1.0;
            }
            if (double.IsNegativeInfinity(t))
            {
                return 0.0;
            }
            return Math.Clamp(t, 0.0, 1.0);
        }

        private static float DenormFloat(double t, ParamSpec spec)
        {
            double u = ClampUnit(t);
            double raw = spec.Min + u * ((double)spec.Max - spec.Min);
            float rounded = MathF.Round((float)raw, 4);
            return Math.Clamp(rounded, spec.Min, spec.Max);
        }

        private static int DenormInt(double t, ParamSpec spec)
        {
            double u = ClampUnit(t);
            double raw = spec.Min + u * ((double)spec.Max - spec.Min);
            int minI = (int)MathF.Round(spec.Min);
            int maxI = (int)MathF.Round(spec.Max);
            return Math.Clamp((int)Math.Round(raw, MidpointRounding.AwayFromZero), minI, maxI);
        }

        private static void EnsureRange(float val, ParamSpec spec)
        {
            if (!float.IsFinite(val) || val < spec.Min || val > spec.Max)
            {
                throw new ArgumentException($"Parameter '{spec.Name}'={val} must be finite within [{spec.Min}, {spec.Max}].", spec.Name);
            }
        }

        private static void EnsureIntRange(int val, ParamSpec spec)
        {
            int minI = (int)MathF.Round(spec.Min);
            int maxI = (int)MathF.Round(spec.Max);
            if (val < minI || val > maxI)
            {
                throw new ArgumentException($"{spec.Name}={val} must be within [{minI}, {maxI}].", spec.Name);
            }
        }
    }
}
